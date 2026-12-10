using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using InputPlus.Core;
using InputPlus.Core.Bar;
using InputPlus.Core.Settings;

namespace InputPlus.UI.Windows;

/// <summary>
/// 划词横条设置页：总开关、触发方式、外观、长按阈值、按应用绑定、引擎勾选、清空最近。
///
/// ## 一条必须守住的规矩：**编辑的是副本**
///
/// v1.8 之前这页直接改活对象（<c>_host.Settings.Bar</c>）。于是"清空最近用过"
/// 一按就生效了，"取消"也回不去 —— 用户以为取消是把改动丢掉，实际上已经写进内存，
/// 只要之后有任何一次别的原因触发保存（改个透明度、程序退出时的自动保存），
/// 这个改动就跟着落盘了。这类 bug 没有任何报错，用户只会说"我没按保存它就变了"。
///
/// 现在：构造时 <c>Clone()</c> 一份（JSON 深拷贝，三个 List 都是新实例），
/// 所有编辑改副本，**只有点保存才赋值回活对象**。取消 = 直接扔掉副本。
///
/// ## 文案
///
/// 全部走 <see cref="BarStrings"/>（XAML 里是 <c>{x:Static}</c>）。为什么不进
/// <c>InputPlus.Localization</c>：见 <see cref="BarStrings"/> 的类注释（一句话：
/// 那个工程带着别人的未提交改动，而且本版横条的中文本来就是硬写的，半搬半不搬更糟）。
/// </summary>
public partial class BarSettingsWindow : Window
{
    private readonly AppHost _host;

    /// <summary>本次编辑的副本。点保存才写回 <see cref="AppHost.Settings"/>。</summary>
    private readonly BarSettings _draft;

    /// <summary>当前勾选的引擎名。用集合而不是遍历 780 个 CheckBox 判断 —— 后者在保存时要扫两遍。</summary>
    private readonly HashSet<string> _checked = new(StringComparer.Ordinal);

    /// <summary>建列表是一次性开销（780 行）。只建一次，之后再开窗复用结果。</summary>
    private bool _listBuilt;

    /// <summary>
    /// 用户最近勾/取消勾的那个引擎。图标编辑器默认打开它 ——
    /// 780 个复选框里找一个引擎很费劲，而用户刚点过的那一格就是他正在看的那个。
    /// </summary>
    private string _lastTouchedEngine = "";

    public BarSettingsWindow(AppHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        InitializeComponent();

        /* 先让活对象补齐默认值，再拷一份出来编辑 —— 顺序反了会把"还没初始化"的
         * 空 Items 拷进副本，用户一打开就看到横条是空的。 */
        _host.Settings.Bar.EnsureDefaults();
        _draft = _host.Settings.Bar.Clone();

        LoadFromSettings();

        /* 780 个 CheckBox 一次建完要几百毫秒。窗口先显示出来，列表放到空闲优先级的
         * 那一轮再建 —— 用户看到的是"窗口立刻出现、列表旋即填满"，
         * 而不是"点了菜单，一秒后才蹦出一个窗口"。 */
        Dispatcher.BeginInvoke(
            new Action(BuildEngineList),
            DispatcherPriority.Background);
    }

    /// <summary>要保存的东西（内存里的副本，不是 <c>_host.Settings.Bar</c>）。</summary>
    private BarSettings Settings => _draft;

    // ── 读配置 → 控件 ──

