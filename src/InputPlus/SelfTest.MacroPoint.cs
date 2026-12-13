using System.Threading;
using InputPlus.Core.Input;
using InputPlus.Core.Macro;
using InputPlus.Core.Settings;

namespace InputPlus;

/// <summary>
/// 自检：鼠标位置（记录 → 换算 → 回放）。
///
/// 分成两块来验，理由不同：
///   · <see cref="TestMacroPointMath"/> 全是纯函数 —— 坐标换算写错了在真机上
///     表现是"点偏了几个像素"，肉眼很难判定，只能在这里逐格钉住；
///   · <see cref="TestMacroPointPlayback"/> 真跑一遍播放器，从
///     <c>InputSender.MouseAtForTest</c> 把"到底落在哪"截下来 ——
///     验的是"步骤字段有没有正确走到注入这一层"，而不只是算得对。
/// </summary>
public static partial class SelfTest
{
    /// <summary>把一个绝对坐标反算回屏幕坐标（与 ToAbsolute 互为逆运算，用于往返断言）。</summary>
    private static (int X, int Y) FromAbsolute(int dx, int dy, ScreenGeometry g)
        => (g.X + (int)Math.Round(dx * (g.W - 1) / 65535.0),
            g.Y + (int)Math.Round(dy * (g.H - 1) / 65535.0));

