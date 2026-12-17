namespace InputPlus.HoldDrag;

public enum TapButton
{
    Left = 0,
    Middle = 1,
    Right = 2,
}

/// <summary>
/// Zero-logic input record: raw pointer sample plus the time and button.
/// Conversion to logical coordinates is delegated to the monitor's DPI.
/// </summary>
public readonly record struct DragTap(int ScreenX, int ScreenY, long AtUs, TapButton Button = TapButton.Left)
{
    public PointD ToLogical(MonitorInfo monitor)
    {
        if (monitor.Dpi <= 0) return new PointD(ScreenX, ScreenY);
        double scale = 96.0 / monitor.Dpi;
        return new PointD(ScreenX * scale, ScreenY * scale);
    }
}

/// <summary>
/// Optional host hook applied to a resized rectangle before it is submitted.
/// Receives the resize baseline, the proposed rectangle and the active edges;
/// returns the rectangle to commit (for example character-cell rebound for
/// console hosts).
/// </summary>
public delegate Rect ResizeQuantizer(Rect original, Rect proposed, ResizeEdges edges);

/// <summary>
/// Session orchestrator joining the layers: input taps, phase machine, pure
/// layout/constraint/snap solvers and the coalescing committer.  It never
/// touches the platform; a host adapter feeds pointer events with their
/// modifiers and reads CommittedRect.
/// </summary>
public sealed class DragController
{
    private readonly DesktopSnapshot _snapshot;
    private readonly DragTuning _tuning;
    private readonly SnapTuning _snapTuning;
    private readonly DragSessionMachine _machine = new();
    private readonly WindowCommitter _committer = new();
    private readonly WindowRestoreLedger _ledger;
    private readonly List<Rect> _neighbors = new();
    private readonly Blacklist _blacklist;
    private readonly OpacityLedger _opacity = new();
    private readonly ResizeQuantizer? _resizeQuantizer;

    private long _windowId;
    private Rect _original;
    private Rect _working;
    private Rect _resizeBase;
    private PointD _startCursor;
    private PointD _lastCursor;
    private PointD _resizeStart;
    private DragIntent _intent = DragIntent.None;
    private long _downAtUs;
    private BlockedActions _blocked = BlockedActions.None;
    private DragMode _forced = DragMode.None;
    private int _currentAlpha = Translucency.OpaqueAlpha;
    private int _appliedAlpha = Translucency.OpaqueAlpha;
    // True while the working rectangle is a screen-edge dock target rather than
    // a pointer-tracked frame.  The dock rect is unrelated to the grab offset,
    // so classifying the pointer against it would turn a plain drag into an
    // edge resize as soon as the cursor happens to cross the docked frame.
    private bool _aeroDocked;

    public DragController(
        DesktopSnapshot snapshot,
        DragTuning? tuning = null,
        WindowRestoreLedger? ledger = null,
        SnapTuning? snapTuning = null,
        IEnumerable<Rect>? neighbors = null,
        Blacklist? blacklist = null,
        ResizeQuantizer? resizeQuantizer = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _snapshot = snapshot;
        _tuning = (tuning ?? DragTuning.Default).Normalize();
        _snapTuning = (snapTuning ?? SnapTuning.Default).Normalize();
        _ledger = ledger ?? new WindowRestoreLedger();
        _blacklist = blacklist ?? Blacklist.Default;
        _resizeQuantizer = resizeQuantizer;
        if (neighbors is not null) _neighbors.AddRange(neighbors);
    }

    public DragPhase Phase => _machine.Phase;

    public DragTuning Tuning => _tuning;

    public SnapTuning SnapTuning => _snapTuning;

    public IReadOnlyList<Rect> Neighbors => _neighbors;

    public WindowCommitter Committer => _committer;

    public WindowRestoreLedger Ledger => _ledger;

    public Blacklist Blacklist => _blacklist;

    /// <summary>Host quantiser applied to resized frames before submission, if any.</summary>
    public ResizeQuantizer? ResizeQuantizer => _resizeQuantizer;

    public OpacityLedger Opacity => _opacity;

    /// <summary>Alpha the host reported for the window before any drag dimming.</summary>
    public int CurrentWindowAlpha => _currentAlpha;

    /// <summary>Alpha currently applied to the window through the active translucency policy.</summary>
    public int AppliedAlpha => _appliedAlpha;

    /// <summary>True while the current session dims the window and the ledger holds its original alpha.</summary>
    public bool IsTranslucent => _opacity.IsActive(_windowId);

