using System;
using InputPlus.Core;
using InputPlus.Core.Qbar;

namespace InputPlus;

/// <summary>
/// 自检：日志节流（<see cref="CoreLog.WarnOnce"/>）与"写入失败之后怎么收尾"的策略。
///
/// 这两件事都是 2026-12-11 那次审查里挖出来的，实测代价很具体：一次沙箱会话里
/// 同一条告警重复了 **6458 次**（明文日志的 98.2%），`app.log` 撞到 2 MB 轮转线，
/// 而轮转是 `File.Delete` —— 它把前面真正有用的历史日志删掉了。
///
/// 为什么这两条能钉住：`WarnOnceDue` / `WriterDeadOnFailure` 都是**纯函数**，
/// 断言的输入输出就是生产代码用的那一份，没有测试专用的分支；
/// `WarnOnce` 的行为则用 `WarnOnceProbeForTest` 数"真正写出去几次"，
/// 而不是去读日志文件（读文件只能证明"写了"，证明不了"没写第二次"）。
/// </summary>
public static partial class SelfTest
{
    private static void TestLogThrottle()
    {
        /* ── ① WarnOnceDue：该不该记 ───────────────────────────────────
         *
         * 边界只有五个，但每一个都能让日志要么刷爆、要么干脆不记：
         *   · 从没记过           → 必须写（不然第一条就丢了）
         *   · 窗口内再发生       → 必须跳过
         *   · 刚好到点           → 必须写（>= 不是 >）
         *   · 超过窗口           → 必须写
         *   · 时间回拨           → 必须写（宁可多一条，不能把日志永久卡死）
         */
        CheckEqual("日志节流：从没记过的场景必须写",
            CoreLog.WarnOnceDue(seen: false, lastMs: 0, nowMs: 1000, windowMs: 60_000), true);
        CheckEqual("日志节流：窗口内再发生要跳过（这就是把 6458 条压成 1 条的那一步）",
            CoreLog.WarnOnceDue(seen: true, lastMs: 1000, nowMs: 60_999, windowMs: 60_000), false);
        CheckEqual("日志节流：刚好到窗口边界要放行（判据是 >=，不是 >）",
            CoreLog.WarnOnceDue(seen: true, lastMs: 1000, nowMs: 61_000, windowMs: 60_000), true);
        CheckEqual("日志节流：超过窗口要放行",
            CoreLog.WarnOnceDue(seen: true, lastMs: 1000, nowMs: 200_000, windowMs: 60_000), true);
        CheckEqual("日志节流：时间回拨也要放行（否则一条回拨就把日志永久卡死）",
            CoreLog.WarnOnceDue(seen: true, lastMs: 100_000, nowMs: 9_000, windowMs: 60_000), true);

        /* ── ② WarnOnce 真的只写一条 ──────────────────────────────────
         *
         * 这是 ① 的落地验证：连续三次同一场景，必须只穿到 Write 一次。
         * 探针数的是"真正写出去"的次数 —— 断言打在"没有第二条"上，
         * 而这条正是回退掉节流之后会立刻变红的那条。 */
        int wrote = 0;
        CoreLog.ResetWarnOnceForTest();
        CoreLog.WarnOnceProbeForTest = _ => wrote++;
        try
        {
            CoreLog.WarnOnce("自检·节流", "第一条");
            CoreLog.WarnOnce("自检·节流", "第二条");
            CoreLog.WarnOnce("自检·节流", "第三条");
            CheckEqual("日志节流：同一场景连续三次，只真正写一条", wrote, 1);

            CoreLog.WarnOnce("自检·节流（另一个场景）", "x");
            CheckEqual("日志节流：不同场景互不影响（一个异常告警不该吃掉一条业务告警）", wrote, 2);

            /* 清掉记录之后必须还能写：否则"自检跑过一遍"就等于把日志静音了。 */
            CoreLog.ResetWarnOnceForTest();
            CoreLog.WarnOnce("自检·节流", "重置之后");
            CheckEqual("日志节流：清理记录之后能重新写", wrote, 3);
        }
        finally
        {
            CoreLog.WarnOnceProbeForTest = null;
            CoreLog.ResetWarnOnceForTest();
        }

        /* ── ③ 写入失败的判死规则 ─────────────────────────────────────
         *
         * 这条比节流重要：判错一次就是"索引永久空着，状态页说一切正常"。
         *
         * 为什么主判据是"连续失败批数"、而不是"CurrentDir 变空"：`AddDocsBinary`
         * 失败时只 `return -1`（TantivyApi.cs:296-300），**不调 `Close()`**；而
         * `CurrentDir` 只在 `OpenEx` / `Close()` 里被清空。于是 Rust 侧 writer 被
         * kill 之后 `CurrentDir` 一直是满的 —— 拿它判死，这条修复在真实现场
         * 永远不触发。现在 `writerClosed` 只保留为"确定死了"的快路径。
         *
         *   · 一批 / 两批失败（未到阈值）→ **别动** ready，
         *     否则一次杀软捏文件就把用户的整个索引判死（过度修复）
         *   · 连续到阈值 → 判死：清 ready + 拒绝写 Done=true
         *   · writer 被显式 Close（CurrentDir 变空）→ 立刻判死，不必等三批
         */
        const int threshold = QbarIndex.WriteFailureStreakForDead;
        CheckEqual("索引失败策略：零失败不算死（正常路径）",
            QbarIndex.WriterDeadOnFailure(0, writerClosed: false), false);
        CheckEqual("索引失败策略：单批 IO 失败不算死（否则一次抖动就把整个索引判死）",
            QbarIndex.WriterDeadOnFailure(1, writerClosed: false), false);
        CheckEqual("索引失败策略：差一批到阈值仍不算死（判据是 >=，边界不能提前）",
            QbarIndex.WriterDeadOnFailure(threshold - 1, writerClosed: false), false);
        CheckEqual("索引失败策略：连续失败到阈值就判死（writer 没了就是批批都失败）",
            QbarIndex.WriterDeadOnFailure(threshold, writerClosed: false), true);
        CheckEqual("索引失败策略：writer 已被显式关闭要立刻判死（CurrentDir 变空不必等三批）",
            QbarIndex.WriterDeadOnFailure(0, writerClosed: true), true);

        /* ── ④ 这一轮到底算不算"建完了"（能不能写 Done=true）───────────
         *
         * 四条判据各自独立都能造成残缺，所以是"或"：
         *   · 最后那次强制提交失败 → 索引缺一截（writer 可能活得好好的）
         *   · writer 死了 / 连续失败到阈值 → 后面的批根本没进索引
         *   · 本轮 writer 死过 → 中途丢掉的批不会回来（哪怕后来救活）
         *   · 本轮丢过条 → 同上，且这是**单调**量
         *
         * 第一条是**真机故障注入查出来的**：`Flush(force: true)` 的返回值以前
         * 被直接丢掉，"停在最后一万条上"就会缺一截还写 Done=true。
         * 后两条是同日第二次注入查出来的：`_writerDead` 立起来了却没人读。
         */
        CheckEqual("收尾判定：最后一批落了盘、通道也活、一条没丢 → 算建完了",
            QbarIndex.RoundIncomplete(lastFlushOk: true, consecutiveFailures: 0, writerClosed: false,
                                      writerDead: false, droppedDocs: 0), false);
        CheckEqual("收尾判定：最后一批没落盘就**不算建完**（这就是丢弃返回值的那条 bug）",
            QbarIndex.RoundIncomplete(lastFlushOk: false, consecutiveFailures: 0, writerClosed: false,
                                      writerDead: false, droppedDocs: 0), true);
        CheckEqual("收尾判定：通道连续失败到阈值也不算建完（哪怕最后一次提交成功了）",
            QbarIndex.RoundIncomplete(lastFlushOk: true, consecutiveFailures: threshold, writerClosed: false,
                                      writerDead: false, droppedDocs: 0), true);
        CheckEqual("收尾判定：writer 被关掉时一律不算建完",
            QbarIndex.RoundIncomplete(lastFlushOk: true, consecutiveFailures: 0, writerClosed: true,
                                      writerDead: false, droppedDocs: 0), true);

        /* ★ 2026-12-11：这两条是**真机现场**补的钉子，也是上一版判据的漏洞。
         *
         * 现场（`ip-fault-run2`，明文日志）：writer 在 15:29:56 被 kill，
         * 15:30:35 一次 commit 又因"拒绝访问"失败，之后 writer 被重开救活、
         * 后续提交成功 → `_writeFailStreak` 归零、`Flush(force:true)` 返回 true。
         * 旧判据据此认定"建完了"，写下 `Done: true, Completed: [C:\, D:\]`，
         * 而盘上只有 127,873 条、应有 307,200 条 —— 少了 58%，且再也不补扫。
         *
         * `_writerDead` 当时**已经立起来了**，只是收尾那一处从来没读它。
         * 所以这两条钉的是"单调量"：死过就是死过、丢过就是丢过，
         * 不能被"现在的状态看着还行"覆盖掉。 */
        CheckEqual("收尾判定：writer 本轮死过一次就不算建完（哪怕后来被重开救活、最后一批成功）",
            QbarIndex.RoundIncomplete(lastFlushOk: true, consecutiveFailures: 0, writerClosed: false,
                                      writerDead: true, droppedDocs: 0), true);
        CheckEqual("收尾判定：本轮丢过一条也不算建完（丢掉的文档不会因为通道恢复而回来）",
            QbarIndex.RoundIncomplete(lastFlushOk: true, consecutiveFailures: 0, writerClosed: false,
                                      writerDead: false, droppedDocs: 1), true);
        CheckEqual("收尾判定：writer 死过且又丢过条时，判据依旧是\"没建成\"（两个条件不互相抵消）",
            QbarIndex.RoundIncomplete(lastFlushOk: true, consecutiveFailures: 0, writerClosed: false,
                                      writerDead: true, droppedDocs: 3812), true);

        /* ── ⑤ "索引目录到底清干净了没有" ──────────────────────────────
         *
         * 这条判据是"重建之前"的前置条件。以前 `TryClearIndex` 删失败也照走，
         * 于是故障之后点「重建索引」能得到一份 4,802 条（正常 171,352 条）的假索引，
         * 还写 Done=true。判据必须只认 tantivy 的产物：
         * `state.json` / `dirstamps.json` 与索引同目录，但它们**本来就不该删**。
         */
        string probe = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "ip-artifacts-" + Guid.NewGuid().ToString("N"));
        try
        {
            System.IO.Directory.CreateDirectory(probe);
            CheckEqual("清空判据：空目录算清干净", QbarIndex.HasIndexArtifacts(probe), false);

            System.IO.File.WriteAllText(System.IO.Path.Combine(probe, "state.json"), "{}");
            System.IO.File.WriteAllText(System.IO.Path.Combine(probe, "dirstamps.json"), "{}");
            CheckEqual("清空判据：state.json / dirstamps.json 不算索引本体（它们就该留着）",
                QbarIndex.HasIndexArtifacts(probe), false);

            System.IO.File.WriteAllText(System.IO.Path.Combine(probe, "abc.store"), "x");
            CheckEqual("清空判据：还剩段文件就不算清干净", QbarIndex.HasIndexArtifacts(probe), true);

            System.IO.File.Delete(System.IO.Path.Combine(probe, "abc.store"));
            System.IO.File.WriteAllText(System.IO.Path.Combine(probe, "meta.json"), "{}");
            CheckEqual("清空判据：meta.json 还在也不许继续重建（它引用着已删的段）",
                QbarIndex.HasIndexArtifacts(probe), true);
        }
        finally
        {
            try { System.IO.Directory.Delete(probe, true); } catch (Exception ex) { CoreLog.Swallow(ex, "自检清理残留探针目录"); }
        }