    private void LoadFromSettings()
    {
        BarSettings bar = Settings;

        EnabledCheck.IsChecked = bar.Enabled;
        ModeSelect.IsChecked = bar.TriggerMode == "select";
        ModeCtrl.IsChecked = bar.TriggerMode == "ctrl";
        ModeHotkey.IsChecked = bar.TriggerMode == "hotkey";
        ModeActive.IsChecked = bar.TriggerMode == "active";
        ShowTooltipCheck.IsChecked = bar.ShowTooltip;

        /* 老配置里可能出现 TriggerMode=active 但 ActiveCapture=false（手改 json，
         * 或早于这个字段的版本）。这里把两者对齐：界面只摆了一个旋钮，
         * 显示的必须是"保存之后会发生什么"，否则用户看到的和实际行为不一致。 */
        if (bar.TriggerMode == "active" && !bar.ActiveCapture) bar.ActiveCapture = true;

        RefreshActiveCaptureLast();

        IconSizeSlider.Value = Math.Clamp(bar.IconSize, 16, 64);
        AlphaSlider.Value = Math.Clamp(bar.Alpha, 30, 100);
        LongPressSlider.Value = Math.Clamp(bar.LongPressMs, 250, 900);
        OnIconSizeChanged(null, null);
        OnAlphaChanged(null, null);
        OnLongPressChanged(null, null);

        _checked.Clear();
        foreach (string name in bar.Items) _checked.Add(name);

        RecentText.Text = BarStrings.RecentPrefix +
            (bar.Recent.Count == 0 ? BarStrings.RecentNone : string.Join(" / ", bar.Recent));

        SubtitleText.Text = BarStrings.SettingsSubtitle;
        RebuildPerApp();
    }

    // ── 引擎列表 ──

    private void BuildEngineList()
    {
        if (_listBuilt) return;
        _listBuilt = true;

        try
        {
            EngineHost.Children.Clear();

            /* ★ 先摆三个"动作"（文字识别 / 翻译 / 识图），再摆 27 类 777 条引擎。
             *
             * 动作**不在** <c>BarCatalog.All</c> 里（那是脚本转出来的 777 条数据，
             * 塞人工条目进去会让"数据到底转对没转对"再也测不出来），
             * 但用户在设置页必须能勾到它们 —— 所以这里遍历的是
             * <see cref="BarCatalog.Everything"/> 的同一条信息源：Actions + All。
             *
             * 如果只遍历 Categories，那三个动作在界面上根本不存在，
             * 用户把横条清光再全选一遍，动作就永久消失了（而它们正是最好用的三条）。 */
            AddGroup(BarStrings.ActionsGroup + "（" + BarCatalog.Actions.Count + "）", BarCatalog.Actions);

            foreach (BarCategory cat in BarCatalog.Categories)
            {
                if (cat.Items.Count == 0) continue;
                AddGroup(cat.Title + "（" + cat.Items.Count + "）", cat.Items);
            }

            UpdateSummary();
        }
        catch (Exception ex)
        {
            CoreLog.Error("构建横条设置页的引擎列表失败", ex);
        }
    }

