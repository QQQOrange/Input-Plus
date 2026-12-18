using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace InputPlus.Core.Qbar;

/// <summary>
/// 实时增量：每个根目录一个 <c>ReadDirectoryChangesW</c> 监视线程。
///
/// 为什么用这个 API 而不是轮询：轮询要么慢（间隔大）要么贵（整棵树的 mtime 对比），
/// 而"新建一个文件 2 秒内能搜到"是硬要求。ReadDirectoryChangesW 是内核在变更发生时
/// 往缓冲区里写记录，平时一个字节的代价都没有。
///
/// 三种失败必须处理，否则增量会静默失效：
///   · 缓冲区溢出（一次变更太多）→ 内核返回 ERROR_NOTIFY_ENUM_DIR，这一批记录不完整，
///     只能把这个根整棵重扫（交给 <c>QbarIndex</c>）；
///   · 句柄失效（盘被拔 / 权限变了）→ 同上，并且记状态；
///   · 根目录打不开句柄（网络盘 / 权限）→ 该根退化成 30 秒 mtime 轮询。
/// </summary>
internal static class QbarIndexWatcher
{
    private const int BufferBytes = 64 * 1024;
    /* 250ms → 1500ms：这个间隔直接决定"每秒提交几次索引"。
     * 250ms 时，任何持续写入的目录都会让索引每秒提交数次，而每次提交都要合并段；
     * 合并占满一个核之后，手势采样、钩子回调、滚动帧就都跟着卡。 */
    private const int DebounceMs = 1500;
    private const int MaxBatch = 4096;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(30);

    /* ── 读变更失败的分类（判据是纯函数 Decide，自检逐格钉住）──────────────
     *
     * 为什么需要分类而不是"失败就重扫、重扫完再退"：三种失败的**处置完全不同**，
     * 混在一起就必然错一种（见 Decide 的注释）。
     */
    private const int ErrorNotifyEnumDir = 1022;      // 缓冲溢出：内核丢了一段记录
    private const int ErrorOperationAborted = 995;     // 读被中断（句柄正在关 / 盘走了）
    private const int ErrorInvalidHandle = 6;          // 句柄已经废了
    private const int ErrorIoPending = 997;            // F02：异步读正常进入"进行中"（不是失败）
    private const int ErrorUnexpected = -1;            // 自造：等待本身失败（不属于上面任何一档错误码）
    private const int MaxConsecutiveFailures = 5;      // 其它错误连续几次就认输
    private const uint InfiniteWait = 0xFFFFFFFF;      // WaitForMultipleObjects 的 INFINITE
    private const uint WaitObject0 = 0;                // 第 0 个句柄（io 完成事件）被激活
    private const uint WaitFailed = 0xFFFFFFFF;        // WaitForMultipleObjects 自己失败
    private const int BackoffBaseMs = 1000;
    private const int BackoffCapMs = 30_000;
    /// <summary>
    /// 两次"溢出重扫"之间至少隔这么久。
    ///
    /// 为什么需要：老代码溢出一次就 `return`（线程死掉，症状是"永远不实时"）；
    /// 改成接着读之后，**持续高速churn**的目录（解压、编译、同步盘）可能反复溢出，
    /// 每轮都 `_onDirty` → 整根重扫。重扫比一次 64KB 读取贵几个数量级，
    /// 不设间隔就会从"不实时"变成"把机器拖死"。
    /// </summary>
    internal const int RescanMinIntervalMs = 500;

    /// <summary>
    /// 这一次读失败要不要真的发一次"整根重扫"（限速判据）。纯函数，自检逐格钉住。
    ///
    /// 只有溢出（<see cref="WatcherRecovery.Rescan"/>）需要限速：其余三种本身低频
    /// 或自带退避，限速只会让"句柄坏了"多等半秒。`lastRescanTick == 0` 单独判一条
    /// 是为了把"限速不能吃掉第一次"写成事实 —— 只靠减法的话，开机后 500ms 内
    /// 的那一次溢出会被算成"间隔不够"而跳过（`TickCount64` 从 0 起算）。
    /// </summary>
    internal static bool ShouldRescanNow(WatcherRecovery what, long nowTick, long lastRescanTick)
        => what != WatcherRecovery.Rescan
           || lastRescanTick == 0
           || nowTick - lastRescanTick >= RescanMinIntervalMs;

    /// <summary>
    /// F02 判据：这一次 <c>Degrade</c> 要不要计入全局"不实时"计数。
    ///
    /// 已经请求停止（<c>Stop()</c> 置位）之后记的"降级"只是"被我们打断"的收尾，
    /// 不是真的降级 —— 计进去的后果是 StopAll 之后状态字符串永久挂着"1 个根不实时"，
    /// 排查"文件搜不到"时这句话会把方向带偏。
    /// </summary>
    internal static bool DegradeCounts(bool stopRequested, bool alreadyCounted)
        => !stopRequested && !alreadyCounted;

    /// <summary>读变更失败之后该干什么。</summary>
    internal enum WatcherRecovery
    {
        /// <summary>句柄还好，只有这一批不可信：整根重扫之后接着读。</summary>
        Rescan = 0,
        /// <summary>句柄/缓冲废了：关掉重开，接着读。</summary>
        Reopen = 1,
        /// <summary>说不清的错误：退避之后重试。</summary>
        Backoff = 2,
        /// <summary>连续失败到顶：停掉这个根的监视线程（状态里写明原因）。</summary>
        Stop = 3,
    }

    /// <summary>
    /// 读变更失败 → 下一步动作。纯函数，自检直接钉真值表。
    ///
    /// 为什么 1022（溢出不等于句柄坏）：内核把 64KB 缓冲塞满了，它丢的只是**这一段**
    /// 记录，句柄完全正常。整根重扫把状态补回来，然后必须**接着读** ——
    /// 以前这里 `return`，等于"溢出一次就永久不再实时"，而状态还写着"全部实时"。
    ///
    /// 为什么 995/6 要重开：同步 `ReadDirectoryChangesW` 拿到 995 说明这次读取的
    /// 上下文没了（句柄被关、盘被拔、权限被改），同一句柄再读只会立刻返回同一个错误。
    ///
    /// 为什么其它错误要退避而不是立刻重试：网络盘掉线时立刻重试就是满速自旋，
    /// 而这个线程和索引提交是同一台机器上的邻居 —— 一自旋就把别处拖慢。
    /// </summary>
    internal static WatcherRecovery Decide(int err, int consecutiveFails)
    {
        switch (err)
        {
            case ErrorNotifyEnumDir: return WatcherRecovery.Rescan;
            case ErrorOperationAborted:
            case ErrorInvalidHandle: return WatcherRecovery.Reopen;
            default:
                /* consecutiveFails = 已经连续失败的次数（这一次还没算进去）。 */
                return consecutiveFails + 1 >= MaxConsecutiveFailures
                    ? WatcherRecovery.Stop
                    : WatcherRecovery.Backoff;
        }
    }

