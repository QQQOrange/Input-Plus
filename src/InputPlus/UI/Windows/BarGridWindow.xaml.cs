using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

using InputPlus.Core;
using InputPlus.Core.Bar;
using InputPlus.Core.Interop;
using InputPlus.Core.Settings;

namespace InputPlus.UI.Windows;

/// <summary>
/// 「更多引擎」面板（v1.8.16）—— 横条右端 <c>≡</c> 点开的那个窗。
///
/// ## 与横条的三条差别（都是刻意的）
///
/// <list type="bullet">
///   <item>它是**普通激活窗口** —— 搜索框要收键盘。横条那边正相反（<c>NOACTIVATE</c>，绝不抢焦点）；</item>
///   <item>它**不自动收起**，也没有空闲计时；横条在它开着的时候保持显示
///         （<see cref="BarHoldCounter"/> 计数式抑制位，见 <c>SelectionBarWindow.HoldOpen</c>）；</item>
///   <item>它改的是**配置**（右键加入/移出），横条改的是**顺序**。</item>
/// </list>
///
/// ## 三个 partial 的分工
///
/// <list type="bullet">
///   <item>本文件：装配（页签裁决 / 尺寸记忆 / 定位翻转 / 入场动画 / Esc）、共用控件事件、取证；</item>
///   <item><c>BarGridWindow.Panel.cs</c>：「全部引擎」那一屏（建源、筛选、切行、图标泵、单击执行）；</item>
///   <item><c>BarGridWindow.Pages.cs</c>：「我的页」那一屏（v1.8.12 的竖列表原样搬家）。</item>
/// </list>
///
/// ## 尺寸为什么必须来自令牌 + 记忆值，而不是量内容
///
/// 本窗口 <c>AllowsTransparency=True</c>。它的经验教训（QA 那边踩过同一坑）是：
/// **窗口本体一旦带 transform，量它得到的尺寸是中间态**，于是第一帧会比内容小一圈被裁边。
/// 所以入场位移只挂在 Head / Body / Foot 三段各自身上，本体不持任何 transform，
/// <c>SizeToContent</c> 也固定 <c>Manual</c>（见 XAML 顶部注释）。
/// </summary>
public partial class BarGridWindow : Window
{
    private readonly AppHost _host;
    private readonly string _text;

    /// <summary>
    /// 这份配置从哪来：正常打开 = 活配置；出图取证（<c>--bar-grid-shot</c> +
    /// <c>INPUTPLUS_GRID_SAMPLE=1</c>）= 一份带样例页的副本。
    /// 传副本是为了不碰活配置 —— 启动时排的那次防抖落盘会在出图的 Pump 期间 flush。
    /// </summary>
    private readonly BarSettings _bar;

    /// <summary>抑制位是否已 acquire。<c>Show()</c> 抛异常时靠它判断"要不要释放"（设计 §3.7 第 3 条）。</summary>
    private bool _holdTaken;

    /// <summary>
    /// 这一次是**怎么被打开的**。决定三件事：要不要 acquire 横条抑制位、
    /// 定位贴横条还是贴鼠标、默认落在哪一屏（见 <see cref="GridLaunch"/>）。
    /// </summary>
    private readonly GridLaunch _launch;

    /// <summary>当前页签。<c>PanelTab</c> 定义在 Panel partial 里（它才是主体）。</summary>
    private PanelTab _tab = PanelTab.All;

    /// <summary>
    /// 装配完成的标志。构造期间给 <c>PageBox</c> 赋初值、给 <c>SearchBox</c> 清空
    /// 都会触发"内容变了"事件，而那些事件在窗口还没建完时跑会读到半成品状态。
    /// </summary>
    private bool _panelReady;

    /// <summary>入场动画只播一次（面板内部重画不重播 —— QA 那句"每敲一个字就抖一下"的防御）。</summary>
    private bool _introPlayed;

    /// <summary>正在拖右下角抓手。</summary>
    private bool _gripping;
    private Point _gripStart;
    private double _gripWidth;
    private double _gripHeight;

    public BarGridWindow(AppHost host, string text, BarSettings? displayBar = null)
        : this(host, text, displayBar, GridLaunch.FromBar)
    {
    }