    /// <summary>一个分类标题 + 它的勾选框（WrapPanel 横着铺，扫一眼就能找到）。</summary>
    private void AddGroup(string title, IReadOnlyList<BarEngineItem> items)
    {
        EngineHost.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(6, 10, 6, 4),
            Foreground = ResBrush("Brush.OverlayTextTertiary", Color.FromRgb(0x8A, 0x90, 0x9A)),
        });

        var wrap = new WrapPanel { Margin = new Thickness(6, 0, 6, 4) };
        foreach (BarEngineItem item in items) wrap.Children.Add(BuildEngineCheck(item));
        EngineHost.Children.Add(wrap);
    }

    private CheckBox BuildEngineCheck(BarEngineItem item)
    {
        var box = new CheckBox
        {
            Content = item.Name,
            FontSize = 12,
            Margin = new Thickness(0, 2, 14, 2),
            Tag = item.Name,
            IsChecked = _checked.Contains(item.Name),
            Foreground = ResBrush("Brush.OverlayText", Colors.White),
            VerticalContentAlignment = VerticalAlignment.Center,
        };

        /* hotkey 类 v1 点了没反应（没有快捷键登记表）。灰掉而不是藏起来 ——
         * 用户从 QA 迁过来的习惯里那 26 条是存在的，藏掉只会让人以为丢数据。 */
        if (item.IsHotkey)
        {
            box.IsEnabled = false;
            box.ToolTip = BarStrings.HotkeyDisabled;
        }

        box.Checked += (_, _) => { _lastTouchedEngine = item.Name; _checked.Add(item.Name); UpdateSummary(); };
        box.Unchecked += (_, _) => { _lastTouchedEngine = item.Name; _checked.Remove(item.Name); UpdateSummary(); };
        return box;
    }

    private void UpdateSummary()
    {
        /* 分母用 Everything（3 动作 + 777 引擎）。用 All.Count 的话，勾满全选时
         * 界面会显示 "已勾选 780 / 777"，一眼就知道分母错了。 */
        EngineSummaryText.Text =
            BarStrings.SummaryPrefix + _checked.Count + " / " + BarCatalog.Everything.Count + " 个（其中前 " +
            BarCatalog.Actions.Count + " 个是动作）";
    }

    private Brush ResBrush(string key, Color fallback)
    {
        try { if (TryFindResource(key) is Brush b) return b; }
        catch (Exception ex) { CoreLog.Swallow(ex, "取主题画刷 " + key); }
        var solid = new SolidColorBrush(fallback);
        solid.Freeze();
        return solid;
    }

    /// <summary>
    /// 按勾选状态算出新的 <see cref="BarSettings.Items"/>。
    ///
    /// 顺序按**目录顺序**（HashSet 无序，所以用 <see cref="BarCatalog.Everything"/> 筛一遍）：
    /// 用户看到的那一排就是存下去的那一排，不会出现"设完重开顺序变了"。
    /// ★ 必须遍历 Everything 而不是 All：三个动作不在 All 里，只走 All 的话
    /// **每次保存都会静默丢掉它们**。
    /// </summary>
    private List<string> BuildSelectedNames()
    {
        var items = new List<string>();
        foreach (BarEngineItem item in BarCatalog.Everything)
        {
            if (_checked.Contains(item.Name)) items.Add(item.Name);
        }
        return items;
    }

    // ── 按应用绑定 ──

    /// <summary>把副本里的 <see cref="BarSettings.PerApp"/> 画成一列（应用名 / 条数 / 停用 / 删）。</summary>
    private void RebuildPerApp()
    {
        PerAppHost.Children.Clear();

        if (_draft.PerApp.Count == 0)
        {
            PerAppHost.Children.Add(new TextBlock
            {
                Text = BarStrings.PerAppNone,
                FontSize = 11,
                Margin = new Thickness(2, 2, 2, 2),
                Foreground = ResBrush("Brush.OverlayTextSecondary", Color.FromRgb(0x9A, 0xA0, 0xAA)),
            });
            return;
        }

        foreach (BarAppRule rule in _draft.PerApp.ToArray())
        {
            PerAppHost.Children.Add(BuildPerAppRow(rule));
        }
    }

    private UIElement BuildPerAppRow(BarAppRule rule)
    {
        var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        row.Children.Add(Place(new TextBlock
        {
            Text = BarAppRules.DisplayName(rule),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ResBrush("Brush.OverlayText", Colors.White),
        }, 0));

        row.Children.Add(Place(new TextBlock
        {
            Text = rule.Disabled ? BarStrings.SuppressShort : (rule.Items.Count + " 个条目"),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ResBrush("Brush.OverlayTextSecondary", Color.FromRgb(0x9A, 0xA0, 0xAA)),
        }, 1));

        var disabled = new CheckBox
        {
            Content = BarStrings.PerAppDisabled,
            FontSize = 11,
            IsChecked = rule.Disabled,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
            Foreground = ResBrush("Brush.OverlayText", Colors.White),
        };
        disabled.Checked += (_, _) => { rule.Disabled = true; };
        disabled.Unchecked += (_, _) => { rule.Disabled = false; };
        row.Children.Add(Place(disabled, 2));

        var useCurrent = new Button
        {
            Content = BarStrings.PerAppUseCurrent,
            FontSize = 11,
            Padding = new Thickness(8, 2, 8, 2),
            Margin = new Thickness(0, 0, 6, 0),
        };
        useCurrent.Click += (_, _) =>
        {
            rule.Items = BuildSelectedNames();
            RebuildPerApp();
            PerAppStatusText.Text = "已用当前勾选覆盖 " + BarAppRules.DisplayName(rule);
        };
        row.Children.Add(Place(useCurrent, 3));

        var remove = new Button
        {
            Content = BarStrings.PerAppRemove,
            FontSize = 11,
            Padding = new Thickness(8, 2, 8, 2),
        };
        remove.Click += (_, _) =>
        {
            _draft.PerApp.Remove(rule);
            RebuildPerApp();
            PerAppStatusText.Text = "已删除 " + BarAppRules.DisplayName(rule);
        };
        row.Children.Add(Place(remove, 4));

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
    /// 用户点这个按钮的时候，前台其实是**本设置窗自己**（他会先点一下窗口再点按钮）。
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
        foreach (BarAppRule existing in _draft.PerApp)
        {
            if (string.Equals(BarAppRules.NormalizeApp(existing.App), normalized, StringComparison.Ordinal))
            {
                PerAppStatusText.Text = BarStrings.PerAppExists;
                return;
            }
        }

        _draft.PerApp.Add(new BarAppRule
        {
            App = normalized,
            Items = BuildSelectedNames(),
            Disabled = false,
        });
        RebuildPerApp();
        PerAppStatusText.Text = "已添加 " + normalized + "（初始条目 = 当前勾选）";
    }

    // ── 控件事件 ──

    private void OnIconSizeChanged(object? sender, RoutedPropertyChangedEventArgs<double>? e)
        => IconSizeText.Text = ((int)Math.Round(IconSizeSlider.Value)) + " px";

    private void OnAlphaChanged(object? sender, RoutedPropertyChangedEventArgs<double>? e)
        => AlphaText.Text = ((int)Math.Round(AlphaSlider.Value)) + " %";

    private void OnLongPressChanged(object? sender, RoutedPropertyChangedEventArgs<double>? e)
        => LongPressText.Text = ((int)Math.Round(LongPressSlider.Value)) + " ms";

    private void OnSelectAll(object sender, RoutedEventArgs e)
    {
        foreach (UIElement child in EngineHost.Children)
        {
            SelectIn(child, true);
        }
        UpdateSummary();
    }

    private void OnSelectNone(object sender, RoutedEventArgs e)
    {
        foreach (UIElement child in EngineHost.Children)
        {
            SelectIn(child, false);
        }
        UpdateSummary();
    }

    /// <summary>
    /// 递归把一类容器里的 CheckBox 全勾/全不勾（分类是"标题 + WrapPanel"两层）。
    ///
    /// <c>when box.IsEnabled</c> 这个条件不能省：灰掉的那些是 hotkey 类引擎（v1 没有
    /// 快捷键登记表，点了不执行）。程序化改 <c>IsChecked</c> 照样会触发 Checked 事件，
    /// 所以"全选"会把它们一并塞进 <c>_checked</c> → 落盘进 Items → 横条上多出 26 个
    /// 点了毫无反应的图标。用户点"全选"是最顺手的动作，这个坑必踩。
    /// </summary>
    private static void SelectIn(UIElement element, bool on)
    {
        switch (element)
        {
            case CheckBox box when box.IsEnabled:
                box.IsChecked = on;
                break;
            case Panel panel:
                foreach (UIElement child in panel.Children) SelectIn(child, on);
                break;
        }
    }

    private void OnClearRecent(object sender, RoutedEventArgs e)
    {
        /* 改的是**副本**：取消之后"最近用过"还在（见类注释）。
         * v1.8 之前这一行是 <c>Settings.Recent.Clear()</c> 直接打在活对象上，
         * 用户按了取消也回不去。 */
        Settings.Recent.Clear();
        RecentText.Text = BarStrings.RecentPrefix + BarStrings.RecentNone;
    }

    /// <summary>
    /// 打开 Quick Achieve 迁移窗（先预览、再执行）。
    ///
    /// 走模态 <c>ShowDialog</c>：它会写设置、拷目录，属于"做完了再说"的操作；
    /// 让用户在本窗还开着的时候去点保存，会把这中间的状态搅在一起。
    /// 迁移窗自己负责落盘（<c>SettingsStore.RequestSave</c>），不依赖本窗的"保存"。
    /// </summary>
    private void OnQaImport(object sender, RoutedEventArgs e)
    {
        try
        {
            var win = new QaImportWindow(_host) { Owner = this };
            win.ShowDialog();
        }
        catch (Exception ex)
        {
            CoreLog.Error("打开迁移窗失败", ex);
        }
    }

    // ── 主动取词 / 图标编辑器 ──

    /// <summary>切到「主动取词」时把上一次的通道与耗时刷一遍（用户立刻能看到它试过没有）。</summary>
    private void OnActiveModeChecked(object sender, RoutedEventArgs e) => RefreshActiveCaptureLast();

    /// <summary>
    /// 显示上一次主动取词的通道与耗时。
    ///
    /// 为什么要显示："松手弹不出来"是最难自查的一种失效 ——
    /// 用户不知道是没发 Ctrl+C、发了但程序不认、还是拿到了空文字。
    /// 把通道名（<c>SendInput</c> / <c>WM_COPY</c> / 都没成）摊在设置页上，
    /// 报问题时一眼就能定位到哪一段。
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

    /// <summary>
    /// 打开图标编辑器。
    ///
    /// 用**非模态**：用户可能想一边调一边看横条变化（保存那一刻就生效），
    /// 模态窗会把横条挡在后面，那正是他要看的东西。
    /// </summary>
    private void OnEditIcons(object sender, RoutedEventArgs e)
    {
        try
        {
            /* 传当前选中的那个引擎（在勾选列表里点过的话就是它），否则交给编辑器自己选第一个。 */
            var win = new IconEditorWindow(_host, _draft, _lastTouchedEngine) { Owner = this };
            win.Closed += (_, _) =>
            {
                /* 编辑器会把当前图标装进预览，也可能改了覆盖表 —— 回来之后
                 * 勾选列表的摘要不变，但"哪个引擎有自定义图标"变了，这里不重建列表，
                 * 只把内缩滑块的默认值刷新一遍（下次打开编辑器读的是最新值）。 */
                BarCatalog.ClearIconCache();
            };
            win.Show();
        }
        catch (Exception ex)
        {
            CoreLog.Error("打开图标编辑器失败", ex);
        }
    }

    // ── 存 / 取消 ──

    private void OnSave(object sender, RoutedEventArgs e)
    {
        try
        {
            BarSettings bar = Settings;

            bar.Enabled = EnabledCheck.IsChecked == true;
            bar.TriggerMode = ModeCtrl.IsChecked == true ? "ctrl"
                            : ModeHotkey.IsChecked == true ? "hotkey"
                            : ModeActive.IsChecked == true ? "active"
                            : "select";

            /* ActiveCapture 跟着触发方式走，**不单独留一个勾选框**：
             * 两个开关分别摆出来，用户能调出"选了主动取词但没开 ActiveCapture"这种
             * 自相矛盾的组合，然后横条什么都不做、日志里也看不出为什么。
             * 现在只有一个旋钮，两者的含义永远一致。 */
            bar.ActiveCapture = ModeActive.IsChecked == true;
            bar.ShowTooltip = ShowTooltipCheck.IsChecked == true;
            bar.IconSize = (int)Math.Round(IconSizeSlider.Value);
            bar.Alpha = (int)Math.Round(AlphaSlider.Value);
            bar.LongPressMs = (int)Math.Round(LongPressSlider.Value);
            bar.Items = BuildSelectedNames();

            /* 副本 → 活对象。**整体替换引用**而不是逐字段抄：
             * 逐字段抄就要维护一份"哪些字段要抄"的清单，下次加字段时漏一个
             * 就是"设了不生效"（和 SettingsStore.CopyInto 是同一类坑，
             * 那边已经用 JSON 往返解决，这里用整对象替换更直接）。
             * 之后要改横条配置的人拿到的是 <c>Settings.Bar</c> 读出来的新对象。 */
            _host.Settings.Bar = bar;

            SettingsStore.RequestSave(_host.Settings);
            BarCatalog.ClearIconCache();     /* 图标大小变了，缓存里的位图尺寸不对了 */
            _host.RefreshBar();
        }
        catch (Exception ex)
        {
            CoreLog.Error("保存横条设置失败", ex);
        }
        Close();
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Close();
}