    /// <summary>
    /// 第 n 次（从 0 起）退避等多久：1s → 2s → 4s → 8s → 16s → 30s 封顶。
    /// 纯函数，自检钉住两端与封顶（写错一格就是"退避 0ms"= 满速自旋）。
    /// </summary>
    internal static int BackoffMsFor(int consecutiveFails)
    {
        if (consecutiveFails <= 0) return BackoffBaseMs;
        long ms = (long)BackoffBaseMs << Math.Min(consecutiveFails, 5);
        return (int)Math.Min(ms, BackoffCapMs);
    }

    /// <summary>
    /// 一条 <c>ReadDirectoryChangesW</c> 记录该怎么落进批次。纯函数，自检逐格钉住。
    ///
    /// 字段含义：
    ///   · <c>Upsert</c> —— 这条路径要（重新）写进索引（它现在存在）；
    ///   · <c>DeleteExact</c> —— 这条路径**自己**那条记录要删掉；
    ///   · <c>DeletePrefix</c> —— 这条路径**底下所有条目**要删掉；
    ///   · <c>ExpandChildren</c> —— 还在盘上、可以枚举子树来补齐（只有"新增/改名的新名"能这么做）。
    ///
    /// ★ TD-10：`RENAMED_OLD_NAME` / `REMOVED` 两档改成"精确删 + 前缀删"，**不再**枚举子树。
    /// 旧代码在旧路径上调 `ExpandChildren` 想补齐旧子树 —— 而那条路径在记录到手时**已经不存在了**
    /// （改名/删除已经发生），`Directory.Exists` 恒为假，于是恒返回空：目录那条记录被删掉，
    /// 底下所有文件的记录留在索引里、路径还是旧的。用户搜得到、点开是"文件不存在"。
    ///
    /// 为什么 `REMOVED` 也一律按"可能是个目录"处理：这一档里拿不到 isDir
    /// （事件到手时路径已经没了，`GetFileAttributes` 也问不出来），而无条件多发一次前缀删除的
    /// 代价只是**一次空区间查询**（词条字典上 seek 一下，微秒级）；反过来的代价是
    /// "删掉一个非空目录之后整棵子树留在索引里"，也就是这条缺陷本身。
    /// 局限写在这里，不藏起来：
    ///   · 删掉/改名一个普通**文件**时，我们也会发一条 `d:\dir\file.txt\` 的前缀删除 ——
    ///     它只会命中"有人在这个文件名下建了目录"这种极端交错，那时那个目录里的文件
    ///     本来也该由它自己的 ADDED 记录补回来；
    ///   · 目录**自己**那条记录不在前缀区间里（它不带尾部分隔符），所以两条必须成对发。
    /// </summary>
    internal static (bool Upsert, bool DeleteExact, bool DeletePrefix, bool ExpandChildren) Plan(int action)
    {
        switch (action)
        {
            case FileActionAdded:
            case FileActionModified:
            case FileActionRenamedNewName:
                return (true, false, false, true);
            case FileActionRemoved:
            case FileActionRenamedOldName:
                return (false, true, true, false);
            default:
                /* 没见过的动作码（内核将来加档 / 缓冲区错位）：什么都不做，
                 * 比"猜一个处置"安全 —— 猜错就是静默删掉或静默写脏。 */
                return (false, false, false, false);
        }
    }

    /// <summary>FILE_ACTION_* 的数值（缓冲区里读出来的就是这几格，故意不引枚举）。</summary>
    internal const int FileActionAdded = 1;
    internal const int FileActionRemoved = 2;
    internal const int FileActionModified = 3;
    internal const int FileActionRenamedOldName = 4;
    internal const int FileActionRenamedNewName = 5;

    private static readonly List<Watcher> Watchers = new();
    private static readonly object Gate = new();
    private static volatile string _status = "未启动";

    /// <summary>当前"不实时"的根数（>0 时状态字符串必须把原因带上）。</summary>
    private static int _degraded;

    /// <summary>最近一个进入"不实时"状态的根 + 原因（给状态字符串用）。</summary>
    private static volatile string _degradedReason = "";

    /// <summary>
    /// 实时监视的状态。
    ///
    /// ★ 2026-12-16：`_status` 是 Start 那一刻的快照，而某个根的线程可能在那之后
    /// 退化成轮询、退避重试或直接停掉 —— 那些时候状态还写着"全部实时"，
    /// 而"新建的文件搜不到"正是用户唯一能感知的症状，也是最会被这句话带偏的地方。
    /// 所以这里把降级计数拼在后面。**不拿 Gate 锁**：界面线程会高频调用它，
    /// 而 `Start` 持着 Gate 在 `WaitArmed` 上等，最长 N×2 秒。
    /// </summary>
    internal static string StatusText
    {
        get
        {
            int degraded = Volatile.Read(ref _degraded);
            if (degraded == 0) return _status;
            return _status + "；" + degraded + " 个根不实时（" + _degradedReason + "）";
        }
    }

    internal static void Start(string[] roots, CancellationToken token,
        Action<WatcherBatch> onBatch, Action<string> onDirty, int generation = 0)
    {
        lock (Gate)
        {
            StopAllLocked();
            foreach (string root in roots)
            {
                var watcher = new Watcher(root, token, onBatch, onDirty, generation);
                Watchers.Add(watcher);
                watcher.Start();
                /* 等它把句柄打开再返回：这样"StartWatchers 之后"再发生的变化一条都不会丢。
                 * 超时（网络盘/慢盘）也放行 —— 那种情况本来就走轮询兜底。 */
                watcher.WaitArmed(2000);
            }
            _status = $"{Watchers.Count} 个根目录正在监视（{DescribeFallbacks()}）";
        }
    }

