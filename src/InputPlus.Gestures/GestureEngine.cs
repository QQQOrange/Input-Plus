namespace InputPlus.Gestures;

public sealed record GestureOutcome(
    bool Recognized,
    bool Ambiguous,
    bool Preview,
    string? TemplateId,
    string? Action,
    double Distance,
    int PointCount)
{
    public static GestureOutcome Rejected(bool preview = false) =>
        new(false, false, preview, null, null, double.PositiveInfinity, 0);
}

/// <summary>
/// Facade for one incremental mouse-gesture stroke.  Owns the phase machine,
/// the raw point list, the trail approximation and the exhaustive DTW matcher.
/// Preview evaluation is throttled (at least PreviewIntervalMs between runs and
/// at least PreviewMinNewPoints new samples) and uses the stricter immediate
/// thresholds; the release decision uses the full threshold with the complete
/// stroke.  When the screen bounds are supplied the facade also drives a
/// corner/edge hover tracker and reports zone fires and borrowed corners.
/// </summary>
public sealed class GestureEngine
{
    private readonly DtwMatcher _matcher;
    private readonly GestureIndex? _index;
    private readonly GestureStateMachine _machine;
    private readonly GestureTrailBuilder _trail;
    private readonly List<Vec2> _raw = new();
    private readonly GestureContract _contract;
    private readonly GestureTuning _tuning;
    private readonly CornerEdgeTracker? _zones;
    private long _lastPreviewAtUs = long.MinValue;
    private int _newPointsSincePreview;
    private long _startAtUs;
    private long _deferredAtUs;

    public GestureEngine(
        IReadOnlyList<GestureTemplate> templates,
        AlignTuning? align = null,
        GestureContract? contract = null,
        Bounds? screen = null)
    {
        ArgumentNullException.ThrowIfNull(templates);
        AlignTuning alignTuning = align ?? AlignTuning.Default;
        _matcher = new DtwMatcher(templates, alignTuning);
        bool allSketchable = templates.Count > 0 && templates.All(static t => t is not null && t.Stroke.Count == StrokeSketch.SampleCount);
        _index = allSketchable ? new GestureIndex(templates, alignTuning) : null;
        _contract = (contract ?? GestureContract.Default).Normalize();
        _machine = new GestureStateMachine(_contract);
        _trail = new GestureTrailBuilder();
        _tuning = new GestureTuning(alignTuning, _contract, templates.Count);
        _zones = screen is { } bounds ? new CornerEdgeTracker(bounds, ZoneContract.From(_contract)) : null;
    }

    public GesturePhase Phase => _machine.Phase;

    public GestureContract Contract => _contract;

    public GestureTuning Tuning => _tuning;

    /// <summary>Corner/edge hover tracker driven by this engine, when a screen was supplied.</summary>
    public CornerEdgeTracker? Zones => _zones;

    /// <summary>Latest zone reading produced by pointer input, if any.</summary>
    public ZoneReading? LastZone { get; private set; }

    /// <summary>Corner actions fired (leaving a corner within the fire distance, or a release there).</summary>
    public int CornerFires { get; private set; }

    /// <summary>Edge slide actions fired (20 px along an edge within 250 ms).</summary>
    public int EdgeFires { get; private set; }

    /// <summary>Presses that borrowed a recently left corner.</summary>
    public int ZoneBorrows { get; private set; }

    public GestureOutcome? PreviewOutcome { get; private set; }

    public int PreviewEvaluations { get; private set; }

    public long PreviewIntervalUs => (long)_contract.PreviewIntervalMs * 1000L;

    public IReadOnlyList<BezierSegment> BuildTrail() => _trail.BuildBezier();

    public FsmStep PointerDown(Vec2 position, long atUs, PointerButton button = PointerButton.Left)
    {
        bool wasDeferred = _machine.Phase == GesturePhase.DeferredMultiStep;
        FsmStep step = _machine.Dispatch(new GestureInput(GestureTrigger.PointerDown, position, atUs, button));
        if (step.Phase is GesturePhase.Armed or GesturePhase.CornerWatch
            || (wasDeferred && step.Phase == GesturePhase.Tracking))
        {
            ResetStroke(position, atUs);
        }
        if (_zones is not null)
        {
            ZoneReading entered = _zones.Move(position, atUs);
            ZoneReading pressed = _zones.Press(position, atUs);
            RecordZone(pressed.CornerBorrowed ? pressed : entered);
        }
        return step;
    }

    /// <summary>
    /// Put the engine into the multi-step standby phase (900 ms by default)
    /// after a stroke has been recognised as the first step of a sequence.
    /// </summary>
    public FsmStep Defer(long atUs)
    {
        FsmStep step = _machine.EnterDeferred(atUs);
        _deferredAtUs = atUs;
        return step;
    }

    /// <summary>Segments opened in the current multi-step sequence.</summary>
    public int DeferredSegments => _machine.DeferredSegments;

    public FsmStep PointerMove(Vec2 position, long atUs)
    {
        FsmStep step = _machine.Dispatch(new GestureInput(GestureTrigger.PointerMove, position, atUs));
        if (HasEffect(step, GestureEffect.AppendPoint))
        {
            _raw.Add(position);
            _trail.Add(position);
            _newPointsSincePreview++;
        }
        if (HasEffect(step, GestureEffect.EvaluatePreview))
        {
            MaybeEvaluatePreview(atUs);
        }
        if (_zones is not null)
        {
            ZoneReading zone = _zones.Move(position, atUs);
            RecordZone(zone);
            if (zone.FireEdge)
            {
                FsmStep slide = _machine.Dispatch(new GestureInput(GestureTrigger.ZoneSlide, position, atUs));
                if (slide.Phase == GesturePhase.EdgeSliding) step = slide;
            }
            else if (zone.FireCorner)
            {
                FsmStep corner = _machine.Dispatch(new GestureInput(GestureTrigger.ZoneCorner, position, atUs));
                if (corner.Phase == GesturePhase.Settled) step = corner;
            }
        }
        return step;
    }

