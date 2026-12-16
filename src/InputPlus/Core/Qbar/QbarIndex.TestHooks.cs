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
/// Qbar 文件索引的自检 seam（第一批拆分，从 <c>QbarIndex.cs</c> L5438–5890 切出，
/// 对应源文件 banner「测试钩子」+「自检专用 seam（只包真实字段与真实方法，不复制逻辑）」）。
///
/// 一组的原因：判据只有一条 —— 名字以 <c>ForTest</c> 结尾，或者是 <c>IsSelfTestProcess</c> /
/// <c>PublishForTest</c> 这类只为自检存在的入口。它们没有生产调用点（只有 <c>SelfTest*.cs</c> 调），
/// 整块搬出去对运行时行为零影响。
///
/// ★ **不要把这个文件改名成 SelfTest.*.cs**：<c>InputPlus.csproj</c> 在
/// <c>IncludeDiagnostics=false</c> 时整份排除 <c>SelfTest*.cs</c>。改名会让这些 seam 被移除、
/// 而 QbarIndex 里的调用方还在，最小发布形态直接编译失败。
/// </summary>
internal static partial class QbarIndex
{
    // ─────────────────────────── 测试钩子 ───────────────────────────

    /// <summary>本进程是不是在跑 `--selftest`。</summary>
    internal static bool IsSelfTestProcess()
    {
        try
        {
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "--selftest", StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
        catch { return false; }
    }

    /// <summary>
    /// 自检专用：把给定的一棵夹具树建成索引并**发布成当前索引**。
    ///
    /// 为什么需要这个入口：引擎、拼音检索、模糊兜底走的都是进程级的这一份索引，
    /// 而自检要的是"确定的那几棵树、确定的那些文件"。没有它，那几组用例只能去查
    /// 用户的真实磁盘，断言就得跟着机器内容漂。
    ///
    /// 返回写入的文件数；0 表示没建成（这时上层断言会立刻看出来）。
    /// </summary>
    internal static int PublishForTest(string root)
    {
        try
        {
            if (!IndexNative.IsAvailable) return 0;

            string dir = Path.Combine(Path.GetTempPath(), FixtureDirPrefix + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            lock (_fixtureDirs) _fixtureDirs.Add(dir);

            lock (WriteGate)
            {
                IndexNative.Close();
                /* 换到夹具目录了：上一个索引里没提交的文档与这棵夹具树无关，别带过去 —
                 * 自检之间必须互不污染，否则一条用例的残留会让另一条"多出一条命中"。 */
                ForgetPendingReplayLocked();
                if (!IndexNative.Open(dir))
                {
                    _problem = "夹具索引打不开：" + IndexNative.LastError;
                    return 0;
                }
                /* 夹具目录也要记账：自检里"补开"走的是这条目录，不是默认索引目录。 */
                RememberOpen(dir);

                var docs = new List<IndexDoc>(256);
                var stack = new Stack<string>();
                stack.Push(root);
                int files = 0;
                DropStampSink();
                EnsureStampSink();
                while (stack.Count > 0)
                {
                    string current = stack.Pop();
                    string[] children;
                    try { children = Directory.GetFileSystemEntries(current); }
                    catch { continue; }
                    NoteStamp(current, DirMtimeTicks(current), children.Length);
                    foreach (string child in children)
                    {
                        bool isDir = Directory.Exists(child);
                        docs.Add(MakeDoc(child, isDir, isDir ? 0 : new FileInfo(child).Length,
                            isDir ? 0 : QbarSyntaxValues.ToDay(File.GetLastWriteTime(child)), 0));
                        if (isDir) stack.Push(child);
                        else files++;
                    }
                }

                /* 走**统一的写入口**（删旧 + 加新 + 提交，提交失败会重开索引重放这一批），
                 * 不在这里另写一份 add+commit：火绒会在刚建好的目录上瞬时捏住 .store，
                 * 裸 commit 失败一次就等于整套夹具索引没发布出去，后面几十条断言全废。 */
                ApplyUpsertDocs(docs, jsonLegacy: true);

                IndexStats fixtureStats = IndexNative.Stats();
                if (!fixtureStats.Ok || fixtureStats.Docs <= 0)
                {
                    _problem = "夹具索引写入失败：" + (fixtureStats.Error.Length > 0
                        ? fixtureStats.Error
                        : IndexNative.LastError);
                    return 0;
                }
                Interlocked.Exchange(ref _pendingSinceCommit, 0);
                Interlocked.Exchange(ref _ready, 1);
                Interlocked.Exchange(ref _builtAtTicks, DateTime.Now.Ticks);
                /* 根目录也要跟着换成这棵夹具树：校准（Calibrate / CalibrateFromStamps）
                 * 走的是 `_roots`，不换的话自检里调校准等于对着空列表空转。 */
                _roots = new[] { root };
                WriteDirStamps(_roots);
                DropStampSink();
                RefreshCounters(commit: false);
                SetStatusFromCounts(QbarPhase.Ready);
                return files;
            }
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "建立夹具索引");
            _problem = ex.Message;
            return 0;
        }
    }

    /// <summary>
    /// 这个路径是不是<b>我们自己建</b>的夹具索引目录。
    ///
    /// 单独抽成纯函数是因为清理动作**会删目录树**：判据错一次的后果不是"少删一个"，
    /// 而是"删掉别人的目录"。所以判据要能被断言钉住（见 `SelfTest.QbarIndex`），
    /// 而不是散落在 `if (dir.StartsWith(...))` 里靠肉眼保证。
    ///
    /// 只认**最后一段目录名**的前缀，不做任何路径规范化/去尾斜杠的宽容处理：
    /// 传进来的是 `Path.Combine` 出来的目录路径，带尾斜杠就说明调用方拿错了东西。
    /// </summary>
    internal static bool IsFixtureDir(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        string name = Path.GetFileName(path);
        if (name.Length <= FixtureDirPrefix.Length) return false;
        return name.StartsWith(FixtureDirPrefix, StringComparison.Ordinal);
    }

    /// <summary>自检夹具索引还留着几个临时目录（收尾前后各读一次就能证明没漏）。</summary>
    internal static int FixtureDirCountForTest
    {
        get { lock (_fixtureDirs) return _fixtureDirs.Count; }
    }

    /// <summary>
    /// 删掉本轮自检开过的夹具索引目录，返回真正删掉的个数。
    ///
    /// 由 `SelfTest.Run` 在写报告**之前**调一次。为什么是"本轮记过账的那些"而不是
    /// 去 `%TEMP%` 里按前缀扫：扫前缀会把**另一个正在跑的自检进程**的目录一起删掉
    /// （两个进程同时自检时真的会发生，那时对方正拿着 writer 在写），
    /// 而名单里的每一个都是本进程自己建的、此刻必然没有别的进程在用。
    ///
    /// 还开着的那个要先 <see cref="IndexNative.Close"/>：Windows 上段文件被 writer 持有，
    /// 直接删会留下半个目录（这比不删更糟，下次 `OpenEx` 会读到残缺索引）。
    /// 删失败只记日志不抛：收尾清理不该把一次本来全绿的自检变成崩溃。
    /// </summary>
    internal static int CleanupFixtureDirsForTest()
    {
        string[] dirs;
        lock (_fixtureDirs)
        {
            if (_fixtureDirs.Count == 0) return 0;
            dirs = _fixtureDirs.ToArray();
            _fixtureDirs.Clear();
        }

        int deleted = 0;
        foreach (string dir in dirs)
        {
            /* 名单也可能被污染（比如将来有人往里塞了别的路径）：再判一次前缀。 */
            if (!IsFixtureDir(dir)) continue;
            try
            {
                if (string.Equals(IndexNative.CurrentDir, dir, StringComparison.OrdinalIgnoreCase))
                {
                    lock (WriteGate) { IndexNative.Close(); }
                }
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                    deleted++;
                }
            }
            catch (Exception ex)
            {
                CoreLog.Swallow(ex, "删除夹具索引目录");
            }
        }
        return deleted;
    }

