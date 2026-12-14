using System;
using InputPlus.Core.Input;
using InputPlus.Core.Scroll;

namespace InputPlus;

/// <summary>
/// 自检：平滑滚动的两个「闸门问错了对象」（v1.9.43）。
///
/// ── A3：滚轮注入失败不该喂大全局注入熔断 ────────────────────────────
/// 平滑滚动一帧一条 <c>SendInput</c>（62 条/秒），失败时走的是和手势补发**同一段**
/// <c>Block()</c>。于是宿主卡一下就能让整套鼠标手势 fail-open 15 秒、反复几次到 5 分钟 ——
/// 而滚轮没有"吞了要补发"的语义，失败只是少滚一格。修法不是删熔断（删了就变成
/// "吞了注不进去 → 滚轮彻底不动"），而是降级成**只作用于滚轮**的 30 秒固定冷却。
/// 这里钉三件事：分叉真的分开了、键那条危险路径没被削弱、冷却窗能自然/人为到期。
///
/// ── A1：问"绑定占着没"时把轴向和方向混成了一个参数 ──────────────────
/// `held(x.Delta > 0 ? 1 : -1)` 里 <c>Horizontal</c> 从头到尾没参与，于是横向事件
/// 拿着自己的符号去问**竖向**组合名，Caps+Alt+横拨 的绑定被平滑静默吞掉。
/// 这里用双参委托钉住"横向只问横向组合"。
///
/// ── 诚实边界 ────────────────────────────────────────────────────
/// <c>OnLockedDesktop</c> 那条锁屏分支**自检覆盖不到**：<c>InputDesktop.IsAvailable</c>
/// 在自检进程里恒真（跑自检的人一定在输入桌面上）。这里不做假断言 —— 它保住的是
/// "日志文本/限频窗口一字未改"这条静态事实，另有既有断言
/// <c>熔断：解锁后第一次失败照常熔断</c> 继续盯着打击窗口不被这条 Info 挤掉。
/// </summary>
public static partial class SelfTest
{
    private static void TestScrollInjectBlock()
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

        /* ── A3 ④~⑦：判定梯子 ─────────────────────────────────────── */
        var open = new WheelInput { Delta = 120, Enabled = true };

        var wheelBlocked = WheelGate.EvaluateCheap(open with { WheelInjectBlocked = true });
        Check("滚轮判定：滚轮冷却中 → 放行（不平滑），分支就叫 WheelInjectBlocked",
            wheelBlocked.Kind == WheelVerdictKind.Pass && wheelBlocked.Branch == WheelBranch.WheelInjectBlocked,
            $"Kind={wheelBlocked.Kind} · Branch={wheelBlocked.Branch}");

        Check("滚轮计数：滚轮冷却与全局熔断同桶（都是\"注不进去所以放行\"）",
            WheelGate.BucketOf(WheelBranch.WheelInjectBlocked) == WheelCounter.Blocked,
            $"桶={WheelGate.BucketOf(WheelBranch.WheelInjectBlocked)}");

        var bothBlocked = WheelGate.EvaluateCheap(open with { InjectionBlocked = true, WheelInjectBlocked = true });
        Check("滚轮判定：全局熔断与滚轮冷却同时命中 → 报全局那条（顺序：全局在前）",
            bothBlocked.Branch == WheelBranch.InjectionBlocked,
            $"Branch={bothBlocked.Branch}");

        var beforeEcho = WheelGate.EvaluateCheap(open with { WheelInjectBlocked = true, NotchesLeft = 3 });
        Check("滚轮判定：滚轮冷却必须排在回声冷却之前（吞了不滚比不平滑严重）",
            beforeEcho.Branch == WheelBranch.WheelInjectBlocked,
            $"Branch={beforeEcho.Branch}");

        /* ── A1：横向事件只问横向组合 ─────────────────────────────── */
        var horizontalRight = new WheelInput { Delta = 120, Horizontal = true, Enabled = true };

        var horizontalBound = WheelGate.EvaluateCheap(horizontalRight with
        {
            BindingHeld = (direction, horizontal) => horizontal && direction > 0,
        });
        Check("横向绑定：横拨 + 横向组合绑着 → 不平滑（BindingHeld）",
            horizontalBound.Branch == WheelBranch.BindingHeld,
            "Branch=" + horizontalBound.Branch);

        /* 这条是 A1 的回归护栏：以前横向事件问的是 caps_lalt_wheelUp/Down，
         * "只有竖向绑着"也会被误判成占着 —— 横向绑定就是这么被静默吃掉的。 */
        var horizontalOnlyVerticalBound = WheelGate.EvaluateCheap(horizontalRight with
        {
            BindingHeld = (direction, horizontal) => !horizontal,
        });
        Check("横向绑定：横拨 + 只有竖向组合绑着 → 照常平滑（横向不再去问竖向）",
            horizontalOnlyVerticalBound.Kind == WheelVerdictKind.Continue
            && horizontalOnlyVerticalBound.Branch == WheelBranch.None,
            $"Kind={horizontalOnlyVerticalBound.Kind} · Branch={horizontalOnlyVerticalBound.Branch}");

        var verticalUp = new WheelInput { Delta = -120, Horizontal = false, Enabled = true };
        Check("竖向绑定：下滚 + 竖向组合绑着 → 不平滑（BindingHeld）",
            WheelGate.EvaluateCheap(verticalUp with
            {
                BindingHeld = (direction, horizontal) => !horizontal && direction < 0,
            }).Branch == WheelBranch.BindingHeld);
    }
}