    /// <summary>
    /// F02/F06：把监视批次的落库交给**单一写线程**（见 <see cref="WatcherWriteQueue"/>）。
    ///
    /// 自检用：等队列排空。批次不再在监视线程上同步落库，于是"喂一批 → 断言索引里有"
    /// 之间必须等这一下。
    /// </summary>
    internal static bool WaitWriteQueueIdleForTest(int timeoutMs) => WatcherWriteQueue.WaitIdle(timeoutMs);

    /// <summary>F02：全局"不实时"的根数（自检用；<see cref="StatusText"/> 读的是同一个值）。</summary>
    internal static int DegradedForTest => Volatile.Read(ref _degraded);

    internal static void StopAll()
    {
        lock (Gate) StopAllLocked();
    }

    private static void StopAllLocked()
    {
        foreach (Watcher w in Watchers) w.Stop();
        Watchers.Clear();
        _status = "已停止";
    }

    private static string DescribeFallbacks()
    {
        int polling = 0;
        lock (Gate)
        {
            foreach (Watcher w in Watchers) if (w.IsPolling) polling++;
        }
        int degraded = Volatile.Read(ref _degraded);
        if (polling == 0 && degraded == 0) return "全部实时";
        var parts = new List<string>();
        if (polling != 0) parts.Add(polling + " 个退化为 30 秒轮询");
        /* 停掉/退避中的根必须出现在状态里，否则"增量不实时"在界面上是隐形的。 */
        if (degraded != 0) parts.Add(degraded + " 个不实时（" + _degradedReason + "）");
        return string.Join("，", parts);
    }

    // ─────────────────────────── 单个根 ───────────────────────────

    private sealed class Watcher
    {
        private readonly string _root;
        private readonly CancellationToken _token;
        private readonly Action<WatcherBatch> _onBatch;
        private readonly Action<string> _onDirty;
        private readonly int _generation;
        private readonly Thread _thread;

        /// <summary>
        /// 停止信号。
        ///
        /// F02：从 <c>ManualResetEventSlim</c> 换成 <c>ManualResetEvent</c> —— 后者有真正的
        /// 内核句柄，能进 <c>WaitForMultipleObjects([io 完成, 停止])</c>，于是"停止请求"能
        /// **叫醒**卡在目录读上的监视线程（以前同步 ReadDirectoryChangesW 睡着，Stop 只能
        /// 干等 Join(500) 超时，那 500ms 是白等的）。
        /// 不显式 Dispose：Stop() 可能正从别的线程 Set 它，Dispose 会竞态；它的
        /// SafeWaitHandle 有终结器，随对象一起回收。
        /// </summary>
        private readonly ManualResetEvent _stop = new(false);
        private readonly List<string> _upsert = new();
        private readonly List<string> _deleted = new();

        /// <summary>
        /// 要按**目录前缀**删整棵子树的路径（TD-10）。
        ///
        /// 为什么单开一个列表：它与 <see cref="_deleted"/> 是两个不同的删除动作
        /// （精确一条 vs 一整棵），混在一起下游每次都得判"这一项是路径还是前缀"，
        /// 判错的代价是"删不掉子树"或"误删一整棵树"。判据在 <see cref="Plan"/>（纯函数）。
        /// </summary>
        private readonly List<string> _deletedPrefixes = new();

        private DateTime _lastFlush = DateTime.UtcNow;
        private volatile bool _polling;

        /// <summary>最后一次读取失败的 Win32 错误码（0 = 至今没失败过）。</summary>
        private int _lastError;

        /// <summary>
        /// 上一次"溢出重扫"的时刻（`Environment.TickCount64`）。
        ///
        /// 只给 <see cref="RescanMinIntervalMs"/> 的限速用：0 表示还没重扫过，
        /// 所以第一次溢出一定重扫（不能让限速把"第一次"也吃掉）。
        /// </summary>
        private long _lastRescanTick;

        /// <summary>
        /// 这个根的人话状态。
        ///
        /// 为什么每个根各记一份：以前只有**全局**一句 `_status`，而且只在 Start 里写一次 ——
        /// 于是某个根早就停了（线程退出 / 退化成轮询），那句状态还骄傲地写着"全部实时"。
        /// 排查"新建的文件搜不到"时，这句话会把方向带偏到索引本身。
        /// </summary>
        private volatile string _health = "正常";

        /// <summary>这个根现在能不能指望（诊断用）。</summary>
        internal string HealthOf() => _health;

        /// <summary>最后一次读取失败的 Win32 错误码（0 = 至今没失败过；诊断用）。</summary>
        internal int LastErrorCode => _lastError;

        /// <summary>
        /// 这个根的"不实时"是否已经记进全局计数（0/1，用 <see cref="Interlocked.Exchange{T}"/>
        /// 翻转，保证**每个根恰好加一次、恰好减一次**）。
        ///
        /// 为什么不用 bool：`Degrade` 跑在监视线程上，而 `Stop()` 会在 `Join(500)` 之后
        /// 从别的线程调 `Recover()` —— Join 超时的时候两条线程真的会同时在这里。
        /// 普通 bool 的读-改-写在那时既不互斥也不可见，计数就会多减一次，
        /// 状态字符串于是印出"-1 个根不实时"。
        /// </summary>
        private int _degradedCounted;

        // ── F02：异步（overlapped）读要用的内核对象 ────────────────────────────

        /// <summary>io 完成事件（CreateEventW，手动重置）。每次发起读之前 ResetEvent。</summary>
        private IntPtr _ioEvent;

        /// <summary>
        /// 固定在**非托管堆**上的 OVERLAPPED（<see cref="RawOverlapped"/>）。
        ///
        /// 为什么不能用托管对象/栈上的地址：内核在 I/O 完成之前一直持有这个指针，
        /// GC 一搬或者栈帧一退，内核就回写到野内存里（静默损坏 / 蓝屏级）。
        /// 所以 AllocHGlobal 一次、与句柄同生命周期，只在 <see cref="ReleaseIoResources"/> 里释放。
        /// </summary>
        private IntPtr _ovlPtr;

        /// <summary>WaitForMultipleObjects 的句柄数组：[0]=io 完成事件，[1]=停止信号。建一次复用。</summary>
        private IntPtr[]? _waitHandles;

