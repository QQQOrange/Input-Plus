using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using InputPlus.Core.Qbar.Content;
using InputPlus.Core.Qbar.Search;

namespace InputPlus.Core.Qbar;

/// <summary>
/// Qbar 文件索引的后台建索引（第二批拆分，从 <c>QbarIndex.cs</c> L1899–2748 切出）。
/// 一轮重建的全流程都在这里：<c>Worker</c>(1991) 拿槽 → <c>ScanRoot</c> 逐个根扫 → 攒批 → 收尾判 Done。
/// 嵌套类型 <c>ScanCancelFlag</c> / <c>ScanPacer</c> 只在本文件用（TestHooks 只引用类型名）。
///
/// ★ 外部契约：<c>Worker</c> 的<b>启动方在 <c>QbarIndex.Lifecycle.cs</c></b>（<c>StartCore</c> / <c>RequestRebuildCore</c>
/// 里 <c>new Thread(...)</c>）。本文件不知道"谁在什么条件下起我"；改 Worker 的签名或终止条件要看那边。
/// <c>lock (WriteGate)</c> 只有 1 处（2196，一行块）。
/// </summary>
internal static partial class QbarIndex
{
    // ─────────────────────────── 后台建索引 ───────────────────────────

    /// <summary>
    /// 一轮全量扫描的「这一轮被取消了」标志（★ NEW-01 / v1.7.98）。
    ///
    /// 为什么必须是**每轮一个对象**而不是一个进程级 static：
    /// <c>ParallelOptions.CancellationToken</c> 只会阻止**新的**迭代启动，**不会**强杀已经在跑的
    /// lambda —— 它们会跑完，并且在跑完之后执行写点。所以"连点两次重建索引"时，上一轮被取消的
    /// worker 的 lambda 完全可能在新一轮 <see cref="ResetScanCounters"/> **之后**才落写。
    /// 标志一旦是进程级的，那个迟到的写就会污染新一轮：新 worker 扫完整盘，却在
    /// "读标志"那一行 return —— 不写 state.json、不挂 watcher、不置 <c>_ready</c>，
    /// 用户看到的就是"重建转了几分钟然后说没建起来"。
    ///
    /// 现在每轮 Worker 在 <see cref="NewScanRound"/> 里各 new 一个，lambda 与 Worker 读点
    /// 拿到的是**同一个对象引用**；上一轮的 lambda 手里是上一轮那个对象，物理上写不到新一轮。
    /// 标志因此不再需要"复位"—— 新的一轮本来就是干净的。
    /// </summary>
    internal sealed class ScanCancelFlag
    {
        private int _marked;

        /// <summary>某个根没扫完（被取消 / generation 变了）：这一轮作废。</summary>
        internal void Mark() => Volatile.Write(ref _marked, 1);

        /// <summary>这一轮是否已经作废。</summary>
        internal bool IsMarked => Volatile.Read(ref _marked) == 1;
    }

    /// <summary>
    /// 开一轮新的全量扫描：返回这一轮**独占**的取消标志。
    /// 生产路径只有 <see cref="Worker"/> 调它；自检通过 <c>NewScanRoundForTest</c> 调同一个方法。
    /// </summary>
    private static ScanCancelFlag NewScanRound() => new ScanCancelFlag();

    /// <summary>
    /// 一个根扫完之后的记账（★ NEW-01：把 lambda 里的写点提成方法，自检打的是同一段代码）。
    /// </summary>
    /// <param name="round">这一轮独占的取消标志。</param>
    /// <param name="root">刚扫完的根。</param>
    /// <param name="ok"><see cref="ScanRoot"/> 的返回值。</param>
    /// <param name="completedBag">扫完的根收进这里。</param>
    private static void RecordScanRootResult(
        ScanCancelFlag round,
        string root,
        bool ok,
        System.Collections.Concurrent.ConcurrentBag<string> completedBag)
    {
        if (ok) completedBag.Add(root);
        else round.Mark();
    }

    /// <summary>
    /// 这一轮全量扫描要不要作废（★ NEW-01：读点同样提成方法，自检打的是同一段代码）。
    /// </summary>
    /// <param name="cancelled"><c>Parallel.ForEach</c> 是否抛了 <see cref="OperationCanceledException"/>。</param>
    /// <param name="round">这一轮独占的取消标志。</param>
    private static bool IsRoundCancelled(bool cancelled, ScanCancelFlag round) => cancelled || round.IsMarked;

    /// <summary>
    /// 这一轮是不是**已经过期**（token 被取消，或者代数已经被换掉）。
    ///
    /// ★ NEW-01 补完（v1.7.98）：这一条以前在六个地方各写一遍
    /// （<c>token.IsCancellationRequested || generation != Volatile.Read(ref _generation)</c>），
    /// 而其中只有两处（循环顶、<c>MarkDirtyAndRescan</c> 排队前）判了代次 ——
    /// <c>ScanRoot</c> 里"枚举回来之后"和"逐条 entry"这两处只判 token，
    /// 于是被取消的上一轮能把批次 Flush 进**新一轮**的索引（重建后同一文件搜出两条）。
    ///
    /// 收敛成一处之后自检打的就是这段真实生产代码（不是复制的逻辑）。
    /// </summary>
    /// <param name="token">这一轮自己的取消令牌。</param>
    /// <param name="generation">这一轮自己的代数（由 <c>ClaimWorkerSlot</c> 唯一自增）。</param>
    internal static bool IsRoundStale(CancellationToken token, int generation)
        => token.IsCancellationRequested || generation != Volatile.Read(ref _generation);

    /// <summary>
    /// 每轮全量重建开始时把扫描计数器清零。
    ///
    /// ★ v1.7.97 这里还要复位进程级的 <c>_scanCancelled</c>（它以前只写 1、从不写 0，
    /// 于是任何一次被取消的扫描之后**此后每一轮重建**都会在读标志那一行立刻 return）。
    /// ★ v1.7.98（NEW-01）改成 <see cref="ScanCancelFlag"/> 之后**这里不需要复位任何东西**：
    /// 新的一轮在 <see cref="NewScanRound"/> 里拿到的是一个全新对象，天然是干净的。
    /// 反过来，这里也**不能**再去碰上一轮的标志 —— 那正是跨代污染的入口。
    /// </summary>
    private static void ResetScanCounters()
    {
        Interlocked.Exchange(ref _scanFiles, 0);
        Interlocked.Exchange(ref _scanDirs, 0);
        Interlocked.Exchange(ref _enumMs, 0);
        Interlocked.Exchange(ref _flushMs, 0);
        Interlocked.Exchange(ref _makeDocTicks, 0);
    }

