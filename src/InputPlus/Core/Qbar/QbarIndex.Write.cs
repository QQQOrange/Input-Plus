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
/// Qbar 文件索引的写入与提交（第二批拆分，从 <c>QbarIndex.cs</c> L2749–3319 切出）。
/// 攒批（<c>FlushBatch</c>）、按条数/时间决定 commit（<c>ShouldCommit</c> / <c>MaybeCommit</c>）、提交的尽头
/// （<c>CommitLocked</c>）、以及打开索引的两本账（<c>EnsureOpenLocked</c> / <c>EnsureQueryable</c>）。
/// 失败转自愈 —— 自愈在 <c>QbarIndex.Heal.cs</c>。
///
/// ★ <c>NoteHeal</c> 的<b>唯一调用方在 <c>QbarIndex.Heal.cs</c></b>；<c>FlushBatch</c> 的唯一调用方在
/// <c>QbarIndex.Build.cs</c>（<c>FlushBatchTimed</c>）。2 个 <c>lock (WriteGate)</c> 都在本文件内。
/// </summary>
internal static partial class QbarIndex
{
    // ─────────────────────────── 写入 ───────────────────────────

    /// <summary>记下"现在打开的是哪个目录"，`Close()` 之后就靠它补开（见 <see cref="EnsureOpenLocked"/>）。</summary>
    private static void RememberOpen(string dir)
    {
        if (dir.Length > 0) _lastOpenedDir = dir;

        /* ★ QA 2026-12-12 ①：打开成功 = 门开了，补开失败的三本账一起归零
         * （计数、暂停到期时刻、暂停提示的一次性标志）。任何一个漏掉，
         * 下一次真故障都会被上一轮遗留的"暂停中"或"已经报过了"给吃掉。 */
        Interlocked.Exchange(ref _openFailStreak, 0);
        Volatile.Write(ref _openBlockedUntil, 0);
        Volatile.Write(ref _openBlockedNoticed, 0);
        Volatile.Write(ref _queryOpenRetryAt, 0);
        /* 补开失败那行日志的故障期闸门也复位：下一次故障必须能再留一条痕。 */
        Interlocked.Exchange(ref _reopenNoticed, 0);
    }

    /// <summary>
    /// 记一次补开失败：计数 +1、按故障期节流留一条痕、连续失败到阈值就暂停补开
    /// （<see cref="OpenBlockMs"/>）。
    ///
    /// **注意日志来源**：`IndexNative.OpenEx` 自己在失败时也会 `CoreLog.Warn`
    /// （IndexNative.cs:176），而那一行是**每次调用都写**的 —— QA ① 的 1,377 行噪声就是它，
    /// 不是这里的 Warn。所以这里压日志只是补充说明；真正止住风暴靠
    /// <see cref="ShouldTryReopen"/> 让调用点**根本不发** `OpenEx`。
    /// </summary>
    private static void NoteOpenFailure(int rc, string reason)
    {
        int streak = Interlocked.Increment(ref _openFailStreak);

        if (Interlocked.Exchange(ref _reopenNoticed, 1) == 0)
        {
            CoreLog.Warn($"索引仍是未打开状态，补开失败（{reason}，rc={rc}，连续 {streak} 次）："
                         + IndexNative.LastError);
        }

        if (streak >= OpenFailStreakForBlock)
        {
            Volatile.Write(ref _openBlockedUntil, Environment.TickCount64 + OpenBlockMs);
            if (Interlocked.CompareExchange(ref _openBlockedNoticed, 1, 0) == 0)
            {
                CoreLog.Warn($"连续 {streak} 次补不开索引，{OpenBlockMs / 1000} 秒内不再尝试"
                             + "（盘上索引保持原样、查询照旧，只是这一轮的新文档写不进去）。"
                             + "最后一条错误：" + IndexNative.LastError);
            }
        }
    }


    /// <summary>
    /// 补开时该用哪个目录：优先最后一次成功打开的那个；没有就退回默认目录 ——
    /// 而且**只在默认目录真的存在时**才退回。
    ///
    /// 为什么不让 `OpenEx` 去创建一个不存在的目录：那是"凭空建一份空索引"，
    /// 界面会立刻蹦出一条误导人的"索引打开失败"，索引目录还会出现在用户根本
    /// 没建过索引的位置。宁可什么都不做，等下一轮 worker 正常建。
    /// </summary>
    private static string LastKnownIndexDir
    {
        get
        {
            string dir = _lastOpenedDir;
            if (dir.Length > 0) return dir;
            return Directory.Exists(IndexDir) ? IndexDir : "";
        }
    }

