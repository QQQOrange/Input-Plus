using System;
using System.Reflection;
using InputPlus.UI;

namespace InputPlus;

/// <summary>
/// 自检：「跟踪中，这一笔不许自己消失」。
///
/// 规则（v1.7.112 之后的最终形态）只有两条：
///   ① 覆盖层在**跟踪中**不许被排期收起 —— 靠 `HideOverlay` / `OnOverlayGuard`
///      里的 `IsTracking` 闸；
///   ② 唯一的例外：停手满 8 秒（多半是抬手丢了）由看门狗收掉，而且必须
///      「变灰 + 提示 → 停一下 → 才收」，不能同帧硬清。
///
/// ⚠ v1.7.112 删掉了原来的第 ②③ 条 ——「立即执行之后手指还按着也不许收」
/// （v1.7.11 加，v1.7.101 又给它补了 8 秒超时提示）。上游 <c>A/T.cs:497-527</c>
/// 是**识别到就结算画面、不等松手**，用户 2026-12-08 明确要求与上游一致。
/// 配套的 `_immediateHoldVk` / `CompleteImmediateHold` / `ExpireImmediateHold` /
/// `ImmediateHoldExpired` 已整体删除，这里的用例只保留还成立的部分。
/// 抬起照旧要吞（`_swallowUpVk`）—— 那是"配对 MouseUp"的问题，跟画面留多久无关。
///
/// ── v1.7.101：用户第四次报"按键没松，轨迹提前消失" ─────────────────────
///
/// 现场（<c>%TEMP%\inputplus-gesture.log</c>，一次性抓到 15 次同款）：
/// <code>
///   20:50:49.602  ClearTrail caller=Begin
///   20:50:50.433  ResetActive tracking=True activeSince=49635734 lastMove=49636218 points=286
///   20:50:50.434  hide delay=0 tracking=False epoch=51 immediateHold=0
/// </code>
/// 从 `Begin` 到 `ResetActive` 恒为 830~1040ms，与笔画长短无关 —— 那个 800ms
/// 就是已经删掉的 `HealStuckButton`：它拿 `GetAsyncKeyState` 判"键还按着吗"，
/// 而这一笔的**按下正是被我们吞掉的**，查询永远返回 0，于是每一笔都在第 800ms
/// 被判成"抬手丢了"硬收。同一段还顺手清掉 `_swallowUpVk`
/// （把"立即执行等松手"拆了）并补发一次点击（按住不放反而凭空点一下）。
/// </summary>
public static partial class SelfTest
{
    private static void TestGestureHold()
    {
        CheckEqual("手势：按住上限就是 8 秒", GestureService.GestureHoldLimitMs, 8000);

        long t0 = 1_000_000;
        CheckEqual("手势：刚画完一个点不算超时", GestureService.StrokeExpired(t0, t0), false);
        CheckEqual("手势：差 1ms 到 8 秒仍不算超时",
            GestureService.StrokeExpired(t0 + 7999, t0), false);
        CheckEqual("手势：正好 8 秒仍不算超时（要「超过」）",
            GestureService.StrokeExpired(t0 + 8000, t0), false);
        CheckEqual("手势：停手超过 8 秒才算超时",
            GestureService.StrokeExpired(t0 + 8001, t0), true);

        /* 口径是"最后一个轨迹点之后"（v1.7.14），不是"按下之后"：
         * 画 1 分钟、每个点都在刷新计时 → 永远不超时。以前从按下算，
         * 画 2 秒再按住想 6 秒就被收掉 —— 用户报的"手还按着线自己没了"。 */
        CheckEqual("手势：一直有新的点就一直不超时（画一分钟也没事）",
            GestureService.StrokeExpired(t0 + 60_000, t0 + 59_900), false);
        CheckEqual("手势：点停住之后才开始计 8 秒",
            GestureService.StrokeExpired(t0 + 60_000, t0 + 51_999), true);

        TestGestureHoldExpiryUx();
        TestGestureStuckHealGone();
    }

