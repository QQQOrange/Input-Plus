using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using InputPlus.Core.Input;
using InputPlus.Core.Interop;
using InputPlus.Core.Settings;
using InputPlus.Core.Windows;
using InputPlus.Wheelflow;

namespace InputPlus.Core.Scroll;

/// <summary>
/// `--scroll-probe`：实测"滚轮事件到底有没有进到平滑滚动"。
///
/// 为什么要这个：平滑滚动是纯手感功能，用户报"开了没效果"时必须分清是三件事中的哪一件：
///   1. 鼠标钩子压根没收到滚轮（钩子冲突/被摘）；
///   2. 收到了但被判成"自己注入/触摸板/例外程序"而放行；
///   3. 平滑了、也注入了，但目标程序不认注入的滚轮。
/// 这里自己装一条鼠标钩子 + 一个【关掉自己的】<see cref="ScrollPump"/>，然后发**不带注入标记**的
/// 滚轮（等价于用户手拨），把计数交给 <see cref="ScrollProbeCliContract.Build"/> 生成报告与退出码。
///
/// 本文件只是壳：装钩子 / 发探针滚轮 / 采计数 / 写报告。报告文本、结论、退出码（0/1/2/3/4）
/// 全部由契约（引擎侧纯函数，可单测）决定。
///
/// 注意：会真的向前台窗口滚 8 格（约一屏），诊断完自行滚回去 4 格抵消一部分。不写用户配置。
/// </summary>
internal static class ScrollProbeCli
{
    public static int Run()
    {
        KeyboardHook? hook = null;
        WheelTuning tuning = ScrollTuningProjection.ToTuning(null);
        ScrollProbeCounters counters = new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        string dataDir = "";
        string timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        int exceptionRules = 0;
        string foreground = "";
        bool hookInstalled = false;
        string? failure = null;

        try
        {
            AppSettings settings = SettingsStore.Load();
            ScrollOptions o = settings.Scroll ?? new ScrollOptions();

            /* 报告里打印的"设置"是用户真实的设置：在把探针自己的平滑关掉之前取。 */
            tuning = ScrollTuningProjection.ToTuning(o);
            dataDir = AppPaths.DataDir;
            exceptionRules = settings.ScrollApps?.Count ?? 0;
            foreground = ForegroundWatcher.ProcessNameOf(ForegroundWatcher.ForegroundWindow());

            /* 探针自己的平滑必须关掉：否则"本进程的平滑滚动"也会发注入滚轮，
             * 就分不清看到的注入事件是"正在运行的那个 Input Plus"还是探针自己。
             * 只改内存里这一份 settings，不落盘。 */
            o.Enabled = false;

            hook = new KeyboardHook();
            using var pump = new ScrollPump(() => settings);
            pump.Attach(hook);
            hook.Start(mouseOnly: true);
            Thread.Sleep(400);
            hookInstalled = hook.MouseHookInstalled;

            long wheel0 = hook.WheelEventCount;
            long physical0 = hook.PhysicalWheelEventCount;
            long injected0 = hook.InjectedWheelEventCount;
            long smooth0 = pump.SmoothCount;
            long pixels0 = pump.SentPixels;

            // 发 8 格"非本程序标记"的滚轮（等于用户手拨）
            for (int i = 0; i < ScrollProbeEnvironment.ProbeNotches; i++)
            {
                SendWheel(ScrollProbeEnvironment.ProbeDelta);
                Thread.Sleep(ScrollProbeEnvironment.ProbeIntervalMs);
            }
            Thread.Sleep(ScrollProbeEnvironment.ProbeSettleMs);

            /* 钩子侧三个计数按探针会话取增量（旧报告口径）；泵侧的拒绝计数是累计值
             * （报告里那行写着"累计，含探针之前的真实滚轮"）。 */
            counters = pump.SnapshotCounters() with
            {
                WheelEvents = hook.WheelEventCount - wheel0,
                PhysicalWheelEvents = hook.PhysicalWheelEventCount - physical0,
                InjectedWheelEvents = hook.InjectedWheelEventCount - injected0,
                SmoothCount = pump.SmoothCount - smooth0,
                SentPixels = pump.SentPixels - pixels0,
            };

            // 往回滚 4 格，减少对用户当前窗口的打扰
            for (int i = 0; i < ScrollProbeEnvironment.ReturnNotches; i++)
            {
                SendWheel(-ScrollProbeEnvironment.ProbeDelta);
                Thread.Sleep(ScrollProbeEnvironment.ReturnIntervalMs);
            }
        }
        catch (Exception ex)
        {
            failure = ex.ToString();
        }
        finally
        {
            try { hook?.Dispose(); } catch { }
        }

        ScrollProbeCliResult result = ScrollProbeCliContract.Build(new ScrollProbeEnvironment(
            dataDir, timestamp, tuning, exceptionRules, foreground, hookInstalled, counters, failure));

        string text = result.Report;
        try { Console.Out.Write(text); Console.Out.Flush(); } catch { }
        try
        {
            string path = CliOutput.ReportPath(ScrollProbeCliContract.ReportFileName);
            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
            File.WriteAllText(path, text, new UTF8Encoding(false));
            try { Console.Out.WriteLine("报告：" + path); } catch { }
        }
        catch (Exception ex) { CoreLog.Warn("写平滑滚动探针报告失败：" + ex.Message); }
        return result.ExitCode;
    }

    private static void SendWheel(int delta)
    {
        var input = new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_MOUSE,
            U = new NativeMethods.InputUnion
            {
                mi = new NativeMethods.MOUSEINPUT
                {
                    mouseData = unchecked((uint)delta),
                    dwFlags = NativeMethods.MOUSEEVENTF_WHEEL,
                    dwExtraInfo = IntPtr.Zero,
                },
            },
        };
        NativeMethods.SendInput(1, new[] { input }, Marshal.SizeOf<NativeMethods.INPUT>());
    }
}