    /// <summary>
    /// 索引被留在"未打开"状态时补开一次（QA 2026-12-12 ①）。<b>调用方必须持有 <see cref="WriteGate"/>。</b>
    ///
    /// 现场：6 秒拒写那一轮，<see cref="ReopenAndReplayLocked"/> 三次重放失败后的收尾
    /// `OpenEx` 正落在拒写窗口里 → 索引停在"未打开"，之后每一批都撞"索引未打开"，
    /// `--index-status` 读到 `文档总数: 0`。而 1.9.1 在同一个现场还留着 83,578 条可搜 ——
    /// 这是纯粹的可用性倒退：**新文档写不进去，不等于连旧文档都不能搜**。
    ///
    /// 凭什么不会死循环、不会把 CPU 烧掉：
    ///   · 只在 `CurrentDir` 为空时试**一次**；成功就进正常写入，失败也不原地重试；
    ///   · 熔断期内**一次 `OpenEx` 都不发**（`_commitBlockedUntil` 是
    ///     <see cref="NoteCommitFailure"/> 在连续 3 次失败后设下的 5 分钟闸）。写线程
    ///     每一批都会走到这里，没有这道闸，目录被永久拒写时就变成"每秒重开一次
    ///     492 MB 索引"—— 1.9.0 那个"手势和拖拽都失效"的现场就是它；
    ///   · 失败日志按**故障期**节流（<see cref="_reopenNoticed"/>，成功写入后复位），
    ///     既不像裸 `Warn` 那样刷 6458 条，也不像 `WarnOnce` 那样第二个窗口就彻底静音。
    ///
    /// ## ★ QA 2026-12-12 ①：**开不起来就别再问**
    ///
    /// 上面那段"熔断期内一次 `OpenEx` 都不发"只在 `_commitFailStreak >= 3` 时成立，
    /// 而**永久拒写下只会发生 1 次 commit 失败**：writer 判死之后，后续批次在
    /// <see cref="IndexNative.AddDocsBinary"/> 就失败，`Commit` 再也不被调用，
    /// 熔断永远不合上。于是这里每批都发一次 `OpenEx`（它自己每次都会 `CoreLog.Warn`）：
    /// 实测 2.6 秒 1,377 次、日志 67% 是这条、CPU 单核均值 135.6%。
    ///
    /// 现在入口有三道短路，全部在**调用 `OpenEx` 之前**（判据是纯函数
    /// <see cref="ShouldTryReopen"/>，`--selftest` 钉了四个边界）：
    ///   1. 熔断期内（提交级，5 分钟，见 <see cref="NoteCommitFailure"/>）；
    ///   2. 补开暂停期内（补开级，<see cref="OpenBlockMs"/>，见 <see cref="_openFailStreak"/>）；
    ///   3. writer 已判死且距最后一次写成功超过 <see cref="WriterDeadGraceMs"/> ——
    ///      与 `ScanRoot` 的停扫判据同形，扫描都不再产批次了，也就没有"补开让它写进去"
    ///      这回事了（宽限期内仍然试：那次判死可能只是瞬时拒写）。
    ///
    /// **故意不动 `_writerDead`**：那是"这一轮到底建成了没有"的单调账。补开成功只说明
    /// "现在能写"，不说明"这一轮没丢过东西"。清它等于伪造完成标记
    /// （<see cref="RoundIncomplete"/> 读它，`Done=true` 要不要写也看它）。
    /// </summary>
    private static bool EnsureOpenLocked(string reason)
    {
        if (IndexNative.CurrentDir.Length > 0) return true;
        if (!IndexNative.IsAvailable) return false;

        long now = Environment.TickCount64;

        /* ① 提交级熔断。pending 不动，熔断结束后还要提交。 */
        if (now < Volatile.Read(ref _commitBlockedUntil)) return false;

        /* ② 补开级暂停。**排在 OpenEx 之前**——这是消掉风暴的那一行：
         * 永久拒写下：重开重放那 3 次之后计数到阈值，这里每次探测失败都会把暂停
         * 再往后推 <see cref="OpenBlockMs"/> —— 一个 15 秒的进程总共只发 ≤ 8 次 `OpenEx`。 */
        if (now < Volatile.Read(ref _openBlockedUntil)) return false;

        /* ③ writer 判死且已超宽限 / 补开连续失败到阈值 → 直接放弃，不发 OpenEx。 */
        if (!ShouldTryReopen(Volatile.Read(ref _writerDead) == 1,
                             Interlocked.Read(ref _lastWriteOkMs),
                             now, WriterDeadGraceMs, Volatile.Read(ref _openFailStreak)))
        {
            return false;
        }

        string dir = LastKnownIndexDir;
        /* `ipidx_open` 里有一句 `create_dir_all`（src/ipidx/src/lib.rs:1018）：
         * 拿一个**已经被删掉**的目录去补开，等于在原地造一份空索引 —— 之后的写入
         * 全进黑洞，而状态页看着一切正常。补开只认"此刻真的还在"的目录。 */
        if (dir.Length == 0 || !Directory.Exists(dir)) return false;

        int rc = IndexNative.OpenEx(dir);
        if (rc != 0)
        {
            NoteOpenFailure(rc, reason);
            return false;
        }

        RememberOpen(dir);
        RefreshCounters(commit: false);
        CoreLog.Warn($"索引已补开（{reason}）：{dir} · 盘上现有 {FileCount:N0} 个文件 / {DirCount:N0} 个目录");
        return true;
    }