    /// <param name="launch">
    /// 这一次怎么被打开的。**默认是从横条**（<c>≡</c>）—— 老调用点一个字都不用改，
    /// 行为逐字节不变；独立弹层与设置页的预览显式传 <see cref="GridLaunch.AtCursor"/> /
    /// <see cref="GridLaunch.ForPage"/>。
    /// </param>
    internal BarGridWindow(AppHost host, string text, BarSettings? displayBar, GridLaunch launch)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _text = text ?? "";
        _bar = displayBar ?? host.Settings.Bar ?? new BarSettings();
        _launch = launch ?? GridLaunch.FromBar;

        InitializeComponent();

        Title = BarStrings.GridTitle;

        ApplyPanelSize();
        PrepareIntro();

        _pump = new BarIconPump(Dispatcher);

        BuildPanel();
        InitPages();
        /* 列数要在建源之后重算一次：按行数反推列数（<see cref="GridPage.Rows"/>）
         * 要读这一页到底有几条，而 ApplyPanelSize 跑的时候 _source 还是空的。 */
        RecalculateMetrics();
        BuildRows();
        ResolveInitialTab();
        ApplyFilter();
        RefreshQrButton();
        WireWindow();

        /* 开着的时候横条不许自动收起 —— 它是这个窗的"来处"，
         * 一消失用户就会觉得这个窗是凭空冒出来的。
         *
         * 只在**窗口这一侧** acquire 一次（设计 §3.7）：BarService.OnGridRequested 里那一对
         * HoldOpen 已经删掉。计数式抑制位让"多 acquire 一次"从"看不出来"变成"看得见"。
         *
         * ⚠ T03：**独立弹层不 acquire**。横条根本没开的时候去 acquire，计数会停在 1，
         * 用户下一次弹出横条它就再也不收起了（而且现场没有任何异常可看）。 */
        if (_launch.Standalone) return;
        _host.Bar?.HoldBarOpen(true);
        _holdTaken = true;
    }

    private BarSettings Bar => _bar;

    // ── 装配 ──

    private void WireWindow()
    {
        Loaded += OnWindowLoaded;
        Closed += OnWindowClosed;
        PreviewKeyDown += OnWindowKeyDown;
        Body.SizeChanged += OnBodySizeChanged;

        /* 滚动事件在内部 ScrollViewer 上，而它在构造期还没生成 —— 用路由事件挂到
         * ListBox 这一层，ScrollViewer 冒泡上来的 ScrollChanged 就能收到。 */
        BlockList.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnBlockScrollChanged));
    }

    /// <summary>
    /// 尺寸：令牌默认值 + 用户记忆值，夹进 Min/Max 与"工作区高 × 0.8"。
    ///
    /// <see cref="BarSettings.PanelWidth"/> / <see cref="BarSettings.PanelHeight"/> 的
    /// <c>0</c> 表示"从没拖过"，这时**不能**把 560/532 写回配置 —— 那会让老用户
    /// 升级之后的第一次保存就多出两个他从没设过的字段（设计 §7 R6）。
    /// </summary>
    private void ApplyPanelSize()
    {
        double width = _bar.PanelWidth > 0 ? _bar.PanelWidth : BarTokens.Panel.DefaultWidth;
        double height = _bar.PanelHeight > 0 ? _bar.PanelHeight : BarTokens.Panel.DefaultHeight;

        width = Math.Clamp(width, BarTokens.Panel.MinWidth, BarTokens.Panel.MaxWidth);
        double maxHeight = Math.Max(BarTokens.Panel.MinHeight,
                                    SystemParameters.WorkArea.Height * BarTokens.Panel.MaxHeightRatio);
        height = Math.Clamp(height, BarTokens.Panel.MinHeight, maxHeight);

        MinWidth = BarTokens.Panel.MinWidth;
        MinHeight = BarTokens.Panel.MinHeight;
        Width = width;
        Height = height;

        /* 列数统一由 <see cref="RecalculateMetrics"/> 结算（T03）。
         * 此刻 Body 还没量过、_source 还是空的，所以这一步只给出"按宽度算"的初值；
         * 构造流程里建完源之后还会再算一次。 */
        RecalculateMetrics();
    }

    /// <summary>定位：从横条打开就贴横条下方；独立弹层贴鼠标；都取不到就居中（**绝不留 NaN**）。</summary>
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        PlaceWindow();
    }

    /// <summary>
    /// 决定窗口出现在哪儿。三条路，优先级从硬到软：
    ///
    /// <list type="number">
    ///   <item>调用方已经给了 Left/Top（出图取证把窗口摆到屏幕外）→ 一个字都不改；</item>
    ///   <item>从横条打开且拿得到横条矩形 → 贴它下方，下方放不下翻到上方；</item>
    ///   <item>否则（独立弹层 / 横条还没建出来）→ **贴鼠标**，夹进工作区。</item>
    /// </list>
    ///
    /// ⚠ 第 ③ 条以前是 <c>return</c>：横条没弹过时 <c>SurfaceHandle</c> 是 Zero，
    /// 于是窗口停在 <c>Left/Top = NaN</c>，由系统"随便找个地方"摆 ——
    /// 用户看到的是"网格页弹在了另一块屏的角落"。T03 把它补成贴鼠标。
    /// </summary>
    private void PlaceWindow()
    {
        try
        {
            /* 调用方指定了位置（出图取证把窗口摆到屏幕外）就别改 ——
             * Left/Top 没设过时是 NaN，那才是"请你自己找地方"的信号。 */
            if (!double.IsNaN(Left) && !double.IsNaN(Top)) return;

            double dpi = 1.0;
            PresentationSource? source = PresentationSource.FromVisual(this);
            if (source?.CompositionTarget != null) dpi = source.CompositionTarget.TransformFromDevice.M11;
            if (dpi <= 0) dpi = 1.0;

            Rect area = SystemParameters.WorkArea;

            if (!_launch.Standalone && _host.Bar.TryGetSurfaceRect(out NativeMethods.RECT rect))
            {
                double barLeft = rect.Left / dpi;
                double barTop = rect.Top / dpi;
                double barBottom = rect.Bottom / dpi;

                double x = Math.Clamp(barLeft, area.Left + 8, Math.Max(area.Left + 8, area.Right - Width - 8));
                double y = barBottom + 6;
                if (y + Height > area.Bottom - 8) y = barTop - Height - 6;
                if (y < area.Top + 8) y = Math.Max(area.Top + 8, area.Bottom - Height - 8);

                Left = x;
                Top = y;
                return;
            }

            PlaceAtCursor(area, dpi);
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "面板定位");
        }
    }

    /// <summary>
    /// 贴鼠标：把窗口的左上角放在指针右下方一点点，然后夹进工作区。
    ///
    /// 为什么不是"以指针为中心"：网格页是**要接着操作**的东西（点格子），
    /// 居中的话指针正好压在一颗格子上，用户松手就可能误触发。放右下角则
    /// 指针停在标题/空白处，第一下点击是"我要选那一格"。
    /// </summary>
    private void PlaceAtCursor(Rect area, double dpi)
    {
        int x = 0, y = 0;
        bool got = false;
        try { got = NativeMethods.GetCursorPos(out NativeMethods.POINT pt); x = pt.X; y = pt.Y; }
        catch (Exception ex) { CoreLog.Swallow(ex, "读鼠标位置"); }

        if (!got)
        {
            /* 连鼠标位置都读不到（会话切换 / 安全桌面）：摆在工作区正中。
             * 这一档存在的唯一理由是"绝不把 Left/Top 留在 NaN"。 */
            Left = area.Left + Math.Max(8, (area.Width - Width) / 2);
            Top = area.Top + Math.Max(8, (area.Height - Height) / 2);
            return;
        }

        double px = x / dpi;
        double py = y / dpi;

        double left = px + 12;
        double top = py + 12;
        if (left + Width > area.Right - 8) left = px - Width - 12;
        if (top + Height > area.Bottom - 8) top = py - Height - 12;

        Left = Math.Clamp(left, area.Left + 8, Math.Max(area.Left + 8, area.Right - Width - 8));
        Top = Math.Clamp(top, area.Top + 8, Math.Max(area.Top + 8, area.Bottom - Height - 8));
    }

    /// <summary>窗口宽度的第一次落地（构造期 Body 还没量过，按窗口宽反推）。</summary>
    private void OnBodySizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged) return;
        UpdateColumns();
    }

    private void UpdateColumns()
    {
        GridPageMetrics before = _metrics;
        RecalculateMetrics();

        /* 只有列数变了才重切行 —— 但格高 / 间距变了也得重建行对象，
         * 因为它们被写进了 <see cref="PanelRowBlock"/>（模板绑的是行上的值）。
         * 三样一起比，比"只比列数"安全：少比一个就是"拖一下格子高没反应"。 */
        bool changed = before.Columns != _metrics.Columns
                       || before.CellHeight != _metrics.CellHeight
                       || before.Gap != _metrics.Gap
                       || before.Corner != _metrics.Corner;
        if (!changed) return;

        Rechunk();
    }

    private void OnBlockScrollChanged(object sender, ScrollChangedEventArgs e) => RequestVisibleIcons();

    // ── 页签 ──

    /// <summary>
    /// 裁决默认页签：建过页 → 「我的页」；没建过 → 「全部引擎」。
    ///
    /// <c>INPUTPLUS_PANEL_TAB=grid|pages</c> 只给出图取证用（两份配置各拍一张）。
    /// </summary>
    private void ResolveInitialTab()
    {
        string forced = Environment.GetEnvironmentVariable("INPUTPLUS_PANEL_TAB") ?? "";
        PanelTab tab;
        if (string.Equals(forced, "grid", StringComparison.OrdinalIgnoreCase)) tab = PanelTab.All;
        else if (string.Equals(forced, "pages", StringComparison.OrdinalIgnoreCase)) tab = PanelTab.Pages;
        /* 独立弹层（动作 / 预览）默认落在**格子**那一屏：它是"一屏格子按页摆"的
         * 那个功能本身，落到竖列表上会让人以为"网格页就是一张清单"。
         * 老路径（从横条打开）保持"建过页就先看我的页"。 */
        else if (_launch.Standalone) tab = PanelTab.All;
        else tab = _hasPages ? PanelTab.Pages : PanelTab.All;

        _panelReady = true;
        ShowTab(tab);
    }

    /// <summary>切页签。两个宿主（块列表 / 竖列表）在同一格里，靠可见性互换。</summary>
    private void ShowTab(PanelTab tab)
    {
        if (tab == PanelTab.Pages && !_hasPages) tab = PanelTab.All;
        _tab = tab;
        bool pages = tab == PanelTab.Pages;

        /* 页签条只在建过页时出现 —— 老用户看到的还是"点开就是一屏引擎"，
         * 不会多出一个只有一个选项的控件（PRD §5.2）。 */
        TabStrip.Visibility = _hasPages ? Visibility.Visible : Visibility.Collapsed;

        PillHost.Visibility = pages || _launch.Standalone ? Visibility.Collapsed : Visibility.Visible;
        PageBar.Visibility = pages ? Visibility.Visible : Visibility.Collapsed;
        BlockList.Visibility = pages ? Visibility.Collapsed : Visibility.Visible;
        ItemList.Visibility = pages ? Visibility.Visible : Visibility.Collapsed;

        ApplyTabVisuals();

        if (pages)
        {
            RefreshMembership();
            ApplyFilter();
        }
        else
        {
            ApplyPanelFilter();
        }
    }

    private void ApplyTabVisuals()
    {
        StyleTabButton(TabAllButton, _tab == PanelTab.All);
        StyleTabButton(TabPagesButton, _tab == PanelTab.Pages);
    }

    private void StyleTabButton(Button button, bool selected)
    {
        try
        {
            if (selected)
            {
                button.SetResourceReference(Control.BackgroundProperty, "Brush.AccentSoft");
                button.SetResourceReference(Control.ForegroundProperty, "Brush.Accent");
            }
            else
            {
                /* ClearValue 让样式默认值（透明底 / 次级字色）回来 —— 面板开着时切主题也跟着变。 */
                button.ClearValue(Control.BackgroundProperty);
                button.ClearValue(Control.ForegroundProperty);
            }
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "面板页签配色");
        }
    }

    private void OnTabAllClick(object sender, RoutedEventArgs e) => ShowTab(PanelTab.All);

    private void OnTabPagesClick(object sender, RoutedEventArgs e) => ShowTab(PanelTab.Pages);

    // ── 入场动画 ──

    /// <summary>
    /// 先把三段的起点摆好（不播），否则 Show() 到 Loaded 之间那一帧会"先全亮再从头淡"。
    ///
    /// 只在**两个开关都开**时才动：<see cref="BarSettings.Animations"/>（用户开关）
    /// 且 <c>SystemParameters.ClientAreaAnimation</c>（系统"减少动态效果"）。
    /// </summary>
    private void PrepareIntro()
    {
        if (!_bar.Animations || !SystemParameters.ClientAreaAnimation) return;

        PanelRoot.Opacity = 0;
        HeadSlide.Y = BarTokens.Anim.RiseOffsetY;
        BodySlide.Y = BarTokens.Anim.RiseOffsetY;
        FootSlide.Y = BarTokens.Anim.RiseOffsetY;
        Head.Opacity = 0;
        Body.Opacity = 0;
        Foot.Opacity = 0;
    }

    private void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        PlayIntro();
        RequestVisibleIcons();
        /* 布局完成之后再看一眼视口：构造期 ScrollViewer 还没量出高度，
         * 第一屏的图标要等到这一刻才排得准。 */
        Dispatcher.BeginInvoke(new Action(RequestVisibleIcons), DispatcherPriority.Loaded);
    }

    private void PlayIntro()
    {
        if (_introPlayed) return;
        _introPlayed = true;

        try
        {
            if (!_bar.Animations || !SystemParameters.ClientAreaAnimation)
            {
                PanelRoot.Opacity = 1;
                Head.Opacity = 1;
                Body.Opacity = 1;
                Foot.Opacity = 1;
                HeadSlide.Y = 0;
                BodySlide.Y = 0;
                FootSlide.Y = 0;
                return;
            }

            IEasingFunction ease = BarTokens.Anim.Ease();

            /* 本体只淡入、**不带 transform**（P0-7 硬约束）。 */
            PanelRoot.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(BarTokens.Anim.PanelFadeMs))
                {
                    EasingFunction = ease,
                });

            Rise(Head, HeadSlide, 0, ease);
            Rise(Body, BodySlide, BarTokens.Anim.BodyDelayMs, ease);
            Rise(Foot, FootSlide, BarTokens.Anim.FootDelayMs, ease);
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "面板入场动画");
        }
    }

    /// <summary>一段的落位：透明度 + 从上方 <see cref="BarTokens.Anim.RiseOffsetY"/> 落到 0。</summary>
    private static void Rise(FrameworkElement element, TranslateTransform slide, int delayMs, IEasingFunction ease)
    {
        var duration = TimeSpan.FromMilliseconds(BarTokens.Anim.PanelRiseMs);
        var begin = TimeSpan.FromMilliseconds(delayMs);

        element.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0.0, 1.0, duration) { BeginTime = begin, EasingFunction = ease });
        slide.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(BarTokens.Anim.RiseOffsetY, 0.0, duration) { BeginTime = begin, EasingFunction = ease });
    }

    // ── 尺寸抓手 ──

    private void OnGripDown(object sender, MouseButtonEventArgs e)
    {
        _gripping = true;
        _gripStart = e.GetPosition(this);
        _gripWidth = Width;
        _gripHeight = Height;
        ResizeGrip.CaptureMouse();
        e.Handled = true;
    }

    private void OnGripMove(object sender, MouseEventArgs e)
    {
        if (!_gripping) return;

        Point point = e.GetPosition(this);
        double width = Math.Clamp(_gripWidth + (point.X - _gripStart.X),
                                  BarTokens.Panel.MinWidth, BarTokens.Panel.MaxWidth);
        double maxHeight = Math.Max(BarTokens.Panel.MinHeight,
                                    SystemParameters.WorkArea.Height * BarTokens.Panel.MaxHeightRatio);
        double height = Math.Clamp(_gripHeight + (point.Y - _gripStart.Y),
                                   BarTokens.Panel.MinHeight, maxHeight);

        Width = width;
        Height = height;
    }

    private void OnGripUp(object sender, MouseButtonEventArgs e)
    {
        if (!_gripping) return;
        _gripping = false;
        ResizeGrip.ReleaseMouseCapture();
        RememberSize();
    }

    /// <summary>
    /// 记住用户拖出来的尺寸。只存"用户真的拖过"的那两个数 —— 构造里那套默认值
    /// 一旦被写进配置，就再也分不清"没设过"与"设成了 560"（设计 §7 R6）。
    /// </summary>
    private void RememberSize()
    {
        if (!ReferenceEquals(_bar, _host.Settings.Bar)) return;

        int width = (int)Math.Round(Width);
        int height = (int)Math.Round(Height);
        if (_bar.PanelWidth == width && _bar.PanelHeight == height) return;

        _bar.PanelWidth = width;
        _bar.PanelHeight = height;
        try { SettingsStore.RequestSave(_host.Settings); }
        catch (Exception ex) { CoreLog.Swallow(ex, "记住面板尺寸"); }
    }

    // ── 键盘 / 关闭 ──

    /// <summary>Esc 两段式：搜索框有字 → 清空（停在原大类）；没字 → 关窗（设计 §3.5.4）。</summary>
    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;

        if ((SearchBox.Text ?? "").Length > 0)
        {
            SearchBox.Text = "";
            SearchBox.Focus();
            return;
        }
        Close();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _disposed = true;
        try { _pump.Dispose(); } catch (Exception ex) { CoreLog.Swallow(ex, "关面板图标泵"); }

        _host.Bar?.SetExtraWindow(IntPtr.Zero);

        /* 只释放自己 acquire 的那一次。计数下限夹 0，多一次也无害
         * （<c>AppHost.Windows.ShowBarGrid</c> 的 catch 里还会兜一次）。 */
        if (!_holdTaken) return;
        _holdTaken = false;
        _host.Bar?.HoldBarOpen(false);
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    // ── 二维码（保留既有功能）──

    /// <summary>
    /// 二维码的来源文字：**优先用进来时带的选中文字**，没有选中时退到搜索框里的字。
    ///
    /// 为什么不是只看搜索框：这个窗里的搜索框是"筛引擎"用的，用户打开它的时候
    /// 脑子里想的是"我刚选的那段字"，不是"我刚才敲的过滤词"。
    /// </summary>
    private string QrSource => HasText ? _text.Trim() : (SearchBox.Text ?? "").Trim();

    private void RefreshQrButton()
    {
        try { QrButton.IsEnabled = QrSource.Length > 0; }
        catch (Exception ex) { CoreLog.Swallow(ex, "面板二维码按钮"); }
    }

    private void OnQr(object sender, RoutedEventArgs e)
    {
        try
        {
            string source = QrSource;
            if (source.Length == 0)
            {
                StatusText.Text = InputPlus.Core.Qa.QrCode.EmptyText;
                return;
            }

            /* 非模态 Show()：面板开着的时候横条必须一直在，
             * Owner 指过来只是为了跟着这个窗居中、并且被它压住。 */
            var window = new QrWindow(source) { Owner = this };
            window.Show();
        }
        catch (Exception ex)
        {
            CoreLog.Error("打开二维码窗失败", ex);
            StatusText.Text = "打开二维码窗失败：" + ex.Message;
        }
    }

    // ── 共用 ──

    /// <summary>执行之后记一笔「最近使用」。两个页签共用同一条写入口（设计 §3.6）。</summary>
    private void RememberPick(string name)
    {
        try
        {
            _bar.RememberRecent(name);
            /* 出图取证那条路上 _bar 是副本，写活配置就会把样例数据带进 settings.json。 */
            if (!ReferenceEquals(_bar, _host.Settings.Bar)) return;
            SettingsStore.RequestSave(_host.Settings);
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "记最近使用");
        }
    }
}