    /// <summary>Number of times a drag session started dimming the window.</summary>
    public int AlphaBeginCount { get; private set; }

    /// <summary>Number of times a finished session restored the original alpha.</summary>
    public int AlphaRestoreCount { get; private set; }

    /// <summary>Actions suppressed for the current (or most recent) window by the blacklist.</summary>
    public BlockedActions Blocked => _blocked;

    /// <summary>Rule that matched the current (or most recent) window, if any.</summary>
    public BlacklistRule? LastBlockedRule { get; private set; }

    public DragIntent LastIntent => _intent;

    public Rect CommittedRect => _committer.Committed;

    /// <summary>Effective pointer position after the last constraint pass.</summary>
    public PointD LastCursor { get; private set; }

    /// <summary>Replace the neighbour rectangles used for edge docking and alignment.</summary>
    public void SetNeighbors(IEnumerable<Rect>? neighbors)
    {
        _neighbors.Clear();
        if (neighbors is not null) _neighbors.AddRange(neighbors);
    }

    /// <summary>
    /// Record the window alpha reported by the host (clamped to 0..255).  The
    /// value is the one restored when a finished session releases the ledger;
    /// when called mid-drag the effective alpha stays under the active policy.
    /// </summary>
    public void SetWindowAlpha(int alpha)
    {
        _currentAlpha = Math.Clamp(alpha, 0, Translucency.OpaqueAlpha);
        _appliedAlpha = _opacity.IsActive(_windowId) ? _tuning.Translucency.ApplyTo(_currentAlpha) : _currentAlpha;
    }

    /// <summary>
    /// Wheel input during an active drag or resize: scales the window around
    /// the intent's resize edges (right and bottom while merely dragging).  The
    /// working rectangle and the active baseline move to the wheel-sized frame
    /// so following pointer samples continue from it.  Ignored outside
    /// Dragging/Resizing, when resizing is blacklisted, or for a zero delta.
    /// </summary>
    public DragStep PointerWheel(int wheelDelta, long atUs) => PointerWheel(wheelDelta, atUs, DragModifiers.None);

    public DragStep PointerWheel(int wheelDelta, long atUs, DragModifiers modifiers)
    {
        DragPhase phase = _machine.Phase;
        if (phase is not (DragPhase.Dragging or DragPhase.Resizing)) return new DragStep(phase, new[] { DragEffect.None });
        if ((_blocked & BlockedActions.Resize) != 0) return new DragStep(phase, new[] { DragEffect.None });
        if (wheelDelta == 0) return new DragStep(phase, new[] { DragEffect.None });

        ResizeEdges edges = _intent.Edges == ResizeEdges.None ? ResizeEdges.Right | ResizeEdges.Bottom : _intent.Edges;
        // Shift switches to the fine zoom step; the gesture's own edges win.
        int rate = DragConstraints.FineZoom(modifiers) ? _tuning.ResizeFineRate : _tuning.ResizeRate;
        Rect resized = WheelResizeSolver.Resize(_working, edges, wheelDelta, _tuning, rate);
        if (DragConstraints.SuppressesSnap(modifiers))
        {
            resized = QuantizeResize(_working, resized, edges);
        }
        else
        {
            resized = QuantizeResize(_working, resized, edges);
            Rect workArea = _snapshot.WorkAreaAt(LastCursor);
            IReadOnlyList<Rect>? neighbors = _neighbors.Count > 0 ? _neighbors : null;
            resized = SnapSolver.SnapResize(resized, edges, workArea, _tuning.MinWindowWidth, _tuning.MinWindowHeight, _snapTuning, neighbors);
        }
        if (resized == _working) return new DragStep(phase, new[] { DragEffect.None });

        _working = resized;
        if (phase == DragPhase.Resizing)
        {
            _resizeBase = resized;
            _resizeStart = LastCursor;
        }
        else
        {
            _original = resized;
            _startCursor = LastCursor;
            _resizeBase = resized;
            _aeroDocked = false;
        }
        BeginDragAlpha();
        _committer.Submit(resized, atUs);
        return new DragStep(phase, new[] { DragEffect.ApplyResize });
    }

    /// <summary>
    /// Begin a session.  <paramref name="forced"/> lets the host pin the mode
    /// of this session (a mouse button mapped to move or to resize) instead of
    /// letting the grab geometry decide; <see cref="DragMode.None"/> keeps the
    /// geometric classifier as the only authority.
    /// </summary>
    public DragStep PointerDown(
        long windowId,
        Rect windowRect,
        PointD position,
        long atUs,
        string? className = null,
        string? processName = null,
        DragMode forced = DragMode.None,
        string? title = null) =>
        StartSession(windowId, windowRect, windowRect, RestoreEntry.Normal(windowRect, atUs), position, atUs, className, processName, title, forced);