        /// <summary>
        /// F02：这一次 <c>Degrade</c> 要不要计入全局"不实时"计数。
        ///
        /// 已经请求停止（<c>Stop()</c> 置位）之后记的"降级"只是"被我们打断"的收尾，
        /// 不是真的降级 —— 计进去的后果是 StopAll 之后状态字符串永久挂着"1 个根不实时"，
        /// 排查"文件搜不到"时这句话会把方向带偏。
        /// </summary>
        private void Degrade(string reason)
        {
            _health = reason;
            bool stopRequested = _stop.WaitOne(0);
            bool alreadyCounted = Volatile.Read(ref _degradedCounted) != 0;
            if (!QbarIndexWatcher.DegradeCounts(stopRequested, alreadyCounted)) return;
            if (Interlocked.Exchange(ref _degradedCounted, 1) == 1) return;
            _degradedReason = _root + "：" + reason;
            Interlocked.Increment(ref _degraded);
        }

        /// <summary>恢复实时：把计数撤回来（重复调用无副作用）。</summary>
        private void Recover()
        {
            if (Interlocked.Exchange(ref _degradedCounted, 0) == 0) return;
            _health = "正常";
            Interlocked.Decrement(ref _degraded);
        }

        internal Watcher(string root, CancellationToken token, Action<WatcherBatch> onBatch, Action<string> onDirty, int generation)
        {
            _root = root;
            _token = token;
            _onBatch = onBatch;
            _onDirty = onDirty;
            _generation = generation;
            _thread = new Thread(Run) { IsBackground = true, Name = "qbar-watch:" + root };
        }

        internal bool IsPolling => _polling;

        /// <summary>
        /// 监视线程**已经把句柄打开**（或已经退化到轮询）。
        ///
        /// 为什么要等这一下：Start() 只是把线程拉起来，CreateFileW 还没跑完之前
        /// 发生的变更内核不会补发 —— 启动那一两百毫秒里新建的文件于是要等 6 小时校准
        /// 才能搜到。--index-status --increment-check 实测过这个窗口（新建后可见=否）。
        /// </summary>
        private readonly ManualResetEventSlim _arming = new(false);

        internal bool WaitArmed(int timeoutMs) => _arming.Wait(timeoutMs);

        internal void Start() => _thread.Start();

        internal void Stop()
        {
            /* F02：先叫醒内核等待（WaitForMultipleObjects），再叫醒可能正等退避/轮询的
             * 那边（_stop.Wait）—— 两个走的是同一个 _stop，Set 一次两边都醒。
             * 结果是"停止请求 → 取消在途读 → 线程从循环里出来"，线程真的退出，
             * Join 不再吃满 500ms 的空等。 */
            _stop.Set();
            try { _thread.Join(500); } catch { }
            /* F02：**不在这里** Recover —— 线程自己退出时（Run 的 finally）恰好结清一次。
             * 在这里减的话，Join 超时（线程还活着、稍后还会自己退出）就会减两遍。 */
        }

        private void Run()
        {
            try { RunCore(); }
            catch (Exception ex)
            {
                CoreLog.Swallow(ex, "目录监视");
                /* 线程没了 = 这个根不再实时。以前这里只 _onDirty 一下就结束，
                 * 状态字符串没有任何变化 —— "增量悄悄停了"就是这么发生的。 */
                Degrade("监视线程异常退出");
                _onDirty(_root);
            }
            finally
            {
                /* F02：线程退出时**恰好一次**把自己那一票"不实时"结清
                 * （Recover 内部有 counted 门控，重复调用是无副作用的空操作）。 */
                Recover();
                ReleaseIoResources();
            }
        }

        private void RunCore()
        {
            SafeFileHandle handle = OpenRoot();
            if (handle.IsInvalid)
            {
                handle.Dispose();
                _polling = true;
                _arming.Set();
                PollLoop();
                return;
            }

            _arming.Set();
            var buffer = new byte[BufferBytes];
            GCHandle bufferPin = default;
            bool ioPending = false;
            int fails = 0;
            try
            {
                /* 读缓冲要交给内核异步写 → 必须**钉住**（GCHandle Pinned），否则 GC 搬一下就写野了。
                 * 只在读循环活着的这段时间钉，finally 里一定放开。 */
                bufferPin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
                IntPtr bufPtr = bufferPin.AddrOfPinnedObject();
                EnsureIoResources();

                while (!_token.IsCancellationRequested && !_stop.WaitOne(0))
                {
                    /* F02：一次"发起读 + 等完成（或被停止叫醒）"。
                     * 返回 false = 收到停止请求（在途读已取消并等它落地）→ 直接收尾。 */
                    if (!ReadOnce(handle, bufPtr, ref ioPending, out bool ok, out int bytes, out int err))
                        break;

                    if (!ok)
                    {
                        _lastError = err;

                        /* ★ 2026-12-16：这里以前是 `return` —— 溢出一次，这条根的
                         * 监视线程就**永久消失**，而 Start() 里已经写好的状态还停在
                         * "全部实时"，任何 API 都看不出来。用户看到的是"新建的文件
                         * 永远搜不到、改了名也搜不到，重启才好"，而日志一片安静。
                         * 现在按错误类型分三种处理，判据在 Decide（纯函数，自检钉死）。 */
                        WatcherRecovery what = Decide(err, fails);

                        /* 这一批不可信 → 整根重扫（溢出时缓冲里的记录是残缺的）。
                         *
                         * 溢出这一种要**限速**：持续高速 churn 的目录（解压、编译、
                         * 同步盘）会反复溢出，每轮都 `_onDirty` → 整根重扫比一次
                         * 64KB 读取贵几个数量级，不设间隔就会从"不实时"变成"把机器
                         * 拖死"（见 RescanMinIntervalMs 的注释）。被限掉的那一次不用
                         * 补：下一次读取仍会溢出/仍有变更，重扫迟早发生一次。
                         * 判据在 ShouldRescanNow（纯函数，自检钉死）。 */
                        long nowTick = Environment.TickCount64;
                        if (ShouldRescanNow(what, nowTick, _lastRescanTick))
                        {
                            _lastRescanTick = nowTick;
                            _onDirty(_root);
                        }
                        if (what == WatcherRecovery.Rescan)
                        {
                            /* 缓冲溢出：句柄是好的，只有这一批不可信。重扫之后接着读。 */
                            fails = 0;
                            continue;
                        }
                        if (what == WatcherRecovery.Reopen)
                        {
                            fails = 0;
                            /* 重开前把旧句柄关干净（**唯一**关句柄路径：先取消在途读、等它落地，再关）。 */
                            handle = ReopenRoot(handle, ioPending);
                            ioPending = false;
                            if (handle.IsInvalid)
                            {
                                /* 重开也失败（盘拔了 / 权限变了）：退化成轮询，
                                 * 这是既有语义（见类注释第三条）。
                                 * 这里**不**调 Degrade：`_polling` 已经会在状态里报
                                 * "N 个退化为 30 秒轮询"，再记一次就是同一个事实说两遍。 */
                                _polling = true;
                                CoreLog.Warn($"[索引] 目录句柄重开失败（{_root}，错误 {err}）：退化为 30 秒轮询");
                                _arming.Set();
                                PollLoop();
                                return;
                            }
                            /* 缓冲重置：上一次的残余记录不能被下一次读当成新变更。 */
                            Array.Clear(buffer, 0, buffer.Length);
                            Recover();
                            continue;
                        }
                        if (what == WatcherRecovery.Backoff)
                        {
                            fails++;
                            Degrade($"读取失败 {fails} 次（错误 {err}），退避重试中");
                            int waitMs = BackoffMsFor(fails - 1);
                            CoreLog.Warn($"[索引] 目录监视读取失败（{_root}，错误 {err}，连续 {fails} 次）：{waitMs}ms 后重试");
                            /* 用 _stop.WaitOne 而不是 Thread.Sleep：停止请求要能立刻生效，
                             * 否则 StopAll 会卡在退避里（最长 30 秒）。 */
                            if (_stop.WaitOne(waitMs)) break;
                            continue;
                        }

                        /* 到顶：记明白原因再退出，别让状态停在"全部实时"。 */
                        Degrade($"已停止（连续 {fails + 1} 次读取失败，最后错误 {err}）");
                        CoreLog.Error($"[索引] 目录监视停止（{_root}，错误 {err}）：这个根的增量更新不再实时，" +
                                       $"只能靠整根重扫 / 6 小时校准兜底");
                        return;
                    }

                    fails = 0;
                    /* 读成功一次就把"不实时"的标记撤掉：退避重试的常见结局是自愈
                     * （网络盘短暂掉线、盘符被占用），状态字符串必须跟着回来。 */
                    Recover();
                    if (bytes == 0) continue;

                    Parse(buffer, bytes);
                    if (DateTime.UtcNow - _lastFlush >= TimeSpan.FromMilliseconds(DebounceMs)
                        || _upsert.Count + _deleted.Count + _deletedPrefixes.Count >= MaxBatch)
                        Flush();
                }
            }
            finally
            {
                /* ★ Flush 必须在 finally：以前它在循环后面，而 `return`（溢出/句柄失效）
                 * 和异常两条路都会跳过去 —— 已经解析出来、还没到 1500ms 去抖窗口的条目
                 * 就这么丢了，而且丢的正是"出事前最后那几次变更"，最该被索引的那些。 */
                Flush();
                CloseRoot(handle, ioPending);
                if (bufferPin.IsAllocated) bufferPin.Free();
            }
        }

