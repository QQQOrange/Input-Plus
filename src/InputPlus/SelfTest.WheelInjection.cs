using System;
using InputPlus.Core.Input;
using InputPlus.Core.Scroll;
using InputPlus.Wheelflow;

namespace InputPlus;

/// <summary>
/// 自检：平滑滚动的两个「闸门问错了对象」（v1.9.43）—— 在 W2 接线后仍然成立的部分。
///
/// ── A3：滚轮注入失败不该喂大全局注入熔断 ────────────────────────────
/// 平滑滚动一帧一条 <c>SendInput</c>，失败时以前走的是和手势补发**同一段**
/// <c>Block()</c>。于是宿主卡一下就能让整套鼠标手势 fail-open 15 秒、反复几次到 5 分钟 ——
/// 而滚轮没有"吞了要补发"的语义，失败只是少滚一格。修法不是删熔断（删了就变成
/// "吞了注不进去 → 滚轮彻底不动"），而是降级成**只作用于滚轮**的 30 秒固定冷却。
/// 这三条断言钉在 <see cref="InputSender"/> 上（本轮未改它）：分叉真的分开了、
/// 键那条危险路径没被削弱、冷却窗能人为到期。
///
/// ── A1：问"绑定占着没"时把轴向和方向混成了一个参数 ──────────────────
/// 旧 WheelGate 里 <c>held(x.Delta &gt; 0 ? 1 : -1)</c> 把 <c>Horizontal</c> 丢了，
/// 横向事件拿着自己的符号去问**竖向**组合名，Caps+Alt+横拨 的绑定被平滑静默吞掉。
/// W2 接线后判定梯子搬进引擎与 <see cref="ScrollPump"/>，这条断言改钉
/// <see cref="ScrollPump.BindingQuery"/>（纯 static 接缝，返回"要问哪个方向 / 哪个轴向"）：
/// 横拨只问横向组合；Shift+竖滚会被宿主转成横向并取反，所以它也按转换后的结果去问。
///
/// ── 诚实边界 ────────────────────────────────────────────────────
/// <c>OnLockedDesktop</c> 那条锁屏分支**自检覆盖不到**：<c>InputDesktop.IsAvailable</c>
/// 在自检进程里恒真（跑自检的人一定在输入桌面上）。这里不做假断言 —— 它保住的是
/// "日志文本/限频窗口一字未改"这条静态事实，另有既有断言
/// <c>熔断：解锁后第一次失败照常熔断</c> 继续盯着打击窗口不被这条 Info 挤掉。
/// </summary>
public static partial class SelfTest
{
    private static void TestWheelInjection()
    {
        Section("平滑滚动：注入失败不牵连手势");

        /* ── A3 ①：滚轮失败 → 只关滚轮，手势熔断必须**不动** ─────────────
         * 这是整条修复的核心断言。先 ClearInjectionBlocked 把打击档位/防抖时间戳
         * 一起清干净：Block 有 1.5 秒防抖，上一组用例刚记过打击的话这里会被吃掉，
         * 断言就变成"看运气"。 */
        InputSender.ClearInjectionBlocked("自检复位（滚轮冷却用例）");
        InputSender.ExpireWheelBlockForTest();

        InputSender.NoteZeroLandingForTest("自检：滚轮一条都没落地", blockOnFail: false);
        Check("滚轮注入失败：只关滚轮冷却、不许点亮手势熔断",
            !InputSender.InjectionBlocked && InputSender.WheelInjectionBlocked,
            $"InjectionBlocked={InputSender.InjectionBlocked} · WheelInjectionBlocked={InputSender.WheelInjectionBlocked}");

        /* ── A3 ②：键/手势那条路**没被削弱** ──────────────────────────
         * 补发失败仍然要熔断 —— 手势依赖"吞掉点击再补发"，这条不能跟着滚轮一起松。 */
        InputSender.NoteZeroLandingForTest("自检：补发一条都没落地", blockOnFail: true);
        Check("键补发失败：仍然照旧点亮手势熔断（滚轮的放宽不许外溢）",
            InputSender.InjectionBlocked,
            $"InjectionBlocked={InputSender.InjectionBlocked}");

        /* ── A3 ③：滚轮冷却能到期（固定窗，不进档） ─────────────────── */
        InputSender.ExpireWheelBlockForTest();
        Check("滚轮注入冷却：到期之后必须自己落回 false（否则平滑永久退化）",
            !InputSender.WheelInjectionBlocked,
            $"WheelInjectionBlocked={InputSender.WheelInjectionBlocked}");

        /* 复位：不给后面的用例留状态。 */
        InputSender.ClearInjectionBlocked("自检复位（滚轮冷却用例结束）");
        InputSender.ExpireWheelBlockForTest();

        /* ── A1：绑定查询的（方向, 轴向）双参 ───────────────────────── */
        WheelTuning tuning = new WheelTuning
        {
            Enabled = true,
            Horizontal = true,
            HorizontalShift = true,
        };

        (int Direction, bool Horizontal) straight = ScrollPump.BindingQuery(120, false, false, tuning);
        Check("绑定查询：竖向上滚、无 Shift → 问竖向组合 +1",
            straight.Direction == 1 && !straight.Horizontal,
            $"dir={straight.Direction} horizontal={straight.Horizontal}");

        (int Direction, bool Horizontal) down = ScrollPump.BindingQuery(-120, false, false, tuning);
        Check("绑定查询：竖向下滚 → 问竖向组合 -1",
            down.Direction == -1 && !down.Horizontal,
            $"dir={down.Direction} horizontal={down.Horizontal}");

        /* 这条是 A1 的回归护栏：横拨只问横向组合（caps_lalt_wheelLeft/Right），
         * 不能拿竖向组合去问 —— 否则"只有竖向绑着"会把横向事件误吞。 */
        (int Direction, bool Horizontal) hwheel = ScrollPump.BindingQuery(120, true, false, tuning);
        Check("绑定查询：横拨（HWHEEL）→ 只问横向组合，方向 +1",
            hwheel.Direction == 1 && hwheel.Horizontal,
            $"dir={hwheel.Direction} horizontal={hwheel.Horizontal}");

        (int Direction, bool Horizontal) hwheelLeft = ScrollPump.BindingQuery(-120, true, false, tuning);
        Check("绑定查询：横拨向左 → 问横向组合 -1",
            hwheelLeft.Direction == -1 && hwheelLeft.Horizontal,
            $"dir={hwheelLeft.Direction} horizontal={hwheelLeft.Horizontal}");

        /* Shift + 竖滚在宿主 #10 被转成横向且方向取反（上滚 = 往左），
         * 所以它必须按"转换后"的结果去问，否则会被一个它根本不会走的竖向组合误吞。 */
        (int Direction, bool Horizontal) shifted = ScrollPump.BindingQuery(120, false, true, tuning);
        Check("绑定查询：Shift + 竖向上滚 → 转横向并取反（-1, 横向）",
            shifted.Direction == -1 && shifted.Horizontal,
            $"dir={shifted.Direction} horizontal={shifted.Horizontal}");

        (int Direction, bool Horizontal) shiftOff = ScrollPump.BindingQuery(
            120, false, true, tuning with { HorizontalShift = false });
        Check("绑定查询：Shift 转横向关着 → 仍按竖向问（+1, 竖向）",
            shiftOff.Direction == 1 && !shiftOff.Horizontal,
            $"dir={shiftOff.Direction} horizontal={shiftOff.Horizontal}");

        (int Direction, bool Horizontal) horizontalOff = ScrollPump.BindingQuery(
            120, false, true, tuning with { Horizontal = false });
        Check("绑定查询：横向关着 → 不转横向（+1, 竖向）",
            horizontalOff.Direction == 1 && !horizontalOff.Horizontal,
            $"dir={horizontalOff.Direction} horizontal={horizontalOff.Horizontal}");
    }
}
