using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using InputPlus.Core;
using InputPlus.Core.Bar;
using InputPlus.Core.Icons;
using InputPlus.Core.Interop;
using InputPlus.Core.Qa;
using InputPlus.UI.Windows;

namespace InputPlus.UI;

/// <summary>
/// <c>--bar-demo "测试文字"</c>：把横条真的弹到屏幕中央，停 3 秒，然后退出。
///
/// 这个入口存在的唯一理由是**取证**：自检跑的是纯逻辑，"横条画出来了"这件事
/// 自检根本证明不了（它不该在无人值守时弹窗）。而这里跑完会在
/// <c>&lt;数据目录&gt;\logs\app.log</c> 里留下一行
/// <c>bar shown w=… h=… engines=…</c> —— 宽高非零就说明它真的排过版、真的上屏了。
///
/// <c>--bar-shot 输出.png "测试文字"</c> 是它的加强版：弹出来之后把窗口**自己的
/// 视觉树**渲染成一张 PNG 再退出。为什么不用系统截屏：那要另一个进程去抓屏，
/// 拿到的是一整块桌面（还得裁），而且截图那一刻横条可能刚好在淡入。
/// 直接 <see cref="RenderTargetBitmap"/> 渲染的是"横条自己"，图标有没有解出来、
/// 排版对不对，一张图全能看出来。
///
/// 故意**不**经过 AppHost：直接拿 <see cref="BarSettings"/> 的默认值 + 目录里的
/// toolbar，这样"配置写错了"和"横条坏了"是两件能分开判断的事。
/// </summary>
internal static class BarDemo
{
    /// <summary>停留时长（毫秒）。3 秒够截图、够肉眼看，也不会让人以为程序卡住。</summary>
    private const int HoldMs = 3000;

