using System;
using System.Reflection;
using InputPlus.UI;

namespace InputPlus;

/// <summary>
/// 自检：「没松手之前，这一笔不许自己消失」（v1.7.11）。
///
/// 这条规则有三半：
///   ① 覆盖层在**跟踪中**不许被排期收起 —— 靠 `HideOverlay`/`OnOverlayGuard` 里的
///      `IsTracking` 与 `_immediateHoldVk` 两道闸；
///   ② 「立即执行」之后手指还按着时，画面留到松手才按 FadeOutExecuted 收；
///   ③ 唯一的例外：按住超过 8 秒（多半是抬手丢了）由看门狗收掉。
///
/// 前两条要真窗口才能验，这里钉的是**规则本身**（③ 的口径 + 常量），
/// 免得以后有人把 8 秒改成"多久没动"那种各算各的写法。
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
/// 被判成"抬手丢了"硬收。同一段还顺手清掉 `_swallowUpVk`（把"立即执行等松手"拆了）
/// 并补发一次点击（按住不放反而凭空点一下）。
///
/// 现在这段自检钉四件事：
///   · 那个 `GetAsyncKeyState` 自愈不许回来；
///   · 8 秒到点必须是「变灰 + 提示 → 停一下 → 才收」，不是同帧硬清；
///   · `ResetActive` 得留一条"只收状态、不擦屏"的路给上面那条用；
///   · 「立即执行」那一支与普通笔画共用同一套时序。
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

    /// <summary>「立即执行」那一支的 8 秒判据（v1.7.101 抽成纯函数）。</summary>
    private static void TestGestureHoldExpiryUx()
    {
        long t0 = 2_000_000;
        CheckEqual("立即执行：刚执行完不算超时",
            GestureService.ImmediateHoldExpired(t0, t0), false);
        CheckEqual("立即执行：正好 8 秒仍不算超时",
            GestureService.ImmediateHoldExpired(t0 + 8000, t0), false);
        CheckEqual("立即执行：超过 8 秒算超时",
            GestureService.ImmediateHoldExpired(t0 + 8001, t0), true);
        /* ★ 两个字段可能被单独清掉（HideOverlay(0)/BeginStrokeVisual），
         * 留下「有 vk、没有时间戳」的一拍。这一刻绝不能判超时 ——
         * 否则看门狗 100ms 内就把刚执行完的那一屏收掉。 */
        CheckEqual("立即执行：时间戳是 0（残留的半拍）不判超时",
            GestureService.ImmediateHoldExpired(t0, 0), false);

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
        Check("手势服务：「立即执行」也有同一套超时收尾",
            typeof(GestureService).GetMethod("ExpireImmediateHold",
                BindingFlags.Instance | BindingFlags.NonPublic) != null);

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
