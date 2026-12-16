namespace InputPlus.Gestures;

public enum GesturePhase
{
    Idle = 0,
    Armed = 1,
    Tracking = 2,
    CornerWatch = 3,
    EdgeSliding = 4,
    DeferredMultiStep = 5,
    Settled = 6,
}

public enum GestureTrigger
{
    PointerDown = 0,
    PointerMove = 1,
    PointerUp = 2,
    StartTimeout = 3,
    StartDragTimeout = 4,
    StrokeExpired = 5,
    Cancel = 6,
    ZoneSlide = 7,
    ZoneCorner = 8,
}

public enum GestureEffect
{
    None = 0,
    Arm,
    BeginCapture,
    AppendPoint,
    UpdateTrail,
    EvaluatePreview,
    CommitOnRelease,
    CancelSequence,
    EnterCornerWatch,
    ScheduleDeferredStep,
    ReplayTap,
    Settle,
}

public enum PointerButton
{
    Left = 0,
    Middle = 1,
    Right = 2,
}

public readonly record struct GestureInput(GestureTrigger Trigger, Vec2 Position, long AtUs, PointerButton Button = PointerButton.Left);

/// <summary>
/// Numeric gesture contract.  Each timeout family keeps its own bounds:
/// arm timeout is 500 ms clamped to [100, 3000]; the start-drag timeout is
/// disabled at 0 and, once enabled, floors at 500 ms and caps at 3000 ms.
/// </summary>
public sealed record GestureContract
{
    public int MinMove { get; init; } = 30;
    public int StartTimeoutMs { get; init; } = 500;
    public int StartDragTimeoutMs { get; init; } = 0;
    public int PreviewIntervalMs { get; init; } = 20;
    public int PreviewMinNewPoints { get; init; } = 3;
    public int CornerSize { get; init; } = 24;
    public int EdgeSize { get; init; } = 3;
    public int HotCornerSize { get; init; } = 8;
    public int GestureSegmentLimit { get; init; } = 20;
    public int StrokeExpiredMs { get; init; } = 8000;
    public int MaxPoints { get; init; } = 128;
    public int SampleStep { get; init; } = 32;
    public int SampleCount { get; init; } = 64;
    public int DeferredStandbyMs { get; init; } = 900;
    public int StepPauseMs { get; init; } = 300;
    public int CornerEnterPx { get; init; } = 6;
    public int EdgeExitPx { get; init; } = 16;
    public int CornerExitPx { get; init; } = 20;
    public int NearPx { get; init; } = 100;
    public int CornerLeaveFirePx { get; init; } = 60;
    public int CornerBorrowMs { get; init; } = 100;
    public int EdgeSlidePx { get; init; } = 20;
    public int EdgeSlideMs { get; init; } = 250;

    public static GestureContract Default { get; } = new();

    public const int MinMoveFloor = 20;
    public const int StartTimeoutMinMs = 100;
    public const int StartTimeoutMaxMs = 3000;
    public const int StartDragEnabledFloorMs = 500;
    public const int StartDragMaxMs = 3000;

    /// <summary>Movement threshold that actually takes effect (never below 20 px).</summary>
    public int EffectiveMinMove => Math.Max(MinMoveFloor, MinMove);

    public GestureContract Normalize()
    {
        int drag = StartDragTimeoutMs <= 0 ? 0 : Math.Clamp(StartDragTimeoutMs, StartDragEnabledFloorMs, StartDragMaxMs);
        return this with
        {
            MinMove = Math.Clamp(MinMove, MinMoveFloor, 4000),
            StartTimeoutMs = Math.Clamp(StartTimeoutMs, StartTimeoutMinMs, StartTimeoutMaxMs),
            StartDragTimeoutMs = drag,
            PreviewIntervalMs = Math.Clamp(PreviewIntervalMs, 1, 1000),
            PreviewMinNewPoints = Math.Clamp(PreviewMinNewPoints, 1, 32),
            CornerSize = Math.Clamp(CornerSize, 1, 4096),
            GestureSegmentLimit = Math.Clamp(GestureSegmentLimit, 1, 128),
            StrokeExpiredMs = Math.Clamp(StrokeExpiredMs, 100, 60_000),
            MaxPoints = Math.Clamp(MaxPoints, 8, 2048),
            SampleStep = Math.Clamp(SampleStep, 1, 512),
            SampleCount = Math.Clamp(SampleCount, 8, 256),
            DeferredStandbyMs = Math.Clamp(DeferredStandbyMs, 100, 10_000),
            StepPauseMs = Math.Clamp(StepPauseMs, 1, 5_000),
            CornerEnterPx = Math.Clamp(CornerEnterPx, 1, 4096),
            EdgeExitPx = Math.Clamp(EdgeExitPx, 1, 4096),
            CornerExitPx = Math.Clamp(CornerExitPx, 1, 4096),
            NearPx = Math.Clamp(NearPx, 1, 4096),
            CornerLeaveFirePx = Math.Clamp(CornerLeaveFirePx, 1, 4096),
            CornerBorrowMs = Math.Clamp(CornerBorrowMs, 1, 5_000),
            EdgeSlidePx = Math.Clamp(EdgeSlidePx, 1, 4096),
            EdgeSlideMs = Math.Clamp(EdgeSlideMs, 1, 5_000),
        };
    }
}

