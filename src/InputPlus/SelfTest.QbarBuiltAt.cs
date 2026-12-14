using System;
using InputPlus.Core.Qbar;

namespace InputPlus;

/// <summary>
/// 自检：「建索引于 …」这一行说的是不是实话（v1.9.41）。
///
/// ── 为什么必须有这一组 ────────────────────────────────────────────
/// 沿用旧索引那条路（<c>QbarIndex.Build.cs</c> 的 <c>LoadStats(QbarPhase.Reused)</c>）
/// 以前一律用 <c>DateTime.Now</c> 记账，于是**上周建好的索引**在每次重启后都被说成
/// 「建索引于 &lt;今天这次开机的时间&gt;」。盘上的 state.json 其实写着上次建完的时刻
/// （<c>FinishedAt</c>），只是从来没人读 —— 代码在说谎，而且骗的是用户唯一会主动
/// 来看的那一栏。
///
/// ── 诚实边界 ────────────────────────────────────────────────────
/// 自检进程里没有"重启进程再读一份旧 state.json"这种能力，所以"真机上重启之后到底
/// 会不会显示上周那个时间"这一层**这里验不到**（要真跑两次进程 + 复用一个数据目录）。
/// 这里钉住的是它下面那层纯逻辑：<c>IndexState.BuiltAtOrZero()</c> 怎么取值、
/// <c>QbarIndex.BuiltAtTicksOr</c> 会不会把传进来的时刻吞掉、以及摘要/状态卡
/// 遇到"不知道"时不许摆出 `0001-01-01`。
/// </summary>
public static partial class SelfTest
{
    private static void TestQbarBuiltAt()
    {
        /* ── ① 取值顺序：FinishedAt 优先，回退 StartedAt，都没有就是"不知道" ──
         * 真实形态：新版 state.json（两个都有）、老版本（只有 StartedAt）、
         * 以及一份从没写成过的 state.json（两个都是 default）。 */
        var finished = new DateTime(2026, 12, 10, 21, 34, 56);
        var started = new DateTime(2026, 12, 10, 21, 30, 12);

        CheckEqual("建索引时间：state.json 只有 FinishedAt（建完那一刻）→ 就用它",
            QbarIndex.BuiltAtOrZeroForTest(default, finished), finished);

        CheckEqual("建索引时间：state.json 只有 StartedAt（老版本没有 FinishedAt）→ 回退到它",
            QbarIndex.BuiltAtOrZeroForTest(started, default), started);

        CheckEqual("建索引时间：state.json 两个都有 → 优先 FinishedAt（不是开始建的那一刻）",
            QbarIndex.BuiltAtOrZeroForTest(started, finished), finished);

        CheckEqual("建索引时间：state.json 两个都是 default → 返回 default（= 不知道，界面写「未知」）",
            QbarIndex.BuiltAtOrZeroForTest(default, default), default);

        /* ── ② 时钟异常防御：用户改过系统时间 / 换了时区，盘上的时刻可能在未来 ──
         * 摆一个"明天"出来是纯粹的假话，必须钳到"现在"。 */
        DateTime future = DateTime.Now.AddDays(1);
        DateTime clamped = QbarIndex.BuiltAtOrZeroForTest(default, future);
        Check("建索引时间：FinishedAt 在未来 → 结果不晚于现在（钳制，不许照抄未来时刻）",
            clamped <= DateTime.Now && clamped > DateTime.Now.AddMinutes(-5),
            "clamped=" + clamped.ToString("yyyy-MM-dd HH:mm:ss")
            + " · now=" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));

        /* ── ③ 摘要那一行：不知道就写「未知」，绝不出现 `0001-01-01` ──
         * 现场形态是这一轮还没建完（`_builtAtTicks == 0` → `BuiltAt == MinValue`），
         * 状态页以前会摆出「建索引于 0001-01-01 00:00:00」。 */
        string unknown = QbarIndex.DescribeSummary(
            files: 0, dirs: 0, bytes: 0, builtAt: DateTime.MinValue,
            droppedDocs: 0, replayedBack: 0, healCount: 0,
            phase: QbarIndex.QbarPhase.Ready, problem: "", writeFault: "");
        Check("建索引时间：摘要行的时刻是 MinValue → 必须写「未知」",
            unknown.Contains("未知"), unknown);
        Check("建索引时间：摘要行的时刻是 MinValue → 不许出现 0001-01-01",
            unknown.IndexOf("0001-01-01", StringComparison.Ordinal) < 0, unknown);

        /* ── ④ 真实日期逐字不变：`SelfTest.QbarReport.cs` 的 4 处调用把措辞钉死了，
         * 这里用同一个真实日期再跑一次，防"顺手统一措辞"把既有文案改掉。 ── */
        string known = QbarIndex.DescribeSummary(
            files: 250_000, dirs: 169_319, bytes: 142_082_048,
            builtAt: new DateTime(2026, 12, 13, 8, 50, 29),
            droppedDocs: 0, replayedBack: 0, healCount: 0,
            phase: QbarIndex.QbarPhase.Ready, problem: "", writeFault: "");
        Check("建索引时间：摘要行给的是真实日期 → 「建索引于 yyyy-MM-dd HH:mm:ss」逐字不变",
            known.Contains("建索引于 2026-12-13 08:50:29"), known);
        Check("建索引时间：摘要行给的是真实日期 → 不许改写成「未知」",
            known.IndexOf("未知", StringComparison.Ordinal) < 0, known);

        /* ── ⑤ LoadStats 的 builtAt 参数真的会被采用 ──
         * `LoadStats` 是 private 且会置就绪 / 刷计数器 / 改相位，自检不该为了看一个 ticks
         * 去动全局状态；它记"建索引于"用的就是 `BuiltAtTicksOr`，所以在这一层钉：
         * 传了日期 → 用的就是这个日期的 ticks；不传 → 用"现在"。 */
        CheckEqual("建索引时间：传了时刻 → 记账用的就是它的 ticks（参数不会被吞掉）",
            QbarIndex.BuiltAtTicksOr(finished), finished.Ticks);

        long before = DateTime.Now.Ticks;
        long fallback = QbarIndex.BuiltAtTicksOr(default);
        long after = DateTime.Now.Ticks;
        Check("建索引时间：不传时刻（这一轮刚建完）→ 用的是现在",
            fallback >= before && fallback <= after,
            "fallback=" + fallback + " · [" + before + ", " + after + "]");
    }
}
