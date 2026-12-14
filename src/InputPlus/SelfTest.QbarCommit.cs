using System;
using InputPlus.Core.Qbar;

namespace InputPlus;

/// <summary>
/// 自检：到点提交（v1.9.40）。
///
/// ── 为什么必须有这一组 ────────────────────────────────────────────
/// `CommitIntervalMs = 60000` 这道时间闸原来只有 `ShouldCommit` 在读，而它的全部调用点
/// 都是"判 false 就直接 return" —— 没有任何定时器到点回来看一眼。磁盘上没有后续 watcher
/// 事件时，pending=1 的那条要等到下一次无关的写事件才被提交：用户刚新建 / 改名的文件
/// 长时间搜不到，而设置页一路显示「可用 · 实时监视：全部实时」。
///
/// ── 诚实边界 ────────────────────────────────────────────────────
/// 定时器本体在自检进程里**永远不武装**（ShouldCommit 在自检里恒 true，pending 不会滞留），
/// 所以"真的到点提交了"没法用自检证明。这里钉死的是两个纯函数：
///   · <see cref="QbarIndex.CommitTimerDelay"/>：该不该武装、等多久（含 100 ms 下限与
///     失败后的整周期重试）；
///   · <see cref="QbarIndex.DescribePendingCommit"/> 与 <see cref="QbarIndex.DescribeSummary"/>：
///     状态卡和摘要行怎么把"还有 N 条没落盘"实话实说，以及不传新参数时既有措辞逐字不变。
/// </summary>
public static partial class SelfTest
{
    private static void TestQbarCommitTimerDelay()
    {
        /* 没有待提交：不需要武装。 */
        CheckEqual("到点提交：pending 0 → 不武装（-1）",
            QbarIndex.CommitTimerDelay(0, 0, false), -1L);
        CheckEqual("到点提交：pending 为负 → 不武装（-1）",
            QbarIndex.CommitTimerDelay(-3, 12_345, false), -1L);

        /* 正常计时：整周期 60 秒，按已流逝的时间递减。 */
        CheckEqual("到点提交：刚到点（elapsed 0）→ 等整周期 60000 ms",
            QbarIndex.CommitTimerDelay(1, 0, false), 60000L);
        CheckEqual("到点提交：已等 59000 ms → 还差 1000 ms",
            QbarIndex.CommitTimerDelay(1, 59_000, false), 1000L);
        CheckEqual("到点提交：刚好到 60000 ms → 下限 100 ms（不许 0）",
            QbarIndex.CommitTimerDelay(1, 60_000, false), 100L);

        /* 已过期：不能在调用方的写路径上同拍提交（调用方可能还持着 WriteGate），钳到 100 ms。 */
        CheckEqual("到点提交：已过期（elapsed 99999）→ 钳到 100 ms 下限（不是 0 也不是负数）",
            QbarIndex.CommitTimerDelay(1, 99_999, false), 100L);

        /* 失败 / 熔断：按整周期重试、不看 elapsed —— 否则熔断 5 分钟期间会变成 10 次/秒的空转。 */
        CheckEqual("到点提交：失败后重试（elapsed 已过期）→ 仍按整周期 60000 ms",
            QbarIndex.CommitTimerDelay(1, 99_999, afterFailure: true), 60000L);
        CheckEqual("到点提交：失败后重试（elapsed 0）→ 同样按整周期 60000 ms",
            QbarIndex.CommitTimerDelay(5, 0, afterFailure: true), 60000L);

        /* 异常输入（elapsed 为负）也不许把等待拉得比一个整周期更长。 */
        CheckEqual("到点提交：elapsed 为负 → 上限钳到整周期 60000 ms",
            QbarIndex.CommitTimerDelay(1, -5_000, false), 60000L);
    }

