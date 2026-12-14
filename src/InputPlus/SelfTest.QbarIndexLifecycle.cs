using System;
using System.Threading;
using InputPlus.Core.Qbar;

namespace InputPlus;

/// <summary>
/// 自检：文件索引的**生命周期记账**（G-01 / G-02 / G-03 / NEW-01 / NEW-03 / O-6）。
///
/// 这几条都是"状态标志不复位 / 记账口径不一致 / 标志跨代污染"类缺陷，**最容易写出假绿断言** ——
/// 断言一旦打在测试副本上，把修复回退掉它也不会变红。所以这里用到的每一个 seam
/// 要么直接读写生产字段，要么直接调用 <c>Worker</c> / <c>RequestRebuild</c> 真正执行的
/// 那个方法（<c>NewScanRound</c> / <c>RecordScanRootResult</c> / <c>IsRoundCancelled</c>
/// / <c>IsRoundStale</c> / <c>ResetScanCounters</c> / <c>ClaimWorkerSlot</c>
/// / <c>ReleaseWorkerSlot</c> / <c>ReleaseStartingIfOrphaned</c>
/// / <c>CancelAndAbandonWorkerSlot</c> / <c>RequestRebuildCore</c>），没有一处是复制的逻辑。
///
/// 故意**不**做"真起一个扫全盘的 worker"：那要 40 秒满核，自检不能这么跑。
/// 记账路径全部是真实代码，扫盘那一段与这几条缺陷无关。
/// </summary>
public static partial class SelfTest
{
    private static void TestQbarIndexLifecycle()
    {
        /* ── NEW-01：取消标志跨代污染（v1.7.98）────────────────────────────
         *
         * 现场：`ParallelOptions.CancellationToken` 不会强杀已经在跑的 lambda，它们会跑完
         * 并执行写点。所以"连点两次重建索引"时，上一轮被取消的 worker 的 lambda 完全可能
         * 在新一轮开始**之后**才落写。标志一旦是进程级的（v1.7.97 的 static `_scanCancelled`
         * + 在 ResetScanCounters 里复位），那个迟到的写就污染了新一轮：新 worker 扫完整盘，
         * 却在"读标志"那一行 return —— 不写 state.json、不挂 watcher、不置 _ready，
         * 用户看到的是"重建转了几分钟然后说没建起来"。
         *
         * 修法：每轮 Worker 各 new 一个 ScanCancelFlag。下面打的三个方法
         * （NewScanRound / RecordScanRootResult / IsRoundCancelled）就是 Worker 里
         * 真正执行的那三句，没有一处是复制的逻辑。 */
        QbarIndex.ResetForTest();
        var oldRound = QbarIndex.NewScanRoundForTest();
        var newRound = QbarIndex.NewScanRoundForTest();
        CheckEqual("索引：每一轮扫描必须拿到**独立**的取消标志（进程级标志是跨代污染的根）",
            ReferenceEquals(oldRound, newRound), false);

        var bag = new System.Collections.Concurrent.ConcurrentBag<string>();

        /* 上一轮的 lambda 迟到了：它扫的根没扫完（被取消 / generation 变了）。 */
        QbarIndex.RecordScanRootResultForTest(oldRound, @"C:\old-root", ok: false, bag);
        CheckEqual("索引：老 lambda 的迟到写**不能**污染新一轮（否则新 worker 扫完就白跑）",
            QbarIndex.IsRoundCancelledForTest(cancelled: false, newRound), false);

        /* 新一轮自己确实有根没扫完：标志必须生效。 */
        QbarIndex.RecordScanRootResultForTest(newRound, @"C:\new-root", ok: false, bag);
        CheckEqual("索引：新一轮自己写「没扫完」必须作废这一轮（不能因为防污染就连真取消也不认）",
            QbarIndex.IsRoundCancelledForTest(cancelled: false, newRound), true);

        /* token 取消那条路（Parallel.ForEach 抛 OperationCanceledException）不受影响。 */
        var cleanRound = QbarIndex.NewScanRoundForTest();
        QbarIndex.RecordScanRootResultForTest(cleanRound, @"C:\ok-root", ok: true, bag);
        CheckEqual("索引：全部根都扫完时这一轮不作废",
            QbarIndex.IsRoundCancelledForTest(cancelled: false, cleanRound), false);
        CheckEqual("索引：token 被取消时这一轮必须作废（与标志无关）",
            QbarIndex.IsRoundCancelledForTest(cancelled: true, cleanRound), true);
        CheckEqual("索引：扫完的根进 completedBag（记账没被改坏）",
            bag.Contains(@"C:\ok-root") && !bag.Contains(@"C:\new-root"), true);

        /* 复位计数器这件事**不允许**碰任何一轮的标志 —— v1.7.97 正是靠"在 ResetScanCounters
         * 里复位进程级标志"来修 G-01 的，而那个复位恰恰是跨代污染的入口。 */
        CheckEqual("索引：ResetScanCounters 不允许碰任何一轮的取消标志",
            QbarIndex.ResetScanCountersKeepsRoundFlagForTest(newRound), true);

        /* ── NEW-01 补完 / O-6：过期判据必须收敛到一处，且每个写点之前都要判 ──
         *
         * 这是我自己查出来的残留风险，和 NEW-01 同一个根、不同的症状：
         * NEW-01 是"索引永远建不起来"，O-6 是"重建后同一个文件搜出两条"。
         *
         * `ScanRoot` 里以前只有循环顶（弹出下一个目录之前）判了代次，
         * "EnumerateInfos 回来之后"和"逐条 entry"这两处只判 token。于是
         * EnumerateInfos 在大目录上阻塞的那几秒到几十秒里，用户只要点一次
         * 「重建索引」换主，被取消的上一轮就会继续把批次 FlushBatch 进**新一轮**的索引。
         *
         * 修法：判据收敛成 IsRoundStale，七个调用点共用（ScanRoot 四处 /
         * MarkDirtyAndRescan 两处 / Calibrate 一处）。这里打的就是那一句真实生产代码。 */
        bool StaleWith(CancellationToken t, int delta)
        {
            /* 代数只在 Start / Rebuild / Stop 时变（ClaimWorkerSlot 是唯一自增点），
             * 而自检里别的用例会起停索引。所以"读代数 → 立刻断言"之间如果代数变了
             * 就重试，避免偶发红 —— 这个用例已经在 flaky 上栽过一次。 */
            for (int attempt = 0; attempt < 20; attempt++)
            {
                int g = QbarIndex.CurrentGenerationForTest;
                bool stale = QbarIndex.IsRoundStaleForTest(t, g + delta);
                if (g == QbarIndex.CurrentGenerationForTest) return stale;
            }
            /* 20 次都撞上换主：说明索引正在被反复重建，这时候"过期"就是正确答案。 */
            return true;
        }

        CheckEqual("索引过期：同代 + token 活着 → 不过期（否则正常扫描会被自己误杀）",
            StaleWith(CancellationToken.None, 0), false);
        CheckEqual("索引过期：同代 + token 已取消 → 过期（取消必须认，不能因为防污染就不认）",
            StaleWith(new CancellationToken(canceled: true), 0), true);
        CheckEqual("索引过期：代数被换主 → 过期（上一轮不许再往新一轮的索引里写）",
            StaleWith(CancellationToken.None, +1), true);
        CheckEqual("索引过期：代数比当前还旧 → 同样过期（老 worker 迟到的 lambda）",
            StaleWith(CancellationToken.None, -1), true);
        CheckEqual("索引过期：换主 + token 也取消 → 过期（两个条件是**或**，不是与）",
            StaleWith(new CancellationToken(canceled: true), +1), true);

        /* ── G-02：worker 的每个出口都要放掉槽位 ───────────────────────────
         *
         * 以前 6 个失败/取消出口（boot delay 被取消 / 两次索引打开失败 / 扫描被取消 /
         * 两个 catch）全都只复位 _starting、不复位 _started，于是：
         *   ① EnsureAwake 的 `if (_started == 1) return;` 永远命中 → 索引再也唤不醒；
         *   ② Query 里每个按键都在后台查询线程上 WaitReady(4500) 白等 4.5 秒再返回空；
         *   ③ Delete / Upsert 的休眠闸门永久失效。 */
        QbarIndex.ResetForTest();
        CheckEqual("索引：初始槽位是空的", QbarIndex.WorkerSlotHeldForTest, false);

        QbarIndex.ClaimWorkerSlotForTest(7);
        CheckEqual("索引：worker 起来后槽位被占", QbarIndex.WorkerSlotHeldForTest, true);

        QbarIndex.ReleaseWorkerSlotForTest(7);
        CheckEqual("索引：worker 收尾必须放掉槽位（否则索引再也唤不醒）",
            QbarIndex.WorkerSlotHeldForTest, false);

        /* 判据不可省：成功路径的 worker 会在 CalibrateLoop 里一直阻塞到 token 取消或
         * generation 变化，这期间 _started 必须保持 1。无条件 finally 会把刚接手的新
         * worker 的槽位抢掉 —— 两个 worker 同时对同一份索引开写。 */
        QbarIndex.ClaimWorkerSlotForTest(7);
        QbarIndex.ClaimWorkerSlotForTest(8);       // 新一轮接手
        QbarIndex.ReleaseWorkerSlotForTest(7);     // 老 worker 这时才收尾
        CheckEqual("索引：老 worker 收尾不能抢掉新 worker 的槽位",
            QbarIndex.WorkerSlotHeldForTest, true);
        CheckEqual("索引：槽位归属已经换成新一轮",
            QbarIndex.WorkerSlotGenerationForTest, 8);
        QbarIndex.ReleaseWorkerSlotForTest(8);
        CheckEqual("索引：新 worker 自己收尾后槽位放空",
            QbarIndex.WorkerSlotHeldForTest, false);

        /* ── NEW-03：槽位换主/被清空时 _starting 放不掉（v1.7.98）───────────
         *
         * 现场：`RequestRebuildCore` 在 Gate 里把槽位清成 0，然后 `StartCore()` 没能起新
         * worker（典型是 `QbarRoots.Compute()` 抛异常 → generation 还是 0 → 不走
         * ReleaseWorkerSlot）。老 worker 走"这一轮被取消"出口，只清 _building；
         * 它的 finally 走 ReleaseWorkerSlot，按归属判据整段 return。
         * 于是 _starting 永久停在 1 —— EnsureAwake 的 `Ready || Starting` 闸门永久命中，
         * 索引再也唤不醒，而且 Query 里每个按键都要白等 4.5 秒。
         *
         * 修法：被取消出口自己补一刀，但**按归属判**（ReleaseStartingIfOrphaned）：
         * 槽位已有新 worker 接手时不能抹掉人家的灯。 */
        QbarIndex.ResetForTest();
        QbarIndex.ClaimWorkerSlotForTest(7);            // 老 worker 占住槽位，_starting=1
        QbarIndex.AbandonWorkerSlotForTest();           // 「点了重建」：槽位清成 0，不碰 _starting
        CheckEqual("索引：重建请求清掉槽位之后 _starting 还挂着（NEW-03 的现场）",
            QbarIndex.StartingForTest, true);
        QbarIndex.ReleaseWorkerSlotForTest(7);          // 老 worker 的 finally：槽位不归它 → 整段 return
        CheckEqual("索引：老 worker 的 finally 按归属 return，_starting 确实放不掉",
            QbarIndex.StartingForTest, true);
        QbarIndex.ReleaseStartingIfOrphanedForTest(7);  // 被取消出口自己补的那一刀
        CheckEqual("索引：槽位没人接手时，被取消出口必须把 _starting 放掉（否则索引再也唤不醒）",
            QbarIndex.StartingForTest, false);

        /* 反过来：槽位已经有新 worker 接手，老 worker 不能抹掉它的 _starting
         * （--index-status 会因此提前放行，读到一份"还没比完"的状态）。 */
        QbarIndex.ResetForTest();
        QbarIndex.ClaimWorkerSlotForTest(7);
        QbarIndex.AbandonWorkerSlotForTest();
        QbarIndex.ClaimWorkerSlotForTest(8);            // 新 worker 接手，_starting=1
        QbarIndex.ReleaseStartingIfOrphanedForTest(7);  // 老 worker 这时才走被取消出口
        CheckEqual("索引：槽位已有新 worker 接手时，老 worker 不能抹掉它的 _starting",
            QbarIndex.StartingForTest, true);
        QbarIndex.ReleaseWorkerSlotForTest(8);
        CheckEqual("索引：新 worker 收尾后 _starting 放掉",
            QbarIndex.StartingForTest, false);

        /* 槽位还归自己时，被取消出口不抢着放 —— 交给 finally 统一放。 */
        QbarIndex.ResetForTest();
        QbarIndex.ClaimWorkerSlotForTest(7);
        QbarIndex.ReleaseStartingIfOrphanedForTest(7);
        CheckEqual("索引：槽位还归自己时被取消出口不抢着放 _starting（交给 finally）",
            QbarIndex.StartingForTest, true);
        QbarIndex.ReleaseWorkerSlotForTest(7);
        CheckEqual("索引：finally 走完 _starting 放掉",
            QbarIndex.StartingForTest, false);

        /* ── G-03：RequestRebuild 的返回值必须等于 Worker 写下的 generation ──
         *
         * 以前 RequestRebuild 自己 ++ 一次（返回 G+1）、StartCore 里又 ++ 一次
         * （Worker 拿 G+2、_doneGeneration 写 G+2），IsRebuildDone(G+1) **恒假**：
         * 按钮永远报"还在建 / 没建起来"，而索引 40 秒后确实建完了。
         * SelfTest.QbarIndexButtons 只测纯函数那三个假值，覆盖不到这条。 */
        QbarIndex.ResetForTest();
        int gen = QbarIndex.RequestRebuildForTest();
        Check("索引：重建请求必须拿到一个正 generation", gen > 0, "拿到 " + gen);
        CheckEqual("索引：重建返回的 generation 就是 Worker 拿到的那个（口径一致）",
            QbarIndex.WorkerSlotGenerationForTest, gen);
        CheckEqual("索引：刚发起重建时还没建完", QbarIndex.IsRebuildDone(gen), false);

        QbarIndex.MarkRebuildDoneForTest(QbarIndex.WorkerSlotGenerationForTest);
        CheckEqual("索引：Worker 建完之后 IsRebuildDone(重建返回的 generation) 必须为真",
            QbarIndex.IsRebuildDone(gen), true);
        CheckEqual("索引：建完就不再算「还在跑」",
            QbarIndex.RebuildStillRunning(gen, 9_000_000, 0), false);

        /* ── R2-02：换主时旧 CTS 必须先取消（v1.7.98）──────────────────────
         *
         * 现场：`ClaimWorkerSlot` 以前是裸的 `_cts = new CancellationTokenSource();` ——
         * 旧 CTS 被直接覆盖丢弃，**既不 Cancel 也不 Dispose**。
         * 而 `ReleaseWorkerSlot`（worker 的 finally）**根本不碰 _cts**，
         * 也就是"槽位放了、token 还活着"。攥着这个活 token 的是 Worker 那个
         * fire-and-forget 的快照 diff（`Task.Run` + 先睡 60 秒）。
         * 于是换主之后它睡醒，`!diffToken.IsCancellationRequested` 仍然为真，
         * 就拿**旧代数**去跑 `CalibrateFromStamps` —— 对着新一轮的索引做 diff + upsert。
         *
         * 这里必须打**真正的** `ClaimWorkerSlot`：`ClaimWorkerSlotForTest` 是手工记账、
         * 完全不碰 `_cts`，验不了这一条。 */
        QbarIndex.ResetForTest();
        int slotGen1 = QbarIndex.ClaimWorkerSlotRealForTest();
        CancellationToken oldToken = QbarIndex.CurrentTokenForTest;
        Check("换主：起一轮必须拿到正 generation", slotGen1 > 0, "拿到 " + slotGen1);
        QbarIndex.ReleaseWorkerSlotForTest(slotGen1);   // 正常收尾：槽位放了，_cts 不碰
        CheckEqual("换主：正常收尾后上一轮的 token 还活着（ReleaseWorkerSlot 不碰 _cts —— 这就是现场）",
            oldToken.IsCancellationRequested, false);

        int slotGen2 = QbarIndex.ClaimWorkerSlotRealForTest();
        CheckEqual("换主：换主时上一轮的 token 必须被取消（否则攥着它的 fire-and-forget 任务会对着新索引写）",
            oldToken.IsCancellationRequested, true);
        CheckEqual("换主：新的一轮拿到的是全新的、未取消的 token",
            QbarIndex.CurrentTokenForTest.IsCancellationRequested, false);
        Check("换主：代数必须自增", slotGen2 > slotGen1, slotGen1 + " → " + slotGen2);

        /* 收尾：槽位与两本账都清干净，别污染后面的用例。 */
        QbarIndex.ResetForTest();
        CheckEqual("索引：收尾后槽位是空的", QbarIndex.WorkerSlotHeldForTest, false);
        CheckEqual("索引：收尾后没有残留的完成代次", QbarIndex.DoneGeneration, 0);
    }

