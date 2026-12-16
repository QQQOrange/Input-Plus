using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using InputPlus.Core.Settings;

namespace InputPlus.UI.Views;

/// <summary>
/// 平滑滚动页。
///
/// 版式与其它设置页一致：顶部一张卡（只有总开关），左边参数，右边程序例外。
/// 这一页只改 <see cref="AppSettings.Scroll"/> 与 <see cref="AppSettings.ScrollApps"/>，
/// 别的东西一概不碰 —— 滚轮的手感是整台机器的，改动越少越不容易互相干扰。
/// </summary>
public partial class ScrollView : UserControl
{
    private AppHost? _host;

    /// <summary>回填控件时置位：避免把程序化赋值当成用户操作再存一遍。</summary>
    private bool _sync;

    /// <summary>状态行每秒刷新：用户滚动时能直接看到"接管次数"在涨，
    /// 而不是停在上次进页面时的数字 —— 那会让人以为功能没生效。</summary>
    private DispatcherTimer? _statusTimer;

    public ScrollView()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            _statusTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _statusTimer.Tick -= OnStatusTick;
            _statusTimer.Tick += OnStatusTick;
            _statusTimer.Start();
            UpdateStatus();
        };
        Unloaded += (_, _) => _statusTimer?.Stop();
    }

    private void OnStatusTick(object? sender, EventArgs e) => UpdateStatus();

    public void Initialize(AppHost host)
    {
        _host = host;
        Refresh();
    }

    public void Refresh()
    {
        if (_host == null) return;
        var o = _host.Settings.Scroll ??= new ScrollOptions();

        _sync = true;
        try
        {
            EnabledBox.IsChecked = o.Active;
            StepBox.Text = o.StepPixels.ToString("0", CultureInfo.InvariantCulture);
            DurationBox.Text = o.GlideMs.ToString("0", CultureInfo.InvariantCulture);
            PulseSlider.Value = Math.Clamp(o.GlideTailRatio, PulseSlider.Minimum, PulseSlider.Maximum);
            PulseText.Text = o.GlideTailRatio.ToString("0.0", CultureInfo.InvariantCulture);
            AccelBox.IsChecked = o.BurstBoost;
            AccelDeltaBox.Text = o.BurstWindowMs.ToString("0", CultureInfo.InvariantCulture);
            AccelMaxBox.Text = o.BurstCeiling.ToString("0.#", CultureInfo.InvariantCulture);
            HorizontalBox.IsChecked = o.AllowHorizontal;
            ShiftBox.IsChecked = o.ShiftTurnsHorizontal;
            ReverseBox.IsChecked = o.InvertDirection;
            TouchpadBox.IsChecked = o.TouchpadPassThrough;
        }
        finally { _sync = false; }

        BuildApps();
        UpdateAccelRows();
        UpdateStatus();
    }

    /// <summary>
    /// 加速开关关着时，把两个加速参数（触发间隔 / 最多几倍）置灰并禁用。
    ///
    /// 用户 2026-11-26 的要求原话："加速要有一个按钮，要是按钮没打开，那就只是平滑，
    /// 打开之后滚动才会加速。" 行为本来就是这么判的（引擎的 <c>WheelTuning.Acceleration</c> 为真才算倍数），但界面把两个参数一直画成可用状态，
    /// 用户看到"最多加速到几倍 = 7"就会以为加速已经在跑 —— 置灰是把这个事实画出来。
    /// </summary>
    private void UpdateAccelRows()
    {
        bool on = AccelBox.IsChecked == true;
        foreach (var box in new FrameworkElement[] { AccelDeltaBox, AccelMaxBox })
        {
            if (box?.Parent is not FrameworkElement cell) continue;
            if (cell.Parent is not FrameworkElement row) continue;
            row.IsEnabled = on;
            row.Opacity = on ? 1.0 : 0.45;
        }
    }

    // ---------------- 保存 ----------------

    private ScrollOptions Options => _host!.Settings.Scroll ??= new ScrollOptions();

    private void Save()
    {
        if (_sync || _host == null) return;
        _host.SaveSettings();
        UpdateStatus();
    }

    private void OnEnabledChanged(object sender, RoutedEventArgs e)
    {
        if (_sync || _host == null) return;
        Options.Active = EnabledBox.IsChecked == true;
        Save();
    }

    /// <summary>
    /// 四个数字框共用：只认能解析成数字的输入，越界就夹到范围内。
    /// 输入框仍按小数解析（用户打 137.5 不算错），写回时四舍五入成整数 ——
    /// 持久化字段是整数（Wave G），与旧值域完全兼容。
    /// </summary>
    private void OnNumberChanged(object sender, TextChangedEventArgs e)
    {
        if (_sync || _host == null) return;
        var o = Options;
        string text = (sender as TextBox)?.Text ?? "";
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double v)) return;

        if (ReferenceEquals(sender, StepBox)) o.StepPixels = StoreNumber(v, 10, 1000);
        else if (ReferenceEquals(sender, DurationBox)) o.GlideMs = StoreNumber(v, 40, 2000);
        else if (ReferenceEquals(sender, AccelDeltaBox)) o.BurstWindowMs = StoreNumber(v, 5, 1000);
        else if (ReferenceEquals(sender, AccelMaxBox)) o.BurstCeiling = StoreNumber(v, 1, 20);
        else return;

        Save();
    }

    /// <summary>界面输入（可能是小数）→ 持久化的整数：先夹到滑杆范围，再四舍五入（远离零）。</summary>
    private static int StoreNumber(double value, int min, int max)
        => (int)Math.Round(Math.Clamp(value, (double)min, (double)max), MidpointRounding.AwayFromZero);

    private void OnPulseChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_sync || _host == null) return;
        Options.GlideTailRatio = Math.Round(e.NewValue, 1);
        if (PulseText != null) PulseText.Text = Options.GlideTailRatio.ToString("0.0", CultureInfo.InvariantCulture);
        Save();
    }

    /// <summary>开关类：Tag 就是 ScrollOptions 上的属性名（与 XAML Tag 一一对应），一个处理器全包。</summary>
    private void OnToggleField(object sender, RoutedEventArgs e)
    {
        if (_sync || _host == null) return;
        var box = sender as CheckBox;
        bool on = box?.IsChecked == true;
        var o = Options;

        switch (box?.Tag as string)
        {
            case "BurstBoost": o.BurstBoost = on; break;
            case "AllowHorizontal": o.AllowHorizontal = on; break;
            case "ShiftTurnsHorizontal": o.ShiftTurnsHorizontal = on; break;
            case "InvertDirection": o.InvertDirection = on; break;
            case "TouchpadPassThrough": o.TouchpadPassThrough = on; break;
            default: return;
        }
        if (box?.Tag as string == "BurstBoost") UpdateAccelRows();
        Save();
    }

    // ---------------- 程序例外 ----------------

    private sealed record AppRow(ScrollAppRule Rule, string Name, string StateText, string ToggleText);

    private List<ScrollAppRule> Rules => _host!.Settings.ScrollApps ??= new List<ScrollAppRule>();

    private void BuildApps()
    {
        if (_host == null) return;
        var rows = new List<AppRow>();
        foreach (var rule in Rules)
        {
            rows.Add(new AppRow(
                rule,
                System.IO.Path.GetFileNameWithoutExtension(rule.AppPath),
                rule.Active ? Loc.T("跟随全局参数") : Loc.T("不平滑，原样交给系统"),
                rule.Active ? Loc.T("禁用") : Loc.T("恢复")));
        }

        AppList.ItemsSource = rows;
        EmptyHint.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>入口一：从文件管理器挑 exe（程序没在运行也能加）。</summary>
    private void OnAddApp(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = Loc.T("选择要单独设置的程序"),
            Filter = "程序 (*.exe)|*.exe|所有文件 (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        AddApp(dialog.FileName);
    }

    /// <summary>
    /// 入口二：十字准星点选已开的窗口，取它的程序名。
    /// 和其它页共用 <see cref="UI.Windows.WindowPickerWindow"/>。
    /// </summary>
    private void OnAddAppWindow(object sender, RoutedEventArgs e)
    {
        if (_host == null) return;

        var picker = new UI.Windows.WindowPickerWindow();
        if (Window.GetWindow(this) is { } owner) picker.Owner = owner;
        picker.ShowDialog();

        IntPtr h = picker.PickedWindow;
        if (h == IntPtr.Zero) return;                       // 用户按了 Esc

        var info = Core.Windows.WindowService.Describe(h);
        if (info == null || string.IsNullOrEmpty(info.ExePath))
        {
            _host.Notify(Loc.T("取不到这个窗口的程序，改用「选择程序…」挑 exe"));
            return;
        }
        AddApp(info.ExePath);
    }

    /// <summary>两个入口共用：去重、落盘、刷列表、提示，一条龙。</summary>
    private void AddApp(string path)
    {
        if (_host == null || string.IsNullOrWhiteSpace(path)) return;

        string name = System.IO.Path.GetFileName(path);
        if (name.Length == 0) name = path;

        /* 匹配既认全路径也认文件名（见 ScrollAppRule.AppPath 的注释），
           所以去重也要两种都看一遍，否则同一个程序会以两种写法进来两次。 */
        if (Rules.Any(r => string.Equals(r.AppPath, path, StringComparison.OrdinalIgnoreCase)
                           || string.Equals(r.AppPath, name, StringComparison.OrdinalIgnoreCase)))
        {
            _host.Notify(Loc.T("这个程序已经在列表里了。"));
            return;
        }

        Rules.Add(new ScrollAppRule { AppPath = path });
        Save();
        BuildApps();
        _host.Notify(Loc.F("已加入例外列表：{0}", System.IO.Path.GetFileNameWithoutExtension(path)));
    }

    private void OnToggleApp(object sender, RoutedEventArgs e)
    {
        if (_host == null) return;
        if ((sender as Button)?.Tag is not ScrollAppRule rule) return;
        rule.Active = !rule.Active;
        Save();
        BuildApps();
    }

    private void OnDeleteApp(object sender, RoutedEventArgs e)
    {
        if (_host == null) return;
        if ((sender as Button)?.Tag is not ScrollAppRule rule) return;
        Rules.Remove(rule);
        Save();
        BuildApps();
    }

    /// <summary>出图用：临时塞两条例外程序，看看模板里的名字、状态与按钮长什么样。只改内存不落盘。</summary>
    internal void SetSampleAppsForRender()
    {
        if (_host == null) return;
        var list = Rules;
        list.Clear();
        list.Add(new ScrollAppRule { AppPath = "C:/Program Files/Adobe/Photoshop 2024/Photoshop.exe" });
        list.Add(new ScrollAppRule { AppPath = "C:/Games/Starfield/Starfield.exe", Active = false, StepPixels = 240 });
        BuildApps();
        UpdateLayout();
    }

    /// <summary>出图用：拍完把假数据撤掉，别留给下一页。</summary>
    internal void ClearSampleAppsForRender()
    {
        if (_host == null) return;
        Rules.Clear();
        BuildApps();
        UpdateLayout();
    }

    // ---------------- 状态行 ----------------

    private void UpdateStatus()
    {
        if (_host == null || StatusText == null) return;

        var o = Options;
        if (!o.Active)
        {
            StatusText.Text = Loc.T("已关闭：滚轮事件原样交给系统，一个字节都不改。");
            return;
        }
        if (!_host.Scroll.Installed)
        {
            StatusText.Text = Loc.T("鼠标钩子没装上，平滑滚动暂时不生效。");
            return;
        }

        string line = Loc.F("已接管 {0} 次滚轮，注入 {1} 像素。", _host.Scroll.SmoothCount, _host.Scroll.SentPixels);
        if (_host.Scroll.InjectionFailures > 0)
            line += Loc.F(" 有 {0} 次注入被系统拦截（前台程序权限更高）。", _host.Scroll.InjectionFailures);
        StatusText.Text = line;
    }
}
