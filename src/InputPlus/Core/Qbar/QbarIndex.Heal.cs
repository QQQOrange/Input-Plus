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
/// Qbar 文件索引的自愈：commit 失败之后"换 writer、按原顺序重放、记账"
/// （第二批拆分，从 <c>QbarIndex.cs</c> L3320–3770 切出）。
///
/// <b>本文件 <c>lock</c> 计数 = 0</b>：整段都是 <c>…Locked</c> 方法，调用方必须已经持有 <c>WriteGate</c>。
/// 与 <c>QbarIndex.Write.cs</c> 是<b>双向</b>的：Write 的 <c>FlushBatch</c> / <c>CommitLocked</c> 调本文件的
/// <c>ReopenAndReplayLocked</c>；本文件调 Write 的 <c>NoteHeal</c>（<b>唯一调用方在本文件</b>）与 <c>CountDroppedLocked</c>。
/// 裁决 1 说明为什么不合并：两个方向各只有 2 个调用点，且没有任何 lock 块跨界。
/// </summary>
internal static partial class QbarIndex
{
    /// <summary>
    /// 重开重放的结果。三个值各有**不同的记账义务**，所以不能用一个 bool 表示：
    ///   · <see cref="Replayed"/> —— 这批文档已经落盘。调用方**不许**再记"丢条"；
    ///   · <see cref="NotAttempted"/> —— 根本没去重开（从没打开过索引 / 熔断期内）。
    ///     writer 还是原来那个，留底清单也没动，调用方按原逻辑处理；
    ///   · <see cref="FailedAndCounted"/> —— writer 确实换掉了，但重放没成，清单里那批
    ///     **确定**不在索引里。条数已经在这个方法里如实记进 `_droppedDocs`，
    ///     调用方再加一次就成了重复计数。
    /// </summary>
    private enum HealResult
    {
        Replayed,
        NotAttempted,
        FailedAndCounted,
    }