        /* ── ⑥ 换 writer 的退避 ────────────────────────────────────────
         *
         * 自愈的做法是"关掉 → 重开 → 重放"，而重开一次 = 重新 mmap 一份 300 MB 的索引。
         * 这一步绝不能立刻连着做：失败几乎都是段文件被外部**短暂**占住（杀软实时扫描刚写
         * 出来的 .term/.idx、同步盘、备份工具），马上重开撞上的往往还是同一堵墙。
         * 但也不能退到秒级：那是扫描线程在干等，用户看到的是"建索引卡住了"。
         *
         * 更值得钉的是越界输入不许抛：这个函数在写线程上被调用，异常会顺着
         * FlushBatch → ScanRoot → lambda 炸出去，而 Parallel.ForEach 里任何一个
         * 异常都会让一整轮扫描白跑（几分钟）。
         */
        Check("索引自愈：第 1 次重放失败后的退避 < 第 2 次（越退越久）",
            QbarIndex.BackoffDelayMs(1) < QbarIndex.BackoffDelayMs(2));
        Check("索引自愈：第 2 次重放失败后的退避 < 第 3 次（单调递增，不能有回落）",
            QbarIndex.BackoffDelayMs(2) < QbarIndex.BackoffDelayMs(3));
        CheckEqual("索引自愈：退避有上限（再失败也不无限等，长期占住交给熔断）",
            QbarIndex.BackoffDelayMs(99), QbarIndex.BackoffDelayMs(3));
        Check("索引自愈：上限本身是秒级以内（扫描线程不能在这儿睡几秒）",
            QbarIndex.BackoffDelayMs(QbarIndex.ReopenAttempts) <= 2000);
        Check("索引自愈：attempt 0 不抛异常、且是合法毫秒数",
            QbarIndex.BackoffDelayMs(0) >= 0);
        Check("索引自愈：负数 attempt 不抛异常、且是合法毫秒数",
            QbarIndex.BackoffDelayMs(-5) >= 0);

