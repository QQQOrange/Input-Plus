using System.Collections.Generic;
using Host = InputPlus.Host;

namespace InputPlus.Core.HoldDrag;

/// <summary>几何泵要落地的一类窗口写入动作。</summary>
internal enum GeometryWriteKind
{
    /// <summary>按矩形移动 / 缩放窗口（拖动 / 缩放帧）。</summary>
    Move = 1,

    /// <summary>先移到目标显示器工作区，再最大化（自动再最大化）。</summary>
    Maximize = 2,

    /// <summary>还原窗口（自动再最大化一秒后还原）。</summary>
    Restore = 3,
}

/// <summary>一条已排定的窗口写入：动作、目标矩形（还原不用）、提交序号与入队顺序号。</summary>
internal readonly record struct GeometryWriteOp(
    GeometryWriteKind Kind,
    Host.PixelRect Rect,
    int Ordinal,
    long Sequence);

/// <summary>同一窗口一轮要落地的操作（按 <see cref="GeometryWriteOp.Sequence"/> 升序）与尾部透明度。</summary>
internal sealed record GeometryWriteBatch(
    nint Hwnd,
    IReadOnlyList<GeometryWriteOp> Ops,
    bool HasAlpha,
    byte Alpha);

/// <summary>
/// 几何泵待写队列（纯数据结构，不碰 Win32）：同一窗口的普通移动帧合并为最新一份，
/// 而移动 / 最大化 / 还原三类写入按**入队先后**排序落地。
///
/// 为什么要有顺序号：最大化与还原过去由钩子线程 / 计时器线程直接 <c>SetWindowPos</c> /
/// <c>ShowWindow</c>，泵线程却可能还在处理同一帧更早入队的普通矩形 —— 它晚一步写下去
/// 就把刚自动最大化的窗口又拉回普通矩形（之后几何同步处于冻结态，整场拖动都卡在那里）。
/// 全部走同一队列后，只有泵线程一个写者、且严格按入队顺序执行：先入队的移动帧先写，
/// 后入队的最大化最后落地；被后续最大化 / 还原追上的陈旧移动帧直接丢弃，省一次无谓写入。
/// </summary>
internal sealed class GeometryPumpQueue
{
    private sealed class Slot
    {
        public bool HasMove;
        public Host.PixelRect MoveRect;
        public int MoveOrdinal;
        public long MoveSequence;

        public bool HasMaximize;
        public Host.PixelRect MaximizeRect;
        public long MaximizeSequence;

        public bool HasRestore;
        public long RestoreSequence;

        public bool HasAlpha;
        public byte Alpha;
    }

    private readonly object _gate = new();
    private readonly Dictionary<nint, Slot> _slots = new();
    private long _sequence;

    /// <summary>是否还有待写内容（空队列为 false）。</summary>
    public bool HasPending
    {
        get
        {
            lock (_gate) return _slots.Count > 0;
        }
    }

    /// <summary>登记一帧窗口矩形（同窗口只保留最新一帧）。</summary>
    public void EnqueueMove(nint hwnd, Host.PixelRect rect, int ordinal)
    {
        lock (_gate)
        {
            Slot slot = SlotFor(hwnd);
            slot.HasMove = true;
            slot.MoveRect = rect;
            slot.MoveOrdinal = ordinal;
            slot.MoveSequence = ++_sequence;
        }
    }

    /// <summary>登记一次自动再最大化（工作区矩形 + 随后 <c>ShowWindow(SwMaximize)</c>）。</summary>
    public void EnqueueMaximize(nint hwnd, Host.PixelRect workArea)
    {
        lock (_gate)
        {
            Slot slot = SlotFor(hwnd);
            slot.HasMaximize = true;
            slot.MaximizeRect = workArea;
            slot.MaximizeSequence = ++_sequence;
        }
    }

    /// <summary>登记一次还原（<c>ShowWindow(SwRestore)</c>）。</summary>
    public void EnqueueRestore(nint hwnd)
    {
        lock (_gate)
        {
            Slot slot = SlotFor(hwnd);
            slot.HasRestore = true;
            slot.RestoreSequence = ++_sequence;
        }
    }

    /// <summary>登记一次透明度写入（同窗口只保留最新一份）。</summary>
    public void EnqueueAlpha(nint hwnd, byte alpha)
    {
        lock (_gate)
        {
            Slot slot = SlotFor(hwnd);
            slot.HasAlpha = true;
            slot.Alpha = alpha;
        }
    }

    /// <summary>
    /// 取出并清空每个窗口当前全部待写内容。每批里的操作按入队顺序升序排列；
    /// 移动帧若比之后入队的最大化 / 还原更旧，视为已被追上的陈旧帧而丢弃。
    /// </summary>
    public List<GeometryWriteBatch> DrainAll()
    {
        lock (_gate)
        {
            var batches = new List<GeometryWriteBatch>(_slots.Count);
            foreach (KeyValuePair<nint, Slot> pair in _slots)
            {
                Slot slot = pair.Value;
                long maxSequence = slot.HasMaximize ? slot.MaximizeSequence : 0;
                long restoreSequence = slot.HasRestore ? slot.RestoreSequence : 0;
                var ops = new List<GeometryWriteOp>(3);
                if (slot.HasMaximize)
                {
                    ops.Add(new GeometryWriteOp(GeometryWriteKind.Maximize, slot.MaximizeRect, 0, maxSequence));
                }
                if (slot.HasRestore)
                {
                    ops.Add(new GeometryWriteOp(GeometryWriteKind.Restore, default, 0, restoreSequence));
                }
                // 只有比其后所有最大化 / 还原都新的移动帧才值得落地：更旧的写了也会被盖掉。
                if (slot.HasMove
                    && slot.MoveSequence > maxSequence
                    && slot.MoveSequence > restoreSequence)
                {
                    ops.Add(new GeometryWriteOp(
                        GeometryWriteKind.Move, slot.MoveRect, slot.MoveOrdinal, slot.MoveSequence));
                }
                ops.Sort(static (a, b) => a.Sequence.CompareTo(b.Sequence));
                batches.Add(new GeometryWriteBatch(pair.Key, ops, slot.HasAlpha, slot.Alpha));
            }
            _slots.Clear();
            return batches;
        }
    }

    private Slot SlotFor(nint hwnd)
    {
        if (!_slots.TryGetValue(hwnd, out Slot? slot))
        {
            slot = new Slot();
            _slots[hwnd] = slot;
        }
        return slot;
    }
}
