using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using InputPlus.Core;
using InputPlus.Core.Icons;

/* System.Drawing 与 System.Windows 各有一个 Point / Size，两边都要用
 * （截屏走 Drawing，命中测试与 PointToScreen 走 WPF）—— 显式别名，
 * 免得每个使用点都写全名。 */
using Point = System.Windows.Point;
using Size = System.Drawing.Size;

namespace InputPlus.UI.Windows;

/// <summary>框选的结果：位图 + 它的 PNG 字节（两个都给，是因为两个消费者要的东西不同）。</summary>
public sealed class RegionCaptureResult
{
    /// <summary>裁出来的图（已 Freeze，可以跨线程）。</summary>
    public BitmapSource? Image { get; init; }

    /// <summary>PNG 字节 —— 直接喂 <c>ipqa_ocr</c> / <c>ipqa_imgsearch</c>。</summary>
    public byte[] Png { get; init; } = Array.Empty<byte>();

    /// <summary>物理像素宽高。</summary>
    public int Width { get; init; }
    public int Height { get; init; }
}

/// <summary>
/// 框选截图：全屏铺一层"已截好的静帧 + 45% 黑遮罩"，让用户拖出一个矩形，
/// 最后把那一块裁出来交给 OCR / 识图。
///
/// ## 必须遵守的顺序（反了就是经典 bug）
///
/// **先截屏，再显示遮罩。** 先显遮罩再截，拍到的就是自己那层灰 ——
/// 结果是一张"整体偏黑"的图，OCR 效果断崖式下降，而用户只会觉得"这识别怎么这么差"。
/// 这里的具体做法是窗口一开始 <see cref="UIElement.Opacity"/> = 0：
/// 窗口存在（因此 HWND 已建、每监视器 DPI 已知、可以用 <c>PointToScreen</c> 换算），
/// 但 DWM 合成出来是全透明，<c>CopyFromScreen</c> 拍不到它。
///
/// ## 为什么不显示窗口再截"实时桌面"
///
/// 窗口自己盖住桌面之后，"后面"的实时桌面已经被我们遮住了。只有抓一份静帧当底图，
/// 用户才能看清他要框的东西。
///
/// ## 与横条窗口正好相反的一条
///
/// 横条是 <c>WS_EX_NOACTIVATE</c>（绝不抢焦点）；这个窗口**必须能拿键盘焦点** ——
/// 用户是主动从横条点进来的，Esc 要能取消、框选时键盘不该漏到别的窗口上。
/// 所以它 <c>ShowActivated</c>（默认 true），并且是模态 <c>ShowDialog</c>。
/// </summary>
public partial class RegionCaptureWindow : Window
{
    /// <summary>物理像素的虚拟屏原点与尺寸（<c>SM_XVIRTUALSCREEN</c> 那一组）。</summary>
    private int _vx;
    private int _vy;
    private int _vw;
    private int _vh;

    /// <summary>整屏静帧（物理像素）。裁剪直接在这一张上做。</summary>
    private Bitmap? _frame;

    private bool _dragging;
    private Point _startDip;

    /// <summary>用户框出来的那一块。null = 取消。</summary>
    public RegionCaptureResult? Result { get; private set; }

    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    /// <summary>太小的框当取消处理：8×8 以下基本是误触（单击而不是拖）。</summary>
    private const int MinSidePx = 8;

    private RegionCaptureWindow()
    {
        InitializeComponent();
        /* 关键：先全透明。见类注释"先截屏，再显示遮罩"。 */
        Opacity = 0;
        Loaded += OnLoaded;
        PreviewKeyDown += OnKeyDown;
    }