    private static void TestMacroPointMath()
    {
        Section("鼠标位置：屏幕坐标 → 注入用的绝对坐标");

        var single = new ScreenGeometry(0, 0, 1920, 1080);

        // ---- 端点必须精确落在 0 与 65535：差一点就会"点不到最右一列像素" ----
        CheckEqual("单屏左上角 → (0,0)", MacroPoint.ToAbsolute(0, 0, single), (0, 0));
        CheckEqual("单屏右下角 → (65535,65535)", MacroPoint.ToAbsolute(1919, 1079, single), (65535, 65535));

        // ---- 桌面外一律钳住，不许溢出 ----
        CheckEqual("桌面左上之外被钳到 0", MacroPoint.ToAbsolute(-5000, -5000, single), (0, 0));
        CheckEqual("桌面右下之外被钳到 65535",
            MacroPoint.ToAbsolute(99999, 99999, single), (65535, 65535));

        // ---- 几何无效（取不到桌面尺寸）必须报 -1，调用方据此"这次别带坐标" ----
        CheckEqual("几何无效时报 -1（宽 0）", MacroPoint.ToAbsolute(10, 10, new ScreenGeometry(0, 0, 0, 0)), (-1, -1));
        CheckEqual("几何无效时报 -1（宽只有 1）", MacroPoint.ToAbsolute(10, 10, new ScreenGeometry(0, 0, 1, 1080)), (-1, -1));

        // ---- 单调：右/下移一定不会得到更小的坐标 ----
        bool monotonic = true;
        int prevDx = -1;
        for (int x = 0; x < 1920; x += 7)
        {
            var (dx, _) = MacroPoint.ToAbsolute(x, 0, single);
            if (dx < prevDx) { monotonic = false; break; }
            prevDx = dx;
        }
        Check("横坐标单调不减", monotonic, $"走到第 {prevDx} 个 16 位单位时回退了");

        // ---- 往返误差 ≤1px：这道算术是"记录"与"回放"之间唯一的翻译，
        //      累积误差超过 1px 就等于用户记的位置不准 ----
        int worst = 0;
        for (int x = 0; x < 1920; x += 13)
        {
            var (dx, _) = MacroPoint.ToAbsolute(x, 0, single);
            var (back, _) = FromAbsolute(dx, 0, single);
            worst = Math.Max(worst, Math.Abs(back - x));
        }
        Check("往返误差不超过 1 像素", worst <= 1, $"最差 {worst} 像素");

        /* ---- 高分辨率下相邻两像素必须映射到**不同**的 16 位值 ----
         * 这条钉的是"别用整数除法"：65535 / 3840 = 17，整数除法会让每 17 个
         * 16 位单位才动一格，副屏上总共只能落在 3840/17 ≈ 226 个位置上，
         * 表现就是"高 DPI 屏上点哪里都差几个像素"。 */
        var wide = new ScreenGeometry(0, 0, 3840, 2160);
        var (a1, _) = MacroPoint.ToAbsolute(3000, 0, wide);
        var (a2, _) = MacroPoint.ToAbsolute(3001, 0, wide);
        Check("4K 下相邻像素映射到不同的绝对坐标", a1 != a2, $"{a1} vs {a2}");

        /* ---- 副屏在主屏左边：原点为负，是最容易写错的一格 ----
         * 只按"主屏尺寸"换算的实现会把副屏的点整块落回主屏。 */
        var leftScreen = new ScreenGeometry(-1920, 0, 3840, 1080);
        CheckEqual("副屏（负原点）最左点 → 0", MacroPoint.ToAbsolute(-1920, 0, leftScreen), (0, 0));
        CheckEqual("副屏（负原点）最右点 → 65535",
            MacroPoint.ToAbsolute(1919, 1079, leftScreen), (65535, 65535));
        var (midX, _) = MacroPoint.ToAbsolute(0, 0, leftScreen);
        Check("负原点下主屏起点落在中间偏右", midX is > 32000 and < 33500, midX.ToString());

        Section("鼠标位置：换了桌面之后把老点搬过去");

        // ---- 几何完全没变：必须**原样**返回，连 1px 都不许漂 ----
        CheckEqual("几何不变时原样返回", MacroPoint.Remap(1, 1, single, single), (1, 1));
        CheckEqual("几何不变时右下角原样返回", MacroPoint.Remap(1919, 1079, single, single), (1919, 1079));

        // ---- 记录时没存几何（老配置）：原样使用，绝不瞎缩放 ----
        CheckEqual("记录时没有几何 → 原样使用",
            MacroPoint.Remap(1234, 566, default, single), (1234, 566));
        CheckEqual("当前几何取不到 → 原样使用",
            MacroPoint.Remap(1234, 566, single, default), (1234, 566));

        // ---- 分辨率减半：中心点搬到新中心 ----
        var half = new ScreenGeometry(0, 0, 960, 540);
        CheckEqual("分辨率减半：中心点搬到新中心",
            MacroPoint.Remap(960, 540, single, half), (480, 270));
        CheckEqual("分辨率减半：右下角搬到新右下角",
            MacroPoint.Remap(1919, 1079, single, half), (959, 539));

        // ---- 插了一块副屏到左边：原点整体平移 −1920，右边的点位置不变 ----
        var withLeft = new ScreenGeometry(-1920, 0, 3840, 1080);
        CheckEqual("插了副屏：主屏左上角跟着左移",
            MacroPoint.Remap(0, 0, single, withLeft), (-1920, 0));
        CheckEqual("插了副屏：主屏右下角位置不变",
            MacroPoint.Remap(1919, 1079, single, withLeft), (1919, 1079));

        // ---- 放大一倍 ----
        var big = new ScreenGeometry(0, 0, 3840, 2160);
        CheckEqual("放大一倍：右下角跟到新右下角",
            MacroPoint.Remap(1919, 1079, single, big), (3839, 2159));

        Section("鼠标位置：动作与显示");

        CheckEqual("左键 → 鼠标键 1", MacroPoint.MouseVkOf("left"), 1);
        CheckEqual("右键 → 鼠标键 2", MacroPoint.MouseVkOf("right"), 2);
        CheckEqual("中键 → 鼠标键 4", MacroPoint.MouseVkOf("middle"), 4);
        CheckEqual("双击按左键发（两下由播放器负责）", MacroPoint.MouseVkOf("double"), 1);
        CheckEqual("空动作兜底成左键", MacroPoint.MouseVkOf(""), 1);
        CheckEqual("认不出来的动作兜底成左键", MacroPoint.MouseVkOf("Left"), 1);

        Check("left 是合法动作", MacroPoint.IsKnownAction("left"));
        Check("double 是合法动作", MacroPoint.IsKnownAction("double"));
        Check("空串不是合法动作", !MacroPoint.IsKnownAction(""));
        Check("大小写不同不算合法动作", !MacroPoint.IsKnownAction("Left"));

        // ---- 动作标签必须本地化过（英文环境下不能还是中文） ----
        Check("左键标签有本地化", MacroPoint.ActionLabel("left").Length > 0, MacroPoint.ActionLabel("left"));
        Check("双击标签有本地化", MacroPoint.ActionLabel("double").Length > 0);

        // ---- Record 写入四个几何字段，Describe 把它们拼成一行字 ----
        var step = new MacroStep { Kind = MacroPoint.KindClick, PointAction = "left" };
        MacroPoint.Record(step, 1234, 566, single);
        CheckEqual("记录 X", step.X, 1234);
        CheckEqual("记录 Y", step.Y, 566);
        CheckEqual("记录桌面原点 X", step.ScreenX, 0);
        CheckEqual("记录桌面宽度", step.ScreenW, 1920);
        CheckEqual("记录桌面高度", step.ScreenH, 1080);

        string line = MacroPoint.Describe(step);
        Check("显示里有坐标", line.Contains("1234") && line.Contains("566"), line);

        step.PointNote = "登录按钮";
        Check("备注显示在最后", MacroPoint.Describe(step).EndsWith("登录按钮"), MacroPoint.Describe(step));

        var move = new MacroStep { Kind = MacroPoint.KindMove };
        MacroPoint.Record(move, 10, 20, single);
        CheckEqual("移动步骤不带动作后缀", MacroPoint.Describe(move).Contains("按钮"), false);

        // ---- 克隆要连这些字段一起深拷贝（否则编辑副本会改到原件） ----
        var copy = step.Clone();
        copy.X = 999;
        copy.PointNote = "改了";
        CheckEqual("克隆后改副本不影响原件的 X", step.X, 1234);
        CheckEqual("克隆后改副本不影响原件的备注", step.PointNote, "登录按钮");

        // ---- 时长估算：一次点击约 50ms，双击约 100ms（否则界面显示成"不花时间"） ----
        var oneClick = new Macro { Steps = { new MacroStep { Kind = MacroPoint.KindClick } } };
        var oneDouble = new Macro { Steps = { new MacroStep { Kind = MacroPoint.KindClick, PointAction = "double" } } };
        Check("点击步骤的估算时长 ≥ 40ms", oneClick.EstimatedMs >= 40, oneClick.EstimatedMs.ToString());
        Check("双击步骤比单击长", oneDouble.EstimatedMs > oneClick.EstimatedMs,
            $"{oneDouble.EstimatedMs} vs {oneClick.EstimatedMs}");
    }