    /// <summary>
    /// 把现在的 writer 换成一个干净的，再把"没确认落盘的那批"按原顺序重放一遍。
    /// <b>调用方必须已经持有 <see cref="WriteGate"/>。</b>
    ///
    /// 为什么必须换 writer 而不是原地重试：见 <see cref="IsWriterKilledError"/> 上面那段
    /// 现场 —— 死掉的 writer 再 commit 会"成功却什么都没写进去"，表面全绿、索引缺一大截。
    ///
    /// 为什么每次重放都要带上**整个**留底清单而不只是触发这一次的那批：`ipidx_open`
    /// 换掉 writer 时，旧 writer 里所有待提交的文档一起没了。只重放"这一批"等于把之前
    /// 攒的十几批静默扔掉。
    /// </summary>
    /// <param name="extra">
    /// 还没进过 writer 的一批（`FlushBatch` 里 add 直接失败的那批）。已经 add 成功的
    /// 调用方传 null —— 它们已经在留底清单里了。
    /// </param>
    private static HealResult ReopenAndReplayLocked(List<IndexDoc>? extra, bool jsonLegacy)
    {
        /* 熔断期内不重开：见 NoteCommitFailure。 */
        if (Environment.TickCount64 < Volatile.Read(ref _commitBlockedUntil)) return HealResult.NotAttempted;

        /* ★ QA ①（2026-12-12）：补开暂停期内也不重开。这条以前没有，于是永久拒写下
         * 每次 add 失败都会一路走到这里、连发 3 次 `OpenEx` + 收尾 1 次 ——
         * 风暴的另一半在这里（QA 数的 1,377 行里有一部分是这 4 行 × 批数）。
         *
         * **这里只认"门锁着"这一本账，故意不认 `_writerDead`**：重开重放本身就是
         * "换一个 writer"的动作，而 `_writerDead` 是"这一轮建成了没有"的结论 ——
         * 拿结论去挡唯一的出路，会让批次永远停在 pending 上（自检里"并发写入后条目数正确"
         * 就是这么短的：同一个用例方法里前一个断言把 `_writerDead` 立起来，
         * 之后距最后一次写成功又过了 10 秒宽限，于是一次普通的瞬时 commit 失败
         * 不再被重放，200 条留在 pending 里没落盘）。 */
        long now = Environment.TickCount64;
        if (now < Volatile.Read(ref _openBlockedUntil)) return HealResult.NotAttempted;

        /* 从没打开过索引（CLP_NO_INDEX / 原生库缺失 / 夹具还没发布）：没有目录可重开。
         * 别去 OpenEx("") —— 那是一定失败的，只会白写一条误导人的日志。 */
        string dir = IndexNative.CurrentDir;
        if (dir.Length == 0) return HealResult.NotAttempted;

        /* 快照一份再重放：重放期间 `_pendingOps` 可能被新批次追加（扫描线程在等 WriteGate，
         * 正常情况下等不到，但别把正确性押在"谁先进锁"上）。 */
        var ops = new List<PendingWrite>(_pendingOps.Count + 1);
        ops.AddRange(_pendingOps);
        if (extra != null && extra.Count > 0)
            ops.Add(new PendingWrite { Docs = new List<IndexDoc>(extra) });

        int total = 0;
        foreach (PendingWrite op in ops) total += op.Count;
        int totalAdds = 0;
        foreach (PendingWrite op in ops)
            if (!op.IsDelete) totalAdds += op.Count;
        /* ★ 1.9.3：这里原来有一个 `committedDocs = _docs`（"上一次成功提交时盘上有多少条"），
         * 被当成落盘验证的基线。它有两个毛病：
         *   · `_docs` 只在 `Stats()` 成功时刷新，并发轮里可能停在**别的线程那一批提交之前**；
         *   · 它答的是"上次提交时多少条"，而我们要问的是"**这次 Close 之前**多少条"。
         * 现在基线一律在 `Close()` 之前现场数（见下面的 `landedBase`），这个变量已无用。 */

        string trace = "";
        /* 门已经确定锁着的时候（连续开不起来 ≥ OpenFailStreakForBlock），每轮只**探一次**，
         * 不再连发三次：三次连发是给"第一次开门失败、第二次就好"的瞬时故障留的余量，
         * 而门被占着的时候它只会把 `OpenEx` 次数按三倍烧掉（QA ① 的 1,377 次里
         * 有一大半是这么来的）。只探一次也就把"永久拒写的一轮 ≤ 8 次"钉死了。 */
        int attempts = Volatile.Read(ref _openFailStreak) >= OpenFailStreakForBlock ? 1 : ReopenAttempts;
        /* ★ QA 第四轮（2026-12-12）：落盘不足时**整份再放一遍**，但全局只许一次 ——
         * 这属于"同一批文档的再一次尝试"，不额外烧 `OpenEx`（复用已打开的那个 writer，
         * 重放是"先删后加"幂等的，删了再加不会重）。放开这个闸就等于把重放变成死循环。 */
        bool forcedFullReplay = false;
        /* 删除操作在清单里占的条数：提交它们会让盘上条数**变少**，
         * 落盘验证的下界必须把这部分扣掉（见下面 `expectedGrow` 的推导）。 */
        long deleteOps = Math.Max(0, (long)total - totalAdds);
        /* 每次尝试在 `Close()` 之前现场数一遍的基线（`-1` = 读不到）：只用来量**这一次尝试**的落盘增量。 */
        long landedBase = -1;
        /* ★ QA 复核（1.9.3）：失败分支必须用**第一次尝试之前**的基线，不能用 `landedBase`。
         * 后者是"最后一次尝试 Close 前"的数，已经把前几次 Close 落盘的条数算进去了；
         * 而失败分支的 `atRisk` 是整份 `totalAdds`。两者一配，就会出现
         * "第 1 次 Close 已落 200、后面几次 ReplayOps 失败而 OpenEx 仍成功" ⇒ `grew = 0` ⇒
         * 把已经在盘上的 200 条记成丢条（`盘上 + 丢条 > 计划`，且误写 `Done=false`）。
         * 只会记多不会丢文档，但那是 1.9.1 那个"假丢 ⇒ 整盘重扫"的病，反着犯也不行。 */
        long firstBase = -1;

        for (int attempt = 1; attempt <= attempts; attempt++)
        {
            /* ★ QA 第三轮：重放的"计划 / 实际接收"必须带出来记账（见 ReplayShortfall）。
             * 声明在 if 之前是因为下面用 `&&` 短路串了两次调用，out 参数不能就地声明。 */
            int plannedAdds = 0, acceptedAdds = 0;
            /* ★ 1.9.3（1.9.2 发版后 30 轮压测抓到的静默丢条）：落盘验证的基线必须
             * **在 Close 之前现场数一遍**，不能再借 `_docs`（"上一次成功提交时多少条"）：
             * 那本账在并发轮里可能刚好停在"另一个线程那一批提交之前"，于是
             * `Close()` 落盘的那个 200 会被算成"这批落盘的"。现场数没有这个时间差。
             * 读不到（`-1`）就不许当基线 —— 那样这一轮的落盘验证一律 `measurable = false`。 */
            landedBase = DocsIfKnown();
            /* 只认第一次：即使那次读不到（-1）也不在后几次补，否则会把前一次 Close 的落盘算进去。 */
            if (attempt == 1) firstBase = landedBase;
            IndexNative.Close();
            int rc = IndexNative.OpenEx(dir);
            if (rc != 0)
            {
                /* 重开失败本身就说明目录还被占着，直接进下一轮退避。
                 * 记进补开那本账：连续 3 次就暂停补开（<see cref="OpenBlockMs"/>），
                 * 把后续批次的 `OpenEx` 全挡掉
                 * （QA ① 的风暴有一半就发生在这一格）。 */
                NoteOpenFailure(rc, "重开重放");
                trace += $"第{attempt}次重开失败(rc={rc}) ";
                if (attempt < ReopenAttempts) Thread.Sleep(BackoffDelayMs(attempt));
                continue;
            }

            /* ★ 1.9.3：**`skip` 整个取消**（这是 1.9.2 那个静默丢口的正解）。
             *
             * 1.9.2 里这里是 `skip = ReplaySkipAdds(totalAdds, 盘上增量, 基线)`，
             * 判据是"盘上多出来的条数 >= 清单里的 add 条数 ⇒ 整份都在盘上 ⇒ 可以整份跳过"。
             * 30 轮压测第 12 轮的现场把这句判据打穿了：
             *
             * ```
             * 20 → 220（期望 +400，丢条 0 · Done 会写成 true）
             * 最后一次 第 1 次重开+重放成功（重放 400 条，跳过 200 条，实际接收 200 条
             *   〔跳过分母：清单 add 200 · 删除 200 · 基线 220 · 实测增量 200〕）
             * ```
             *
             * `Close()` 确实把那 200 条落了盘（基线 220 → 重开后 420，"实测增量 200"是真的），
             * 于是"整份都在盘上"成立、200 条 add 被整份跳过。**但清单里紧挨着还有 200 条
             * delete**（upsert 的"先删后加"，见 ApplyUpsert 与 RetainForReplayLocked），
             * 而 `ReplayOps` 对 delete 是**无条件执行**的：删掉刚被 Close 落盘的那 200 条，
             * 再把手里的 add 跳过去 —— 净 −200，一条账都没有。
             *
             * 换句话说：`skip` 的前提"这批 add 已经 durable"在 upsert 批次里**永远不成立**，
             * 因为让它们 durable 的那个动作会被同一次重放的 delete 撤销。判据不是不够严，
             * 是**方向错了** —— 它数的是"盘上多了几条"，而重放的动作既有加也有删。
             *
             * 代价换法：`skip = 0` 只是把这 200 条 delete + 200 条 add 重放一遍（重放是
             * 先删后加、幂等的，不会写重），代价是几百次 I/O；跳错一次是静默丢文档、
             * 而且没人会再重放它们。自愈本来就是稀有事件，这点 I/O 不值得为它冒一次静默丢失。 */

            /* 落盘验证的基线与"实测增量"都相对 `landedBase` 算（`-1` = 读不到）。 */
            if (!ReplayOps(ops, jsonLegacy, out plannedAdds, out acceptedAdds, out string stop)
                || !IndexNative.Commit())
            {
                /* ★ 1.9.4：`stop` 是"删不掉所以没写"这类**带原因**的失败原话（见 ReplayOps）。
                 * 没有原因时（走到这里只是因为 commit 失败）沿用原来的话 ——
                 * 日志里必须能看出这一次到底是"写不进去"还是"删不掉所以不写"。 */
                trace += stop.Length > 0 ? stop : $"第{attempt}次重放未成 ";
                if (attempt < ReopenAttempts) Thread.Sleep(BackoffDelayMs(attempt));
                continue;
            }

            /* ★ QA 第五轮（2026-12-12）：**触发验证与记账必须用同一个分母**。
             *
             * 上一版这里有两个：触发用 `totalAdds − shortfall − deleteOps`，
             * 记账用 `landedOnHeal − skipAdds`（净增）。清单里 delete 条数 ≥ 净增时
             * （watcher 删除、upsert 先删后加都会），前一个归零、后一个仍按整批算缺口 ——
             * "接收 400 / 提交 400"的一轮被记了 400 条丢条（11 轮里 4 次）。
             * 那是**多记**：不藏文档，但 `RoundIncomplete` 拿到假信号，
             * 主路径上就是 `Done=false` + 下次启动整盘重扫 + 状态页写"本轮丢条 400 条"。
             * 与 1.9.1 "什么都没丢却说 Done=true" 是同一个病、反着犯。
             *
             * 现在统一成 `ExpectedGrow = accepted − deleteOps`（下界），
             * 并且**不再**拿 `landedOnHeal − skipAdds` 当净增：被 skip 的文档在
             * `landedBase` 里就已经算进去了（它们本来就 durable），既不在 `submitted` 里
             * 也不在这次 growth 里 —— 减一次是双重惩罚。
             * ★ 1.9.3：`skipAdds` 这个变量已经不存在（`skip` 整个取消，见上面的长注释），
             * 上面两句留作历史；现在的净增口径就是 `landedOnHeal` 本身。
             *
             * 为什么必须数：`add_docs_common`（src/ipidx/src/lib.rs:1348-1376）只在空路径上
             * `continue`，写失败一律 `return -5`（整批失败），所以它**从不短收**；
             * 磁盘被捏住时看到的是"全接收了、只落了一部分"，缺口在 `accepted − landed`，
             * 而 `ReplayShortfall` 量的是 `submitted − accepted` —— 那一格永远是 0。 */
            int shortfall = ReplayShortfall(plannedAdds, acceptedAdds);
            long docsNow = DocsIfKnown();
            /* 测不出（`Stats()` 失败）时 `measurable = false`：这时候既不能验证落盘、
             * 也不能按"盘上一动不动"去记丢条 —— 只记客观已知的接收缺口。 */
            /* ★ 1.9.3：基线读不到（`-1`）时**一律不许测** —— 拿 `0` 当基线会把
             * "盘上**本来就有**的那些条"算成这一轮的落盘增量，直接放过真缺口。 */
            bool measurable = docsNow >= 0 && landedBase >= 0;
            long landedOnHeal = measurable && docsNow > landedBase ? docsNow - landedBase : 0;
            long expectedGrow = ExpectedGrow(plannedAdds, shortfall, deleteOps);

            /* ★ QA 第四轮 ③：**不认这次成功**。这些条还在留底清单里 ——
             * 重放一次就真救得回来。"能救回来却选择记丢了"和"救不回来如实记丢"
             * 是两种性质，前者是 bug，后者才是诚实。
             * 整份再放一遍（幂等，删了再加不会重）。 */
            if (measurable && landedOnHeal < expectedGrow && !forcedFullReplay)
            {
                forcedFullReplay = true;
                int plannedAgain = 0, acceptedAgain = 0;
                if (ReplayOps(ops, jsonLegacy, out plannedAgain, out acceptedAgain, out string stopAgain)
                    && IndexNative.Commit())
                {
                    plannedAdds = plannedAgain;
                    acceptedAdds = acceptedAgain;
                    shortfall = ReplayShortfall(plannedAdds, acceptedAdds);
                    docsNow = DocsIfKnown();
                    measurable = docsNow >= 0 && landedBase >= 0;
                    landedOnHeal = measurable && docsNow > landedBase ? docsNow - landedBase : 0;
                    expectedGrow = ExpectedGrow(plannedAdds, shortfall, deleteOps);
                }
                /* ★ 1.9.4：整份再放也没成时把原因带出来（删不掉 ⇒ 不写那条）。
                 * 它和下面"落盘不足"是两种原因，日志里必须分得开。 */
                else if (stopAgain.Length > 0) trace += stopAgain;
            }
            if (measurable && landedOnHeal < expectedGrow)
            {
                /* 整份重放也落不全 —— 这时候**真的救不回来了**。不认这次成功，
                 * 把这批留在留底清单里，交给下面的失败分支按"实测差值"（`atRisk - landed`）
                 * 如实记账。那条口径已经是对的，不要动它。
                 * ★ 这一支**也必须落到 CountDroppedLocked**（失败分支里那一句）：
                 * "账记对了、`Done` 照写"是比记账缺口更难的洞 ——
                 * 用户看到的每个字都是"正常"。 */
                trace += $"第{attempt}次落盘不足(应落 {expectedGrow:N0}，实落 {landedOnHeal:N0}) ";
                break;
            }

            RememberOpen(dir);
            Interlocked.Exchange(ref _pendingSinceCommit, 0);
            ForgetPendingReplayLocked();
            /* ★ 第四轮 ④（第五轮统一分母）：成功分支的丢条**按落盘算**。
             *
             * `landedShort` 是"按 `expectedGrow` 这个下界算出来的落盘缺口" ——
             * 触发验证与记账是**同一个数**，所以不可能一边放过、一边记满。
             * `ReplayBooked` 负责把"接收缺口"与"落盘缺口"取 `max`（不双计）
             * 并截到 `plannedAdds`（不许撑破 `盘上 + 丢条 <= 计划`）。 */
            /* ★ QA 第六轮（2026-12-12）：`measurable == false`（`Stats()` 读不到）时
             * **不许算落盘缺口**。那一格 `landedOnHeal` 恒为 0（见上面
             * `measurable && docsNow > landedBase ? … : 0`），于是
             * `ReplayLandedShort(expectedGrow, 0)` 恰好等于 `expectedGrow` ——
             * 「提交 400 · 接收 350 · 删除 0」就会被下面的文案判成"落盘不足"，
             * 打出「应落 350 条、**盘上只多 0 条**」。可那一格压根没读到盘：
             * `0` 是"不知道"被写成了"量出来是 0"。
             * 记账本身不受影响（`ReplayBooked` 在 `!measurable` 时只认接收缺口，
             * 传什么进去都一样），但**日志先撒了个谎** —— 这五个数刚加上就报假数，
             * 比没有这五个数更坏：仪器说谎会把人引到错误的方向。
             * 所以把"不知道"原样传下去：缺口按 0 算，文案落到"短收"那一支，
             * 并在报文里明说"盘上条数读不到"。
             * `landedBranch` 显式带上 `measurable`：以后谁再动上面那句三元，
             * 也不至于让文案自己漂回"盘上只多 0 条"。 */
            int landedShort = measurable
                ? ReplayLandedShort((int)Math.Min(expectedGrow, int.MaxValue), landedOnHeal)
                : 0;
            bool landedBranch = measurable && landedShort > shortfall;
            int booked = ReplayBooked(plannedAdds, shortfall, landedShort, measurable);
            if (booked > 0)
            {
                CountDroppedLocked(booked);
                /* 消息分开写：接收已经满了还说"只接收 N 条"会把人引到错的方向
                 * （QA 第五轮就是靠"接收 == 提交却记了整批"这个形状才发现问题的）。
                 * 测不出时只说客观已知的那一半（接收缺口），落盘那一半一个字都不许编。 */
                NoteWriteFault(landedBranch
                    ? $"索引重放落盘不足：应落 {expectedGrow:N0} 条、盘上只多 {landedOnHeal:N0} 条，"
                      + $"{booked:N0} 条记丢条"
                    : $"索引重放短收：提交 {plannedAdds:N0} 条、只接收 {acceptedAdds:N0} 条，"
                      + $"{booked:N0} 条记丢条"
                      + (measurable ? "" : "（盘上条数基线读不到，只记接收缺口）"));
            }
            /* ★ QA ③（2026-12-12）：这些文档从来没进过丢条账（它们在 writer 里"没确认"时
             * 只挂在留底清单上），所以这里**不加** `_droppedDocs`，只把"救回来多少"
             * 记进口径账，供 `--index-status` 说清"本轮丢条 0 条，另有 M 条已重放补回"。
             * 口径账只算**真的进了索引**的那些：`totalAdds - booked`。 */
            Interlocked.Add(ref _replayedBack, totalAdds - booked);
            Interlocked.Exchange(ref _writeFailStreak, 0);
            Interlocked.Exchange(ref _reopenNoticed, 0);
            Volatile.Write(ref _lastWriteOkMs, Environment.TickCount64);
            Interlocked.Exchange(ref _builtAtTicks, DateTime.Now.Ticks);
            SinceCommit.Restart();
            RefreshCounters(commit: true);
            /* ★ QA ③（2026-12-12）：换 writer 时旧的那批"没进留底清单的 add"
             * （重放预算满时登记的 `_provisionalAdds`）**不在**重放清单里 ——
             * 它们只有"被那次 `Close()` 的 commit 顺手落盘"这一条活路。
             * 所以既不默认丢掉、也不默认救回来，**量一遍**：重放之后再数盘上条数，
             * 超出 `totalAdds` 的那一截才是它们真的落盘的部分，剩下的才记丢条。
             * 这样"补记丢条"与"重放补回"两本账不会同时命中同一批文档。
             * 复用上面那次实测（同一个基线，不再多打一次原生调用）。 */
            long beyondReplay = landedOnHeal > totalAdds ? landedOnHeal - totalAdds : 0;
            long stagedOnHeal = Interlocked.Exchange(ref _provisionalAdds, 0);
            long lostOnHeal = stagedOnHeal > beyondReplay ? stagedOnHeal - beyondReplay : 0;
            if (lostOnHeal > 0)
            {
                CountDroppedLocked(lostOnHeal);
                NoteWriteFault($"索引写入器已换新：另有 {lostOnHeal:N0} 条没进重放清单，且盘上确认没有");
            }
            /* 一次自愈一行（带计数与窗口，见 NoteHeal）：别每个重放步骤打一行 ——
             * 1.9.1 实测一次会话刷了 6458 条同一句话，把 app.log 顶到轮转线，
             * 而轮转是 File.Delete，真正的历史日志被这条噪声删干净了。
             * 第几次尝试、重放了多少、跳过多少、本轮第一次错在哪，这一行里全有。 */
            /* ★ QA 第五轮：**记了丢条就把五个数打在一起**。
             * 「重放 400 条，实际接收 400 条，400 条记丢条」这个形状上一轮是靠
             * 人肉比对两行日志才发现的 —— 把提交 / 接收 / 删除 / 期望净增 / 实测净增
             * 并排打出来，同一个病再犯时一眼就能看出来，不用再反推分母。
             * `booked == 0` 时 `detail` 为空串，成功文案与历史逐字一致。 */
            /* ★ QA 第六轮：`实测净增` 只在**真的量过**时才有数。
             * `measurable == false` 时那个 0 不是"盘上一动不动"，是"读不到"——
             * 打成 `实测净增 0` 等于替日志撒谎（同 `landedShort` 那一处，同一个病）。
             * 打「未测」：不知道就说不知道，这一个字比假数字值钱。 */
            string landedText = measurable ? landedOnHeal.ToString("N0") : "未测";
            string healDetail = booked > 0
                ? $"，（提交 {plannedAdds:N0} · 接收 {acceptedAdds:N0} · 删除 {deleteOps:N0}"
                  + $" · 期望净增 {expectedGrow:N0} · 实测净增 {landedText}）"
                : "";
            NoteHeal(attempt, total - booked, total - booked, booked, healDetail);
            return HealResult.Replayed;
        }

        /* 三次都没成。先把 writer 关掉再重开一个干净的：最后一次可能停在"add 成功、
         * commit 失败"那一格，那个 writer 的待提交内容不可信（见 IsWriterKilledError）。
         * 重开的目的是让后面的写入不至于全变成"索引未打开"——
         * 一个坏批次不该让整块功能停摆。 */
        IndexNative.Close();
        /* 收尾这次重开也要过**同一道闸**（ShouldTryReopen + 补开暂停）：连续开不起来的时候
         * 再发一次只是多一行噪声。真需要打开时，EnsureOpenLocked / EnsureQueryable 会在
         * 暂停期结束后自己补开（它们看的是同一本账）。 */
        bool tryFinalReopen = Environment.TickCount64 >= Volatile.Read(ref _openBlockedUntil)
                              && ShouldTryReopen(writerDead: false, lastWriteOkMs: 0,
                                                 Environment.TickCount64, WriterDeadGraceMs,
                                                 Volatile.Read(ref _openFailStreak));
        int reopen = tryFinalReopen ? IndexNative.OpenEx(dir) : -1;
        if (reopen != 0 && tryFinalReopen)
        {
            /* 打不开就退一步，别把索引永久留在"未打开"：目录已经记在
             * `_lastOpenedDir` 里，写路径（EnsureOpenLocked）与查询路径
             * （EnsureQueryable）之后会自己补开 —— QA ① 那轮就是卡在这一格：
             * 这里放弃之后索引一直"未打开"，连原本可搜的 83,578 条也读不到了。 */
            NoteOpenFailure(reopen, "重开重放收尾");
            CoreLog.WarnOnce("索引重开失败",
                "索引重开重放失败后仍打不开索引（rc=" + reopen + "）：" + IndexNative.LastError
                + "。索引暂时停在未打开，下次写入 / 查询时用 " + dir + " 补开");
        }
        else if (reopen == 0)
        {
            RememberOpen(dir);
            RefreshCounters(commit: false);
        }

        /* ★ QA ③（2026-12-12）：**只记"确定没进盘"的那些**。
         *
         * 原来是按整份清单记 `total`，理由是"宁可多记"。QA 复测证明多记会自相矛盾：
         * `文档总数 386,775 + 丢条 32,087 = 418,862 > 计划 413,847`，多出 **5,015** ——
         * 那 5,015 条被记进了丢条，可它们其实已经被 `Close()` 里那句 `writer.commit()`
         * （src/ipidx/src/lib.rs:1144）落了盘。用户看到"丢了 32,087 条"却又"盘上有 386,775 条"，
         * 两个数字加起来超过文件总数，之后所有基于它们的判断都不可信。
         *
         * 现在按实测差值记账：
         *   · `baseDocs` = 本轮可信基线。★ 1.9.3 起用"每一次尝试在 `Close()` 之前
         *     **现场数**的那个数"（`landedBase`）—— 原来优先 `_docs`（"上一次成功提交时
         *     多少条"），而它在并发轮里可能停在别的线程提交之前，把**别人**刚落盘的条数
         *     算成这一批的（1.9.2 的 200 条静默丢失就是这么被误判成"都落了"）。
         *     现场数不到（`-1`）才退回 `_docsAtRoundStart`；
         *   · `landed` = 重开之后盘上比基线多出来的条数 = 这次真的落了多少；
         *   · `atRisk` = 留在旧 writer 里、没确认落盘的 add 总数（留底清单里的
         *     `totalAdds` + 没进清单的 `_provisionalAdds`）；
         *   · 只有 `atRisk - landed` 才是**确定没进盘**的，记丢条。
         *
         * 恒等式由此成立：`盘上条数 + 丢条 <= 计划条数`（同一批文档只会落在一边）。
         * delete 不并进这本账：删除没落盘的后果是"盘上留着一条旧条目"，
         * 不是"少了一条文档"，记进丢条会把恒等式撑破（它由 <see cref="WriteFaultNote"/> 交代）。
         *
         * 必须现在记账并清空：
         *   · 不记 → 收尾看到"丢条 0、最后一批也成功"，写 Done=true，索引永久缺这一截；
         *   · 不清 → 下一批失败时这批会被再算一次，条数越滚越大（重复计数）。
         * 两步都在 WriteGate 里，中间态不会被收尾读到。 */
        long baseDocs = firstBase >= 0 ? firstBase : Interlocked.Read(ref _docsAtRoundStart);
        long nowDocs = CurrentDocCount();
        long grew = nowDocs > baseDocs ? nowDocs - baseDocs : 0;
        long staged = Interlocked.Exchange(ref _provisionalAdds, 0);
        long atRisk = atRiskIsOverflow(totalAdds, staged);
        long landed = grew > atRisk ? atRisk : grew;
        long lostAdds = atRisk - landed;
        if (lostAdds > 0)
        {
            CountDroppedLocked(lostAdds);
            NoteWriteFault($"索引写入器已换新但重放失败：{lostAdds:N0} 条没落盘（{trace.Trim()}）");
        }
        ForgetPendingReplayLocked();
        CoreLog.WarnOnce("索引重开重放失败",
            $"索引写入器换了 {attempts} 次都没救回来：{trace.Trim()}"
            + (lostAdds > 0 ? $"，{lostAdds:N0} 条记入丢条"
                            : (atRisk > 0 ? "，但盘上条数显示它们已经落盘，不记丢条" : "")));
        return HealResult.FailedAndCounted;
    }