        /* ── ⑦ "writer 已经被杀"的判据 ─────────────────────────────────
         *
         * 这条判据决定"要不要换 writer"。判漏了 → 后面每一批都喂给那个死掉的 writer，
         * 整轮建索引作废（1.9.1 真机：307,200 条只落 127,873 条、41.6%）；判宽了 →
         * 一次普通 PermissionDenied 就重开一次索引，CPU 被重开循环吃掉。
         *
         * 现场原话就是 tantivy 的 "An index writer was killed."。为什么要大小写不敏感：
         * 真机日志里同一条错误出现过两种拼法（`An index writer was killed.` 与库内部
         * `format!` 拼出来的小写变体），而判据按字面匹配 —— 漏一个大小写就等于没修。
         */
        CheckEqual("writer 判死：命中 tantivy 的原话",
            QbarIndex.IsWriterKilledError("写入文档失败：An index writer was killed."), true);
        CheckEqual("writer 判死：大小写变体也要命中（两种拼法真机都出现过）",
            QbarIndex.IsWriterKilledError("an index writer WAS killed"), true);
        CheckEqual("writer 判死：普通的 PermissionDenied 不算（否则一次抖动就重开整个索引）",
            QbarIndex.IsWriterKilledError("PermissionDenied: 拒绝访问。 (.store)"), false);
        CheckEqual("writer 判死：空串不算（LastError 没被填过的时候就是这个）",
            QbarIndex.IsWriterKilledError(""), false);
        CheckEqual("writer 判死：null 不算（调用方不保证非空）",
            QbarIndex.IsWriterKilledError(null), false);