    /// <summary>
    /// 手填坐标：解析边界，以及"值没变就绝不许改写记录几何"。
    ///
    /// 后半条是这一步真正的坑。编辑框失焦会提交一次，如果那次提交照写不误，
    /// 就会把这一步**原本的记录几何**换成当前桌面 —— 换过分辨率的老点本该
    /// "按比例搬过去"，被换成当前几何之后就变成"照原数字落"，落点直接偏掉。
    /// 而失焦提交最常发生的地方恰恰是"用户点开了另一步"，他根本没想改任何坐标。
    /// </summary>
    private static void TestMacroPointManual()
    {
        Section("鼠标位置：手填坐标");

        Check("手填：整数能读出来", MacroPoint.TryParseManual("1234", out int v1) && v1 == 1234);
        Check("手填：两侧空格被吃掉", MacroPoint.TryParseManual("  -1920 ", out int v2) && v2 == -1920);
        Check("手填：带正号也能读", MacroPoint.TryParseManual("+88", out int v3) && v3 == 88);
        Check("手填：空串算没填", !MacroPoint.TryParseManual("", out _));
        Check("手填：纯空格算没填", !MacroPoint.TryParseManual("   ", out _));
        Check("手填：只有一个负号算没填", !MacroPoint.TryParseManual("-", out _));
        Check("手填：带小数点算没填", !MacroPoint.TryParseManual("12.5", out _));
        Check("手填：千位分隔符算没填", !MacroPoint.TryParseManual("1,234", out _));
        Check("手填：字母算没填", !MacroPoint.TryParseManual("abc", out _));
        Check("手填：null 算没填", !MacroPoint.TryParseManual(null, out _));

        Check("手填：超大值被钳到上限",
            MacroPoint.TryParseManual("999999999", out int big) && big == MacroPoint.MaxManualCoordinate,
            big.ToString());
        Check("手填：超小值被钳到下限",
            MacroPoint.TryParseManual("-999999999", out int tiny) && tiny == MacroPoint.MinManualCoordinate,
            tiny.ToString());

        // ---- 写入语义 ----
        var recorded = new ScreenGeometry(0, 0, 3840, 2160);   // 记录时是 4K
        var now = new ScreenGeometry(0, 0, 1920, 1080);        // 现在是 1080p
        var step = new MacroStep { Kind = MacroPoint.KindClick, PointAction = "left" };
        MacroPoint.Record(step, 100, 200, recorded);

        Check("手填：原样重填不动记录几何（4K 的记录还在）",
            MacroPoint.ApplyManual(step, "100", "200", now) &&
            step.ScreenW == 3840 && step.ScreenH == 2160,
            $"{step.ScreenW}x{step.ScreenH}");

        Check("手填：真改了数字就按当前桌面记账",
            MacroPoint.ApplyManual(step, "640", "360", now) &&
            step.X == 640 && step.Y == 360 &&
            step.ScreenW == 1920 && step.ScreenH == 1080,
            $"({step.X}, {step.Y}) @ {step.ScreenW}x{step.ScreenH}");

        // 有一格读不出：一个字都不许改（敲了一半时点不该先跳到 (新X, 旧Y)）
        var half = new MacroStep { Kind = MacroPoint.KindClick };
        MacroPoint.Record(half, 10, 20, recorded);
        Check("手填：一格不合法就整体不动",
            !MacroPoint.ApplyManual(half, "77", "", now) && half.X == 10 && half.Y == 20,
            $"({half.X}, {half.Y})");

        Check("手填：负数照填（副屏在主屏左边）",
            MacroPoint.ApplyManual(half, "-1920", "300", now) && half.X == -1920 && half.Y == 300,
            $"({half.X}, {half.Y})");

        // ---- 界面：两格必须是真能输入的，不能被 IsReadOnly / IsEnabled 关掉 ----
        try
        {
            var view = new UI.Views.MacrosView();
            var xBox = view.FindName("PointXBox") as System.Windows.Controls.TextBox;
            var yBox = view.FindName("PointYBox") as System.Windows.Controls.TextBox;

            Check("鼠标位置界面：有 X 输入框", xBox != null);
            Check("鼠标位置界面：有 Y 输入框", yBox != null);
            Check("鼠标位置界面：两格都能手输（非只读、已启用）",
                xBox is { IsReadOnly: false, IsEnabled: true } &&
                yBox is { IsReadOnly: false, IsEnabled: true },
                $"X={xBox?.IsReadOnly}/{xBox?.IsEnabled} Y={yBox?.IsReadOnly}/{yBox?.IsEnabled}");

            var panel = view.FindName("PointEditPanel") as System.Windows.FrameworkElement;
            Check("鼠标位置界面：坐标面板默认收起",
                panel == null || panel.Visibility == System.Windows.Visibility.Collapsed);
        }
        catch (Exception ex)
        {
            Check("鼠标位置界面能构建", false, ex.Message);
        }
    }

