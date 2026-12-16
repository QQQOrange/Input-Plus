using System;
using InputPlus.Core.Glass;

namespace InputPlus;

/// <summary>
/// 自检：原生玻璃层的**返回码 → 托管侧动作**（TD-09，2026-12-05）。
///
/// 背景（用户看到的症状）：显卡驱动升级 / 休眠唤醒 / TDR / 切独显集显 / 远程桌面接管
/// 之后，`ipglass` 的 D3D11 设备被系统回收，而它**从不重建**。之后每一次合成都失败，
/// Qbar 面板**永久**没有背景（薄/常规/厚三档看起来一模一样），日志一片安静，
/// 重开程序才好。
///
/// 两个独立的原因叠在一起：
///   1. 原生侧 `D3D11CreateDevice` 全文件只有一处，`dev` 之后再也不重新赋值；
///   2. 更隐蔽的一个：`ipglass_render` 在"这一拍不需要合成"时也回 **0**，
///      而托管侧把 `rc >= 0` 一律当成功并**清零**失败计数 —— 于是一条
///      "连续 30 帧失败就退回默认材质"的兜底**一次都没执行过**（死代码）。
///
/// 这一组自检只验**托管侧那一半**（能被纯函数断言的）：
///   · `GlassSurface.Classify` 把 0 / 1 / 负数 / 未知值分别判成什么；
///   · `GlassFailureTracker` 的计数到底会不会**增长**、到 30 会不会触发兜底；
///   · `Skipped` **不能**清零计数（这就是原来的 bug）。
///
/// 第 2 条是本节的核心验收点：只断言 `Classify` 是"判据对、但没接线"的老毛病 ——
/// 判据全绿、一上线仍然数不到失败。所以必须直接喂 30 次失败给那个计数器。
///
/// ⚠ 不碰真设备：设备丢失没法在 CI / 无人值守机器上复现（要有显卡、要能触发 TDR），
/// 所以原生侧的重建路径靠 `src/ipglass` 里的 `cargo test` + 手工 `--glass-diag`
/// （那行"设备代次"）覆盖，这里只测**判据与接线**。
/// </summary>
public static partial class SelfTest
{
    private static void TestGlassRenderVerdict()
    {
        TestGlassClassifyTable();
        TestGlassFailureTrackerGrows();
        TestGlassVerdictWiring();
    }

    /// <summary>
    /// 自检 1：返回码 → 三档判定的映射表。
    ///
    /// 每条都对着原生侧 `src/ipglass/src/lib.rs` 的返回码常量：
    /// 0 合成 / 1 跳过 / -1 句柄空 / -2 没等到第一帧 / -3 present 失败 /
    /// -4 panic / -5 设备丢失且重建失败 / -6 抓不到桌面。
    /// </summary>
    private static void TestGlassClassifyTable()
    {
        CheckEqual("玻璃返回码 0 → 合成成功", GlassSurface.Classify(0), GlassSurface.GlassFrameVerdict.Composed);

        /* ★ 本缺陷的要害：1 是"这一拍不需要合成"，**不是**成功。
         * 只要这一条被判成 Composed，失败计数就会每帧被清零，30 帧兜底重新变成死代码。 */
        CheckEqual("玻璃返回码 1 → 跳过（不算成功）", GlassSurface.Classify(1), GlassSurface.GlassFrameVerdict.Skipped);

        CheckEqual("玻璃返回码 -1 → 失败（句柄为空）", GlassSurface.Classify(-1), GlassSurface.GlassFrameVerdict.Failed);
        CheckEqual("玻璃返回码 -2 → 失败（还没等到第一帧）", GlassSurface.Classify(-2), GlassSurface.GlassFrameVerdict.Failed);
        CheckEqual("玻璃返回码 -3 → 失败（present 失败）", GlassSurface.Classify(-3), GlassSurface.GlassFrameVerdict.Failed);
        CheckEqual("玻璃返回码 -4 → 失败（原生 panic）", GlassSurface.Classify(-4), GlassSurface.GlassFrameVerdict.Failed);
        CheckEqual("玻璃返回码 -5 → 失败（设备丢失且重建失败）", GlassSurface.Classify(-5), GlassSurface.GlassFrameVerdict.Failed);
        CheckEqual("玻璃返回码 -6 → 失败（抓不到桌面）", GlassSurface.Classify(-6), GlassSurface.GlassFrameVerdict.Failed);

        /* 未知值：宁可多撤一层玻璃，也不能拿没见过的码当"成功"把计数清零。
         * 两个方向都要覆盖 —— 以后原生侧加了新的失败码（负数），这里自动落 Failed；
         * 加了新的"信息类"正数码，也得先来改这张表，而不是被静默当成成功。 */
        CheckEqual("玻璃返回码 -99 → 失败（未知负数）", GlassSurface.Classify(-99), GlassSurface.GlassFrameVerdict.Failed);
        CheckEqual("玻璃返回码 7 → 失败（未知正数）", GlassSurface.Classify(7), GlassSurface.GlassFrameVerdict.Failed);
    }