    public GestureOutcome PointerUp(Vec2 position, long atUs)
    {
        if (_zones is not null)
        {
            RecordZone(_zones.Release(position, atUs));
        }
        FsmStep step = _machine.Dispatch(new GestureInput(GestureTrigger.PointerUp, position, atUs));
        if (HasEffect(step, GestureEffect.AppendPoint))
        {
            _raw.Add(position);
            _newPointsSincePreview++;
        }
        _trail.Seal(position);
        if (!HasEffect(step, GestureEffect.CommitOnRelease))
        {
            return GestureOutcome.Rejected();
        }
        return CommitFinal();
    }

    public FsmStep Cancel()
    {
        FsmStep step = _machine.Dispatch(new GestureInput(GestureTrigger.Cancel, Vec2.Zero, 0));
        _zones?.Reset();
        LastZone = null;
        return step;
    }

    /// <summary>Drive time-based transitions (arm timeout, start-drag timeout).</summary>
    public FsmStep Tick(long atUs)
    {
        if (_machine.Phase == GesturePhase.Armed)
        {
            long elapsedUs = atUs - _startAtUs;
            if (_contract.StartDragTimeoutMs > 0 && elapsedUs >= (long)_contract.StartDragTimeoutMs * 1000L)
            {
                return _machine.Dispatch(new GestureInput(GestureTrigger.StartDragTimeout, Vec2.Zero, atUs));
            }
            if (elapsedUs >= (long)_contract.StartTimeoutMs * 1000L)
            {
                return _machine.Dispatch(new GestureInput(GestureTrigger.StartTimeout, Vec2.Zero, atUs));
            }
        }
        if (_machine.Phase == GesturePhase.DeferredMultiStep
            && atUs - _deferredAtUs >= (long)_contract.DeferredStandbyMs * 1000L)
        {
            return _machine.Dispatch(new GestureInput(GestureTrigger.StrokeExpired, Vec2.Zero, atUs));
        }
        return new FsmStep(_machine.Phase, new[] { GestureEffect.None });
    }

    private void MaybeEvaluatePreview(long atUs)
    {
        if (_newPointsSincePreview < _contract.PreviewMinNewPoints) return;
        if (_lastPreviewAtUs != long.MinValue && atUs - _lastPreviewAtUs < PreviewIntervalUs)
        {
            return;
        }
        _lastPreviewAtUs = atUs;
        _newPointsSincePreview = 0;
        PreviewEvaluations++;
        if (_raw.Count < 2)
        {
            PreviewOutcome = GestureOutcome.Rejected(preview: true);
            return;
        }
        ResampledStroke query = StrokePreprocessor.Condition(_raw, _contract.SampleCount);
        PreviewOutcome = Evaluate(query, immediate: true, preview: true);
    }

    private GestureOutcome CommitFinal()
    {
        if (_raw.Count < 2 || !MovedEnough())
        {
            return GestureOutcome.Rejected();
        }
        ResampledStroke query = StrokePreprocessor.Condition(_raw, _contract.SampleCount);
        return Evaluate(query, immediate: false, preview: false);
    }

    private GestureOutcome Evaluate(ResampledStroke query, bool immediate, bool preview)
    {
        GestureMatch match;
        if (_index is not null)
        {
            match = _index.Search(query, immediate).Match;
        }
        else
        {
            _matcher.TryMatch(query, immediate, out match);
        }
        return new GestureOutcome(
            match.Accepted,
            match.Ambiguous,
            preview,
            match.Template?.Id,
            match.Action,
            match.Distance,
            query.Count);
    }

    private bool MovedEnough()
    {
        if (_raw.Count == 0) return false;
        Vec2 start = _raw[0];
        double maxDistance = 0.0;
        for (int i = 1; i < _raw.Count; i++)
        {
            double d = Vec2.Distance(_raw[i], start);
            if (d > maxDistance) maxDistance = d;
        }
        return maxDistance >= _contract.EffectiveMinMove;
    }

    private void RecordZone(ZoneReading zone)
    {
        LastZone = zone;
        if (zone.CornerBorrowed) ZoneBorrows++;
        if (zone.FireCorner) CornerFires++;
        if (zone.FireEdge) EdgeFires++;
    }

    private void ResetStroke(Vec2 start, long atUs)
    {
        _raw.Clear();
        _raw.Add(start);
        _trail.Reset();
        _trail.Add(start);
        _newPointsSincePreview = 0;
        _lastPreviewAtUs = long.MinValue;
        _startAtUs = atUs;
        PreviewOutcome = null;
    }

    private static bool HasEffect(in FsmStep step, GestureEffect effect)
    {
        for (int i = 0; i < step.Effects.Count; i++)
        {
            if (step.Effects[i] == effect) return true;
        }
        return false;
    }
}

/// <summary>Read-only view of active tuning numbers for diagnostics and golden capture.</summary>
public sealed record GestureTuning(AlignTuning Align, GestureContract Contract, int TemplateCount)
{
    public int SampleCount => ResampledStroke.DefaultSamples;

    public int MaxPoints => Contract.MaxPoints;

    public int SampleStep => Contract.SampleStep;

    public int StrokeExpiredMs => Contract.StrokeExpiredMs;

    public int SegmentLimit => Contract.GestureSegmentLimit;
}
