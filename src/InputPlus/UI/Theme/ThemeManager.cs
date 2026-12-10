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
    /// 当前生效的是不是深色主题。
    ///
    /// 为什么要有它：浮层（划词横条、各种自绘提示）里有一批颜色**不在资源字典里**
    /// —— 它们是算出来的（底色 alpha 叠加、玻璃染色的基色）。那些地方以前各自
    /// 判断一遍或者干脆写死深色，结果就是"浅色主题下横条是一块黑板"。
    /// 统一从这里取，只留一个真源。
    /// </summary>
    public static bool IsDark { get; private set; }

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
        bool dark = mode == Mode.Dark || (mode == Mode.System && IsDarkSystem);
        /* 先落这个再往下走：后面 app 为空时会提前 return，
         * 而"明暗"这件事与资源字典加载成功与否无关。 */
        IsDark = dark;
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
