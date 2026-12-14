using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using InputPlus.Core;
using InputPlus.Core.Glass;
using InputPlus.Core.Interop;
using InputPlus.Core.Windows;
using GdiBitmap = System.Drawing.Bitmap;
using GdiGraphics = System.Drawing.Graphics;
using GdiSize = System.Drawing.Size;

namespace InputPlus.UI.Windows;

/// <summary>
/// 亮度横条的**磨砂底**：抓卡片背后的桌面 → 高斯模糊 → 叠一层亮度层，
/// 产出一张可以直接铺在卡片上的位图。
///
/// ── 为什么必须自己合成，而不是调系统的亚克力 ─────────────────────
///
/// 用户的要求是「横条背景用 qbar 弹窗那套默认背景，也就是 Windows 自己的磨砂接口」。
/// 但横条的两个宿主**都是分层窗口**（per-pixel alpha）：
///   · <see cref="OsdWindow"/>：<c>AllowsTransparency=True</c> → WS_EX_LAYERED；
///   · <see cref="OsdBandSurface"/>：WS_EX_LAYERED + UpdateLayeredWindow（band 16）。
/// 而 <c>SetWindowCompositionAttribute(ACCENT_ENABLE_ACRYLICBLURBEHIND)</c> 和
/// <c>DWMWA_SYSTEMBACKDROP_TYPE</c> **在分层窗口上完全不生效**（QbarWindow 的构造函数
/// 注释里也记着这条：系统亚克力要求非分层窗口，和液态磨砂互斥）。
/// 于是这里按 Windows 亚克力**同一套配方**自己合成：
///
///   ① 背景：抓卡片背后的桌面像素；
///   ② 模糊：高斯模糊（系统那层是真·实时模糊，我们抓一次烘成静态的）；
///   ③ 亮度层：<see cref="ThinAcrylic.LuminosityColor"/> 压一层
///      <see cref="ThinAcrylic.LightLuminosity"/> / <see cref="ThinAcrylic.DarkLuminosity"/>。
/// 三个构成与 Thin Acrylic 完全一致（见 ThinAcrylic 的文件头），所以观感和 Qbar 面板同源；
/// 而颜色与浓度**直接读 ThinAcrylic 的常量**，不在这里另写一套数 —— 两处一旦各写一份，
/// 以后调材质必然只剩一边对。
///
/// ── 为什么可以缓存 ──────────────────────────────────────────────
///
/// 横条一次只活 ~2 秒，抓一帧就够；但图标补间期间每 16ms 就重渲一次整张卡片位图
/// （<c>OsdWindow.RepaintBandForIcon</c>），所以**绝不能每帧抓一次屏**。
/// 这里按「矩形 + 圆角 + 明暗 + 代次」缓存同一张冻结位图；
/// <see cref="EpochMs"/> 每过一段就换代次，于是"隔几分钟再按一次"不会复用旧背景
/// （桌面早就变了），而"连按两次"一定命中缓存。
///
/// ⚠ 抓屏的前提是**自己还没上屏**（见 OsdWindow 里调用点的注释），否则会把自己拍进去。
/// </summary>
internal static class OsdBackdrop
{
    /// <summary>
    /// 模糊半径（DIP）。Windows 亚克力的模糊在 100% 缩放下约 30 物理像素，
    /// 这里按 DIP 定义，物理像素 = 本值 × 缩放（200% 时正好 30px，观感与系统一致）。
    /// </summary>
    internal const double BlurRadiusDip = 15.0;

    /// <summary>
    /// 缓存代次的有效期（毫秒）。横条一次只活 ~2 秒，同一轮显示里所有重渲都该命中；
    /// 隔了几分钟再按一次就必须换一张（背后的桌面已经变了）。
    /// </summary>
    internal const int EpochMs = 1200;

    /// <summary>圆角半径的兜底下限（像素）：半径给 0 会让 PushClip 退化成方角。</summary>
    private const double MinRadiusPx = 0.5;

