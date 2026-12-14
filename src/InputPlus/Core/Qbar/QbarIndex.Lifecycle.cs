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
/// Qbar 文件索引的生命周期：启动 / 上膛 / 空闲睡眠 / worker 槽 / 重建 / 停止
/// （第二批拆分，从 <c>QbarIndex.cs</c> L1360–1898 切出）。
///
/// 全仓锁密度最高的一段：<c>lock (Gate)</c> 5 处 + <c>lock (WriteGate)</c> 2 处，全在本文件内。
/// _started / _starting / _startedGeneration 三兄弟的释放顺序（见 <c>Stop</c> 末尾那段注释）
/// 是"关机时不会锁死索引"的唯一保证。
///
/// ★ 外部契约：<c>StartCore</c> 用 <c>new Thread</c> 起的 <c>Worker</c>，<b>定义在 <c>QbarIndex.Build.cs</c></b>。
/// </summary>
internal static partial class QbarIndex
{
    // ─────────────────────────── 生命周期 ───────────────────────────

    /// <summary>
    /// 启动时调一次。幂等、非阻塞：索引已经建好就只拉起 watcher；
    /// 没建好（或根目录变了 / 上次没扫完）就在后台重建。
    /// </summary>
    internal static void Start()
    {
        try
        {
            if (!EagerMode)
            {
                /* 按需模式：Start() 的语义是"有人要用了" —— 上膛 + 唤醒。
                 * 开机那一条路径走的是 Arm()（只上膛，不开索引）。 */
                if (!Arm()) return;
                EnsureAwake("start");
                return;
            }

            if (!Arm()) return;
            StartCore();
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "启动文件索引");
            SetPhase(QbarPhase.StartFailed);
            _problem = ex.Message;
        }
    }

    /// <summary>
    /// 只"上膛"：记住按需模式、起空闲检查定时器，**绝不打开索引**。
    /// 开机路径调这个；返回 false = 这台机器/这个进程根本不该建索引。
    /// </summary>
    internal static bool Arm()
    {
        /* 自检会构造大量测试数据，绝不能顺手把用户整块盘扫一遍。
         * 自检里要验真实索引时显式调 PublishForTest（它只索引给定的一棵夹具树）。 */
        if (IsSelfTestProcess())
        {
            SetPhase(QbarPhase.SelfTest);
            Volatile.Write(ref _cannotStart, 1);
            return false;
        }

        /* 诊断开关：CLP_NO_INDEX=1 时完全不碰索引（不打开、不扫、不提交）。 */
        if (Environment.GetEnvironmentVariable("CLP_NO_INDEX") == "1")
        {
            SetPhase(QbarPhase.Disabled);
            Volatile.Write(ref _cannotStart, 1);
            CoreLog.Warn("CLP_NO_INDEX=1：本次运行不建索引、不挂监视，搜索只剩非索引来源");
            return false;
        }

        if (!TantivyApi.IsAvailable)
        {
            SetPhase(QbarPhase.Unavailable);
            _problem = TantivyApi.StatusText;
            Volatile.Write(ref _cannotStart, 1);
            CoreLog.Warn("文件索引未启动：" + TantivyApi.StatusText);
            NoticeOnce("文件搜索不可用：" + TantivyApi.StatusText
                       + " · 设置 → 搜索 →「索引与后端」可查看状态");
            return false;
        }

        if (!EagerMode) ArmLazy();
        return true;
    }

    /// <summary>上膛：记下"按需模式"，起一个空闲检查定时器。绝不打开索引。</summary>
    private static void ArmLazy()
    {
        if (Interlocked.Exchange(ref _lazy, 1) == 1) return;

        _armedTicks = Environment.TickCount64;
        Interlocked.Exchange(ref _lastUseTicks, _armedTicks);
        SetPhase(QbarPhase.OnDemand);
        CoreLog.Info("文件索引：按需模式（启动不打开；空闲 "
                     + (IdleSleepMs / 60000) + " 分钟释放）");
        StartIdleTimer();

        /* 顺手打扫历史索引副本（1.09 GB 那种），只在后台做一次、只删一周没动过的。
         * 放到线程池：扫目录 + 统计大小要几十毫秒，不能占启动那几百毫秒的预算。 */
        System.Threading.Tasks.Task.Run(() =>
        {
            try { IndexHousekeeping.CleanupStaleCopies(AppPaths.DataDir); }
            catch (Exception ex) { CoreLog.Swallow(ex, "清理索引历史副本"); }
        });
    }

    private static void StartIdleTimer()
    {
        if (Interlocked.Exchange(ref _idleTimerStarted, 1) == 1) return;
        _idleTimer = new System.Threading.Timer(_ => IdleTick(), null,
            dueTime: 30_000, period: 30_000);
    }

    /// <summary>每 30 秒看一次：连续 IdleSleepMs 没有查询 → 关掉索引释放内存。</summary>
    private static void IdleTick()
    {
        try
        {
            if (Volatile.Read(ref _lazy) == 0) return;

            long last = Interlocked.Read(ref _lastUseTicks);
            if (last == 0) last = _armedTicks;
            if (Environment.TickCount64 - last < IdleSleepMs) return;

            bool open = Volatile.Read(ref _started) == 1 || Volatile.Read(ref _ready) == 1;
            if (!open) return;

            Sleep();
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "索引空闲释放"); }
    }

    /// <summary>关掉索引：取消 worker、停 watcher、释放 writer 与 mmap。</summary>
    private static void Sleep()
    {
        CoreLog.Info("文件索引：空闲 "
                     + (IdleSleepMs / 60000) + " 分钟没有查询，关闭索引释放内存");
        try { Stop(); } catch (Exception ex) { CoreLog.Swallow(ex, "索引休眠"); }

        Interlocked.Exchange(ref _started, 0);
        Volatile.Write(ref _starting, 0);
        Volatile.Write(ref _ready, 0);
        Volatile.Write(ref _awake, 0);
        SetPhase(QbarPhase.Asleep);
    }

    /// <summary>
    /// 需要索引了：没打开就打开（不阻塞，后台线程干活）。
    ///
    /// 只由"真正要查/要写"的入口调用；启动路径永远不走这里。
    /// </summary>
    internal static void EnsureAwake(string reason)
    {
        try
        {
            Touch();
            if (Volatile.Read(ref _lazy) == 0)
            {
                /* 旧行为（常驻）不归唤醒管；但"索引不知怎么被留在未打开"时，
                 * 这条路上**没有别人会管它**（StartCore 只在按需模式下才被唤醒调到），
                 * 所以顺手补开一次。EnsureQueryable 只读、不看熔断、
                 * 并且会避开"worker 正在启动 / 正在跑"的时刻。 */
                if (!Ready) EnsureQueryable(reason);
                return;
            }
            if (IsSelfTestProcess()) return;
            if (Environment.GetEnvironmentVariable("CLP_NO_INDEX") == "1") return;
            if (!TantivyApi.IsAvailable) return;
            if (Ready || Starting) return;
            if (Volatile.Read(ref _started) == 1) return;        // 已经有一个 worker 在跑

            CoreLog.Info("文件索引：按需唤醒（" + reason + "）");
            Volatile.Write(ref _skipBootDelay, 1);               // 用户等着呢，别睡 15 秒
            StartCore();
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "索引按需唤醒"); }
    }

    /// <summary>记一次"有人在用索引"，空闲计时从这一刻重新算。</summary>
    internal static void Touch() => Interlocked.Exchange(ref _lastUseTicks, Environment.TickCount64);

    /// <summary>等索引就绪（只在后台查询线程上调；超时就先返回空结果，下一拍再查）。</summary>
    private static void WaitReady(int timeoutMs)
    {
        long until = Environment.TickCount64 + timeoutMs;
        while (!Ready && Environment.TickCount64 < until) Thread.Sleep(15);
    }

    /// <summary>
    /// 占住 worker 槽位并分配这一轮的 generation。
    ///
    /// **记账只有这一处**：<see cref="StartCore"/> 与 <see cref="RequestRebuild"/> 都走这里，
    /// 返回值就是即将交给 <see cref="Worker"/> 的那个数 —— 调用方拿到的 generation 与
    /// Worker 写进 <c>_doneGeneration</c> 的那个数因此必然相同。
    ///
    /// 以前不是这样：<see cref="RequestRebuild"/> 自己先 <c>++_generation</c> 一次、
    /// <see cref="StartCore"/> 里又 <c>++_generation</c> 一次，于是「重建索引」按钮拿到 G+1，
    /// Worker 写下的却是 G+2，<see cref="IsRebuildDone"/> **恒假** —— 按钮永远报"还在建"，
    /// 而索引 40 秒后确实建完了。
    /// </summary>
    /// <returns>这一轮的 generation；0 = 槽位已经被别的 worker 占着，本次不起线程。</returns>
    private static int ClaimWorkerSlot()
    {
        lock (Gate)
        {
            if (Volatile.Read(ref _started) == 1) return 0;   // 已经有一个 worker 在跑

            /* ★ R2-02（v1.7.98）：换主之前必须把上一轮的 CTS **先取消**。
             *
             * 以前这里是裸的 `_cts = new CancellationTokenSource();` —— 旧 CTS 被直接覆盖丢弃，
             * 既不 Cancel 也不 Dispose。能走到这一行说明 `_started == 0`，也就是上一轮已经放掉槽位；
             * 而上一轮手里**还可能攥着这个 token**：
             *   · `ReleaseWorkerSlot`（worker 的 finally）**不碰 _cts**，所以正常收尾的 worker
             *     走的是"槽位放了、token 还活着"；
             *   · Worker 的 fire-and-forget 快照 diff（`Task.Run` + 先睡 60 秒）拿的正是这个 token。
             * 于是在旧 token 从未被取消的情况下换主，那个 Task 睡醒后
             * `!diffToken.IsCancellationRequested` 仍然为真，就会拿**旧代数**去跑
             * `CalibrateFromStamps` —— 对着新一轮的索引做 17 万目录的 diff + upsert。
             *
             * 取消是安全的：`_started == 0` 意味着上一轮已经死了，攥着旧 token 的只剩
             * 上一轮的遗留物，取消它们正是想要的。
             *
             * **故意不 Dispose**：旧 token 仍可能被在途操作持有 ——
             * `CalibrateLoop` 阻塞在 `token.WaitHandle.WaitOne(...)` 上，
             * `CalibrateFromStamps` 把 token 交给了 `Parallel.ForEach`。
             * 对在途操作 Dispose CTS 会让它们抛 ObjectDisposedException
             * （`WaitHandle` 访问 / 并行迭代），那是**新引入**的失败模式。
             * 不 Dispose 的代价只是 `WaitHandle` 那个内核句柄等到 GC 终结器才回收
             * （每次重建一个），换来的是不在热路径上制造异常 —— 这里选后者。 */
            _cts?.Cancel();
            _cts = new CancellationTokenSource();
            int generation = ++_generation;
            _startedGeneration = generation;
            Interlocked.Exchange(ref _started, 1);
            return generation;
        }
    }

    /// <summary>
    /// worker 收尾时放掉槽位 —— <see cref="Worker"/> 的 <c>finally</c> 调的就是它。
    ///
    /// 判据是"槽位是不是还归这一轮"：新 worker 接手必先经过 <see cref="ClaimWorkerSlot"/>，
    /// 它会把 <c>_startedGeneration</c> 换成自己的 generation；<see cref="Stop"/> 与
    /// <see cref="RequestRebuild"/> 则把槽位清成 0。两种情况下老 worker 都不能再动
    /// <c>_started</c> —— 否则会把刚接手的新 worker 的槽位抢掉，两个 worker 同时对
    /// 同一份索引开写。
    ///
    /// 整段在 <see cref="Gate"/> 里，与 <see cref="ClaimWorkerSlot"/> 互斥，
    /// 所以"置 _started=1"与"换 generation"之间没有可被插进来的窗口。
    /// </summary>
    private static void ReleaseWorkerSlot(int generation)
    {
        lock (Gate)
        {
            if (_startedGeneration != generation) return;   // 槽位已经换主了：不是我的，别碰
            _startedGeneration = 0;
            Interlocked.Exchange(ref _started, 0);
            /* _starting 也要一并放掉：EnsureAwake 的唤醒闸门是 `Ready || Starting`，
             * 只放 _started 的话这条闸门照样把索引卡死。 */
            Volatile.Write(ref _starting, 0);
        }
    }

    /// <summary>
    /// 在**不是** finally 的出口上把启动闸门 <c>_starting</c> 放掉 —— 但只在"没人会替我放"的时候
    /// （★ NEW-03 / v1.7.98）。
    ///
    /// 为什么需要它：<see cref="ReleaseWorkerSlot"/> 按 <c>_startedGeneration</c> 判归属，
    /// 槽位一旦**换主**（新 worker 接手）或被 <see cref="RequestRebuildCore"/> / <see cref="Stop"/>
    /// 清成 0，它就整段 return —— <c>_starting</c> 于是漏在调用方手里。
    /// <see cref="EnsureAwake"/> 的唤醒闸门是 <c>Ready || Starting</c>，<c>_starting</c> 卡在 1
    /// 就等于索引再也唤不醒，而且 <see cref="Query"/> 里每个按键都要在后台查询线程上
    /// <see cref="WaitReady"/> 白等 4.5 秒再返回空。
    ///
    /// 为什么不能无条件 <c>Volatile.Write(ref _starting, 0)</c>：槽位换主意味着**已经有新 worker
    /// 接手**，它的 <c>_starting=1</c> 会被老 worker 一把抹掉，<c>--index-status</c> 会提前放行。
    /// 所以判据是「槽位已经不属于我 **且** 还没有人接手」才清。
    ///
    /// 整段在 <see cref="Gate"/> 里，与 <see cref="ClaimWorkerSlot"/> 互斥，
    /// 所以"清 _starting"与"新 worker 接手"之间没有可被插进来的窗口。
    /// </summary>
    /// <param name="generation">调用方这一轮的 generation；0 = 调用方从没占过槽位。</param>
    private static void ReleaseStartingIfOrphaned(int generation)
    {
        lock (Gate)
        {
            if (generation > 0 && _startedGeneration == generation) return;   // 槽位还是我的 → finally 会放
            if (_startedGeneration != 0) return;                              // 有新 worker 接手 → 别碰它的
            Volatile.Write(ref _starting, 0);                                 // 没人会放 → 自己放
        }
    }

    /// <summary>真正打开索引 + 后台建/校准（旧 Start 的主体）。</summary>
    /// <returns>这一轮 worker 的 generation；0 = 本次没有起线程。</returns>
    private static int StartCore()
    {
        int generation = 0;
        try
        {
            if (Volatile.Read(ref _started) == 1) return 0;   // 便宜的早退（真正的判据在 Gate 里）

            string[] roots = QbarRoots.Compute();
            generation = ClaimWorkerSlot();
            if (generation == 0) return 0;
            _roots = roots;

            /* ★ 传**局部变量** generation，不是再读一次 Volatile.Read(ref _generation)：
             * 两次读之间可能有另一个 StartCore 插进来又自增一次，那样这个线程拿到的
             * 就不是它自己那一轮的 generation，槽位归属与记账会错位。 */
            var thread = new Thread(() => Worker(roots, generation))
            {
                IsBackground = true,
                Name = "qbar-file-index",
                Priority = ThreadPriority.BelowNormal,
            };
            thread.Start();

            /* ★ v1.7.75：正文索引**不再跟着文件名索引一起启动**。
             *
             * 它是最大的一块常驻开销（写缓冲 + 191MB mmap + 抽正文的 CPU），
             * 而用户大多数时候只按文件名搜。现在由 ContentIndex.EnsureAwake()
             * 在"真的要查正文"或用户点「重建正文索引」时才打开。 */
            return generation;
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "启动文件索引");
            if (generation > 0) ReleaseWorkerSlot(generation);
            /* ★ NEW-03（v1.7.98）：generation==0 说明 QbarRoots.Compute() 抛了、这次根本没占到槽位
             * （典型现场：RequestRebuildCore 刚把老槽位清成 0，这里又起不来）。
             * 那时老 worker 走的是"被取消"出口、finally 的 ReleaseWorkerSlot 又按归属 return，
             * _starting 没人放 —— 索引从此再也唤不醒。这里无条件兜一刀（按归属判，不会抹掉别人的）。 */
            ReleaseStartingIfOrphaned(generation);
            SetPhase(QbarPhase.StartFailed);
            _problem = ex.Message;
            return 0;
        }
    }

    /// <summary>丢弃索引并重建（设置页「重建索引」按钮）。</summary>
    /// <returns>这一轮重建的 generation；调用方拿它问 <see cref="IsRebuildDone"/>。</returns>
    internal static int RequestRebuild() => RequestRebuildCore(dryRun: false);

    /// <summary>
    /// <see cref="RequestRebuild"/> 的实现。抽成带 <paramref name="dryRun"/> 的一个方法，
    /// 是为了让自检能走**同一段记账代码**（放槽位 + <see cref="ClaimWorkerSlot"/>），
    /// 而不必真删 state.json、真起一个扫全盘的 worker —— 自检不能花 40 秒满核扫盘。
    /// </summary>
    private static int RequestRebuildCore(bool dryRun)
    {
        int generation = 0;
        try
        {
            CancelAndAbandonWorkerSlot();
            /* 纯内存的这几个字段先立起来：界面要在**点下去那一拍**就看到进度条，
             * 而不是先干等（接班最多 3 秒）再变。它们没有落盘副作用，位置可挪。 */
            Interlocked.Exchange(ref _ready, 0);
            SetPhase(QbarPhase.Rebuilding);
            _problem = "";
            /* 用户点的重建 = 明确的需求：直接起 worker，不要走"按需上膛"那条路，
             * 也不要睡启动那 15 秒。 */
            Volatile.Write(ref _skipBootDelay, 1);

            /* ── 先接班，再开门（2026-12-12 现场故障）────────────────────────
             *
             * ① 撞锁的是**同一进程内的老 writer**。<see cref="Worker"/> 里的顺序是
             *    "先 <see cref="OpenIndexWithRecovery"/>（内部 index.writer_with_options）
             *    、后 <c>TantivyApi.Close()</c>"，而 tantivy 同一份索引目录只允许一个
             *    IndexWriter —— 抢不到锁返回
             *    `IoError(Os { code: 5, PermissionDenied })`，ipidx_open 于是返回 -6。
             *    Windows 上同进程内一样不行，tantivy 的错误原文就写着
             *    "in this process or in a different process"。
             *
             * ② 旧顺序注定了第一跳必撞锁：GUI 里 writer 是常驻的（重建/沿用两条路最后都进
             *    <see cref="CalibrateLoop"/>，只有 <see cref="Stop"/> 才关），所以用户点
             *    「重建索引」时**必然**已经有一个 writer 在手，新 worker 那一跳永远失败 →
             *    状态跳到 <see cref="QbarPhase.OpenFailed"/> → 界面「索引打开失败」，
             *    而进度条判据看到 OpenFailed 提前 return 放掉 _starting，条子立刻折叠。
             *
             * ③ 这里**先等老线程退出、再关 writer、最后才 StartCore 开门**，顺序与正文索引
             *    <see cref="ContentIndex.RequestRebuild"/>（2026-12-11 同型修复）一致。
             *    等待有界（3 秒）且超时也继续往下走：真卡住的老 worker 只能靠关掉 writer 让
             *    它那一跳失败退出，在这里 fail-fast 等于把用户这次点击作废。
             *    放在 SetPhase(Rebuilding) **之后**是有意的：界面在看到进度条的同时开始等待，
             *    而不是先干等 3 秒再变。
             *
             * 只有真重建才动 writer：自检走 dryRun 时不许碰真实索引（否则一条用例就能把
             * 用户那份索引的 writer 关掉）。 */
            if (!dryRun)
            {
                WaitLiveWorkersExit(3000);
                /* 一定要在 lock 里 Close()：老 worker 可能正抱着 <see cref="WriteGate"/>
                 * 提交最后一批，lock 本身就把"它还没出临界区"这段时间等掉了。 */
                lock (WriteGate) { TantivyApi.Close(); }
            }

            /* ── 删 state.json 排在"接班"之后（顺序是刻意的）──────────────────
             *
             * 必须把 state.json 一起删掉：Worker 复用旧索引的判断依据就是它
             * （Done=true 且根目录一致）。只清 _ready 不删状态文件的话，
             * "重建"会变成"再打开一次已经建好的索引"，按钮点了没反应。
             *
             * 但它**必须**排在"等老线程退出 + 关 writer"之后。删这个文件是
             * **不可回滚的副作用**，而上面那两行是唯一还可能失败的一步：
             * 以前"先删再起 worker"，一旦 worker 在第一跳就撞锁失败（-6），
             * 索引数据一条没少，却把「可沿用」这个标记弄丢了 —— 下一次冷启动
             * 只能整份清空重扫（现场 131 MB / 41 万条，见 2026-12-12 故障）。
             * 现在的顺序下，失败就失败在"什么都没动过"的状态上。 */
            if (!dryRun)
            {
                try { if (File.Exists(StatePath)) File.Delete(StatePath); }
                catch (Exception ex) { CoreLog.Swallow(ex, "删除索引状态"); }
            }

            generation = dryRun ? ClaimWorkerSlot() : StartCore();
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "重建文件索引");
        }
        return generation;
    }

    /// <summary>
    /// 「点了重建」的第一步：取消在跑的 worker 并把槽位放掉（★ v1.7.98 抽成方法，
    /// 自检通过 <c>AbandonWorkerSlotForTest</c> 打的是同一段代码）。
    ///
    /// 整段在 <see cref="Gate"/> 里，与 <see cref="ClaimWorkerSlot"/> / <see cref="ReleaseWorkerSlot"/>
    /// 互斥。**故意不碰 <c>_starting</c>** —— 那盏灯归老 worker 自己按归属放
    /// （见 <see cref="ReleaseStartingIfOrphaned"/>）；在这里替它放掉会抹掉
    /// 刚接手的新 worker 的灯。
    /// </summary>
    private static void CancelAndAbandonWorkerSlot()
    {
        lock (Gate)
        {
            _cts?.Cancel();
            /* ★ 「点了重建却什么都没重建」的第二个口子（v1.7.13）：
             * 下面删 state.json 可能失败（索引目录被占用 / 杀软捏住），
             * 而 Worker 判定"能不能沿用旧索引"的依据就是这个文件 ——
             * 删不掉就等于没重建，它会把老索引重新打开、几百毫秒后置就绪，
             * 用户看到的是"点了一下，弹了句已就绪，什么都没发生"。
             * 所以再立一个一次性的强制标记：Worker 看到它就绝不走沿用那条路。 */
            Volatile.Write(ref _forceRebuild, 1);
            /* 槽位先放掉，老 worker 收到取消就会退出；它的 finally 看到槽位已经
             * 不归它（_startedGeneration 被清成 0）就不会再碰 _started。
             * 注意这里**不**再自增 _generation —— 自增只在 ClaimWorkerSlot 里发生一次，
             * 口径统一之后 RequestRebuild 的返回值才等于 Worker 写下的那个数。 */
            _startedGeneration = 0;
            Interlocked.Exchange(ref _started, 0);
        }
    }

    /// <summary>
    /// 有界等待：等**所有**活着的索引线程退出（100 ms 一次轮询 <see cref="_liveWorkers"/>，
    /// 最多 <paramref name="maxMs"/> 毫秒）。
    ///
    /// 为什么只轮询一个计数、不用 <c>Thread.Join</c>：线程句柄根本没保存 ——
    /// <see cref="StartCore"/> 里那个 <c>Thread</c> 是个 fire-and-forget 的局部变量。
    /// 而这里要等的正是"上一轮那个还留在 <see cref="CalibrateLoop"/> 里打转的线程"，
    /// 它才是攥着 writer 的那一个，没有句柄可用就只能靠计数认它。
    /// 风格照 <see cref="ContentIndex.WaitBuildingExit"/>（正文索引 2026-12-11 同型修法）。
    ///
    /// 超时**也继续往下走**：真卡住的老 worker 只能靠关掉 writer 让它下一跳失败退出；
    /// 在这里 fail-fast 等于把用户这次点击作废 —— 他要的是重建，不是一句"另一个线程还在忙"。
    /// </summary>
    /// <returns>true = 计数已经归零；false = 等到超时仍有人活着（已记日志说明）。</returns>
    private static bool WaitLiveWorkersExit(int maxMs)
    {
        int waited = 0;
        while (Interlocked.CompareExchange(ref _liveWorkers, 0, 0) > 0 && waited < maxMs)
        {
            Thread.Sleep(100);
            waited += 100;
        }
        int alive = Interlocked.CompareExchange(ref _liveWorkers, 0, 0);
        if (alive > 0)
        {
            CoreLog.Warn($"重建文件索引：等上一轮索引线程退出已超过 {maxMs}ms（仍活着 {alive} 个），"
                         + "继续下一步：关掉 writer 会让它那一跳失败退出，本轮重建照常进行");
            return false;
        }
        return true;
    }

    /// <summary>
    /// 这一轮重建建完了没有（v1.7.13）。
    ///
    /// 为什么不能用 <see cref="Ready"/> 判：`_ready` 是"索引里有文档"这个**缓存事实**，
    /// 重建过程中任何一次打开/统计都可能把它重新置 1，于是"刚点了重建"会立刻被读成
    /// "已经就绪" —— 用户看到的就是"点了一下就提示已就绪，但什么都没重建"。
    /// 这里改成按 **generation** 对账：只有 Worker 跑完一轮**全量**建索引才会写下
    /// 这个 generation，别的路径不会碰它。
    /// </summary>
    internal static bool IsRebuildDone(int generation)
        => generation > 0 && Volatile.Read(ref _doneGeneration) == generation;

    /// <summary>最近一次全量建索引完成的 generation（0 = 本次进程还没建过）。</summary>
    internal static int DoneGeneration => Volatile.Read(ref _doneGeneration);

    /// <summary>正在建索引时已经扫过多少个文件（进度用，v1.7.13）。</summary>
    internal static long ScannedFiles => Interlocked.Read(ref _scanFiles);

    /// <summary>正在建索引时已经扫过多少个目录（进度用，v1.7.13）。</summary>
    internal static long ScannedDirs => Interlocked.Read(ref _scanDirs);

    /// <summary>
    /// 这一轮重建还在跑吗（v1.7.13，「重建索引」按钮用它决定要不要继续等）。
    ///
    /// 三种"没在跑"要分开，不能一律等到超时：
    ///   ① 建完了（<see cref="IsRebuildDone"/>）；
    ///   ② 建失败了（<see cref="Problem"/> 有内容）；
    ///   ③ 请求根本没生效（既不在建、也不在准备，而且已经过了宽限）。
    /// 宽限 3 秒是给"Worker 线程刚被唤起、两个标记都还是 0"那几毫秒留的 ——
    /// 否则点下去的下一拍就会被判成"没在跑"，又变成"点了没反应"。
    /// 纯函数：自检可以直接喂时间戳，不需要真建一遍索引。
    /// </summary>
    internal static bool RebuildStillRunning(int generation, long nowTick, long requestedAtTick)
    {
        if (IsRebuildDone(generation)) return false;
        if (Problem.Length > 0) return false;
        if (Building || Starting) return true;
        return nowTick - requestedAtTick < 3000;
    }

    internal static void Stop()
    {
        try
        {
            lock (Gate)
            {
                _cts?.Cancel();
                _generation++;
                /* ★ 槽位一并放掉（v1.7.97）。
                 * 以前这里只自增 _generation，_started 一直留着 1 —— 只有走 Sleep()
                 * 那条路才会被清。直接调 Stop()（退出、异常收尾）之后 _started 永远停在 1，
                 * EnsureAwake 的 `if (_started == 1) return;` 就把索引彻底锁死，再也唤不醒。
                 * 放掉之后老 worker 的 finally 看到 _startedGeneration 不归它，也不会再碰。 */
                _startedGeneration = 0;
                Interlocked.Exchange(ref _started, 0);
                /* ★ NEW-03（v1.7.98）：_starting 也要放。
                 * 槽位被清成 0 之后，老 worker 的 finally 走 ReleaseWorkerSlot 会直接 return，
                 * _starting 于是永久停在 1 —— EnsureAwake 的 `Ready || Starting` 闸门从此命中。
                 * 这里与 _started 在同一个 Gate 临界区里一起放，没有可被插进来的窗口。 */
                Volatile.Write(ref _starting, 0);
            }
            QbarIndexWatcher.StopAll();
            /* ★ v1.9.40：先停掉到点提交的定时器（只 Change 不 Dispose，之后还可再武装）；
             * 否则它可能在下面 Close() 之后才醒过来，对着已关闭的 writer 空转。 */
            try { _commitTimer?.Change(Timeout.Infinite, Timeout.Infinite); }
            catch (Exception ex) { CoreLog.Swallow(ex, "停止索引提交定时器"); }
            /* ★ 2026-12-12：关闭 writer 会丢掉所有没提交的文档，留底清单跟着一起作废 ——
             * 留着它只会在下一次打开索引之后被当成"待重放"重新塞进去，
             * 而那些文档要么已经被重扫补上（重复），要么属于上一轮的旧目录树（幽灵）。 */
            lock (WriteGate)
            {
                /* ★ v1.9.40：关 writer 之前尽力把 pending 落盘。
                 * 以前这里直接 Close()：空闲 30 分钟释放内存那条路（Sleep() → Stop()）
                 * 会把 pending 静默丢掉 —— 刚新建/改名的文件既搜不到、磁盘上也没留一丝痕迹，
                 * 没人知道它为什么搜不到。失败时照旧被 Close() 丢弃（下文那条留底作废仍然成立）。
                 *
                 * 落完（或放弃）**必须把 pending 清零**：不管这次 commit 成没成，
                 * 紧接着的 Close() 之后 writer 里一个待提交文档都没有了。不清的话
                 * `PendingCommits` 会带着一个幽灵数回到界面（「待提交 N 条」永不消失），
                 * 下一次唤醒后 `CommitTick` 还会对着"已经不存在的 N 条"白提交一次。 */
                if (Volatile.Read(ref _pendingSinceCommit) > 0)
                {
                    CommitLocked();
                    Interlocked.Exchange(ref _pendingSinceCommit, 0);
                }
                TantivyApi.Close(); ForgetPendingReplayLocked();
            }
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "停止文件索引"); }
    }
}
