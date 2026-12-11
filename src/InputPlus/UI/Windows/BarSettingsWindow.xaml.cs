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

    public BarSettingsWindow(AppHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        InitializeComponent();

        /* 先让活对象补齐默认值，再拷一份出来编辑 —— 顺序反了会把"还没初始化"的
         * 空 Items 拷进副本，用户一打开就看到横条是空的。 */
        _host.Settings.Bar.EnsureDefaults();
        _draft = _host.Settings.Bar.Clone();

        /* 弹出方向只有两项，填在这里而不是 XAML 里写死两个 ComboBoxItem：
         * 文案要能跟着 BarStrings 走（同一个开关在主窗口和这里必须同名）。 */
        PositionBox.Items.Add(new ComboBoxItem { Content = BarStrings.PositionBelow, Tag = "below" });
        PositionBox.Items.Add(new ComboBoxItem { Content = BarStrings.PositionAbove, Tag = "above" });

        LoadFromSettings();

        /* 780 个 CheckBox 一次建完要几百毫秒。窗口先显示出来，列表放到空闲优先级的
         * 那一轮再建 —— 用户看到的是"窗口立刻出现、列表旋即填满"，
         * 而不是"点了菜单，一秒后才蹦出一个窗口"。
         *
         * 列表本身由 <see cref="BarEnginePicker"/> 负责：主窗口的「划词搜索」页
         * 用的是同一个控件，两边不可能再出现"一边有动作、一边没有"的漏项。 */
        Engines.IconEditRequested += OnEditIcons;
        Engines.AddGoRequested += OnAddGo;
        Engines.AddEngineRequested += OnAddEngine;
        Engines.PeersRequested += OnEditPeers;

        /* 清单的来源是**副本**：这一页里新建的自建引擎/直达只进 _draft，
         * 点「保存」才随整对象替换进活配置。顺带让 SelectedIds 能按
         * 副本里那份 Items 的顺序回写（用户摆好的那一排不许被重排）。 */
        Engines.Bar = _draft;

        Dispatcher.BeginInvoke(
            new Action(Engines.EnsureBuilt),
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
        NeedsTextCheck.IsChecked = bar.NeedsText;
        RegionAdjustCheck.IsChecked = bar.RegionAdjust;
        AnimationsCheck.IsChecked = bar.Animations;
        ShadowCheck.IsChecked = bar.Shadow;
        NotifyFeatureCheck.IsChecked = bar.NotifyFeature;
        UnifyIconsCheck.IsChecked = bar.UnifyIcons;

        foreach (object o in PositionBox.Items)
        {
            if (o is ComboBoxItem it &&
                string.Equals(it.Tag as string, bar.Position, StringComparison.OrdinalIgnoreCase))
            {
                PositionBox.SelectedItem = it;
                break;
            }
        }
        if (PositionBox.SelectedItem == null && PositionBox.Items.Count > 0) PositionBox.SelectedIndex = 0;

        /* 老配置里可能出现 TriggerMode=active 但 ActiveCapture=false（手改 json，
         * 或早于这个字段的版本）。这里把两者对齐：界面只摆了一个旋钮，
         * 显示的必须是"保存之后会发生什么"，否则用户看到的和实际行为不一致。 */
        if (bar.TriggerMode == "active" && !bar.ActiveCapture) bar.ActiveCapture = true;

        RefreshActiveCaptureLast();
        RefreshHotkeyState();

        IconSizeSlider.Value = Math.Clamp(bar.IconSize, 16, 64);
        AlphaSlider.Value = Math.Clamp(bar.Alpha, 30, 100);
        LongPressSlider.Value = Math.Clamp(bar.LongPressMs, 250, 900);
        PaddingSlider.Value = Math.Clamp(bar.Padding, 0, 12);
        CornerSlider.Value = Math.Clamp(bar.Corner, 0, 18);
        ShowDelaySlider.Value = Math.Clamp(bar.ShowDelayMs, 0, 1500);
        IdleHideSlider.Value = Math.Clamp(bar.IdleHideSecs, 0, 30);
        AwayHideSlider.Value = Math.Clamp(bar.AwayHidePx, 0, 1000);
        DimAlphaSlider.Value = Math.Clamp(bar.DimAlpha, 10, 100);
        DimDelaySlider.Value = Math.Clamp(bar.DimDelayMs, 0, 5000);
        NotifySecondsSlider.Value = Math.Clamp(bar.NotifySeconds, 1, 15);
        OnIconSizeChanged(null, null);
        OnAlphaChanged(null, null);
        OnLongPressChanged(null, null);
        OnPaddingChanged(null, null);
        OnCornerChanged(null, null);
        OnShowDelayChanged(null, null);
        OnIdleHideChanged(null, null);
        OnAwayHideChanged(null, null);
        OnDimAlphaChanged(null, null);
        OnDimDelayChanged(null, null);
        OnNotifySecondsChanged(null, null);

        Engines.SetChecked(bar.Items);

        RecentText.Text = BarStrings.RecentPrefix +
            (bar.Recent.Count == 0 ? BarStrings.RecentNone : string.Join(" / ", bar.Recent));

        SubtitleText.Text = BarStrings.SettingsSubtitle;
        RebuildPerApp();
    }

    // ── 弹出快捷键 ──

    /// <summary>
    /// 把副本里的热键与**活配置的注册状态**写出来。
    ///
    /// 为什么注册状态读的是活配置的 <see cref="AppHost.BarHotkey"/> 而不是副本：
    /// 注册动作发生在**保存之后**（这条对话框承诺了"取消"，编辑期间就去 RegisterHotKey
    /// 会在取消之后仍然占着那颗键）。所以这里显示的是"上一次保存后注册得怎么样"，
    /// 失败原因（1409 = 被别的程序占用）必须留在这里 —— 否则用户按保存、窗口关掉、
    /// 键是坏的，整条链路上没有一点提示。
    /// </summary>
    private void RefreshHotkeyState()
    {
        if (HotkeyText == null) return;

        try
        {
            string normalized = HotkeyCombo.Normalize(Settings.Hotkey);
            HotkeyText.Text = normalized.Length > 0 ? normalized : Settings.Hotkey;

            /* 只有"这一屏真的要用热键"时才报失败：否则拿一条"被别的程序占用"
             * 去吓用另外三档的用户是错的。 */
            string warn = "";
            if (EnabledCheck.IsChecked == true && ModeHotkey.IsChecked == true)
                warn = _host.BarHotkey?.LastError ?? "";

            if (HotkeyWarnText != null)
            {
                HotkeyWarnText.Text = warn;
                HotkeyWarnText.Visibility = warn.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "刷新弹出快捷键状态");
        }
    }

    /// <summary>换到「只认热键」时把热键行刷一遍（红字只在那一档才该出现）。</summary>
    private void OnHotkeyModeChecked(object sender, RoutedEventArgs e) => RefreshHotkeyState();

    /// <summary>
    /// 录一颗新键。
    ///
    /// 只改**副本**：这个窗口承诺了"取消"，编辑期间去注册会在取消之后还占着那颗键。
    /// 真正的注册统一发生在保存之后（<see cref="SaveDraftToLive"/> →
    /// <c>SettingsChanged</c> → <c>BarHotkey.Apply()</c>）。
    /// </summary>
    private void OnRecordHotkey(object sender, RoutedEventArgs e)
    {
        /* 复用 KeyCaptureWindow：录键在这个程序里已有三处，细节（Esc 退出、
         * 只按修饰键算什么）必须只有一份实现。 */
        KeyCaptureWindow.Capture(result =>
        {
            if (string.IsNullOrWhiteSpace(result.Combo)) return;

            string combo = HotkeyCombo.Normalize(result.Combo);
            if (combo.Length == 0)
            {
                /* 只有修饰键：RegisterHotKey 会注册成功但永远不触发 —— 一颗死键。 */
                CoreLog.Info($"横条热键：录到的 [{result.Combo}] 里没有主键，不采纳");
                _host.Notify(BarStrings.HotkeyInvalid);
                return;
            }

            Settings.Hotkey = combo;
            RefreshHotkeyState();
        }, title: BarStrings.HotkeyLabel);
    }

    /// <summary>
    /// 恢复出厂热键。
    ///
    /// 这一档没有"清除"：留空之后"只认热键"永远弹不出来，而注册侧也不会报错
    /// （没键可注册 ≠ 注册失败），用户只会看到"选了它、按什么都没用"。
    /// </summary>
    private void OnResetHotkey(object sender, RoutedEventArgs e)
    {
        Settings.Hotkey = BarSettings.DefaultHotkey;
        RefreshHotkeyState();
    }

    // ── 引擎列表 ──

    /// <summary>要保存的引擎清单（目录顺序，见 <see cref="BarEnginePicker.SelectedNames"/>）。</summary>
    /// <summary>
    /// 按勾选算出条目清单；给了 <paramref name="before"/> 时**保住分隔线**。
    ///
    /// 必须传原来的那份：分隔线（<c>|</c>）不是引擎，不在
    /// <c>Engines.SelectedIds()</c> 遍历的目录里 —— 不合并的话，
    /// 用户摆好的分组线会在"改一次透明度"之后整体消失。
    ///
    /// <para>
    /// 用的是 <see cref="BarEnginePicker.SelectedIds"/> 而不是旧的那个按名字取的版本：
    /// 自建引擎与直达条目**不在**引擎目录里，按名字取永远取不到它们，
    /// 于是它们在设置页里既勾不上也取消不掉（取消之后还会被
    /// <c>MergeKeepingSeparators</c> 当"悬空 token"补回来）。
    /// 第三个参数 <c>_draft</c> 让 merge 能分辨"取消勾选"和"悬空 token"：
    /// 定义还在却没勾 = 用户主动取消，不许补。
    /// </para>
    /// </summary>
    private List<string> BuildSelectedNames(IReadOnlyList<string>? before = null)
        => Core.Bar.BarCatalog.MergeKeepingSeparators(Engines.SelectedIds(), before, _draft);

    /// <summary>
    /// 「模型…」：给这一格单独选并行识别的引擎（按格多模型 P0-5）。
    ///
    /// 与 <see cref="UI.Views.SelectionView"/> 那一页的同一件事：那一页写活配置，
    /// 这里写**副本**（点保存才生效）。两边都接，是为了不让"这个按钮在这一页能点、
    /// 那一页是灰的"这种差异出现 —— 用户看不出为什么，只会觉得坏了。
    /// </summary>
    private void OnEditPeers(BarEngineItem item)
    {
        if (item == null) return;

        try
        {
            string key = item.Key;
            if (key.Length == 0) return;

            var win = new EntryPeersWindow(item.Name, _host.Settings.Qa.OcrEngine,
                BarEntries.PeersFor(_draft, key))
            {
                Owner = this,
            };
            if (win.ShowDialog() != true || win.Selected == null) return;

            BarEntries.SetPeers(_draft, key, win.Selected);
        }
        catch (Exception ex)
        {
            CoreLog.Error("保存按格多模型设置失败", ex);
        }
    }

    /// <summary>
    /// 「＋ 添加直达…」：收一条智能直达。
    ///
    /// 写的是**副本** —— 这一页承诺了「取消」能真的取消，所以新增的条目也只在
    /// 点「保存」之后才随整对象替换进活配置（见 <see cref="SaveDraftToLive"/>）。
    /// 返回 null = 用户取消（控件据此不动勾选集）。
    /// </summary>
    private GoEntry? OnAddGo()
    {
        try
        {
            var win = new GoEntryEditorWindow(_draft) { Owner = this };
            if (win.ShowDialog() != true || win.Result == null) return null;

            GoEntry go = win.Result;

            /* 同 id 的旧条目先删（手改过 json 才可能撞）：留着两条同 id，
             * 解析时后一条胜出，前一条的名字/图标会莫名其妙地"变"。 */
            _draft.GoEntries.RemoveAll(g => g != null &&
                string.Equals(g.Id, go.Id, StringComparison.OrdinalIgnoreCase));
            _draft.GoEntries.Add(go);

            /* token 同时进 Items（放在末尾）：只在勾选集合里、Items 里没有，横条上不会多出这一格。
             * 这里不用再 ManualMerge —— 保存时 BuildSelectedNames 会把 `g:` 从 before 里保住。 */
            if (!_draft.Items.Contains(go.Id, StringComparer.Ordinal)) _draft.Items.Add(go.Id);

            return go;
        }
        catch (Exception ex)
        {
            CoreLog.Error("添加直达失败", ex);
            return null;
        }
    }

    /// <summary>
    /// 「＋ 新建引擎…」：收一条自建引擎（P0-6）。
    ///
    /// 与 <see cref="OnAddGo"/> 完全同构：写**副本**、token 追加进副本的 Items，
    /// 点「保存」之后才随整对象替换进活配置。返回 null = 用户取消。
    /// </summary>
    private EngineDef? OnAddEngine()
    {
        try
        {
            var win = new EngineEditorWindow(_draft) { Owner = this };
            if (win.ShowDialog() != true || win.Result == null) return null;

            EngineDef def = win.Result;

            /* 同 id 先删（手改过 json 才可能撞）：两条同 id 时后一条胜出，
             * 前一条的名字/图标会莫名其妙地"变"。 */
            _draft.CustomEngines.RemoveAll(e => e != null &&
                string.Equals(e.Id, def.Id, StringComparison.OrdinalIgnoreCase));
            _draft.CustomEngines.Add(def);

            /* token 同时进 Items（放末尾）。这里不用再 ManualMerge ——
             * 保存时 BuildSelectedNames 会按定义是否还在决定要不要保住它。 */
            if (!_draft.Items.Contains(def.Id, StringComparer.Ordinal)) _draft.Items.Add(def.Id);

            CoreLog.Info($"新建自建引擎（草稿）：「{def.Name}」（{def.Id}，{def.Kind}）");
            return def;
        }
        catch (Exception ex)
        {
            CoreLog.Error("新建引擎失败", ex);
            return null;
        }
    }

    /// <summary>取主题画刷；取不到就退回一个硬编码色（窗口可能在资源字典还没装上时构造）。</summary>
    private Brush ResBrush(string key, Color fallback)
    {
        try { if (TryFindResource(key) is Brush b) return b; }
        catch (Exception ex) { CoreLog.Swallow(ex, "取主题画刷 " + key); }
        var solid = new SolidColorBrush(fallback);
        solid.Freeze();
        return solid;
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
            rule.Items = BuildSelectedNames(rule.Items);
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

    /* ⚠ 每一个滑块读数都必须**空值安全**。
     *
     * XAML 解析时会先给 Slider 设 Minimum/Maximum，而 Value 的默认 0 会被立刻夹进新区间
     * —— 那一刻 ValueChanged 就触发了，而排在 Slider **后面**的那个读数 TextBlock 还没建出来。
     * 表现是打开窗口时直接 NullReferenceException（栈顶就在这几个 handler 里），
     * 用户看到的是"设置窗打不开"，日志里只有一行 NRE。
     *
     * 这一条是 v1.8.8 第二轮给这个窗口加出图入口（--bar-settings-shot）时炸出来的：
     * 在此之前这个窗口只能靠点托盘打开，而"点开就崩"和不崩在代码里长得一模一样。 */
    private static void SetText(TextBlock? block, string text)
    {
        if (block != null) block.Text = text;
    }

    private void OnIconSizeChanged(object? sender, RoutedPropertyChangedEventArgs<double>? e)
        => SetText(IconSizeText, ((int)Math.Round(IconSizeSlider.Value)) + " px");

    private void OnAlphaChanged(object? sender, RoutedPropertyChangedEventArgs<double>? e)
        => SetText(AlphaText, ((int)Math.Round(AlphaSlider.Value)) + " %");

    private void OnLongPressChanged(object? sender, RoutedPropertyChangedEventArgs<double>? e)
        => SetText(LongPressText, ((int)Math.Round(LongPressSlider.Value)) + " ms");

    /* 收起策略与外观细项的读数。0 的含义各不相同，所以不能统一成"数字 + 单位"：
     * 用户看到 "0 px" 没法判断是"贴着才算远"还是"这条规则关掉了"。 */
    private void OnShowDelayChanged(object? sender, RoutedPropertyChangedEventArgs<double>? e)
    {
        int ms = (int)Math.Round(ShowDelaySlider.Value);
        SetText(ShowDelayText, ms <= 0 ? "立刻" : ms + " ms");
    }

    private void OnIdleHideChanged(object? sender, RoutedPropertyChangedEventArgs<double>? e)
    {
        int secs = (int)Math.Round(IdleHideSlider.Value);
        SetText(IdleHideText, secs <= 0 ? "不收" : secs + " 秒");
    }

    private void OnAwayHideChanged(object? sender, RoutedPropertyChangedEventArgs<double>? e)
    {
        int px = (int)Math.Round(AwayHideSlider.Value);
        SetText(AwayHideText, px <= 0 ? "不收" : px + " px");
    }

    private void OnPaddingChanged(object? sender, RoutedPropertyChangedEventArgs<double>? e)
    {
        int px = (int)Math.Round(PaddingSlider.Value);
        SetText(PaddingText, px <= 0 ? "贴边" : px + " px");
    }

    private void OnCornerChanged(object? sender, RoutedPropertyChangedEventArgs<double>? e)
    {
        int px = (int)Math.Round(CornerSlider.Value);
        SetText(CornerText, px <= 0 ? "直角" : px + " px");
    }

    private void OnDimAlphaChanged(object? sender, RoutedPropertyChangedEventArgs<double>? e)
    {
        int pct = (int)Math.Round(DimAlphaSlider.Value);
        SetText(DimAlphaText, pct >= 100 ? "不淡出" : pct + " %");
    }

    private void OnDimDelayChanged(object? sender, RoutedPropertyChangedEventArgs<double>? e)
    {
        int ms = (int)Math.Round(DimDelaySlider.Value);
        SetText(DimDelayText, ms <= 0 ? "立刻淡" : (ms / 1000.0).ToString("0.0") + " 秒");
    }

    /// <summary>提示显示时长的读数。空值安全，理由见 <see cref="SetText"/>。</summary>
    private void OnNotifySecondsChanged(object? sender, RoutedPropertyChangedEventArgs<double>? e)
    {
        SetText(NotifySecondsText, (int)Math.Round(NotifySecondsSlider.Value) + " 秒");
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

    /// <summary>
    /// 打开「网格页」管理器（与主窗口那个按钮同一个窗）。
    ///
    /// 这里编辑的是**副本**（<c>_draft</c>），而管理器改的是**活配置** ——
    /// 两者同时开着会让"取消"变成一次假的回滚（活配置已被管理器改过）。
    /// 所以先把副本里的改动落回去（等于替用户按了一次保存），再开管理器：
    /// 用户刚在这页调的东西不会因为点了另一个按钮而消失。
    /// </summary>
    private void OnManageGridPages(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!SaveDraftToLive()) return;
            var win = new GridPagesWindow(_host) { Owner = this };
            win.ShowDialog();
            LoadFromSettings();
        }
        catch (Exception ex)
        {
            CoreLog.Error("打开网格页管理器失败", ex);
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
    private void OnEditIcons()
    {
        try
        {
            /* 传当前选中的那个引擎（在勾选列表里点过的话就是它），否则交给编辑器自己选第一个。 */
            var win = new IconEditorWindow(_host, _draft, Engines.LastTouched) { Owner = this };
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
        if (SaveDraftToLive()) Close();
    }

    /// <summary>
    /// 把这一屏（副本 <c>_draft</c>）写回活配置并落盘。
    ///
    /// 从 <see cref="OnSave"/> 里抽出来的唯一原因：打开「网格页」管理器之前也得先写一次
    /// （见 <see cref="OnManageGridPages"/>）。返回 false = 保存失败，调用方不要继续往下走
    /// （带着"界面上是这样、配置里是那样"的状态去开管理器，改出来的东西会对不上）。
    /// </summary>
    private bool SaveDraftToLive()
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
            bar.NeedsText = NeedsTextCheck.IsChecked == true;
            bar.RegionAdjust = RegionAdjustCheck.IsChecked == true;
            bar.Animations = AnimationsCheck.IsChecked == true;
            bar.Shadow = ShadowCheck.IsChecked == true;
            bar.NotifyFeature = NotifyFeatureCheck.IsChecked == true;
            bar.UnifyIcons = UnifyIconsCheck.IsChecked == true;
            bar.NotifySeconds = (int)Math.Round(NotifySecondsSlider.Value);
            bar.Position = (PositionBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "below";
            bar.IconSize = (int)Math.Round(IconSizeSlider.Value);
            bar.Alpha = (int)Math.Round(AlphaSlider.Value);
            bar.LongPressMs = (int)Math.Round(LongPressSlider.Value);
            bar.Padding = (int)Math.Round(PaddingSlider.Value);
            bar.Corner = (int)Math.Round(CornerSlider.Value);
            bar.DimAlpha = (int)Math.Round(DimAlphaSlider.Value);
            bar.DimDelayMs = (int)Math.Round(DimDelaySlider.Value);
            bar.ShowDelayMs = (int)Math.Round(ShowDelaySlider.Value);
            bar.IdleHideSecs = (int)Math.Round(IdleHideSlider.Value);
            bar.AwayHidePx = (int)Math.Round(AwayHideSlider.Value);
            bar.Items = BuildSelectedNames(bar.Items);

            /* 副本 → 活对象。**整体替换引用**而不是逐字段抄：
             * 逐字段抄就要维护一份"哪些字段要抄"的清单，下次加字段时漏一个
             * 就是"设了不生效"（和 SettingsStore.CopyInto 是同一类坑，
             * 那边已经用 JSON 往返解决，这里用整对象替换更直接）。
             * 之后要改横条配置的人拿到的是 <c>Settings.Bar</c> 读出来的新对象。 */
            /* 弹出快捷键也在这份副本上（「录键…」直接改 <c>_draft.Hotkey</c>），
             * 所以整对象替换就把它一起带过去，不需要单独再抄一遍。 */
            _host.Settings.Bar = bar;

            SettingsStore.RequestSave(_host.Settings);
            BarCatalog.ClearIconCache();     /* 图标大小变了，缓存里的位图尺寸不对了 */
            _host.RefreshBar();

            /* 热键必须在这里重注册一次。
             * 为什么不能像页面那样靠 SettingsChanged：这条对话框走的是
             * SettingsStore.RequestSave（不是 AppHost.SaveSettings），
             * 不会发 SettingsChanged，所以"保存后热键生效"要在这里显式接一句。 */
            try { _host.BarHotkey.Apply(); } catch (Exception ex) { CoreLog.Swallow(ex, "应用横条热键设置"); }

            /* 注册失败（1409：被别的程序占用）必须让用户看见，而保存之后这个窗口就关了 ——
             * 红字跟着窗口一起没了，用户只会得到"设好了、按下去没反应"。 */
            string hotkeyError = _host.BarHotkey?.LastError ?? "";
            if (hotkeyError.Length > 0) _host.Notify(hotkeyError);
            return true;
        }
        catch (Exception ex)
        {
            CoreLog.Error("保存横条设置失败", ex);
            return false;
        }
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Close();
}
