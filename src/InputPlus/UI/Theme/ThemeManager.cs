using System.Windows;
using InputPlus.Core;
using Microsoft.Win32;

namespace InputPlus.UI.Theme;

/// <summary>主题切换：浅色 / 深色 / 跟随系统。</summary>
public static class ThemeManager
{
    public enum Mode { Light, Dark, System }

    public static Mode Current { get; private set; } = Mode.Light;

    /// <summary>
    /// **现在屏幕上到底是深色还是浅色** —— 解析后的外观，不是用户选的那个模式。
    ///
    /// <see cref="Current"/> 是三值的（Light / Dark / System）：用户把主题设成
    /// 「跟随系统」时 <c>Current == System</c>，系统是暗的也判不出来。所以任何
    /// "该不该按深色画"的地方都必须问这一行，**不许**直接写
    /// <c>Current == Mode.Dark</c> —— 那会把「跟随系统 + 系统暗色」判成白天。
    ///
    /// ★ v1.9.13：**<see cref="DarkForTest"/> 优先**。自检要在同一个进程里切明暗，
    /// 又不能改用户真实的 settings.json（更不能去改注册表），所以先看这个注入点。
    /// 生产路径上它永远是 null，这一行等价于原来的两段式。
    /// </summary>
    public static bool IsDarkNow =>
        DarkForTest ?? ResolveDark(Current, IsDarkSystem);

    /// <summary>
    /// 三值模式 × "系统此刻是不是暗的" → 现在该不该按深色画。**纯函数**。
    ///
    /// 为什么要单独抽出来：真机自检**没法**构造「跟随系统 + 系统暗色」这个组合
    /// （那要改用户注册表），于是这个组合长期是测试盲区 ——
    /// `AppDialog.IsDark()` 写成 <c>Current == Mode.Dark</c> 一直没人发现，
    /// 直到 2026-12-13 逐处核对才抓出来（全项目六十多个对话框的标题栏按钮
    /// 在「跟随系统 + 暗色」下几乎看不见）。抽成纯函数之后，
    /// 这条规则可以被自检用真值表钉死，不再依赖"某人记得"。
    /// </summary>
    internal static bool ResolveDark(Mode mode, bool systemDark) => mode switch
    {
        Mode.Dark => true,
        Mode.Light => false,
        // Mode.System（以及将来可能加的模式）：由系统实际外观决定
        _ => systemDark,
    };

    /// <summary>
    /// **仅供自检**：临时把"现在是不是深色"钉成 true / false；null = 关掉注入、回到真实判据。
    ///
    /// 为什么需要它：v1.9.13 要验"夜间名称框底色 = 压暗后的日间色"。改
    /// <see cref="Current"/> 不行（跟随时 <c>Current == System</c> 仍由注册表决定，
    /// 自检跑在谁的机器上结果就不一样）；写注册表更不行（那是改用户系统设置）。
    /// 所以给一个进程内的临时覆盖，用完必须恢复成 null（自检里一律 try/finally）。
    ///
    /// 生产代码**不许**读写它 —— 它上面的 <c>internal</c> 就是在防这件事。
    /// </summary>
    internal static bool? DarkForTest { get; set; }

    /// <summary>
    /// 监听系统主题变化的计时器。
    ///
    /// 为什么需要它：Windows 切换深浅色时**不会**主动通知普通应用，
    /// 只有重新读取注册表才知道。以前只在启动时读一次，所以"跟随系统"
    /// 要等下次打开软件才生效，看起来就是"切换不灵敏"。
    /// </summary>
    private static System.Windows.Threading.DispatcherTimer? _watch;
    private static bool _lastSystemDark;

    public static bool IsDarkSystem
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                return key?.GetValue("AppsUseLightTheme") is int v && v == 0;
            }
            catch { return false; }
        }
    }

    public static void Apply(Mode mode)
    {
        Current = mode;
        /* ★ v1.9.13：这里**复用** `IsDarkNow`，不再自己写一份同义判断。
         * 以前是 `mode == Mode.Dark || (mode == Mode.System && IsDarkSystem)`，
         * 与 IsDarkNow 逐字相同却各存一份 —— 两份同义判断的最后一次改动
         * 迟早只改一半（v1.9.12 的手势轨迹就是被这条坑的：那会儿还没有
         * IsDarkNow，各处各写一份，跟随系统那句就漏了）。
         * 赋值在上面一行，所以读到的已经是新的 Current。 */
        bool dark = IsDarkNow;
        _lastSystemDark = IsDarkSystem;
        var uri = new Uri(dark ? "Theme/Theme.Dark.xaml" : "Theme/Theme.Light.xaml", UriKind.Relative);
        var dict = new ResourceDictionary { Source = uri };
        var app = Application.Current;
        if (app == null) return;
        var existing = app.Resources.MergedDictionaries
            .Where(d => d.Source != null && d.Source.OriginalString.Contains("Theme."))
            .ToList();
        foreach (var d in existing) app.Resources.MergedDictionaries.Remove(d);
        app.Resources.MergedDictionaries.Insert(0, dict);

        /* 主题字典里带着 Font.Ui / Font.Mono 的**初始值**，整套换成新的之后
         * 用户选的界面字体必须重新写回应用级资源 —— 否则一次深浅色切换
         * 就把用户设的字体悄悄换回微软雅黑了。
         * 放在 ThemeChanged 之前：事件里新建的窗口应当已经是用户那套字。 */
        FontManager.Reapply();

        ThemeChanged?.Invoke(dark);

        // 跟随系统模式下开始监听，其它模式没必要
        if (mode == Mode.System) StartWatching();
        else StopWatching();
    }

    /// <summary>
    /// 开始监听系统主题变化（1 秒轮询一次，开销可忽略）。
    /// 只在"跟随系统"模式下运行；切到固定主题时自动停止。
    /// </summary>
    public static void StartWatching()
    {
        if (_watch != null) return;
        _lastSystemDark = IsDarkSystem;
        _watch = new System.Windows.Threading.DispatcherTimer(
            System.Windows.Threading.DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _watch.Tick += (_, _) =>
        {
            if (Current != Mode.System) return;
            bool now = IsDarkSystem;
            if (now == _lastSystemDark) return;
            _lastSystemDark = now;
            CoreLog.Info($"系统主题变为{(now ? "深色" : "浅色")}，应用新主题");
            Apply(Mode.System);
        };
        _watch.Start();
    }

    public static void StopWatching()
    {
        _watch?.Stop();
        _watch = null;
    }

    /// <summary>是否正在监听系统主题变化（只有"跟随系统"模式才会）。</summary>
    public static bool IsWatching => _watch != null;

    public static event Action<bool>? ThemeChanged;

    /// <summary>
    /// 解析设置里的主题名。
    ///
    /// 认不出来（含 null / 空 / 被改坏的值）时回退到 **System**，
    /// 而不是 Light：默认设置本来就是 system，
    /// 配置损坏时"跟随系统"是最不让人意外的行为。
    /// </summary>
    public static Mode Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "dark" => Mode.Dark,
        "light" => Mode.Light,
        _ => Mode.System,
    };

    public static string ToSetting(Mode mode) => mode switch
    {
        Mode.Dark => "dark",
        Mode.System => "system",
        _ => "light",
    };
}