    /// <summary>
    /// 查询 / 诊断侧的补开（QA 2026-12-12 ①）。和写侧只差一件事：**不看写侧那两道闸**
    /// （提交级熔断 `_commitBlockedUntil` 与补开暂停 `_openBlockedUntil`）。
    /// 查询只用 1 秒节流（`_queryOpenRetryAt`）：它每次最多发一个 `OpenEx`，不会成灾，
    /// 而"拒写一结束就能搜到旧文档"是可用性的底线（见 <see cref="EnsureQueryable"/> 里的说明）。
    ///
    /// 熔断管的是"别写坏、别拿重开去烧 CPU"；这里只是把盘上**已有的**索引打开来读，
    /// 用户正等着搜索结果，让他看到 0 条是最糟的答案。成功之后：
    ///   · <see cref="RefreshCounters"/> 把真实条数读回来；
    ///   · 按**真实条数**把 `_ready` 恢复成 1 —— 一条都没有就不恢复，空的仍然算"没建好"，
    ///     不能让状态页对着空索引报"就绪"；
    ///   · 状态行同时说清"这一轮没建成"和"已有 N 条可搜"（`问题` 栏保留当时失败的原话）。
    /// </summary>
    /// <returns>true = 索引现在打开着。</returns>
    internal static bool EnsureQueryable(string reason)
    {
        if (!IndexNative.IsAvailable) return false;
        if (Environment.GetEnvironmentVariable("CLP_NO_INDEX") == "1") return false;
        /* 自检进程里索引是夹具、由用例自己 PublishForTest，查询侧不许偷偷换回上一个目录：
         * 有断言就是"ResetForTest 之后不再是就绪态"，被这里一补开就染红了。 */
        if (IsSelfTestProcess()) return false;
        if (IndexNative.CurrentDir.Length > 0) return true;
        /* worker 在跑（或正在启动）时**不许抢着开**：它自己会 `OpenEx`，而 `OpenEx`
         * 不会先关掉已经打开的索引 —— 两边同时开同一个目录，轻则撞上 writer 锁
         * （rc=-6，日志里留一条假的"打开失败"），重则写出两份 writer 抢同一份 meta。 */
        if (Starting || Volatile.Read(ref _started) == 1) return false;

        lock (WriteGate)
        {
            if (IndexNative.CurrentDir.Length > 0) return true;

            /* ★ QA ①（2026-12-12）：查询侧**只做 1 秒节流**，不跟写侧共用 `_openBlockedUntil`。
             *
             * 为什么不能共用：Phase 2 ① 的验收就是"6 秒拒写结束后，同进程里
             * `--index-status` 还能读到盘上 386,775 条" —— 那 386,775 条是拒写之前
             * 已经提交的，全部要靠这次补开才读得到。而拒写期间重开重放的三次失败
             * 会把写侧的暂停推后，拿同一个闸去挡查询，那一条就会退回
             * `文档总数 0`，可用性倒退原样复现。
             *
             * 查询侧本来也不会成灾：它是用户/诊断驱动的（每按一次键最多一次），
             * 不像扫描批次那样每秒几百次。1 秒节流足够把最坏情况压到"每秒一行日志"。 */
            long now = Environment.TickCount64;
            if (now < Interlocked.Read(ref _queryOpenRetryAt)) return false;

            string dir = LastKnownIndexDir;
            /* 同 EnsureOpenLocked：`OpenEx` 会顺手 create_dir_all，绝不拿一个已经
             * 不存在的目录去补开（那是在原地造一份空索引）。 */
            if (dir.Length == 0 || !Directory.Exists(dir)) return false;

            int rc = IndexNative.OpenEx(dir);
            if (rc != 0)
            {
                Interlocked.Exchange(ref _queryOpenRetryAt, Environment.TickCount64 + 1_000);
                NoteOpenFailure(rc, reason);
                return false;
            }

            RememberOpen(dir);
            RefreshCounters(commit: false);
            Volatile.Write(ref _awake, 1);
            if (FileCount > 0)
            {
                Interlocked.Exchange(ref _ready, 1);
                SetStatusFromCounts(QbarPhase.ReadyPartial);
            }
            CoreLog.Warn($"索引已补开（{reason}）：{dir} · 盘上现有 {FileCount:N0} 个文件 / {DirCount:N0} 个目录");
            return true;
        }
    }

    /// <summary>
    /// **唯一**的"记丢条"入口（QA 2026-12-12 ③）。所有丢条都从这一行加，
    /// 为了能一眼看清这本账到底有哪几个写入点，以及它们与"重放补回"的互斥关系：
    ///   · <see cref="FlushBatch"/> 的 add 直接失败 → 那批**从没进过 writer**，确定丢；
    ///   · <see cref="CountRetainedGapsLocked"/> → 短收的尾巴在**提交成功**那一刻结算，
    ///     而提交成功之后同一批的留底清单在同一步被放掉，没人会再重放它；
    ///   · <see cref="ReopenAndReplayLocked"/> 三次全败 → 只记"实测差值"
    ///     （`atRisk - landed`），已经落盘的那一截先减掉。
    ///
    /// 三处互斥的依据：同一批 add 要么在留底清单里（由第 2 或第 3 处结算**一次**），
    /// 要么压根没进 writer（由第 1 处结算**一次**）；清单在每次结算之后立即
    /// <see cref="ForgetPendingReplayLocked"/>，所以同一批不会走到两次结算。
    /// 只收 **add 条数**：删除没落盘的后果是"盘上留着一条旧条目"，不是少一条文档。
    /// </summary>
    private static void CountDroppedLocked(long addDocs)
    {
        if (addDocs <= 0) return;
        Interlocked.Add(ref _droppedDocs, addDocs);
    }