public sealed record FsmStep(GesturePhase Phase, IReadOnlyList<GestureEffect> Effects);

/// <summary>
/// Explicit phase machine for one pointer gesture.  Transitions are pure
/// functions of (phase, trigger, contract, pointer geometry); callers react to
/// the returned effect list.
/// </summary>
public sealed class GestureStateMachine
{
    private readonly GestureContract _contract;
    private GesturePhase _phase = GesturePhase.Idle;
    private Vec2 _startPoint;
    private long _startAtUs;
    private long _deferredAtUs;
    private int _segments;

    public GestureStateMachine(GestureContract? contract = null)
    {
        _contract = (contract ?? GestureContract.Default).Normalize();
    }

    public GestureContract Contract => _contract;

    public GesturePhase Phase => _phase;

    public Vec2 StartPoint => _startPoint;

    public long StartAtUs => _startAtUs;

    public FsmStep Dispatch(in GestureInput input)
    {
        switch (_phase)
        {
            case GesturePhase.Idle:
                if (input.Trigger == GestureTrigger.PointerDown)
                {
                    _startPoint = input.Position;
                    _startAtUs = input.AtUs;
                    if (input.Button == PointerButton.Right)
                    {
                        _phase = GesturePhase.CornerWatch;
                        return new FsmStep(_phase, new[] { GestureEffect.EnterCornerWatch });
                    }
                    _phase = GesturePhase.Armed;
                    return new FsmStep(_phase, new[] { GestureEffect.Arm });
                }
                return Stay();

            case GesturePhase.Armed:
                switch (input.Trigger)
                {
                    case GestureTrigger.PointerMove:
                        if (Vec2.Distance(input.Position, _startPoint) >= _contract.EffectiveMinMove)
                        {
                            _phase = GesturePhase.Tracking;
                            return new FsmStep(_phase, new[] { GestureEffect.BeginCapture, GestureEffect.AppendPoint, GestureEffect.UpdateTrail });
                        }
                        return Stay();
                    case GestureTrigger.StartDragTimeout:
                        if (_contract.StartDragTimeoutMs > 0)
                        {
                            _phase = GesturePhase.Tracking;
                            return new FsmStep(_phase, new[] { GestureEffect.BeginCapture, GestureEffect.AppendPoint, GestureEffect.UpdateTrail });
                        }
                        return Stay();
                    case GestureTrigger.StartTimeout:
                        // Hover timeout: cancel the stroke and replay the pending
                        // press as a plain click so the user never loses the click.
                        _phase = GesturePhase.Idle;
                        return new FsmStep(_phase, new[] { GestureEffect.CancelSequence, GestureEffect.ReplayTap });
                    case GestureTrigger.ZoneSlide:
                        _phase = GesturePhase.EdgeSliding;
                        return new FsmStep(_phase, new[] { GestureEffect.BeginCapture, GestureEffect.AppendPoint, GestureEffect.UpdateTrail });
                    case GestureTrigger.PointerUp:
                        _phase = GesturePhase.Idle;
                        return new FsmStep(_phase, new[] { GestureEffect.CancelSequence });
                    case GestureTrigger.Cancel:
                        _phase = GesturePhase.Idle;
                        return new FsmStep(_phase, new[] { GestureEffect.CancelSequence });
                    default:
                        return Stay();
                }

            case GesturePhase.Tracking:
                switch (input.Trigger)
                {
                    case GestureTrigger.PointerMove:
                        return new FsmStep(_phase, new[] { GestureEffect.AppendPoint, GestureEffect.UpdateTrail, GestureEffect.EvaluatePreview });
                    case GestureTrigger.ZoneSlide:
                        _phase = GesturePhase.EdgeSliding;
                        return new FsmStep(_phase, new[] { GestureEffect.UpdateTrail });
                    case GestureTrigger.PointerUp:
                        _phase = GesturePhase.Settled;
                        return new FsmStep(_phase, new[] { GestureEffect.AppendPoint, GestureEffect.UpdateTrail, GestureEffect.CommitOnRelease, GestureEffect.Settle });
                    case GestureTrigger.Cancel:
                        _phase = GesturePhase.Settled;
                        return new FsmStep(_phase, new[] { GestureEffect.CancelSequence, GestureEffect.Settle });
                    default:
                        return Stay();
                }

            case GesturePhase.CornerWatch:
                switch (input.Trigger)
                {
                    case GestureTrigger.PointerMove:
                        if (Vec2.Distance(input.Position, _startPoint) >= _contract.CornerSize)
                        {
                            _phase = GesturePhase.Tracking;
                            return new FsmStep(_phase, new[] { GestureEffect.BeginCapture, GestureEffect.AppendPoint, GestureEffect.UpdateTrail });
                        }
                        return Stay();
                    case GestureTrigger.ZoneSlide:
                        _phase = GesturePhase.EdgeSliding;
                        return new FsmStep(_phase, new[] { GestureEffect.UpdateTrail });
                    case GestureTrigger.ZoneCorner:
                        // Leaving the corner fired the corner action; the pending
                        // stroke is consumed instead of matching a gesture.
                        _phase = GesturePhase.Settled;
                        return new FsmStep(_phase, new[] { GestureEffect.CancelSequence, GestureEffect.Settle });
                    case GestureTrigger.PointerUp:
                        _phase = GesturePhase.Idle;
                        return new FsmStep(_phase, new[] { GestureEffect.None });
                    case GestureTrigger.Cancel:
                        _phase = GesturePhase.Idle;
                        return new FsmStep(_phase, new[] { GestureEffect.CancelSequence });
                    default:
                        return Stay();
                }

            case GesturePhase.EdgeSliding:
                switch (input.Trigger)
                {
                    case GestureTrigger.PointerMove:
                        return new FsmStep(_phase, new[] { GestureEffect.UpdateTrail });
                    case GestureTrigger.PointerUp:
                        _phase = GesturePhase.Settled;
                        return new FsmStep(_phase, new[] { GestureEffect.CommitOnRelease, GestureEffect.Settle });
                    case GestureTrigger.Cancel:
                        _phase = GesturePhase.Settled;
                        return new FsmStep(_phase, new[] { GestureEffect.CancelSequence, GestureEffect.Settle });
                    default:
                        return Stay();
                }

            case GesturePhase.DeferredMultiStep:
                switch (input.Trigger)
                {
                    case GestureTrigger.PointerDown:
                        long gapUs = input.AtUs - _deferredAtUs;
                        if (gapUs <= (long)_contract.StepPauseMs * 1000L && _segments > 0)
                        {
                            // Within the step pause: the new stroke continues the same segment.
                            _phase = GesturePhase.Tracking;
                            return new FsmStep(_phase, new[] { GestureEffect.AppendPoint, GestureEffect.UpdateTrail });
                        }
                        _segments++;
                        if (_segments > _contract.GestureSegmentLimit)
                        {
                            _phase = GesturePhase.Settled;
                            return new FsmStep(_phase, new[] { GestureEffect.CancelSequence, GestureEffect.Settle });
                        }
                        _phase = GesturePhase.Tracking;
                        return new FsmStep(_phase, new[] { GestureEffect.BeginCapture, GestureEffect.AppendPoint, GestureEffect.UpdateTrail });
                    case GestureTrigger.PointerMove:
                        return new FsmStep(_phase, new[] { GestureEffect.UpdateTrail });
                    case GestureTrigger.StrokeExpired:
                    case GestureTrigger.Cancel:
                        _phase = GesturePhase.Settled;
                        return new FsmStep(_phase, new[] { GestureEffect.CancelSequence, GestureEffect.Settle });
                    default:
                        return Stay();
                }

            case GesturePhase.Settled:
                if (input.Trigger == GestureTrigger.PointerDown)
                {
                    _startPoint = input.Position;
                    _startAtUs = input.AtUs;
                    _phase = input.Button == PointerButton.Right ? GesturePhase.CornerWatch : GesturePhase.Armed;
                    return new FsmStep(_phase, new[] { input.Button == PointerButton.Right ? GestureEffect.EnterCornerWatch : GestureEffect.Arm });
                }
                if (input.Trigger == GestureTrigger.StartTimeout || input.Trigger == GestureTrigger.StrokeExpired)
                {
                    _phase = GesturePhase.Idle;
                    return new FsmStep(_phase, new[] { GestureEffect.None });
                }
                return Stay();

            default:
                return Stay();
        }
    }

    /// <summary>Move into the deferred multi-step phase (multi-stroke gestures).</summary>
    public FsmStep EnterDeferred(long atUs = 0)
    {
        _phase = GesturePhase.DeferredMultiStep;
        _deferredAtUs = atUs;
        if (_segments == 0) _segments = 1;
        return new FsmStep(_phase, new[] { GestureEffect.ScheduleDeferredStep });
    }

    /// <summary>Segments opened in the current multi-step sequence (1 after EnterDeferred).</summary>
    public int DeferredSegments => _segments;

    public void Reset()
    {
        _phase = GesturePhase.Idle;
        _startPoint = Vec2.Zero;
        _startAtUs = 0;
        _deferredAtUs = 0;
        _segments = 0;
    }

    private FsmStep Stay() => new(_phase, new[] { GestureEffect.None });
}
