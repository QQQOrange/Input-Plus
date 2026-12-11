using System;
using System.Windows;
using System.Windows.Automation;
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

        /* 触发方式与弹出方向走 ComboBox（和「按住拖拽」的「左键 / 右键 / 吸附」同一套样式）。
         * 为什么不是单选按钮组：本程序所有"几个里挑一个"的地方都是 ComboBox，
         * 单选按钮组只有这一页有；而且四项横排会把右边的引擎清单挤窄。 */
        FillTriggerMode();
        FillPosition();

        /* 两类事件都由控件抛，页面负责接线：
         *   · IconEditRequested —— 控件不认识 AppHost，开编辑器是页面的事；
         *   · Changed —— 勾/取消勾一个引擎。**必须接**，否则勾完不落盘：
         *     页面没有"保存"按钮，用户勾了之后切走就全丢了，而且还看不出来。 */
        Engines.IconEditRequested += OnEditIcons;
        Engines.AddGoRequested += OnAddGo;
        Engines.AddEngineRequested += OnAddEngine;
        Engines.PeersRequested += OnEditPeers;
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

    // ── 下拉框 ──

    /// <summary>
    /// 触发方式四项。
    ///
    /// 顺序就是"推荐程度"：主动取词（松手即弹，与 Quick Achieve 同款）排第一，
    /// 也是出厂值；「只认热键」放最后 —— 它需要用户先去下面指定一颗键，
    /// 得让他在**选之前**就看见有这么一行，而不是选完发现横条再也不弹了再回来找。
    /// </summary>
    private void FillTriggerMode()
    {
        ModeBox.Items.Add(Item(BarStrings.ModeActive, "active"));
        ModeBox.Items.Add(Item(BarStrings.ModeSelect, "select"));
        ModeBox.Items.Add(Item(BarStrings.ModeCtrl, "ctrl"));
        ModeBox.Items.Add(Item(BarStrings.ModeHotkey, "hotkey"));
    }

    /// <summary>弹出方向两项（相对鼠标，见 <see cref="BarSettings.Position"/>）。</summary>
    private void FillPosition()
    {
        PositionBox.Items.Add(Item(BarStrings.PositionBelow, "below"));
        PositionBox.Items.Add(Item(BarStrings.PositionAbove, "above"));
    }

    private static ComboBoxItem Item(string text, string tag) => new() { Content = text, Tag = tag };

    /// <summary>按 Tag 选中（找不到就选第一项，界面永远不会空着）。</summary>
    private static void Select(ComboBox box, string? tag)
    {
        foreach (object o in box.Items)
        {
            if (o is ComboBoxItem it &&
                string.Equals(it.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            {
                box.SelectedItem = it;
                return;
            }
        }
        if (box.Items.Count > 0) box.SelectedIndex = 0;
    }

    /// <summary>当前选中项的 Tag（"" = 还没填过项）。</summary>
    private static string TagOf(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as string ?? "";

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
            Select(ModeBox, bar.TriggerMode);
            Select(PositionBox, bar.Position);
            ShowTooltipBox.IsChecked = bar.ShowTooltip;
            NeedsTextBox.IsChecked = bar.NeedsText;
            RegionAdjustBox.IsChecked = bar.RegionAdjust;
            AnimationsBox.IsChecked = bar.Animations;
            ShadowBox.IsChecked = bar.Shadow;
            NotifyFeatureBox.IsChecked = bar.NotifyFeature;
            UnifyIconsBox.IsChecked = bar.UnifyIcons;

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
            UpdateSliderTexts();

            /* 清单的来源（自建引擎/直达靠它才在清单里出现）必须早于 EnsureBuilt。
             * Refresh 在 Initialize 里就被调，而清单是 Loaded 之后排到空闲那一轮才建的，
             * 所以这里一定赶在前面。 */
            Engines.Bar = bar;
            Engines.SetChecked(bar.Items);
        }
        finally { _sync = false; }

        RefreshRecent();
        RefreshActiveCaptureLast();
        RefreshHotkeyState();
        RefreshStatus();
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
            bar.TriggerMode = TagOf(ModeBox) is { Length: > 0 } mode ? mode : "active";

            /* ActiveCapture 跟着触发方式走，**不单独留一个勾选框**：
             * 两个开关分别摆出来，用户能调出"选了主动取词但没开 ActiveCapture"
             * 这种自相矛盾的组合，然后横条什么都不做、日志里也看不出为什么。 */
            bar.ActiveCapture = bar.TriggerMode == "active";
            bar.Position = TagOf(PositionBox) is { Length: > 0 } pos ? pos : "below";
            bar.ShowTooltip = ShowTooltipBox.IsChecked == true;
            bar.NeedsText = NeedsTextBox.IsChecked == true;
            bar.RegionAdjust = RegionAdjustBox.IsChecked == true;
            bar.Animations = AnimationsBox.IsChecked == true;
            bar.Shadow = ShadowBox.IsChecked == true;
            bar.NotifyFeature = NotifyFeatureBox.IsChecked == true;
            bar.UnifyIcons = UnifyIconsBox.IsChecked == true;
            bar.NotifySeconds = (int)Math.Round(NotifySecondsSlider.Value);
            bar.IconSize = (int)Math.Round(IconSizeSlider.Value);
            bar.Alpha = (int)Math.Round(AlphaSlider.Value);
            bar.LongPressMs = (int)Math.Round(LongPressSlider.Value);
            bar.Padding = (int)Math.Round(PaddingSlider.Value);
            bar.Corner = (int)Math.Round(CornerSlider.Value);
            bar.ShowDelayMs = (int)Math.Round(ShowDelaySlider.Value);
            bar.IdleHideSecs = (int)Math.Round(IdleHideSlider.Value);
            bar.AwayHidePx = (int)Math.Round(AwayHideSlider.Value);
            bar.DimAlpha = (int)Math.Round(DimAlphaSlider.Value);
            bar.DimDelayMs = (int)Math.Round(DimDelaySlider.Value);
            /* 合并而不是覆盖：分隔线（`|`）与自建引擎/直达（`c:`/`g:`）都不在
             * "全部引擎"那份目录里，单靠勾选结果重建会让用户摆好的分组线、
             * 自建引擎、直达条目在每次改设置时消失。
             * 第三个参数是**活配置**：merge 靠它分辨"用户取消了勾选"（定义还在，
             * 不许补回来）与"悬空 token"（定义没了，照旧保住）。
             * 见 BarCatalog.MergeKeepingSeparators 的注释。 */
            bar.Items = Core.Bar.BarCatalog.MergeKeepingSeparators(
                Engines.SelectedIds(), bar.Items, bar);

            _host.SaveSettings();

            /* 图标大小变了，缓存里的位图尺寸就不对了；横条本身也要按新参数重画。 */
            BarCatalog.ClearIconCache();
            _host.RefreshBar();
            /* 热键注册状态同步跟一次：触发方式/总开关都在这条路上改，
             * 而注册失败的后果（按了没反应）用户必须当场看见。
             * 服务内部对"组合没变"会直接返回，所以拖滑块不会反复注销/注册。 */
            ApplyHotkeyNow();
            RefreshStatus();
        }
        catch (Exception ex)
        {
            CoreLog.Error("保存划词搜索设置失败", ex);
        }
    }

    /// <summary>引擎勾选变了。控件已经把状态记进自己的集合，这里只管落盘。</summary>
    private void OnEnginesChanged() => Apply();

    /// <summary>
    /// 「统一图标大小」变了。走 <see cref="Apply"/> 就够：它每次都
    /// <c>ClearIconCache()</c> + <c>RefreshBar()</c>，而"裁不裁"是渲染时按这个开关决定的，
    /// 不需要额外失效什么。
    /// </summary>
    private void OnUnifyIconsChanged(object sender, RoutedEventArgs e) => Apply();

    private void OnAnyChange(object sender, RoutedEventArgs e)
    {
        UpdateSliderTexts();
        Apply();
    }

    /// <summary>所有滑块共用：先把读数刷出来（拖动时实时反馈），再落盘。</summary>
    private void OnSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateSliderTexts();
        Apply();
    }

    /// <summary>
    /// 刷新每个滑块右上角那串读数。
    ///
    /// "0" 在三个滑块里含义完全不同（立刻 / 不收起 / 不收起），所以不能统一显示成
    /// 数字 + 单位 —— 用户看到"0 px"不知道是"贴着才算远"还是"关掉了这条规则"。
    /// 0 一律配上白话说明。
    /// </summary>
    private void UpdateSliderTexts()
    {
        if (IconSizeText != null) IconSizeText.Text = (int)Math.Round(IconSizeSlider.Value) + " px";
        if (AlphaText != null) AlphaText.Text = (int)Math.Round(AlphaSlider.Value) + " %";
        if (LongPressText != null) LongPressText.Text = (int)Math.Round(LongPressSlider.Value) + " ms";

        if (PaddingText != null)
        {
            int px = (int)Math.Round(PaddingSlider.Value);
            PaddingText.Text = px <= 0 ? "贴边" : px + " px";
        }
        if (CornerText != null)
        {
            int px = (int)Math.Round(CornerSlider.Value);
            CornerText.Text = px <= 0 ? "直角" : px + " px";
        }
        if (ShowDelayText != null)
        {
            int ms = (int)Math.Round(ShowDelaySlider.Value);
            ShowDelayText.Text = ms <= 0 ? "松手就弹" : ms + " ms";
        }
        if (IdleHideText != null)
        {
            int secs = (int)Math.Round(IdleHideSlider.Value);
            IdleHideText.Text = secs <= 0 ? "不收起" : secs + " 秒";
        }
        if (AwayHideText != null)
        {
            int px = (int)Math.Round(AwayHideSlider.Value);
            AwayHideText.Text = px <= 0 ? "不收起" : px + " px";
        }
        if (DimAlphaText != null)
        {
            int pct = (int)Math.Round(DimAlphaSlider.Value);
            DimAlphaText.Text = pct >= 100 ? "不淡出" : pct + " %";
        }
        if (DimDelayText != null)
        {
            int ms = (int)Math.Round(DimDelaySlider.Value);
            DimDelayText.Text = ms <= 0 ? "立刻淡" : (ms / 1000.0).ToString("0.0") + " 秒";
        }
        if (NotifySecondsText != null)
        {
            int secs = (int)Math.Round(NotifySecondsSlider.Value);
            NotifySecondsText.Text = secs + " 秒";
        }

        /* 开关关着时把时长滑块一起变灰：留着能拖的滑块，用户会以为"拖了就会有提示"
         * ——而实际行为是那条提示根本不弹。禁用态本身就是一句说明。 */
        if (NotifySecondsSlider != null && NotifyFeatureBox != null)
        {
            NotifySecondsSlider.IsEnabled = NotifyFeatureBox.IsChecked == true;
        }
    }

    /// <summary>
    /// 顶部状态条：一句话说清"现在到底会不会弹、按什么规则弹"。
    ///
    /// 这一页以前只有右上角一个开关，关着的时候整页和"做完了"长得一模一样 ——
    /// 而"划词没反应"最常见的原因恰恰就是那个开关（出厂默认关着的那些版本更是如此）。
    /// 光把开关画出来不够：用户扫一眼页面，需要看到一句结论。
    /// </summary>
    private void RefreshStatus()
    {
        if (_host == null || StatusText == null || StatusDot == null) return;

        try
        {
            BarSettings bar = Bar;
            int engines = bar.Items.Count;

            if (!bar.Enabled)
            {
                StatusText.Text = BarStrings.StatusOff;
                PaintStatus(warning: true);
                return;
            }

            string how;
            if (bar.TriggerMode == "active" && bar.ActiveCapture)
                how = "在任意程序里选中文字、松手就弹";
            else if (bar.TriggerMode == "active")
                how = "选了主动取词但没开主动取词通道（按「复制过再点」走）";
            else if (bar.TriggerMode == "ctrl")
                how = "按住 Ctrl 点左键才弹（要先复制过文字）";
            else if (bar.TriggerMode == "hotkey")
                how = string.Format(BarStrings.HotkeyStatusFormat, HotkeyOf(bar));
            else
                how = "复制过文字后，点左键就弹";

            StatusText.Text = string.Format(BarStrings.StatusOnFormat, how)
                             + string.Format(BarStrings.StatusEngineFormat, engines);

            /* 两种"开了但不会按预期弹"的组合单独标黄：
             *   · 只认热键 + 热键没注册上 —— 这一档现在真的会注册（BarHotkeyService），
             *     所以只有注册失败才算"点了没反应"；
             *   · 主动取词但通道没开 —— 与上一档不同，这个是有意的降级。 */
            bool hotkeyBroken = bar.TriggerMode == "hotkey"
                                && (_host.BarHotkey?.LastError ?? "").Length > 0;
            bool looksDead = hotkeyBroken
                          || (bar.TriggerMode == "active" && !bar.ActiveCapture);
            PaintStatus(warning: looksDead);
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "刷新划词状态行");
        }
    }

    /// <summary>
    /// 状态行的着落点只有两个像素元素：前面那个小圆点和那句话本身。
    ///
    /// v1.8.8 第一版是"一块彩色横幅"，但本程序没有横幅这种控件 —— 顶卡里多一块
    /// 带底色的小方块，整页就跟「平滑滚动」不像同一个程序了。改成"● + 一句话"：
    /// 该警告的时候圆点和字一起变黄，正常时沿用主题的强调色/次要色。
    /// </summary>
    private void PaintStatus(bool warning)
    {
        StatusDot.Fill = Res(warning ? "Brush.Warning" : "Brush.Accent",
            warning ? Color.FromRgb(0xF5, 0xA5, 0x24) : Color.FromRgb(0x4C, 0x8B, 0xF5));
        StatusText.Foreground = warning
            ? Res("Brush.Warning", Color.FromRgb(0xF5, 0xA5, 0x24))
            : Res("Brush.TextSecondary", Color.FromRgb(0x5B, 0x61, 0x6B));
    }

    // ── 主动取词 ──

    /// <summary>
    /// 触发方式换了：把"上一次主动取词的通道与耗时"刷一遍，再落盘。
    ///
    /// 为什么每次切换都刷：用户从「复制过再点」切到「主动取词」之后，
    /// 最想知道的就是"它到底试过没有、走的是哪条通道" —— 那行灰字是唯一能回答的。
    /// </summary>
    private void OnTriggerModeChanged(object sender, SelectionChangedEventArgs e)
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

    // ── 弹出快捷键（只认热键） ──

    /// <summary>热键的显示写法（规范化的 "Ctrl+Alt+Q"；解析不出来就退回原文）。</summary>
    private static string HotkeyOf(BarSettings bar)
    {
        string normalized = HotkeyCombo.Normalize(bar.Hotkey);
        return normalized.Length > 0 ? normalized : bar.Hotkey;
    }

    /// <summary>
    /// 把当前热键与它的**注册状态**摊到界面上。
    ///
    /// 为什么不只是把键名写出来：这一档最常见的故障是"注册失败"（1409：组合键被别的
    /// 软件占着）。只显示键名的话，用户按下去没反应，界面上却一切正常 ——
    /// 那是最难自查的一种状态。所以失败原因必须落在这里的红字上。
    /// </summary>
    private void RefreshHotkeyState()
    {
        if (_host == null || HotkeyText == null) return;

        try
        {
            BarSettings bar = Bar;
            HotkeyText.Text = HotkeyOf(bar);

            /* 只有"真的想用热键"的时候才报失败：别的档位下这颗键本来就不该被占着，
             * 拿一条"被别的程序占用"去吓用另外三档的用户是错的（BarHotkeyService
             * 切走时会把 LastError 清空，这里再兜一道）。 */
            bool wantsHotkey = bar.Enabled &&
                string.Equals(bar.TriggerMode, "hotkey", StringComparison.OrdinalIgnoreCase);

            string warn = "";
            if (wantsHotkey)
            {
                warn = _host.BarHotkey?.LastError ?? "";
                /* 干跑环境（自检）里服务故意不注册，那不是故障，不能报红。 */
                if (warn.Length == 0 && _host.BarHotkey is { Active: false } && !Core.Input.InputSender.DryRun)
                    warn = BarStrings.HotkeyNotRegistered;
            }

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

    /// <summary>
    /// 把热键配置**同步**应用到注册器，再回显结果。
    ///
    /// 为什么不只靠 <c>SettingsChanged</c>：那条是延迟的（后台优先级排队）。
    /// 用户刚录完一颗键，界面上必须立刻看到"注册上了"还是"被别的程序占着" ——
    /// 等下一轮消息循环才更新，中间那几百毫秒里他按下去是没反应的，
    /// 而人判断"这个键好不好用"只按一次。
    /// </summary>
    private void ApplyHotkeyNow()
    {
        if (_host == null) return;
        try { _host.BarHotkey.Apply(); }
        catch (Exception ex) { CoreLog.Swallow(ex, "应用横条热键设置"); }
        RefreshHotkeyState();
    }

    /// <summary>
    /// 录一颗新键。
    ///
    /// 复用 <see cref="UI.Windows.KeyCaptureWindow"/>：录键在这个程序里已有三处
    /// （手势总开关、自定义按键、手势步骤），都走同一个窗口。自己写一套的结果是
    /// "Esc 能不能退"、"只按住 Ctrl 算什么"这些细节各写一遍、各不一样。
    /// </summary>
    private void OnRecordHotkey(object sender, RoutedEventArgs e)
    {
        if (_host == null) return;
        AppHost host = _host;   // 局部持有：回调是异步的，字段那时可能已经变了

        UI.Windows.KeyCaptureWindow.Capture(result =>
        {
            if (string.IsNullOrWhiteSpace(result.Combo)) return;

            string combo = HotkeyCombo.Normalize(result.Combo);
            if (combo.Length == 0)
            {
                /* 只有修饰键（Ctrl+Shift 之类）：RegisterHotKey 会**注册成功但永远不触发**，
                 * 用户以为设好了，其实是一颗死键。所以不落盘。 */
                CoreLog.Info($"横条热键：录到的 [{result.Combo}] 里没有主键，不采纳");
                host.Notify(BarStrings.HotkeyInvalid);
                return;
            }

            host.Settings.Bar.Hotkey = combo;
            host.SaveSettings();
            /* 立刻注册一次再回显：录完这颗键到底能不能用，要当场知道。 */
            ApplyHotkeyNow();
            host.Notify(string.Format(BarStrings.HotkeySetFormat, combo));
        }, title: BarStrings.HotkeyLabel);
    }

    /// <summary>
    /// 恢复出厂热键。
    ///
    /// 这一档**没有"清除"**：清空之后这一档永远弹不出来，而注册侧也不会报任何错
    /// （没键可注册 ≠ 注册失败），用户只会看到"选了只认热键、按什么都没用"。
    /// 所以退路是"恢复默认"，不是"留空"。
    /// </summary>
    private void OnResetHotkey(object sender, RoutedEventArgs e)
    {
        if (_host == null) return;
        AppHost host = _host;

        host.Settings.Bar.Hotkey = BarSettings.DefaultHotkey;
        host.SaveSettings();
        ApplyHotkeyNow();
        host.Notify(string.Format(BarStrings.HotkeySetFormat, HotkeyCombo.Normalize(BarSettings.DefaultHotkey)));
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
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 4),
                Foreground = Res("Brush.TextTertiary", Color.FromRgb(0x8A, 0x90, 0x9A)),
            });
            return;
        }

        foreach (BarAppRule rule in Bar.PerApp.ToArray())
        {
            PerAppHost.Children.Add(BuildPerAppRow(rule));
        }
    }

    /// <summary>
    /// 一条按应用规则画成一行：左边应用名 + 一行状态，右边"停用 / 用当前勾选覆盖 / 删除"。
    ///
    /// 版式照「平滑滚动」「按住拖拽」右栏那两条例外清单：整行底边一条分隔线、
    /// 名字用 Body、状态用 Tertiary、删除是一个垃圾桶图标（文字按钮会把应用名挤断）。
    /// v1.8.8 之前这里是五列挤在一起、应用名和"停用"并排写在同一段文字里，
    /// 长 exe 名一出现就整行错位。
    /// </summary>
    private UIElement BuildPerAppRow(BarAppRule rule)
    {
        var host = new Border
        {
            BorderBrush = Res("Brush.Border", Color.FromRgb(0xE2, 0xE4, 0xE8)),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(0, 8, 0, 8),
        };

        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(new TextBlock
        {
            Text = BarAppRules.DisplayName(rule),
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = Res("Brush.TextPrimary", Colors.Black),
        });
        texts.Children.Add(new TextBlock
        {
            Text = rule.Disabled ? BarStrings.SuppressShort : (rule.Items.Count + " 个条目"),
            FontSize = 12,
            Margin = new Thickness(0, 2, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = Res("Brush.TextTertiary", Color.FromRgb(0x8A, 0x90, 0x9A)),
        });
        row.Children.Add(Place(texts, 0));

        var useCurrent = new Button
        {
            Content = BarStrings.PerAppUseCurrent,
            Style = (Style?)TryFindResource("Button.Ghost"),
            Padding = new Thickness(8, 3, 8, 3),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        useCurrent.Click += (_, _) =>
        {
            rule.Items = Engines.SelectedNames();
            BuildPerApp();
            PerAppStatusText.Text = "已用当前勾选覆盖 " + BarAppRules.DisplayName(rule);
            Apply();
        };
        row.Children.Add(Place(useCurrent, 1));

        var remove = new Button
        {
            Content = "\uE74D",
            Style = (Style?)TryFindResource("Button.Icon"),
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Res("Brush.Danger", Color.FromRgb(0xD9, 0x53, 0x4F)),
            ToolTip = BarStrings.PerAppRemove,
        };
        remove.SetValue(AutomationProperties.NameProperty, BarStrings.PerAppRemove);
        remove.Click += (_, _) =>
        {
            Bar.PerApp.Remove(rule);
            BuildPerApp();
            PerAppStatusText.Text = "已删除 " + BarAppRules.DisplayName(rule);
            Apply();
        };
        row.Children.Add(Place(remove, 2));

        host.Child = row;
        return host;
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
    /// 「模型…」：给**这一格**单独选并行识别的引擎（按格多模型 P0-5）。
    ///
    /// 写的是 <see cref="BarSettings.EntryPeers"/>，键是 <see cref="BarEngineItem.Key"/>
    /// （内置格子 Key == Name，自建引擎是 <c>c:slug</c>）。
    /// <b>空选择 = 删键</b>，回到"用全局" —— 这条规矩收在
    /// <see cref="BarEntries.SetPeers"/> 里，页面不再判第二遍。
    /// </summary>
    private void OnEditPeers(BarEngineItem item)
    {
        if (_host == null || item == null) return;

        try
        {
            BarSettings bar = Bar;
            string key = item.Key;
            if (key.Length == 0) return;

            var win = new InputPlus.UI.Windows.EntryPeersWindow(
                item.Name, _host.Settings.Qa.OcrEngine, BarEntries.PeersFor(bar, key))
            {
                Owner = Window.GetWindow(this),
            };
            if (win.ShowDialog() != true || win.Selected == null) return;

            /* SetPeers 返回 false = 没变（含"原本就没配、现在还是没配"）：
             * 别为一次无改动多写一次盘。 */
            if (!BarEntries.SetPeers(bar, key, win.Selected)) return;

            _host.SaveSettings();
            CoreLog.Info($"按格多模型：「{item.Name}」（{key}）现在有 {win.Selected.Count} 家"
                         + (win.Selected.Count == 0 ? "，回到全局" : ""));
        }
        catch (Exception ex)
        {
            CoreLog.Error("保存按格多模型设置失败", ex);
        }
    }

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
    /// 「＋ 添加直达…」：收一条智能直达，写进活配置并立刻生效。
    ///
    /// 用**模态**：它只产出一条数据，点「确定」才有结果，没有"边改边看"的必要
    /// （对比 <see cref="OnEditIcons"/> 那个非模态的图标编辑器）。
    /// 取消时返回 null，控件据此不动勾选集。
    /// </summary>
    private GoEntry? OnAddGo()
    {
        if (_host == null) return null;

        try
        {
            BarSettings bar = Bar;

            var win = new InputPlus.UI.Windows.GoEntryEditorWindow(bar)
            {
                Owner = Window.GetWindow(this),
            };
            if (win.ShowDialog() != true || win.Result == null) return null;

            GoEntry go = win.Result;

            /* 同 id 的旧条目先删掉再放新的：正常路径下不会撞（NewGoId 避重），
             * 但手改过 json 的人可能留下两条同 id —— 那样解析时后一条胜出，
             * 前一条的图标/名字会莫名其妙地"变"，症状很难查。 */
            bar.GoEntries.RemoveAll(g => g != null &&
                string.Equals(g.Id, go.Id, StringComparison.OrdinalIgnoreCase));
            bar.GoEntries.Add(go);

            /* ★ token 必须同时进 Items：只在勾选集合里有它、Items 里没有，横条上就不会多出这一格。
             * 加在末尾 —— 用户刚加的东西接在最后，比插到中间好找。 */
            if (!bar.Items.Contains(go.Id, StringComparer.Ordinal)) bar.Items.Add(go.Id);

            /* Apply 里有 MergeKeepingSeparators：`g:` 是结构 token，会从保存前的清单里保住；
             * 而且它同时会落盘 + 刷横条，所以新格子当场就能在横条上看到。 */
            Apply();
            return go;
        }
        catch (Exception ex)
        {
            CoreLog.Error("添加直达失败", ex);
            return null;
        }
    }

    /// <summary>
    /// 「＋ 新建引擎…」：收一条自建引擎，写进活配置并立刻生效（P0-6）。
    ///
    /// 与 <see cref="OnAddGo"/> 完全同构：模态收数据 → 写 <c>CustomEngines</c> →
    /// token 追加进 <c>Items</c> → <see cref="Apply"/>（里面有 merge、落盘、刷横条）。
    ///
    /// 为什么必须"同时"写两处：只写 <c>CustomEngines</c> 的话横条上不会多出这一格
    /// （<c>Items</c> 才是布局），只写 <c>Items</c> 的话那一格解析不出来（定义不在表里），
    /// 表现是"加成功了，但横条上是个空白"。
    /// </summary>
    private EngineDef? OnAddEngine()
    {
        if (_host == null) return null;

        try
        {
            BarSettings bar = Bar;

            var win = new InputPlus.UI.Windows.EngineEditorWindow(bar)
            {
                Owner = Window.GetWindow(this),
            };
            if (win.ShowDialog() != true || win.Result == null) return null;

            EngineDef def = win.Result;

            /* 同 id 先删再放：正常路径不撞（NewId 避重），但手改过 json 的人
             * 可能留下两条同 id —— 那样解析时后一条胜出，前一条的图标/名字会
             * 莫名其妙地"变"（与 OnAddGo 同一条理由）。 */
            bar.CustomEngines.RemoveAll(e => e != null &&
                string.Equals(e.Id, def.Id, StringComparison.OrdinalIgnoreCase));
            bar.CustomEngines.Add(def);

            if (!bar.Items.Contains(def.Id, StringComparer.Ordinal)) bar.Items.Add(def.Id);

            /* Apply 里有 MergeKeepingSeparators + 落盘 + 刷横条：
             * 新格子当场就能在横条上看到，不需要用户再保存一次。 */
            Apply();

            CoreLog.Info($"新建自建引擎：「{def.Name}」（{def.Id}，{def.Kind}）");
            return def;
        }
        catch (Exception ex)
        {
            CoreLog.Error("新建引擎失败", ex);
            return null;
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

    /// <summary>
    /// 打开「网格页」管理器。
    ///
    /// 用**模态**：它改的是结构性配置（页的增删、默认页、按应用绑定），
    /// 不是"边调边看"的滑块 —— 主窗口那边开着的时候让它也能被操作，
    /// 只会造出两个界面同时改同一份 GridPages 的竞态。
    /// 关掉之后 <see cref="Refresh"/> 一次：网格页可能被删空了，
    /// 而这一页的「按应用绑定」区域显示的信息也会跟着变。
    /// </summary>
    private void OnManageGridPages(object sender, RoutedEventArgs e)
    {
        if (_host == null) return;
        try
        {
            var win = new InputPlus.UI.Windows.GridPagesWindow(_host) { Owner = Window.GetWindow(this) };
            win.ShowDialog();
            Refresh();
        }
        catch (Exception ex)
        {
            CoreLog.Error("打开网格页管理器失败", ex);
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