        /// <summary>
        /// F02：发起一次异步目录读，并等"读完成"或"停止请求"（<c>WaitForMultipleObjects</c>）。
        ///
        /// 返回 false = 收到停止请求（在途读已取消、并已等到它落地），调用方应当退出循环。
        /// 返回 true 时 <paramref name="ok"/>/<paramref name="bytes"/>/<paramref name="err"/> 是这次读的结果。
        /// </summary>
        private bool ReadOnce(SafeFileHandle handle, IntPtr bufPtr, ref bool ioPending,
            out bool ok, out int bytes, out int err)
        {
            ok = false;
            bytes = 0;
            err = 0;

            IntPtr h = handle.DangerousGetHandle();

            /* 每一轮发起新读之前：清 io 完成事件、把 OVERLAPPED 复位（hEvent 重新填上）。
             * 不复位 InternalLow/High 的话内核会以为上一次的完成状态还算数。 */
            Native.ResetEvent(_ioEvent);
            ResetOverlapped();

            bool started = Native.ReadDirectoryChangesW(h, bufPtr, BufferBytes, true, NotifyFilter,
                IntPtr.Zero, _ovlPtr, IntPtr.Zero);
            if (!started)
            {
                int err0 = Marshal.GetLastWin32Error();
                if (err0 != ErrorIoPending)
                {
                    /* 立即失败（句柄已废 / 盘走了 / 参数不对）：交给 Decide 处置，与异步失败同一条路。 */
                    err = err0;
                    return true;
                }
                /* 997 = 正常：请求已经排队，完成时 io 事件会被置位。 */
            }

            ioPending = true;
            uint wr = Native.WaitForMultipleObjects(2, _waitHandles!, false, InfiniteWait);
            if (wr == WaitObject0)
            {
                /* io 事件被置位：这笔读完成了（成功或失败都由 GetOverlappedResult 说了算）。 */
                ok = Native.GetOverlappedResult(h, _ovlPtr, out bytes, false);
                ioPending = false;
                if (!ok)
                {
                    bytes = 0;
                    err = Marshal.GetLastWin32Error();
                }
                return true;
            }

            /* QA 第 2 轮：WAIT_FAILED 的错误码**必须在取消之前**取 —— CancelPendingRead 里
             * 的 CancelIoEx / GetOverlappedResult 会把线程的 last error 覆盖成它们自己的
             * （通常是 0/成功），于是真正的原因（句柄失效 / 事件被毁）被丢掉、还恒报 -1。 */
            int waitErr = wr == WaitFailed ? Marshal.GetLastWin32Error() : 0;

            /* 取消在途读并**等它真的完成** —— 只 CancelIoEx 不等的话，内核可能在我们
             * 交还这块 OVERLAPPED 之后才回写它。 */
            CancelPendingRead(h);
            ioPending = false;
            if (wr == WaitFailed)
            {
                err = waitErr;
                if (err == 0) err = ErrorUnexpected;
                return true;        // 等待本身失败：当成一次失败交给 Decide（重试还是退避由它定）
            }
            return false;           // 停止请求（WAIT_OBJECT_0 + 1）：收尾退出
        }

