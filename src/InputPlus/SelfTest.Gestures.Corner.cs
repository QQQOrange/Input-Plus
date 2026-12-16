using System;
using InputPlus.Core.Gestures;
using InputPlus.UI;

namespace InputPlus;

/// <summary>
/// 自检：v1.7.123 补上的三处旧版实现细节 ——
/// <list type="number">
/// <item>「落下时借用刚落脚的角」（100ms 窗口）；</item>
/// <item>「沿边再走一步」（20px + 的 250ms）；</item>
/// <item>「立即执行后轨迹等抬起才清」（是旧版实现唯一清轨迹的地方）。</item>
/// </list>
///
/// 前两条是纯判据，直接喂值；第三条必须**真的**走一遍覆盖层 ——
/// `keepTrail` 传错一个布尔，屏幕上就是"线比名字先没"，光看代码看不出来。
/// </summary>
public static partial class SelfTest
{
    private static void TestGestureCornerBorrow()
    {
        Section("角落：落下时借用 / 沿边再走一步");

        /* ── 1. 三个数字必须和旧版实现一致 ───────────────────────────────────
         * 100 是 的 `TimeSpan.FromMilliseconds(100.0)`；
         * 20 是 的 20；
         * 250 是 的 `TimeSpan.FromMilliseconds(250.0)`。*/
        CheckEqual("角落：借用窗口 100ms",
            GestureService.BorrowCornerMs, 100);
        CheckEqual("角落：沿边一步 20px",
            GestureService.EdgeStepPx, 20.0);
        CheckEqual("角落：一步的时限 250ms",
            GestureService.EdgeStepWindowMs, 250);

        /* ── 2. 借用判据（BorrowedCornerVerdict）───────────────────────── */
        const int LeftTopMask = 9;      // 上 1 | 左 8
        const int RightBottomMask = 6;  // 下 4 | 右 2

        CheckEqual("角落：指针就在角上时不借（以位置为准）",
            GestureService.BorrowedCornerVerdict(1, LeftTopMask, 1000, 1050), 0);
        CheckEqual("角落：离开后 100ms 整仍然借（旧版实现判据是 >100 才算过期）",
            GestureService.BorrowedCornerVerdict(0, LeftTopMask, 1000, 1100), 1);
        CheckEqual("角落：离开后 101ms 不借",
            GestureService.BorrowedCornerVerdict(0, LeftTopMask, 1000, 1101), 0);
        CheckEqual("角落：下一个采样点就是按下（0ms）也借",
            GestureService.BorrowedCornerVerdict(0, RightBottomMask, 1000, 1000), 4);
        CheckEqual("角落：从没离开过任何角 → 不借",
            GestureService.BorrowedCornerVerdict(0, 0, 0, 5000), 0);
        CheckEqual("角落：记住的角掩码为 0 → 不借",
            GestureService.BorrowedCornerVerdict(0, 0, 4000, 4010), 0);
        /* 四个角都要能翻译回 1~4（掩码↔编号是两套写法，最容易错的就是这个换算）。 */
        CheckEqual("角落：左上掩码 9 → 角 1", GestureService.BorrowedCornerVerdict(0, 9, 1000, 1010), 1);
        CheckEqual("角落：右上掩码 3 → 角 2", GestureService.BorrowedCornerVerdict(0, 3, 1000, 1010), 2);
        CheckEqual("角落：左下掩码 12 → 角 3", GestureService.BorrowedCornerVerdict(0, 12, 1000, 1010), 3);
        CheckEqual("角落：右下掩码 6 → 角 4", GestureService.BorrowedCornerVerdict(0, 6, 1000, 1010), 4);

        /* ── 3. 一步的时限（EdgeStepSlowVerdict）───────────────────────── */
        Check("沿边：第一次（还没记过时刻）不算慢", !GestureService.EdgeStepSlowVerdict(0, 99999));
        Check("沿边：250ms 整还是同一段（旧版实现是 > 250）",
            !GestureService.EdgeStepSlowVerdict(1000, 1250));
        Check("沿边：251ms 就算「太慢了」（识别路径要退回角步）",
            GestureService.EdgeStepSlowVerdict(1000, 1251));
        Check("沿边：连着走的 30ms 当然是同一段",
            !GestureService.EdgeStepSlowVerdict(1000, 1030));

        TestTrailUntilUp();
    }

    /// <summary>
    /// 「立即执行后轨迹等抬起」—— 拿真覆盖层走一遍。
    ///
    /// 旧版实现（抬起）是**唯一**清轨迹的地方；识别到意图时
    /// （`:497-527`）只结算名称框。所以：
    ///   · `ShowLabel(keepTrail:true)` 之后，轨迹几何必须还在；
    ///   · `ShowLabel(keepTrail:false)` 之后必须没有。
    /// 这两条一起钉住 `SettleOverlay` 里 `keepTrail = immediate` 那一行 ——
    /// 谁把它改回常量 false，屏幕上就是 v1.7.122 之前的"线比名字先没"。
    /// </summary>
    private static void TestTrailUntilUp()
    {
        var opts = new GestureOptions();
        InputPlus.UI.Windows.GestureOverlayWindow? overlay = null;
        try
        {
            overlay = new InputPlus.UI.Windows.GestureOverlayWindow();
            overlay.Begin(opts);

            /* 画一条够长的线：AddPoint 的采样门槛是 20px，点间距给 100px 稳妥。 */
            overlay.AddPoint(200, 200);
            overlay.AddPoint(300, 200);
            overlay.AddPoint(400, 260);
            var trail = overlay.FindName("Trail") as System.Windows.Shapes.Path;
            Check("轨迹：画完三个点之后有几何（测试前提）", trail?.Data != null);

            /* ① keepTrail:true —— 识别到就执行（旧版实现只收名称框） */
            overlay.ShowLabel("上", 200, 200, keepTrail: true, executed: true);
            Check("立即执行：名称框出现时轨迹**还在**",
                trail?.Data != null);
            Check("立即执行：名称框可见（IsLabelVisible 供抬起收尾判断）",
                overlay.IsLabelVisible);

            /* ② 抬起那一拍清轨迹（旧版实现） */
            overlay.ClearTrail();
            Check("抬起：ClearTrail 之后轨迹没了", trail?.Data == null);
            Check("抬起：只清轨迹，名称框还在（淡出没被截断）", overlay.IsLabelVisible);

            /* ③ keepTrail:false —— 松手才执行那条路，本来就在抬起这一拍 */
            overlay.AddPoint(200, 200);
            overlay.AddPoint(300, 200);
            overlay.ShowLabel("下", 200, 200, keepTrail: false, executed: true);
            Check("松手执行：keepTrail:false 仍然同帧清轨迹（Finish 那条路不变）",
                trail?.Data == null);

            /* ④ 名称框收掉之后 IsLabelVisible 必须转 false，否则抬起永远收不了窗 */
            overlay.HideLabelOnly();
            Check("名称框收起后 IsLabelVisible = false", !overlay.IsLabelVisible);
        }
        catch (Exception ex)
        {
            Check("轨迹等抬起：能构造覆盖层并走一遍 ShowLabel", false,
                ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            try { overlay?.Close(); } catch { }
        }
    }
}