    /// <summary>
    /// 弹出来让用户框选。取消返回 null（**不抛异常、不弹对话框**）——
    /// 用户按 Esc 是他的权利，不该因此看到一条错误。
    /// </summary>
    public static RegionCaptureResult? Capture()
    {
        var win = new RegionCaptureWindow();
        try
        {
            win.ShowDialog();
            return win.Result;
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "框选截图");
            return null;
        }
        finally
        {
            try { win.Close(); } catch { /* 已经关了 */ }
            win.DisposeFrame();
        }
    }

    // ── 截屏 ──

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            SyncBounds();          // 有了 HWND，此时拿到的是这块屏的真实 DPI
            if (!CaptureScreen())
            {
                /* 截不到屏（远程桌面断连、UAC 安全桌面）就静默取消：
                 * 弹一个"截图失败"的对话框在这里毫无帮助，用户只想让它消失。 */
                Close();
                return;
            }

            Backdrop.Source = ToBitmapSource(_frame!);
            Opacity = 1;
            Activate();
            Focus();
        }
        catch (Exception ex)
        {
            CoreLog.Error("框选截图初始化失败", ex);
            Close();
        }
    }

    /// <summary>
    /// 把窗口铺满整个虚拟屏。
    ///
    /// 尺寸按**物理像素**的虚拟屏算，再除以本窗口的 DPI —— 不直接用
    /// <c>SystemParameters.VirtualScreen*</c> 那组 DIP：混合 DPI（主屏 100% + 副屏 200%）
    /// 下它是按主屏折算的，拿它当 DIP 尺寸会让窗口只覆盖到副屏的一半，
    /// 用户框到副屏边缘时选区直接被切掉。这个坑与 <c>GestureOverlayWindow.SyncBounds</c>
    /// 是同一个，写法也照抄。
    /// </summary>
    private void SyncBounds()
    {
        _vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
        _vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        _vw = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        _vh = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        if (_vw < 1 || _vh < 1)
        {
            /* 拿不到物理尺寸（极少见）：退回 DIP 那组，至少能覆盖主屏。 */
            _vx = (int)SystemParameters.VirtualScreenLeft;
            _vy = (int)SystemParameters.VirtualScreenTop;
            _vw = Math.Max(1, (int)SystemParameters.PrimaryScreenWidth);
            _vh = Math.Max(1, (int)SystemParameters.PrimaryScreenHeight);
        }

        double scale = DpiScale();
        Left = _vx / scale;
        Top = _vy / scale;
        Width = _vw / scale;
        Height = _vh / scale;
    }

    private double DpiScale()
    {
        try
        {
            if (PresentationSource.FromVisual(this) != null) return VisualTreeHelperSafeDpi();
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "取框选窗 DPI"); }
        double s = ShellIcons.SystemDpiScale();
        return s <= 0 || double.IsNaN(s) ? 1.0 : s;
    }

    private double VisualTreeHelperSafeDpi()
        => System.Windows.Media.VisualTreeHelper.GetDpi(this).DpiScaleX;

    /// <summary>
    /// 抓一份整虚拟屏的静帧（物理像素）。失败返回 false（不抛）。
    /// </summary>
    private bool CaptureScreen()
    {
        try
        {
            var bmp = new Bitmap(_vw, _vh, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(_vx, _vy, 0, 0, new Size(_vw, _vh), CopyPixelOperation.SourceCopy);
            }
            _frame = bmp;
            return true;
        }
        catch (Exception ex)
        {
            CoreLog.Error("截取全屏静帧失败", ex);
            return false;
        }
    }

    /// <summary>System.Drawing.Bitmap → 冻结的 WPF 位图。走 PNG 往返，保证像素格式一致。</summary>
    private static BitmapSource? ToBitmapSource(Bitmap bmp)
    {
        try
        {
            using var ms = new MemoryStream();
            bmp.Save(ms, ImageFormat.Png);
            ms.Position = 0;
            /* OnLoad 是必须的：不加的话 BitmapFrame 会延迟解码，
             * 等它真画的时候 ms 已经 Dispose 了。 */
            var frame = BitmapFrame.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            frame.Freeze();
            return frame;
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "转换截屏位图");
            return null;
        }
    }

    /// <summary>
    /// 把一张 <c>System.Drawing.Bitmap</c> 的指定区域裁出来并编码成 PNG。
    /// 裁剪与编码只有这一份实现，界面路径与 <c>--region-shot</c> 都走它。
    /// </summary>
    internal static byte[] CropToPng(Bitmap frame, Rectangle rect)
    {
        using Bitmap cropped = frame.Clone(rect, PixelFormat.Format32bppArgb);
        using var ms = new MemoryStream();
        cropped.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    /// <summary>
    /// <c>--region-shot x y w h 输出.png</c> 的实现：不弹窗，抓主屏上的一块写文件。
    ///
    /// 为什么需要它：系统级截屏在验收环境里会被安全策略挡掉，而
    /// "截屏 → 裁剪 → PNG 编码"这条链路的 DPI 换算是最容易错的一环
    /// （错的症状是"150% 缩放的屏上裁出来的框偏一半"），必须能自证。
    /// </summary>
    internal static bool ShotRectToFile(int x, int y, int w, int h, string path, out string detail)
    {
        detail = "";
        try
        {
            if (w <= 0 || h <= 0) { detail = "宽高必须为正"; return false; }

            using var frame = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(frame))
            {
                g.CopyFromScreen(x, y, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);
            }

            byte[] png = CropToPng(frame, new Rectangle(0, 0, w, h));
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(path, png);

            detail = $"{w}×{h} px → {png.Length} 字节";
            return true;
        }
        catch (Exception ex)
        {
            detail = ex.Message;
            CoreLog.Error("--region-shot 失败", ex);
            return false;
        }
    }

    // ── 框选交互 ──

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Cancel();
        }
    }

    private void Cancel()
    {
        Result = null;
        try { Close(); } catch (Exception ex) { CoreLog.Swallow(ex, "关闭框选窗"); }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        _dragging = true;
        _startDip = e.GetPosition(this);
        HintBadge.Visibility = Visibility.Collapsed;
        Selection.Visibility = Visibility.Visible;
        SizeBadge.Visibility = Visibility.Visible;
        UpdateSelection(_startDip, _startDip);
        CaptureMouse();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_dragging) return;
        UpdateSelection(_startDip, e.GetPosition(this));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!_dragging) return;
        _dragging = false;
        ReleaseMouseCapture();

        Rectangle rect = CurrentRectPx();
        if (rect.Width < MinSidePx || rect.Height < MinSidePx)
        {
            /* 框太小：当误触（用户只是点了一下）。**不弹提示**，直接取消 —— 
             * 他本意大概是想点别处，冒一个红框只会更困惑。 */
            CoreLog.Info($"框选太小（{rect.Width}×{rect.Height}），按取消处理");
            Cancel();
            return;
        }

        try
        {
            byte[] png = CropToPng(_frame!, rect);
            using var ms = new MemoryStream(png, writable: false);
            var img = BitmapFrame.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            img.Freeze();
            Result = new RegionCaptureResult
            {
                Image = img,
                Png = png,
                Width = rect.Width,
                Height = rect.Height,
            };
            CoreLog.Info($"框选完成：{rect.Width}×{rect.Height} px / PNG {png.Length} 字节");
        }
        catch (Exception ex)
        {
            CoreLog.Error("裁剪框选区域失败", ex);
            Result = null;
        }
        Close();
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonUp(e);
        Cancel();
    }

    /// <summary>把 DIP 选区画出来（顺带更新尺寸气泡、把气泡夹在窗口内）。</summary>
    private void UpdateSelection(Point a, Point b)
    {
        var rect = new Rect(
            Math.Min(a.X, b.X), Math.Min(a.Y, b.Y),
            Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));

        Selection.Width = rect.Width;
        Selection.Height = rect.Height;
        /* 父容器是 Grid，Grid 不认 Canvas.SetLeft/SetTop。把对齐方式设成 Left/Top 之后，
         * Margin 就等价于"距父容器左上角多少" —— 这是 Grid 里做绝对定位最省事的一招。 */
        Selection.HorizontalAlignment = HorizontalAlignment.Left;
        Selection.VerticalAlignment = VerticalAlignment.Top;
        Selection.Margin = new Thickness(rect.Left, rect.Top, 0, 0);

        SizeText.Text = $"{Math.Round(rect.Width)} × {Math.Round(rect.Height)}";
        double badgeW = 96;
        double bx = Math.Min(Math.Max(4, rect.Right - badgeW), Math.Max(4, ActualWidth - badgeW - 4));
        double by = rect.Bottom + 6;
        if (by > ActualHeight - 30) by = Math.Max(4, rect.Top - 28);
        SizeBadge.HorizontalAlignment = HorizontalAlignment.Left;
        SizeBadge.VerticalAlignment = VerticalAlignment.Top;
        SizeBadge.Margin = new Thickness(bx, by, 0, 0);
    }

    /// <summary>
    /// 当前选区在**截屏位图**里的矩形（物理像素）。
    ///
    /// 用 <c>PointToScreen</c> 换算而不是"DP 值 × scale"：前者走的是窗口自己的
    /// 变换链（含 <c>Left/Top</c> 的 DIP 取整、每监视器 DPI），后者只要有一处
    /// 舍入不同就会差 1~2 px；而 <c>PointToScreen</c> 给的本来就是物理像素，
    /// 减掉虚拟屏原点就是位图坐标 —— 多屏负坐标也因此天然正确。
    /// </summary>
    private Rectangle CurrentRectPx()
    {
        Point a = PointToScreen(_startDip);
        Point b = PointToScreen(Mouse.GetPosition(this));

        int x1 = (int)Math.Round(Math.Min(a.X, b.X)) - _vx;
        int y1 = (int)Math.Round(Math.Min(a.Y, b.Y)) - _vy;
        int x2 = (int)Math.Round(Math.Max(a.X, b.X)) - _vx;
        int y2 = (int)Math.Round(Math.Max(a.Y, b.Y)) - _vy;

        // 夹进位图范围：拖到屏幕外时 PointToScreen 会给越界值。
        x1 = Math.Clamp(x1, 0, Math.Max(0, _vw - 1));
        y1 = Math.Clamp(y1, 0, Math.Max(0, _vh - 1));
        x2 = Math.Clamp(x2, x1 + 1, Math.Max(x1 + 1, _vw));
        y2 = Math.Clamp(y2, y1 + 1, Math.Max(y1 + 1, _vh));

        return new Rectangle(x1, y1, x2 - x1, y2 - y1);
    }

    private void DisposeFrame()
    {
        try { _frame?.Dispose(); } catch (Exception ex) { CoreLog.Swallow(ex, "释放截屏位图"); }
        _frame = null;
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        /* 整屏静帧是几千×几千的 32bpp 位图（4K 屏约 33 MB）。
         * 不显式 Dispose 就要等 GC —— 而"截一次图内存涨 33MB、迟迟不落"
         * 是用户会真的去任务管理器看的。 */
        DisposeFrame();
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
}
