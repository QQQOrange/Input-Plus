using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using InputPlus.Core.Settings;

namespace InputPlus;

/// <summary>
/// 自检：手势名称框（上游 `GestureLabelView.xaml`）的外观 —— 圆角 16 / 投影 8-0.5-(-90) /
/// 字上不带阴影 / 没有 MinWidth-MinHeight。
///
/// **为什么值得单开一条**：v1.7.112 对齐过一轮（圆角 12→16、投影 16/0.45→8/0.5、
/// 去掉文字阴影），但那份对齐此前**只写在文档里**（`docs/GESTURE-WG2-PARITY.md`
/// 第四节「标签外观」那一行的 ✅），没有任何东西拦得住下一次"顺手把它统一成全站卡片规格"。
///
/// 圆角尤其容易改错：**真正生效的是 code-behind 的 `ApplyLabelLook`**，它会给
/// `Border.CornerRadius` 赋值、覆盖 XAML —— 只改 XAML 看不出来（v1.7.112 上一版就踩在这里）。
/// 所以这里既断言 XAML 里的那一份，也断言 `ApplyLabelLook` 覆盖之后的那一份。
/// </summary>
public static partial class SelfTest
{
    private static void TestGestureLabelLook()
    {
        Section("名称框外观（照 WGestures 2 的 GestureLabelView.xaml）");

        /* ── 1. 圆角 16，而且必须由 code-behind 写下去 ─────────────────────────
         * 先故意给一个错的值（12），再让 ApplyLabelLook 覆盖 —— 如果哪天有人
         * "顺手"把圆角改成 ThemeMetrics.RadiusCard(12)，这条就红。 */
        CheckEqual("名称框：圆角常量 16（上游 CornerRadius=\"16\"）",
            InputPlus.UI.Windows.GestureOverlayWindow.LabelCornerRadius, 16.0);

        var box = new Border { CornerRadius = new CornerRadius(12) };
        InputPlus.UI.Windows.GestureOverlayWindow.ApplyLabelLook(
            box, new GestureLabelStyle(), executed: false);
        CheckEqual("名称框：ApplyLabelLook 覆盖 XAML 的圆角（只改 XAML 没用）",
            box.CornerRadius.TopLeft, 16.0);

        /* ── 2. 投影：8 / 0.5 / Direction -90 / ShadowDepth 0 ──────────────
         * 上游：`DropShadowEffect Opacity="0.5" Direction="-90" ShadowDepth="0" BlurRadius="8"`。
         * 这四个数以前在两处各写了一份（运行期 8/0.5、预览 XAML 16/0.45），
         * 改一处另一处就漏 —— 现在只有 ApplyLabelLook 一份，这里钉死的就是它。 */
        var shadow = box.Effect as DropShadowEffect;
        Check("名称框：边框挂了投影", shadow != null, box.Effect?.GetType().Name);
        if (shadow != null)
        {
            CheckEqual("名称框：投影模糊半径 8（上游 BlurRadius=\"8\"）", shadow.BlurRadius, 8.0);
            CheckEqual("名称框：投影不透明度 0.5（上游 Opacity=\"0.5\"）", shadow.Opacity, 0.5);
            CheckEqual("名称框：投影朝正上方（上游 Direction=\"-90\"）", shadow.Direction, -90.0);
            CheckEqual("名称框：投影不偏移（上游 ShadowDepth=\"0\"）", shadow.ShadowDepth, 0.0);
        }

        /* ── 3. 「已执行」那一档只换颜色，几何必须一模一样 ─────────────────
         * 这是"设置页预览和真弹出来的框同源"的判据：两档若各写一份外观，
         * 迟早对不上（投影就漏改过一次，前车之鉴）。 */
        var executedBox = new Border();
        InputPlus.UI.Windows.GestureOverlayWindow.ApplyLabelLook(
            executedBox, new GestureLabelStyle(), executed: true);
        CheckEqual("名称框：已执行那一档圆角同样 16",
            executedBox.CornerRadius.TopLeft, 16.0);
        var executedShadow = executedBox.Effect as DropShadowEffect;
        Check("名称框：已执行那一档投影同样 8 / 0.5 / -90",
            executedShadow != null
            && Math.Abs(executedShadow.BlurRadius - 8) < 0.001
            && Math.Abs(executedShadow.Opacity - 0.5) < 0.001
            && Math.Abs(executedShadow.Direction + 90) < 0.001,
            executedShadow == null
                ? "没有投影"
                : $"{executedShadow.BlurRadius} / {executedShadow.Opacity} / {executedShadow.Direction}");

        /* ── 4. XAML 里那一份（设计器里看到的样子）与「框的大小只由内容决定」 ──
         * MinWidth/MinHeight 以前钉过 120×52，短名字（「上」「右」）的框会凭空宽一圈。
         * 上游没有这两个值，这里断言的是"别再把它加回来"。 */
        try
        {
            var overlay = new InputPlus.UI.Windows.GestureOverlayWindow();
            try
            {
                var label = overlay.FindName("LabelBox") as Border;
                var text = overlay.FindName("LabelText") as TextBlock;
                Check("名称框：XAML 里有 LabelBox / LabelText", label != null && text != null);
                if (label != null && text != null)
                {
                    CheckEqual("名称框：内边距 24,14,24,16（上游 Padding）",
                        label.Padding, new Thickness(24, 14, 24, 16));
                    CheckEqual("名称框：描边 2px（上游 BorderThickness=\"2\"）",
                        label.BorderThickness, new Thickness(2));
                    CheckEqual("名称框：XAML 的圆角也是 16（与常量同值，设计器里才不会骗人）",
                        label.CornerRadius.TopLeft, 16.0);
                    CheckEqual("名称框：没有 MinWidth（上游也没有，框只由内容撑开）",
                        label.MinWidth, 0.0);
                    CheckEqual("名称框：没有 MinHeight（同上）", label.MinHeight, 0.0);

                    var bg = label.Background as SolidColorBrush;
                    CheckEqual("名称框：XAML 底色 #55000000（上游 Background）",
                        bg?.Color ?? default, Color.FromArgb(0x55, 0, 0, 0));
                    var edge = label.BorderBrush as SolidColorBrush;
                    CheckEqual("名称框：XAML 描边是白的", edge?.Color ?? default, Colors.White);

                    CheckEqual("名称框：字号 24（上游 FontSize）", text.FontSize, 24.0);
                    CheckEqual("名称框：字是纯白", (text.Foreground as SolidColorBrush)?.Color ?? default,
                        Colors.White);
                    CheckEqual("名称框：超长名字用省略号（上游 TextTrimming）",
                        text.TextTrimming, TextTrimming.CharacterEllipsis);
                    CheckEqual("名称框：字在框里水平居中",
                        text.HorizontalAlignment, HorizontalAlignment.Center);
                    CheckEqual("名称框：字在框里垂直居中",
                        text.VerticalAlignment, VerticalAlignment.Center);

                    /* ★ 字上不许有 Effect：上游只给**边框**挂投影，字是干净的白。
                     * 这里以前挂过一圈 BlurRadius=8 / Opacity=0.55 的黑晕，24 号字看着发糊。 */
                    Check("名称框：XAML 里字上没有 Effect（上游只给边框挂投影）",
                        text.Effect == null, text.Effect?.GetType().Name);

                    /* ── 5. 走一遍真实 ShowLabel：运行时那一颗同样不许长阴影 ──
                     * XAML 干净不代表运行时干净 —— ApplyLabelStyle 里是可以再挂一个的。 */
                    try
                    {
                        overlay.ShowLabel("上", 200, 200);
                        Check("名称框：运行时字上也没有 Effect（ApplyLabelStyle 没偷偷加回来）",
                            text.Effect == null, text.Effect?.GetType().Name);
                        /* ★ v1.9.13：这里原来断言"纯白"，现在改成断言"等于 LabelTextBrush()" ——
                         * 夜间字色是压暗后的白，写死 White 会让这条在暗色机器上红，
                         * 而真正要守的契约是"运行时字色与那一份唯一实现一致"。 */
                        CheckEqual("名称框：运行时字色 = LabelTextBrush()（日间纯白 / 夜间压暗）",
                            (text.Foreground as SolidColorBrush)?.Color ?? default,
                            (InputPlus.UI.Windows.GestureOverlayWindow.LabelTextBrush() as SolidColorBrush)?.Color ?? default);
                        CheckEqual("名称框：运行时圆角仍是 16（ApplyLabelLook 走的是同一份）",
                            label.CornerRadius.TopLeft, 16.0);
                    }
                    catch (Exception ex)
                    {
                        Check("名称框：能走一次真实 ShowLabel", false,
                            ex.GetType().Name + ": " + ex.Message);
                    }
                }
            }
            finally
            {
                try { overlay.Close(); } catch { }
            }
        }
        catch (Exception ex)
        {
            Check("名称框：能构造覆盖层并读到 XAML", false, ex.GetType().Name + ": " + ex.Message);
        }
    }
}