    /* 虚拟桌面度量（GetSystemMetrics 的索引）。抓屏贴到屏幕边上会抓到未定义内容，
     * 所以抓之前先夹一遍 —— 见 CopyScreen 的注释。 */
    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;

    /* ---- 缓存：单槽就够（横条同一时刻只有一种矩形 + 一种明暗） ---- */

    private static BitmapSource? _cached;
    private static bool _hasCache;
    private static (int X, int Y, int W, int H, int Radius, bool Dark, long Epoch) _cacheKey;
    private static long _epoch;
    private static long _epochAt;

    /// <summary>
    /// 仅供自检：替换抓屏实现。自检注入一张假位图，**不真抓屏**
    /// （CI / 无人值守 / 锁屏的机器上抓屏会失败，那样测的就不是渲染逻辑了）。
    /// 返回 null 表示"这次抓屏失败"，用来验证兜底路径。
    /// </summary>
    internal static Func<int, int, int, int, BitmapSource?>? CaptureOverrideForTest = null;

    /// <summary>
    /// 作废缓存。<see cref="OsdWindow"/> 在系统明暗切换时调它 ——
    /// 磨砂层是按旧明暗合成好的，不作废下一次按键还会贴旧图。
    /// </summary>
    internal static void Bust()
    {
        _cached = null;
        _hasCache = false;
        _epoch++;
        _epochAt = Environment.TickCount64;
    }

    /// <summary>
    /// 合成一张磨砂底。返回**已冻结**的位图，可以直接跨线程当画刷用；
    /// 抓屏被拒（锁屏 / 远程桌面 / DRM 全屏）、或任何合成异常一律返回 <c>null</c>，
    /// **不抛** —— 调用方据此退回原来的实心卡片色。
    ///
    /// 参数全部是**物理像素**：卡片在当前显示器上的真实矩形（不含四周的阴影余量），
    /// 圆角也按该显示器的缩放折算好了。缩放不必另传：卡片宽度是常量，
    /// 从 <paramref name="wPx"/> 反推即可（见 <see cref="ScaleOf"/>）。
    /// </summary>
    public static BitmapSource? TryRender(
        int xPx, int yPx, int wPx, int hPx, double radiusPx, bool dark)
    {
        if (wPx <= 0 || hPx <= 0) return null;

        double safeRadius = double.IsFinite(radiusPx) ? Math.Max(radiusPx, MinRadiusPx) : MinRadiusPx;
        int rPx = Math.Max(1, (int)Math.Round(safeRadius));

        RollEpoch(Environment.TickCount64);

        var key = (xPx, yPx, wPx, hPx, rPx, dark, _epoch);
        if (_hasCache && _cached != null && _cacheKey == key) return _cached;

        var clock = Stopwatch.StartNew();
        string where = $"{wPx}×{hPx}@{xPx},{yPx} 圆角{rPx}px {(dark ? "暗" : "亮")}";

        BitmapSource? made = null;
        try
        {
            made = Compose(xPx, yPx, wPx, hPx, rPx, dark);
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "亮度横条磨砂底：合成失败（" + where + "）");
        }

        if (made == null)
        {
            /* 失败不缓存：下一次按键还应该再试一次（锁屏解锁后就该好）。
             * 抓屏失败是**预期内**的情况（远程桌面/DRM），所以只 Warn 一行。 */
            CoreLog.Warn("亮度横条磨砂底：抓不到背后的画面，退回实心卡片色（" + where + "）");
            return null;
        }

        _cached = made;
        _cacheKey = key;
        _hasCache = true;