        /* ── ⑧ 重放留底的内存上限 ──────────────────────────────────────
         *
         * 留底是为了重放，但"失败时还继续攒"正是 2026-11-25 那次工作集冲到 5 GB 的成因。
         * 两条边界都得钉：刚好装满要**放行**（上限是"一个扫描批 + 余量"，卡死在这儿等于
         * 主力批次永远不留底、自愈等于没做）；超一条就要**拒绝**（拒绝时按"这批放弃重放"
         * 如实记账，而不是静默憋着）。
         *
         * 第三条钉的是判据写法：`retained + incoming > Max` 在 incoming 接近 int.MaxValue
         * 时会整型回绕成负数，"明显超了"被判成"没超" —— 内存防线不能有能绕过去的输入。
         */
        const int replayMax = QbarIndex.PendingDocsMax;
        CheckEqual("重放留底：刚好装到上限要放行（上限 = 一个扫描批 + 余量，卡死在这儿等于主力批次永远不留底）",
            QbarIndex.ReplayBudgetExceeded(replayMax - 1, 1), false);
        CheckEqual("重放留底：超一条就要拒绝（拒绝时记账，不许无限攒）",
            QbarIndex.ReplayBudgetExceeded(replayMax, 1), true);
        CheckEqual("重放留底：超大 incoming 不能靠加法回绕绕过判据",
            QbarIndex.ReplayBudgetExceeded(1, int.MaxValue), true);

        /* ── ⑨ 重放从留底的第几条开始（QA ③，2026-12-12）─────────────
         *
         * 现场：`ReopenAndReplayLocked` 的第一件事是 `TantivyApi.Close()`，而
         * `ipidx_close()` 内部有一句 `engine.writer.commit()`（src/ipidx/src/lib.rs:1144）——
         * writer 还活着时，那次 Close **会把待提交的文档真的落盘**。这时整份重放
         * 就是同一批 add 进两次：tantivy 是 append-only，搜索里出现两条一模一样的
         * 文档，而且删不掉（`delete_term` 一次只吃一个 opstamp 之前）。
         * 反过来，Close 的 commit 也失败时那些文档是真的没了，一条都不能少放 ——
         * 少放就是 1.9.1 那个 307,200 → 127,873。
         *
         * 所以判据只能是"数"：重开之后盘上多了几条（`accepted`），重放就从第几条开始。
         * QA 报的"短收 + commit 失败 → 重放把已接收的 n 条写重"是它决定
         * `accepted = 已接收条数` 的那个特例。
         *
         * 四个边界一条都不能少：一条都没落盘（整份重放）、全都在（不用重放）、
         * 中间（从 accepted 开始）、非法输入不抛（这段跑在写线程上，抛出去会让
         * 一整轮扫描白跑几分钟）。
         */
        CheckEqual("重放起点：一条都没落盘 → 整份重放（漏放就是 1.9.1 那个 307,200 → 127,873）",
            QbarIndex.ReplayTailStart(submitted: 200, accepted: 0), 0);
        CheckEqual("重放起点：全都在盘上了 → 一条都不用再放（再放就是写重，append-only 删不掉）",
            QbarIndex.ReplayTailStart(submitted: 200, accepted: 200), 200);
        CheckEqual("重放起点：只落了一部分 → 从 accepted 开始（Close 顺手落盘的那截跳过）",
            QbarIndex.ReplayTailStart(submitted: 200, accepted: 137), 137);
        CheckEqual("重放起点：非法输入（没有东西可放）不抛异常、也不越界",
            QbarIndex.ReplayTailStart(submitted: 0, accepted: 0), 0);

