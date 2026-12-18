using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using InputPlus.Core.Qbar;
using InputPlus.Core.Qbar.Search;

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

        /* ── F02：停止请求之后不许再记"降级"（v1.9.48）─────────────────────────
         *
         * 现场：`Stop()` 里 `_stop.Set()` 之后线程被叫醒、跑失败分支里的 `Degrade(...)`，
         * 把全局"不实时"计数 +1；然后再由 Stop 里的 `Recover()` 减回来 —— 一旦 Join 超时
         * （线程还活着、稍后自己退出）就会减两遍，状态字符串于是印出 "-1 个根不实时"；
         * 另一种顺序下干脆永久 +1，StopAll 之后还挂着"1 个根不实时"。
         * 现在：`Degrade` 在已请求停止时直接不计（判据是纯函数），`Recover()` 由线程退出时恰好一次。 */
        Check("F02 降级计数：已请求停止时 Degrade 不计",
            !QbarIndexWatcher.DegradeCounts(stopRequested: true, alreadyCounted: false));
        Check("F02 降级计数：未停止且未计数时才计",
            QbarIndexWatcher.DegradeCounts(false, false));
        Check("F02 降级计数：已经计过一次的不重复计（每个根恰好 +1）",
            !QbarIndexWatcher.DegradeCounts(false, true));
        Check("F02 降级计数：已停止 + 已计数同样不计",
            !QbarIndexWatcher.DegradeCounts(true, true));
    }

    /// <summary>
    /// F02：目录监视线程"能被叫醒、退出时自己结清那一票降级"。
    ///
    /// 用**真的** <see cref="QbarIndexWatcher.Start"/> 挂一个临时目录（不打假 watcher）：
    /// 起线程 → 打开目录句柄 → 等异步读。然后：
    ///   · `StopAll()` 必须在 400ms 内返回（旧实现是同步 ReadDirectoryChangesW 睡在内核里，
    ///     Stop 只能干等 `Join(500)` 超过 500ms）；
    ///   · 反复 10 轮之后全局"不实时"计数**不增**（Stop 之后不该假报降级）；
    ///   · 状态文案里不出现"不实时"。
    ///
    /// ⚠ 这会接管全局的 watcher 列表（`Start` 内部先 `StopAllLocked`）——所以放在
    /// `--only=Qbar` 的子集里跑没问题，全量里它排在其他 Qbar 用例之后（注册顺序即执行顺序）。
    /// </summary>
    private static void TestQbarWatcherStop()
    {
        Section("v1.9.48 F02 目录监视：停止能叫醒、退出结清");

        string root = Path.Combine(Path.GetTempPath(), "inputplus-watchstop-" + Environment.ProcessId);
        Directory.CreateDirectory(root);
        int degradedBefore = QbarIndexWatcher.DegradedForTest;
        long worstMs = 0;
        bool allStopped = true;

        try
        {
            for (int round = 0; round < 10; round++)
            {
                QbarIndexWatcher.Start(new[] { root }, CancellationToken.None, _ => { }, _ => { });
                var sw = System.Diagnostics.Stopwatch.StartNew();
                QbarIndexWatcher.StopAll();
                sw.Stop();
                if (sw.ElapsedMilliseconds > worstMs) worstMs = sw.ElapsedMilliseconds;
                if (QbarIndexWatcher.DegradedForTest != degradedBefore) allStopped = false;
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }

        Check("F02 停止：StopAll 在 400ms 内返回（线程被叫醒，不是干等 Join(500)）",
            worstMs < 400, "最慢 " + worstMs + "ms");
        Check("F02 停止：10 轮 Start/Stop 之后全局降级计数没涨（不会假报'1 个根不实时'）",
            allStopped && QbarIndexWatcher.DegradedForTest == degradedBefore,
            degradedBefore + " → " + QbarIndexWatcher.DegradedForTest);
        Check("F02 停止：状态文案里没有'不实时'",
            !QbarIndexWatcher.StatusText.Contains("不实时"), QbarIndexWatcher.StatusText);
    }

    /// <summary>
    /// F06：目录监视的**单消费者写队列**（<see cref="WatcherWriteQueue"/>）。
    ///
    /// 现场：`Flush()` 在监视线程上同步调 `_onBatch`（含 tantivy 提交），慢回调把监视线程
    /// 按在钩子路径上 —— 期间目录变更全部积压、溢出即丢事件。
    ///
    /// 这一组全部走真实 `Enqueue` / 真实消费线程，只用"计数差量"断言（队列是进程级静态，
    /// 别的用例也可能往里塞条目，绝对值不可信）。
    /// </summary>
    private static void TestQbarWriteQueue()
    {
        Section("v1.9.48 F06 目录监视写队列");

        /* 1) 入队不阻塞：处理一条 200ms 的批次期间连塞 3 条，Enqueue 总耗时要远小于处理耗时。 */
        WatcherWriteQueue.WaitIdle(3000);
        /* 代次必须用**当前代数**（不能写 0）：全量/`--only=Qbar` 里排在前面的用例已经换过几代，
         * 写 0 的条目会被出队时的代次闸当过期丢掉 —— 单跑这条用例时 gen 恰好是 0 才看不出来。 */
        int liveGen = QbarIndex.CurrentGenerationForTest;
        var slowDone = new ManualResetEventSlim(false);
        WatcherWriteQueue.Enqueue(new WatcherWriteQueue.Item(
            new WatcherBatch(), CancellationToken.None, liveGen,
            _ => { Thread.Sleep(200); slowDone.Set(); }));
        var enqueueWatch = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 3; i++)
            WatcherWriteQueue.Enqueue(new WatcherWriteQueue.Item(
                new WatcherBatch(), CancellationToken.None, liveGen, _ => { }));
        enqueueWatch.Stop();
        Check("F06 写队列：慢 _onBatch 不阻塞 Enqueue（监视线程不会被按死）",
            enqueueWatch.ElapsedMilliseconds < 50, enqueueWatch.ElapsedMilliseconds + "ms");
        slowDone.Wait(3000);
        WatcherWriteQueue.WaitIdle(3000);

        /* 2) FIFO 保序 */
        var order = new List<int>();
        WatcherWriteQueue.WaitIdle(3000);      // 先把上一步的尾巴清干净
        for (int i = 1; i <= 3; i++)
        {
            int n = i;
            WatcherWriteQueue.Enqueue(new WatcherWriteQueue.Item(
                new WatcherBatch(), CancellationToken.None,
                QbarIndex.CurrentGenerationForTest, _ => { lock (order) order.Add(n); }));
        }
        Check("F06 写队列：等得到排空", WatcherWriteQueue.WaitIdle(3000));
        lock (order)
        {
            CheckEqual("F06 写队列：FIFO 保序（1,2,3）", string.Join(",", order), "1,2,3");
        }

        /* 3) 过期代次的条目出队即丢，不计入 Handled */
        int handledBefore = WatcherWriteQueue.HandledForTest;
        int staleBefore = WatcherWriteQueue.DroppedStaleForTest;
        int gen = QbarIndex.CurrentGenerationForTest;
        int staleApplied = 0;
        for (int i = 0; i < 3; i++)
        {
            WatcherWriteQueue.Enqueue(new WatcherWriteQueue.Item(
                new WatcherBatch(), CancellationToken.None, gen - 1, _ => Interlocked.Increment(ref staleApplied)));
        }
        WatcherWriteQueue.Enqueue(new WatcherWriteQueue.Item(
            new WatcherBatch(), CancellationToken.None, gen, _ => { }));
        WatcherWriteQueue.WaitIdle(3000);
        CheckEqual("F06 写队列：过期代次的条目一条都没被执行", staleApplied, 0);
        Check("F06 写队列：过期代次的条目被丢弃并计数（≥3）",
            WatcherWriteQueue.DroppedStaleForTest - staleBefore >= 3,
            (WatcherWriteQueue.DroppedStaleForTest - staleBefore).ToString());
        Check("F06 写队列：当前代次的那条照常处理（Handled +1）",
            WatcherWriteQueue.HandledForTest - handledBefore == 1,
            (WatcherWriteQueue.HandledForTest - handledBefore).ToString());

        /* 4) handler 抛异常不打断后续条目 */
        int failedBefore = WatcherWriteQueue.FailedForTest;
        int handled2 = WatcherWriteQueue.HandledForTest;
        WatcherWriteQueue.Enqueue(new WatcherWriteQueue.Item(
            new WatcherBatch(), CancellationToken.None, gen, _ => throw new InvalidOperationException("selftest")));
        WatcherWriteQueue.Enqueue(new WatcherWriteQueue.Item(
            new WatcherBatch(), CancellationToken.None, gen, _ => { }));
        Check("F06 写队列：等得到排空（异常之后仍能处理完）", WatcherWriteQueue.WaitIdle(3000));
        Check("F06 写队列：handler 抛异常被吞掉并计数", WatcherWriteQueue.FailedForTest - failedBefore == 1);
        Check("F06 写队列：抛异常之后的下一条照常处理", WatcherWriteQueue.HandledForTest - handled2 == 1);

        /* 5) 溢出：丢最旧、保最新，而且计数说得出丢了几条 */
        WatcherWriteQueue.WaitIdle(3000);
        int oldestBefore = WatcherWriteQueue.DroppedOldestForTest;
        /* 先塞一条 300ms 的占位，让后面的条目在队列里堆起来 */
        WatcherWriteQueue.Enqueue(new WatcherWriteQueue.Item(
            new WatcherBatch(), CancellationToken.None, gen, _ => Thread.Sleep(300)));
        for (int i = 0; i < WatcherWriteQueue.MaxPendingForTest + 5; i++)
        {
            WatcherWriteQueue.Enqueue(new WatcherWriteQueue.Item(
                new WatcherBatch(), CancellationToken.None, gen, _ => { }));
        }
        Check("F06 写队列：溢出之后仍能排空（队列不会卡死）", WatcherWriteQueue.WaitIdle(5000));
        Check("F06 写队列：超过上限丢的是最旧的（丢弃计数 ≥5）",
            WatcherWriteQueue.DroppedOldestForTest - oldestBefore >= 5,
            (WatcherWriteQueue.DroppedOldestForTest - oldestBefore).ToString());
        CheckEqual("F06 写队列：队列上限就是 64 批", WatcherWriteQueue.MaxPendingForTest, 64);

        /* 6) 空闲即退出线程（不常驻）：排空之后最多等 1s 线程就该没了 */
        bool exited = false;
        for (int i = 0; i < 100 && !exited; i++)
        {
            exited = !WatcherWriteQueue.WorkerAliveForTest;
            if (!exited) Thread.Sleep(10);
        }
        Check("F06 写队列：空闲后消费线程退出（不常驻一个核）", exited);
    }

    /// <summary>
    /// 自检：**按目录前缀删除**（TD-10）。
    ///
    /// ## 缺陷现场
    ///
    /// 把一个文件夹改名（或者删掉一个非空目录）之后，`ReadDirectoryChangesW` 只报**目录那一条**
    /// 记录，里面的文件一条都不报。旧代码想在旧路径上枚举子树把它补齐 —— 而那条路径在记录到手时
    /// **已经不存在了**，`Directory.Exists` 恒为假、枚举恒为空。结果：目录自己那条记录被删掉，
    /// 底下**所有文件**的记录留在索引里、路径还是旧的。用户搜得到这些文件，点开是"文件不存在"，
    /// 直到 6 小时校准或整根重扫。
    ///
    /// ## 这一组断言守的是什么
    ///
    ///   ① 前缀归一化 / 紧上界 / "是否在某棵子树下" —— 判据本身，逐格钉。
    ///      这几格写错的后果是"改名之后旧文件还搜得到"或者"隔壁目录整棵消失"，
    ///      两种都不会红任何别的断言。
    ///   ② 真索引上删一棵子树：**条数必须精确减少**（多删 = 上界没收住，少删 = 区间漏了东西），
    ///      且相邻前缀（`ab` 之于 `a`）一条都不许牵连。
    ///   ③ 改名之后旧路径下一条都不剩 —— 也就是这条缺陷的症状本身。
    ///   ④ 前缀删除失败时走专属的重试账，并且**不并进**「可能残留」那本按条计数的账。
    ///
    /// ## 为什么批次是"手工拼"的
    ///
    /// 自检进程拿不到真实的目录句柄事件（`ReadDirectoryChangesW` 那条路要真的改盘上的东西、
    /// 还要等内核把记录写进 64KB 缓冲）。所以这里用**生产代码的判据** <see cref="QbarIndexWatcher.Plan"/>
    /// 决定"这一档动作该落哪几个列表"，再喂给**生产代码的处理入口**
    /// <see cref="QbarIndex.OnWatcherBatchForTest"/>。跳过的只有"把内核缓冲区解析成记录"那一步 ——
    /// 而这一步的判据（动作码 → 处置）恰好就是 `Plan` 本身，已经被钉住了。
    /// </summary>
    private static void TestQbarIndexPrefixDelete()
    {
        if (!TantivyApi.IsAvailable)
        {
            Skip("前缀删除（TD-10）", "native 库不可用：" + TantivyApi.StatusText);
            return;
        }

        /* ── ① 判据：前缀归一化 ────────────────────────────────────────
         *
         * `pathid` 存的是**小写全路径**，所以前缀必须是小写 + 以分隔符结尾。
         * 少补一个分隔符，改 `D:\a` 的名就会把 `D:\ab\...` 整棵树一起删掉。 */
        CheckEqual("前缀删除：前缀补上尾部反斜杠（不补就会误删相邻前缀）",
            QbarIndex.NormalizePrefix("D:\\a"), "d:\\a\\");
        CheckEqual("前缀删除：已经带反斜杠的前缀原样保留",
            QbarIndex.NormalizePrefix("D:\\a\\"), "d:\\a\\");
        CheckEqual("前缀删除：多个尾部分隔符收敛成一个",
            QbarIndex.NormalizePrefix("D:\\a\\\\"), "d:\\a\\");
        CheckEqual("前缀删除：正斜杠统一成反斜杠",
            QbarIndex.NormalizePrefix("D:/a"), "d:\\a\\");
        CheckEqual("前缀删除：大小写混写归一成小写（pathid 是小写全路径）",
            QbarIndex.NormalizePrefix("d:\\A\\B"), "d:\\a\\b\\");
        CheckEqual("前缀删除：前后空白不算路径的一部分",
            QbarIndex.NormalizePrefix("  D:\\A  "), "d:\\a\\");
        Check("前缀删除：空串不做前缀删除（空前缀等于整个索引）",
            QbarIndex.NormalizePrefix("") == null);
        Check("前缀删除：null 不做前缀删除", QbarIndex.NormalizePrefix(null) == null);
        Check("前缀删除：只有分隔符也不做（同空串）",
            QbarIndex.NormalizePrefix("\\\\\\") == null);
        Check("前缀删除：盘根被拒（一次能删掉几十万条，而 watcher 永远报不出盘根本身）",
            QbarIndex.NormalizePrefix("D:\\") == null && QbarIndex.NormalizePrefix("c:") == null);

        /* 相邻前缀必须是两个不同的键：这一格就是"改名误删隔壁"的最小复现。 */
        Check("前缀删除：`a` 与 `ab` 归一化之后仍是两个不同的键",
            QbarIndex.NormalizePrefix("D:\\a") != QbarIndex.NormalizePrefix("D:\\ab"));

        /* ── ①' 判据：紧上界（Rust 侧 RangeQuery 的 Excluded 边界）──────
         *
         * 归一化保证结尾是 `\`(U+005C)，+1 得到 `]`(U+005D)。这个上界是**紧**的：
         * 以 prefix 开头的字符串一定小于它，其余一定不小于它。 */
        CheckEqual("前缀删除：上界 = 前缀末位分隔符 +1（得到 ']'，紧得不能再紧）",
            QbarIndex.PrefixUpperBound("d:\\a\\"), "d:\\a]");
        Check("前缀删除：以该前缀开头的字符串都落在区间里",
            string.CompareOrdinal("d:\\a\\b.txt", "d:\\a]") < 0
            && string.CompareOrdinal("d:\\a\\", "d:\\a\\") >= 0);
        Check("前缀删除：相邻前缀（d:\\ab\\x）不在区间里（上界没收住就会误删它）",
            string.CompareOrdinal("d:\\ab\\x.txt", "d:\\a]") > 0);
        Check("前缀删除：目录自己那条记录（d:\\a，不带尾分隔符）也不在区间里 —— 所以必须两条都发",
            string.CompareOrdinal("d:\\a", "d:\\a\\") < 0);
        CheckEqual("前缀删除：空前缀的上界是空串（不抛异常，也不返回一个比下界还小的值）",
            QbarIndex.PrefixUpperBound(""), "");

        /* ── ①'' 判据：是否在某棵子树下（不含目录自己那条记录）───────── */
        Check("前缀删除：子树里的文件算在区间里",
            QbarIndex.IsUnderPrefix("d:\\a\\b.txt", "d:\\a\\"));
        Check("前缀删除：目录**自己**不算在区间里（它不带尾分隔符，必须精确删）",
            !QbarIndex.IsUnderPrefix("d:\\a", "d:\\a\\"));
        Check("前缀删除：相邻前缀不算（`d:\\ab\\x` 不在 `d:\\a\\` 下）",
            !QbarIndex.IsUnderPrefix("d:\\ab\\x.txt", "d:\\a\\"));
        Check("前缀删除：大小写不同也认（Windows 路径不分大小写）",
            QbarIndex.IsUnderPrefix("D:\\A\\B.TXT", "d:\\a\\"));

        /* ── ② 真索引：删一棵子树，条数精确减少 ───────────────────────── */
        string root = NewFixtureRoot("inputplus-qbar-prefixfix");
        try
        {
            /* 专门为"相邻前缀"造的树：`a` 与 `ab` 只差一个字符，正是"不补分隔符会误删"的那一格。
             * `c` 用来走 `FILE_ACTION_REMOVED` 那一档（删除时拿不到 isDir）。 */
            Directory.CreateDirectory(root);
            string dirA = Path.Combine(root, "a");
            string dirSub = Path.Combine(dirA, "sub");
            string dirAb = Path.Combine(root, "ab");
            string dirC = Path.Combine(root, "c");
            Directory.CreateDirectory(dirSub);
            Directory.CreateDirectory(dirAb);
            Directory.CreateDirectory(dirC);
            for (int i = 0; i < 40; i++)
                File.WriteAllText(Path.Combine(dirSub, "rain-" + i.ToString("000") + ".txt"), "x", Encoding.UTF8);
            for (int i = 0; i < 5; i++)
                File.WriteAllText(Path.Combine(dirAb, "rab-" + i.ToString("000") + ".txt"), "x", Encoding.UTF8);
            for (int i = 0; i < 10; i++)
                File.WriteAllText(Path.Combine(dirC, "rc-" + i.ToString("000") + ".txt"), "x", Encoding.UTF8);

            int files = QbarIndex.PublishForTest(root);
            Check("前缀删除：夹具树建索引成功", files >= 55, "写入 " + files + " 个文件");
            /* 夹具索引里的条数 = 4 个目录 + 55 个文件 = 59。用原生 stats 读，
             * 那才是"盘上到底有几条"，不受 _docs 这本缓存账的影响。 */
            long docs = TantivyApi.Stats().Docs;
            CheckEqual("前缀删除：夹具索引条数对得上（4 个目录 + 55 个文件）", docs, 59L);

            /* ②-a 直接调前缀删除入口：`a\` 下面有 `sub` 与 40 个文件 = 41 条。
             * **必须精确**：多删说明上界没收住（吃到 ab），少删说明区间漏了东西 ——
             * 后者正是 TD-10 的症状。 */
            CheckEqual("前缀删除：一条前缀被接受", QbarIndex.DeletePrefixForTest(dirA), 1);
            QbarIndex.Flush(true);
            long afterA = TantivyApi.Stats().Docs;
            CheckEqual("前缀删除：子树条目精确减少 41 条（40 个文件 + 子目录 sub）", afterA, docs - 41);

            var rainLeft = SearchFixture(Spec(new List<string> { "rain" }));
            CheckEqual("前缀删除：旧子树里的文件一条都搜不到", rainLeft.Count, 0);

            var rabLeft = SearchFixture(Spec(new List<string> { "rab" }));
            Check("前缀删除：相邻前缀（ab）一条都不许牵连", rabLeft.Count == 5,
                "命中 " + rabLeft.Count + " 条 · " + DescribeHits(rabLeft));

            var rcLeft = SearchFixture(Spec(new List<string> { "rc" }));
            Check("前缀删除：不相干的目录（c）同样一条不少", rcLeft.Count == 10,
                "命中 " + rcLeft.Count + " 条 · " + DescribeHits(rcLeft));

            /* ②-b `FILE_ACTION_REMOVED`（删掉一个非空目录）：这一档拿不到 isDir
             * （事件到手时路径已经没了），所以处置是"精确删 + 前缀删"都发。
             * 批次条目由生产判据 `Plan` 生成，处理走生产入口 `OnWatcherBatch`。 */
            Directory.Delete(dirC, recursive: true);
            var removedBatch = new WatcherBatch();
            (bool upsert, bool delExact, bool delPrefix, bool expand) = QbarIndexWatcher.Plan(2);
            Check("前缀删除：删除这一档不需要枚举子树（旧路径已经不在了，枚举恒为空）",
                !upsert && delExact && delPrefix && !expand);
            if (delExact) removedBatch.Deleted.Add(dirC);
            if (delPrefix) removedBatch.DeletedPrefixes.Add(dirC);
            QbarIndex.OnWatcherBatchForTest(removedBatch);
            QbarIndex.Flush(true);
            long afterC = TantivyApi.Stats().Docs;
            CheckEqual("前缀删除：删掉一个非空目录之后整棵子树消失（10 个文件 + 目录自己）",
                afterC, afterA - 11);
            var rcGone = SearchFixture(Spec(new List<string> { "rc" }));
            CheckEqual("前缀删除：被删目录里的文件搜不到了（TD-10 第二个入口）", rcGone.Count, 0);

            /* ②-c `FILE_ACTION_RENAMED_OLD_NAME`（把一个目录改名）：这是缺陷的原始现场。 */
            string dirAbNew = dirAb + "-renamed";
            Directory.Move(dirAb, dirAbNew);
            var renamedBatch = new WatcherBatch();
            (bool rsUp, bool rsDel, bool rsPrefix, bool rsExpand) =
                QbarIndexWatcher.Plan(QbarIndexWatcher.FileActionRenamedOldName);
            Check("前缀删除：改名（旧名）这一档是「精确删 + 前缀删」，不补全子树",
                !rsUp && rsDel && rsPrefix && !rsExpand);
            if (rsDel) renamedBatch.Deleted.Add(dirAb);
            if (rsPrefix) renamedBatch.DeletedPrefixes.Add(dirAb);
            QbarIndex.OnWatcherBatchForTest(renamedBatch);
            QbarIndex.Flush(true);
            long afterRename = TantivyApi.Stats().Docs;
            CheckEqual("前缀删除：改名之后整棵旧子树消失（5 个文件 + 目录自己）", afterRename, afterC - 6);
            var rabGone = SearchFixture(Spec(new List<string> { "rab" }));
            CheckEqual("前缀删除：改名之后旧路径下一条都不剩（TD-10 的症状就是这个）", rabGone.Count, 0);

            /* 新增/改名的新名那一档必须仍然补全子树：整棵目录被搬进来时，里面的文件
             * 一条都不会单独报。这一格守的是"别把 ExpandChildren 一起删掉了"。 */
            (bool upUp, bool upDel, bool upPrefix, bool upExpand) = QbarIndexWatcher.Plan(1);
            Check("前缀删除：新增这一档仍然要补全子树（整棵目录搬进来时只有目录那一条记录）",
                upUp && !upDel && !upPrefix && upExpand);
            (bool nwUp, bool nwDel, bool nwPrefix, bool nwExpand) =
                QbarIndexWatcher.Plan(QbarIndexWatcher.FileActionRenamedNewName);
            Check("前缀删除：改名（新名）这一档同样要补全子树", nwUp && !nwDel && !nwPrefix && nwExpand);
            /* 修改（mtime 变了）**不能**变成删除：它是"这个路径现在是这个样子"的
             * 重新声明。`ExpandChildren` 保持 true 是**沿旧行为**——旧代码 `case 1/3/5`
             * 是同一支，都补全子树；TD-10 只动删除那两条路，没顺手改这一档的语义。
             * 这里钉的是"别把修改误升级成前缀删除"（那会一改 mtime 就删掉整棵子树）。 */
            (bool mdUp, bool mdDel, bool mdPrefix, bool mdExpand) =
                QbarIndexWatcher.Plan(QbarIndexWatcher.FileActionModified);
            Check("前缀删除：修改这一档只写不删，且不改动前缀删除",
                mdUp && !mdDel && !mdPrefix && mdExpand);
            (bool okUp, bool okDel, bool okPrefix, bool okExpand) = QbarIndexWatcher.Plan(99);
            Check("前缀删除：没见过的动作码什么都不做（比猜一个处置安全）",
                !okUp && !okDel && !okPrefix && !okExpand);

            /* ── ④ 删不掉 → 走专属重试账 → 下一次写入前补删 ───────────── */
            long staleBefore = QbarIndex.StaleLeftDocs;
            QbarIndex.SetDeleteFaultForTest(2);           // TryDeletePrefix 的 attempts 默认 2 次
            int faulted = QbarIndex.DeletePrefixForTest(dirAbNew);
            QbarIndex.SetDeleteFaultForTest(0);
            CheckEqual("前缀删除：删不掉时返回 0（绝不假装成功）", faulted, 0);
            CheckEqual("前缀删除：删不掉的前缀进专属重试账", QbarIndex.PrefixRetriesPendingForTest, 1);
            /* 为什么**不**并进「可能残留」那本账：那里计的是"可能残留 N 条旧条目"，
             * 而一条前缀背后是未知条数（一次改名可能几千条）。写 +1 会把几千条报成 1 条。 */
            Check("前缀删除：前缀删除不并进「可能残留」那本按条计数的账",
                QbarIndex.StaleLeftDocs == staleBefore,
                "可能残留 " + staleBefore + " → " + QbarIndex.StaleLeftDocs);

            /* 任意一次写入都会先补删一次（DrainRetryPrefixes 在 ApplyAndCommitLocked 的最前面）。 */
            QbarIndex.UpsertForTest(new[] { Path.Combine(dirSub, "rain-000.txt") });
            CheckEqual("前缀删除：下一次写入前补删成功，账清零", QbarIndex.PrefixRetriesPendingForTest, 0);
        }
        finally
        {
            /* 收尾：把索引从全局状态摘掉（下一条用例要重新 Open），
             * 并把注入计数 / 两本重试账都清干净 —— 留着会让下一条用例的第一次删除无辜失败。 */
            QbarIndex.SetDeleteFaultForTest(0);
            QbarIndex.ResetForTest();
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }
    }
}