        CoreLog.Info("亮度横条磨砂底：合成完成 " + where + $"，{clock.Elapsed.TotalMilliseconds:F1}ms");
        return made;
    }

    /* ---------------- 亮度层（自检直接读这两个，不抄数字） ---------------- */

    /// <summary>
    /// 当前明暗下亮度层的**不透明度**：取 Windows 自己「瞬态表面」亚克力的那一组
    /// （浅 0.85 / 深 0.966，见 <see cref="ThinAcrylic.TransientVeilOpacity"/>）。
    ///
    /// 这里以前取的是 Files 的**薄亚克力**（亮 0.44 / 暗 0.64），那是应用内导航栏的配方，
    /// 比系统浮出层透得多 —— 2026-12-13 用户报「亮度横条跟音量横条颜色、透明度都不一致」，
    /// 根因就是拿错了配方。音量横条和亮度横条在 Windows 里属于同一类：瞬态浮出层。
    /// </summary>
    internal static double VeilOpacityForTest(bool dark) => ThinAcrylic.TransientVeilOpacity(dark);

    /// <summary>当前明暗下亮度层的 alpha 字节（0~255）。</summary>
    internal static byte VeilAlphaForTest(bool dark) =>
        (byte)Math.Clamp(Math.Round(VeilOpacityForTest(dark) * 255.0), 0, 255);

    /// <summary>仅供自检：当前缓存代次（换代会换图）。</summary>
    internal static long EpochForTest => _epoch;

    /* ---------------- 合成 ---------------- */

    /// <summary>
    /// 抓屏 → 模糊 → 裁剪 + 亮度层。任何一步拿不到东西就返回 null。
    /// </summary>
    private static BitmapSource? Compose(int xPx, int yPx, int wPx, int hPx, int rPx, bool dark)
    {
        double scale = ScaleOf(wPx);
        double blurPx = Math.Max(1.0, BlurRadiusDip * scale);

        /* 多抓一圈：模糊会把边缘往外"吸"半透明的像素进来，抓的范围若正好等于卡片，
         * 卡片四条边就会发虚（200% 下 30px 的模糊能把整条边吃掉）。
         * 多抓的宽度取模糊半径（再 +4 像素余量）。 */
        int pad = (int)Math.Ceiling(blurPx) + 4;
        int capX = xPx - pad;
        int capY = yPx - pad;
        int capW = wPx + pad * 2;
        int capH = hPx + pad * 2;

        if (!TryClampToDesktop(ref capX, ref capY, ref capW, ref capH)) return null;

        BitmapSource? shot = Capture(capX, capY, capW, capH);
        if (shot == null) return null;

        /* 第一层：把抓到的画面按"它相对卡片的位置"铺进去并模糊。
         * 用 RenderTransform 定位而不是 Arrange 的矩形 —— 位移走渲染变换，
         * 不受布局（Measure/Arrange）细节影响，负数偏移也能画到画布外再被裁掉。 */
        var blurred = new RenderTargetBitmap(wPx, hPx, 96, 96, PixelFormats.Pbgra32);

        var image = new Image
        {
            Source = shot,
            Stretch = Stretch.Fill,
            Width = capW,
            Height = capH,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Effect = new BlurEffect
            {
                Radius = blurPx,
                KernelType = KernelType.Gaussian,
                RenderingBias = RenderingBias.Quality,
            },
            RenderTransform = new TranslateTransform(capX - xPx, capY - yPx),
        };

        /* ClipToBounds=false：模糊之后的图会超出画布，靠 RenderTargetBitmap 自己的
         * 像素边界裁掉就够了；先裁再糊会得到"边缘发黑"的一圈。 */
        var stage = new Grid { Width = wPx, Height = hPx, ClipToBounds = false };
        stage.Children.Add(image);
        stage.Measure(new Size(wPx, hPx));
        stage.Arrange(new Rect(0, 0, wPx, hPx));
        stage.UpdateLayout();
        blurred.Render(stage);

        /* 第二层：圆角裁剪 + 亮度层。裁在这里而不是在 XAML 里做 ——
         * 贴到卡片（Border 的圆角 + 投影）之后，圆角外的像素必须是**全透明**的，
         * 否则卡片四个角会露出方块（分层窗口按像素 alpha 合成，一眼就能看见）。 */
        var result = new RenderTargetBitmap(wPx, hPx, 96, 96, PixelFormats.Pbgra32);
        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.PushClip(new RectangleGeometry(new Rect(0, 0, wPx, hPx), rPx, rPx));
            dc.DrawImage(blurred, new Rect(0, 0, wPx, hPx));

            Color veil = ThinAcrylic.TransientVeilColor(dark);
            byte alpha = VeilAlphaForTest(dark);
            var brush = new SolidColorBrush(Color.FromArgb(alpha, veil.R, veil.G, veil.B));
            brush.Freeze();
            dc.DrawRectangle(brush, null, new Rect(0, 0, wPx, hPx));
            dc.Pop();
        }

        result.Render(visual);
        result.Freeze();
        return result;
    }

    /// <summary>
    /// 抓屏。默认走 GDI 的 <c>CopyFromScreen</c>（和 RenderTools 的屏上截图同一条路，
    /// 它拿的是**合成后**的桌面像素，所以能透出窗口、壁纸、任务栏）。
    /// </summary>
    private static BitmapSource? Capture(int x, int y, int w, int h)
    {
        if (CaptureOverrideForTest != null) return CaptureOverrideForTest(x, y, w, h);

        IntPtr hbitmap = IntPtr.Zero;
        try
        {
            using var bmp = new GdiBitmap(w, h);
            using (var g = GdiGraphics.FromImage(bmp))
            {
                g.CopyFromScreen(x, y, 0, 0, new GdiSize(w, h));
            }

            hbitmap = bmp.GetHbitmap();
            if (hbitmap == IntPtr.Zero) return null;

            BitmapSource source = Imaging.CreateBitmapSourceFromHBitmap(
                hbitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "亮度横条磨砂底：CopyFromScreen");
            return null;
        }
        finally
        {
            // HBITMAP 是 GDI 对象，不释放就是每按一次亮度漏一张图
            if (hbitmap != IntPtr.Zero) NativeMethods.DeleteObject(hbitmap);
        }
    }

    /// <summary>
    /// 把抓屏矩形夹进虚拟桌面。夹不动（完全在屏幕外 / 读不到度量）返回 false。
    ///
    /// 为什么要夹：Card 贴着工作区底边，多抓的那一圈会伸到屏幕外；
    /// BitBlt 对屏幕外的部分是**未定义内容**（常见是黑的），模糊之后会在卡片边上
    /// 留一圈灰边。夹掉之后最多少抓几个像素，边缘仍然有真实画面兜着。
    /// </summary>
    private static bool TryClampToDesktop(ref int x, ref int y, ref int w, ref int h)
    {
        try
        {
            int vx = NativeMethods.GetSystemMetrics(SmXVirtualScreen);
            int vy = NativeMethods.GetSystemMetrics(SmYVirtualScreen);
            int vw = NativeMethods.GetSystemMetrics(SmCxVirtualScreen);
            int vh = NativeMethods.GetSystemMetrics(SmCyVirtualScreen);

            if (vw > 0 && vh > 0)
            {
                int left = Math.Max(x, vx);
                int top = Math.Max(y, vy);
                int right = Math.Min(x + w, vx + vw);
                int bottom = Math.Min(y + h, vy + vh);

                if (right - left > 0 && bottom - top > 0)
                {
                    x = left;
                    y = top;
                    w = right - left;
                    h = bottom - top;
                    return true;
                }
            }
            else
            {
                // 拿不到虚拟桌面度量（极少见）：不夹，按原矩形抓
                return true;
            }
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "亮度横条磨砂底：读取虚拟桌面度量");
            return true;
        }

        return false;
    }

    /// <summary>
    /// 从卡片像素宽度反推当前显示器的缩放。卡片宽度是
    /// <see cref="OsdPlacement.CardWidthDip"/>，所以 scale = wPx / 192 ——
    /// 这样模糊半径也能跟着缩放走（200% 的屏上模糊半径是 100% 的两倍像素）。
    /// </summary>
    private static double ScaleOf(int wPx) =>
        OsdPlacement.EffectiveScale(wPx / OsdPlacement.CardWidthDip);

    /// <summary>缓存代次：每 <see cref="EpochMs"/> 换一代，过期的图就不再复用。</summary>
    private static void RollEpoch(long now)
    {
        if (_epochAt != 0 && now - _epochAt < EpochMs) return;
        _epochAt = now;
        _epoch++;
    }
}