    /// <summary>
    /// 把留底里"短收的尾巴"（<see cref="PendingWrite.NotAccepted"/>）记进丢条。
    /// <b>只在 commit 成功那一刻调用</b>：这时它们确定没在索引里，也不会再有重放来救；
    /// 反过来重放成功了就不许记（<see cref="ReopenAndReplayLocked"/> 会整份清单重放）。
    /// </summary>
    private static void CountRetainedGapsLocked()
    {
        long gap = 0;
        foreach (PendingWrite op in _pendingOps)
            if (!op.IsDelete) gap += op.NotAccepted;
        if (gap <= 0) return;
        CountDroppedLocked(gap);
        NoteWriteFault($"写入索引短收：{gap:N0} 条没进索引（同批提交已成功，这部分补不回来）");
    }

    /// <summary>
    /// 记一次自愈成功：计数 +1、更新摘要、**按 <see cref="HealLogDue"/> 决定要不要落日志**。
    ///
    /// 为什么不再用 `WarnOnce("索引已自愈", …)`：那是每进程一次。QA 那轮 16:58:02 的
    /// 第二次自愈一行日志都没有，用户报"索引少了一截"时日志里只有第一次，会把排查
    /// 引到"只坏过一次"。自愈是稀有事件（一轮里通常 0~2 次），一次一行不算噪声；
    /// 而 30 秒窗口那一支是给"计数没变却还在反复问"的调用点兜底的
    /// （见 <see cref="HealLogDue"/> 的注释）。
    ///
    /// ★ QA 第三轮（2026-12-12）：**日志必须打"实际接收"**。旧文案只打 `replayed`
    /// （= 提交条数），而短收时"重放 400 条"这句话是误导读者的 —— QA 就是被它骗的
    /// （现场两次"重放 400 条成功"，盘上只多 201 / 2 条）。
    /// 没有短收时措辞**一个字都不改**（那是绝大多数正常轮的日志，不要动）；
    /// 有短收才补两句，且三个数自洽：`实际接收 + 记丢条 = 重放`。
    ///
    /// ★ 1.9.3：`skipped` 这个参数已经删掉 —— 重放不再有"跳过"这个动作，
    /// 所以"重放 N 条"现在就是**真的提交了 N 条**，不需要再用另一半数字去解释它。
    /// </summary>
    /// <param name="attempt">第几次重开尝试成的（1..3）。</param>
    /// <param name="replayed">这次提交的写操作条数（add + delete）。</param>
    /// <param name="accepted">
    /// 真正进了索引的条数（= <paramref name="replayed"/> - <paramref name="shortfall"/>）。
    /// </param>
    /// <param name="shortfall">短收或落盘不足、已经记进丢条的条数（0 = 一条不少）。</param>
    /// <param name="detail">
    /// 记了丢条时才带的五个数：`提交 / 接收 / 删除 / 期望净增 / 实测净增`（空串 = 一条没丢）。
    /// ★ QA 第五轮：上一轮那个"接收 == 提交却记了整批丢条"是靠**人肉比对日志形状**才发现的；
    /// 把这五个数打在一起，同类问题一眼就能看出来，不用再推理。
    /// </param>
    private static void NoteHeal(int attempt, int replayed, int accepted, int shortfall,
                                string detail = "")
    {
        int count = Interlocked.Increment(ref _healCount);
        /* 拼后缀而不是拼整句：`shortfall == 0` 时必须与旧文案**逐字一致**
         * （那是绝大多数正常轮的日志，QA 还有一条 1:1 断言的钉子钉着它）。
         * ★ 1.9.3：`跳过 N 条` 那一句随 `skip` 一起删掉 —— 它再也不会发生，
         * 留着一条永远不会成立的分支只是让人以为"有时候会跳过"。 */
        string tail = "";
        if (shortfall > 0) tail += $"，实际接收 {accepted:N0} 条，{shortfall:N0} 条记丢条";
        if (detail.Length > 0) tail += detail;
        _lastHealText = $"第 {count} 次重开+重放成功（重放 {replayed:N0} 条{tail}）";

        long now = Environment.TickCount64;
        if (!HealLogDue(count, Volatile.Read(ref _healLoggedCount), Interlocked.Read(ref _healLogAtMs),
                        now, HealLogWindowMs))
        {
            return;
        }
        Interlocked.Exchange(ref _healLoggedCount, count);
        Interlocked.Exchange(ref _healLogAtMs, now);
        CoreLog.Warn($"索引已自愈：{_lastHealText}（第 {attempt} 次重开尝试）。"
                     + $"本轮第一次失败的原话：{_writeFault}");
    }