        /// <summary>
        /// F02：**唯一**的关句柄路径。
        ///
        /// 有在途异步读时必须先 <c>CancelIoEx</c> 再 <c>GetOverlappedResult(bWait: true)</c>
        /// 等它落地 —— 只取消不等就关句柄，内核可能稍后往已经被释放的 OVERLAPPED 里写完成状态。
        /// </summary>
        private void CloseRoot(SafeFileHandle? handle, bool ioPending)
        {
            if (handle == null) return;
            try
            {
                if (ioPending && !handle.IsInvalid && _ovlPtr != IntPtr.Zero)
                {
                    IntPtr h = handle.DangerousGetHandle();
                    Native.CancelIoEx(h, _ovlPtr);
                    Native.GetOverlappedResult(h, _ovlPtr, out _, true);
                }
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "取消目录监视读"); }
            try { handle.Dispose(); }
            catch (Exception ex) { CoreLog.Swallow(ex, "关闭目录监视句柄"); }
        }

        /// <summary>F02：关掉旧句柄、重开一个（Reopen 分支用）。重开失败返回的句柄是无效的 → 调用方降级到轮询。</summary>
        private SafeFileHandle ReopenRoot(SafeFileHandle old, bool ioPending)
        {
            CloseRoot(old, ioPending);
            return OpenRoot();
        }

