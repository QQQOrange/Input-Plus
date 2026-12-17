using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using InputPlus.Core;
using InputPlus.Core.Windows;
using InputPlus.UI.Theme;
using InputPlus.UI.Views;

namespace InputPlus.UI.Windows;

public partial class MainWindow : Window
{
    private readonly AppHost _host;
    private readonly Dictionary<string, UserControl> _pages = new();

    /// <summary>页面按"最近使用"排序（队尾最新）。用于限制缓存页数。</summary>
    private readonly List<string> _pageOrder = new();

    /// <summary>
    /// 最多缓存几个页面。
    ///
    /// 12 个页面全建出来大约要几十 MB（每个都有自己的列表/绑定/画刷）；
    /// 而用户通常只在 2～3 页之间来回。留 4 个既能秒切，又不至于把内存堆起来。
    /// 被回收的页面会收到 Unloaded（停计时器、退订事件），下次点进来重建即可。
    /// </summary>
    private const int PageCacheLimit = 4;
    private string _current = "";
    private string? _pendingPage;

    /// <summary>
    /// 基础最小尺寸（= XAML 里写的那两个值）。
    ///
    /// 在构造函数里从 XAML 读出来存着，而不是另写一份常量：
    /// 两份数字一旦不同步，"离开按键映射页之后窗口缩不回原来的大小"
    /// 这种问题会非常难查。
    /// </summary>
    private readonly double _baseMinWidth;
    private readonly double _baseMinHeight;

    /* 按键映射页会把窗口撑大（要装下整把键盘）。撑大之后必须能缩回去：
     * WPF 在 MinWidth 变小时**不会**自动缩窗口，于是"进过一次按键映射页，
     * 窗口就永远变宽了" —— 用户还得自己拖回去，而且窗口尺寸如果被记住，
     * 下次启动也是宽的。这里记下撑大前的尺寸，离开那一页时还原。 */
    private bool _grownForKeys;
    private double _grownWidth;
    private double _grownHeight;
    private double _restoreWidth;
    private double _restoreHeight;

    /// <summary>当前主窗口实例（AppHost 需要用它导航到某个页面）。</summary>
    public static MainWindow? Instance { get; private set; }

    public MainWindow(AppHost host)
    {
        _host = host;
        Instance = this;
        InitializeComponent();

        _baseMinWidth = MinWidth;
        _baseMinHeight = MinHeight;

        NavList.SelectedIndex = 0;
        Loaded += OnLoaded;
        StateChanged += OnStateChanged;
        WindowChrome.AttachBorderless(this);
        Closing += OnClosing;
        Closed += OnClosed;
        _host.EnabledChanged += OnEnabledChanged;
        _host.SettingsChanged += UpdateStatus;
    }

    /* Windows 11 会给带 WindowChrome 的窗口画一圈强调色边框/外发光。
     * 这个软件的外壳是自绘的，不需要系统再描一圈 —— 边框统一交给
     * WindowChrome.AttachBorderless（它会在加载 / 激活 / 最大化 / DPI 变化 /
     * 换主题时反复把边框设成"无"，单设一次会被系统重画回去）。 */