    /// <summary>
    /// Begin a session on a maximized window: the visible frame is the maximized
    /// bounds, while the working rectangle is restored from the normal bounds
    /// with the grab point kept at the same proportional position.
    /// </summary>
    public DragStep PointerDownMaximized(
        long windowId,
        Rect maximizedRect,
        Rect normalBounds,
        PointD position,
        long atUs,
        string? className = null,
        string? processName = null,
        DragMode forced = DragMode.None,
        string? title = null) =>
        StartSession(
            windowId,
            maximizedRect,
            RestoreAnchor.Restore(maximizedRect, normalBounds, position),
            new RestoreEntry(normalBounds, Maximized: true, Minimized: false, Tick: atUs),
            position,
            atUs,
            className,
            processName,
            title,
            forced);

    /// <summary>Begin a session that restores a maximized or minimized window before dragging.</summary>
    public DragStep BeginRestoreDrag(
        long windowId,
        Rect currentBounds,
        RestoreEntry prior,
        PointD position,
        long atUs,
        string? className = null,
        string? processName = null,
        DragMode forced = DragMode.None,
        string? title = null) =>
        StartSession(windowId, currentBounds, RestoreAnchor.Restore(currentBounds, prior.Original, position), prior, position, atUs, className, processName, title, forced);

    public DragStep Tick(long atUs)
    {
        DragStep step = new(_machine.Phase, new[] { DragEffect.None });
        if (_machine.Phase == DragPhase.HoldWait && HeldLongEnough(atUs))
        {
            step = _machine.Dispatch(DragTrigger.HoldElapsed);
        }
        _committer.Tick(atUs);
        return step;
    }

    public DragStep PointerMove(PointD position, long atUs) => PointerMove(position, atUs, DragModifiers.None);

    public DragStep PointerMove(PointD position, long atUs, DragModifiers modifiers)
    {
        EnsureHoldElapsed(atUs);
        Rect clampBounds = _snapshot.MonitorAt(_startCursor).Bounds;
        PointD anchor = _machine.Phase == DragPhase.Resizing ? _resizeStart : _startCursor;
        PointD cursor = DragConstraints.Constrain(position, anchor, modifiers, clampBounds);
        LastCursor = cursor;

        DragStep step = _machine.Dispatch(DragTrigger.PointerMove);
        if (Has(step, DragEffect.BeginDrag))
        {
            _intent = DragIntent.Move(_tuning.ResizeBothAxes);
            DragIntent first = ClassifyMode(_working, cursor, cursor - _lastCursor);
            if (first.Mode == DragMode.Resize && _forced != DragMode.Move && (_blocked & BlockedActions.Resize) == 0)
            {
                _intent = first;
                _resizeBase = _working;
                _resizeStart = cursor;
                step = _machine.EnterResize();
                ApplyResize(cursor, atUs, modifiers);
            }
            else
            {
                ApplyMove(cursor, atUs, modifiers);
            }
        }
        else if (_machine.Phase == DragPhase.Dragging)
        {
            if (!_aeroDocked)
            {
                DragIntent candidate = ClassifyMode(_working, cursor, cursor - _lastCursor);
                if (candidate.Mode == DragMode.Resize && (_blocked & BlockedActions.Resize) == 0)
                {
                    _intent = candidate;
                    _resizeBase = _working;
                    _resizeStart = cursor;
                    step = _machine.EnterResize();
                    ApplyResize(cursor, atUs, modifiers);
                    _lastCursor = cursor;
                    return step;
                }
            }
            ApplyMove(cursor, atUs, modifiers);
        }
        else if (_machine.Phase == DragPhase.Resizing)
        {
            if (_forced == DragMode.Resize)
            {
                // A forced resize pins the edges chosen when the drag began: the
                // grab zone stays authoritative for the whole gesture even once
                // the pointer leaves the original window rectangle (otherwise an
                // edge/corner drag would suddenly turn into four-way expansion).
                _intent = _intent with { Mode = DragMode.Resize };
            }
            else
            {
                // Adoption is decided on the total displacement since the resize
                // started: per-frame pointer steps rarely exceed the threshold.
                PointD resizeDelta = cursor - _resizeStart;
                DragIntent candidate = ClassifyMode(_resizeBase, cursor, resizeDelta);
                if (candidate.Mode == DragMode.Resize)
                {
                    _intent = candidate;
                }
                else
                {
                    _intent = _intent with { Mode = DragMode.Resize };
                }
            }
            ApplyResize(cursor, atUs, modifiers);
        }
        _lastCursor = cursor;
        return step;
    }

