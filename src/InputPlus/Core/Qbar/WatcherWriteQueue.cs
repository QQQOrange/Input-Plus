using System;
using System.Collections.Generic;
using System.Threading;

namespace InputPlus.Core.Qbar;

/// <summary>
/// F06：目录监视批次的**单消费者写队列**。
///
/// 为什么要有它：<c>Watcher.Flush()</c> 原来在监视线程上**同步**调 <c>_onBatch</c>
/// （→ OnWatcherBatch → Upsert/Delete/DeletePrefix → tantivy 提交）。慢的 <c>_onBatch</c>
/// 直接把监视线程按在那里 —— 期间目录变更全部积压在内核缓冲里，溢出就丢事件
/// （ErrorNotifyEnumDir）。这个"慢回调把上游卡死"的教训和 LowLevelHooksTimeout 同源。
///
/// 语义（一条条都对应自检断言）：
///   · 单后台线程按 FIFO 取（同一批里的增/删顺序不重排，批与批之间也保序）；
///   · 每个入队项带 (token, generation)：出队时按 <see cref="QbarIndex.IsRoundStale"/> 判过期 → 丢弃并计数；
///     —— 这一条同时保证 <c>QbarIndex.Stop()</c> 之后排队的旧批次**不会**落进已关闭的索引；
///   · 溢出：队列超过 <see cref="MaxPending"/> 条时丢**最旧**的整批（保最新），计数 + 触发该批的兜底
///     （它自己带的 Fallback 委托 = 那个根整棵重扫，丢掉的条目在重扫里补回来）；
///   · 处理抛异常：吞掉 + 限流日志（不打断后续条目）；
///   · 空闲即退出线程（不常驻）；下次入队再拉起。
/// </summary>
internal static class WatcherWriteQueue
{
    /// <summary>队列里的一条：一批变更 + 它属于哪一轮（代次闸用）+ 谁来处理 + 溢出时怎么兜底。</summary>
    internal readonly record struct Item(
        WatcherBatch Batch,
        CancellationToken Token,
        int Generation,
        Action<WatcherBatch> Handler,
        Action? Fallback = null);

    /// <summary>队列上限（批数）。64 批 × 4096 项已经是极端情况；再堆就该让重扫兜底而不是吃内存。</summary>
    private const int MaxPending = 64;

    /// <summary>自检用：上限值（断言"超 MaxPending 丢最旧"要拿得到它）。</summary>
    internal const int MaxPendingForTest = MaxPending;

    private static readonly object Gate = new();
    private static readonly Queue<Item> Queue = new();
    private static Thread? _worker;

    /// <summary>正在处理中的条数（0/1）。只在 Gate 内读写。</summary>
    private static int _processing;

    private static int _droppedOldest;
    private static int _droppedStale;
    private static int _handled;
    private static int _failed;

    internal static int DroppedOldestForTest => Volatile.Read(ref _droppedOldest);
    internal static int DroppedStaleForTest => Volatile.Read(ref _droppedStale);
    internal static int HandledForTest => Volatile.Read(ref _handled);
    internal static int FailedForTest => Volatile.Read(ref _failed);

    /// <summary>队列里还有几条（自检用）。</summary>
    internal static int PendingForTest
    {
        get { lock (Gate) return Queue.Count; }
    }

    /// <summary>消费线程是否还活着（自检用：空闲后应当退出，不常驻）。</summary>
    internal static bool WorkerAliveForTest
    {
        get { lock (Gate) return _worker != null && _worker.IsAlive; }
    }

    /// <summary>
    /// 入队。**永不阻塞、不抛异常**（在监视线程上调，它一慢就丢事件）。
    /// </summary>
    internal static void Enqueue(Item item)
    {
        List<Action>? fallbacks = null;
        lock (Gate)
        {
            if (Queue.Count >= MaxPending)
            {
                /* 溢出：丢最旧的整批（保最新）。丢掉的那批里的变更靠它自己的 Fallback
                 * （= 那个根整棵重扫）补回来。 */
                Item dropped = Queue.Dequeue();
                _droppedOldest++;
                if (dropped.Fallback != null) (fallbacks ??= new List<Action>(1)).Add(dropped.Fallback);
            }

            Queue.Enqueue(item);

            if (_worker == null || !_worker.IsAlive)
            {
                _worker = new Thread(DrainLoop) { IsBackground = true, Name = "InputPlus.QbarWatcherWrite" };
                _worker.Start();
            }
        }

        if (fallbacks != null)
        {
            CoreLog.Warn("目录监视写队列溢出：丢弃最旧的批次，已交由整根重扫兜底");
            foreach (Action fallback in fallbacks)
            {
                try { fallback(); }
                catch (Exception ex) { CoreLog.Swallow(ex, "目录监视写队列溢出兜底"); }
            }
        }
    }

    private static void DrainLoop()
    {
        while (true)
        {
            Item item;
            lock (Gate)
            {
                if (Queue.Count == 0)
                {
                    _worker = null;         // 空闲退出：不常驻线程
                    Monitor.PulseAll(Gate);
                    return;
                }
                item = Queue.Dequeue();
                _processing = 1;
            }

            try
            {
                if (QbarIndex.IsRoundStale(item.Token, item.Generation))
                {
                    /* 过期代次：这一批属于上一轮（或已被清空的）索引 —— 绝不能落进去。 */
                    Interlocked.Increment(ref _droppedStale);
                }
                else
                {
                    item.Handler(item.Batch);
                    Interlocked.Increment(ref _handled);
                }
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _failed);
                /* 高频路径：限流。批次处理失败不该刷屏（同一条键只出一条）。 */
                CoreLog.WarnOnce("qbar-write-queue-handler", "处理目录变更批次失败：" + ex.Message);
            }
            finally
            {
                lock (Gate)
                {
                    _processing = 0;
                    if (Queue.Count == 0) Monitor.PulseAll(Gate);
                }
            }
        }
    }

    /// <summary>
    /// 等队列排空（队列空 **且** 没有正在处理的那条）。自检用。
    /// 返回 false = 超时。
    /// </summary>
    internal static bool WaitIdle(int timeoutMs)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        lock (Gate)
        {
            while (Queue.Count > 0 || _processing != 0)
            {
                long remain = deadline - Environment.TickCount64;
                if (remain <= 0) return false;
                Monitor.Wait(Gate, (int)Math.Min(remain, 50));
            }
            return true;
        }
    }
}