    /// <summary>`totalAdds + staged`（不溢出）。收尾记账用，见 <see cref="ReopenAndReplayLocked"/>。</summary>
    private static long atRiskIsOverflow(int totalAdds, long staged)
        => totalAdds + Math.Max(0, Math.Min(staged, long.MaxValue - totalAdds));

    /// <summary>
    /// 重放这批 add **本该换来多少净增**（纯函数口径，见 <see cref="ReopenAndReplayLocked"/>）。
    ///
    /// QA 2026-12-12 第五轮：这里以前有两个分母 —— 触发落盘验证用
    /// `totalAdds − shortfall − deleteOps`，记账用 `landedOnHeal − skipAdds`（净增）。
    /// 清单里 delete 条数 ≥ 净增时（watcher 删除、upsert 先删后加都会）前者归零、
    /// 后者仍按整批算缺口，于是"接收 400 / 提交 400"的一轮被记了 **400 条丢条**
    /// （11 轮里出现 4 次，`171/0` 全过、`20 → 420` 也对 —— 纯粹是假丢）。
    ///
    /// 现在两边共用一个量：`accepted − deleteOps`。取**下界**：
    /// delete 实际没删掉东西时真实 growth 会大于它，那时不报缺口。
    /// 宁可少记一笔，也不许再假丢 —— 假丢的代价是 `Done=false` + 整盘重扫 + 状态页撒谎。
    ///
    /// ## 为什么"取 0 不取负数"（QA 第六轮补钉子）
    ///
    /// 这个量直接进 `landedOnHeal < expectedGrow` 这个触发条件。回负数时
    /// `0 < -5` 为假 ⇒ 放过（这一步恰好是对的），但它同时会被拿去算
    /// `ReplayLandedShort(expectedGrow, landed)` —— 那里 `planned &lt;= 0` 回 0，
    /// 于是"删除吞掉全部净增"的一轮会走到"没有应落的"那一格。两个坑都不许踩：
    /// 负数会让 `盘上 + 丢条 &lt;= 计划` 的恒等式失去意义（负数抵账），
    /// 而 `deleteOps &gt; accepted`（清单里删得比加得多）在被草稿成 `long` 之前
    /// 就是 `accepted − deleteOps &lt; 0`。归零是唯一同时安全的选择。
    ///
    /// 三条钉子（`--only=LogThrottle` ⑰）把这三格钉住：
    /// `(400, 0, 0) = 400`、`(400, 0, 400) = 0`、`(400, 0, 500) = 0`。
    /// 参数是 `plannedAdds / shortfall / deleteOps`（`accepted = planned − shortfall`）：
    /// team-lead 那张表里的 `(400, 400)` 在这里写作 `(400, 0, 400)`。
    /// 之所以 `internal` 而不是 `private`：自检要能钉住它（见 `SelfTest.LogThrottle.cs`）——
    /// 上一轮它只在 `ReplayBooked` 的四格里被**间接**兜住，没人直接量过它。
    /// </summary>
    internal static long ExpectedGrow(int plannedAdds, int shortfall, long deleteOps)
    {
        long accepted = (long)plannedAdds - shortfall;
        if (accepted <= 0) return 0;
        return accepted > deleteOps ? accepted - deleteOps : 0;
    }

    /// <summary>
    /// 盘上到底有多少条 —— **测不出时回 -1**（<see cref="CurrentDocCount"/> 回 0，
    /// 而 0 和"索引是空的"长得一模一样，不能用来做落盘验证）。
    ///
    /// 为什么非要这个区分：落盘验证的结论会直接变成丢条数，进而决定 `Done` 写不写。
    /// 把"读不到"当成"一条都没有"，会凭空记出"丢了整批"；把它当成"都落了"，
    /// 又会把真实的缺口咽下去。两条都不许，所以第三个状态必须存在。
    ///
    /// ★ 1.9.3：它曾经有一个"同源但用途相反"的兄弟（`DurableAddsLocked`，答"能不能跳过"），
    /// 那个兄弟已经被删掉 —— "盘上多了 N 条"既不能证明"清单前 N 条在盘上"，
    /// 也不能证明"后 201 条没落盘"，拿它做跳过判据时 200 条就是这样静默没的（见 ReopenAndReplayLocked）。
    /// </summary>
    private static long DocsIfKnown()
    {
        IndexStats stats = IndexNative.Stats();
        return stats.Ok ? stats.Docs : -1;
    }
}
