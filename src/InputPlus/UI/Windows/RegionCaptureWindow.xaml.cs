using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using InputPlus.Core;
using InputPlus.Core.Icons;
using InputPlus.Core.Qa;

/* System.Drawing 与 System.Windows 各有一个 Point / Size，两边都要用
 * （截屏走 Drawing，命中测试与 PointToScreen 走 WPF）—— 显式别名，
 * 免得每个使用点都写全名。 */
using Point = System.Windows.Point;
using Size = System.Drawing.Size;
/* 多了一个 using System.Windows.Media（手柄/底图用的画刷与几何），
 * 于是 PixelFormat 也有两份（Drawing.Imaging 与 Media）。截屏这条链路一律用
 * Drawing 那份 —— 显式指死，免得每个使用点都写全名。 */
using PixelFormat = System.Drawing.Imaging.PixelFormat;
/* System.Drawing.Rectangle（裁剪用）与 System.Windows.Shapes.Rectangle（手柄用）
 * 同名。不 using Shapes，只给手柄那个起个别名 —— 这样 CropToPng / RectPxFromBox
 * 里那些 Rectangle 保持原样，一行都不用改。 */
using WpfRectangle = System.Windows.Shapes.Rectangle;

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

    /// <summary>
    /// 这块区域要拿去做什么。
    ///
    /// 以前不存在这个字段 —— 用途由"是谁调用的"决定（<c>RunOcr</c> 里框完就识别）。
    /// 打开「框选后可调整」之后，用户能在选区上**临时换用途**，
    /// 于是"要做什么"必须跟着截图一起交回去；否则调用方仍按老用途执行，
    /// 症状是"我明明点了翻译，它去识别了"。
    /// </summary>
    public RegionAction Action { get; init; } = RegionAction.Ocr;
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
///
/// ## 两个阶段（「框选后可调整」打开时才有第二个）
///
/// <code>
///   按下 ──拖──▶ 松手
///                  ├─ 调整关（出厂）：立刻按预设动作执行 —— 与升级前完全一致
///                  └─ 调整开：停在选区上，四角/四边出拖角手柄，旁边浮出动作条
///                              │  拖角改大小、拖内部平移、点按钮换用途
///                              └─ 双击或回车 ──▶ 执行
/// </code>
///
/// 默认关（Quick Achieve 的 <c>s-regionAdjust</c> 出厂也是 false）：用户从横条点「识别」
/// 就是只想识别，框完再问一遍"你要哪个"属于多此一问。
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

    /// <summary>用户框出来的那一块。null = 取消。</summary>
    public RegionCaptureResult? Result { get; private set; }

    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    /// <summary>太小的框当取消处理：8×8 以下基本是误触（单击而不是拖）。</summary>
    private const int MinSidePx = 8;

    // ── 框选状态 ──

    /// <summary>框完要不要停下来给"调整 / 换用途"（配置项 <c>BarSettings.RegionAdjust</c>）。</summary>
    private readonly bool _allowAdjust;

    /// <summary>这次框选**本来**要做什么（从哪个入口进来的）。双击/回车默认执行它。</summary>
    private readonly RegionAction _preset;

    /// <summary>当前选区（DIP）。**唯一真值** —— 绘制、命中、裁剪全由它派生。</summary>
    private RegionBox _box;

    /// <summary>
    /// 按下那一刻的选区快照。拖动时以它为基准算，而不是在 <see cref="_box"/> 上累加 ——
    /// 累加会让舍入误差越积越多，而且"拖出去再拖回来"回不到原位。
    /// </summary>
    private RegionBox _boxAtStart;

    /// <summary>按下那一刻的指针位置。</summary>
    private Point _press;

    /// <summary>这一拖在干什么。<see cref="RegionHandle.New"/> = 正在拉一个新框。</summary>
    private RegionHandle _handle = RegionHandle.New;

    /// <summary>是否处于"框好了、还没执行"的阶段。</summary>
    private bool _adjusting;

    /// <summary>动作条上高亮的那个（= 双击/回车会执行的那个）。</summary>
    private RegionAction _action;

    private RegionCaptureWindow(bool allowAdjust, RegionAction preset, bool demo)
    {
        InitializeComponent();
        /* 关键：先全透明。见类注释"先截屏，再显示遮罩"。 */
        Opacity = 0;
        _allowAdjust = allowAdjust;
        _preset = preset;
        _action = preset;
        /* 出图模式不截屏：--region-adjust-shot 只把调整态画出来，
         * 真去 CopyFromScreen 在这台机器上会被安全策略挡掉。 */
        if (!demo) Loaded += OnLoaded;
        PreviewKeyDown += OnKeyDown;
    }

    /// <summary>
    /// 弹出来让用户框选。取消返回 null（**不抛异常、不弹对话框**）——
    /// 用户按 Esc 是他的权利，不该因此看到一条错误。
    /// </summary>
    /// <param name="allowAdjust">框完是否停下来给调整/换用途。</param>
    /// <param name="preset">这次框选本来的用途（动作条默认高亮它）。</param>
    public static RegionCaptureResult? Capture(bool allowAdjust, RegionAction preset)
    {
        var win = new RegionCaptureWindow(allowAdjust, preset, demo: false);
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

    /// <summary>出图模式用：不截屏、直接给一张假底图，把调整态摆出来。</summary>
    internal static RegionCaptureWindow CreateForShot() => new(true, RegionAction.Ocr, demo: true);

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
            return;
        }

        /* 回车 = 执行高亮的那个动作。只在"停下来"的阶段有意义 ——
         * 拖框途中按回车什么也不该发生（选区还没定）。 */
        if (e.Key == Key.Enter && _adjusting)
        {
            e.Handled = true;
            Commit(_action);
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
        Point p = e.GetPosition(this);

        RegionHandle hit = RegionGeometry.HitTest(_box, p.X, p.Y, _adjusting);

        /* 双击执行：手已经停在选区上了，这一下几乎是零成本 ——
         * 比"移动鼠标去找动作条按钮"快，也比按回车自然（纯鼠标）。
         * 空白处双击**不执行**（那是"重新框一块"的意思）。 */
        if (e.ClickCount == 2 && _adjusting && hit != RegionHandle.New)
        {
            CoreLog.Info("框选：双击执行 " + RegionActions.Describe(_action));
            Commit(_action);
            return;
        }

        _press = p;
        _boxAtStart = _box;
        _handle = hit;

        if (hit == RegionHandle.New)
        {
            /* 在空白处按下 = 重新框一块。先把上一块的调整界面收掉，
             * 否则手柄会跟着新框一起动，看着像"框还会分身"。 */
            _adjusting = false;
            SetAdjustUiVisible(false);
            _box = RegionBox.FromPoints(p.X, p.Y, p.X, p.Y);
        }

        HintBadge.Visibility = Visibility.Collapsed;
        CaptureMouse();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Point p = e.GetPosition(this);

        if (IsMouseCaptured && e.LeftButton == MouseButtonState.Pressed)
        {
            if (_handle == RegionHandle.New)
            {
                _box = RegionBox.FromPoints(_press.X, _press.Y, p.X, p.Y)
                              .Clamp(ActualWidth, ActualHeight);
            }
            else
            {
                _box = RegionGeometry.Drag(_boxAtStart, _handle, p.X - _press.X, p.Y - _press.Y,
                                           ActualWidth, ActualHeight);
                _box = RegionGeometry.Snap(_box, _handle, ActualWidth, ActualHeight);
            }
            Paint();
            return;
        }

        /* 没按住时只更新指针形状：让人在按下之前就知道"这里能拖角"。
         * 调整阶段以外永远是十字 —— 那时候没有手柄可抓。 */
        Cursor = CursorFor(RegionGeometry.HitTest(_box, p.X, p.Y, _adjusting));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (IsMouseCaptured) ReleaseMouseCapture();

        if (_handle == RegionHandle.New)
        {
            FinishNewBox();
            return;
        }

        // 松手 = 结束这次移动/改大小，仍留在调整阶段
        CoreLog.Info($"框选调整：{_handle} → {_box}");
        _handle = RegionHandle.New;
        Paint();
    }

    /// <summary>刚拉完一个新框：判太小 / 决定"停下调整"还是"立刻执行"。</summary>
    private void FinishNewBox()
    {
        if (_box.W < RegionGeometry.MinSide || _box.H < RegionGeometry.MinSide)
        {
            /* 框太小：当误触（用户只是点了一下）。**不弹提示**，直接取消 ——
             * 他本意大概是想点别处，冒一个红框只会更困惑。 */
            CoreLog.Info($"框选太小（{_box.W:0.#}×{_box.H:0.#}），按取消处理");
            Cancel();
            return;
        }

        if (!_allowAdjust)
        {
            /* 出厂路径：与升级前逐字一致 —— 框完立刻执行，不出现手柄、不出现动作条。 */
            Commit(_preset);
            return;
        }

        EnterAdjust();
    }

    /// <summary>进入"框好了、还能调"的阶段：出手柄、出动作条。</summary>
    private void EnterAdjust()
    {
        _adjusting = true;
        _action = _preset;
        _handle = RegionHandle.New;
        BuildActionBar();
        SetAdjustUiVisible(true);
        HintBadge.Visibility = Visibility.Collapsed;
        Paint();
        CoreLog.Info($"框选调整开始：{_box} / 默认动作 {RegionActions.Describe(_action)}");
    }

    private void SetAdjustUiVisible(bool visible)
    {
        HandleLayer.Visibility = visible && RegionGeometry.ShowHandles(_box)
            ? Visibility.Visible : Visibility.Collapsed;
        ActionBar.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonUp(e);
        Cancel();
    }

    /// <summary>执行：把这块区域按 <paramref name="action"/> 交给调用方。</summary>
    private void Commit(RegionAction action)
    {
        try
        {
            Rectangle rect = RectPxFromBox();
            if (rect.Width < MinSidePx || rect.Height < MinSidePx)
            {
                CoreLog.Info($"框选太小（{rect.Width}×{rect.Height}），按取消处理");
                Cancel();
                return;
            }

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
                Action = action,
            };
            CoreLog.Info($"框选完成：{rect.Width}×{rect.Height} px / {RegionActions.Describe(action)}"
                         + $" / PNG {png.Length} 字节");
        }
        catch (Exception ex)
        {
            CoreLog.Error("裁剪框选区域失败", ex);
            Result = null;
        }
        Close();
    }

    // ── 绘制 ──

    /// <summary>把当前 <see cref="_box"/> 画出来：选区框、尺寸气泡、手柄、动作条。</summary>
    private void Paint()
    {
        bool hasArea = !_box.IsEmpty;

        Selection.Visibility = hasArea ? Visibility.Visible : Visibility.Collapsed;
        SizeBadge.Visibility = hasArea ? Visibility.Visible : Visibility.Collapsed;
        if (!hasArea)
        {
            HandleLayer.Visibility = Visibility.Collapsed;
            return;
        }

        Selection.Width = _box.W;
        Selection.Height = _box.H;
        /* 父容器是 Grid，Grid 不认 Canvas.SetLeft/SetTop。把对齐方式设成 Left/Top 之后，
         * Margin 就等价于"距父容器左上角多少" —— 这是 Grid 里做绝对定位最省事的一招。 */
        Selection.HorizontalAlignment = HorizontalAlignment.Left;
        Selection.VerticalAlignment = VerticalAlignment.Top;
        Selection.Margin = new Thickness(_box.X, _box.Y, 0, 0);

        SizeText.Text = $"{Math.Round(_box.W)} × {Math.Round(_box.H)}";
        double badgeW = 96;
        double bx = Math.Min(Math.Max(4, _box.Right - badgeW), Math.Max(4, ActualWidth - badgeW - 4));
        /* 气泡默认贴选区**下方**（不挡框里的内容）。但调整阶段下方已经让给动作条了 ——
         * 两个都固定在 Bottom+6 会直接叠在一起（出图里能看见气泡压在动作条右半边），
         * 所以调整阶段翻到**上方**；上方顶到屏幕边时退回框内左上角。 */
        double by;
        if (_adjusting)
        {
            by = _box.Y - 26;
            if (by < 4) by = _box.Y + 6;
        }
        else
        {
            by = _box.Bottom + 6;
            if (by > ActualHeight - 30) by = Math.Max(4, _box.Y - 28);
        }
        SizeBadge.HorizontalAlignment = HorizontalAlignment.Left;
        SizeBadge.VerticalAlignment = VerticalAlignment.Top;
        SizeBadge.Margin = new Thickness(bx, by, 0, 0);

        PaintHandles();
        PaintActionBar();
    }

    private void PaintHandles()
    {
        if (!_adjusting || !RegionGeometry.ShowHandles(_box))
        {
            HandleLayer.Visibility = Visibility.Collapsed;
            return;
        }

        HandleLayer.Visibility = Visibility.Visible;
        Place(HandleNW, RegionHandle.NW);
        Place(HandleN, RegionHandle.N);
        Place(HandleNE, RegionHandle.NE);
        Place(HandleW, RegionHandle.W);
        Place(HandleE, RegionHandle.E);
        Place(HandleSW, RegionHandle.SW);
        Place(HandleS, RegionHandle.S);
        Place(HandleSE, RegionHandle.SE);

        void Place(WpfRectangle el, RegionHandle h)
        {
            (double x, double y) = RegionGeometry.HandleCenter(_box, h);
            Canvas.SetLeft(el, x - el.Width / 2);
            Canvas.SetTop(el, y - el.Height / 2);
        }
    }

    private void PaintActionBar()
    {
        if (!_adjusting)
        {
            ActionBar.Visibility = Visibility.Collapsed;
            return;
        }

        ActionBar.Visibility = Visibility.Visible;
        /* ★ 量尺寸之前必须先把 Margin 清零：**DesiredSize 是含 Margin 的**。
         * 第一次 Paint 把 Margin 设成 (200,394)，第二次 Measure 量出来的高度就成了
         * 30+394 —— 于是"下面放不下"被误判成立，动作条翻到上方又被夹到 y=4，
         * 整条贴在屏幕顶上（出图一次就抓到了：蓝按钮的 bbox 在 y≈18）。
         * 这个坑只有"同一个元素反复 Measure"才会显形，第一次画永远是对的。 */
        ActionBar.Margin = new Thickness(0);
        ActionBar.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        System.Windows.Size want = ActionBar.DesiredSize;

        /* 默认贴选区下方；下面放不下就翻到上方 —— 贴着选区，用户才看得出
         * "这条动作是给这块区域用的"；固定贴屏幕底边就和选区脱钩了。 */
        double x = Math.Clamp(_box.X, 4, Math.Max(4, ActualWidth - want.Width - 4));
        double y = _box.Bottom + 10;
        if (y + want.Height > ActualHeight - 4) y = Math.Max(4, _box.Y - want.Height - 10);

        ActionBar.HorizontalAlignment = HorizontalAlignment.Left;
        ActionBar.VerticalAlignment = VerticalAlignment.Top;
        ActionBar.Margin = new Thickness(x, y, 0, 0);
    }

    /// <summary>动作条只建一次；之后只改高亮与提示文案（见 <see cref="HighlightAction"/>）。</summary>
    private void BuildActionBar()
    {
        if (ActionButtons.Children.Count == 0)
        {
            foreach (RegionAction a in RegionActions.All)
            {
                var btn = new Button
                {
                    Content = RegionActions.Describe(a),
                    Tag = a,
                    Style = (Style)FindResource("RegionActionButton"),
                };
                btn.Click += OnActionClick;
                ActionButtons.Children.Add(btn);
            }
        }
        HighlightAction();
    }

    private void OnActionClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is RegionAction a)
        {
            _action = a;
            HighlightAction();
            Commit(a);
        }
    }

    /// <summary>
    /// 高亮"双击/回车会执行的那一个"，并把它的名字写进提示。
    /// 不写清楚的话，用户点过别的按钮之后就会以为双击还是原来那个。
    /// </summary>
    private void HighlightAction()
    {
        foreach (object child in ActionButtons.Children)
        {
            if (child is not Button b || b.Tag is not RegionAction a) continue;
            b.Style = (Style)FindResource(a == _action ? "RegionActionButtonOn" : "RegionActionButton");
        }
        ActionHint.Text = $"拖角调整 · 双击{RegionActions.Describe(_action)} · Esc 取消";
    }

    private static Cursor CursorFor(RegionHandle h) => h switch
    {
        RegionHandle.NW or RegionHandle.SE => Cursors.SizeNWSE,
        RegionHandle.NE or RegionHandle.SW => Cursors.SizeNESW,
        RegionHandle.N or RegionHandle.S => Cursors.SizeNS,
        RegionHandle.E or RegionHandle.W => Cursors.SizeWE,
        RegionHandle.Move => Cursors.SizeAll,
        _ => Cursors.Cross,
    };

    /// <summary>
    /// 当前选区在**截屏位图**里的矩形（物理像素）。
    ///
    /// 用 <c>PointToScreen</c> 换算而不是"DP 值 × scale"：前者走的是窗口自己的
    /// 变换链（含 <c>Left/Top</c> 的 DIP 取整、每监视器 DPI），后者只要有一处
    /// 舍入不同就会差 1~2 px；而 <c>PointToScreen</c> 给的本来就是物理像素，
    /// 减掉虚拟屏原点就是位图坐标 —— 多屏负坐标也因此天然正确。
    /// </summary>
    private Rectangle RectPxFromBox()
    {
        Point a = PointToScreen(new Point(_box.X, _box.Y));
        Point b = PointToScreen(new Point(_box.Right, _box.Bottom));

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

    /// <summary>结构化描述（日志 / 出图取证用，不看图也能复核）。</summary>
    internal string Describe()
        => $"可调={(_allowAdjust ? "是" : "否")} / 阶段={(_adjusting ? "adjust" : "box")}"
           + $" / 选区={_box} / 手柄={(_adjusting && RegionGeometry.ShowHandles(_box) ? "显示" : "隐藏")}"
           + $" / 动作={RegionActions.Describe(_action)}";

    // ── 出图模式 ──

    /// <summary>
    /// <c>--region-adjust-shot</c> 用：给一张假底图 + 一个演示选区，把调整态摆出来。
    /// 不截屏（这台机器上截屏会被安全策略挡掉），也不铺满屏幕。
    /// </summary>
    internal void PaintDemo()
    {
        Backdrop.Source = DemoBackdrop();
        Opacity = 1;
        _box = new RegionBox(ActualWidth * 0.20, ActualHeight * 0.24,
                             ActualWidth * 0.48, ActualHeight * 0.36);
        EnterAdjust();
        /* 手柄与动作条的位置依赖 ActualWidth —— 摆完再画一遍，
         * 免得第一帧用 0 宽度算出贴边的位置。 */
        Paint();
    }

    private static ImageSource DemoBackdrop()
    {
        var g = new DrawingGroup();

        void Box(System.Windows.Media.Brush brush, Rect rect, double radius = 0)
            => g.Children.Add(new GeometryDrawing(
                brush, null, new RectangleGeometry(rect, radius, radius)));

        g.Children.Add(new GeometryDrawing(
            new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x18, 0x1B, 0x21)), null,
            new RectangleGeometry(new Rect(0, 0, 1000, 640))));

        Box(new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x22, 0x27, 0x30)), new Rect(0, 0, 1000, 56));
        Box(new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2C, 0x33, 0x3E)), new Rect(70, 110, 520, 310), 12);
        for (int i = 0; i < 5; i++)
        {
            Box(new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3E, 0x47, 0x55)),
                new Rect(100, 148 + i * 46, 450 - i * 44, 14), 7);
        }
        Box(new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2C, 0x33, 0x3E)), new Rect(640, 110, 290, 310), 12);
        for (int i = 0; i < 6; i++)
        {
            Box(new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3E, 0x47, 0x55)),
                new Rect(668, 142 + i * 40, 230 - (i % 3) * 36, 12), 6);
        }

        var img = new DrawingImage(g);
        img.Freeze();
        return img;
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
