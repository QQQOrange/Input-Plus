using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using InputPlus.Core;
using InputPlus.Core.Bar;
using InputPlus.Core.Settings;

namespace InputPlus.UI.Views;

/// <summary>
/// 划词搜索页：把 Quick Achieve 那套「选中文字 → 浮出一排引擎」的全部设置搬进主窗口。
///
/// ## 和托盘那个独立窗口的分工
///
/// 两处是**同一份配置的两个入口**（<see cref="AppSettings.Bar"/>）：
///   · 这一页是「改完立刻生效」的页面，跟平滑滚动 / 按住拖拽一致；
///   · 托盘的 <c>BarSettingsWindow</c> 是对话框，它编辑副本、按保存才写回 ——
///     对话框承诺了「取消」，就得真的能取消（那块的历史见那个文件的类注释）。
///
/// 所以这里**不**克隆副本：页面上没有保存按钮，用户改一下就该生效。
/// 反过来说，任何"必须点保存才成立"的语义都不能往这一页上搬。
///
/// ## 为什么列表要延后建
///
/// 780 个 CheckBox 一次建完要几百毫秒，同步建会让「点侧栏 → 页面出现」卡一下。
/// 这里排到空闲优先级：用户先看到页面骨架，列表旋即填满。
/// </summary>
public partial class SelectionView : UserControl
{
    private AppHost? _host;

    /// <summary>回填控件时置位：避免把程序化赋值当成用户操作再存一遍。</summary>
    private bool _sync;

    private bool _listQueued;

    public SelectionView()
    {
        InitializeComponent();

        /* 两类事件都由控件抛，页面负责接线：
         *   · IconEditRequested —— 控件不认识 AppHost，开编辑器是页面的事；
         *   · Changed —— 勾/取消勾一个引擎。**必须接**，否则勾完不落盘：
         *     页面没有"保存"按钮，用户勾了之后切走就全丢了，而且还看不出来。 */
        Engines.IconEditRequested += OnEditIcons;
        Engines.Changed += OnEnginesChanged;

        Loaded += (_, _) =>
        {
            if (_listQueued) return;
            _listQueued = true;
            Dispatcher.BeginInvoke(new Action(Engines.EnsureBuilt), DispatcherPriority.Background);
        };
    }

    public void Initialize(AppHost host)
    {
        _host = host;
        Refresh();
    }

    /// <summary>活配置（不是副本）。页面上的每一次改动都直接落在这上面。</summary>
    private BarSettings Bar => _host!.Settings.Bar;

    public void Refresh()
    {
        if (_host == null) return;

        /* 先让活对象补齐默认值再读：反了会把"还没初始化"的空 Items 摆到界面上，
         * 用户一进页面就看到横条是空的。 */
        _host.Settings.Bar.EnsureDefaults();
        BarSettings bar = Bar;

        _sync = true;
        try
        {
            EnabledBox.IsChecked = bar.Enabled;
            ModeSelect.IsChecked = bar.TriggerMode == "select";
            ModeCtrl.IsChecked = bar.TriggerMode == "ctrl";
            ModeHotkey.IsChecked = bar.TriggerMode == "hotkey";
            ModeActive.IsChecked = bar.TriggerMode == "active";
            ShowTooltipBox.IsChecked = bar.ShowTooltip;

            IconSizeSlider.Value = Math.Clamp(bar.IconSize, 16, 64);
            AlphaSlider.Value = Math.Clamp(bar.Alpha, 30, 100);
            LongPressSlider.Value = Math.Clamp(bar.LongPressMs, 250, 900);
            UpdateSliderTexts();

            Engines.SetChecked(bar.Items);
        }
        finally { _sync = false; }

        RefreshRecent();
        RefreshActiveCaptureLast();
        BuildPerApp();
    }

    // ── 落盘 ──

    /// <summary>
    /// 把界面上的状态写回活配置并落盘。
    ///
    /// 每次勾一个引擎就整份保存一次：设置本来就是几百字节的 JSON，而
    /// <c>SaveSettings</c> 内部是防抖的 —— 为了"少存几次"去攒改动，
    /// 换来的是"改了但没存"这种更难查的问题。
    /// </summary>
    private void Apply()
    {
        if (_sync || _host == null) return;

        try
        {
            BarSettings bar = Bar;

            bar.Enabled = EnabledBox.IsChecked == true;
            bar.TriggerMode = ModeCtrl.IsChecked == true ? "ctrl"
                            : ModeHotkey.IsChecked == true ? "hotkey"
                            : ModeActive.IsChecked == true ? "active"
                            : "select";

            /* ActiveCapture 跟着触发方式走，**不单独留一个勾选框**：
             * 两个开关分别摆出来，用户能调出"选了主动取词但没开 ActiveCapture"
             * 这种自相矛盾的组合，然后横条什么都不做、日志里也看不出为什么。 */
            bar.ActiveCapture = ModeActive.IsChecked == true;
            bar.ShowTooltip = ShowTooltipBox.IsChecked == true;
            bar.IconSize = (int)Math.Round(IconSizeSlider.Value);
            bar.Alpha = (int)Math.Round(AlphaSlider.Value);
            bar.LongPressMs = (int)Math.Round(LongPressSlider.Value);
            bar.Items = Engines.SelectedNames();

            _host.SaveSettings();

            /* 图标大小变了，缓存里的位图尺寸就不对了；横条本身也要按新参数重画。 */
            BarCatalog.ClearIconCache();
            _host.RefreshBar();
        }
        catch (Exception ex)
        {
            CoreLog.Error("保存划词搜索设置失败", ex);
        }
    }