    /// <summary>超时那一屏的观感：变灰 + 「手势超时」→ 停一下 → 才收。</summary>
    private static void TestGestureHoldExpiryUx()
    {
        /* 「变灰 + 提示」要真的停留：0 就是同帧硬清（WPF 只提交最终状态），
         * 用户看到的还是"凭空消失"。上限 1 秒，免得一条作废的轨迹赖在屏上。 */
        int linger = GestureService.HoldTimeoutLingerMs;
        Check("超时提示停留够看清（400~1000ms）", linger is >= 400 and <= 1000, linger + "ms");
        Check("超时提示比「未识别」停得久（它更罕见，也更需要读懂）",
            linger > GestureService.UnrecognizedFlashMs,
            $"{linger}ms vs 未识别 {GestureService.UnrecognizedFlashMs}ms");

        /* 这条收尾必须存在，而且必须分成「收状态」和「变灰+提示」两步：
         * 只有把 ResetActive 的 hideOverlay 关掉，灰色那一帧才画得出来。 */
        var expire = typeof(GestureService).GetMethod("ExpireStrokeOnHold",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Check("手势服务：8 秒收尾统一走 ExpireStrokeOnHold", expire != null);
        Check("手势服务：「变灰 + 提示」入口存在", typeof(GestureService).GetMethod("ShowHoldTimeout",
            BindingFlags.Instance | BindingFlags.NonPublic) != null);

        /* v1.7.112：这里原来还有一条「「立即执行」也有同一套超时收尾」
         * （断言 ExpireImmediateHold 存在）—— 那套机制已整体删除，断言跟着删。
         * 留着它会逼着以后的人把死方法加回来。 */

        var reset = typeof(GestureService).GetMethod("ResetActive",
            BindingFlags.Instance | BindingFlags.NonPublic);
        var pars = reset?.GetParameters() ?? Array.Empty<ParameterInfo>();
        Check("手势服务：ResetActive 能只收状态、不擦屏（hideOverlay 参数）",
            pars.Length == 1 && pars[0].ParameterType == typeof(bool) && pars[0].Name == "hideOverlay"
            && pars[0].HasDefaultValue && (bool)pars[0].DefaultValue!,
            pars.Length == 0 ? "没有参数" : string.Join(", ", Array.ConvertAll(pars, p => p.Name)));

        /* 覆盖层要用同一支「未识别」笔写「手势超时」：颜色语义一致（这一笔作废了），
         * 只是文案不同。真建一个窗口验一遍：字对了，轨迹也必须是灰的。 */
        try
        {
            var overlay = new InputPlus.UI.Windows.GestureOverlayWindow();
            overlay.ShowUnrecognized(120, 240, "手势超时");
            CheckEqual("超时：名称框写「手势超时」", overlay.LabelTextForTest, "手势超时");
            var color = overlay.TrailColorForTest;
            Check("超时：轨迹同样是灰的（R=G=B）",
                color.R == color.G && color.G == color.B, color.ToString());
            try { overlay.Close(); } catch { }
        }
        catch (Exception ex)
        {
            Check("超时：覆盖层能画出「手势超时」", false, ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>
    /// 那个 800ms 的 `GetAsyncKeyState` 自愈不许回来 —— 它是"手还按着、线自己没了"的根因。
    ///
    /// 判据本身不成立：起手那一下的按下被 `OnButton` 吞掉，系统队列里没有这次按下，
    /// `GetAsyncKeyState` 对这一整笔永远说"没按下"。只要它回来，每笔手势都会在第 800ms
    /// 被硬收（<c>%TEMP%\inputplus-gesture.log</c> 里 15 次现场，见文件头）。
    /// </summary>
    private static void TestGestureStuckHealGone()
    {
        const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Static
            | BindingFlags.Public;
        Check("手势：不再有 GetAsyncKeyState 那种「键卡住」自愈（它每笔都在第 800ms 误收）",
            typeof(GestureService).GetMethod("HealStuckButton", Any) == null);
        Check("手势：也不留那个 800ms 计时字段",
            typeof(GestureService).GetField("_stuckSince", Any) == null);
    }
}