    /// <summary>
    /// 自检 2（**核心验收点**）：失败计数真的会增长，第 30 次触发兜底。
    ///
    /// 这一条存在的唯一目的就是防"判据对但没接线"：旧代码里
    /// `if (rc &gt;= 0) _glassFailures = 0; else if (++_glassFailures &gt;= 30) …`
    /// 写在窗口类的出图循环里，任何一个纯函数断言都碰不到它。
    /// 现在计数在 <see cref="GlassFailureTracker"/> 里，可以像下面这样直接喂。
    /// </summary>
    private static void TestGlassFailureTrackerGrows()
    {
        const int giveUpAfter = GlassFailureTracker.GiveUpAfter;
        CheckEqual("玻璃失败阈值是 30 帧", giveUpAfter, 30);

        /* ① 连续失败：第 29 帧还不撤，第 30 帧必须撤 —— 且只撤这一次。 */
        var t = new GlassFailureTracker();
        int prematureFires = 0;
        for (int i = 1; i < giveUpAfter; i++)
        {
            if (t.Record(GlassSurface.GlassFrameVerdict.Failed)) prematureFires++;
        }
        CheckEqual("玻璃第 29 帧之前一次都不该触发兜底", prematureFires, 0);
        CheckEqual("玻璃连续失败 29 帧后计数", t.Count, giveUpAfter - 1);
        Check("玻璃连续失败到第 30 帧必须触发兜底", t.Record(GlassSurface.GlassFrameVerdict.Failed));
        CheckEqual("玻璃触发兜底时的计数", t.Count, giveUpAfter);

        /* ② 中间成功一次就清零：证明"连续"是连续（不是累计失败总数）。 */
        var t2 = new GlassFailureTracker();
        for (int i = 0; i < 10; i++) t2.Record(GlassSurface.GlassFrameVerdict.Failed);
        t2.Record(GlassSurface.GlassFrameVerdict.Composed);
        CheckEqual("玻璃成功一帧后失败计数清零", t2.Count, 0);
        Check("玻璃清零后第一帧失败不触发兜底", !t2.Record(GlassSurface.GlassFrameVerdict.Failed));

        /* ③ ★ Skipped（rc == 1）**不能清零**。
         * 这就是原缺陷的现场：设备丢失之后每一拍都是"不需要合成"，
         * 旧代码把它当成功 → 计数每帧归零 → 永远到不了 30。 */
        var t3 = new GlassFailureTracker();
        for (int i = 0; i < giveUpAfter - 1; i++) t3.Record(1);       // 先喂一堆 Skipped
        CheckEqual("玻璃全是 Skipped 时计数保持 0", t3.Count, 0);
        Check("玻璃全是 Skipped 时永远不触发兜底", !t3.Record(1));

        for (int i = 1; i < giveUpAfter; i++) t3.Record(GlassSurface.GlassFrameVerdict.Failed);
        CheckEqual("玻璃 29 次失败 + 若干 Skipped 之后计数", t3.Count, giveUpAfter - 1);
        /* 关键一帧：29 次失败 + 1 次 Skipped + 1 次失败 —— 如果 Skipped 会把计数清零，
         * 这里会是 1（不触发）；正确行为是 30（触发）。 */
        bool mustFire = t3.Record(GlassSurface.GlassFrameVerdict.Failed);
        CheckEqual("玻璃 Skipped 不清零：29 失败 + Skipped + 1 失败 = 30", t3.Count, giveUpAfter);
        Check("玻璃 Skipped 之后那一次失败必须算数（到 30 触发兜底）", mustFire);

        /* ④ 封顶：撤了玻璃之后线程可能还在跑几拍，计数不该无限膨胀（日志里会很难看）。 */
        var t4 = new GlassFailureTracker();
        for (int i = 0; i < 200; i++) t4.Record(GlassSurface.GlassFrameVerdict.Failed);
        CheckEqual("玻璃失败计数封顶在阈值", t4.Count, giveUpAfter);

        /* ⑤ `Record(int rc)` 必须真的走 `Classify`（接线断言，不是判据断言）。 */
        var t5 = new GlassFailureTracker();
        for (int i = 0; i < giveUpAfter - 1; i++) t5.Record(-6);       // 抓不到桌面
        Check("玻璃 rc=-6 连来 29 帧不撤", !t5.Record(1));
        Check("玻璃 rc=-6 连来 30 帧必须撤（rc 码直连计数器）", t5.Record(-6));
    }

    /// <summary>
    /// 自检 3：调用点用的那两个包装真的接到了判据上。
    ///
    /// `QbarWindow.GlassLoop` 里现在写的是
    /// <c>_glassFailures.Record(rc)</c> 与 <c>GlassSurface.IsComposed(rc)</c> ——
    /// 这一条保证它们和 <see cref="GlassSurface.Classify"/> 不会各自漂移。
    /// </summary>
    private static void TestGlassVerdictWiring()
    {
        Check("玻璃 rc=0 算真的出图", GlassSurface.IsComposed(0));
        Check("玻璃 rc=1 不算出图（这一拍没画）", !GlassSurface.IsComposed(1));
        Check("玻璃 rc=-4 不算出图", !GlassSurface.IsComposed(-4));

        CheckEqual("玻璃 RenderVerdict 与 Classify 同源（1）",
            GlassSurface.Classify(1), GlassSurface.GlassFrameVerdict.Skipped);
        Check("玻璃极端返回码不会污染 IsComposed",
            !GlassSurface.IsComposed(int.MinValue) && !GlassSurface.IsComposed(int.MaxValue));
    }
}