        /* ── ⑩ 自愈日志的节流（QA ②，2026-12-12）──────────────────────
         *
         * 为什么不能用 `WarnOnce`：它是**每进程一次**。QA 那轮 16:58:02 的第二次
         * 自愈一行日志都没有 —— 用户报"索引少了一截"时日志里只有第一次，
         * 会被引向"只坏过一次"的错误结论。
         *
         * 改成"计数一变就留痕 + 计数没变时按窗口提醒"。四种情形都得钉：
         * 计数变了必须放行（这是主路径）；同计数且在窗口内跳过（否则状态行轮询
         * 会把日志刷爆）；同计数但过了窗口放行（状态还在，用户随时能看到最新一次）；
         * 时间回拨也放行 —— 宁可多一条，不能因为一次回拨把日志永久卡死
         * （同 `CoreLog.WarnOnceDue` 的取舍）。
         */
        const int healWindow = 30_000;
        CheckEqual("自愈日志：计数变了就放行（自愈是稀有事件，一次一行不算多）",
            QbarIndex.HealLogDue(healCount: 2, loggedCount: 1, lastMs: 1_000, nowMs: 1_100, windowMs: healWindow),
            true);
        CheckEqual("自愈日志：同一计数且在窗口内要跳过（状态行轮询不能把日志刷爆）",
            QbarIndex.HealLogDue(healCount: 2, loggedCount: 2, lastMs: 1_000,
                                 nowMs: 1_000 + healWindow - 1, windowMs: healWindow), false);
        CheckEqual("自愈日志：同一计数但窗口已过要放行（状态还在，用户随时能看到最新一次）",
            QbarIndex.HealLogDue(healCount: 2, loggedCount: 2, lastMs: 1_000,
                                 nowMs: 1_000 + healWindow, windowMs: healWindow), true);
        CheckEqual("自愈日志：时间回拨要放行（不能因为一次回拨把日志永久卡死）",
            QbarIndex.HealLogDue(healCount: 2, loggedCount: 2, lastMs: 9_000, nowMs: 1_000, windowMs: healWindow),
            true);

        /* ── ⑪ 现在该不该再去试一次补开（QA ①，2026-12-12）──────────────
         *
         * 现场：索引目录被永久拒写时，`EnsureOpenLocked` 每一批都发一次 `OpenEx`，
         * 2.6 秒里 1,377 次；而 `TantivyApi.OpenEx` 失败时自己会打一行日志，
         * 于是 app.log 的 67%（521.8 KB / 775.7 KB）全是同一句话，CPU 单核均值 135.6%。
         *
         * 根因不在日志，在**判据**：熔断只在 `_commitFailStreak >= 3` 时置位，
         * 而永久拒写下只会有 1 次 commit 失败 —— writer 判死之后批次在 add 就失败，
         * `Commit` 不再被调用，那个计数永远停在 1。所以补开必须有自己的两条短路，
         * 而且两条的**方向必须相反**：
         *   · 宽限期内照试（判死可能只是瞬时拒写，"能搜到旧文档"比省一次 OpenEx 值钱）；
         *   · 超宽限就停（扫描都停了，没有新批次，补开打开也写不进东西去）；
         *   · 连续失败到阈值就停（门确定锁着，等有证据证明它开了再试）；
         *   · 一切正常当然要试（这是正常路径）。
         */
        const int grace = QbarIndex.WriterDeadGraceMs;
        CheckEqual("补开：writer 已判死但仍在宽限内 → 要试（判死可能只是瞬时拒写，旧文档还能救）",
            QbarIndex.ShouldTryReopen(true, 1_000, 1_000 + grace - 1, grace, 0), true);
        CheckEqual("补开：writer 已判死且超出宽限 → 不试（扫描都停了，没有新批次可写）",
            QbarIndex.ShouldTryReopen(true, 1_000, 1_000 + grace, grace, 0), false);
        CheckEqual("补开：连续失败到阈值 → 不试（门确定锁着，再问一次只是多一行日志）",
            QbarIndex.ShouldTryReopen(false, 0, 9_999, grace, QbarIndex.OpenFailStreakForBlock), false);
        CheckEqual("补开：一切正常 → 要试（这是索引被留在未打开之后唯一的恢复路径）",
            QbarIndex.ShouldTryReopen(false, 5_000, 6_000, grace, 0), true);

        /* ── ⑫ add 失败之后该不该走自愈（QA ① 的另一半）────────────────
         *
         * `ShouldHealOnAddFailure` 把 FlushBatch 里两条判据收成一个具名函数，
         * 顺带把"什么时候**不该**自愈"说清：一次普通 PermissionDenied 下一批通常
         * 自己就好了，而一次自愈 = 关索引 + 重开 492 MB + 重放一整批，
         * 代价比丢掉那一批高得多。三条边界：killed 字样立刻救；连续到阈值先换再判；
         * 纯 PermissionDenied 且没到阈值 → 不救。
         */
        CheckEqual("自愈判据：错误原话是 writer was killed → 必须救（同一个 writer 之后每一批都会被拒）",
            QbarIndex.ShouldHealOnAddFailure(1, "写入文档失败：An index writer was killed."), true);
        CheckEqual("自愈判据：连续失败到阈值 → 要救（段文件被反复捏住，换 writer 往往就好了）",
            QbarIndex.ShouldHealOnAddFailure(QbarIndex.WriteFailureStreakForDead,
                                             "PermissionDenied: 拒绝访问。 (.store)"), true);
        CheckEqual("自愈判据：纯 PermissionDenied 且没到阈值 → 不自愈（下一批通常自己好，自愈代价更高）",
            QbarIndex.ShouldHealOnAddFailure(1, "PermissionDenied: 拒绝访问。 (.store)"), false);

