using System.Globalization;
using System.Text;

namespace InputPlus.Wheelflow;

/// <summary>Sampled hook/service counters captured by the probe session.</summary>
public sealed record ScrollProbeCounters(
    long WheelEvents,
    long PhysicalWheelEvents,
    long InjectedWheelEvents,
    long SmoothCount,
    long SentPixels,
    long RejectedInjected,
    long RejectedDisabled,
    long RejectedBinding,
    long RejectedRule,
    long RejectedTouchpad,
    long RejectedBlocked);

/// <summary>
/// Host-supplied observations for one <c>--scroll-probe</c> report.  The probe
/// shell owns the hook, the service and the injected notch schedule; this
/// record carries only the values needed to format the report and pick the
/// verdict.
/// </summary>
public sealed record ScrollProbeEnvironment(
    string DataDirectory,
    string TimestampText,
    WheelTuning Settings,
    int ExceptionRuleCount,
    string ForegroundProcess,
    bool HookInstalled,
    ScrollProbeCounters Counters,
    string? FailureText = null)
{
    /// <summary>The fixed probe schedule: 8 x +120 spaced 70 ms, then wait 900 ms, then 4 x -120.</summary>
    public const int ProbeNotches = 8;
    public const int ProbeDelta = 120;
    public const int ProbeIntervalMs = 70;
    public const int ProbeSettleMs = 900;
    public const int ReturnNotches = 4;
    public const int ReturnIntervalMs = 60;
}

/// <summary>Deterministic report and exit code of one probe run.</summary>
public sealed record ScrollProbeCliResult(string Report, int ExitCode);

/// <summary>
/// Pure contract for <c>--scroll-probe</c> (no arguments).  It turns the
/// captured settings and counters into the diagnostic report and selects the
/// exit code: 0 success, 1 unexpected exception, 2 hook not installed,
/// 3 no physical wheel and no marked injection observed, 4 enabled in settings
/// but no marked injection seen.  All hook and input work stays in the host.
/// </summary>
public static class ScrollProbeCliContract
{
    public const string ReportFileName = "scroll-probe.txt";
    public const string TitleLine = "InputPlus 平滑滚动探针";

    public const int ExitOk = 0;
    public const int ExitFailure = 1;
    public const int ExitHookMissing = 2;
    public const int ExitNoPhysicalWheel = 3;
    public const int ExitEnabledButIdle = 4;

    public static ScrollProbeCliResult Build(ScrollProbeEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ScrollProbeCounters counters = environment.Counters;
        WheelTuning settings = (environment.Settings ?? WheelTuning.Default).Normalize();
        var report = new StringBuilder();

        report.AppendLine(TitleLine);
        report.AppendLine("时间：" + environment.TimestampText);
        report.AppendLine("数据目录：" + environment.DataDirectory);
        report.AppendLine("设置：Enabled=" + Bool(settings.Enabled)
                          + " Step=" + settings.StepSize.ToString(CultureInfo.InvariantCulture)
                          + " Anim=" + settings.AnimationTimeMs.ToString(CultureInfo.InvariantCulture)
                          + " Pulse=" + settings.PulseScale.ToString("R", CultureInfo.InvariantCulture)
                          + " Accel=" + Bool(settings.Acceleration)
                          + " IgnoreTouchpad=" + Bool(settings.IgnoreTouchpad)
                          + " Horizontal=" + Bool(settings.Horizontal));
        report.AppendLine("例外程序：" + environment.ExceptionRuleCount.ToString(CultureInfo.InvariantCulture) + " 条");
        report.AppendLine("前台程序：" + environment.ForegroundProcess);
        report.AppendLine();
        report.AppendLine("鼠标钩子安装：" + (environment.HookInstalled ? "是" : "否"));
        report.AppendLine("注入滚轮：" + ScrollProbeEnvironment.ProbeNotches + " 次（每次 +"
                          + ScrollProbeEnvironment.ProbeDelta + "，dwExtraInfo=0；探针自己的平滑已关闭）");
        report.AppendLine("钩子收到滚轮：" + counters.WheelEvents + " 次（手拨/无标记 " + counters.PhysicalWheelEvents
                          + "，带本程序标记 " + counters.InjectedWheelEvents + "）");
        report.AppendLine("探针自己的平滑接管：" + counters.SmoothCount + " 次，注入 " + counters.SentPixels
                          + " 像素（应为 0）");
        report.AppendLine("—— 「带本程序标记」若明显多于 " + ScrollProbeEnvironment.ProbeNotches
                          + "，说明**正在运行的 Input Plus** 正在平滑并注入。");
        report.AppendLine();
        report.AppendLine("未被接管的分类计数（累计，含探针之前的真实滚轮）：");
        report.AppendLine("  判成自己注入：" + counters.RejectedInjected);
        report.AppendLine("  设置关闭：" + counters.RejectedDisabled);
        report.AppendLine("  触发键绑定占用：" + counters.RejectedBinding);
        report.AppendLine("  程序例外禁用：" + counters.RejectedRule);
        report.AppendLine("  触摸板细碎 delta：" + counters.RejectedTouchpad);
        report.AppendLine("  注入被挡而放行：" + counters.RejectedBlocked
                          + (counters.RejectedBlocked > 0
                              ? "  ← 这一项非 0 就是「滚轮被吞了却注不进去」，查前台是不是管理员窗口/UIPI"
                              : string.Empty));

        int exit = environment.HookInstalled ? ExitOk : ExitHookMissing;
        if (environment.FailureText is not null)
        {
            report.AppendLine();
            report.AppendLine("探针异常：" + environment.FailureText);
            return new ScrollProbeCliResult(report.ToString(), ExitFailure);
        }

        report.AppendLine();
        if (counters.PhysicalWheelEvents == 0 && counters.InjectedWheelEvents <= ScrollProbeEnvironment.ProbeNotches)
        {
            report.AppendLine("结论：钩子没收到手拨滚轮，也没看到正在运行的 Input Plus 注入 —— 检查其它鼠标增强软件/钩子被摘。");
            exit = ExitNoPhysicalWheel;
        }
        else if (counters.InjectedWheelEvents > ScrollProbeEnvironment.ProbeNotches)
        {
            report.AppendLine("结论：正在运行的 Input Plus 平滑滚动链路正常（" + counters.InjectedWheelEvents
                              + " 个带标记滚轮）。");
        }
        else if (settings.Enabled)
        {
            report.AppendLine("结论：设置里开着，但没看到任何带标记的注入滚轮 —— 正在运行的实例没接管。");
            exit = ExitEnabledButIdle;
        }
        else
        {
            report.AppendLine("结论：设置里平滑滚动是关的，探针只验证了钩子能收到滚轮。");
        }
        return new ScrollProbeCliResult(report.ToString(), exit);
    }

    private static string Bool(bool value) => value ? "True" : "False";
}
