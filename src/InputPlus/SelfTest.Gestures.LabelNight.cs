using System;
using System.Windows.Controls;
using System.Windows.Media;
using InputPlus.Core.Gestures;
using InputPlus.Core.Settings;
using InputPlus.UI.Theme;
using InputPlus.UI.Windows;

namespace InputPlus;

/// <summary>
/// 自检：手势名称框的昼夜色（v1.9.13）。
///
/// 需求原话（用户 2026-12-12，在 v1.9.12 开工之后追发的）：
/// 「记得手势名称也要一起暗几度，随着白日间模式的切换。**以相同的程度**。」
///
/// 这条自检要钉住的不是"某个颜色长什么样"，而是四件事：
/// <list type="number">
/// <item>**同系数是编译期保证** —— 名称框调的是 <c>TrailNightColor.Darken(color)</c>
///   单参重载，没有第二个系数常量。谁要是给名称框加一个 `LabelNightFactor`，
///   "相同的程度"就退化成两个人眼对齐的数字，这里拦不住（但代码评审该拦）。</item>
/// <item>**先压暗、后钳 alpha** —— 顺序反了，出厂那颗 19% 的淡黑会被先抬到 55% 再压，
///   观感完全变样。第 1、2 组断言按生产顺序算期望值。</item>
/// <item>**明色下零变化** —— <c>IsDarkNow == false</c> 时底色 / 字色必须逐字节等于
///   v1.9.12 的那两个值（`#8C000000` 起步的底 + 纯白字）。这是本轮最容易翻车的地方。</item>
/// <item>**一处改动三块屏** —— 运行时 `LabelBox` 与设置页两个预览
///   （`LabelPreviewNormal` / `LabelPreviewExecuted`）共用 `ApplyLabelLook`，
///   它的末尾会给 `box.Child` 刷 `LabelTextBrush()`，所以三块屏的字色必然一致。</item>
/// </list>
///
/// 明暗怎么切：只能走 <see cref="ThemeManager.DarkForTest"/> 这个注入点 ——
/// 改 <c>Current</c> 在「跟随系统」下仍由注册表决定（自检跑在谁的机器上结果就不一样），
/// 改注册表更不行（那是改用户的系统设置）。用完一律在 finally 里恢复成 null。
///
/// 单独跑：<c>InputPlus.exe --selftest --only=LabelNight</c>。
/// </summary>
public static partial class SelfTest
{
    private static void TestGestureLabelNight()
    {
        Section("名称框昼夜色（与手势轨迹同系数）");

        bool? savedOverride = ThemeManager.DarkForTest;
        var savedMode = ThemeManager.Current;
        try
        {
            /* 一个**彩色**的日间底色：出厂色是纯黑，压暗对它无效（L 已经是 0），
             * 只有彩色才能同时验到"RGB 变了"和"色相没变"。
             * ⚠ 旧版手势引擎的颜色串是 `#RRGGBBAA`（末两位才是 alpha，见 RgbaColorText.Parse），
             * 不是 WPF 的 `#AARRGGBB` —— 写成 "#FF3B82F6" 在这里是**粉红**，不是蓝。 */
            const string ColoredNormal = "#3B82F6FF";
            var colored = new GestureLabelStyle
            {
                ColorNormal = ColoredNormal,
                ShowBorder = true,
                BorderWidth = 1,
            };
            var coloredDay = RgbaColorText.Parse(ColoredNormal, Colors.Black);

            // ───────── 1. 夜间底色：先压暗、后钳位 ─────────
            ThemeManager.DarkForTest = true;

            var nightBox = new Border();
            GestureOverlayWindow.ApplyLabelLook(nightBox, colored, executed: false);
            var nightBg = (nightBox.Background as SolidColorBrush)?.Color ?? default;

            CheckEqual("名称框夜间：底色 = Darken(日间色)（逐通道）",
                RgbaColorText.Format(nightBg), RgbaColorText.Format(TrailNightColor.Darken(coloredDay)));
            Check("名称框夜间：彩色底确实暗了（没有原样传下去）",
                nightBg.R != coloredDay.R || nightBg.G != coloredDay.G || nightBg.B != coloredDay.B,
                $"{RgbaColorText.Format(coloredDay)} → {RgbaColorText.Format(nightBg)}");

            /* 色相是 0..360 的环：跨 0/360 时要按环距比，不能直接相减。 */
            double hueDelta = Math.Abs(
                TrailNightColor.ToHsl(nightBg).H - TrailNightColor.ToHsl(coloredDay).H);
            if (hueDelta > 180.0) hueDelta = 360.0 - hueDelta;
            Check("名称框夜间：色相不动（±1.5°）", hueDelta <= 1.5, $"ΔH={hueDelta:F2}°");
            CheckEqual("名称框夜间：alpha 仍是日间那颗（Darken 不动 A）",
                nightBg.A, coloredDay.A);

            /* 出厂底色 `#00000030`：纯黑 → `Darken` 恒等（L=0 命中 `L <= floor`），
             * 于是结果只剩"alpha 钳到 0x8C"。**这不是特判，是设计内行为** ——
             * 谁要是给它加了 `if (color == black)` 之类的分支，这条就会红。 */
            var factory = new GestureLabelStyle();
            var nightDefault = new Border();
            GestureOverlayWindow.ApplyLabelLook(nightDefault, factory, executed: false);
            CheckEqual("名称框夜间：出厂纯黑底压不暗，只剩钳到 0x8C",
                RgbaColorText.Format((nightDefault.Background as SolidColorBrush)?.Color ?? default),
                RgbaColorText.Format(Color.FromArgb(
                    GestureOverlayWindow.LabelMinBackgroundAlpha, 0, 0, 0)));

            /* 「已执行」那一支（出厂 `#FF5900FF`）走的是同一个 color 变量，必须一起压。
             * 用户说的是"名称框整体暗几度"，不是"平时那一档暗"。 */
            var nightExecuted = new Border();
            GestureOverlayWindow.ApplyLabelLook(nightExecuted, colored, executed: true);
            var executedDay = RgbaColorText.Parse(factory.ColorExecuted, Colors.Black);
            CheckEqual("名称框夜间：已执行那一档同样被压暗",
                RgbaColorText.Format((nightExecuted.Background as SolidColorBrush)?.Color ?? default),
                RgbaColorText.Format(TrailNightColor.Darken(executedDay)));
            var executedNight = TrailNightColor.Darken(executedDay);
            Check("名称框夜间：已执行那一档确实变了（不是碰巧同色）",
                RgbaColorText.Format(executedNight) != RgbaColorText.Format(executedDay),
                $"{RgbaColorText.Format(executedDay)} → {RgbaColorText.Format(executedNight)}");

            // ───────── 2. 夜间字色 ─────────
            var nightText = (GestureOverlayWindow.LabelTextBrush() as SolidColorBrush)?.Color ?? default;
            CheckEqual("名称框夜间：字色 = Darken(白)（与轨迹同一个系数）",
                RgbaColorText.Format(nightText), RgbaColorText.Format(TrailNightColor.Darken(Colors.White)));

            /* 不写死 "#C7C7C7"：断言的是"≈ 255×系数"，系数改了这条要跟着成立。
             * ±2 的容差留给 8bit 取整（255×0.78 = 198.9 → 199）。 */
            int expectGray = (int)Math.Round(255.0 * TrailNightColor.DefaultFactor);
            Check("名称框夜间：字色 RGB ≈ (199,199,199) ±2",
                Math.Abs(nightText.R - expectGray) <= 2 &&
                Math.Abs(nightText.G - expectGray) <= 2 &&
                Math.Abs(nightText.B - expectGray) <= 2,
                $"R={nightText.R} G={nightText.G} B={nightText.B}，期望 ≈{expectGray}");
            CheckEqual("名称框夜间：字色 alpha 仍是不透明", nightText.A, (byte)255);

            /* ───────── 3. 日间零变化（本轮最容易翻车的一条） ─────────
             * 逐字节等于 v1.9.12：彩色底原样、出厂底仍是 0x8C 的黑、字仍是纯白。 */
            ThemeManager.DarkForTest = false;

            var dayBox = new Border();
            GestureOverlayWindow.ApplyLabelLook(dayBox, colored, executed: false);
            CheckEqual("名称框日间：彩色底逐字节等于配置色（与 v1.9.12 相同）",
                RgbaColorText.Format((dayBox.Background as SolidColorBrush)?.Color ?? default),
                RgbaColorText.Format(coloredDay));

            var dayDefault = new Border();
            GestureOverlayWindow.ApplyLabelLook(dayDefault, factory, executed: false);
            CheckEqual("名称框日间：出厂底色仍是 #8C000000（与 v1.9.12 逐字节相同）",
                RgbaColorText.Format((dayDefault.Background as SolidColorBrush)?.Color ?? default),
                RgbaColorText.Format(Color.FromArgb(
                    GestureOverlayWindow.LabelMinBackgroundAlpha, 0, 0, 0)));

            var dayText = (GestureOverlayWindow.LabelTextBrush() as SolidColorBrush)?.Color ?? default;
            CheckEqual("名称框日间：字色仍是纯白（与 v1.9.12 逐字节相同）",
                RgbaColorText.Format(dayText), RgbaColorText.Format(Colors.White));

            /* ───────── 4. 三块屏同一份字色：预览两个 Border ─────────
             * 设置页预览的 Border.Child 也是 TextBlock，走的是同一个 ApplyLabelLook
             * 末尾那一支（`box.Child is TextBlock`）。这里造两个和预览同构的 Border，
             * 明暗各刷一次，断言子元素的 Foreground 与 LabelTextBrush() 完全一致。 */
            foreach (bool dark in new[] { true, false })
            {
                ThemeManager.DarkForTest = dark;
                var previewText = new TextBlock();
                var preview = new Border { Child = previewText };
                GestureOverlayWindow.ApplyLabelLook(preview, colored, executed: true);
                var got = (previewText.Foreground as SolidColorBrush)?.Color ?? default;
                var want = (GestureOverlayWindow.LabelTextBrush() as SolidColorBrush)?.Color ?? default;
                CheckEqual(dark
                        ? "预览（夜间）：TextBlock.Foreground == LabelTextBrush()"
                        : "预览（日间）：TextBlock.Foreground == LabelTextBrush()",
                    RgbaColorText.Format(got), RgbaColorText.Format(want));
            }

            /* ───────── 5. 运行时真框：真的 ShowLabel 一次 ─────────
             * 前四组验的是 `ApplyLabelLook` 这个纯函数；这里验的是"真弹出来的那个框"
             * 有没有走到它 —— 也就是 `ApplyLabelStyle` 那一行确实换成了 LabelTextBrush()。 */
            try
            {
                var overlay = new GestureOverlayWindow();
                try
                {
                    var box = overlay.FindName("LabelBox") as Border;
                    var text = overlay.FindName("LabelText") as TextBlock;
                    Check("名称框运行时：找得到 LabelBox / LabelText", box != null && text != null);
                    if (box != null && text != null)
                    {
                        var current = GestureLabelStyles.Current;
                        var parsed = RgbaColorText.Parse(current.ColorNormal, Color.FromArgb(0x55, 0, 0, 0));

                        /* 期望值按生产顺序算：**先压暗**（Darken 不动 A）→ **后钳 alpha**。 */
                        var expectedNight = TrailNightColor.Darken(parsed);
                        if (expectedNight.A < GestureOverlayWindow.LabelMinBackgroundAlpha)
                        {
                            expectedNight = Color.FromArgb(
                                GestureOverlayWindow.LabelMinBackgroundAlpha,
                                expectedNight.R, expectedNight.G, expectedNight.B);
                        }

                        ThemeManager.DarkForTest = true;
                        overlay.ShowLabel("上一层", 300, 300);
                        CheckEqual("名称框运行时（夜间）：底色 == 先压后钳",
                            RgbaColorText.Format((box.Background as SolidColorBrush)?.Color ?? default),
                            RgbaColorText.Format(expectedNight));
                        CheckEqual("名称框运行时（夜间）：字色 == Darken(白)",
                            RgbaColorText.Format((text.Foreground as SolidColorBrush)?.Color ?? default),
                            RgbaColorText.Format(TrailNightColor.Darken(Colors.White)));

                        /* 同一天再走一次日间：底色回到"只钳不压"、字回到纯白。 */
                        var expectedDay = parsed.A < GestureOverlayWindow.LabelMinBackgroundAlpha
                            ? Color.FromArgb(GestureOverlayWindow.LabelMinBackgroundAlpha,
                                parsed.R, parsed.G, parsed.B)
                            : parsed;
                        ThemeManager.DarkForTest = false;
                        overlay.ShowLabel("上一层", 300, 300);
                        CheckEqual("名称框运行时（日间）：底色 == 只钳不压（v1.9.12 行为）",
                            RgbaColorText.Format((box.Background as SolidColorBrush)?.Color ?? default),
                            RgbaColorText.Format(expectedDay));
                        CheckEqual("名称框运行时（日间）：字色 == 纯白",
                            RgbaColorText.Format((text.Foreground as SolidColorBrush)?.Color ?? default),
                            RgbaColorText.Format(Colors.White));
                    }
                }
                finally
                {
                    try { overlay.Close(); } catch (Exception) { }
                }
            }
            catch (Exception ex)
            {
                Check("名称框运行时：能真弹一次 ShowLabel", false,
                    ex.GetType().Name + ": " + ex.Message);
            }

            // ───────── 6. IsDarkNow 真值表 ─────────
            /* 三值 × 系统两取值。系统那一位**不能伪造**（它是注册表），所以：
             *   · Light / Dark 两行是常量结论，与系统无关；
             *   · System 那一行断言"== 当前 IsDarkSystem"，也就是"跟随系统时它必须跟着注册表走"。
             * 三行合起来就是那张真值表在真机上的取值，而不是把公式抄一遍再自称通过。 */
            ThemeManager.DarkForTest = null;
            ThemeManager.Apply(ThemeManager.Mode.Light);
            CheckEqual("IsDarkNow：浅色模式 → 一定是白天", ThemeManager.IsDarkNow, false);
            ThemeManager.Apply(ThemeManager.Mode.Dark);
            CheckEqual("IsDarkNow：深色模式 → 一定是夜间", ThemeManager.IsDarkNow, true);
            ThemeManager.Apply(ThemeManager.Mode.System);
            /* ★ 2026-12-15：断言名里**不许拼环境值**。
             *
             * 这里以前是 `"IsDarkNow：跟随系统 → == 系统外观（当前系统 深/浅色）"` —— 系统的
             * 明暗是注册表读数，会随机器/会随前面某个主题用例变；名字一变，按"断言名字集合"
             * 比对两份自检报告时就会显示「丢失 1 条 + 新增 1 条」，看起来像坏了什么，
             * 其实什么都没坏（QA 已经被它误导过一次）。
             * 判据本身一个字没动（还是 `IsDarkNow == IsDarkSystem`），当前实际值只走附注。 */
            Check("IsDarkNow：跟随系统 → 等于系统外观",
                ThemeManager.IsDarkNow == ThemeManager.IsDarkSystem,
                "实际=" + ThemeManager.IsDarkNow + "；系统外观=" + (ThemeManager.IsDarkSystem ? "深色" : "浅色"));

            /* 注入点优先级：它必须压过 Current（自检切明暗只能走它）。 */
            foreach (bool? forced in new bool?[] { null, true, false })
            {
                ThemeManager.DarkForTest = forced;
                bool want = forced ?? (ThemeManager.Current == ThemeManager.Mode.Dark
                    || (ThemeManager.Current == ThemeManager.Mode.System && ThemeManager.IsDarkSystem));
                string label = forced switch
                {
                    true => "DarkForTest=true 时按注入值",
                    false => "DarkForTest=false 时按注入值",
                    _ => "DarkForTest=null 时回到真实判据",
                };
                CheckEqual("IsDarkNow：" + label, ThemeManager.IsDarkNow, want);
            }
        }
        catch (Exception ex)
        {
            Check("名称框昼夜色：整体跑通", false, ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            /* 注入点先还原，再还原主题 —— 顺序反了的话 Apply 会读到残留的注入值。 */
            ThemeManager.DarkForTest = savedOverride;
            try { ThemeManager.Apply(savedMode); }
            catch (Exception ex) { Check("名称框昼夜色：还原主题", false, ex.Message); }
        }
    }
}