        /* ── ⑬ 重放短收的缺口（QA 第三轮，2026-12-12）────────────────────
         *
         * `AddDocsBinary` / `AddDocs` 返回的是**接收条数**，不是成败。磁盘被持续捏住时
         * 它会短收（`0 <= got < docs.Count`）。旧代码只判 `< 0`，短收于是被当成写成功，
         * 一路走 `HealResult.Replayed` —— "自愈成功 ⇒ 一条都不丢"这条核心承诺出现了
         * 唯一的口子：QA 现场两次"重放 400 条成功"，盘上只多 201 / 2 条，
         * 那 199 / 398 条连账都没有（`--index-status` 还显示"丢条 0"）。
         *
         * 七个边界一个都不能少：全收、短收、一条都没收、没有提交、ABI 回负值
         * （不能变成负缺口去抵别的账）、回多于提交数（不能超过计划条数）、非法输入不抛
         * （这段跑在写线程上，抛出去会让一整轮扫描白跑）。
         */
        CheckEqual("重放短收：全部接收 → 缺口 0（这是绝大多数正常轮）",
            QbarIndex.ReplayShortfall(submitted: 400, accepted: 400), 0);
        CheckEqual("重放短收：只收 221 条 → 缺口 179（QA 现场那一格，必须记账）",
            QbarIndex.ReplayShortfall(submitted: 400, accepted: 221), 179);
        CheckEqual("重放短收：一条都没收 → 缺口等于提交数（整批都要记丢）",
            QbarIndex.ReplayShortfall(submitted: 400, accepted: 0), 400);
        CheckEqual("重放短收：没有东西可放 → 缺口 0（空清单不是缺失）",
            QbarIndex.ReplayShortfall(submitted: 0, accepted: 0), 0);
        CheckEqual("重放短收：ABI 异常回负值 → 按全丢算（负值绝不能变成负缺口去抵别的账）",
            QbarIndex.ReplayShortfall(submitted: 400, accepted: -1), 400);
        CheckEqual("重放短收：回多于提交数 → 缺口 0，不许返回负数（多记会撑破「盘上 + 丢条 <= 计划」）",
            QbarIndex.ReplayShortfall(submitted: 400, accepted: 999), 0);
        CheckEqual("重放短收：非法输入（两个都非法）不抛异常、也不越界",
            QbarIndex.ReplayShortfall(submitted: -5, accepted: -5), 0);

        /* ── ⑭ 重放"跳过"必须可证（QA 第四轮，2026-12-12）────────────────────
         *
         * ⑬ 那条量的是 `submitted − accepted`，接不住真实现场：`add_docs_common`
         * 只在空路径上 `continue`，写失败一律 `return -5`（整批失败）——
         * 它**从不短收**。磁盘被捏住时看到的是"全接收了、只落了一部分"，
         * 缺口在 `accepted − landed`，而 ⑬ 那一格永远是 0。
         *
         * 真正吞掉那 199 条的是 `skip`：旧代码把"盘上多出来多少条"这个**总数**
         * 当成了"清单的前多少条"。盘上多出来的完全可能是上一轮的文档，
         * 而清单的前 199 条其实一条都没落盘 —— 跳过的从不进 writer，也不进任何账，
         * 而且此后不会再被重放。
         *
         * 新判据只有"整份都在"才允许跳：`0 < grew < totalAdds` 一律 0。
         * 跳过的代价是静默丢文档，不跳的代价只是多烧一点 I/O（重放是先删后加、幂等的）。
         */
        CheckEqual("重放跳过：盘上多了 400 条（整份都在）→ 全部跳过",
            QbarIndex.ReplaySkipAdds(totalAdds: 400, durableGrew: 400, committedDocs: 20), 400);
        CheckEqual("重放跳过：盘上多了 460 条（比清单还多）→ 也全跳过，不许超过清单条数",
            QbarIndex.ReplaySkipAdds(totalAdds: 400, durableGrew: 460, committedDocs: 20), 400);
        CheckEqual("重放跳过：盘上只多了 199 条 → 一条都不许跳（r8 现场：这 199 条就是这么丢的）",
            QbarIndex.ReplaySkipAdds(totalAdds: 400, durableGrew: 199, committedDocs: 20), 0);
        CheckEqual("重放跳过：盘上没变多 → 整份重放",
            QbarIndex.ReplaySkipAdds(totalAdds: 400, durableGrew: 0, committedDocs: 20), 0);
        CheckEqual("重放跳过：没有可信基线（本轮还没提交成功过）→ 一律不跳",
            QbarIndex.ReplaySkipAdds(totalAdds: 400, durableGrew: 400, committedDocs: 0), 0);
        CheckEqual("重放跳过：清单是空的 → 没有可跳的",
            QbarIndex.ReplaySkipAdds(totalAdds: 0, durableGrew: 400, committedDocs: 20), 0);
        /* 把 r8 现场那三个数字整条重算一遍：这是"验收线"本身，不是又一次边界检查。
         * 基线 20 + 清单 400 - 跳过 N。旧代码 N=199 → 221（QA 连续三次看到的那个数）；
         * 新代码 N=0 → 420。一个数字之差就是 199 条文档会不会回来。 */
        CheckEqual("重放跳过：r8 的输入（基线 20 / 清单 400 / 盘上多 199）→ 终态 420，不是 221",
            20L + (400 - QbarIndex.ReplaySkipAdds(totalAdds: 400, durableGrew: 199, committedDocs: 20)), 420L);