    public Rect PointerUp(PointD position, long atUs) => PointerUp(position, atUs, DragModifiers.None);

    public Rect PointerUp(PointD position, long atUs, DragModifiers modifiers)
    {
        if (_machine.Phase is DragPhase.Dragging or DragPhase.Resizing)
        {
            Rect clampBounds = _snapshot.MonitorAt(_startCursor).Bounds;
            PointD anchor = _machine.Phase == DragPhase.Resizing ? _resizeStart : _startCursor;
            PointD cursor = DragConstraints.Constrain(position, anchor, modifiers, clampBounds);
            LastCursor = cursor;
            // Make sure the terminal position is submitted before the forced flush.
            if (_machine.Phase == DragPhase.Resizing) ApplyResize(cursor, atUs, modifiers);
            else ApplyMove(cursor, atUs, modifiers);
        }
        DragStep step = _machine.Dispatch(DragTrigger.PointerUp);
        if (Has(step, DragEffect.Flush))
        {
            _committer.Flush();
        }
        EndDragAlpha();
        return _committer.Committed;
    }

    public Rect Cancel()
    {
        DragStep step = _machine.Dispatch(DragTrigger.Cancel);
        if (Has(step, DragEffect.Flush))
        {
            _committer.Flush();
        }
        EndDragAlpha();
        return _committer.Committed;
    }

    public bool TryRestoreOriginal(out Rect bounds) => _ledger.TryRestore(_windowId, out bounds);

    public bool TryRestoreEntry(out RestoreEntry entry) => _ledger.TryRestoreEntry(_windowId, out entry);

    private DragStep StartSession(
        long windowId,
        Rect visibleBounds,
        Rect restoredBounds,
        RestoreEntry entry,
        PointD position,
        long atUs,
        string? className,
        string? processName,
        string? title,
        DragMode forced)
    {
        LastBlockedRule = null;
        _forced = forced;
        _blocked = ResolveBlocked(className, processName, title);
        if (_blocked == BlockedActions.Both)
        {
            return new DragStep(_machine.Phase, new[] { DragEffect.None });
        }
        DragStep step = _machine.Dispatch(DragTrigger.PointerDown);
        if (step.Phase != DragPhase.HoldWait) return step;
        // A session that never received Up/Cancel releases its saved alpha first.
        EndDragAlpha();
        _appliedAlpha = _currentAlpha;
        _windowId = windowId;
        _original = restoredBounds;
        _working = restoredBounds;
        _resizeBase = restoredBounds;
        _aeroDocked = false;
        _startCursor = position;
        _lastCursor = position;
        _resizeStart = position;
        LastCursor = position;
        _intent = DragIntent.None;
        _downAtUs = atUs;
        _committer.Reset(visibleBounds);
        _ledger.Record(windowId, entry);
        return step;
    }

    /// <summary>
    /// Classify one pointer step, honouring the session's forced mode.  With
    /// <see cref="DragMode.None"/> the geometric classifier is the only
    /// authority.  A forced <see cref="DragMode.Move"/> never turns into a
    /// resize.  A forced <see cref="DragMode.Resize"/> keeps the classifier's
    /// edges when it already produced one; a grab inside the centre band has no
    /// edges, so it expands all four sides (policy 3 keeps its single-side tie:
    /// horizontal when the two distances are equal).  Policy 0 disables
    /// resizing altogether, so a forced resize still yields a move there.
    /// </summary>
    private DragIntent ClassifyMode(Rect window, PointD cursor, PointD dragDelta) =>
        DragIntentClassifier.ClassifyWithForce(window, cursor, dragDelta, _tuning, _forced);

    /// <summary>Union of the blacklisted actions for a window's class, process and title.</summary>
    private BlockedActions ResolveBlocked(string? className, string? processName, string? title)
    {
        BlockedActions blocked = BlockedActions.None;
        if (_blacklist.IsBlocked(className, processName, title, BlockedActions.Move, out BlacklistRule? moveRule))
        {
            blocked |= BlockedActions.Move;
            LastBlockedRule = moveRule;
        }
        if (_blacklist.IsBlocked(className, processName, title, BlockedActions.Resize, out BlacklistRule? resizeRule))
        {
            blocked |= BlockedActions.Resize;
            LastBlockedRule ??= resizeRule;
        }
        return blocked;
    }