    private static void Worker(string[] roots, int generation)
    {
        Volatile.Write(ref _starting, 1);
        /* 活体线程账的加法点：**必须在 try 之外、第一句之后**。
         * 放进 try 里的话，before-try 那几行（含 Volatile.Write 本身）抛异常就漏了 −1，
         * 计数永久偏高，<see cref="WaitLiveWorkersExit"/> 从此每一跳都白等 3 秒。 */
        Interlocked.Increment(ref _liveWorkers);
        try
        {
            /* ★ 启动后先让 15 秒 —— **只在开机自启那一轮让**。
             *
             * 索引起来就要吃 2~6 个核 + 10MB/s 磁盘（校准 + tantivy 段合并），
             * 而钩子、托盘、首屏、Qbar 都在启动那几秒初始化 —— 撞在一起用户的第一印象
             * 就是"这软件一开就卡"（2026-12-02 现场）。晚 15 秒开始，搜索晚 15 秒可用，
             * 但这 15 秒里前台是干净的。
             *
             * v1.7.75：用户点了搜索/重建时（_skipBootDelay=1）**一秒都不等** ——
             * 他正等着结果，这时候让 15 秒等于"搜了没反应"。 */
            bool demand = Interlocked.Exchange(ref _skipBootDelay, 0) == 1;
            if (!demand)
            {
                var tokenEarly = Volatile.Read(ref _cts)?.Token ?? CancellationToken.None;
                for (int i = 0; i < 150 && !tokenEarly.IsCancellationRequested; i++) Thread.Sleep(100);
                if (tokenEarly.IsCancellationRequested)
                {
                    /* ★ NEW-03：以前这里无条件清 _starting —— 槽位已经换主时会抹掉新 worker 的。
                     * 现在按归属判（槽位还是我的就交给 finally）。 */
                    ReleaseStartingIfOrphaned(generation);
                    return;
                }
            }

            var token = Volatile.Read(ref _cts)?.Token ?? CancellationToken.None;
            IndexState? state = ReadState();
            bool stateOk = state != null
                           && state.Version == SchemaVersion
                           && SameRoots(state.Roots, roots)
                           && Directory.Exists(IndexDir);

            /* ── 判据看三样，不再只看 state.Done ────────────────────────
             *
             * 以前：`Done == true` 就沿用，`false` 就"清空重建"。问题在于 Done=true
             * **并不等于索引真的能用** —— state.json 是独立于索引目录的一个小文件，
             * 索引目录被清空 / 段文件被杀软删掉之后，它照样在那里说 Done=true，
             * 于是程序"沿用"了一份空索引：状态页写着"N 个文件"，搜索永远没结果。
             *
             * 现在多两道验证：meta 能打开（OpenEx 的返回码，它内部已经把读 meta /
             * 校验 schema / 建 writer+reader 全做完了，不用我们再解一遍 JSON）
             * + 真的有内容（docs > 0）。
             *
             * 【明确不做"续扫"】Done=false 说明上次没扫完，一律清空重建。
             * 曾经试过用 state.Completed 记"哪些根已经整棵入库"、启动时只补没扫完的根，
             * 但那条路（idempotent:true，每批先 delete_term 再 add）在"上次留下几十个段"
             * 的情况下会把工作集打到 4.7 GB 以上（隔离环境 100% 复现，第 40 秒炸开），
             * 根因在段合并那一层、还没定位。在那之前用"删掉重建"换确定性：
             * 全量重建扫完整盘只要 40 秒、峰值 537 MB，比一次不可预测的内存爆炸便宜。 */
            int rc = OpenIndexWithRecovery(IndexDir, out bool healed);
            if (rc != 0)
            {
                SetPhase(QbarPhase.OpenFailed);
                _problem = OpenFailText(rc);
                /* ★ NEW-03：同 boot delay 出口，按归属放 _starting。 */
                ReleaseStartingIfOrphaned(generation);
                return;
            }

            long docs = CurrentDocCount();
            /* 用户点了「重建索引」→ 这一轮绝不许沿用（v1.7.13）。
             * 光靠删 state.json 不够：那个文件删不掉（被占用/杀软）的时候，
             * reusable 会算成真，Worker 把老索引重新打开、几百毫秒后置就绪 ——
             * 用户点的"重建"就变成了"什么都没发生，还告诉我已就绪"。 */
            bool force = Interlocked.Exchange(ref _forceRebuild, 0) == 1;
            bool reusable = !force && stateOk && !healed && docs > 0 && state!.Done;

            /* 走到这里才是"真的用不了"：清空重建。
             * 顺序仍然必须是**先 Close 再删**——反过来（先 Open 拿到含旧段的 meta、
             * 再删文件、再 commit）会写出一份 meta 里仍引用已删除段文件的索引，
             * 下一个进程打开时直接 `FileDoesNotExist("*.term")`。748k 条那轮踩过。 */
            if (!reusable)
            {
                TantivyApi.Close();
                /* ★ 2026-12-11：清不干净就**不要**在残骸上重建。
                 * 真机实测：段文件删不掉时重建能"成功"收尾，条数只有 4,802 / 171,352，
                 * 还写 Done=true。那比直接失败更坏 —— 用户看到"索引已就绪"，
                 * 从此搜索只覆盖 3% 的文件，而且再也不会重扫。
                 * 现在这一轮就地说实话、退出，下次启动重试（持有文件的程序一走就能好）。 */
                if (!TryClearIndex())
                {
                    SetPhase(QbarPhase.ClearBlocked);
                    _problem = "清空索引目录失败：仍有段文件/ meta.json 删不掉";
                    CoreLog.WarnOnce("索引无法清空", _problem);
                    Volatile.Write(ref _starting, 0);
                    ReleaseStartingIfOrphaned(generation);
                    return;
                }
                rc = OpenIndexWithRecovery(IndexDir, out healed);
                if (rc != 0)
                {
                    SetPhase(QbarPhase.OpenFailed);
                    _problem = OpenFailText(rc);
                    Volatile.Write(ref _starting, 0);
                    return;
                }
            }

            if (reusable)
            {
                /* 上次退出时可能有一批没提交的增量、以及**程序没运行期间**发生的增删：
                 * 前者 watcher 补不了，后者更没有别人管。要跑一次目录快照 diff
                 * （只重扫 mtime/条数变过的目录一层），再挂 watcher 接住之后的实时变化。
                 *
                 * ★ v1.7.75：顺序反过来 —— **先挂 watcher + 置就绪，diff 放后台**。
                 * 按需模式下索引是刚被一次搜索唤醒的，用户正等着结果；
                 * 17 万个目录的 diff 实测要几十秒（冷缓存更久），挡在就绪前面
                 * 等于"第一次搜文件 47 秒没结果"。先就绪再 diff 的代价只是
                 * 这几十秒里"刚新增的文件"可能还没进索引，而 watcher 已经挂在
                 * 用户目录上，新增会实时补进来；离线期间漏掉的那些由后台 diff 补。 */
                StartWatchers(roots, token, generation);
                /* ★ v1.9.41：复用的这一份索引不是"现在"建好的，把 state.json 里的时刻传进去 ——
                 * 不传就会把"上周建好的索引"说成"今天这次开机建的"（设置页那一行在撒谎）。
                 * `state` 是 `IndexState?`，但走到这里 reusable 为真已蕴含 stateOk 为真；
                 * 仍用 `?.` + `?? default` 取，别在编译器的可空分析上赌。 */
                LoadStats(QbarPhase.Reused, state?.BuiltAtOrZero() ?? default);

                var diffToken = token;
                _ = System.Threading.Tasks.Task.Run(() =>
                {
                    try
                    {
                        /* ★ v1.7.79：**先让 60 秒**再做快照 diff。
                         *
                         * 现场（12-03 10:11）：按需唤醒后 6 秒内就开始跑 17 万目录的
                         * 快照 diff + upsert，同一时刻键盘钩子漏了 37 颗物理按键 ——
                         * 用户看到的是"刚点开搜索，键鼠失灵几秒"。
                         * diff 不是紧急的事：watcher 已经挂上，新增会实时补；离线期间的
                         * 变化晚一分钟补进去没人感觉得到，但和用户的第一下输入抢资源
                         * 会直接毁掉手感。 */
                        for (int i = 0; i < 60 && !diffToken.IsCancellationRequested; i++)
                            Thread.Sleep(1000);
                        if (!diffToken.IsCancellationRequested) CalibrateFromStamps(diffToken, generation);
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex) { CoreLog.Swallow(ex, "后台快照 diff"); }
                }, diffToken);

                CalibrateLoop(generation, token);
                return;
            }

            SetPhase(QbarPhase.Building);
            Volatile.Write(ref _building, 1);

            WriteState(new IndexState
            {
                Version = SchemaVersion,
                Done = false,
                Roots = roots,
                StartedAt = DateTime.Now,
                Generation = Guid.NewGuid().ToString("N"),
            });

            var completed = new List<string>();
            long files = 0, dirs = 0;
            bool cancelled = false;

            /* 多个根并行扫：这些根不重叠（QbarRoots 已经把包含关系折叠掉了），
             * 枚举本身是 I/O 等待，串行扫等于把 CPU 和磁盘都晾着。
             * 4 路并行在机械盘上也不会抖 —— 瓶颈是目录项数量，不是随机寻道。 */
            var completedBag = new System.Collections.Concurrent.ConcurrentBag<string>();
            ResetScanCounters();
            /* ★ NEW-01（v1.7.98）：这一轮**独占**的取消标志。
             * lambda 写点与下面的读点拿的是同一个对象；上一轮被取消的 worker 的 lambda
             * 手里是上一轮那个对象，迟到的写落不到这里。 */
            /* 新一轮开始：把"writer 已死"的标记与连续失败计数一起清掉。
             * 它们只描述**本轮**的写入通道 —— 上一轮死掉、这一轮 RequestRebuild 换了个
             * 新 writer（OpenIndexWithRecovery 会重新 OpenEx），不清就会把这一轮也判死。 */
            Interlocked.Exchange(ref _writerDead, 0);
            Interlocked.Exchange(ref _writeFailStreak, 0);
            /* 丢条计数与失败现场同样是"本轮"的账，一起清零 ——
             * 它们现在是单调量（丢过就不许写完成标记），不清就会把上一轮的账
             * 记到这一轮头上，让本该成功的一轮永远判"没建成"。 */
            Interlocked.Exchange(ref _droppedDocs, 0);
            /* ★ QA ③（2026-12-12）：口径账与待定账同样是"本轮"的账。
             * `_docsAtRoundStart` 是"重放失败那次到底落了多少"的**可信基线** ——
             * 这一轮刚把索引清空重开，所以它在这里通常就是 0；但一定要**现数一次**
             * 而不是写死 0：清不干净的残骸（段文件被占用）会让盘上留下几条旧文档，
             * 拿 0 当基线会把这几个算成"这次落盘的"，丢条就少记了。 */
            Interlocked.Exchange(ref _replayedBack, 0);
            Interlocked.Exchange(ref _provisionalAdds, 0);
            Volatile.Write(ref _docsAtRoundStart, CurrentDocCount());
            /* 补开的账也随轮清零：上一轮门锁着，不代表这一轮也锁着。 */
            Interlocked.Exchange(ref _openFailStreak, 0);
            Volatile.Write(ref _openBlockedUntil, 0);
            Volatile.Write(ref _openBlockedNoticed, 0);
            Volatile.Write(ref _queryOpenRetryAt, 0);
            _writeFault = "";
            /* ★ QA ②（2026-12-12）：自愈计数同样是"本轮"的账，随轮清零。
             * `_lastHealText` 必须一起清 —— 否则新一轮会挂着上一轮那句
             * "最后一次 第 2 次…"，而 `本轮自愈: 0 次` 又不会显示它，
             * 两个字段自相矛盾，以后谁读都得先猜哪一个是准的。
             * `_reopenNoticed` 也得复位：新一轮的第一次补开失败要能再留一条痕。 */
            Interlocked.Exchange(ref _healCount, 0);
            Interlocked.Exchange(ref _healLoggedCount, 0);
            Interlocked.Exchange(ref _healLogAtMs, 0);
            _lastHealText = "";
            Interlocked.Exchange(ref _reopenNoticed, 0);
            /* ★ 2026-12-12：留底清单是"这一轮还没落盘的那几批"，同样随轮作废 ——
             * 上一轮丢下的批次属于上一轮的目录树，重放进这一轮的索引只会变成幽灵条目
             * （这一轮会自己重扫一遍，该有的都会有）。 */
            lock (WriteGate) { ForgetPendingReplayLocked(); }
            /* 配额是"这一轮枚举了多少"，必须随轮清零 —— 不清的话第二轮一开始
             * 就已经超过上限，一个条目都不会再进索引。 */
            Interlocked.Exchange(ref _roundDirs, 0);
            Interlocked.Exchange(ref _roundFiles, 0);
            Volatile.Write(ref _scanCapped, 0);
            Volatile.Write(ref _lastWriteOkMs, Environment.TickCount64);

            ScanCancelFlag round = NewScanRound();
            DropStampSink();
            EnsureStampSink();
            var indexWatch = Stopwatch.StartNew();

            var parallelOptions = new ParallelOptions
            {
                /* 4 → 2：每个扫描线程都会被 ScanPacer 压到约 50% 占空比，
                 * 4 路并行合计就是 2 个核（实测 219%）；而枚举本来是 I/O 等待型，
                 * 2 路足够喂满磁盘。目标是把"建索引"的峰值压到 1 个核上下，
                 * 前台永远还有余量。 */
                MaxDegreeOfParallelism = Math.Min(2, Math.Max(1, roots.Length)),
                CancellationToken = token,
            };
            int done = 0;
            try
            {
                Parallel.ForEach(roots, parallelOptions, root =>
                {
                    /* 扫描线程降到 BelowNormal。
                     *
                     * 为什么必须做：索引线程和"钩子回调 / 手势 8 ms 采样 / 滚动帧定时器"
                     * 在同一个进程里抢 CPU。全量重建是纯 CPU+I/O 的连续活，按普通优先级
                     * 跑满 4 个线程时，钩子回调会被排到队尾 —— LowLevelHooksTimeout 一到
                     * 整个鼠标/键盘功能就跟着抖，用户看到的是"手势卡、菜单不灵"。
                     * 降一级之后重建只是慢一点，前台交互不再被抢。
                     * 线程池线程的优先级会被还回来，所以这里 finally 里复位。 */
                    var prio = Thread.CurrentThread.Priority;
                    try
                    {
                        Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                        int n = Interlocked.Increment(ref done);
                        SetPhase(QbarPhase.Building, $"{n}/{roots.Length} · {root}");
                        long f = 0, d = 0;
                        bool ok = ScanRoot(root, ref f, ref d, token, generation);
                        Interlocked.Add(ref _scanFiles, f);
                        Interlocked.Add(ref _scanDirs, d);
                        RecordScanRootResult(round, root, ok, completedBag);
                    }
                    finally { Thread.CurrentThread.Priority = prio; }
                });
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }

            if (IsRoundCancelled(cancelled, round))
            {
                /* 这一轮被取消：_started / _starting 由下面的 finally 统一放掉
                 * （以前这条出口两个都不放，索引从此再也唤不醒）。
                 * ★ NEW-03（v1.7.98）：finally 走的是 ReleaseWorkerSlot，它按
                 * _startedGeneration 判归属 —— 槽位一旦换主（或被 RequestRebuild / Stop
                 * 清成 0）就整段 return，_starting 会漏在这里。所以这条出口自己补一刀，
                 * 但必须带归属判据（见 ReleaseStartingIfOrphaned）：槽位已经有新 worker
                 * 接手时不能抹掉人家的 _starting。 */
                /* ★ 2026-12-11：writer 中途死掉也会从这条出口走（ScanRoot 见到
                 * `_writerDead` 就提前返回 false，省掉几分钟白扫）。那种情况**不是**
                 * 用户取消，状态行必须说清是写入通道断了 —— 否则用户看到的是
                 * "索引已取消"这种听上去像他自己点了取消的话。 */
                if (Volatile.Read(ref _writerDead) == 1)
                {
                    string why = _writeFault.Length > 0 ? _writeFault : _problem;
                    SetPhase(QbarPhase.Interrupted, why);
                    CoreLog.WarnOnce("索引本轮作废", _status + "（writer 已死，本轮未写入完成标记）");
                    /* 同"建立失败"那条出口：已落盘的部分仍然可搜，把 ready 按真实条数恢复。 */
                    RefreshCounters(commit: false);
                }
                Volatile.Write(ref _building, 0);
                ReleaseStartingIfOrphaned(generation);
                return;
            }

            /* ★ R2-03（v1.7.98）：记账污染的最后一道窗口。
             *
             * 上面 IsRoundCancelled 判的是"这一轮有没有根没扫完"，它**不直接判代次**。
             * 于是存在这样一个窗口：最后一个 lambda 刚返回（round 没被标记）、
             * 走到这里之前，generation 被换掉了 —— 下面却照样 Flush(force:true)、
             * 写 state.json、把 _doneGeneration 写成**过期值**。
             * IsRebuildDone(新 generation) 于是恒假：用户点了重建，索引确实建完了，
             * 按钮却一直转。
             *
             * 这是**记账污染**而非数据污染（Flush 写的是这一轮自己扫出来的批次，
             * 不含上一轮的），但症状一样难看，所以照被取消出口同样收尾。
             *
             * 判据必须显式写，不能靠"改 generation 的路径都会先 Cancel token"
             * 这条隐式约束兜底 —— CalibrateFromStamps 已经被挪进 Task.Run 过了，
             * 那正是"有人会这么改"的先例。 */
            if (IsRoundStale(token, generation))
            {
                Volatile.Write(ref _building, 0);
                ReleaseStartingIfOrphaned(generation);
                return;
            }

            foreach (string root in roots)
            {
                if (completedBag.Contains(root)) completed.Add(root);
            }
            files = Interlocked.Read(ref _scanFiles);
            dirs = Interlocked.Read(ref _scanDirs);
            indexWatch.Stop();
            Volatile.Write(ref _buildMs, indexWatch.ElapsedMilliseconds);

            /* 最后一批必须**真的提交成功**，这一轮才算建完。
             *
             * ★ 2026-12-11（真机故障注入查出）：这行的返回值以前是直接丢掉的。
             * 于是"停在最后一两万条上"的场景 —— 进程被杀、杀软正好捏住 `.store`
             * 那一秒 —— Flush 失败把 pending 原样回滚，索引少一截，而下面照样写
             * `Done=true`，下一次启动读到它就再也不补扫了。和"writer 中途死掉"
             * 是同一个结局，只是从另一扇门进去。
             *
             * 为什么只判返回值就够：CommitLocked 失败时会把这一批的条数重新加回
             * pending，所以"最终 flush 成功"等价于"这一轮 add 进去的文档全部落了盘"。 */
            bool flushed = Flush(force: true);

            /* ★ 2026-12-11：这一轮没建成 → **绝不写 Done=true 的 state.json**。
             *
             * 为什么这条比日志噪声重要得多：那次扫描一条都没落进索引，可 state.json
             * 一旦写上 `Done=true` + 根目录列表，下一次启动读到它就会认为"这棵子树已经
             * 建完了"，**直接跳过全量扫描**。索引从此永久空着，而 `--index-status`
             * 一路上报"索引已就绪" —— 用户唯一的自救办法是手动点「重建索引」。
             *
             * 同理不写目录快照（WriteDirStamps）：快照是"这些目录已经比对过"的依据，
             * 留着它下一次启动的 mtime diff 也不会补扫。
             *
             * 停在"这一轮作废"的出口上：writer 已死时 ready 已在 FlushBatch 里清 0；
             * 只是最后一批没落盘时**不动 ready** —— 旧索引仍然可搜，把 ready 打掉
             * 会把"缺了几千条"升级成"什么都搜不到"。状态行说实话，下次启动重扫。 */
            if (RoundIncomplete(flushed, Volatile.Read(ref _writeFailStreak),
                                TantivyApi.CurrentDir.Length == 0,
                                Volatile.Read(ref _writerDead) == 1,
                                Interlocked.Read(ref _droppedDocs)))
            {
                /* 原因优先用整轮留痕的 `_writeFault`：`_problem` 会被后来成功的 commit
                 * 清空，那时它会只剩一句"索引建立失败："。 */
                string why = _writeFault.Length > 0 ? _writeFault : _problem;
                long lost = Interlocked.Read(ref _droppedDocs);
                SetPhase(QbarPhase.Failed, why + (lost > 0 ? $"（本轮丢条 {lost:N0}）" : ""));
                CoreLog.WarnOnce("索引本轮未建成",
                    _status + "（未写入完成标记：下次启动会重扫，期间搜索只覆盖旧索引）");
                /* ★ 2026-12-11：**已经落盘的文档仍然可搜**，所以这里要按真实条数
                 * 把 ready 恢复回来。FlushBatch 判死那一刻清过 ready（防止状态页谎报
                 * "一切正常"），但那条清法在"只缺一截"的现场会把可用性一起打掉 ——
                 * 用户会从"少搜到一些文件"直接掉到"什么都搜不到"，而搜索框背后
                 * 明明还有十几万条索引好的记录。状态行已经说了"建立失败 + 丢条 N"，
                 * 谎报问题已经解决，不需要再牺牲可用性。 */
                RefreshCounters(commit: false);
                Volatile.Write(ref _building, 0);
                ReleaseStartingIfOrphaned(generation);
                return;
            }

            WriteState(new IndexState
            {
                Version = SchemaVersion,
                Done = true,
                Roots = roots,
                Completed = completed,
                StartedAt = DateTime.Now,
                FinishedAt = DateTime.Now,
                Generation = Guid.NewGuid().ToString("N"),
            });

            /* 全量重建成功之后才重写快照：半份索引配一份"最新"快照，下次启动会以为
             * 那些目录已经比过了，于是永远补不上。快照要排 13 万个目录 + 落 2~6 MB，
             * 所以它排在"置就绪"**之前** —— 否则 --index-status 会看到"就绪但 watcher 未启动"，
             * 紧接着的增量实测就在没有 watcher 的情况下跑，结论是假的。 */
            WriteDirStamps(roots);
            DropStampSink();
            Volatile.Write(ref _building, 0);
            DeleteLegacySnapshot();
            StartWatchers(roots, token, generation);
            /* 到这里这一轮**全量**建索引才算真的建完（v1.7.13）：
             * 「重建索引」按钮等的就是这一行，而不是 `_ready` 那个缓存事实。 */
            Volatile.Write(ref _doneGeneration, generation);
            /* 配额截断是**有意**的上限（防跑飞），但它意味着"索引不全"，
             * 所以状态行必须写出来 —— 以前撞上限之后照样只说"索引已就绪：N 个文件"，
             * 用户看到的是一个随机的、每年都在变小的数字，却没有任何提示。 */
            if (ScanCapped)
            {
                _problem = $"索引已达上限（文件 {MaxFiles:N0} / 目录 {MaxDirs:N0}），本轮枚举被截断：索引可用但不全";
                CoreLog.WarnOnce("索引被配额截断", _problem);
            }
            LoadStats(ScanCapped ? QbarPhase.ReadyCapped : QbarPhase.Ready);
            CalibrateLoop(generation, token);
        }
        catch (OperationCanceledException)
        {
            Volatile.Write(ref _building, 0);
            Volatile.Write(ref _starting, 0);
            SetPhase(QbarPhase.Interrupted);
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _building, 0);
            Volatile.Write(ref _starting, 0);
            CoreLog.Error("建立文件索引失败", ex);
            SetPhase(QbarPhase.Failed);
            _problem = ex.Message;
        }
        finally
        {
            /* 活体线程账的减法点：放在 finally 的**第一步**。
             *
             * 为什么是第一步：走到这里的线程已经不再碰 writer 了（Writer 的每一处使用都在
             * try 体内），所以这一刻正是"可以安全 Close writer"的时刻；把减法压在
             * <see cref="ReleaseWorkerSlot"/> 后面的话，它内部要进 <see cref="Gate"/> 排队，
             * 排多久不确定，<see cref="WaitLiveWorkersExit"/> 就会多等一段与 writer 无关的时间。
             */
            Interlocked.Decrement(ref _liveWorkers);
            /* ★ G-02：worker 的**每一个**出口都要把槽位放掉（v1.7.97）。
             *
             * 以前这里没有 finally，而失败/取消出口有 6 个（:567 boot delay 被取消、
             * :599 / :624 索引打开失败、:741 扫描被取消、以及两个 catch）——
             * 它们全都只复位 _starting、不复位 _started。后果三级放大：
             *   ① EnsureAwake 的 `if (_started == 1) return;` 永远命中 → 索引再也唤不醒；
             *   ② Query 里每个按键都在后台查询线程上 WaitReady(4500) 白等 4.5 秒再返回空；
             *   ③ Delete / Upsert 的休眠闸门（`_lazy && _started == 0`）永久失效。
             *
             * 判据必须带 generation：成功路径以 CalibrateLoop(generation, token) 收尾，
             * 它**阻塞到 token 取消或 generation 变化**，这期间 _started 必须保持 1
             * （"已经有一个 worker 在跑"）。无条件 finally 会把成功路径也废掉。
             * ReleaseWorkerSlot 内部按 _startedGeneration 判归属，两种情况都覆盖。 */
            ReleaseWorkerSlot(generation);
        }
    }

    /// <summary>
    /// 打开索引；**只在索引真的坏了的时候**清空目录再打开一次。
    ///
    /// 为什么需要自愈：段文件被杀软/同步盘删掉之后（实测会出现
    /// `FileDoesNotExist("...term")`），`ipidx_open` 直接失败，而旧实现只是把状态设成
    /// "索引打开失败"就 return —— 程序此后**永远**停在这个状态，只能靠用户手动删目录。
    ///
    /// 判定必须严：只有 -4（目录/元数据坏了）与 -7（段文件缺失）才清空。
    /// -6 是"创建写入器失败"，更可能是**另一个进程正占着索引**或权限不足 ——
    /// 这两种情况下清空目录等于删掉用户那份还能用的索引。
    ///
    /// 返回 0 = 打开成功；其它 = 失败（<see cref="TantivyApi.LastError"/> 有原因）。
    /// <paramref name="healed"/> 为真表示这次是"清空重建"救回来的 —— 调用方必须
    /// 当成"没有可沿用的索引"，走全量重建。
    /// </summary>
    internal static int OpenIndexWithRecovery(string dir, out bool healed)
    {
        healed = false;
        int rc = TantivyApi.OpenEx(dir);
        if (rc == 0) { RememberOpen(dir); return 0; }
        if (rc != -4 && rc != -7) return rc;

        string reason = TantivyApi.LastError;
        CoreLog.Warn("索引损坏，已清空重建：" + reason);

        /* 留痕：--index-status 的「问题」一行要能看出"这次启动重建过"，
         * 否则用户只会看到"索引已就绪"，而索引其实是空的（正在重建）。 */
        _recoveryNote = "本次启动因索引损坏重建过（清空原因：" + reason + "）";

        TantivyApi.Close();
        TryClearIndex(dir);
        if (string.Equals(dir, IndexDir, StringComparison.OrdinalIgnoreCase))
        {
            try { if (File.Exists(StatePath)) File.Delete(StatePath); }
            catch (Exception ex) { CoreLog.Swallow(ex, "删除损坏索引的状态文件"); }
        }

        rc = TantivyApi.OpenEx(dir);
        healed = rc == 0;
        if (healed) RememberOpen(dir);
        return rc;
    }

    /// <summary>
    /// 把 ipidx 的返回码翻成**用户能照着动作**的一句话，原生原话附在末尾。
    ///
    /// 为什么单独翻 -6：现场（2026-12-12）用户只看到「索引打开失败」，而原生原话是
    /// `创建写入器失败：Failed to acquire Lockfile … Os { code: 5, PermissionDenied }` ——
    /// 对着这句话他既不知道是谁占着，也不知道下一步该做什么。这里给出唯一能动手的
    /// 那两件事（关掉多余进程 / 再点一次重建），原生原话留在末尾给排查用（它包含
    /// "到底是谁的锁"这一层信息，翻译掉就没了）。
    ///
    /// 其它返回码原样返回 <see cref="TantivyApi.LastError"/>：-4（坏索引）/ -7（缺段）
    /// 自带清楚的原因，再包一层反而是噪音。
    /// </summary>
    /// <param name="rc"><see cref="TantivyApi.OpenEx"/> 的返回码。</param>
    private static string OpenFailText(int rc)
    {
        if (rc == -6)
        {
            return "索引写入器被占用（同一份索引同时只能有一个写入器）：多半是另一个 Input Plus 进程"
                   + "正开着它，或上一轮索引线程还没退干净。关掉多余的那个进程，再点一次「重建索引」。"
                   + "原生原话：" + TantivyApi.LastError;
        }
        return TantivyApi.LastError;
    }

    /// <summary>当前索引里有多少条文档（读不到就当 0）。</summary>
    private static long CurrentDocCount()
    {
        IndexStats stats = TantivyApi.Stats();
        return stats.Ok ? stats.Docs : 0;
    }

    /// <summary>
    /// 枚举节流器：按**实测速度**自适应，把索引线程压到大约一半的占空比。
    ///
    /// 为什么按时间而不是按条数：目录枚举的速度在不同机器上差一个量级
    /// （SSD/机械盘/网络盘、单层一万个文件 vs 几百个）。按"干满 40ms 就歇 40ms"
    /// 自适应，慢盘上几乎不额外拖慢，快盘上也不会把一整核吃干净。
    /// 索引晚建一会儿没关系，前台输入不能被抢 —— 用户的体感取决于后者。
    /// </summary>
    private sealed class ScanPacer
    {
        private readonly Stopwatch _work = Stopwatch.StartNew();
        private int _steps;

        internal void Step(CancellationToken token)
        {
            if ((++_steps & 255) != 0) return;
            long ms = _work.ElapsedMilliseconds;
            if (ms < 40) return;
            _work.Restart();
            if (token.IsCancellationRequested) return;
            Thread.Sleep((int)Math.Min(40, ms));
        }
    }
    /// <summary>扫一个根。返回 false 表示被取消。</summary>
    /// <param name="idempotent">
    /// 索引里**已经有**这个根的内容时传 true：每一批都走"先删后加"。
    /// 全量重建（索引目录刚被清空）时传 false，省掉几十万次无用删除。
    /// 这个参数是必须的：整根重扫（watcher 溢出 / 快照里目录消失）跑在同一条路径上，
    /// 只加不删就会把整棵子树写成两份 —— 用户看到的是"每个文件都出现两遍"。
    /// </param>
    private static bool ScanRoot(string root, ref long files, ref long dirs, CancellationToken token, int generation,
        bool idempotent = false)
    {
        var batch = new List<IndexDoc>(BuildBatchDocs);
        var pacer = new ScanPacer();
        var stack = new Stack<(string Path, int Depth, long Mtime)>();
        long rootMtime = DirMtimeTicks(root);
        stack.Push((root, 0, rootMtime));
        var enumWatch = new Stopwatch();

        while (stack.Count > 0)
        {
            if (IsRoundStale(token, generation)) return false;

            /* ★ 2026-12-11：writer 判死之后再看"是不是真的写不进去了"。
             *
             * 真机现场：writer 在第 15 秒被判死，之后**仍有批次写进去**（同一轮 280 批被拒、
             * 十二万条落盘）。那种情况继续扫是有收益的 —— 这一轮反正不会写完成标记，
             * 多写进去的每一条下次搜索都能用上。所以停扫的判据不是"判死过"，
             * 而是"判死过，且已经 WriterDeadGraceMs 没写进去任何一批"。
             *
             * 只读托管字段，不碰原生调用 —— 它在扫描热路径上，每个目录都要过一次。 */
            if (Volatile.Read(ref _writerDead) == 1
                && Environment.TickCount64 - Volatile.Read(ref _lastWriteOkMs) > WriterDeadGraceMs)
                return false;

            (string dir, int depth, long dirMtime) = stack.Pop();

            /* 用 EnumerateFileSystemInfos 而不是 EnumerateFileSystemEntries + FileInfo：
             * 后者每一条都要再发一次 stat（大小 / 修改时间 / 是不是目录），
             * 几十万条就是几十万次额外系统调用。FileSystemInfo 的属性是目录枚举时
             * 由 WIN32_FIND_DATA 一并带回来的。 */
            List<FileSystemInfo>? children;
            enumWatch.Restart();
            try { children = EnumerateInfos(dir); }
            catch (Exception ex) { CoreLog.Swallow(ex, "枚举目录"); continue; }
            finally { AddMs(ref _enumMs, enumWatch.ElapsedMilliseconds); }
            if (children == null) continue;

            /* ★ NEW-01 补完（v1.7.98）：枚举**回来之后**必须再核一次代次。
             * EnumerateInfos 是一次不可中断的调用，在大目录上能阻塞几秒到几十秒 ——
             * 这段时间里用户完全可能点「重建索引」把这一轮取消并换主。
             * 循环顶上那道检查只在"弹出下一个目录之前"生效，于是被取消的这一轮
             * 会在新一轮已经开始（甚至已经 TryClearIndex 完）之后继续往下走，
             * 把上一轮的批次 FlushBatch 进**新一轮的索引**里 ——
             * 症状是重建后同一个文件搜出两条。 */
            if (IsRoundStale(token, generation)) return false;

            /* 目录快照：只记"真的枚举过、且 children > 0"的目录（空目录的 mtime 变化
             * 对索引没有意义 —— 它下面没有任何条目要补）。 */
            NoteStamp(dir, dirMtime, children.Count);

            foreach (FileSystemInfo entry in children)
            {
                /* ★ NEW-01 补完（v1.7.98）：这一道也必须看代次，不能只看 token。
                 * 一个目录里可能有几十万条 entry，这一趟 foreach 本身就要跑几百毫秒到
                 * 几秒（每 512 条还要 FlushBatchTimed 一次、pacer 每 256 条最多睡 40 ms）。
                 * 只判 token 的话，用户在 foreach 中途点「重建索引」换主之后，这一轮
                 * 还会把剩下的批次一批批 FlushBatch 进**新一轮**的索引 ——
                 * 症状同样是"重建后同一个文件搜出两条"。
                 * 代价：多一次 Volatile.Read（x86 上就是一条 mov），相对后面的
                 * MakeDoc 分配 + 属性读取可以忽略。 */
                if (IsRoundStale(token, generation)) return false;

                string path = entry.FullName;
                bool isDir;
                long size = 0;
                int day = -1;
                long childMtime = 0;
                try
                {
                    isDir = (entry.Attributes & FileAttributes.Directory) != 0;
                    if (!isDir) size = ((FileInfo)entry).Length;
                    if (!isDir) day = QbarSyntaxValues.ToDay(entry.LastWriteTime);
                    else childMtime = entry.LastWriteTimeUtc.Ticks;
                }
                catch { continue; }

                if (isDir)
                {
                    if (QbarRoots.Skip(entry.Name)) continue;
                    /* 自己的数据目录（日志/段文件/settings）永远不进索引：
                     * 否则索引自己的写入会立刻变成 watcher 事件，形成自激回路。 */
                    if (QbarRoots.IsOwnData(path)) continue;
                    /* ★ 2026-12-11：配额判据改成**只看本轮**（以前是
                     * `Interlocked.Read(ref _dirs) + dirs`，把"索引里已有的目录数"
                     * 和"这一轮这根扫到的目录数"加在一起 —— 两个口径不同的量）。
                     *
                     * 那个加法会有两种读法，两种都错：
                     *   · 若 `_dirs` 跟着每次 commit 涨（它确实会，RefreshCounters 就在
                     *     每次 commit 后刷它），判据等于"2 × 已扫目录数"，上限 200,000
                     *     在扫到十万个目录时就被提前用光；
                     *   · 若此刻 `_dirs` 还是上一轮留下的数（整根重扫、增量重扫都会这样），
                     *     配额直接少掉十几万个。
                     * 两种读法都会让枚举**静默**停在一个随机的目录上，后面的整棵子树
                     * 连文件带目录一起消失 —— 现场就是"重建成功、Done=true，但只有
                     * 136k 里的 89k 个目录"。配额本身是对的（防跑飞），错的只是它的口径。 */
                    if (Interlocked.Increment(ref _roundDirs) > MaxDirs)
                    {
                        Volatile.Write(ref _scanCapped, 1);
                        continue;
                    }
                    dirs++;
                    stack.Push((path, depth + 1, childMtime));
                    long docTick = Stopwatch.GetTimestamp();
                    batch.Add(MakeDoc(path, true, 0, 0, depth + 1, entry.Name));
                    Interlocked.Add(ref _makeDocTicks, Stopwatch.GetTimestamp() - docTick);
                }
                else
                {
                    /* 自己的数据目录里的**文件**也必须跳过。
                     *
                     * 目录那一支早就有这道闸（见上面 isDir 分支），文件这一支一直漏着 ——
                     * 于是 `InputPlus Data\file-index-tantivy\*.idx / *.term / *.store`
                     * 这些段文件被写进了索引本身。而它们每 commit 一次都会改 mtime，
                     * 下一次校准的 mtime diff 就认为"D 盘变了" → 重扫 → 重写索引 →
                     * 段文件又变 …… **自激回路**：实测稳定吃满 4 个核、段数在 54~198
                     * 之间来回震荡、`Done=true` 之后 CPU 还在涨，用户看到的是"开了索引
                     * 整个软件就卡"。watcher 那条路有 `IsOwnData` 过滤，扫描/校准这条
                     * 路的文件分支没有，两边不对称才是这个 bug 的根。
                     *
                     * 放在尺寸判断之前：`MaxFiles` 的配额不该被自己的段文件占掉。 */
                    if (QbarRoots.IsOwnData(path)) continue;
                    /* 同目录那一支的说明：配额只算本轮，不把索引里的存量叠进来。 */
                    if (Interlocked.Increment(ref _roundFiles) > MaxFiles)
                    {
                        Volatile.Write(ref _scanCapped, 1);
                        continue;
                    }
                    files++;
                    long docTick = Stopwatch.GetTimestamp();
                    batch.Add(MakeDoc(path, false, size, day, depth + 1, entry.Name));
                    Interlocked.Add(ref _makeDocTicks, Stopwatch.GetTimestamp() - docTick);
                }

                if (batch.Count >= BuildBatchDocs) FlushBatchTimed(batch, idempotent);
                pacer.Step(token);
            }

            if (batch.Count > 0) FlushBatchTimed(batch, idempotent);
        }

        /* 这里**不强制 commit**：多根并行扫的时候每个根强制提交一次，
         * 就是 9 个段 + 9 次合并，合并本身比写还贵。提交交给 "5000 条 / 2 秒"
         * 的常规节奏，最后全部扫完再统一提交一次。 */

        /* ★ NEW-01 补完（v1.7.98）：这一刀是这条链上最后一处缺口。
         * while 循环只在"弹出下一个目录之前"判代次，所以它正常退出（栈空）之后、
         * 走到这里之前，代数仍然可能已经被换掉。Flush 会把上一轮残留的批次提交进
         * 新一轮的索引。返回 false 与被取消等价：Worker 那一侧会记成"这一轮作废"
         * 并走干净的收尾（见 RecordScanRootResult / IsRoundCancelled）。 */
        if (IsRoundStale(token, generation)) return false;

        Flush(force: false);
        return true;
    }

    private static void FlushBatchTimed(List<IndexDoc> batch, bool idempotent)
    {
        var watch = Stopwatch.StartNew();
        if (idempotent) ApplyUpsertDocs(batch);
        else FlushBatch(batch);
        AddMs(ref _flushMs, watch.ElapsedMilliseconds);
    }

    private static void AddMs(ref long target, long ms) => Interlocked.Add(ref target, ms);

    private static long TicksToMs(long ticks)
        => ticks <= 0 ? 0 : ticks * 1000L / Stopwatch.Frequency;

    private static List<FileSystemInfo>? EnumerateInfos(string dir)
    {
        var list = new List<FileSystemInfo>(32);
        try
        {
            var info = new DirectoryInfo(dir);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0 && (info.Attributes & FileAttributes.Directory) != 0)
            {
                // 符号链接 / OneDrive 占位目录：跟进去会绕圈或者把内容拖到本地。
                // 只有带 ReparsePoint 的才跳过，普通目录照扫。
                if ((info.Attributes & FileAttributes.Offline) != 0) return list;
            }
            foreach (FileSystemInfo entry in info.EnumerateFileSystemInfos())
                list.Add(entry);
        }
        catch (UnauthorizedAccessException) { return list; }
        catch (IOException) { return list; }
        catch (Exception ex) { CoreLog.Swallow(ex, "枚举目录"); return list; }
        return list;
    }

    private static IndexDoc MakeDoc(string path, bool isDir, long size, int day, int depth, string? name = null)
    {
        string leaf = name ?? Path.GetFileName(path);
        string pinyin = "";
        string initials = "";
        if (QbarPinyin.HasCjk(leaf))
        {
            pinyin = QbarPinyin.Full(leaf);
            initials = QbarPinyin.Initials(leaf);
        }
        return new IndexDoc
        {
            Path = path,
            IsDir = isDir ? 1 : 0,
            Size = size,
            Day = day,
            Depth = depth > 0 ? depth : QbarNameScore.DepthOf(path),
            Pinyin = pinyin,
            PinyinInitials = initials,
        };
    }
}