        /* ── ⑮ 落盘缺口（QA 第四轮，2026-12-12）──────────────────────────
         *
         * `Commit()` 返回 0 只是"没报错"。这个缺口量的是"数一遍盘"的结果，
         * 是 ⑬ 的上游：⑬ 量"writer 收了几条"，这里量"盘上真的多了几条"。
         * 两个缺口取 `max` 记账（⑬ 是这里的子集），所以这里回多于计划必须是 0 —— 负数
         * 会去抵掉另一本账，`盘上 + 丢条 <= 计划` 立刻破。
         */
        CheckEqual("落盘缺口：应落 400、实落 400 → 0",
            QbarIndex.ReplayLandedShort(planned: 400, landed: 400), 0);
        CheckEqual("落盘缺口：应落 400、实落 221 → 179（r8 的形状：全接收了但只落一部分）",
            QbarIndex.ReplayLandedShort(planned: 400, landed: 221), 179);
        CheckEqual("落盘缺口：应落 400、实落 0 → 400（一条都没落）",
            QbarIndex.ReplayLandedShort(planned: 400, landed: 0), 400);
        CheckEqual("落盘缺口：没有应落的 → 0",
            QbarIndex.ReplayLandedShort(planned: 0, landed: 0), 0);
        CheckEqual("落盘缺口：实落多于计划 → 0，不许返回负数（负数会去抵别的账）",
            QbarIndex.ReplayLandedShort(planned: 400, landed: 999), 0);
        CheckEqual("落盘缺口：非法输入不抛异常、也不越界",
            QbarIndex.ReplayLandedShort(planned: -1, landed: -1), 0);

        /* ── ⑯ 成功分支该记多少丢条（QA 第四轮，2026-12-12）──────────────
         *
         * 这一格是 **`Done` 的唯一信号源**：它回 > 0 → `CountDroppedLocked` →
         * `droppedDocs > 0` → `RoundIncomplete` 为真 → **不写 `Done=true`**。
         * 它回 0，就再也没有第二个人去核对"重放报成功的那些是不是真落盘了"
         * —— 于是 `Done=true` + 永久缺一截，用户看到的每个字都是"正常"。
         *
         * 所以两条来源都要覆盖、且不双计：接收缺口（`submitted − accepted`）与
         * 落盘缺口（`planned − landed`）取 `max`，上限截到 `planned`。
         * 测不出落盘（`measurable == false`）时**只记接收缺口**，不许按"盘上一动不动"猜。
         *
         * ★ QA 第五轮（2026-12-12）：第三个参数改收**已经算好的落盘缺口**
         * （调用方按 `ReplayLandedShort(expectedGrow, landedOnHeal)` 先算出来），
         * 不再收"净增 `landed − skip`"。上一版这里收净增、触发验证那边收
         * `accepted − deleteOps` —— 两个分母不一致：清单里删除条数 ≥ 净增时触发被放过、
         * 记账照记整批，于是出现「重放 400 条，实际接收 400 条，400 条记丢条」
         * （QA 11 轮里撞到 4 次）。现在两边共用 `expectedGrow` 这一个下界。
         */
        /* ★ QA 第五轮的四个数（team-lead 点名的验收格，前两条是方向相反的两个病）：
         *   ① 清单里 delete 条数 ≥ 净增（`ExpectedGrow = 0`）、盘点净增也是 0 → **0**。
         *      上一版这一格会记 400：触发那边扣了 delete（`expected = 0`，0 < 0 为假，放过），
         *      记账那边收的是净增（`landedAfterNet = 0` → 记满 400）。代价是 `Done=false`
         *      + 下次启动整盘重扫 80–100 s + 状态页写"本轮丢条 400 条"。
         *   ② 接收 == 提交、盘上只多 199 → **199**。真缺口不许被顺手吞掉。
         *   ③ 测不出 → 0（"不知道"不许掰成"全丢"）。
         *   ④ 短收 400 且落盘缺口 400 → **400**，不是 800（取 max，不双计）。 */
        CheckEqual("重放记账：清单里删除占满（期望净增 0）、盘点也没长 → 记 0（第五轮那 4 次假丢条就是这一格）",
            QbarIndex.ReplayBooked(planned: 400, shortfall: 0, landedShort: 0, measurable: true), 0);
        CheckEqual("重放记账：接收 == 提交但盘上只多 199 → 记 199（r8 的真缺口，不许丢）",
            QbarIndex.ReplayBooked(planned: 400, shortfall: 0, landedShort: 199, measurable: true), 199);
        CheckEqual("重放记账：测不出落盘且接收没缺口 → 记 0（不许凭空记出「丢了一批」）",
            QbarIndex.ReplayBooked(planned: 400, shortfall: 0, landedShort: 0, measurable: false), 0);
        CheckEqual("重放记账：短收 400 + 落盘缺口 400 → 记 400，不是 800（取 max，不双计）",
            QbarIndex.ReplayBooked(planned: 400, shortfall: 400, landedShort: 400, measurable: true), 400);