    private static void FlushBatch(List<IndexDoc> batch)
    {
        if (batch.Count == 0) return;
        lock (WriteGate)
        {
            /* ★ QA ①（2026-12-12）：**进写之前先看索引还在不在**。上一轮写坏时
             * ReopenAndReplayLocked 的收尾 OpenEx 可能正落在拒写窗口里，索引就停在
             * "未打开"；不补开的话这里每一批都撞"索引未打开"，连旧文档也一起搜不到。
             * 熔断期内它一次 OpenEx 都不发，所以不会变成"每秒重开一次索引"。 */
            EnsureOpenLocked("扫描批次写入前");

            /* 建索引的热路径：走二进制入口（JSON 那条留给夹具与调试，见 D68）。 */
            int n = IndexNative.AddDocsBinary(batch);
            if (n < 0)
            {
                // 写不进去就整批丢掉并记问题：静默丢会让"索引少了一部分"永远查不出来。
                _problem = "写入索引失败：" + IndexNative.LastError;
                NoteWriteFault(_problem);

                /* 节流：writer 死了以后**每一批都会失败**。以前这里是裸 Warn，
                 * 实测一次会话刷了 6458 条同一句话（明文日志的 98%），
                 * 把 app.log 顶到 2 MB 轮转线 —— 而轮转是 File.Delete，
                 * 于是真正的历史日志被这条噪声删干净了。 */
                CoreLog.WarnOnce("索引写入失败", _problem);

                /* 先记这一笔失败，再判死。顺序不能反：判据要读到**含本次**的连续失败数。
                 *
                 * 为什么不能只看 `CurrentDir`：`AddDocsBinary` 失败只 `return -1`，
                 * 不 `Close()`，`CurrentDir` 因此一直是满的 —— 拿它判死，这条修复在
                 * 真实现场永远不会生效（只有日志节流那半起作用）。 */
                int streak = Interlocked.Increment(ref _writeFailStreak);

                /* ★ 2026-12-12：writer 死了要**换一个新的**，不是在原地宣布整块功能死亡。
                 *
                 * 判据两个：
                 *   · 错误原话是 "index writer was killed" → 同一个 writer 之后每一批
                 *     都会被拒（1.9.1 现场：判死之后剩下的 58% 一条都没进去）；
                 *   · 连续失败到阈值 → 也可能只是段文件被反复捏住，先换 writer 再判，
                 *     换完重放还是失败，才真的判死。
                 *
                 * 自愈成功时**一条都不记丢**：这批文档已经在重放里落盘了，
                 * 而 `_writeFailStreak` 已在重开那条路里清零。
                 * `_writeFault` 保留（那是"本轮第一次失败的原话"，诊断要它）。 */
                if (ShouldHealOnAddFailure(streak, IndexNative.LastError))
                {
                    HealResult heal = ReopenAndReplayLocked(batch, jsonLegacy: false);
                    if (heal == HealResult.Replayed)
                    {
                        /* 自愈成功 = 现在没有问题了：把 `_problem` 清掉，否则状态页 /
                         * --index-status 会一直挂着一条已经不复存在的"写入索引失败"。
                         * `_writeFault` 不清 —— 那是"本轮第一次失败的原话"，诊断要用。 */
                        _problem = "";
                        batch.Clear();
                        return;
                    }
                    if (heal == HealResult.FailedAndCounted)
                    {
                        /* 换 writer 也没救回来 —— 这时候才真的判死。这一批与缓冲里那批的
                         * 条数已经在重开那条路上如实记过（记在 `_droppedDocs`），
                         * 这里只补标志位：清 ready（状态页别继续报"一切正常"）、
                         * 立起 `_writerDead`（收尾处据此拒绝写 Done=true）。 */
                        Interlocked.Exchange(ref _ready, 0);
                        Interlocked.Exchange(ref _writerDead, 1);
                        batch.Clear();
                        return;
                    }
                    /* NotAttempted：从没打开过索引，或正在熔断期内 —— writer 还是原来那个，
                     * 缓冲也没动过，往下走原来那条"整批丢掉记账"的路。 */
                }

                /* 这一批文档**真的没了**（batch 下面就被 Clear 掉）。
                 * 必须单独记账：连续失败计数会被后面任意一次成功清零，
                 * 而丢掉的文档不会回来 —— 收尾判定读的就是这个单调计数。
                 * 这一批从没进过 writer，所以是全账里唯一"不用实测"就能确定的损失。 */
                CountDroppedLocked(batch.Count);

                if (WriterDeadOnFailure(streak, IndexNative.CurrentDir.Length == 0))
                {
                    Interlocked.Exchange(ref _ready, 0);
                    Interlocked.Exchange(ref _writerDead, 1);
                }

                batch.Clear();
                return;
            }
            /* 这一批写进去了 → 通道是活的，连续失败清零。
             * 不清的话"一天里零星失败三次"会被误判成 writer 已死（过度修复）。 */
            Interlocked.Exchange(ref _writeFailStreak, 0);
            /* 补开日志的闸门也跟着复位：下一次故障期该重新留一条痕。 */
            Interlocked.Exchange(ref _reopenNoticed, 0);
            /* 短收（n < batch.Count）**不算成功**：Rust 侧那个循环里
             * 空路径会被 `continue` 跳过，C# 这边虽然不会产生空路径，但"条数对不上"
             * 就是丢条，必须留痕 —— 否则又是一处"静默少一截"。
             *
             * ★ QA ③（2026-12-12）：尾巴（第 n 条之后那些）现在要**留底待重放**，
             * 所以不能当场记丢条。当场记会错两次：重放救回来时账上还挂着"丢了"
             * （这一轮明明完整却被判成没建成），重放也失败时又会被
             * ReopenAndReplayLocked 再记一遍（一笔损失记成两笔）。
             * 记账推迟到"确定没人会再写它"的那一刻：
             *   · commit 成功 → CountRetainedGapsLocked（尾巴确定没进索引）；
             *   · 重放失败 → ReopenAndReplayLocked 按整份清单记（含尾巴）。 */
            if (n < batch.Count)
                NoteWriteFault($"写入索引短收：提交 {batch.Count} 条、接收 {n} 条");
            /* ★ 2026-12-12：**留底**才能重放。放 Clear() 之前，之后就没东西可放了。
             * 这不只是"以防万一"：commit 是下一步的事，而它一旦失败，writer 里这一批
             * 就跟着作废（见 CommitLocked 失败分支）。
             *
             * 整批都留（包含 `n` 条已被接收的）：重开那一步的 `Close()` 可能把它们
             * 落盘、也可能没有，只有重开之后数一遍才知道该从第几条开始重放
             * （见 ReplayOps 的先删后加：重放幂等，落过的再放一遍也不会写重）。`n` 只用来记
             * "有多少条压根没进过 writer"，供 commit 一次就成时补记丢条。 */
            RetainForReplayLocked(batch, null, n);
            _pendingSinceCommit += n;
            if (n > 0) Volatile.Write(ref _lastWriteOkMs, Environment.TickCount64);
        }
        batch.Clear();
        MaybeCommit();
    }

