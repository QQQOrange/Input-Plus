using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using InputPlus.Core.Input;
using static InputPlus.Core.Interop.NativeMethods;

namespace InputPlus.Core;

/// <summary>
/// 独立钩子自检（<c>--hooktest</c>）：只装钩子，自己敲两下，数回调。
///
/// 为什么单独做一条命令：<c>--diag</c> 里的"钩子自测"装的是它**自己**的钩子，
/// 通过与否和程序实际用的 <see cref="KeyboardHook"/> 不是一回事。
/// 排查"钩子句柄在、却一个事件都收不到"时，需要一条只包含钩子本身的最小路径。
///
/// 输出走 <see cref="CliOutput"/>：本程序是窗口型 exe，直接 <c>Console.WriteLine</c>
/// 在 PowerShell 里既不会等待也不会显示 —— 结果会"一点反应都没有"。
/// </summary>
internal static class HookSelfTest
{

    public static int Run()
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== 钩子独立自检 ===");
        sb.AppendLine($"时间      : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"管理员权限: {(Core.ElevationHelper.IsElevated ? "是" : "否")}");
        sb.AppendLine($"前台窗口  : 0x{GetForegroundWindow().ToInt64():X}");
        sb.AppendLine();

        using var hook = new KeyboardHook();
        hook.Start();

        sb.AppendLine($"安装          : {(hook.IsRunning ? "成功" : "失败")}");
        sb.AppendLine($"句柄非零      : {hook.HookInstalled}");
        sb.AppendLine($"鼠标钩子      : {hook.MouseHookInstalled}");
        sb.AppendLine($"探活 ping     : {(hook.Ping() ? "有响应" : "无响应")}");
        /* ★ 2026-12-02：以前这里只有"句柄非零=True"就等于通过，而句柄在系统
         * 摘钩之后仍然非零。原生模式下 C# 回调压根不装，"最长回调"恒 0ms ——
         * 一份看起来全绿、其实什么都没测的报告。现在把原生层的真实统计和
         * 鼠标探针都打出来。 */
        sb.AppendLine($"钩子实现      : {(hook.NativeMode ? "原生 iphook.dll（Rust）" : "C# 托管钩子")}");
        sb.AppendLine($"钩子线程      : {hook.ThreadState}");
        if (hook.NativeMode)
        {
            sb.AppendLine($"原生统计      : {NativeHook.Describe()}");
            sb.AppendLine($"队列丢弃      : {hook.NativeDropped}");
        }
        bool? mouseProbe = hook.MouseSelfProbe();
        sb.AppendLine($"鼠标探活      : " + (mouseProbe switch
        {
            true => "收到事件 ✓",
            false => "收不到事件 ✗（钩子可能已被系统摘掉）",
            _ => "注入失败（结论未知）",
        }));
        sb.AppendLine();

        int total = 0;
        for (int round = 1; round <= 3; round++)
        {
            long before = hook.KeyEventCount;
            keybd_event(0x87, 0, 0, UIntPtr.Zero);        // F24 按下（不带标记）
            Thread.Sleep(40);
            keybd_event(0x87, 0, 2, UIntPtr.Zero);        // 抬起
            Thread.Sleep(500);

            long after = hook.KeyEventCount;
            long delta = after - before;
            total += (int)delta;
            sb.AppendLine($"第 {round} 轮：注入前={before} 注入后={after} 增量={delta}" +
                          $"  探活={(hook.Ping() ? "有响应" : "无响应")}" +
                          $"  最长回调={hook.MaxCallbackCostMs:F2}ms" +
                          (hook.NativeMode ? $"（原生平均 {hook.NativeAvgCallbackUs:F2}us）" : ""));
        }

        sb.AppendLine();
        sb.AppendLine(total > 0 ? "结论：钩子能收到按键 ✓" : "结论：钩子收不到任何按键 ✗");

        /* 顺手验一次"原地重装"这条路：它是钩子被系统摘掉之后唯一的兜底，
         * 以前没有任何一条自检能证明它还通。（只在原生模式下有意义。） */
        if (hook.NativeMode && NativeHook.IsActive)
        {
            bool rearmPosted = NativeHook.Rearm();
            Thread.Sleep(200);
            sb.AppendLine();
            sb.AppendLine($"原地重装      : {(rearmPosted ? "已投递 ✓" : "投不进 ✗")}  累计 {NativeHook.Rearms()} 次");
            sb.AppendLine($"重装后状态    : 运行中={NativeHook.IsActive} 事件={NativeHook.EventCount()} 丢弃={NativeHook.Dropped()}");
            sb.AppendLine($"原生统计(终)  : {NativeHook.Describe()}");

            /* 顺手验一下别名"预装吞空格"要用的那条导出：把 VK_SPACE 的掩码写进去再清掉。
             *
             * 只写掩码、**不开吞键总闸**（`iphook_swallow_enabled` 仍为 0），所以这一下
             * 不会真的吞掉任何按键，纯属"导出在不在、写进去会不会报错"的探针。
             * 它证明的是：这套 arming 依赖的 `iphook_swallow_set_mods` 在这台机器上是通的。
             * ⚠ 它**不能**证明"物理按下的空格真的被吞掉" —— 那只能靠真人按键观察。 */
            bool maskOk = NativeHook.SetSwallowMaskNow(0x20, 0xFFFF)
                       && NativeHook.SetSwallowMaskNow(0x20, 0x0000);
            sb.AppendLine($"空格掩码直写  : " + (maskOk
                ? "OK ✓（0x20 → 0xFFFF → 0，arming 用的导出可用）"
                : "失败 ✗（旧 iphook.dll？arm 会退化成'留一个空格'）"));
        }
        if (total == 0)
        {
            sb.AppendLine();
            sb.AppendLine("说明：连程序自己注入的按键都收不到，说明这台机器上有东西");
            sb.AppendLine("（安全软件 / 输入过滤驱动 / 系统策略）拦住了低级键盘钩子。");
            sb.AppendLine("下一步：把本程序加入安全软件白名单，或改用普通权限再试一次。");
        }

        CliOutput.Report("Input Plus · 钩子自检", "hooktest.txt", sb.ToString());
        return total > 0 ? 0 : 1;
    }
}
