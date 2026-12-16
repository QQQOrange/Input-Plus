namespace InputPlus.HoldDrag;

public enum DragPhase
{
    Idle = 0,
    HoldWait = 1,
    Armed = 2,
    Dragging = 3,
    Resizing = 4,
    Settled = 5,
}

public enum DragTrigger
{
    PointerDown = 0,
    HoldElapsed = 1,
    PointerMove = 2,
    PointerUp = 3,
    Cancel = 4,
}

public enum DragEffect
{
    None = 0,
    BeginWait,
    Arm,
    BeginDrag,
    ApplyMove,
    ApplyResize,
    Commit,
    Flush,
    Settle,
    Abort,
}

public sealed record DragStep(DragPhase Phase, IReadOnlyList<DragEffect> Effects);

/// <summary>
/// Hold-to-drag phase machine.  The two terminal paths - releasing the button
/// and cancelling - both emit Flush so any coalesced geometry is always
/// synchronously committed before the session ends.
/// </summary>
public sealed class DragSessionMachine
{
    private DragPhase _phase = DragPhase.Idle;

    public DragPhase Phase => _phase;

    public DragStep Dispatch(DragTrigger trigger)
    {
        switch (_phase)
        {
            case DragPhase.Idle:
                if (trigger == DragTrigger.PointerDown)
                {
                    _phase = DragPhase.HoldWait;
                    return Step(DragEffect.BeginWait);
                }
                return Stay();

            case DragPhase.HoldWait:
                switch (trigger)
                {
                    case DragTrigger.HoldElapsed:
                        _phase = DragPhase.Armed;
                        return Step(DragEffect.Arm);
                    case DragTrigger.PointerUp:
                    case DragTrigger.Cancel:
                        _phase = DragPhase.Idle;
                        return Step(DragEffect.Abort, DragEffect.Flush);
                    default:
                        return Stay();
                }

            case DragPhase.Armed:
                switch (trigger)
                {
                    case DragTrigger.PointerMove:
                        _phase = DragPhase.Dragging;
                        return Step(DragEffect.BeginDrag, DragEffect.ApplyMove);
                    case DragTrigger.PointerUp:
                    case DragTrigger.Cancel:
                        _phase = DragPhase.Idle;
                        return Step(DragEffect.Abort, DragEffect.Flush);
                    default:
                        return Stay();
                }

            case DragPhase.Dragging:
                switch (trigger)
                {
                    case DragTrigger.PointerMove:
                        return Step(DragEffect.ApplyMove);
                    case DragTrigger.PointerUp:
                        _phase = DragPhase.Settled;
                        return Step(DragEffect.Commit, DragEffect.Flush, DragEffect.Settle);
                    case DragTrigger.Cancel:
                        _phase = DragPhase.Settled;
                        return Step(DragEffect.Flush, DragEffect.Settle);
                    default:
                        return Stay();
                }

            case DragPhase.Resizing:
                switch (trigger)
                {
                    case DragTrigger.PointerMove:
                        return Step(DragEffect.ApplyResize);
                    case DragTrigger.PointerUp:
                        _phase = DragPhase.Settled;
                        return Step(DragEffect.Commit, DragEffect.Flush, DragEffect.Settle);
                    case DragTrigger.Cancel:
                        _phase = DragPhase.Settled;
                        return Step(DragEffect.Flush, DragEffect.Settle);
                    default:
                        return Stay();
                }

            case DragPhase.Settled:
                if (trigger == DragTrigger.PointerDown)
                {
                    _phase = DragPhase.HoldWait;
                    return Step(DragEffect.BeginWait);
                }
                return Stay();

            default:
                return Stay();
        }
    }

    /// <summary>Switch an active drag into resize mode (selected by the intent classifier).</summary>
    public DragStep EnterResize()
    {
        if (_phase != DragPhase.Dragging)
        {
            return Stay();
        }
        _phase = DragPhase.Resizing;
        return Step(DragEffect.ApplyResize);
    }

    public void Reset() => _phase = DragPhase.Idle;

    private DragStep Stay() => new(_phase, new[] { DragEffect.None });

    private DragStep Step(params DragEffect[] effects) => new(_phase, effects);
}