        CheckEqual("重放记账：全接收、一条没落 → 记满 400（r8 该记的那个数，以前是 0）",
            QbarIndex.ReplayBooked(planned: 400, shortfall: 0, landedShort: 400, measurable: true), 400);
        CheckEqual("重放记账：两个缺口一致（179/179）→ 记 179，也不双计",
            QbarIndex.ReplayBooked(planned: 400, shortfall: 179, landedShort: 179, measurable: true), 179);
        CheckEqual("重放记账：落盘缺口大于接收缺口（179 / 300）→ 记 300（大者胜）",
            QbarIndex.ReplayBooked(planned: 400, shortfall: 179, landedShort: 300, measurable: true), 300);
        CheckEqual("重放记账：接收缺口大于落盘缺口（300 / 179）→ 记 300（大者胜，反向也一样）",
            QbarIndex.ReplayBooked(planned: 400, shortfall: 300, landedShort: 179, measurable: true), 300);
        CheckEqual("重放记账：没有计划 → 记 0",
            QbarIndex.ReplayBooked(planned: 0, shortfall: 400, landedShort: 0, measurable: true), 0);
        CheckEqual("重放记账：缺口撑破计划（999）→ 截到 400，保证 `盘上 + 丢条 <= 计划`",
            QbarIndex.ReplayBooked(planned: 400, shortfall: 0, landedShort: 999, measurable: true), 400);
        CheckEqual("重放记账：测不出落盘 → 只记接收缺口（不猜、也不吞）",
            QbarIndex.ReplayBooked(planned: 400, shortfall: 179, landedShort: 0, measurable: false), 179);
        CheckEqual("重放记账：缺口是负数（调用方算错）→ 按 0 算，不许凭负数抵账、也不许凭空记丢条",
            QbarIndex.ReplayBooked(planned: 400, shortfall: 0, landedShort: -5, measurable: true), 0);

        /* ── ⑰ 期望净增（QA 第六轮，2026-12-12）──────────────────────────
         *
         * `ExpectedGrow` 是**唯一的分母**：触发落盘验证用它（`landedOnHeal < expectedGrow`），
         * 记账也用它（`ReplayLandedShort(expectedGrow, landedOnHeal)`）。
         * 上一轮它没有自己的钉子，只有 `ReplayBooked` 的四格间接兜着 ——
         * 间接兜住的格子挡不住"返回值本身是负数"这种漂移，所以这里直接量它。
         *
         * `accepted = planned − shortfall`（`ReplayShortfall` 的契约，这里 shortfall 取 0）。
         * 三格要钉的语义：delete 吞掉净增 → 0；delete 比接收还多 → 仍 0（不许负）；
         * 没有 delete → 全额。
         */
        CheckEqual("期望净增：接收 400、没有删除 → 400（全额）",
            QbarIndex.ExpectedGrow(plannedAdds: 400, shortfall: 0, deleteOps: 0), 400L);
        CheckEqual("期望净增：接收 400、删除 400 → 0（删除吞掉全部净增，不许变成负数）",
            QbarIndex.ExpectedGrow(plannedAdds: 400, shortfall: 0, deleteOps: 400), 0L);
        CheckEqual("期望净增：接收 19、删除 500 → 0（删得比加得多也不许负数）",
            QbarIndex.ExpectedGrow(plannedAdds: 19, shortfall: 0, deleteOps: 500), 0L);
    }
}