    /// <summary>
    /// 弹出横条；<paramref name="shotPath"/> 非空时先把窗口渲染成 PNG 再退出。
    /// </summary>
    internal static void Run(string text, string? shotPath = null)
    {
        try
        {
            /* 出图要能挑主题：横条有一批颜色是**算出来的**（底板明暗、玻璃染色），
             * 不在资源字典里，所以"浅色下能不能读"必须单独拍一张才看得出来。
             * 口径与 --render 一致：INPUTPLUS_RENDER_THEME=light|dark|system，
             * 只改这一轮进程，不写盘。 */
            string? theme = Environment.GetEnvironmentVariable("INPUTPLUS_RENDER_THEME");
            if (!string.IsNullOrWhiteSpace(theme))
            {
                Theme.ThemeManager.Apply(Theme.ThemeManager.Parse(theme!));
                /* 出图要能自证"主题真的切换了"：底板色是 C# 算的（看 IsDark），
                 * 文字色走资源字典 —— 两者不同步时，图会"底板变黑、字还是黑"，
                 * 肉眼看像配色难看，其实是字典没换。这一行把两者都摊出来。 */
                var probe = Application.Current?.TryFindResource("Brush.OverlayText") as SolidColorBrush;
                Console.Out.WriteLine(
                    "bar-shot 主题=" + theme
                    + " IsDark=" + Theme.ThemeManager.IsDark
                    + " OverlayText=" + (probe?.Color.ToString() ?? "(字典里没有)")
                    + " App=" + (Application.Current == null ? "null" : "有"));
            }
        }
        catch (Exception ex) { CoreLog.Warn("bar-demo：切换主题失败：" + ex.Message); }

        try
        {
            var settings = new BarSettings
            {
                Enabled = true,
                TriggerMode = "select",
                IconSize = 28,
                Alpha = 92,
                ShowTooltip = true,
                /* 取证要的是**全实的一帧**：淡入动画会把截图拍在 0.4 不透明的那一瞬，
                 * 于是 PNG 看起来"灰蒙蒙的"，而横条本身没坏。 */
                Animations = false,
            };
            settings.EnsureDefaults();

            /* 出图用：INPUTPLUS_BAR_DEMO_SEP=1 时在中间插一根用户分隔线。
             * 分隔线只在用户自己摆过之后才存在，默认列表里没有 ——
             * 没有这个开关就永远拍不到"分组线长什么样"。 */
            if (Environment.GetEnvironmentVariable("INPUTPLUS_BAR_DEMO_SEP") == "1"
                && settings.Items.Count > 4)
            {
                settings.Items.Insert(4, BarCatalog.SeparatorName);
            }

            var items = BarEntries.Resolve(settings.Items, settings);
            CoreLog.Info($"bar-demo: 目录 {BarCatalog.All.Count} 条 / 分类 {BarCatalog.Categories.Count} / " +
                         $"本次 {items.Count} 个引擎 / ipqa={QaNative.StatusText}");

            /* 图标到底解出来没有 —— 光看 "bar shown w=… h=…" 是看不出来的：
             * 全部退化成字母徽标时横条照样弹、宽高照样非零，只是难看。
             *
             * 这里问的是 TryLoadFromDisk 而不是 IconFor：后者**永远返回非 null**
             * （解不出来就画字母徽标），拿它计数只会得到"全部成功"，等于没测。 */
            int iconOk = 0, iconBadge = 0, iconDrawn = 0;
            foreach (BarEngineItem it in items)
            {
                /* 三个动作（文字识别 / 翻译 / 识图）**没有图标文件** ——
                 * 它们的图标是程序自己画的几何图形（见 BarCatalog.BuildKindBadge）。
                 * 不分出来就一直报"3 个字母徽标"，看日志的人会以为它们还是灰方块。 */
                if (BarCatalog.IsActionKind(it.Kind)) { iconDrawn++; continue; }
                if (BarCatalog.TryLoadFromDisk(it, settings.IconSize) != null) iconOk++;
                else iconBadge++;
            }
            CoreLog.Info($"bar-demo: 图标 磁盘解出 {iconOk} 个 / 动作绘制 {iconDrawn} 个 / 字母徽标 {iconBadge} 个");

            var win = new SelectionBarWindow();
            win.PickedMany += batch =>
            {
                var names = new System.Text.StringBuilder();
                foreach (BarEngineItem picked in batch)
                {
                    if (names.Length > 0) names.Append(" / ");
                    names.Append(picked.Name);
                }
                CoreLog.Info("bar-demo: 点到了 " + names);
            };
            /* ≡ 在演示里不真开窗：`--bar-demo` 是"摆出来给人看排版"，弹一个 777 行的
             * 网格窗只会盖住刚摆好的横条，验收的人反而看不到要验的东西。 */
            win.GridRequested += () => CoreLog.Info("bar-demo: 点了 ≡（演示里不打开网格页）");

            /* 锚点用**屏幕中心**的物理像素：ShowBar 收的是 GetCursorPos 那套坐标系，
             * 而 SystemParameters.PrimaryScreenWidth 是 DIP，必须乘一次 DPI。 */
            double scale = ShellIcons.SystemDpiScale();
            if (scale <= 0 || double.IsNaN(scale)) scale = 1.0;
            var anchor = new NativeMethods.POINT(
                (int)(SystemParameters.PrimaryScreenWidth * scale / 2),
                (int)(SystemParameters.PrimaryScreenHeight * scale / 2));

            win.ShowBar(text, anchor, items, settings);

            /* 这一行与 BarService 里那行格式一致 —— 验收脚本按 "bar shown" 抓。
             * cells 是**视觉格子数**（= engines + 右端那个 ≡），验收按它核
             * "≡ 固定钉在最右、但没占 Items 的名额"：engines 仍是 10、cells 是 11。 */
            CoreLog.Info($"bar shown w={win.ActualWidth:0} h={win.ActualHeight:0} " +
                         $"engines={items.Count} cells={win.VisualCellCount} " +
                         $"anchor=({anchor.X},{anchor.Y}) text={text.Length}字");

            if (!string.IsNullOrEmpty(shotPath))
            {
                SaveShot(win, shotPath);
                CoreLog.Info("bar-demo: 截图已保存，退出");
                CoreLog.Flush();
                Environment.Exit(0);
                return;
            }

            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(HoldMs) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                CoreLog.Info("bar-demo: 停留结束，退出");
                /* 必须 Flush：进程是 Environment.Exit 走的，
                 * 日志队列里还压着最后几行，不刷就丢（验收时看到的是"日志没写"）。 */
                CoreLog.Flush();
                Environment.Exit(0);
            };
            timer.Start();
        }
        catch (Exception ex)
        {
            CoreLog.Error("bar-demo 失败", ex);
            CoreLog.Flush();
            Environment.Exit(4);
        }
    }

    /// <summary>
    /// 把横条的视觉树渲染成 PNG。
    ///
    /// 渲染 <c>Root</c> 而不是整窗：<c>Window</c> 本身不是 <see cref="Visual"/>，
    /// 交给 <see cref="RenderTargetBitmap"/> 会抛；而且窗口级的渲染不包含"透明背景
    /// 之外"的东西 —— 要点看的恰好就是底板 + 图标这一块。
    ///
    /// 会看到底板是半透明的（Alpha 跟着设置走），PNG 存 RGBA，所以叠在哪都看得出来。
    /// 磨砂层是原生合成器贴上去的，**不在**这张图里 —— 这是预期内的，不是丢了。
    /// </summary>
    private static void SaveShot(SelectionBarWindow win, string path)
    {
        FrameworkElement root = win.Root;
        root.UpdateLayout();

        double w = root.ActualWidth;
        double h = root.ActualHeight;
        if (w < 1 || h < 1)
        {
            CoreLog.Warn($"bar-demo: 根元素尺寸异常（{w:0}×{h:0}），跳过截图");
            return;
        }

        /* 先量一遍"没选中"时的格心，再种一个选中量第二遍。
         * 顺序不能反：选中后的状态要留在图上（截图里看得见那个环），
         * 而基准值必须是"没环"的那一版 —— 反过来量就把基准也污染了。 */
        IReadOnlyList<Point> before = win.CellCentersForShot();
        CheckSelectionLayout(win, before);

        /* 按 1 DIP = 1 px 渲染：这张图的用途是"看排版对不对"，
         * 放大到物理像素只会让 28px 图标变成 56px 的糊块。 */
        var rtb = new RenderTargetBitmap(
            (int)Math.Ceiling(w), (int)Math.Ceiling(h), 96, 96, PixelFormats.Pbgra32);
        rtb.Render(root);
        rtb.Freeze();

        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using (var fs = File.Create(path))
        {
            encoder.Save(fs);
        }

        CoreLog.Info($"bar-demo: 截图 {path} ({rtb.PixelWidth}×{rtb.PixelHeight})");
        SampleShot(win, rtb);
    }

    /// <summary>
    /// 种一个选中，量"格心有没有动"，然后把结论写进日志。
    ///
    /// 这一步是**回归闸门**：<c>Ring</c>/<c>Dot</c> 一旦哪天被挪出那个固定尺寸的 Grid
    /// （比如有人觉得"用 Margin -2 把环往外推一点更好看"），格子就会被撑宽、
    /// 后面所有格子整体平移 —— 那种偏差目测看不出来，量一下就现形。
    /// </summary>
    private static void CheckSelectionLayout(SelectionBarWindow win, IReadOnlyList<Point> before)
    {
        if (!win.SelectForShot(0))
        {
            CoreLog.Info("bar-shot: 没能选中第 1 格（空条或到上限），跳过描边排版对比");
            return;
        }

        IReadOnlyList<Point> after = win.CellCentersForShot();
        if (after.Count != before.Count)
        {
            CoreLog.Error($"bar-shot: 选中后格子数变了 {before.Count} → {after.Count}（描边进了布局）");
            return;
        }

        double worstX = 0;
        double worstY = 0;
        for (int i = 0; i < before.Count; i++)
        {
            if (double.IsNaN(before[i].X) || double.IsNaN(after[i].X)) continue;
            worstX = Math.Max(worstX, Math.Abs(after[i].X - before[i].X));
            worstY = Math.Max(worstY, Math.Abs(after[i].Y - before[i].Y));
        }

        if (worstX < 0.01 && worstY < 0.01)
        {
            CoreLog.Info($"bar-shot: 选中第 1 格后格心位移 {worstX:0.##}/{worstY:0.##}px" +
                         " —— 排版未变（描边叠在 Grid 里，不参与布局）");
        }
        else
        {
            CoreLog.Error($"bar-shot: 选中第 1 格后格心位移 {worstX:0.##}/{worstY:0.##}px" +
                          " —— 描边把排版顶歪了");
        }
    }

    /// <summary>
    /// 把刚渲染好的位图读回来，用**数字**回答"排版有没有被顶歪"。
    ///
    /// 为什么光有"截图存好了 (441×52)"不够：尺寸对得上下一次也可能全是空白 ——
    /// 图标没解出来、≡ 挤掉了最后一格、选中描边把格子撑宽，这三种都还是 441×52。
    /// 所以除了尺寸，这里再报四组数：
    ///   · 非透明像素比例 —— 底板画出来了没有；
    ///   · 相邻格心间距 —— 引擎格必须**等距**且等于 <see cref="SelectionBarWindow.CellWidth"/>，
    ///     ≡ 那格按设计多一条分隔线的宽度，是最宽的那个间距；
    ///   · 逐格墨迹 —— 每一格里都有内容（≡ 不是空壳），有空格子就说明漏了；
    ///   · 格心像素 —— 一眼能看出底色/强调色到底是哪一档。
    ///
    /// 位图是 Pbgra32（**预乘** alpha）：全透明处 RGB 本来就是 0，所以显示成
    /// <c>#00000000</c> 是正常的，不是"图没内容"。
    /// </summary>
    private static void SampleShot(SelectionBarWindow win, RenderTargetBitmap rtb)
    {
        int w = rtb.PixelWidth;
        int h = rtb.PixelHeight;
        if (w <= 0 || h <= 0) return;

        int stride = w * 4;
        var px = new byte[stride * h];
        rtb.CopyPixels(px, stride, 0);

        int opaque = 0;
        for (int i = 3; i < px.Length; i += 4)
        {
            if (px[i] > 0) opaque++;
        }
        int total = w * h;
        CoreLog.Info($"bar-shot: 画布 {w}×{h} px，非透明像素 {opaque}/{total}" +
                     $"（{(total > 0 ? 100.0 * opaque / total : 0):0.0}%）");

        /* 底色：整张图里出现最多的那个颜色 = 底板色。
         *
         * 为什么非要有它：底板是不透明的，于是"这一格里有几个不透明像素"永远等于
         * 框的面积（10 格全报 1296 = 36×36），等于什么都没测。真正要问的是
         * "这一格里有几个像素**不是底板色**"—— 那才是图标（或字母徽标）画出来了。 */
        uint baseColor = MostCommonColor(px);
        int ink = 0;
        for (int i = 0; i < px.Length; i += 4)
        {
            if (!SameColor(px, i, baseColor)) ink++;
        }
        CoreLog.Info($"bar-shot: 底板色 {Argb(baseColor)}，非底板像素 {ink}/{total}" +
                     $"（{(total > 0 ? 100.0 * ink / total : 0):0.0}%）");

        IReadOnlyList<Point> centers = win.CellCentersForShot();
        if (centers.Count == 0)
        {
            CoreLog.Warn("bar-shot: 一个格心都没拿到，取样跳过");
            return;
        }

        /* 格心：先证明"有几格、在哪"。NaN 是"这格还没排过版"，显示成 ? 别装成 0。 */
        var xs = new System.Text.StringBuilder();
        foreach (Point p in centers)
        {
            if (xs.Length > 0) xs.Append(", ");
            xs.Append(double.IsNaN(p.X) ? "?" : p.X.ToString("0.#"));
        }
        CoreLog.Info($"bar-shot: {centers.Count} 个格心 x = {xs}");

        /* 间距：引擎格必须个个相等且等于 CellWidth。
         * 最后一格后面没有邻居，它那一侧的分隔线宽度算在"最后一个间距"里。 */
        var pitches = new System.Text.StringBuilder();
        double minEnginePitch = double.MaxValue;
        double maxEnginePitch = double.MinValue;
        for (int i = 1; i < centers.Count; i++)
        {
            if (double.IsNaN(centers[i].X) || double.IsNaN(centers[i - 1].X)) continue;
            double pitch = centers[i].X - centers[i - 1].X;
            if (pitches.Length > 0) pitches.Append(", ");
            pitches.Append(pitch.ToString("0.#"));
            // 最后一段是「末格 → ≡」，中间夹着分隔线，按设计不和引擎格等距。
            if (i < centers.Count - 1)
            {
                minEnginePitch = Math.Min(minEnginePitch, pitch);
                maxEnginePitch = Math.Max(maxEnginePitch, pitch);
            }
        }
        string enginePitch = minEnginePitch <= maxEnginePitch
            ? $"，引擎格 {minEnginePitch:0.#}~{maxEnginePitch:0.#}（配置格宽 {win.CellWidth:0.#}）"
            : "";
        CoreLog.Info($"bar-shot: 相邻格距 {pitches}{enginePitch}");

        /* 逐格图标像素：box 取到"相邻两格的中点"，两边各让 1px，
         * 避免把隔壁图标的一角算进自己这一格（那是"看起来有内容"的假象）。 */
        var cellInk = new System.Text.StringBuilder();
        int empty = 0;
        for (int i = 0; i < centers.Count; i++)
        {
            Point c = centers[i];
            if (double.IsNaN(c.X) || double.IsNaN(c.Y))
            {
                cellInk.Append("? ");
                empty++;
                continue;
            }

            double half = h / 2.0;
            if (i > 0 && !double.IsNaN(centers[i - 1].X)) half = Math.Min(half, (c.X - centers[i - 1].X) / 2);
            if (i + 1 < centers.Count && !double.IsNaN(centers[i + 1].X))
            {
                half = Math.Min(half, (centers[i + 1].X - c.X) / 2);
            }
            int side = (int)Math.Round(Math.Max(2, half - 1) * 2);
            int count = CountInk(px, w, h, baseColor,
                (int)Math.Round(c.X - side / 2.0), (int)Math.Round(c.Y - side / 2.0), side, side);
            if (count == 0) empty++;
            cellInk.Append(count).Append(' ');
        }
        CoreLog.Info($"bar-shot: 逐格图标像素 {cellInk}（{centers.Count - empty}/{centers.Count} 格有图标）");

        /* 抽样：四角 + 每格中心。四个角能看出圆角与底板 alpha，格心看图标底色。 */
        CoreLog.Info($"bar-shot: 取样 左上={Hex(px, w, h, 1, 1)}" +
                     $" 中上={Hex(px, w, h, w / 2, 1)}" +
                     $" 左下={Hex(px, w, h, 1, h - 2)}" +
                     $" 右下={Hex(px, w, h, w - 2, h - 2)}");
        var samples = new System.Text.StringBuilder();
        foreach (Point p in centers)
        {
            if (samples.Length > 0) samples.Append(' ');
            samples.Append(Hex(px, w, h, (int)Math.Round(p.X), (int)Math.Round(p.Y)));
        }
        CoreLog.Info($"bar-shot: 格心像素 {samples}");
    }

    /// <summary>
    /// 数一个矩形里"不是底板色"的像素。越界部分不算，不抛。
    /// </summary>
    private static int CountInk(byte[] px, int w, int h, uint baseColor, int x0, int y0, int cw, int ch)
    {
        int n = 0;
        int xEnd = x0 + cw;
        int yEnd = y0 + ch;
        for (int y = Math.Max(0, y0); y < Math.Min(h, yEnd); y++)
        {
            int row = (y * w) * 4;
            for (int x = Math.Max(0, x0); x < Math.Min(w, xEnd); x++)
            {
                if (!SameColor(px, row + x * 4, baseColor)) n++;
            }
        }
        return n;
    }

    /// <summary>
    /// 整张图里出现次数最多的颜色（按 B/G/R/A 打包成 uint 比较）。
    ///
    /// 抽稀取每 3 个像素里的第 1 个：横条是一整块底板，抽样 1/3 完全够定出底色，
    /// 而 441×52 全量建字典在调试入口上没必要。
    /// </summary>
    private static uint MostCommonColor(byte[] px)
    {
        var counts = new System.Collections.Generic.Dictionary<uint, int>();
        int best = 0;
        uint bestColor = 0;
        for (int i = 0; i + 3 < px.Length; i += 12)
        {
            uint c = Pack(px, i);
            counts.TryGetValue(c, out int n);
            n++;
            counts[c] = n;
            if (n > best)
            {
                best = n;
                bestColor = c;
            }
        }
        return bestColor;
    }

    private static uint Pack(byte[] px, int i)
        => (uint)(px[i] | (px[i + 1] << 8) | (px[i + 2] << 16) | (px[i + 3] << 24));

    /// <summary>两个像素算不算"同一个颜色"。容差 8/通道：渐变底色边缘会有 1~2 的抖动。</summary>
    private static bool SameColor(byte[] px, int i, uint packed)
    {
        if (Math.Abs(px[i] - (int)(packed & 0xFF)) > 8) return false;
        if (Math.Abs(px[i + 1] - (int)((packed >> 8) & 0xFF)) > 8) return false;
        if (Math.Abs(px[i + 2] - (int)((packed >> 16) & 0xFF)) > 8) return false;
        return Math.Abs(px[i + 3] - (int)((packed >> 24) & 0xFF)) <= 8;
    }

    private static string Argb(uint packed)
        => $"#{(packed >> 24) & 0xFF:X2}{(packed >> 16) & 0xFF:X2}{(packed >> 8) & 0xFF:X2}{packed & 0xFF:X2}";

    /// <summary>取一个像素的 <c>#AARRGGBB</c>（越界给 <c>----</c>，别让人以为是黑色）。</summary>
    private static string Hex(byte[] px, int w, int h, int x, int y)
    {
        if (x < 0 || y < 0 || x >= w || y >= h) return "----";
        int i = (y * w + x) * 4;
        return $"#{px[i + 3]:X2}{px[i + 2]:X2}{px[i + 1]:X2}{px[i]:X2}";
    }
}