    private static void TestMacroPointPlayback()
    {
        Section("鼠标位置：取点窗口");

        /* 只**建**不**显示**：XAML 的解析与资源查找都在构造函数里完成，
         * 所以缺一个 StaticResource 键、或者 x:Name 与代码对不上，这里就会抛。
         * 为什么要这一条：取点窗口是全程序里最少被打开的窗口之一，
         * 它坏了不会有任何日常路径暴露出来 —— 等用户点「记录鼠标位置」那一刻才发现，
         * 而我们连"是不是我们的锅"都判断不了。 */
        try
        {
            var picker = new InputPlus.UI.Windows.PointPickerWindow();
            Check("取点窗口能建出来（XAML 与资源齐全）", true);
            Check("取点窗口刚建出来时是「未确认」", !picker.Confirmed);
        }
        catch (Exception ex)
        {
            Check("取点窗口能建出来（XAML 与资源齐全）", false, ex.GetType().Name + "：" + ex.Message);
        }

        Section("鼠标位置：播放时落到哪");

        var g = MacroPoint.Current();
        if (!g.IsValid)
        {
            // 无桌面环境（headless / 会话 0）里没有虚拟桌面，换算无处可验。
            Skip("鼠标位置：播放落点", "当前环境取不到虚拟桌面尺寸");
            return;
        }

        /* 拦截注入：真机上"光标有没有落到那个像素"没法在这里观察，
         * 只能把 (x, y, vk) 截下来断言。拦在 SendInput 之前的那一层，
         * 所以下面这些用例完全不会真的移动鼠标。 */
        var landed = new List<(int X, int Y, int Vk)>();
        var saved = InputSender.MouseAtForTest;
        InputSender.MouseAtForTest = (x, y, vk) => { lock (landed) landed.Add((x, y, vk)); };

        try
        {
            // ---- 几何不变：点必须原样落到记录的坐标 ----
            var click = new Macro
            {
                Name = "点一下",
                Steps = { new MacroStep { Kind = MacroPoint.KindClick, PointAction = "left" } },
            };
            MacroPoint.Record(click.Steps[0], g.X + 100, g.Y + 200, g);

            using (var player = new MacroPlayer())
            {
                var done = new ManualResetEventSlim(false);
                Check("鼠标位置：点一下能播", player.TryPlay(click, onCompleted: () => done.Set()),
                    player.LastError ?? "");
                Check("鼠标位置：点一下播完", done.Wait(8000));
                Check("鼠标位置：点一下没有失败", player.LastError == null, player.LastError ?? "");
            }

            lock (landed)
            {
                CheckEqual("鼠标位置：只落了一个点", landed.Count, 1);
                if (landed.Count > 0)
                {
                    CheckEqual("鼠标位置：落在记录的 X 上", landed[0].X, g.X + 100);
                    CheckEqual("鼠标位置：落在记录的 Y 上", landed[0].Y, g.Y + 200);
                    CheckEqual("鼠标位置：左键的键码是 1", landed[0].Vk, 1);
                }
                landed.Clear();
            }

            // ---- 右键 / 中键：动作字段真的走到了注入层 ----
            foreach (var (action, vk) in new[] { ("right", 2), ("middle", 4) })
            {
                var macro = new Macro
                {
                    Name = "点" + action,
                    Steps = { new MacroStep { Kind = MacroPoint.KindClick, PointAction = action } },
                };
                MacroPoint.Record(macro.Steps[0], g.X + 50, g.Y + 60, g);

                using var player = new MacroPlayer();
                var done = new ManualResetEventSlim(false);
                player.TryPlay(macro, onCompleted: () => done.Set());
                done.Wait(8000);

                lock (landed)
                {
                    Check($"{action} 键落到了注入层",
                        landed.Count == 1 && landed[0].Vk == vk,
                        landed.Count == 0 ? "一个都没落" : $"vk={landed[0].Vk}，期望 {vk}");
                    landed.Clear();
                }
            }

            // ---- 只移动：vk 必须是 0（0 表示"这次只挪光标，不按键"） ----
            var move = new Macro
            {
                Name = "移过去",
                Steps = { new MacroStep { Kind = MacroPoint.KindMove } },
            };
            MacroPoint.Record(move.Steps[0], g.X + 12, g.Y + 34, g);
            using (var player = new MacroPlayer())
            {
                var done = new ManualResetEventSlim(false);
                player.TryPlay(move, onCompleted: () => done.Set());
                done.Wait(8000);
            }
            lock (landed)
            {
                Check("移动步骤不带鼠标键",
                    landed.Count == 1 && landed[0].Vk == 0,
                    landed.Count == 0 ? "一个都没落" : $"vk={landed[0].Vk}");
                Check("移动步骤落在记录的坐标上",
                    landed.Count == 1 && landed[0].X == g.X + 12 && landed[0].Y == g.Y + 34,
                    landed.Count == 0 ? "一个都没落" : $"({landed[0].X}, {landed[0].Y})");
                landed.Clear();
            }

            // ---- 双击 = 两次左键，落点相同 ----
            var dbl = new Macro
            {
                Name = "双击",
                Steps = { new MacroStep { Kind = MacroPoint.KindClick, PointAction = "double" } },
            };
            MacroPoint.Record(dbl.Steps[0], g.X + 77, g.Y + 88, g);
            using (var player = new MacroPlayer())
            {
                var done = new ManualResetEventSlim(false);
                player.TryPlay(dbl, onCompleted: () => done.Set());
                done.Wait(8000);
            }
            lock (landed)
            {
                CheckEqual("双击落了两下", landed.Count, 2);
                Check("双击两下都是左键", landed.All(p => p.Vk == 1));
                Check("双击两下落在同一个点",
                    landed.Count == 2 && landed[0].X == landed[1].X && landed[0].Y == landed[1].Y);
                landed.Clear();
            }

            /* ---- 记录时的桌面是"放大一倍"的：播放时要搬到当前桌面的对应位置 ----
             * 这是"后来换了分辨率"的模拟：记录几何 = 当前几何 × 2，
             * 记下它的中心点，回放后应落在**当前桌面的中心**附近（±2px）。 */
            var doubled = new ScreenGeometry(g.X, g.Y, g.W * 2, g.H * 2);
            var scaled = new Macro
            {
                Name = "换算过的点",
                Steps = { new MacroStep { Kind = MacroPoint.KindClick, PointAction = "left" } },
            };
            var srcCenter = MacroPoint.Remap(g.X + (g.W - 1) / 2, g.Y + (g.H - 1) / 2, g, doubled);
            MacroPoint.Record(scaled.Steps[0], srcCenter.X, srcCenter.Y, doubled);

            using (var player = new MacroPlayer())
            {
                var done = new ManualResetEventSlim(false);
                player.TryPlay(scaled, onCompleted: () => done.Set());
                done.Wait(8000);
            }
            lock (landed)
            {
                int wantX = g.X + (g.W - 1) / 2;
                int wantY = g.Y + (g.H - 1) / 2;
                Check("桌面变大后老点被搬到了对应位置",
                    landed.Count == 1 &&
                    Math.Abs(landed[0].X - wantX) <= 2 && Math.Abs(landed[0].Y - wantY) <= 2,
                    landed.Count == 0 ? "一个都没落" : $"({landed[0].X}, {landed[0].Y})，期望约 ({wantX}, {wantY})");
                landed.Clear();
            }
        }
        finally
        {
            InputSender.MouseAtForTest = saved;
        }
    }
}