    private void EnsureHoldElapsed(long atUs)
    {
        if (_machine.Phase == DragPhase.HoldWait && HeldLongEnough(atUs))
        {
            _machine.Dispatch(DragTrigger.HoldElapsed);
        }
    }

    private bool HeldLongEnough(long atUs) => atUs - _downAtUs >= (long)_tuning.HoldDelayMs * 1000L;

    private void ApplyMove(PointD position, long atUs, DragModifiers modifiers)
    {
        if ((_blocked & BlockedActions.Move) != 0) return;
        PointD delta = position - _startCursor;
        if (DragConstraints.LocksAxis(modifiers)) delta = DragConstraints.LockAxis(delta);
        Rect proposed = _original.Translate(delta.X, delta.Y);
        Rect workArea = _snapshot.WorkAreaAt(position);

        if (DragConstraints.SuppressesSnap(modifiers))
        {
            // Space suspends both dock zones and magnets for the rest of this drag.
            _aeroDocked = false;
            _working = proposed;
            BeginDragAlpha();
            _committer.Submit(proposed, atUs);
            return;
        }

        // Screen-edge dock zones (maximise / halves / quarters) take priority
        // over magnets; leaving every band simply recomputes from the original
        // rectangle, which restores the pre-dock size at the pointer.
        if (_snapTuning.AeroZones)
        {
            Rect monitorBounds = _snapshot.MonitorAt(position).Bounds;
            AeroDockZone zone = AeroZones.Classify(position, monitorBounds, _snapTuning);
            if (zone != AeroDockZone.None)
            {
                Rect target = AeroZones.TargetRect(zone, workArea);
                _aeroDocked = true;
                _working = target;
                BeginDragAlpha();
                _committer.Submit(target, atUs);
                return;
            }
        }

        // Threshold-only magnets: outside the magnet zones the window tracks
        // the pointer exactly; inside a zone it clicks flush to the edge.  No
        // per-frame "gravity" pull — that made the window drift away from the
        // pointer and feel sticky / laggy compared with direct dragging.
        _aeroDocked = false;
        IReadOnlyList<Rect>? neighbors = _neighbors.Count > 0 ? _neighbors : null;
        Rect snapped = SnapSolver.Apply(proposed, neighbors, workArea, _snapTuning);
        _working = snapped;
        BeginDragAlpha();
        _committer.Submit(snapped, atUs);
    }

    private void ApplyResize(PointD position, long atUs, DragModifiers modifiers)
    {
        if ((_blocked & BlockedActions.Resize) != 0) return;
        PointD delta = position - _resizeStart;
        if (DragConstraints.LocksAxis(modifiers)) delta = DragConstraints.LockAxis(delta);
        Rect resized = LayoutSolver.Resize(_resizeBase, _intent.Edges, delta, _tuning.MinWindowWidth, _tuning.MinWindowHeight);
        resized = QuantizeResize(_resizeBase, resized, _intent.Edges);
        if (!DragConstraints.SuppressesSnap(modifiers))
        {
            Rect workArea = _snapshot.WorkAreaAt(position);
            IReadOnlyList<Rect>? neighbors = _neighbors.Count > 0 ? _neighbors : null;
            resized = SnapSolver.SnapResize(
                resized, _intent.Edges, workArea, _tuning.MinWindowWidth, _tuning.MinWindowHeight, _snapTuning, neighbors);
        }
        _working = resized;
        BeginDragAlpha();
        _committer.Submit(resized, atUs);
    }

    private Rect QuantizeResize(Rect original, Rect proposed, ResizeEdges edges) =>
        _resizeQuantizer is null ? proposed : _resizeQuantizer(original, proposed, edges);

    private void BeginDragAlpha()
    {
        if (!_tuning.Translucency.Dims || _opacity.IsActive(_windowId)) return;
        _appliedAlpha = _opacity.Begin(_windowId, _currentAlpha, _tuning.Translucency);
        AlphaBeginCount++;
    }

    private void EndDragAlpha()
    {
        if (!_opacity.TryEnd(_windowId, out int restored)) return;
        _appliedAlpha = restored;
        AlphaRestoreCount++;
    }

    private static bool Has(in DragStep step, DragEffect effect)
    {
        for (int i = 0; i < step.Effects.Count; i++)
        {
            if (step.Effects[i] == effect) return true;
        }
        return false;
    }
}