    /// <summary>
    /// 自检专用：直接喂一个 watcher 批次给写入路径（不依赖真实文件系统事件）。
    ///
    /// F02：等价于"当前轮"的批次 —— 令牌未取消 + 当前代次，所以代次闸放行，行为与旧版一致。
    /// 要造"上一轮的过期批次"请用带 token/generation 的重载。
    /// </summary>
    internal static void OnWatcherBatchForTest(WatcherBatch batch)
        => OnWatcherBatch(batch, CancellationToken.None, Volatile.Read(ref _generation));

    /// <summary>自检专用：显式指定代次（用来断言"过期批次被拒"/"令牌已取消的批次被拒"）。</summary>
    internal static void OnWatcherBatchForTest(WatcherBatch batch, CancellationToken token, int generation)
        => OnWatcherBatch(batch, token, generation);

    /// <summary>自检专用：走一次唯一写入口并返回真正写进去的条数。</summary>
    internal static int UpsertForTest(IReadOnlyList<string> paths) => ApplyUpsert(paths);

    /// <summary>自检专用：走一次唯一的删除入口（不依赖 watcher，也不看空闲状态）。</summary>
    internal static int DeleteForTest(IReadOnlyList<string> paths) => ApplyDelete(paths);

    /// <summary>自检专用：走一次前缀删除入口（TD-10，不依赖 watcher，也不看空闲状态）。</summary>
    internal static int DeletePrefixForTest(string dir) => ApplyDeletePrefix(dir);

