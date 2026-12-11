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
    }
}