    private static void TestQbarPendingCommitText()
    {
        /* 没有待提交 → 空串（调用方据此决定加不加这一行）。 */
        CheckEqual("待提交文案：0 条 → 空串",
            QbarIndex.DescribePendingCommit(0, 0), "");
        CheckEqual("待提交文案：pending 为负 → 空串",
            QbarIndex.DescribePendingCommit(-1, 5_000), "");

        string mid = QbarIndex.DescribePendingCommit(1, 30_000);
        Check("待提交文案：1 条 / 已等 30 秒 → 含「待提交 1 条」",
            mid.Contains("待提交 1 条", StringComparison.Ordinal), mid);
        Check("待提交文案：1 条 / 已等 30 秒 → 含「30 秒」",
            mid.Contains("30 秒", StringComparison.Ordinal), mid);
        CheckEqual("待提交文案：1 条 / 已等 30 秒 → 逐字",
            mid, "待提交 1 条 · 最多再等 30 秒");

        /* 向上取整：还剩 999 ms 也要说"再等 1 秒"，不能四舍五入成 0。 */
        CheckEqual("待提交文案：还剩 999 ms → 向上取整说 1 秒",
            QbarIndex.DescribePendingCommit(2, 59_001), "待提交 2 条 · 最多再等 1 秒");

        /* 已过期：下一拍就落盘；绝不许出现负数秒（"-"）。 */
        string expired = QbarIndex.DescribePendingCommit(7, 99_999);
        Check("待提交文案：已过期 → 含「下一拍就落盘」",
            expired.Contains("下一拍就落盘", StringComparison.Ordinal), expired);
        Check("待提交文案：已过期 → 不含「-」（不许出现负数秒）",
            expired.IndexOf('-') < 0, expired);
        CheckEqual("待提交文案：已过期 → 逐字", expired, "待提交 7 条 · 下一拍就落盘");

        /* 上限钳到 60000 ms：elapsed 为负也不许报出 65 秒这种数。 */
        string pinned = QbarIndex.DescribePendingCommit(2, -5_000);
        CheckEqual("待提交文案：elapsed 为负 → 钳到 60 秒上限", pinned, "待提交 2 条 · 最多再等 60 秒");
        Check("待提交文案：钳到上限时秒数不超过 60",
            pinned.Contains("最多再等 60 秒", StringComparison.Ordinal)
            && pinned.IndexOf("65", StringComparison.Ordinal) < 0, pinned);

        /* 摘要行：不传待提交 / 传 pendingCommit: 0 必须逐字相同 —— 直接守住
         * SelfTest.QbarReport.cs 里 4 处把措辞钉死的既有调用。 */
        var builtAt = new DateTime(2026, 12, 14, 10, 0, 0);
        string plain = QbarIndex.DescribeSummary(
            files: 250_000, dirs: 169_319, bytes: 142_082_048, builtAt: builtAt,
            droppedDocs: 0, replayedBack: 0, healCount: 0,
            phase: QbarIndex.QbarPhase.Ready, problem: "", writeFault: "");
        string withZero = QbarIndex.DescribeSummary(
            files: 250_000, dirs: 169_319, bytes: 142_082_048, builtAt: builtAt,
            droppedDocs: 0, replayedBack: 0, healCount: 0,
            phase: QbarIndex.QbarPhase.Ready, problem: "", writeFault: "",
            lastHeal: "", pendingCommit: 0, msSinceCommit: 45_000);
        CheckEqual("摘要行：传 pendingCommit: 0 → 与不传逐字相同（守住既有 4 处调用）", withZero, plain);
        Check("摘要行：没有待提交时不许凭空出现「待提交」",
            plain.IndexOf("待提交", StringComparison.Ordinal) < 0, plain);

        string withPending = QbarIndex.DescribeSummary(
            files: 250_000, dirs: 169_319, bytes: 142_082_048, builtAt: builtAt,
            droppedDocs: 0, replayedBack: 0, healCount: 0,
            phase: QbarIndex.QbarPhase.Ready, problem: "", writeFault: "",
            lastHeal: "", pendingCommit: 3, msSinceCommit: 30_000);
        CheckEqual("摘要行：有待提交 → 在「索引可用」那一支的尾巴接「 · 待提交 N 条 · 最多再等 S 秒」",
            withPending, plain + " · 待提交 3 条 · 最多再等 30 秒");
    }
}