    /// <summary>自检专用：前缀重试账上还有几个待补删的前缀（0 = 干净）。</summary>
    internal static int PrefixRetriesPendingForTest
    {
        get { lock (WriteGate) return _retryPrefixes.Count; }
    }

    /// <summary>
    /// 自检专用：接下来 <paramref name="count"/> 次删除强制失败（0 = 关掉）。
    ///
    /// "删除失败"在健康机器上一次都不发生，不注入就只能等杀软偶然捏一下 ——
    /// 而这一轮要钉的不变式（**删不掉就不许 add**）必须每次跑自检都被真的走一遍。
    /// </summary>
    internal static void SetDeleteFaultForTest(int count)
        => Interlocked.Exchange(ref _deleteFaultLeft, Math.Max(0, count));

    /// <summary>
    /// 自检专用：直接重放一份"先删后加"清单 —— 打的就是自愈那一步真正调用的
    /// <see cref="ReplayOps"/>（含它里面的删除守卫与提交）。
    ///
    /// 为什么不从这里真造一次 commit 失败来触发：那要靠 `icacls` 卡住 `.store`，
    /// 时好时坏、还会被杀软顺手救活，断言就成了"有时红有时绿"。清单是重放的**全部**输入，
    /// 直接喂给它，测的仍然是生产代码本身。
    /// </summary>
    internal static bool ReplayForTest(IReadOnlyList<string> stale, IReadOnlyList<string> paths,
                                       out int planned, out int accepted, out string stop)
    {
        var ops = new List<PendingWrite>();
        if (stale.Count > 0)
            ops.Add(new PendingWrite { IsDelete = true, Paths = new List<string>(stale) });

        var docs = new List<IndexDoc>(paths.Count);
        foreach (string path in paths)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists) continue;
                docs.Add(MakeDoc(path, false, info.Length, QbarSyntaxValues.ToDay(info.LastWriteTime), 0));
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "自检重放取文档"); }
        }
        if (docs.Count > 0) ops.Add(new PendingWrite { Docs = docs });

        lock (WriteGate)
        {
            bool ok = ReplayOps(ops, false, out planned, out accepted, out stop);
            if (ok && !IndexNative.Commit()) { ok = false; stop = "重放提交失败：" + IndexNative.LastError; }
            if (ok) RefreshCounters(commit: true);
            return ok;
        }
    }

    /// <summary>自检专用：把当前索引从全局状态里摘掉（下一次再用要重新 Open）。</summary>
    internal static void ResetForTest()
    {
        /* 生命周期那一本账走 Gate：_started / _startedGeneration / _starting 与
         * ClaimWorkerSlot / ReleaseWorkerSlot 互斥，才不会和"正在收尾的 worker"打架。
         * 两把锁**不嵌套**（先 Gate 后 WriteGate，各自独立的一段），避免与
         * TryClearIndex（只持 WriteGate）形成交叉。 */
        lock (Gate)
        {
            _startedGeneration = 0;
            Interlocked.Exchange(ref _started, 0);
            Interlocked.Exchange(ref _starting, 0);
            Interlocked.Exchange(ref _building, 0);
            /* v1.7.13 的两本账也要清：不清的话，自检里"重建"那一轮会看到
             * 上一轮留下的 doneGeneration，于是第一拍就判"建完了"。 */
            Interlocked.Exchange(ref _doneGeneration, 0);
            Interlocked.Exchange(ref _forceRebuild, 0);
            /* 2026-12-11：writer 死亡标记与连续失败计数也归零，否则一条把 _writerDead
             * 立起来的自检会把它后面的"收尾不许写 Done"断言连带染红/染绿。 */
            Interlocked.Exchange(ref _writerDead, 0);
            Interlocked.Exchange(ref _writeFailStreak, 0);
            Interlocked.Exchange(ref _droppedDocs, 0);
            _writeFault = "";
            /* ★ QA ②：自愈计数与摘要也是"本轮"的账（同 Worker 那一处）。 */
            Interlocked.Exchange(ref _healCount, 0);
            Interlocked.Exchange(ref _healLoggedCount, 0);
            Interlocked.Exchange(ref _healLogAtMs, 0);
            _lastHealText = "";
            Interlocked.Exchange(ref _reopenNoticed, 0);
            /* ★ QA ③（2026-12-12）：口径账 / 待定账 / 补开账同样归零（同 Worker 那一处）。
             * 不归零的话，前一个用例把补开计数推到阈值，后面那条"该不该补开"的断言会假红。 */
            Interlocked.Exchange(ref _replayedBack, 0);
            Interlocked.Exchange(ref _provisionalAdds, 0);
            Volatile.Write(ref _docsAtRoundStart, 0);
            Interlocked.Exchange(ref _openFailStreak, 0);
            Volatile.Write(ref _openBlockedUntil, 0);
            Volatile.Write(ref _openBlockedNoticed, 0);
            Volatile.Write(ref _queryOpenRetryAt, 0);
            Interlocked.Exchange(ref _roundDirs, 0);
            Interlocked.Exchange(ref _roundFiles, 0);
            Volatile.Write(ref _scanCapped, 0);
            Volatile.Write(ref _lastWriteOkMs, Environment.TickCount64);
            /* ★ NEW-01（v1.7.98）：这里以前还要清进程级的 _scanCancelled。
             * 现在取消标志改成每轮一个 ScanCancelFlag 对象，自检之间不存在共享状态，
             * 也就没有什么脏标记需要清 —— 反而是"在这里清上一轮的标志"这件事本身
             * 才是跨代污染的入口。 */
        }
        lock (WriteGate)
        {
            IndexNative.Close();
            /* ★ 2026-12-12：自检之间不许通过留底清单串味 —— 一条用例把 writer 关掉之后
             * 留下的"待重放"如果被下一条用例偷偷重放进去，它的断言就会看到别人的文档。 */
            ForgetPendingReplayLocked();
            /* ★ 1.9.4：失删队列与注入计数同理 —— 一条用例故意让删除失败之后，
             * 下一条用例的第一次写入会顺手把它补删掉，于是那条"可能残留"的断言假红。
             * 注入计数必须在这里归零：留在 1 会让**下一条用例**的第一次删除无辜失败。 */
            _retryDeletes.Clear();
            Volatile.Write(ref _staleQueued, 0);
            Interlocked.Exchange(ref _staleOverflow, 0);
            Interlocked.Exchange(ref _deleteFaultLeft, 0);
            _deleteError = "";
            /* TD-10：前缀重试账同理 —— 留着会让下一条用例的第一次写入顺手补删一条
             * 它根本没准备过的目录前缀（那等于删掉别人的夹具子树）。 */
            _retryPrefixes.Clear();
            Interlocked.Exchange(ref _ready, 0);
            Interlocked.Exchange(ref _docs, 0);
            Interlocked.Exchange(ref _files, 0);
            Interlocked.Exchange(ref _dirs, 0);
            SetPhase(QbarPhase.NotBuilt);
            _roots = Array.Empty<string>();
        }
    }

    // ── 自检专用 seam（只包**真实**字段与**真实**方法，不复制逻辑）──────────────
    //
    // 为什么需要它们：G-01 / G-02 / G-03 全是"状态标志不复位 / 记账口径不一致"类缺陷，
    // 而自检不能真起一个扫全盘的 worker（40 秒满核）。所以这里暴露的每一个 seam 要么
    // 直接读写真实字段，要么直接调用 Worker / RequestRebuild 真正执行的那个方法 ——
    // 断言打的是生产代码本身，不是它的副本。

    /// <summary>
    /// 自检专用：开一轮新的全量扫描 —— 打的就是 <see cref="Worker"/> 里真正执行的那句
    /// <see cref="NewScanRound"/>。
    /// </summary>
    internal static ScanCancelFlag NewScanRoundForTest() => NewScanRound();

    /// <summary>
    /// 自检专用：模拟"某个根扫完了 / 没扫完" —— 打的就是 lambda 里真正执行的那句
    /// <see cref="RecordScanRootResult"/>（<c>ScanRoot</c> 返回 false 的那个迟到写点）。
    /// </summary>
    internal static void RecordScanRootResultForTest(
        ScanCancelFlag round,
        string root,
        bool ok,
        System.Collections.Concurrent.ConcurrentBag<string> completedBag)
        => RecordScanRootResult(round, root, ok, completedBag);

    /// <summary>
    /// 自检专用：这一轮要不要作废 —— 打的就是 <see cref="Worker"/> 里真正执行的那句
    /// <see cref="IsRoundCancelled"/>。
    /// </summary>
    internal static bool IsRoundCancelledForTest(bool cancelled, ScanCancelFlag round)
        => IsRoundCancelled(cancelled, round);

    /// <summary>
    /// 自检专用：这一轮是不是已经过期 —— 打的就是 <see cref="ScanRoot"/> /
    /// <see cref="MarkDirtyAndRescan"/> / <see cref="Calibrate"/> 里真正执行的那句
    /// <see cref="IsRoundStale"/>。
    ///
    /// <paramref name="generation"/> 由调用方显式传，自检拿它和**当前真实**的
    /// <c>_generation</c> 比 —— 这样既能造出"同代（不过期）"，也能造出
    /// "换主了（过期）"，而不用真的去起一轮重建。
    /// </summary>
    internal static bool IsRoundStaleForTest(CancellationToken token, int generation)
        => IsRoundStale(token, generation);

    /// <summary>自检专用：当前真实的代数（<c>ClaimWorkerSlot</c> 是唯一自增点）。</summary>
    internal static int CurrentGenerationForTest => Volatile.Read(ref _generation);

    /// <summary>
    /// 自检专用：跑一遍 Worker 每轮全量重建开始时**真正执行**的那段复位
    /// （<see cref="ResetScanCounters"/>），返回复位之后 <paramref name="round"/> 的标志**是否还在**。
    ///
    /// 期望是 <c>true</c>：复位计数器这件事**不允许**碰任何一轮的取消标志 ——
    /// v1.7.97 的实现正是靠"在这里复位进程级标志"来修 G-01 的，而那个复位恰恰是
    /// NEW-01 跨代污染的入口（老 lambda 的迟到写落在复位之后）。
    /// </summary>
    internal static bool ResetScanCountersKeepsRoundFlagForTest(ScanCancelFlag round)
    {
        ResetScanCounters();
        return round.IsMarked;
    }

    /// <summary>
    /// 自检专用：<see cref="ReleaseStartingIfOrphaned"/> 的直调（<see cref="Worker"/> 的
    /// "这一轮被取消"出口与 <see cref="StartCore"/> 的 catch 走的就是它）。
    /// </summary>
    internal static void ReleaseStartingIfOrphanedForTest(int generation)
        => ReleaseStartingIfOrphaned(generation);

    /// <summary>自检专用：<c>_starting</c> 当前是否为 1（EnsureAwake 的唤醒闸门）。</summary>
    internal static bool StartingForTest => Volatile.Read(ref _starting) == 1;

    /// <summary>自检专用：让某个 generation 的 worker 占住槽位（等价于 ClaimWorkerSlot 的记账结果）。</summary>
    internal static void ClaimWorkerSlotForTest(int generation)
    {
        lock (Gate)
        {
            _generation = generation;
            _startedGeneration = generation;
            Interlocked.Exchange(ref _started, 1);
            Volatile.Write(ref _starting, 1);
        }
    }

    /// <summary>自检专用：worker 收尾**真正走的那段**（<see cref="Worker"/> 的 finally 就是它）。</summary>
    internal static void ReleaseWorkerSlotForTest(int generation) => ReleaseWorkerSlot(generation);

    /// <summary>
    /// 自检专用：打**真正的** <see cref="ClaimWorkerSlot"/>（★ R2-02）。
    ///
    /// 上面那个 <see cref="ClaimWorkerSlotForTest"/> 是手工记账、**完全不碰 <c>_cts</c>**，
    /// 验不了"换主时旧 CTS 必须先取消"这一条 —— 那句只在真方法里。
    /// </summary>
    internal static int ClaimWorkerSlotRealForTest() => ClaimWorkerSlot();

    /// <summary>自检专用：当前这一轮的 token（<c>_cts</c> 的那个）。</summary>
    internal static CancellationToken CurrentTokenForTest
        => Volatile.Read(ref _cts)?.Token ?? CancellationToken.None;

    /// <summary>
    /// 自检专用：「点了重建」**真正走的那段**（<see cref="RequestRebuildCore"/> 的第一步）。
    /// 它把槽位清成 0 但**不碰 <c>_starting</c>** —— 这正是 NEW-03 的现场。
    /// </summary>
    internal static void AbandonWorkerSlotForTest() => CancelAndAbandonWorkerSlot();

    /// <summary>自检专用：槽位是否被占（<c>_started</c>）。</summary>
    internal static bool WorkerSlotHeldForTest => Volatile.Read(ref _started) == 1;

    /// <summary>自检专用：当前占着槽位的 generation（0 = 空）。</summary>
    internal static int WorkerSlotGenerationForTest
    {
        get { lock (Gate) return _startedGeneration; }
    }

    /// <summary>
    /// 自检专用：按 <see cref="RequestRebuild"/> 的**真实记账**起一轮重建
    /// （放槽位 + <see cref="ClaimWorkerSlot"/>），但不删 state.json、不起 Worker 线程。
    /// </summary>
    internal static int RequestRebuildForTest() => RequestRebuildCore(dryRun: true);

    /// <summary>
    /// 自检专用：包住 <see cref="RequestRebuildCore"/> 里"先接班、再开门"的那两行
    /// （<see cref="WaitLiveWorkersExit"/> + <c>lock (WriteGate) { IndexNative.Close(); }</c>），
    /// 只包、不复制逻辑 —— 改生产代码那两行，这里跟着变。
    ///
    /// 为什么需要它：现场故障的可执行判据是"不关 writer 再开一次必然 -6、经过接班之后
    /// 必须能开"（见自检 <c>TestQbarRebuildOpen</c> 的 r2 与第三组）。这条断言如果打在
    /// 测试自己写的副本上，把生产代码里那两行删掉它照样绿 —— 而真实的重建就又回到
    /// 「索引打开失败」了。
    /// </summary>
    internal static void QuiesceWriterForTest()
    {
        WaitLiveWorkersExit(3000);
        lock (WriteGate) { IndexNative.Close(); }
    }

    /// <summary>自检专用：Worker 走到"这一轮全量建完了"那一行时真正执行的那句。</summary>
    internal static void MarkRebuildDoneForTest(int generation)
        => Volatile.Write(ref _doneGeneration, generation);

    /// <summary>
    /// v1.9.41：自检专用 —— 拿**真实的** <c>IndexState.BuiltAtOrZero()</c> 判"上一次建完"是什么时候。
    ///
    /// 只包真实方法、不复制判据：`IndexState` 是 QbarIndex 的私有嵌套类，自检造不出来，
    /// 而这条判据（FinishedAt 优先 / 回退 StartedAt / 时钟钳制）正是"重启后那一行说不说实话"
    /// 的全部逻辑，放在自检里重写一份等于钉住自己。
    /// </summary>
    internal static DateTime BuiltAtOrZeroForTest(DateTime startedAt, DateTime finishedAt)
        => new IndexState { StartedAt = startedAt, FinishedAt = finishedAt }.BuiltAtOrZero();
}