    private static void MaybeCommit()
    {
        if (!ShouldCommit(Volatile.Read(ref _pendingSinceCommit), incremental: false))
        {
            /* ★ v1.9.40：判 false 只是"现在不提交"，不是"永远不提交" —— 交给定时器到点再来。 */
            ArmCommitTimer();
            return;
        }
        Flush(force: false);
    }

    /* ─────────────────────── 到点提交（v1.9.40） ───────────────────────
     *
     * 为什么必须有它：`CommitIntervalMs`（60 秒）这道时间闸原来只有 `ShouldCommit` 在读，
     * 而 `ShouldCommit` 的全部调用点都是"判 false 就直接 return" —— 没有任何人会在
     * 60 秒后回来看一眼。磁盘上没有后续 watcher 事件时，pending=1 的那一条要等到
     * "下一次无关的写事件"才顺带被提交；用户刚新建/改名的文件因此长时间搜不到，
     * 而设置页一路显示「可用 · 实时监视：全部实时」。
     *
     * 现在每个"ShouldCommit 判 false、把 pending 留下"的调用点都调一次
     * <see cref="ArmCommitTimer"/>：按纯函数 <see cref="CommitTimerDelay"/> 给出的延迟
     * 到点后由 <see cref="CommitTick"/> 调一次 <see cref="Flush"/>。到点提交走增量口径
     * （`incremental: true`）—— MinDocsForTimedCommit 那道 200 条闸只给扫描路径防
     * "空转提交"用，增量这边一条也要能被时间闸兜住（见 ShouldCommit 的注释）。 */

    private static System.Threading.Timer? _commitTimer;
    private static readonly object CommitTimerGate = new();