/// <summary>
/// Coalesces window geometry commits: updates arriving inside an 8 ms window
/// keep only the freshest rectangle and are committed together when the window
/// elapses (or immediately on Flush).
/// </summary>
public sealed class WindowCommitter
{
    public const long CoalesceWindowUs = 8000;

    private bool _hasPending;
    private Rect _pending;
    private long _windowStartUs;

    public Rect Committed { get; private set; }

    public int AppliedCount { get; private set; }

    public bool HasPending => _hasPending;

    public Rect Pending => _pending;

    public void Reset(Rect initial)
    {
        Committed = initial;
        _pending = initial;
        _hasPending = false;
        _windowStartUs = 0;
        AppliedCount = 0;
    }

    public bool Submit(Rect rect, long atUs)
    {
        if (!_hasPending)
        {
            _hasPending = true;
            _pending = rect;
            _windowStartUs = atUs;
        }
        else
        {
            _pending = rect;
        }
        if (atUs - _windowStartUs >= CoalesceWindowUs)
        {
            CommitPending();
            return true;
        }
        return false;
    }

    public bool Tick(long atUs)
    {
        if (_hasPending && atUs - _windowStartUs >= CoalesceWindowUs)
        {
            CommitPending();
            return true;
        }
        return false;
    }

    public bool Flush()
    {
        if (!_hasPending) return false;
        CommitPending();
        return true;
    }

    private void CommitPending()
    {
        Committed = _pending;
        _hasPending = false;
        AppliedCount++;
    }
}

/// <summary>
/// Bounded most-recently-used store of window rectangles keyed by window id,
/// replacing the fixed 30-slot ring.  Recording an existing id refreshes its
/// recency; inserting beyond 30 entries evicts the least recently used one.
/// </summary>
public sealed class WindowRestoreLedger
{
    public const int Capacity = 30;

    private readonly Dictionary<long, LinkedListNode<LedgerEntry>> _map = new();
    private readonly LinkedList<LedgerEntry> _order = new();

    public readonly record struct LedgerEntry(long WindowId, Rect Bounds, bool Maximized, bool Minimized, long Tick);

    public int Count => _map.Count;

    public void Record(long windowId, Rect bounds) => Record(windowId, RestoreEntry.Normal(bounds));

    public void Record(long windowId, RestoreEntry entry)
    {
        if (_map.TryGetValue(windowId, out LinkedListNode<LedgerEntry>? existing))
        {
            _order.Remove(existing);
        }
        LinkedListNode<LedgerEntry> node = _order.AddFirst(
            new LedgerEntry(windowId, entry.Original, entry.Maximized, entry.Minimized, entry.Tick));
        _map[windowId] = node;
        while (_order.Count > Capacity)
        {
            LinkedListNode<LedgerEntry> last = _order.Last!;
            _order.RemoveLast();
            _map.Remove(last.Value.WindowId);
        }
    }

    public bool TryRestore(long windowId, out Rect bounds)
    {
        if (TryRestoreEntry(windowId, out RestoreEntry entry))
        {
            bounds = entry.Original;
            return true;
        }
        bounds = default;
        return false;
    }

    public bool TryRestoreEntry(long windowId, out RestoreEntry entry)
    {
        if (_map.TryGetValue(windowId, out LinkedListNode<LedgerEntry>? node))
        {
            _order.Remove(node);
            _order.AddFirst(node);
            LedgerEntry value = node.Value;
            entry = new RestoreEntry(value.Bounds, value.Maximized, value.Minimized, value.Tick);
            return true;
        }
        entry = default;
        return false;
    }

    public bool Remove(long windowId)
    {
        if (!_map.TryGetValue(windowId, out LinkedListNode<LedgerEntry>? node)) return false;
        _order.Remove(node);
        _map.Remove(windowId);
        return true;
    }

    public IReadOnlyList<long> RecentIds()
    {
        var ids = new List<long>(_order.Count);
        for (LinkedListNode<LedgerEntry>? node = _order.First; node is not null; node = node.Next)
        {
            ids.Add(node.Value.WindowId);
        }
        return ids;
    }

    public void Clear()
    {
        _map.Clear();
        _order.Clear();
    }
}
