using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using InputPlus.Core.Gestures;
using InputPlus.Core.Localization;
using InputPlus.Core.Settings;
using InputPlus.UI.Theme;
using BezierSegment = InputPlus.Gestures.BezierSegment;
using GestureTrailBuilder = InputPlus.Gestures.GestureTrailBuilder;
using Vec2 = InputPlus.Gestures.Vec2;

namespace InputPlus.UI.Windows;

/// <summary>
/// 手势轨迹覆盖层：铺满**一台显示器**的一张透明画布。
///
/// ★ TD-08（混合 DPI）：以前它铺满整个虚拟屏幕，靠 <c>GetSystemMetrics(SM_*VIRTUALSCREEN)</c>
/// 算尺寸、靠一个 <c>_scale</c> 换算坐标 —— 而 <c>app.manifest</c> 声明的是
/// PerMonitorV2，平台层面**不存在"一个窗口两个 DPI"**。笔记本 150% + 外接 100%
/// 时窗口只拿到其中一台屏的缩放比，另一台屏上的轨迹粗细/圆角/光晕全按错误的比例画，
/// 落点圆环与指针还有系统性像素偏移（用户："手势拖影和鼠标不是一条线"）。
/// 现在由 <see cref="GestureOverlayHost"/> 每台显示器建一个窗口，
/// 构造时把**这台屏的物理像素矩形与它自己的缩放比**传进来。
///
/// 三条硬约束（少一条就会毁掉手感）：
/// <list type="number">
/// <item>**不能抢焦点** —— 画手势时前台窗口必须保持原样，否则右键菜单、
/// 输入焦点全会丢。靠 WS_EX_NOACTIVATE + ShowActivated=false 保证。</item>
/// <item>**不能挡点击** —— 它盖在所有窗口上面，必须 WS_EX_TRANSPARENT 点击穿透，
/// 否则用户画完手势、下一次点击就点在覆盖层上了。</item>
/// <item>**坐标要按像素换算** —— 钩子给的是物理像素，WPF 用的是 DIP；
/// 高分屏下不换算，轨迹会缩到左上角四分之一。</item>
/// </list>
///
/// 轨迹与名称的画法：三层笔（阴影 / 描边 / 主线：描边粗细 = 线宽 + 2×BorderWidth、
/// 透明度 = 主色 ×0.75、阴影 = ×0.075）；轨迹形状由 <see cref="GestureTrailBuilder"/>
/// 供数（自适应抽稀 + 三次贝塞尔，见 <see cref="BuildTrailGeometry"/>），重绘按帧节流、
/// 颜色只在"已识别 / 未识别"之间切换一次。
///
/// **消失**（这次对齐的重点）：手势一结束就把整条轨迹清掉（不留淡出、不跟名称一起停留）；
/// 名称框单独按 FadeOutExecuted 淡出（勾了→停 100ms 后 1ms 消失；
/// 没勾→停 250ms 后 250ms CubicEaseIn 淡出），位置由 GestureLabelStyle.Position 决定
///（y = area.Top + (area.Height - labelH) × (1 - pos)，水平居中）。
/// </summary>
public sealed partial class GestureOverlayWindow : Window, IOverlaySurface
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    /// <summary>
    /// 这台显示器在虚拟屏里的矩形（**物理像素**，见 <see cref="GestureOverlayHost.ProbeMonitors"/>）。
    ///
    /// <c>Rect.Empty</c> = 「全桌面模式」：没有指定显示器时退化成修复之前的
    /// 一张铺满虚拟屏幕的窗口。这条路径只给**诊断 / 渲染截图 / 自检**用
    /// （它们要的是一个能当画布使的窗口，不参与真实手势绘制）。
    /// </summary>
    private readonly Rect _monitorBounds;
    private readonly bool _oneMonitor;

    /// <summary>
    /// 这台显示器的缩放比。**0 = 不知道**，<see cref="Scale"/> 会现场问视觉树
    /// （全桌面模式就是这样，与修复前一致）。
    ///
    /// 每台屏一个窗口之后这个值由构造方（host）按 <c>GetDpiForMonitor</c> 给定：
    /// 窗口还没 Show 出来时 <c>GetDpiForWindow</c> / 视觉树给不出它所在那台屏的
    /// 真实 DPI（会退回系统主屏的值），而坐标换算当场就要用 —— 所以必须以
    /// 构造时传进来的值为准。
    /// </summary>
    private double _scale;

    private GestureOptions _opts = new();
    private string? _button;
    private bool _labelExecuted;

    /* 轨迹数据（自适应抽稀的采样点 + 贝塞尔链）与重绘节流时间戳。
     * 点一律存物理像素，只有真正画的时候才换算成 DIP。 */
    private readonly GestureTrailBuilder _trail = new();
    private long _lastPaintAt;

    /* 起手后的第一帧必须画出去：节流按 16ms 算，而第一拍常常落在节流窗口里
     * （起手 → 第一次移动只隔 8ms），于是"点了、手动了、屏幕还是空的"。
     * 这一位只对每一笔的第一次 AddPoint 生效。 */
    private bool _firstPaintPending;

    /// <summary>重绘最小间隔（：距上次画满 16ms 才重来一次）。</summary>
    /* 重绘节流原来是 16ms。旧版手势引擎的轨迹是「每个点都重建几何」，
     * 没有节流；这里沿用 —— 换来的是线头永远贴着手，不会出现「一段一段跳」。*/
    private const int PaintIntervalMs = 0;

    /* ── 「空一帧再藏」─────────────────────────────────────────────
     *
     * 这块是"上一笔闪一下"的根子，改动前先说清楚为什么。
     *
     * WPF（AllowsTransparency=true 的分层窗口）是**把整窗位图提交给系统**才上屏的，
     * 而提交只发生在窗口**可见**的时候。所以：
     *     Clear()   → 只是把 WPF 这边的视觉树清空，屏幕上那一帧还在；
     *     Hide()    → 同一拍里执行，WPF 根本没机会提交"空画布"；
     *     Show()    → 系统先把上一次提交的位图贴出来（上一笔的轨迹），
     *                 要等新的一帧渲染完才被盖掉 —— 用户看到的就是"上一笔闪一下"。
     *
     * 这也正好解释了现象为什么只出现在**未命中**的手势上：命中的那条走
     * SettleOverlay → 名称框淡出 100~500ms，窗口一直可见，空画布早就提交上去了；
     * 未命中走 HideOverlay(0)，清空与隐藏在同一拍，表面留着的还是上一笔。
     *
     * 旧版手势引擎 没有这个问题，因为它的轨迹窗**从不隐藏**：的 x 建好后
     * A(true) 就是加 WS_VISIBLE，手势结束时 
     * 只把位图刷成透明，窗口一直可见，所以透明帧永远来得及提交。
     *
     * 这里不动窗口生命周期（全屏置顶窗一直挂着不好），改成等价的做法：
     * 藏之前先让"空画布"真的上屏一帧，之后表面就是透明的，Show() 出来自然是空的。 */
    private int _hideToken;
    private DispatcherTimer? _hideFallback;

    /// <summary>两帧 ≈ 32ms：第 1 帧提交清空后的画布，第 2 帧确认已经上屏。</summary>
    private const int BlankFramesBeforeHide = 2;

    /// <summary>渲染回调万一不来（远程桌面 / 合成被关掉），最多等这么久就照藏。</summary>
    private const int BlankHideFallbackMs = 160;


    /// <summary>
    /// 全桌面模式：一张铺满虚拟屏幕的窗口（**诊断 / 渲染截图 / 自检**用）。
    ///
    /// 生产路径不用这个构造 —— 真实手势走
    /// <see cref="GestureOverlayWindow(Rect, double)"/>，每台显示器一个窗口。
    /// 保留它是因为 <c>GestureOverlayDiag</c> / <c>RenderTools</c> / 若干自检
    /// 需要"一个能当画布使的窗口"，它们不关心多屏分派。
    /// 行为与 TD-08 之前**逐像素相同**：位置尺寸取 <see cref="SystemParameters"/>
    /// 那组 DIP，缩放比现场问视觉树。
    /// </summary>
    public GestureOverlayWindow() : this(Rect.Empty, 0)
    {
    }

    /// <summary>
    /// 一台显示器一个窗口（生产路径）。
    /// </summary>
    /// <param name="monitorBounds">
    /// 这台屏在虚拟屏里的矩形，**物理像素**（负坐标的副屏也照给）。
    /// </param>
    /// <param name="dpiScale">
    /// 这台屏的缩放比（1.0 / 1.25 / 1.5 / 2.0…），来自 <c>GetDpiForMonitor</c>。
    /// ≤ 0.1 表示没拿到 —— 那时 <see cref="Scale"/> 会退回问视觉树。
    /// </param>
    public GestureOverlayWindow(Rect monitorBounds, double dpiScale)
    {
        InitializeComponent();

        _oneMonitor = monitorBounds.Width > 0.5 && monitorBounds.Height > 0.5;
        _monitorBounds = _oneMonitor ? monitorBounds : Rect.Empty;
        if (dpiScale > 0.1 && dpiScale <= 8) _scale = dpiScale;

        SourceInitialized += OnSourceInitialized;
        if (_oneMonitor)
        {
            /* 位置/尺寸当场按这台屏算好：坐标换算在这一拍之后就会被调用
             * （AddPoint / ShowLabel），不能等 Show 出来的那一刻。 */
            ApplyBounds(_monitorBounds, Scale);
        }
        else
        {
            Left = SystemParameters.VirtualScreenLeft;
            Top = SystemParameters.VirtualScreenTop;
            Width = SystemParameters.VirtualScreenWidth;
            Height = SystemParameters.VirtualScreenHeight;
        }

        /* 关窗时把还没跑完的"空帧后隐藏"作废：CompositionTarget.Rendering 是静态事件，
         * 漏一个订阅就等于把整个窗口（和它整屏的视觉树）钉在内存里。 */
        Closed += (_, _) =>
        {
            _hideToken++;
            if (_hideFallback is { } fallback)
            {
                try { fallback.Stop(); } catch (Exception) { }
                _hideFallback = null;
            }
        };
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE,
            ex | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);

        /* 只有"没拿到缩放比"时才现问：每台屏一个窗口之后，host 传进来的值来自
         * GetDpiForMonitor（问的是**这块屏**），比窗口自己的 GetDpiForWindow 更可靠 ——
         * 后者在窗口刚建、还没摆到目标屏上时会答成主屏的 DPI。 */
        if (_scale <= 0.1)
        {
            _scale = GetDpiForWindow(hwnd) / 96.0;
            if (_scale <= 0.1) _scale = 1;
        }

        /* HWND 有了才知道真实 DPI：按它把窗口摆到这台显示器上。 */
        SyncBounds();
    }

    /// <summary>
    /// 本次绘制用的缩放比。
    ///
    /// 优先用构造时给定的（这台屏的）值 —— 窗口没显示出来时视觉树还答不出
    /// 它所在那台屏的 DPI。没给定值（全桌面模式）才现问视觉树，这与修复前
    /// <c>VisualTreeHelper.GetDpi(this)</c> 那条路完全一致。
    /// </summary>
    private double Scale
    {
        get
        {
            if (_scale > 0.1) return _scale;
            try
            {
                double s = VisualTreeHelper.GetDpi(this).DpiScaleX;
                return s > 0.1 ? s : 1;
            }
            catch { return 1; }
        }
    }

    /// <summary>物理像素 → 画布坐标（DIP，相对**这台屏**窗口的左上角）。</summary>
    private Point ToCanvas(double px, double py)
    {
        double scale = Scale;
        if (_oneMonitor)
        {
            /* 每台屏一个窗口：归一化原点就是这台屏自己的左上角，算式收敛到
             * GestureOverlayHost.LocalizePoint 这一个位置（自检钉的就是它）。
             * 不能再用 SystemParameters 那组"按主屏 DPI 折算"的虚拟屏 DIP 值：
             * 混合 DPI 下两者不等，轨迹会整体偏移。 */
            var (x, y) = GestureOverlayHost.LocalizePoint(_monitorBounds, scale, px, py);
            return new Point(x, y);
        }

        /* 全桌面模式：用窗口自己的 Left/Top 当归一化原点（与修复前一致）。 */
        return new(px / scale - Left, py / scale - Top);
    }

    // ───────────────── 轨迹颜色（照 旧版手势引擎的两色模型） ─────────────────

    /// <summary>
    /// 「未识别」色，同时也是**起手 / 正在画**时的色 —— 这就是旧版手势引擎的两色模型：
    /// <c>PathColorNormal</c>（画的时候）/ <c>PathColorRecognized</c>（认出来之后）。
    ///
    /// ★ v1.7.112（用户 2026-12-08 要求"各个方面都跟旧版实现一致"）：起手改回这一支。
    /// 2026-12-04 晚的 T6 曾把起手挪到 <see cref="MainColor"/>（当时的原话是
    /// "应从上手开始就使用用户设定的颜色"），但那与旧版实现正好相反 —— 旧版实现画的过程
    /// 一直是淡淡的 <c>PathColorNormal</c>，**识别到那一刻**才换
    /// <c>PathColorRecognized</c>（<c>)</c>）。
    /// 现在按旧版实现分工：起手/滑动 = 这一支；认出来 = <see cref="MainColor"/>；
    /// 没认出来 = 继续这一支（观感不变，但有「未识别」三个字说明原因）。
    ///
    /// ★ v1.9.12（用户 2026-12-12：「夜间让同一个颜色深几个度」）：这一支要过一遍
    /// <see cref="TrailNightColor"/>。**判据是 <see cref="ThemeManager.IsDarkNow"/>，
    /// 不是 <c>Current == Mode.Dark</c>** —— 后者在「跟随系统 + 系统暗色」下会判成白天。
    /// 颜色在这里**每笔重新解析**（而不是构造时存进字段）：覆盖层是复用的缓存窗
    /// （见 GestureService 的 EnsureOverlay），存字段的话用户切完主题得等窗口被回收才生效。
    /// </summary>
    private Color NormalColor()
        => TrailNightColor.Resolve(
            RgbaColorText.Parse(_opts.PathColorNormal, Colors.Black), ThemeManager.IsDarkNow);

    /// <summary>
    /// 识别之后的色（旧版实现 <c>PathColorRecognized</c>）：取「轨迹颜色 → 轨迹色」那一格，
    /// 分键颜色优先（见 <see cref="TrailColorFrom"/>）。
    ///
    /// ★ 2026-12-04 晚（T6）：当时起手就用这个色，理由是"配置的颜色只闪一帧看不见"。
    /// ★ v1.7.112：起手退回 <see cref="NormalColor"/>，这一支只在**认出来之后**生效 ——
    /// 与旧版实现两色模型一致。识别到就换色这件事本身仍然保留，所以配置色依然看得见
    /// （从识别那一刻到松手，长的手势有一整段）。
    /// ★ v1.9.12：夜间压暗要**连分键自定义色一起**压 —— <see cref="TrailColorFrom"/>
    /// 返回的已经是"这一笔最终该用的日间色"，压在这儿最下层，
    /// 两个来源（统一色 / 分键色）自然都照顾到，不必各写一遍。
    /// </summary>
    private Color MainColor()
        => TrailNightColor.Resolve(
            TrailColorFrom(_opts.PathColorRecognized, Color.FromRgb(0x59, 0x00, 0xFF)),
            ThemeManager.IsDarkNow);

    /// <summary>分键自定义优先（老功能），否则用给定的配置键与兜底色。</summary>
    private Color TrailColorFrom(string configKey, Color fallback)
    {
        string? custom = null;
        if (!string.IsNullOrEmpty(_button) && _opts.ButtonTrailColors != null &&
            _opts.ButtonTrailColors.TryGetValue(_button!, out string? value) &&
            !string.IsNullOrWhiteSpace(value))
            custom = value;
        return RgbaColorText.Parse(custom, RgbaColorText.Parse(configKey, fallback));
    }

    /* 描边和阴影不是独立的配置项，而是主色的两个派生：
     * 描边把主色的 RGB 提亮成白、只留 75% 的透明度，阴影 7.5%，
     * 所以换色时三支笔必须一起换，只改主线会留下"彩色线 + 灰描边"。

     * ★ T2（2026-12-04）：描边 / 阴影的 alpha **不再乘主色的 alpha**。
     * 注释里写的意图是"描边 = 75% 的白、阴影 = 7.5% 的黑"，是一个**与主色无关的常量**；
     * 实现却乘了主色 alpha，于是出厂 19% 的黑把描边压成 14% 的白、阴影压成 1.4% 的黑
     * （纯黑背景上描边只有 1.35:1）。
     * 这一条同样来自 旧版实现（也是 `P_0.A * 0.75`），
     * 属于**有意的偏离**：旧版手势引擎的描边在它的默认色下同样几乎看不见。
     * 主线仍然乘自己的 alpha ——「未识别」那 19% 的灰就是靠它。
     *
     * ★ v1.9.12：<paramref name="color"/> 进来时**已经**分过昼夜（见 NormalColor /
     * MainColor）。这里的描边 / 阴影派生**一律不跟着压暗**：白描边在暗背景上就是
     * 高光，把它一起压暗只会把线画糊，用户要的是"没那么刺眼"，不是"看不清"。 */
    private void ApplyPathColor(Color color)
    {
        double opacity = Math.Clamp(_opts.TrailOpacity, 0.05, 1.0);
        double width = Math.Clamp(_opts.PathLineWidth, 0.5, 12.0);

        /* 主线：跟着主色自己的 alpha 走（未识别 = 19% 的灰）。 */
        byte MainA(double factor)
            => (byte)Math.Clamp(Math.Round(color.A * factor * opacity), 0, 255);

        /* 描边 / 阴影：与主色无关的常量，只受 TrailOpacity 影响。 */
        byte ConstA(double factor)
            => (byte)Math.Clamp(Math.Round(255.0 * factor * opacity), 0, 255);

        /* 三支笔的线帽 / 转角沿用 旧版手势引擎的 PathView.xaml.cs：
         *   StartLineCap = Round, EndLineCap = Round, LineJoin = Round。
         * 旧版手势引擎的圆看起来是圆的，这三行占一半功劳；我们之前用的是 WPF 默认
         * （平头 + 尖角 Miter），20px 一个采样点，每个拐角都露棱 —— 画圆就成了
         * "一段段线段拼起来"。 */
        foreach (System.Windows.Shapes.Path path in new[] { Trail, TrailBorder, TrailShadow })
        {
            path.StrokeStartLineCap = PenLineCap.Round;
            path.StrokeEndLineCap = PenLineCap.Round;
            path.StrokeLineJoin = PenLineJoin.Round;
        }

        TrailMainSet(color, MainA(1.0), width);
        TrailBorder.Stroke = new SolidColorBrush(Color.FromArgb(ConstA(0.75), 0xFF, 0xFF, 0xFF));
        // 描边画在主线两侧各 1px：粗细 = 线宽 + 2×BorderWidth（旧版手势引擎 BorderWidth = 勾选?1:0）
        TrailBorder.StrokeThickness = _opts.ShowPathBorder ? width + 2 : 0;
        TrailBorder.Visibility = _opts.ShowPathBorder ? Visibility.Visible : Visibility.Collapsed;
        TrailShadow.Stroke = new SolidColorBrush(Color.FromArgb(ConstA(0.075), 0, 0, 0));
        TrailShadow.StrokeThickness = width + 4;
    }

    private void TrailMainSet(Color color, byte alpha, double width)
    {
        Trail.Stroke = new SolidColorBrush(Color.FromArgb(alpha, color.R, color.G, color.B));
        Trail.StrokeThickness = width;
    }

    // ───────────────── 名称框（照 旧版手势引擎的 名称框模板） ─────────────────

    /// <summary>
    /// 名称框外观：底色 / 描边 / 描边粗细来自「鼠标手势 → 手势设置」里的
    /// <see cref="GestureLabelStyle"/>。v1.6.0 曾和右下角提示条合并成一套全局
    /// 外观，v1.6.3 又拆回两份 —— 名称框有自己的出现高度和两档底色，提示条没有。
    /// </summary>
    private void ApplyLabelStyle(bool executed)
    {
        _labelExecuted = executed;
        ApplyLabelLook(LabelBox, GestureLabelStyles.Current, executed);

        /* 白字，**不加文字阴影** —— 旧版实现 名称框模板 只给边框挂了投影，字是干净的白。
         *
         * 这里以前挂过一圈 BlurRadius=8 / Opacity=0.55 的黑晕，起因是"配置里的底色
         * 可能很淡（出厂 #00000030），白字在浅色窗口上看不清"。那个问题现在已经在
         * 渲染侧解决了：ApplyLabelLook 把底色 alpha 钳到不低于 #8C（55% 的黑），
         * 白窗口上合成 #737373，白字对它是 4.74:1，本来就达标。留着文字阴影
         * 只会让 24 号字看着发糊，还多一层软件渲染的 Effect。
         *
         * ★ v1.9.13：**这一行不再是 `Brushes.White`**，改走 <see cref="LabelTextBrush"/> ——
         * 夜间名称框要和轨迹"以相同的程度"变暗，字色是唯一能看出差别的地方
         * （出厂底色是纯黑，压不动）。全仓只此一份字色，别再在别处写死 White。
         * 顺带：`ApplyLabelLook` 末尾也会给 `box.Child` 刷同一个 Brush（预览走那条），
         * 这两处必须永远指向同一个方法，不然"真弹出来的框"和"设置页预览"会分叉。 */
        LabelText.Foreground = LabelTextBrush();
        /* 投影（8 / 0.5 / Direction -90）由 ApplyLabelLook 统一设，预览也吃同一份。 */
    }

    /// <summary>名称框圆角：旧版实现 <c>名称框模板</c> 里写死的 <c>CornerRadius="16"</c>。</summary>
    internal const double LabelCornerRadius = 16;

    /// <summary>
    /// 名称框底色的**不透明度下限**（55% 的黑），理由见 <see cref="ApplyLabelLook"/>。
    ///
    /// 提到类级别是 v1.9.13 的事：自检要按"压暗 → 钳位"的**生产顺序**算期望值，
    /// 常量留在方法里就只能让测试抄一份 0x8C —— 抄的那份迟早和这份不一样。
    /// </summary>
    internal const byte LabelMinBackgroundAlpha = 0x8C;

    /// <summary>
    /// 名称框的「外观」：底色 / 圆角 / 描边 / 投影 —— 逐项照旧版实现 <c>名称框模板</c>。
    ///
    /// 抽成静态方法是为了让「手势设置」页里的预览跟真正弹出来的框共用同一份算式 ——
    /// 预览另写一遍的话，改完设置和真弹出来的样子迟早会对不上（投影就漏改过一次：
    /// 运行时早改成 8/0.5，预览的 XAML 里还挂着 16/0.45）。
    /// </summary>
    internal static void ApplyLabelLook(Border box, GestureLabelStyle style, bool executed)
    {
        var color = RgbaColorText.Parse(
            executed ? style.ColorExecuted : style.ColorNormal,
            executed ? Color.FromRgb(0x59, 0x00, 0xFF) : Color.FromArgb(0x55, 0, 0, 0));

        /* ★ v1.9.13（用户 2026-12-12：「记得手势名称也要一起暗几度，随白夜间模式切换，
         * 以相同的程度」）：夜间把**用户选的那个日间底色**压暗几个度，再往下走。
         *
         * 三条必须守住的东西：
         *   1) **顺序不能反** —— 先压暗、后钳 alpha。反过来就是"先把淡色抬到 55%，
         *      再压暗"，用户那颗 `#00000030` 的 19% 淡黑会被抬成实心黑再压，观感全变。
         *      `Darken` 不动 A，所以钳位照样在它之后生效；
         *   2) **系数不许另起一份** —— 调单参 `Darken(color)`，轨迹与名称框共用
         *      `TrailNightColor.DefaultFactor` 这一个常量。"相同的程度"是编译期保证；
         *   3) **出厂 `#00000030` 压不暗是设计内行为**：它是纯黑（L=0），命中
         *      `L <= floor` 原样返回。别为它加特判，加了就等于给"纯黑"定义了第二种语义。
         *
         * `executed` 那一支（出厂 `#FF5900FF`）走的是同一个 `color` 变量，
         * 所以"已执行"配色也一起被压 —— 用户要的是"名称框整体暗几度"，不是"平时那档暗"。 */
        if (ThemeManager.IsDarkNow) color = TrailNightColor.Darken(color);

        /* ★ T2：名称框底色的**不透明度下限**。
         *
         * 名称框里的字是「白」（见 <see cref="LabelTextBrush"/>：白天纯白、夜间是压暗后的白），
         * 而配置里的底色可以很淡 ——
         * 出厂 `LabelColorNormal = #00000030` 只有 19% 的黑，压在白窗口上合成出 `#CFCFCF`，
         * 白字对它是 **1.56:1**。配置项是用户可改的，改一次就永久留在 settings.json 里，
         * 所以不能靠换出厂值解决（老配置读不到新默认），必须在渲染侧兜住。
         *
         * `#8C000000`（55% 的黑）：白窗口上合成 `#737373`，白字 4.74:1。
         * 50% 以下到不了 4.5:1（`#82000000` 只有 4.12）。
         *
         * ★ v1.9.13 **已知取舍**：夜间字色是压暗后的白（`#C7C7C7`），它压在同一个
         * `#737373` 上只有 **2.80:1**，低于 WCAG 大字号 3:1。这是"名称框也要一起暗几度"
         * 这条需求的直接代价，按用户拍板前的默认系数 0.78 保留、不自行调整；
         * 实测算式与 0.78/0.88 两张对照图见 CHANGELOG v1.9.13「已知取舍」。
         * **不要**为了凑对比度去给字偷加阴影（v1.7.112 明确删过那一圈黑晕）——
         * 24 号字加阴影只会糊，那条路已经试过并回滚了。
         *
         * 只钳 alpha，不动色相：用户把底色改成深蓝、深绿照样生效。 */
        if (color.A < LabelMinBackgroundAlpha)
        {
            color = Color.FromArgb(LabelMinBackgroundAlpha, color.R, color.G, color.B);
        }

        box.Background = new SolidColorBrush(color);

        /* 圆角 16：旧版实现 名称框模板 里写死的 CornerRadius="16"。
         *
         * ⚠ **不能走 ThemeMetrics.RadiusCard(12)**：那是全站卡片的圆角，名称框是
         * 浮在桌面上的独立标记，两者不是一套规格 —— 而且这个赋值会覆盖 XAML 里的
         * CornerRadius，所以只改 XAML 是没用的（v1.7.112 上一版就踩在这里）。
         * 设置页预览也调这个方法，所以预览和真弹出来的框一定是同一个圆角。 */
        box.CornerRadius = new CornerRadius(LabelCornerRadius);

        /* 描边是主线两侧各 BorderWidth 像素，而 WPF 的 BorderThickness 只往内量，
         * 所以画出来的粗细要乘 2 —— 和 旧版手势引擎的 LabelBorderWidth 是两套口径。*/
        double border = style.ShowBorder
            ? Math.Max(1.0, style.BorderWidth) * 2
            : 0;
        box.BorderThickness = new Thickness(border);
        box.BorderBrush = border > 0
            ? new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF))
            : Brushes.Transparent;

        /* 投影：旧版实现 `DropShadowEffect Opacity="0.5" Direction="-90" ShadowDepth="0" BlurRadius="8"`。
         * 放在这里而不是只给运行时窗口设，是为了让设置页预览也吃到同一份 ——
         * 以前预览的 XAML 里各写了一份 BlurRadius=16 / Opacity=0.45，改一处另一处就漏。 */
        box.Effect = new DropShadowEffect
        {
            Color = Colors.Black,
            Direction = -90,
            ShadowDepth = 0,
            BlurRadius = 8,
            Opacity = 0.5
        };

        /* ★ v1.9.13：字色也在这里落一次 —— **一处改动、三块屏同时正确**。
         *
         * 这个方法有三个调用方，而且它们的 `Border.Child` 都是同一个东西：
         *   · 运行时覆盖层的 `LabelBox`，子元素是 XAML 里的 `LabelText`（TextBlock）；
         *   · 「手势设置」页的两个预览 `LabelPreviewNormal` / `LabelPreviewExecuted`
         *     （GestureOptionsView.xaml.cs 的 UpdateLabelPreview），子元素也是 TextBlock。
         * 所以在这一个位置给 `Child` 刷字色，真弹出来的框和两档预览不可能对不上；
         * 各自去设 Foreground 才是"迟早漏一处"的写法（投影就漏改过一次）。
         *
         * 子元素不是 TextBlock 时**什么也不做**：`ApplyLabelLook` 的契约只有
         * "底色 / 圆角 / 描边 / 投影 / 字色"，不该替调用方去建视觉树。 */
        if (box.Child is TextBlock labelText) labelText.Foreground = LabelTextBrush();
    }

    /// <summary>
    /// 名称框的字色 —— **全仓唯一一份**（白天纯白、夜间压暗后的白）。
    ///
    /// ★ v1.9.13：用户要求名称框随昼夜"以相同的程度"变暗，所以这里调的是
    /// <see cref="TrailNightColor.Darken(Color)"/> 单参重载 —— 与手势轨迹同一个
    /// <see cref="TrailNightColor.DefaultFactor"/>。**不许**在这里另写一个系数。
    ///
    /// 为什么是方法而不是缓存一个 Brush 字段：主题可以在运行中切换（跟随系统时
    /// 甚至是系统替你切的），缓存一次就等于"切完主题得重启才生效"。
    /// 名称框每次出现都会重刷一次，这点分配可以忽略。
    /// </summary>
    internal static Brush LabelTextBrush()
        => ThemeManager.IsDarkNow
            ? new SolidColorBrush(TrailNightColor.Darken(Colors.White))
            : Brushes.White;

    // ───────────────── 起手 ─────────────────

    /// <summary>
    /// 一次手势开始时调用：清干净上一笔，按配置铺好**「正在画」的颜色**。
    ///
    /// ★ v1.7.112：退回旧版实现的两色模型 —— 起手铺 <see cref="NormalColor"/>（淡灰），
    /// 认出来之后由 <see cref="MarkRecognized"/> 换成 <see cref="MainColor"/>。
    ///
    /// 这个色一共改过四轮，别再翻回去：
    ///   · T2 之前：铺「未识别」色 → 整笔轨迹都是 19% 的黑，白窗口上 1.56:1；
    ///   · T2：改铺不透明蓝，理由是"看不见"；
    ///   · T2 当晚：用户说"起手滑动阶段要的是灰色"，退回灰色；
    ///   · 2026-12-04 晚：改成"从上手就用我设定的颜色"（全程配置色）；
    /// · **现在**：用户要求与旧版实现一致 → 起手/滑动灰、识别后配置色。
    /// 前三轮的分歧都在"起手用什么色"，结论是旧版实现那套：灰 → 识别变色。
    /// </summary>
    public void Begin(GestureOptions opts, string? button = null)
    {
        /* 新手势来了：上一笔排的"空帧后隐藏"必须作废，否则它会在这一笔
         * 刚起手的两帧里把窗口藏掉（轨迹还在、屏幕上一个像素没有）。 */
        CancelPendingHide();
        SyncBounds();
        _opts = opts ?? new GestureOptions();
        _button = button;
        ClearTrail();
        _firstPaintPending = true;
        TimeoutDot.Visibility = Visibility.Collapsed;
        LabelBox.Visibility = Visibility.Collapsed;
        ApplyPathColor(NormalColor());
        ApplyLabelStyle(executed: false);
        LabelBox.Opacity = 1.0;
        LabelBox.BeginAnimation(OpacityProperty, null);
    }

    /// <summary>
    /// 把窗口摆到它该在的位置上。
    ///
    /// **每台屏一个窗口**之后这里不再查系统值：矩形与缩放比在构造时就定下来了，
    /// 显示器拓扑 / 分辨率 / 缩放变了由 <see cref="GestureOverlayHost"/> 重建窗口
    /// （见它的 <c>Rebuild</c>）—— 修复前那种"一个窗口铺满整个虚拟屏、每笔起手
    /// 现查一次 <c>SM_*VIRTUALSCREEN</c>"本身就是 TD-08 的病根，删掉它才不会
    /// 有人再把它接回来。
    ///
    /// 留这个方法是因为 <see cref="Begin"/> 每笔起手都会调一次（幂等、只比四个数），
    /// 顺手把窗口位置夹回正轨 —— 窗口被别的程序挪动过（任务栏自愈、
    /// 显示器热插拔留下的残影）时能自己回来。
    /// </summary>
    private void SyncBounds()
    {
        if (_oneMonitor)
        {
            ApplyBounds(_monitorBounds, Scale);
            return;
        }

        /* 全桌面模式（诊断/截图/自检）：用 SystemParameters 那组 DIP，不做缩放换算。
         * 单显示器下这与修复前"虚拟屏物理尺寸 ÷ 窗口 DPI"是同一个数；
         * 多显示器下这条路径本来就不准 —— 它只是给"不参与真实手势绘制"的
         * 那几个调用方一个能用的画布，真手势走的是每台屏一个窗口。 */
        double left = SystemParameters.VirtualScreenLeft;
        double top = SystemParameters.VirtualScreenTop;
        double width = SystemParameters.VirtualScreenWidth;
        double height = SystemParameters.VirtualScreenHeight;
        SetBounds(left, top, width, height);
    }

    /// <summary>按**物理像素**矩形 + 这台屏的缩放比摆窗口（DIP = 物理 ÷ 缩放）。</summary>
    private void ApplyBounds(Rect boundsPx, double scale)
    {
        double s = scale > 0.1 ? scale : 1.0;
        SetBounds(boundsPx.Left / s, boundsPx.Top / s, boundsPx.Width / s, boundsPx.Height / s);
    }

    /// <summary>四个比较加四个赋值：值没变就不动（避免无谓的重排 / 重定位）。</summary>
    private void SetBounds(double left, double top, double width, double height)
    {
        if (width < 1 || height < 1) return;
        if (Math.Abs(Left - left) > 0.5) Left = left;
        if (Math.Abs(Top - top) > 0.5) Top = top;
        if (Math.Abs(Width - width) > 0.5) Width = width;
        if (Math.Abs(Height - height) > 0.5) Height = height;
    }

    /// <summary>
    /// 收一个轨迹点（物理像素）：交给 <see cref="GestureTrailBuilder"/> 自适应抽稀
    /// （间距不到 6px 时，只有拐过 12° 以上才留），再重绘。
    ///
    /// 用 <see cref="GestureTrailBuilder.Seal"/> 而不是 <c>Add</c>：它就是"线头跟着光标"那一步 ——
    /// 采样不够远时顶掉最后一个点，而不是让线停在上一格上。
    /// </summary>
    /// <summary>批次深度：>0 时只收点不重建几何（见 <see cref="EndBatch"/>）。</summary>
    private int _batchDepth;
    private bool _batchDirty;

    /// <summary>
    /// 开始一批喂点：批内 <see cref="AddPoint"/> 只做采样（<see cref="GestureTrailBuilder.Seal"/>），
    /// 不重建几何；<see cref="EndBatch"/> 时整体重绘一次。
    /// 一拍的多个点一次画完，既不掉中间点也不重复重建 <c>StreamGeometry</c>。
    /// </summary>
    public void BeginBatch() => _batchDepth++;

    /// <summary>结束一批：本批确有点进来才补一次重绘（force，绕开节流）。</summary>
    public void EndBatch()
    {
        if (_batchDepth <= 0) return;
        if (--_batchDepth > 0) return;
        if (!_batchDirty) return;
        _batchDirty = false;
        Repaint(force: true);
    }

    public void AddPoint(double px, double py)
    {
        _trail.Seal(new Vec2(px, py));

        if (_batchDepth > 0)
        {
            _batchDirty = true;
            return;
        }

        /* 这一笔的第一帧绕过重绘节流：否则起手那一下常常落在节流窗口里，
         * 屏幕上要等到下一帧才有东西 —— 快划时就是"整笔都没显示"。 */
        Repaint(_firstPaintPending);
    }

    public void ReplaceLast(double px, double py)
    {
        _trail.Seal(new Vec2(px, py));
        Repaint(force: true);
    }

    /// <summary>仅供自检：真正重建几何并赋给三支笔的次数（看合并重绘有没有生效）。</summary>
    internal int RepaintCountForTest { get; private set; }

    /// <summary>重建三支笔的几何（三层共用同一个 Geometry 实例，WPF 只需布局一次）。</summary>
    private void Repaint(bool force = false)
    {
        long now = Environment.TickCount64;
        if (!force && now - _lastPaintAt < PaintIntervalMs) return;
        _lastPaintAt = now;
        RepaintCountForTest++;

        Geometry? geometry = BuildTrailGeometry();
        Trail.Data = geometry;
        TrailBorder.Data = geometry;
        TrailShadow.Data = geometry;

        /* 直到真的有一条能画的线摆上去，才算"第一帧画过了"：
         * 起手那一下只有 1 个点，几何是 null，屏幕上还是空的。 */
        if (geometry != null) _firstPaintPending = false;
    }

    /// <summary>
    /// 采样点 → 一条不闭合的贝塞尔链几何（<see cref="GestureTrailBuilder.BuildBezier"/>）。
    /// 点不够一段（0 个控制段）时返回 <c>null</c>：一个点画不出东西。
    /// </summary>
    private Geometry? BuildTrailGeometry()
    {
        IReadOnlyList<BezierSegment> segments = _trail.BuildBezier();
        if (segments.Count == 0) return null;

        var geometry = new StreamGeometry();
        using (StreamGeometryContext context = geometry.Open())
        {
            BezierSegment first = segments[0];
            context.BeginFigure(ToCanvas(first.P0.X, first.P0.Y), isFilled: false, isClosed: false);
            var controls = new List<Point>(segments.Count * 3);
            foreach (BezierSegment segment in segments)
            {
                controls.Add(ToCanvas(segment.C1.X, segment.C1.Y));
                controls.Add(ToCanvas(segment.C2.X, segment.C2.Y));
                controls.Add(ToCanvas(segment.P3.X, segment.P3.Y));
            }
            context.PolyBezierTo(controls, isStroked: true, isSmoothJoin: true);
        }
        geometry.Freeze();
        return geometry;
    }

    /// <summary>
    /// 轨迹立刻消失 —— 旧版手势引擎的手势结束分支（→
    /// <c>U.E()</c>）：整条清空 + 脏区重画成透明，没有淡出、不跟名称一起停留。
    /// </summary>
    public void ClearTrail()
    {
        /* 以前这里每清一次都 `new StackTrace(1, false)` 找调用方写追踪 ——
         * 手势收尾那一拍每次都要停在哪里，纯为一行诊断日志分配栈帧不划算。 */
        _trail.Reset();
        _firstPaintPending = false;
        _lastPaintAt = 0;
        Trail.Data = null;
        TrailBorder.Data = null;
        TrailShadow.Data = null;
        ResetOpacity(Trail);
        ResetOpacity(TrailBorder);
        ResetOpacity(TrailShadow);
    }

    private static void ResetOpacity(UIElement element)
    {
        element.BeginAnimation(OpacityProperty, null);
        element.Opacity = 1.0;
    }

    /// <summary>新的内容要显示 / 新手势起手：作废还没跑完的"空帧后隐藏"。</summary>
    public void CancelPendingHide() => _hideToken++;

    /// <summary>
    /// 收起覆盖层：**先把画布清空、等空画布真的上屏，再 Hide()**。
    ///
    /// 所有"收起来"的路径都必须走这里。直接 <see cref="Clear"/> + <see cref="Window.Hide"/>
    /// 会把上一笔的画面留在窗口表面上：隐藏期间 WPF 不提交新帧，下一次 Show()
    /// 先把旧位图贴出来、再等新帧覆盖 —— 就是用户报的"上一笔闪一下"
    /// （详细机制见字段区那段注释）。
    ///
    /// 两帧之后才真藏：第 1 帧把清空后的画布提交给系统，第 2 帧确认它已经上屏。
    /// 这两帧里窗口是空的，用户看不见任何东西；真藏之前要是又起手了
    /// （<see cref="CancelPendingHide"/>），这一下就作废，绝不藏掉新的一笔。
    /// </summary>
    public void HideWhenBlank()
    {
        Clear();
        if (!IsVisible)
        {
            _hideToken++;          // 已经藏着了：没有"旧画面"可留，顺手作废之前的排期
            return;
        }

        int token = ++_hideToken;
        int frames = 0;

        var fallback = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(BlankHideFallbackMs)
        };

        void Finish()
        {
            CompositionTarget.Rendering -= OnFrame;
            try { fallback.Stop(); } catch (Exception) { }
            if (ReferenceEquals(_hideFallback, fallback)) _hideFallback = null;
            if (token != _hideToken) return;   // 中途又起手 / 又有新内容：不许藏
            try { Hide(); } catch (Exception) { /* 窗口已经关了 */ }
        }

        void OnFrame(object? sender, EventArgs e)
        {
            if (token != _hideToken) { CompositionTarget.Rendering -= OnFrame; return; }
            if (++frames < BlankFramesBeforeHide) return;
            Finish();
        }

        CompositionTarget.Rendering += OnFrame;
        /* 上一次没跑完的兜底作废；它自己那帧回调看到号对不上会退订。 */
        try { _hideFallback?.Stop(); } catch (Exception) { }
        _hideFallback = fallback;
        fallback.Tick += (_, _) => Finish();
        fallback.Start();
    }

    /// <summary>
    /// 认出来了：把三支笔刷成 <see cref="MainColor"/>（旧版实现 <c>PathColorRecognized</c>）。
    ///
    /// 对应旧版实现的 <c> : C)</c>：
    /// 识别结果一出来就换色。v1.7.112 起起手铺的是灰（<see cref="NormalColor"/>），
    /// 所以这里**会**有一次颜色跳变 —— 这正是旧版实现的观感，不要当成 bug 再改回去。
    /// </summary>
    public void MarkRecognized() => ApplyPathColor(MainColor());

    /// <summary>
    /// 未识别收尾：把轨迹换成"未识别"配色。
    ///
    /// 沿用 旧版手势引擎的 <c> : C)</c>——
    /// 识别结果一出来，轨迹窗口先按结果换色，再在 <c>:511</c> 把不透明度归零。
    /// 以前 InputPlus 的未命中分支直接 <c>Clear + Hide</c> 同一拍，屏幕上连
    /// "变灰"的那一帧都没有，看起来就是"划完凭空消失"。
    ///
    /// v1.7.112 起起手本来就是这一支的颜色，所以这里多数时候是**幂等**的；
    /// 真正让人看出"没认出来"的，是紧接着写的「未识别」三个字
    ///（旧版实现没这条提示，是用户 v1.7.17 要求加）。
    /// </summary>
    public void MarkUnrecognized() => ApplyPathColor(NormalColor());

    /// <summary>
    /// 没有匹配到任何手势：轨迹换成「未识别」色，并在名称位置写上「未识别」，
    /// 两者一起留一小会儿再消失（**v1.7.12 恢复**；v1.7.8 为了"完全沿用 旧版手势引擎"删掉过）。
    ///
    /// 为什么要把这段加回来：删掉之后"画了一笔但没认出来"在屏幕上是**凭空消失** ——
    /// 用户分不清"没认出来"和"根本没触发"（用户原话：应该提示未识别，
    /// 鼠标轨迹和文字一起变灰，然后再消失）。
    ///
    /// 颜色用的是配置里的「未识别」色（<see cref="GestureOptions.PathColorNormal"/>，
    /// 出厂 #00000030 = 19% 的黑，看起来就是灰的）；名字用的是「未识别」标签色
    /// （<c>LabelColorNormal</c>），同样是灰的。两者由调用方同一个定时器一起收。
    /// </summary>
    /// <param name="text">
    /// 名称框里写什么；null = 「未识别」。
    /// v1.7.101 起多这一支：按住超时（停手满 8 秒）要的是**同一套变灰 + 文字**，
    /// 只是文案换成「手势超时」—— 两者共用这一支笔，颜色语义才一致
    /// （都是"这一笔已经作废"，不是"认出来了"）。
    /// </param>
    public void ShowUnrecognized(double px, double py, string? text = null)
    {
        ApplyPathColor(NormalColor());
        ShowLabel(text ?? Loc.T("未识别"), px, py, keepTrail: true);
    }

    /// <summary>仅供自检：名称框里写的字（没写字时为空串）。</summary>
    internal string LabelTextForTest => LabelText.Text ?? "";

    /// <summary>仅供自检：名称框当前是否真的可见（关掉「显示手势名称」时必须是 false）。</summary>
    internal bool LabelVisibleForTest => LabelBox.Visibility == Visibility.Visible;

    /// <summary>仅供自检：轨迹主线的颜色（ARGB）。</summary>
    internal Color TrailColorForTest
        => Trail.Stroke is SolidColorBrush brush ? brush.Color : Colors.Transparent;

    // ───────────────── 结果 ─────────────────

    /// <summary>起始超时：鼠标尖端一个红色实心圆。只画圆，不显示文字和轨迹。</summary>
    public void ShowTimeoutDot(double px, double py)
    {
        ClearTrail();
        LabelBox.Visibility = Visibility.Collapsed;

        var p = ToCanvas(px, py);
        const double size = 16;
        Canvas.SetLeft(TimeoutDot, p.X - size / 2);
        Canvas.SetTop(TimeoutDot, p.Y - size / 2);
        TimeoutDot.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// 显示手势名称。纵向位置取「手势设置 → 名称位置」（0..1）：
    /// <c>y = area.Top + (area.Height - labelH) × (1 - pos)</c>，pos=0 贴底、1 贴顶，
    /// 水平居中。
    /// <paramref name="keepTrail"/> 为 false 时顺手清掉轨迹。
    /// <paramref name="executed"/> 用「已执行」配色（LabelColorExecuted）。
    /// </summary>
    public void ShowLabel(string text, double px, double py, bool keepTrail = false, bool executed = false)
    {
        if (!keepTrail) ClearTrail();
        TimeoutDot.Visibility = Visibility.Collapsed;

        ApplyLabelStyle(executed);
        LabelText.Text = text;
        LabelBox.Visibility = Visibility.Visible;
        LabelBox.Opacity = 1.0;
        LabelBox.BeginAnimation(OpacityProperty, null);
        LabelBox.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = LabelBox.DesiredSize;

        double x, y;
        try
        {
            var area = System.Windows.Forms.Screen
                .FromPoint(new System.Drawing.Point((int)px, (int)py)).WorkingArea;
            var topLeft = ToCanvas(area.Left, area.Top);
            var bottomRight = ToCanvas(area.Right, area.Bottom);
            double w = bottomRight.X - topLeft.X;
            double h = bottomRight.Y - topLeft.Y;
            double pos = GestureLabelStyles.Current.Position;
            x = topLeft.X + Math.Max(0, (w - size.Width) / 2);
            y = topLeft.Y + Math.Max(0, (h - size.Height) * (1.0 - pos));
        }
        catch
        {
            double pos = GestureLabelStyles.Current.Position;
            x = Math.Max(0, (Width - size.Width) / 2);
            y = Math.Max(0, (Height - size.Height) * (1.0 - pos));
        }
        Canvas.SetLeft(LabelBox, x);
        Canvas.SetTop(LabelBox, y);
    }

    /// <summary>
    /// 名称框淡出的时长，沿用旧版实现的两处：
    ///
    ///   · <c>:519</c>「识别并（立即）执行」→ <c>A(name, E()?100:250, E()?1:250, ..)</c>
    ///   · <c>:540</c>「松手才执行」        → <c>A(name, E()?100:50,  E()?1:250, ..)</c>
    ///
    /// 展开成表（<c>E()</c> = FadeOutExecuted，出厂 <c>prefs.json</c> 里是 <c>True</c>）：
    ///
    ///   FadeOutExecuted | 立即执行        | 松手执行
    ///   true（出厂）     | 停 100ms / 1ms  | 停 100ms / 1ms
    ///   false           | 停 250ms / 250ms | 停 50ms / 250ms
    ///
    /// ⚠ 旧版实现那两处**本身就不对称** —— 同一个开关，延迟一处写 250、另一处写 50。
    /// 这里沿用、不"顺手统一"：一旦统一，用户关掉「执行后淡出」之后的行为
    /// 就跟旧版实现分叉了，而这正是本轮要对齐的东西。
    ///
    /// 抽成纯函数是为了让自检能直接钉住这四格 —— <see cref="FadeOutLabel"/> 是
    /// 实例方法，得真建一个窗口才能调，自检里没法便宜地在那里数帧。
    /// </summary>
    internal static (int DelayMs, int DurationMs) FadeOutTiming(bool fadeOutExecuted, bool immediate = false)
        => fadeOutExecuted ? (100, 1) : (immediate ? 250 : 50, 250);

    /// <summary>
    /// 名称框淡出（旧版手势引擎的「执行后淡出」语义），时长见 <see cref="FadeOutTiming"/>。
    /// <paramref name="immediate"/> 为 true 表示这一笔是「识别即执行」，走 <c>:519</c> 那一档。
    /// 返回还需要多少毫秒才能彻底看不见（0 = 没有名称框，可以立刻清）。
    /// </summary>
    public int FadeOutLabel(bool immediate = false)
    {
        if (LabelBox.Visibility != Visibility.Visible) return 0;

        var (delay, duration) = FadeOutTiming(_opts.FadeOutExecuted, immediate);

        /* 缓动两档都给 CubicEaseIn —— 旧版实现 t.A(...) 的最后一个参数
         * 无论哪一档都传 ScaleFuncs.CubicEaseIn，没有"快档就不缓动"这回事。
         * 1ms 的动画上加缓动视觉上看不出来，但代码要跟旧版实现同形，
         * 免得以后有人对着两份实现猜"这里为什么不一样"。 */
        var fade = new DoubleAnimation(1.0, 0.0, new Duration(TimeSpan.FromMilliseconds(duration)))
        {
            BeginTime = TimeSpan.FromMilliseconds(delay),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        LabelBox.BeginAnimation(OpacityProperty, fade);

        /* delay / duration 都是整毫秒，直接相加；30ms 是留给最后一帧合成的余量
         * （动画结束到 Opacity 真正落地之间还隔一次 compositor 提交）。 */
        return delay + duration + 30;
    }

    /// <summary>只收起名称框，保留正在画的轨迹（实时预览换名时用）。</summary>
    public void HideLabelOnly() => LabelBox.Visibility = Visibility.Collapsed;

    /// <summary>
    /// 名称框是不是还看得见（正在淡出也算 —— 那时它的 Opacity 还在 0 以上）。
    ///
    /// 抬起收尾要判断"能不能整窗收起"：轨迹已经清了、名称框还在淡出的话，
    /// 立刻 Hide 会把淡出截断（旧版实现抬起时只清轨迹，名称框照旧淡完）。
    /// </summary>
    public bool IsLabelVisible =>
        LabelBox.Visibility == Visibility.Visible && LabelBox.Opacity > 0.01;

    public void Clear()
    {
        LabelBox.BeginAnimation(OpacityProperty, null);
        LabelBox.Opacity = 1.0;
        _labelExecuted = false;
        ClearTrail();
        TimeoutDot.Visibility = Visibility.Collapsed;
        LabelBox.Visibility = Visibility.Collapsed;
    }

    /// <summary>让窗口"存在但不打扰"：不激活、不进 Alt+Tab、不抢鼠标。</summary>
    public void ShowPassive()
    {
        /* 要显示了 = 之前排的"空帧后隐藏"不能再跑（否则它会在这一帧里把窗口藏掉）。 */
        CancelPendingHide();
        bool wasHidden = !IsVisible;
        if (wasHidden) Show();

        /* 从隐藏状态出来的第一帧，系统贴的是上一次提交的位图。正常路径下那张图
         * 已经是空的了（见 HideWhenBlank），但窗口一旦被别的路径藏过（用户手动
         * 关掉、WarmUp、异常收尾），这里强制重画一次，让新的一帧尽快盖上去。 */
        if (wasHidden) Root.InvalidateVisual();

        /* G3（2026-12-03）：**只在真的被压下去之后才重新置顶**。
         *
         * 以前每调一次就 `SetWindowPos(HWND_TOPMOST)`，而绘制期间这条路径
         * 每 200ms 走一次、标签一变又走一次 —— 一次 `SetWindowPos` 会让 DWM
         * 重排整个 topmost 层并可能触发一帧额外合成，在 4K 上不算便宜。
         * 现在：距上次置顶不到 300ms 直接跳过；另外先问一句"我们还在最前面吗"
         * （`GetWindow(GW_HWNDPREV)` 为空 = 已经是 topmost 里的第一个），
         * 是就不用动。被别的置顶窗压下去时下一次调用会立刻纠正。 */
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        long now = Environment.TickCount64;
        bool covered = GetWindow(hwnd, GW_HWNDPREV) != IntPtr.Zero;
        if (!wasHidden && !covered && now - _lastRaiseAt < 300) return;
        _lastRaiseAt = now;

        SetWindowPos(hwnd, new IntPtr(-1), 0, 0, 0, 0,
            0x0001 | 0x0002 | 0x0010); // NOSIZE | NOMOVE | NOACTIVATE
    }

    /// <summary>上一次把覆盖层压到最前面的时刻（G3 的节流用）。</summary>
    private long _lastRaiseAt;

    private const int GW_HWNDPREV = 3;

    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hWnd, int uCmd);

    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    /* ★ TD-08：`GetSystemMetrics` 的 P/Invoke 与 SM_*VIRTUALSCREEN 四个常量已删 ——
     * 那是"一个窗口铺满虚拟屏幕 + 一个缩放比"的入口，每台屏一个窗口之后
     * 不再需要（显示器矩形的来源是 GestureOverlayHost.ProbeMonitors）。
     * 别再加回来：多屏不同缩放时它答不对任何一台屏的 DIP 尺寸。 */
    [DllImport("user32.dll")] private static extern bool SetWindowPos(
        IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);
}