    /// <summary>
    /// 定时器到点：该提交就提交，没到点 / 没提交掉就重新武装。
    /// <b>不持任何锁去调 <see cref="Flush"/></b>（Flush 自己会 <c>lock (WriteGate)</c>）。
    /// </summary>
    private static void CommitTick()
    {
        try
        {
            int pending = Volatile.Read(ref _pendingSinceCommit);
            if (pending <= 0) return;
            if (!ShouldCommit(pending, incremental: true)) { ArmCommitTimer(); return; }
            Flush(force: false);
            /* 提交失败（或熔断期内 CommitLocked 早退）时 pending 还在：按整周期重试。
             * 不用"elapsed 已过期 → delay 0"那种算法，否则熔断 5 分钟期间会变成 10 次/秒的空转。 */
            if (Volatile.Read(ref _pendingSinceCommit) > 0) ArmCommitTimer(afterFailure: true);
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "定时提交索引"); }
    }

    /// <summary>
    /// 武装 / 重排到点提交定时器。可以在持有 <see cref="WriteGate"/> 时调用
    /// （<c>Timer.Change</c> 不阻塞）；但 <b>绝不许</b>在持有 <see cref="CommitTimerGate"/>
    /// 时去等 <see cref="WriteGate"/> —— 锁顺序只允许 WriteGate → CommitTimerGate。
    /// </summary>
    private static void ArmCommitTimer(bool afterFailure = false)
    {
        /* 自检进程里 ShouldCommit 恒 true，pending 不会滞留。 */
        if (IsSelfTestProcess()) return;
        /* v1.9.40：writer 已经关掉（Stop() 收尾 / 重开失败兜底）时没有可提交的对象。
         * 这一条还堵住一个尾巴：Stop() 里 CommitLocked 失败时 pending 仍 >0，
         * 若在途的 CommitTick 看到它再武装，60 秒后就会对着已关闭的 writer 空转。
         *
         * ★ 方向只有一个：**变空 ⇒ 一定没有 writer**（`CurrentDir` 只在 `OpenEx` / `Close()` 里变）。
         * 反过来不成立 —— writer 线程被 kill 之后 `CurrentDir` 一直是满的
         * （见 `QbarIndex._writerDead` 与本文件 `WriteFailureStreakForDead` 的注释：
         * "变空不是可靠信号"，真正的判死靠连续失败批数）。所以这里只能当**便宜的早退**用，
         * 绝不许把它写成"非空 = writer 活得好好"的活性判据。 */
        if (IndexNative.CurrentDir.Length == 0) return;
        int pending = Volatile.Read(ref _pendingSinceCommit);
        if (pending <= 0) return;
        long delay = CommitTimerDelay(pending, SinceCommit.ElapsedMilliseconds, afterFailure);
        if (delay < 0) return;
        lock (CommitTimerGate)
        {
            _commitTimer ??= new System.Threading.Timer(_ => CommitTick(), null,
                Timeout.Infinite, Timeout.Infinite);
            _commitTimer.Change(delay, Timeout.Infinite);
        }
    }

    /// <summary>
    /// 到点提交该等多久。<b>纯函数</b>（自检钉住，见 SelfTest.QbarCommit.cs）。
    /// </summary>
    /// <returns>毫秒延迟；-1 = 不用武装。</returns>
    internal static long CommitTimerDelay(int pending, long elapsedMs, bool afterFailure)
    {
        if (pending <= 0) return -1;
        /* 失败 / 熔断之后按整周期重试：不看 elapsed，也绝不给 0 延迟 ——
         * 熔断 5 分钟期间 0 延迟会变成 10 次/秒的空转。 */
        if (afterFailure) return CommitIntervalMs;
        long remaining = CommitIntervalMs - elapsedMs;
        /* 下限 100 ms：elapsed 已过期时也不能在调用方的写路径上同拍提交 ——
         * 调用方（扫批 / watcher 写批次）可能还持着 WriteGate，ArmCommitTimer 就在临界区里被调。 */
        if (remaining < 100) remaining = 100;
        /* 上限一个整周期：elapsedMs 为负这种异常输入也不许把等待拉得更长。 */
        if (remaining > CommitIntervalMs) remaining = CommitIntervalMs;
        return remaining;
    }

    /// <summary>
    /// 攒够了没有（攒够 = 该提交了）。真正的提交由调用方做。
    /// </summary>
    /// <param name="incremental">
    /// true = watcher 的增量批次，false = 全量扫描的批次。
    ///
    /// 两者只差一条：**增量路径不设"最少 200 条"那道闸**。
    ///
    /// 为什么分开：`MinDocsForTimedCommit` 本来是给扫描路径防"空转提交"的 ——
    /// 建索引时每秒几千条，15 秒闸形同虚设，加一道 200 条的下限能省掉小批合并。
    /// 但 watcher 的典型批次只有几条：改一个文件 → pending=1，条数闸永远过不去，
    /// 那一条就要一直等到后面另有一次 200 条以上的流量 —— 用户改完文件名搜不到，
    /// 而且看起来和"索引坏了"一模一样。增量这一侧有 15 秒的时间闸兜着，
    /// 一秒不会提交多次，不需要条数下限。
    /// </param>
    private static bool ShouldCommit(int pending, bool incremental)
    {
        if (pending <= 0) return false;
        /* 自检进程：每次写都立刻提交。
         *
         * 断言是"写完立刻能搜到"，让它等 15 秒既拖时间又不确定；更重要的是
         * 自检里那道"commit 失败 → 关掉重开 → 重放这一批"的自愈链路（现在在
         * CommitLocked 里，两条写路径共用），只有每次都真提交才会被走到。
         * 这个分支在正常运行（含全部生产写路径）里**恒为假**。 */
        if (IsSelfTestProcess()) return true;
        if (pending >= CommitBatchDocs) return true;                     // 攒够了：立刻提交
        if (SinceCommit.ElapsedMilliseconds < CommitIntervalMs) return false;   // 还没到点
        return incremental || pending >= MinDocsForTimedCommit;          // 到点了
    }

    /// <summary>
    /// 真的提交一次。<b>调用方必须已经持有 <see cref="WriteGate"/>。</b>
    ///
    /// 为什么要求持锁：pending 有两个写入方（扫描批次、watcher 增量批次），
    /// "谁清零、谁提交"必须原子。锁外 Exchange(0) 会出现这种情况：
    /// 增量线程刚把文档 add 进 writer、还没到提交条件，另一个线程的 Flush
    /// 在锁外把 pending 清成 0 —— 那批文档要再等一整个 15 秒窗口才可能被提交。
    ///
    /// ★ 2026-12-12：失败之后的自愈也收在这里，两条写路径（扫描批次 / 增量 upsert）
    /// 因此共用同一份"换 writer + 重放"的实现。在此之前只有增量那一侧有这段逻辑，
    /// 扫描批次路径一次 commit 失败就等于整轮作废（1.9.1 现场）。
    /// </summary>
    /// <param name="jsonLegacy">
    /// true = 重放时走 JSON 入口（`ipidx_add_docs`）。只有夹具构建用得到它：
    /// 那条 ABI 必须留着且被真实用到，重放跟着走同一条才对得上。
    /// </param>
    private static bool CommitLocked(bool jsonLegacy = false)
    {
        /* 熔断期内不提交、也不重开。这一段跑在写线程上，撞同一堵墙每秒一轮就能稳定
         * 烧掉 60% 一个核，而钩子回调、手势 8 ms 采样、拖拽看门狗全在等 CPU ——
         * 1.9.0 现场用户的原话是"手势和拖拽都失效"。pending 不动，熔断结束后还要提交。 */
        if (Environment.TickCount64 < Volatile.Read(ref _commitBlockedUntil)) return false;

        int pending = Interlocked.Exchange(ref _pendingSinceCommit, 0);
        var watch = Stopwatch.StartNew();
        bool ok = IndexNative.Commit();
        watch.Stop();
        Volatile.Write(ref _lastCommitMs, (int)watch.ElapsedMilliseconds);
        /* commit（含段合并）本质上是"写索引"的一部分：只算 添加文档 会漏掉
         * 建索引时最贵的那一段，分段数字就会自相矛盾（各段之和远小于墙钟）。 */
        if (Volatile.Read(ref _building) == 1) AddMs(ref _flushMs, watch.ElapsedMilliseconds);
        if (ok)
        {
            _problem = "";
            /* 只有"一次就成"才把失败计数清零。靠重开重放救回来的那批仍然说明索引目录
             * 有问题 —— 清了熔断就永远不触发，于是每批都"失败一次 + 重开一次 492 MB 索引"，
             * CPU 一直被这个循环吃掉（见 ReopenAndReplayLocked 里的现场）。 */
            Interlocked.Exchange(ref _commitFailStreak, 0);
            Volatile.Write(ref _commitBlockedNoticed, 0);
            Interlocked.Exchange(ref _reopenNoticed, 0);
            /* ★ QA ①（2026-12-12）：提交成功也是"门开着"的证据，补开那本账一起归零 ——
             * 否则一次历史失败留下的"补开暂停"会把之后真需要的补开挡在门外。 */
            Interlocked.Exchange(ref _openFailStreak, 0);
            Volatile.Write(ref _openBlockedUntil, 0);
            Volatile.Write(ref _openBlockedNoticed, 0);
            Volatile.Write(ref _queryOpenRetryAt, 0);
            /* ★ QA ③（2026-12-12）：这批"没进留底清单的 add"（重放预算满时挂起的）
             * 这次提交**已经落盘了** —— 从待定账上放掉，绝不能算丢条。 */
            Interlocked.Exchange(ref _provisionalAdds, 0);
            /* ★ QA ③：短收的尾巴在此之前一直是"待重放"，而这次提交成功了 ——
             * 它们确定没进索引，也没有谁会再写它们，必须在**这一刻**补记丢条
             * （放到 Clear() 之后就找不到它们了）。 */
            CountRetainedGapsLocked();
            /* ★ 2026-12-12：提交成功 = 留底清单里的东西**真的落盘了**，立刻放掉。
             * 健康状态下这个清单只活一个批次的时间（add 完立刻提交），不会常驻。 */
            ForgetPendingReplayLocked();
            Interlocked.Exchange(ref _builtAtTicks, DateTime.Now.Ticks);
            SinceCommit.Restart();
            RefreshCounters(commit: true);
            return true;
        }

        _problem = "提交索引失败：" + IndexNative.LastError;
        NoteWriteFault(_problem);
        CoreLog.WarnOnce("索引提交失败", _problem);
        NoteCommitFailure();

        /* ★ 2026-12-12：不是原地重试，而是**关掉、换一个 writer、把没落盘的这批重放一遍**。
         *
         * 为什么不能重试同一个 writer：本机实测过，commit 失败之后同一个 writer 再 commit
         * 会返回成功却什么都没写进去 —— 表面全绿、索引缺一大截。而扫描批次路径原来在这里
         * 只做"设 _problem + 把条数加回 pending + 返回 false"，于是后面每一批都喂给那个
         * 死掉的 writer，整轮作废（1.9.1 现场：307,200 条只落 127,873 条）。 */
        if (ReopenAndReplayLocked(null, jsonLegacy) == HealResult.Replayed)
        {
            _problem = "";
            return true;
        }
        Interlocked.Add(ref _pendingSinceCommit, pending);
        return false;
    }

    /// <summary>
    /// 记一次提交失败：30 秒节流的警告 + 连续失败计数 + 熔断。<b>调用方必须持有 <see cref="WriteGate"/>。</b>
    ///
    /// 熔断的现场依据（原样保留，别删）：真机数据目录上每批 commit 都 PermissionDenied
    /// （段文件被外部占用），"失败 → 重开 → 重放"每秒跑一轮，进程稳定烧掉 60% 一个核，
    /// 用户看到的就是"手势和拖拽都失效"。失败 3 次就闭嘴 5 分钟：这期间的批次直接丢
    /// （本来也写不进去），索引保持打开、查询照旧可用。
    /// </summary>
    private static void NoteCommitFailure()
    {
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _commitWarnAt) >= 30000)
        {
            Interlocked.Exchange(ref _commitWarnAt, now);
            CoreLog.Warn("提交索引失败，重开索引后重放这一批：" + IndexNative.LastError);
        }

        if (Interlocked.Increment(ref _commitFailStreak) >= 3)
        {
            Volatile.Write(ref _commitBlockedUntil, Environment.TickCount64 + 5 * 60 * 1000);
            if (Interlocked.CompareExchange(ref _commitBlockedNoticed, 1, 0) == 0)
            {
                CoreLog.Warn("索引写入连续失败 3 次：暂停写入 5 分钟（查询不受影响），"
                             + "先排查索引目录是不是被杀软/同步盘占着。最后一条错误：" + IndexNative.LastError);
            }
        }
    }
}