    /// <summary>
    /// 窗口真的关掉之后（用户关掉了「关闭时最小化到托盘」）：
    /// 退订宿主事件、清掉静态实例。
    ///
    /// 不退订的话，宿主的事件会一直握着这个已经关闭的窗口 ——
    /// 之后再新建一个主窗口，同一个事件上就挂着两个处理者
    /// （死窗口 + 活窗口），既泄漏又会让状态刷新做两遍。
    /// </summary>
    private void OnClosed(object? sender, EventArgs e)
    {
        _host.EnabledChanged -= OnEnabledChanged;
        _host.SettingsChanged -= UpdateStatus;
        if (ReferenceEquals(Instance, this)) Instance = null;

        /* 注销"允许按住拖拽"的窗口登记：窗口没了，HWND 可能被复用。 */
        try { Core.HoldDrag.OwnWindowRegistry.Unregister(new WindowInteropHelper(this).Handle); }
        catch (Exception ex) { CoreLog.Swallow(ex, "注销拖拽窗口"); }

        // 页面里也有订阅了宿主事件的（例如「同步与备份」），
        // 走 Unloaded 让它们自己退订 —— 关闭窗口时 WPF 不保证会发 Unloaded，
        // 所以这里显式通知一次。
        foreach (var page in _pages.Values)
        {
            if (page is FrameworkElement fe) fe.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {

        /* ApplyShell 而不是 Apply：后者会把系统可见边框压成 0，Win11 的圆角
         * 正好画在那圈边框上，主窗口就成了直角（见 WindowChrome.ApplyShell 注释）。 */
        WindowChrome.ApplyShell(this, ThemeManager.Current == ThemeManager.Mode.Dark ||
                                      (ThemeManager.Current == ThemeManager.Mode.System && ThemeManager.IsDarkSystem));
        WindowChrome.EnableRounded(this);

        /* 按住拖拽也要能在本程序自己的窗口上用：把主窗口登记进白名单。
         * 其余自家窗口（附加菜单 / OSD / Toast / 手势覆盖层）不登记，照旧跳过 ——
         * 它们铺在屏幕上，被误拖走会让界面乱掉。 */
        try { Core.HoldDrag.OwnWindowRegistry.Register(new WindowInteropHelper(this).Handle); }
        catch (Exception ex) { CoreLog.Swallow(ex, "登记拖拽窗口"); }
        UpdateStatus();
        ClampToWorkArea();
        // 首次运行且没有指定页面时，自动停在“快速上手”
        if (_pendingPage == null && !_host.Settings.Global.OnboardingDone)
        {
            Navigate("guide");
        }
    }

    /// <summary>
    /// 右侧那张圆角卡片跟着窗口状态变形：正常时浮起（四周留 8px 缝、圆角 16、1px 描边），
    /// 最大化时铺满（缝、圆角、描边全收掉）。
    ///
    /// 不这么做的话，最大化之后屏幕四角会露出 8px 的侧栏色，圆角也留在屏幕上显得怪。
    /// </summary>
    private void UpdateContentCard()
    {
        bool max = WindowState == WindowState.Maximized;
        ContentCard.Margin = max ? new Thickness(0) : new Thickness(8);
        ContentCard.CornerRadius = max ? new CornerRadius(0) : new CornerRadius(InputPlus.UI.ThemeMetrics.RadiusCard);
        ContentCard.BorderThickness = max ? new Thickness(0) : new Thickness(1);
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        BorderThickness = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
        UpdateContentCard();
        UpdateMaxButton();
        if (WindowState == WindowState.Normal) ClampToWorkArea();
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (ShouldExitOnClose(_host.Settings.Global.CloseToTray, _host.Exiting))
        {
            /* 用户把「关闭时最小化到托盘」关掉了 —— 这是"点 × 就退出程序"的意思
             * （设置项注释与界面文案都是这么写的）。
             *
             * 以前这里什么都不做：窗口关掉了，但 ShutdownMode 是 OnExplicitShutdown，
             * 没有任何人调 Shutdown —— 于是**托盘图标和键盘钩子都还在跑**。
             * 用户以为自己退了程序，结果按住 CapsLock 依旧满屏快捷键。
             *
             * 现在交给 ExitApp 统一收尾（落盘、统计、托盘、退出同步都走那一条路），
             * 并取消这次 Closing，避免窗口先关、退出流程再动它。 */
            e.Cancel = true;
            /* 重建索引期间点 × 也是"要退出"，同样先确认一句（见 ExitGuard）。
             * 放在 e.Cancel 之后：用户选「继续重建」时窗口必须**留在原地**。 */
            if (!InputPlus.UI.ExitGuard.ConfirmExitWhileIndexing()) return;
            _host.ExitApp();
            return;
        }

        if (!_host.Exiting)
        {
            e.Cancel = true;
            Hide();

            /* 先隐藏，再等界面空闲时回收工作集。OnClosing 里同步做 GC 会让
             * 窗口还停在屏幕上时卡住好几百毫秒。 */
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle,
                new Action(_host.TrimWorkingSet));
        }
    }

    /// <summary>
    /// 点 × 时该不该真的退出。
    ///
    /// 拆成纯函数是为了能被自检钉住：这里一旦判错，症状是
    /// "窗口没了但程序还在后台接管键盘"，用户很难联想到设置项。
    /// </summary>
    internal static bool ShouldExitOnClose(bool closeToTray, bool exiting)
        => !closeToTray && !exiting;

    /// <summary>
    /// 侧栏页面的**唯一顺序表**：下标 = NavList 里 ListBoxItem 的位置。
    ///
    /// 这张表必须和 MainWindow.xaml 里 NavList 的项**同序**。
    /// v4.5.10 就吃过一次亏：删掉「翻译」页时只改了 XAML、没改这里的映射，
    /// 结果点「宏」高亮跑到「触发键与层」、点「关于」拿到越界下标。
    /// 现在索引统一由这张表算出来，不再散落在一个 switch 里。
    ///
    /// v1.9.22：「宏工作流」从「剪贴板」后面挪到了「别名替换」后面（用户要求）。
    /// 两处都要改 —— 只改 XAML 的话，页面还没建出来时的兜底下标会整体后移一位。
    /// </summary>
    internal static readonly string[] NavOrderForTest =
    {
        "guide", "keys", "layers", "qbar", "gestures", "scroll", "holddrag",
        "hotstrings", "macros", "clipboard", "backup", "settings", "test", "help", "about",
    };

    /// <summary>页面名 → 侧栏下标；未知页面退回第一项（和原来 switch 的 _ => 0 一致）。</summary>
    private int NavIndexOf(string page)
    {
        /* 以 XAML 里的**实际顺序**为准：侧栏是一排手写的 ListBoxItem，再抄一张数组下来
         * 必然有对不上的一天（v4.5.10：只改 XAML 没改表，点「宏」高亮跑到「触发键与层」）。
         * 那张表只作"控件还没建出来"时的兜底，不再参与正常路径。 */
        for (int i = 0; i < NavList.Items.Count; i++)
        {
            if (NavList.Items[i] is ListBoxItem item &&
                string.Equals(item.Tag as string, page, StringComparison.Ordinal))
                return i;
        }

        int fallback = Array.IndexOf(NavOrderForTest, page);
        return fallback >= 0 ? fallback : 0;
    }

    public void Navigate(string page)
    {
        _pendingPage = page;
        int index = NavIndexOf(page);
        if (NavList.SelectedIndex != index) NavList.SelectedIndex = index;
        else ShowPage(page);
    }

    /// <summary>
    /// 滚到「Qbar 面板 → 文件对话框浮层」那张卡（浮条菜单的「设置」用）。
    /// 页面还没建出来时什么都不做 —— 调用方是先 Navigate 再排这一下的。
    /// </summary>
    public void ScrollToFileDialogSettings()
    {
        if (_pages.TryGetValue("qbar", out var page) && page is QbarSettingsView view)
        {
            view.ScrollToFileDialogBar();
            Core.CoreLog.Info("[浮条] 已滚到文件对话框设置卡");
        }
        else
        {
            Core.CoreLog.Info("[浮条] 滚到设置卡：qbar 页还没建出来");
        }
    }

    /// <summary>按需创建页面：只有真正打开过的页面才会构建可视化树，启动更快、内存更省。</summary>
    /// <summary>把某页记到"最近使用"队尾。</summary>
    private void TouchPage(string page)
    {
        _pageOrder.Remove(page);
        _pageOrder.Add(page);
    }

    /// <summary>
    /// 缓存页数超限时，回收最久没用的（当前页永远留着）。
    /// 回收前手动发一次 Unloaded：页面被移除出可视树时，WPF 不一定发这个事件，
    /// 而好几个页面靠它停计时器 / 退订宿主事件。
    /// </summary>
    private void TrimPageCache()
    {
        while (_pages.Count > PageCacheLimit)
        {
            string? victim = _pageOrder.FirstOrDefault(p => p != _current && _pages.ContainsKey(p));
            if (victim == null) break;

            var view = _pages[victim];
            _pages.Remove(victim);
            _pageOrder.Remove(victim);

            try
            {
                if (view is FrameworkElement fe)
                    fe.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
            }
            catch (Exception ex) { Core.CoreLog.Swallow(ex, "回收页面缓存"); }

            Core.CoreLog.Info($"页面缓存回收：{victim}（当前缓存 {_pages.Count} 页）");
        }
    }

    /// <summary>
    /// 设置页改了影响键盘外观的东西（例如触发键星标大小）时，让已缓存的键盘页立刻重画。
    /// 键盘页是缓存复用的，不主动刷新的话要等用户切走再切回来才看得到变化。
    /// </summary>
    public void RefreshCachedKeysPage()
    {
        if (_pages.TryGetValue("keys", out var page) && page is KeysView keys)
            keys.Refresh();
    }

    public UserControl GetPage(string page)
    {
        TouchPage(page);
        if (_pages.TryGetValue(page, out var cached)) return cached;

        UserControl view = page switch
        {
            "keys" => new KeysView(),
            "hotstrings" => new HotstringView(),
            "qbar" => new QbarSettingsView(),
            "clipboard" => new ClipboardView(),
            "macros" => new MacrosView(),
            "layers" => new LayersView(),
            "gestures" => new GesturesView(),
            "scroll" => new ScrollView(),
            "holddrag" => new HoldDragView(),
            "backup" => new BackupView(),
            "settings" => new SettingsView(),
            "test" => new KeyTestView(),
            "help" => new HelpView(),
            "about" => new AboutView(),
            _ => new GuideView(),
        };

        switch (view)
        {
            case GuideView g: g.Initialize(_host); break;
            case KeysView k: k.Initialize(_host); break;
            case HotstringView hs: hs.Initialize(_host); break;
            case QbarSettingsView q: q.Initialize(_host); break;
            case ClipboardView c: c.Initialize(_host); break;
            case MacrosView m: m.Initialize(_host); break;
            case LayersView lv: lv.Initialize(_host); break;
            case GesturesView gv: gv.Initialize(_host); break;
            case ScrollView sv: sv.Initialize(_host); break;
            case HoldDragView hd: hd.Initialize(_host); break;
            case BackupView bv: bv.Initialize(_host); break;
            case SettingsView s: s.Initialize(_host); break;
            case KeyTestView kt: kt.Initialize(_host); break;
            case HelpView h: h.Initialize(_host); break;
            case AboutView a: a.Initialize(_host); break;
        }

        _pages[page] = view;
        TrimPageCache();

        return view;
    }

    private void ShowPage(string page)
    {
        if (_current == page && PageHost.Content != null) return;
        _current = page;

        var view = GetPage(page);
        PageHost.Content = view;
        ApplyPageMinimum(view);

        (PageTitle.Text, PageBadge.Text) = page switch
        {
            "guide" => (Loc.T("快速上手"), Loc.T("3 分钟学会")),
            "keys" => (Loc.T("按键映射"), Loc.T("可视化编辑")),
            "hotstrings" => (Loc.T("别名替换"), Loc.T("别名 · 空格展开")),
            "qbar" => (Loc.T("Qbar 面板"), Loc.T("搜索 · 启动 · 计算")),
            "clipboard" => (Loc.T("剪贴板"), Loc.T("独立剪贴板")),
            "macros" => (Loc.T("宏工作流"), Loc.T("录制并绑定")),
            "layers" => (Loc.T("触发键与层"), Loc.T("多触发键 · 10 层")),
            "gestures" => (Loc.T("鼠标手势"), Loc.T("画一笔 · 执行一个动作")),
            "scroll" => (Loc.T("平滑滚动"), Loc.T("滚轮 · 缓动曲线")),
            "holddrag" => (Loc.T("按住拖拽"), Loc.T("按住触发键 · 拖动 / 缩放窗口")),
            "backup" => (Loc.T("同步与备份"), Loc.T("WebDAV · 导入导出")),
            "settings" => (Loc.T("设置"), Loc.T("全局选项")),
            "test" => (Loc.T("测试"), Loc.T("按键 · 切层 · 诊断")),
            "help" => (Loc.T("快捷键速查"), Loc.T("随时查看")),
            "about" => (Loc.T("关于"), Loc.T("版本与更新")),
            _ => ("Input Plus", ""),
        };

        switch (view)
        {
            case GuideView g: g.Refresh(); break;
            case KeysView k: k.Refresh(); break;
            case ClipboardView c: c.Refresh(); break;
            case SettingsView s: s.Refresh(); break;
            case KeyTestView kt: kt.Refresh(); break;
            case QbarSettingsView q: q.Refresh(); break;
            case MacrosView mv: mv.Reload(); break;
            case LayersView lvw: lvw.Reload(); break;
            case GesturesView gvw: gvw.Refresh(); break;
            case ScrollView svw: svw.Refresh(); break;
            case HoldDragView hdw: hdw.Refresh(); break;
            case BackupView bvw: bvw.Refresh(); break;
            case HelpView h: h.Refresh(); break;
            case AboutView a: a.Refresh(); break;
        }

        // 轻量淡入，切换页面不会“硬闪”。
        // 用 FillBehavior.Stop 并且不持有动画对象，避免动画结束后仍在每帧刷新。
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140))
        {
            FillBehavior = FillBehavior.Stop,
        };
        fade.Completed += (_, _) => PageHost.BeginAnimation(OpacityProperty, null);
        PageHost.Opacity = 1;
        PageHost.BeginAnimation(OpacityProperty, fade);
        UpdateStatus();
    }

    /// <summary>
    /// 纯键盘操作：Ctrl+Tab / Ctrl+Shift+Tab 在页面之间来回切。
    ///
    /// 侧栏本身用 ↑/↓ 就能选（ListBox 自带），但焦点在输入框里时够不着侧栏，
    /// 加一个全局切换键，键盘用户不用去摸鼠标。
    /// </summary>
    private void OnWindowPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        /* Ctrl+K：全局搜索（页面 / 别名 / 触发键 / 绑定）。 */
        if (e.Key == System.Windows.Input.Key.K &&
            (System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Control) != 0)
        {
            OpenSearchPalette();
            e.Handled = true;
            return;
        }

        if (e.Key != System.Windows.Input.Key.Tab) return;
        if ((System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Control) == 0) return;

        int count = NavList.Items.Count;
        if (count == 0) return;

        int current = NavList.SelectedIndex;
        int step = (System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Shift) != 0 ? -1 : 1;
        int next = ((current < 0 ? 0 : current) + step + count) % count;

        NavList.SelectedIndex = next;
        if (NavList.ItemContainerGenerator.ContainerFromIndex(next) is ListBoxItem item)
            item.Focus();

        e.Handled = true;
    }

    private void OnSearchClick(object sender, RoutedEventArgs e) => OpenSearchPalette();

    /// <summary>打开 Ctrl+K 搜索面板；选中结果后跳转（别名会顺带选中那一条）。</summary>
    private void OpenSearchPalette()
    {
        /* 索引 = 全部功能：页面 + 页面里的设置项 + 动作目录 + 手势/宏/脚本/菜单/别名/绑定。 */
        var hits = InputPlus.Core.Search.GlobalSearch.Build(
            _host.Settings, Loc.T, _host.Actions.Items);
        var picked = SearchPaletteWindow.Pick(this, hits);
        if (picked == null) return;

        if (picked.AliasTrigger != null)
            _host.PendingAliasTrigger = picked.AliasTrigger;

        if (picked.Page != null)
        {
            ShowPage(picked.Page);

            /* 左侧导航高亮跟着走，不然标题变了导航还停在旧项。 */
            foreach (var item in NavList.Items)
            {
                if (item is ListBoxItem li && li.Tag is string tag && tag == picked.Page)
                {
                    NavList.SelectedItem = li;
                    break;
                }
            }
        }
    }

    private void OnNavSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (NavList.SelectedItem is ListBoxItem item && item.Tag is string tag)
            ShowPage(tag);
    }

    /// <summary>
    /// 把窗口夹进当前显示器工作区。默认 1240×800 在 1366×768 / 高缩放下会超出屏幕，
    /// 首次打开时底部的保存/测试按钮会看不见。
    /// </summary>
    private void ClampToWorkArea()
    {
        if (WindowState != WindowState.Normal) return;
        if (!ScreenPlacement.TryGetWorkAreaDip(this, out var wa)) return;

        MinWidth = Math.Min(_baseMinWidth, Math.Max(320, wa.Width - 8));
        MinHeight = Math.Min(_baseMinHeight, Math.Max(300, wa.Height - 8));

        if (!double.IsNaN(Width)) Width = Math.Clamp(Width, MinWidth, wa.Width);
        if (!double.IsNaN(Height)) Height = Math.Clamp(Height, MinHeight, wa.Height);

        if (!double.IsNaN(Left) && !double.IsNaN(Top))
        {
            Left = Math.Clamp(Left, wa.Left, Math.Max(wa.Left, wa.Right - Width));
            Top = Math.Clamp(Top, wa.Top, Math.Max(wa.Top, wa.Bottom - Height));
        }
    }

    /// <summary>
    /// 页面能缩到多小，由页面自己说了算。
    ///
    /// 按键映射页要完整显示一把 108 键键盘：窗口太窄只能把键帽压糊，
    /// 所以它按用户选的档位报一个"装得下"的尺寸，这里设成 MinWidth/MinHeight。
    ///   · 换大档 → MinWidth 变大，WPF 会顺手把当前窗口撑到装得下；
    ///   · 换小档 → MinWidth 变小，窗口可以再缩回去；
    ///   · 换到别的页 → 回到基础值，不让键盘页的尺寸绑住整个程序。
    ///
    /// 屏幕本身比要求还小时（1366 笔记本选"特大"）夹到工作区大小：
    /// 否则窗口会宽到屏幕外面，右边那排按钮点都点不到。
    /// </summary>
    internal void ApplyPageMinimum(UserControl view)
    {
        if (view is KeysView keys)
        {
            var (needW, needH) = keys.RequiredWindowSize();
            if (!ScreenPlacement.TryGetWorkAreaDip(this, out var wa))
                wa = SystemParameters.WorkArea;   // 极老系统/句柄尚未建立时的兜底
            double targetW = Math.Min(needW, Math.Max(480, wa.Width - 24));
            double targetH = Math.Min(needH, Math.Max(400, wa.Height - 24));

            /* 记下"撑大之前"的尺寸，离开这一页时还原。
             *
             * 顺序很关键：必须在**改 MinWidth 之前**判断，因为一改 MinWidth
             * 窗口就会立刻被撑大，之后再比就永远是"已经够大"，还原逻辑不会触发。
             * 也只在窗口确实被顶大时记一次；用户自己拖大了就不动他。 */
            if (!_grownForKeys && WindowState == WindowState.Normal
                && (Width < targetW - 0.5 || Height < targetH - 0.5))
            {
                _grownForKeys = true;
                _restoreWidth = Width;
                _restoreHeight = Height;
                _grownWidth = Math.Max(Width, targetW);
                _grownHeight = Math.Max(Height, targetH);
            }

            MinWidth = targetW;
            MinHeight = targetH;

            /* 窗口被 MinWidth 撑大时是往**右边/下边**长的，Left 不动。
             * 如果原来窗口居中，长完就会有一部分跑到屏幕外 ——
             * 表现是右边那排按钮和「恢复默认」点不到。这里把它推回工作区。 */
            if (WindowState == WindowState.Normal)
            {
                if (Left + MinWidth > wa.Right) Left = Math.Max(wa.Left, wa.Right - MinWidth);
                if (Top + MinHeight > wa.Bottom) Top = Math.Max(wa.Top, wa.Bottom - MinHeight);
            }
            return;
        }

        MinWidth = _baseMinWidth;
        MinHeight = _baseMinHeight;

        /* 小屏/高缩放下基础最小尺寸本身也可能大于工作区；始终以当前屏幕为准。 */
        if (ScreenPlacement.TryGetWorkAreaDip(this, out var baseWa))
        {
            MinWidth = Math.Min(MinWidth, Math.Max(320, baseWa.Width - 8));
            MinHeight = Math.Min(MinHeight, Math.Max(300, baseWa.Height - 8));
        }

        /* 离开按键映射页：把窗口缩回进入前的尺寸。
         *
         * 只在"当前尺寸还是我们撑出来的那个"时还原 ——
         * 如果用户在这期间自己拖过大小（或最大化过），就尊重他的选择。 */
        if (_grownForKeys)
        {
            _grownForKeys = false;
            if (WindowState == WindowState.Normal
                && Math.Abs(Width - _grownWidth) < 1.5
                && Math.Abs(Height - _grownHeight) < 1.5)
            {
                Width = Math.Max(MinWidth, _restoreWidth);
                Height = Math.Max(MinHeight, _restoreHeight);
            }
        }
    }

    private void UpdateStatus()
    {
        bool enabled = _host.Engine.Enabled;
        StatusText.Text = enabled ? Loc.T("正在运行") : Loc.T("已暂停 · 热键、手势、滚动、拖拽都停");
        StatusDot.Fill = (System.Windows.Media.Brush)FindResource(enabled ? "Brush.Success" : "Brush.Warning");
        HookText.Text = !enabled
            ? Loc.T("已暂停，钩子都卸下了")
            : _host.HookAlive ? Loc.T("键盘钩子正常") : Loc.T("键盘钩子未生效");
        // 标题栏改成图标按钮（m01050）：暂停/恢复用字形区分，E769 暂停、E768 恢复。
        // 字形要按当前状态走，所以不能写死在 XAML 里；ToolTip 与读屏名字一起换。
        PauseButton.Content = enabled ? "\uE769" : "\uE768";
        PauseButton.ToolTip = enabled ? Loc.T("暂停") : Loc.T("恢复");
        System.Windows.Automation.AutomationProperties.SetName(PauseButton, enabled ? Loc.T("暂停") : Loc.T("恢复"));
        PauseButton.Foreground = (System.Windows.Media.Brush)FindResource(enabled ? "Brush.TextSecondary" : "Brush.Accent");
    }

    private void OnEnabledChanged(bool enabled) => UpdateStatus();

    private void OnPauseClick(object sender, RoutedEventArgs e) => _host.ToggleEnabled();

    /// <summary>最大化 / 还原（m01050：标题栏补上这颗按钮，以前没最大化后回不去的办法）。</summary>
    private void OnMaximizeClick(object? sender, RoutedEventArgs e)
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    /// <summary>最大化按钮的字形与提示随窗口状态切换：E922 最大化、E923 还原。</summary>
    private void UpdateMaxButton()
    {
        if (MaxButton == null) return;
        bool max = WindowState == WindowState.Maximized;
        MaxButton.Content = max ? "\uE923" : "\uE922";
        string tip = max ? Loc.T("还原") : Loc.T("最大化");
        MaxButton.ToolTip = tip;
        System.Windows.Automation.AutomationProperties.SetName(MaxButton, tip);
    }

    private void OnThemeClick(object sender, RoutedEventArgs e)
    {
        var next = ThemeManager.Current switch
        {
            ThemeManager.Mode.Light => ThemeManager.Mode.Dark,
            ThemeManager.Mode.Dark => ThemeManager.Mode.System,
            _ => ThemeManager.Mode.Light,
        };
        _host.Settings.Global.Theme = ThemeManager.ToSetting(next);
        ThemeManager.Apply(next);
        _host.SaveSettings();
        bool dark = next == ThemeManager.Mode.Dark ||
                    (next == ThemeManager.Mode.System && ThemeManager.IsDarkSystem);
        WindowChrome.Apply(this, dark);
        _host.Notify(next switch
        {
            ThemeManager.Mode.Light => Loc.T("已切换到浅色主题"),
            ThemeManager.Mode.Dark => Loc.T("已切换到深色主题"),
            _ => Loc.T("已跟随系统主题"),
        });
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        if (_host.Settings.Global.CloseToTray)
        {
            Hide();
            /* 藏在托盘里时把工作集还给系统：这时候用户看不到界面，
             * 下次打开慢几十毫秒完全感觉不到，但常驻内存能少一截。
             * 必须等 Hide 完成后再做，别让可见窗口卡在 GC 上。 */
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle,
                new Action(_host.TrimWorkingSet));
        }
        else Close();
    }

    public void ReloadFromSettings()
    {
        /* 先记住当前停在哪一页，再清缓存。
         *
         * 早先是先 `_current = ""` 再问"该显示哪页"，于是永远落到默认的
         * 「快速上手」：改完语言、按 Caps+F5 重新加载、恢复默认设置、
         * 导入配置、恢复备份之后，用户都被弹回第一页，
         * 刚操作的设置页（连着他改的那个下拉框）直接消失。 */
        string keep = _current.Length > 0 ? _current : _pendingPage ?? "guide";

        /* 显式发 Unloaded：页面靠它停计时器、退订宿主事件。直接 Remove 不会保证
         * WPF 发这个事件，旧页面的订阅会继续挂在 AppHost 上。 */
        foreach (var page in _pages.Values)
        {
            if (page is FrameworkElement fe)
                fe.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
        }

        _pages.Clear();
        _pageOrder.Clear();
        PageHost.Content = null;
        _current = "";
        _pendingPage = keep;

        /* 即使窗口正藏在托盘，也要按新设置重建当前页；否则 Show() 回来时
         * 还是旧页面，页面字段也仍指向被替换掉的旧 AppSettings 对象。 */
        ShowPage(keep);
        UpdateStatus();
    }
}