    /// <summary>引擎勾选变了。控件已经把状态记进自己的集合，这里只管落盘。</summary>
    private void OnEnginesChanged() => Apply();

    private void OnAnyChange(object sender, RoutedEventArgs e)
    {
        UpdateSliderTexts();
        Apply();
    }

    /// <summary>三个滑块共用：先把读数刷出来（拖动时实时反馈），再落盘。</summary>
    private void OnSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateSliderTexts();
        Apply();
    }

    private void UpdateSliderTexts()
    {
        if (IconSizeText != null) IconSizeText.Text = (int)Math.Round(IconSizeSlider.Value) + " px";
        if (AlphaText != null) AlphaText.Text = (int)Math.Round(AlphaSlider.Value) + " %";
        if (LongPressText != null) LongPressText.Text = (int)Math.Round(LongPressSlider.Value) + " ms";
    }

    // ── 主动取词 ──

    /// <summary>切到「主动取词」时把上一次的通道与耗时刷一遍（用户立刻能看到它试过没有）。</summary>
    private void OnActiveModeChecked(object sender, RoutedEventArgs e)
    {
        RefreshActiveCaptureLast();
        Apply();
    }

    /// <summary>
    /// 显示上一次主动取词的通道与耗时。
    ///
    /// 为什么要显示："松手弹不出来"是最难自查的一种失效 —— 用户不知道是没发 Ctrl+C、
    /// 发了但程序不认、还是拿到了空文字。把通道名摊在页面上，报问题时一眼定位到哪一段。
    /// </summary>
    private void RefreshActiveCaptureLast()
    {
        try
        {
            if (ActiveCaptureLastText == null) return;
            string channel = SelectionCapture.LastChannel;
            ActiveCaptureLastText.Text = string.IsNullOrEmpty(channel) || channel == SelectionCapture.NoAttempt
                ? BarStrings.ActiveCaptureNoLast
                : string.Format(BarStrings.ActiveCaptureLastFormat, channel, SelectionCapture.LastElapsedMs);
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "刷新主动取词状态");
        }
    }

    // ── 最近用过 ──

    private void RefreshRecent()
    {
        if (RecentText == null || _host == null) return;
        var recent = Bar.Recent;
        RecentText.Text = BarStrings.RecentPrefix +
            (recent.Count == 0 ? BarStrings.RecentNone : string.Join(" / ", recent));
    }

    private void OnClearRecent(object sender, RoutedEventArgs e)
    {
        Bar.Recent.Clear();
        RefreshRecent();
        Apply();
    }

    // ── 按应用 ──

    /// <summary>把 <see cref="BarSettings.PerApp"/> 画成一列（应用名 / 条数 / 停用 / 覆盖 / 删）。</summary>
    private void BuildPerApp()
    {
        PerAppHost.Children.Clear();
        if (_host == null) return;

        if (Bar.PerApp.Count == 0)
        {
            PerAppHost.Children.Add(new TextBlock
            {
                Text = BarStrings.PerAppNone,
                FontSize = 11,
                Margin = new Thickness(0, 2, 0, 2),
                Foreground = Res("Brush.TextTertiary", Color.FromRgb(0x8A, 0x90, 0x9A)),
            });
            return;
        }

        foreach (BarAppRule rule in Bar.PerApp.ToArray())
        {
            PerAppHost.Children.Add(BuildPerAppRow(rule));
        }
    }

    private UIElement BuildPerAppRow(BarAppRule rule)
    {
        var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var name = new TextBlock
        {
            Text = BarAppRules.DisplayName(rule) + "　" +
                  (rule.Disabled ? BarStrings.SuppressShort : (rule.Items.Count + " 个条目")),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = Res("Brush.TextPrimary", Colors.Black),
        };
        row.Children.Add(Place(name, 0));

        var disabled = new CheckBox
        {
            Content = BarStrings.PerAppDisabled,
            FontSize = 11,
            IsChecked = rule.Disabled,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
            Foreground = Res("Brush.TextPrimary", Colors.Black),
        };
        disabled.Checked += (_, _) => { rule.Disabled = true; Apply(); };
        disabled.Unchecked += (_, _) => { rule.Disabled = false; Apply(); };
        row.Children.Add(Place(disabled, 1));

        var useCurrent = new Button
        {
            Content = BarStrings.PerAppUseCurrent,
            FontSize = 11,
            Padding = new Thickness(8, 2, 8, 2),
            Margin = new Thickness(0, 0, 6, 0),
        };
        useCurrent.Click += (_, _) =>
        {
            rule.Items = Engines.SelectedNames();
            BuildPerApp();
            PerAppStatusText.Text = "已用当前勾选覆盖 " + BarAppRules.DisplayName(rule);
            Apply();
        };
        row.Children.Add(Place(useCurrent, 2));

        var remove = new Button
        {
            Content = BarStrings.PerAppRemove,
            FontSize = 11,
            Padding = new Thickness(8, 2, 8, 2),
        };
        remove.Click += (_, _) =>
        {
            Bar.PerApp.Remove(rule);
            BuildPerApp();
            PerAppStatusText.Text = "已删除 " + BarAppRules.DisplayName(rule);
            Apply();
        };
        row.Children.Add(Place(remove, 3));

        return row;
    }

    private static UIElement Place(UIElement element, int column)
    {
        Grid.SetColumn(element, column);
        return element;
    }

    /// <summary>
    /// "添加当前前台应用"：取当前前台 exe 名，塞一条规则（初始条目 = 现在勾选的这些）。
    ///
    /// 用户点这个按钮的时候，前台其实是**本窗口自己**（他会先点一下窗口再点按钮）。
    /// 这不是 bug 而是这个按钮的固有局限 —— 所以按钮旁边那句提示要说清"取的是当前前台"，
    /// 并且取不到时**明说取不到**，而不是默默加一条空规则。
    /// </summary>
    private void OnAddPerApp(object sender, RoutedEventArgs e)
    {
        string app = BarAppRules.CurrentAppName();
        if (app.Length == 0)
        {
            PerAppStatusText.Text = BarStrings.PerAppNoForeground;
            return;
        }

        string normalized = BarAppRules.NormalizeApp(app);
        foreach (BarAppRule existing in Bar.PerApp)
        {
            if (string.Equals(BarAppRules.NormalizeApp(existing.App), normalized, StringComparison.Ordinal))
            {
                PerAppStatusText.Text = BarStrings.PerAppExists;
                return;
            }
        }

        Bar.PerApp.Add(new BarAppRule
        {
            App = normalized,
            Items = Engines.SelectedNames(),
            Disabled = false,
        });
        BuildPerApp();
        PerAppStatusText.Text = "已添加 " + normalized + "（初始条目 = 当前勾选）";
        Apply();
    }

    // ── 图标编辑器 / 迁移 ──

    /// <summary>
    /// 打开图标编辑器。
    ///
    /// 用**非模态**：用户可能想一边调一边看横条变化（保存那一刻就生效），
    /// 模态窗会把横条挡在后面，而横条正是他要看的东西。
    /// </summary>
    private void OnEditIcons()
    {
        if (_host == null) return;
        try
        {
            /* 传当前选中的那个引擎（在勾选列表里点过的话就是它），
             * 否则交给编辑器自己选第一个。页面里编辑的是活配置，不是副本。 */
            var win = new InputPlus.UI.Windows.IconEditorWindow(_host, Bar, Engines.LastTouched)
            {
                Owner = Window.GetWindow(this),
            };
            win.Closed += (_, _) => BarCatalog.ClearIconCache();
            win.Show();
        }
        catch (Exception ex)
        {
            CoreLog.Error("打开图标编辑器失败", ex);
        }
    }

    /// <summary>
    /// 打开 Quick Achieve 迁移窗（先预览、再执行）。
    ///
    /// 走模态 <c>ShowDialog</c>：它会写设置、拷目录，属于"做完了再说"的操作。
    /// 迁移窗自己负责落盘，回来之后重读一遍配置即可。
    /// </summary>
    private void OnQaImport(object sender, RoutedEventArgs e)
    {
        if (_host == null) return;
        try
        {
            var win = new InputPlus.UI.Windows.QaImportWindow(_host) { Owner = Window.GetWindow(this) };
            win.ShowDialog();
            Refresh();
        }
        catch (Exception ex)
        {
            CoreLog.Error("打开迁移窗失败", ex);
        }
    }

    private Brush Res(string key, Color fallback)
    {
        try { if (TryFindResource(key) is Brush b) return b; }
        catch (Exception ex) { CoreLog.Swallow(ex, "取主题画刷 " + key); }
        var solid = new SolidColorBrush(fallback);
        solid.Freeze();
        return solid;
    }
}