        /// <summary>取消当前这一笔异步读，并等它真的结束（不关心结果）。</summary>
        private void CancelPendingRead(IntPtr handle)
        {
            try
            {
                if (_ovlPtr == IntPtr.Zero || handle == IntPtr.Zero) return;
                Native.CancelIoEx(handle, _ovlPtr);
                /* bWait: true —— 等这一笔 I/O 真的走到完成状态。返回 false（ERROR_OPERATION_ABORTED）
                 * 是预期的：我们刚把它取消了。 */
                Native.GetOverlappedResult(handle, _ovlPtr, out _, true);
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "取消目录监视读"); }
        }

        /// <summary>
        /// F02：把"异步读"要用的内核对象准备好（io 完成事件 + 固定在非托管堆上的 OVERLAPPED + 等待句柄数组）。
        /// 一个 Watcher 只准备一次；释放统一在 <see cref="ReleaseIoResources"/>。
        /// </summary>
        private void EnsureIoResources()
        {
            if (_ovlPtr == IntPtr.Zero)
            {
                int size = Marshal.SizeOf<RawOverlapped>();
                _ovlPtr = Marshal.AllocHGlobal(size);
                Marshal.Copy(new byte[size], 0, _ovlPtr, size);
            }

            if (_ioEvent == IntPtr.Zero)
                _ioEvent = Native.CreateEventW(IntPtr.Zero, true, false, IntPtr.Zero);

            if (_waitHandles == null)
                _waitHandles = new[] { _ioEvent, _stop.SafeWaitHandle.DangerousGetHandle() };

            ResetOverlapped();
        }

        /// <summary>把 OVERLAPPED 清零并填上 hEvent（每次发起读之前调）。</summary>
        private void ResetOverlapped()
        {
            if (_ovlPtr == IntPtr.Zero) return;
            var raw = new RawOverlapped { EventHandle = _ioEvent };
            Marshal.StructureToPtr(raw, _ovlPtr, false);
        }

        /// <summary>释放异步读的内核对象（线程退出时调一次）。</summary>
        private void ReleaseIoResources()
        {
            if (_ovlPtr != IntPtr.Zero)
            {
                try { Marshal.FreeHGlobal(_ovlPtr); }
                catch (Exception ex) { CoreLog.Swallow(ex, "释放目录监视 OVERLAPPED"); }
                _ovlPtr = IntPtr.Zero;
            }
            if (_ioEvent != IntPtr.Zero)
            {
                try { Native.CloseHandle(_ioEvent); }
                catch (Exception ex) { CoreLog.Swallow(ex, "关闭目录监视 io 事件"); }
                _ioEvent = IntPtr.Zero;
            }
            _waitHandles = null;
        }

        /// <summary>
        /// 自己声明的 OVERLAPPED 布局（等价于 Win32 的 OVERLAPPED）。
        ///
        /// 为什么不用 <see cref="Overlapped"/>：那个是托管类，地址不能直接交给内核
        /// （GC 会搬），要固定它得走 <c>Pack</c>（那条路要 IOCP 回调契约）。
        /// 我们只用得上 hEvent 这一个字段，自己按字段顺序摆出来、放非托管堆上最省事。
        /// </summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct RawOverlapped
        {
            public IntPtr InternalLow;
            public IntPtr InternalHigh;
            public uint OffsetLow;
            public uint OffsetHigh;
            public IntPtr EventHandle;
        }

        /// <summary>
        /// 通知内核"看这些变化"的掩码（原样从旧代码搬来）。
        /// </summary>
        private const int NotifyFilter = FILE_NOTIFY_CHANGE_FILE_NAME | FILE_NOTIFY_CHANGE_DIR_NAME
                                         | FILE_NOTIFY_CHANGE_SIZE | FILE_NOTIFY_CHANGE_LAST_WRITE;

        /// <summary>
        /// 开这个根的目录句柄（打不开 = 该根走轮询）。
        ///
        /// F02：加上 <c>FILE_FLAG_OVERLAPPED</c> —— 只有异步句柄才能把 <c>ReadDirectoryChangesW</c>
        /// 挂成一个可取消的请求（配合 io 完成事件 + <c>WaitForMultipleObjects([io, 停止])</c>），
        /// 于是"停止"能叫醒卡在读上的线程，而不是干等 Join(500) 超时。
        /// </summary>
        private SafeFileHandle OpenRoot() => Native.CreateFileW(
            _root, FILE_LIST_DIRECTORY, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OVERLAPPED, IntPtr.Zero);

        private void Parse(byte[] buffer, int bytes)
        {
            int offset = 0;
            while (offset >= 0 && offset + 12 <= bytes)
            {
                int next = BitConverter.ToInt32(buffer, offset);
                int action = BitConverter.ToInt32(buffer, offset + 4);
                int nameLength = BitConverter.ToInt32(buffer, offset + 8);
                if (nameLength <= 0 || offset + 12 + nameLength > bytes) break;

                string relative = Encoding.Unicode.GetString(buffer, offset + 12, nameLength);
                string full = Path.Combine(_root, relative);
                /* 自己的数据目录产生的变更**一律忽略**。
                 *
                 * 这是自激回路的那一刀：索引段文件、app.log、settings.json 都在
                 * 盘根之下，watcher 又监听着 SIZE/LAST_WRITE —— 不忽略的话，
                 * "写索引"本身会立刻变成"要写索引"，每 2 秒一轮，CPU 永久打满
                 * （实测主进程常驻 ~1.8 个核）。 */
                if (!QbarRoots.IsOwnData(full))
                {
                    (bool upsert, bool deleteExact, bool deletePrefix, bool expandChildren) = Plan(action);

                    /* ★ TD-10：`REMOVED` / `RENAMED_OLD_NAME` 走"精确删 + 前缀删"。
                     * 前缀删不需要盘上还能枚举 —— 它删的是索引里以这个目录为前缀的词条
                     * （见 QbarIndex.DeletePrefix）。旧代码在这里 ExpandChildren，
                     * 而那时旧路径已经不存在了，枚举恒为空。 */
                    if (deleteExact) _deleted.Add(full);
                    if (deletePrefix) _deletedPrefixes.Add(full);

                    if (upsert)
                    {
                        _upsert.Add(full);
                        /* 只有这条路可以枚举：ADDED / RENAMED_NEW_NAME 时路径真的存在
                         * （整棵目录被搬进来/改名成它时，里面的文件一条都不会单独报）。 */
                        if (expandChildren) _upsert.AddRange(ExpandChildren(full));
                    }
                }
                if (next == 0) break;
                offset += next;
            }
        }

        /// <summary>
        /// 目录被整棵搬进来/改名时，只有一条目录记录，里面的文件一条都不会报；
        /// 所以见到**还在盘上**的目录变更就把它的子树补齐（有上限，超了交给整根重扫）。
        ///
        /// ★ TD-10：只对"路径真的还在"的那几档调用（ADDED / MODIFIED / RENAMED_NEW_NAME）。
        /// 删除与改名的旧名**不能**走这里：那时路径已经不存在，`Directory.Exists` 恒为假、
        /// 这个方法恒返回空列表 —— 旧代码就是这么让整棵旧子树留在索引里的。
        /// 旧子树改用 `_deletedPrefixes`（前缀删除，不需要磁盘上还能枚举）。
        /// </summary>
        private List<string> ExpandChildren(string path)
        {
            var list = new List<string>();
            try
            {
                if (!Directory.Exists(path)) return list;
                var stack = new Stack<string>();
                stack.Push(path);
                int guard = 0;
                while (stack.Count > 0)
                {
                    if (++guard > 5000) { _onDirty(_root); break; }
                    string dir = stack.Pop();
                    foreach (string child in Directory.EnumerateFileSystemEntries(dir))
                    {
                        list.Add(child);
                        if (Directory.Exists(child)) stack.Push(child);
                    }
                }
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "补全目录子树"); }
            return list;
        }

        private void Flush()
        {
            if (_upsert.Count == 0 && _deleted.Count == 0 && _deletedPrefixes.Count == 0)
            {
                _lastFlush = DateTime.UtcNow;
                return;
            }

            /* 交给回调之前先把两边的重复项压掉，并解决"同一路径既增又删"。
             *
             * 为什么必须在这里做而不是交给下游：一次写操作会同时报 ADDED 与 MODIFIED
             * （同一条路径进 `_upsert` 两次）；目录被整棵搬入时 `ExpandChildren` 补出来的
             * 子树会和批次里已有的条目重叠；改名的旧名与新名分别落进两条列表是正常现象，
             * 但**同一个路径**同时出现在两边就一定是一次交错 —— 那时要以删为准：
             * 文件已经不在了，把它加进索引是错的（下一次查询会给出一条不存在的路径）。 */
            var upsertSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var deletedSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var deleted = new List<string>(_deleted.Count);
            foreach (string path in _deleted)
            {
                if (string.IsNullOrEmpty(path)) continue;
                if (deletedSeen.Add(path)) deleted.Add(path);
            }

            /* ★ TD-10：前缀先去重、**收敛**，再拿它把 `_upsert` 里落在旧子树下的条目剔掉。
             *
             * 剔掉不是为了"正确"，是为了不做无用功：下游 `OnWatcherBatch` 本来就把
             * Upserted 排在 Deleted/DeletedPrefixes 之前，而 tantivy 的删除只吃它之前的 add ——
             * 所以那些条目加了也会被同一批的删除吃掉。这里剔掉只是省一次白写。
             *
             * 局限（诚实写在代码里，不靠注释掩盖）：如果同一批里"删掉一个目录又立刻重建它、
             * 里面还塞了文件"，那些文件会被这一刀剔掉（删优先是既有语义），要等下一次
             * 校准 / 重扫才回来。1.5 秒窗口内"删了又建同名目录"在真实机器上极少见，
             * 而另一种选择（增优先）会让"改名之后旧文件还搜得到"复活 —— 那是这条缺陷本身。 */
            var rawPrefixes = new List<string>(_deletedPrefixes.Count);
            var keys = new List<string>(_deletedPrefixes.Count);
            var keySeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string dir in _deletedPrefixes)
            {
                if (string.IsNullOrEmpty(dir)) continue;
                /* 归一化必须在这里做一次：下面要按"是不是在这棵子树下面"判重合，
                 * 拿没归一化的原文是判不对的（大小写、尾部反斜杠都不一样）。
                 * 下游 QbarIndex 还会再归一化一次 —— 它不只 watcher 一个调用方。 */
                string? key = QbarIndex.NormalizePrefix(dir);
                if (key == null) continue;
                if (!keySeen.Add(key)) continue;            // 同一条前缀在一批里出现多次
                rawPrefixes.Add(dir);
                keys.Add(key);
            }

            /* 收敛：按长度从短到长，只留**最上层**那些前缀。
             *
             * 为什么必须做（不只是优化）：删一棵大树（`rm -rf node_modules`）时内核会给
             * **每一个**被删条目各报一条 REMOVED，三万条文件就带三万条"不可能有子树"的前缀。
             * 每条前缀在 Rust 侧是一次删除操作，而每条删除在 commit 时都要对每个段求值一次
             * （vendored tantivy `index_writer.rs:95-122` 的 `advance_deletes`），
             * 那是三万 × 段数 次词条字典 seek —— 而这一整批的正确性只需要那几个上层目录。
             * 丢掉的全是冗余：被丢的每一条要么已被上层前缀覆盖，要么它自己的那条记录
             * 在 `_deleted`（精确删除）里，本来就会被处理。 */
            var order = new List<int>(keys.Count);
            for (int i = 0; i < keys.Count; i++) order.Add(i);
            order.Sort((a, b) => keys[a].Length.CompareTo(keys[b].Length));
            var prefixes = new List<string>(keys.Count);
            var keptKeys = new List<string>(keys.Count);
            foreach (int i in order)
            {
                if (UnderAnyPrefix(keys[i], keptKeys)) continue;
                keptKeys.Add(keys[i]);
                prefixes.Add(rawPrefixes[i]);
            }

            var upserted = new List<string>(_upsert.Count);
            foreach (string path in _upsert)
            {
                if (string.IsNullOrEmpty(path)) continue;
                if (deletedSeen.Contains(path)) continue;   // 同一批里既增又删 → 删优先
                if (UnderAnyPrefix(path, keptKeys)) continue;   // 落在被删的旧子树里 → 删优先
                if (upsertSeen.Add(path)) upserted.Add(path);
            }

            _upsert.Clear();
            _deleted.Clear();
            _deletedPrefixes.Clear();
            _lastFlush = DateTime.UtcNow;

            if (upserted.Count == 0 && deleted.Count == 0 && prefixes.Count == 0) return;

            var batch = new WatcherBatch();
            batch.Upserted.AddRange(upserted);
            batch.Deleted.AddRange(deleted);
            batch.DeletedPrefixes.AddRange(prefixes);

            /* F06：**不再**在监视线程上同步调 `_onBatch`。
             *
             * 为什么：`_onBatch`（→ OnWatcherBatch → Upsert/Delete/DeletePrefix → tantivy 提交）
             * 慢起来是几十上百毫秒，而这正跑在"监视线程"上 —— 期间目录变更全部积压在内核缓冲里，
             * 溢出就丢事件（就是上面 ErrorNotifyEnumDir 那条）。改成入单消费者写队列
             * （FIFO 保序 + 代次过滤 + 溢出丢最旧并交由重扫兜底）。 */
            WatcherWriteQueue.Enqueue(new WatcherWriteQueue.Item(
                batch, _token, _generation, _onBatch, () => _onDirty(_root)));
        }

        /// <summary>这条路径是否落在被删的某一棵旧子树里（判据本身在 <see cref="QbarIndex.IsUnderPrefix"/>）。</summary>
        private static bool UnderAnyPrefix(string path, List<string> prefixes)
        {
            for (int i = 0; i < prefixes.Count; i++)
                if (QbarIndex.IsUnderPrefix(path, prefixes[i])) return true;
            return false;
        }

        // ── 退化路径：30 秒 mtime / 条数对比 ──

        private void PollLoop()
        {
            var snapshot = new Dictionary<string, (DateTime Mtime, int Count)>(StringComparer.OrdinalIgnoreCase);
            while (!_token.IsCancellationRequested && !_stop.WaitOne(0))
            {
                if (_stop.WaitOne(PollInterval)) return;
                try
                {
                    bool changed = false;
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var stack = new Stack<string>();
                    stack.Push(_root);
                    int guard = 0;
                    while (stack.Count > 0 && guard++ < 20000)
                    {
                        string dir = stack.Pop();
                        seen.Add(dir);
                        DateTime mtime;
                        int count;
                        try
                        {
                            mtime = Directory.GetLastWriteTimeUtc(dir);
                            count = Directory.GetFileSystemEntries(dir).Length;
                        }
                        catch { continue; }

                        if (!snapshot.TryGetValue(dir, out var old) || old.Mtime != mtime || old.Count != count)
                            changed = true;
                        snapshot[dir] = (mtime, count);

                        try
                        {
                            foreach (string child in Directory.EnumerateDirectories(dir)) stack.Push(child);
                        }
                        catch { }
                    }
                    if (snapshot.Count != seen.Count) changed = true;
                    if (changed) _onDirty(_root);
                }
                catch (Exception ex) { CoreLog.Swallow(ex, "目录轮询"); }
            }
        }
    }

    // ─────────────────────────── P/Invoke ───────────────────────────

    private const int FILE_LIST_DIRECTORY = 0x0001;
    private const int FILE_SHARE_READ = 0x00000001;
    private const int FILE_SHARE_WRITE = 0x00000002;
    private const int FILE_SHARE_DELETE = 0x00000004;
    private const int OPEN_EXISTING = 3;
    private const int FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
    private const int FILE_FLAG_OVERLAPPED = 0x40000000;

    private const int FILE_NOTIFY_CHANGE_FILE_NAME = 0x00000001;
    private const int FILE_NOTIFY_CHANGE_DIR_NAME = 0x00000002;
    private const int FILE_NOTIFY_CHANGE_SIZE = 0x00000008;
    private const int FILE_NOTIFY_CHANGE_LAST_WRITE = 0x00000010;

    private static class Native
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern SafeFileHandle CreateFileW(
            string fileName, int desiredAccess, int shareMode, IntPtr security,
            int creation, int flags, IntPtr template);

        /// <summary>
        /// F02：异步版的目录读。
        ///
        /// 与旧签名的区别：缓冲与 OVERLAPPED 都传裸指针（内核要在调用返回**之后**继续写它们），
        /// <c>lpBytesReturned</c> 传 NULL（异步时这个参数本来就不该用 —— 字节数由
        /// <see cref="GetOverlappedResult"/> 给）。
        /// </summary>
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool ReadDirectoryChangesW(
            IntPtr handle, IntPtr buffer, int bufferLength,
            [MarshalAs(UnmanagedType.Bool)] bool watchSubtree, int notify,
            IntPtr bytesReturned, IntPtr overlapped, IntPtr completionRoutine);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern IntPtr CreateEventW(
            IntPtr eventAttributes, [MarshalAs(UnmanagedType.Bool)] bool manualReset,
            [MarshalAs(UnmanagedType.Bool)] bool initialState, IntPtr name);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool ResetEvent(IntPtr hEvent);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CloseHandle(IntPtr hObject);

        /// <summary>取消这一笔（<c>lpOverlapped</c> 指定的）异步读。没发起/已完成时返回 false + ERROR_NOT_FOUND，可忽略。</summary>
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CancelIoEx(IntPtr hFile, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetOverlappedResult(
            IntPtr hFile, IntPtr lpOverlapped, out int bytesTransferred,
            [MarshalAs(UnmanagedType.Bool)] bool wait);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern uint WaitForMultipleObjects(
            uint count, IntPtr[] handles, [MarshalAs(UnmanagedType.Bool)] bool waitAll, uint milliseconds);
    }
}