    /// <summary>
    /// `ReadDirectoryChangesW` 读失败之后的恢复判据（P1，2026-12-16）。
    ///
    /// 原来的写法是 `if (!ok) { _onDirty(_root); return; }` —— 缓冲溢出（1022）一次，
    /// 这条根的监视线程就**永久消失**，而 `Start()` 写好的状态还停在"全部实时"，
    /// 任何 API 都看不出来。用户看到的是"新建的文件永远搜不到、改名也搜不到，重启才好"，
    /// 日志一片安静。
    ///
    /// 这里只钉判据（纯函数）。真去打爆 64KB 缓冲是另一回事：那要造出一次成千上万
    /// 条变更的风暴，在自检里既慢又不可靠。
    /// </summary>
    private static void TestQbarWatcherRecovery()
    {
        const int NotifyEnumDir = 1022;    // 缓冲溢出：内核丢了一段记录
        const int OpAborted = 995;         // 读被中断（句柄正在关 / 盘走了）
        const int InvalidHandle = 6;       // 句柄已经废了

        Check("目录监视：缓冲溢出 → 重扫后接着读（不是退出）",
            QbarIndexWatcher.Decide(NotifyEnumDir, 0) == QbarIndexWatcher.WatcherRecovery.Rescan);
        Check("目录监视：读被中断 → 关掉重开",
            QbarIndexWatcher.Decide(OpAborted, 0) == QbarIndexWatcher.WatcherRecovery.Reopen);
        Check("目录监视：句柄失效 → 关掉重开",
            QbarIndexWatcher.Decide(InvalidHandle, 0) == QbarIndexWatcher.WatcherRecovery.Reopen);
        Check("目录监视：说不清的错误先退避",
            QbarIndexWatcher.Decide(5, 0) == QbarIndexWatcher.WatcherRecovery.Backoff);

        /* 连续第 5 次才认输：4 次时还是退避，第 5 次才停。
         * 写错一格就是"网络盘抖一下这个根就永久不实时"。 */
        Check("目录监视：第 4 次失败仍是退避", QbarIndexWatcher.Decide(5, 3) == QbarIndexWatcher.WatcherRecovery.Backoff);
        Check("目录监视：第 5 次失败才停", QbarIndexWatcher.Decide(5, 4) == QbarIndexWatcher.WatcherRecovery.Stop);

        /* 溢出/失效有确定处置，不参与"连续失败"计数 —— 再多次也不许停。 */
        Check("目录监视：溢出失败 99 次也还是重扫",
            QbarIndexWatcher.Decide(NotifyEnumDir, 99) == QbarIndexWatcher.WatcherRecovery.Rescan);
        Check("目录监视：句柄失效 99 次也还是重开",
            QbarIndexWatcher.Decide(InvalidHandle, 99) == QbarIndexWatcher.WatcherRecovery.Reopen);

        CheckEqual("目录监视：退避第 0 次 = 1s", QbarIndexWatcher.BackoffMsFor(0), 1000);
        CheckEqual("目录监视：退避第 1 次 = 2s", QbarIndexWatcher.BackoffMsFor(1), 2000);
        CheckEqual("目录监视：退避第 3 次 = 8s", QbarIndexWatcher.BackoffMsFor(3), 8000);
        CheckEqual("目录监视：退避封顶 30s", QbarIndexWatcher.BackoffMsFor(9), 30_000);
        Check("目录监视：退避永远不为 0（0 = 满速自旋，会把索引线程拖死）",
            QbarIndexWatcher.BackoffMsFor(-5) > 0);

        /* ── 溢出重扫的限速（`RunCore` 里那个条件就是 ShouldRescanNow）──────────
         *
         * 为什么要有这一格：溢出改成"接着读"之后，持续高速 churn 的目录（解压、
         * 编译、同步盘）会反复溢出，每轮都整根重扫比一次 64KB 读取贵几个数量级。
         * 限速本身写错（比如把边界写成 `>`、或对 Reopen 也限速）不会红任何断言 ——
         * 症状只是"重扫晚半秒"或"句柄坏了要等半秒"，肉眼看不出来。 */
        Check("目录监视：非溢出失败不看限速（句柄失效立刻重扫）",
            QbarIndexWatcher.ShouldRescanNow(QbarIndexWatcher.WatcherRecovery.Reopen, 10_000, 10_000));
        Check("目录监视：退避/停止同样不看限速",
            QbarIndexWatcher.ShouldRescanNow(QbarIndexWatcher.WatcherRecovery.Backoff, 10_000, 10_000)
            && QbarIndexWatcher.ShouldRescanNow(QbarIndexWatcher.WatcherRecovery.Stop, 10_000, 10_000));
        Check("目录监视：第一次溢出一定重扫（限速不能吃掉第一次）",
            QbarIndexWatcher.ShouldRescanNow(QbarIndexWatcher.WatcherRecovery.Rescan, 10_000, 0));
        Check("目录监视：距上次 499ms 的溢出不再重扫（防高速 churn 把机器拖死）",
            !QbarIndexWatcher.ShouldRescanNow(QbarIndexWatcher.WatcherRecovery.Rescan, 10_499, 10_000));
        Check("目录监视：距上次正好 500ms 的溢出照常重扫（边界含等号）",
            QbarIndexWatcher.ShouldRescanNow(QbarIndexWatcher.WatcherRecovery.Rescan, 10_500, 10_000));
        CheckEqual("目录监视：重扫限速间隔就是 500ms", QbarIndexWatcher.RescanMinIntervalMs, 500);
    }
}
