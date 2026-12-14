using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using InputPlus.Core;
using InputPlus.Core.Interop;

namespace InputPlus.UI;

/// <summary>
/// 屏幕几何的**单一真值**：指针在哪台屏、这台屏的矩形、这台屏的缩放比。
///
/// ## 为什么要有这个类
///
/// 这三件事以前各有两份实现，而且两份的**枚举方式都不一样**：
///
/// · `GestureService.RectAt`（角落/贴边/热角判定）：`MonitorFromPoint(MONITOR_DEFAULTTONEAREST)`
///   + `GetMonitorInfo`，只回答"指针那一台"；
/// · `GestureOverlayHost.ProbeMonitors`（覆盖层建窗）：`EnumDisplayMonitors` 回调
///   + `GetMonitorInfo` + `GetDpiForMonitor`，回答"全部 + 每台的缩放"。
///
/// 两份实现各自都对，错的是**它们之间没有对账** —— 这正是 TD-08 的形状：
/// P0 的现场是"双屏上角落手势一次都不触发"，根因是角落判定当时还在走
/// `GetSystemMetrics(SM_*VIRTUALSCREEN)`（整个虚拟桌面的**外接矩形**），
/// 而热角走的是单屏 `MonitorFromPoint`。两条路都能跑，只是在双屏下答案不同。
///
/// 上一轮已经把那两条路收敛成一条（`RectAt`），但"覆盖层枚举"仍然是另一份
/// 独立的 P/Invoke 序列。同一个概念写两遍，就还有第二次跑偏的机会 ——
/// 例如覆盖层将来要"按工作区摆"而手势判定按"整屏"摆，两份就会在任务栏高度上分歧，
/// 表现是"轨迹画在任务栏下面一点"这种没人会想到去查的偏移。
///
/// ## 应当记住的两条口径
///
/// 1. **整屏，不是工作区**（`rcMonitor` 而不是 `rcWork`）：轨迹要能画到任务栏和
///    屏幕边缘上，角落手势也要能在屏幕真正的角上触发。
/// 2. **DPI 问的是"这块屏"**（`GetDpiForMonitor(MDT_EFFECTIVE_DPI)`），不是
///    "窗口现在在哪块屏" —— 窗口还没建出来的时候后者根本答不上来。
///    拿不到一律回 1.0：宁可把轨迹画小一点，也不能放大到看不见。
///
/// ⚠ 本类要问系统要显示器，**自检里给不出"双屏"**。所以每一条能被断言的判据
/// 都留了纯函数入口（<see cref="NormalizeScale"/> / <see cref="IsUsableRect"/>），
/// 由自检逐格钉住；「真的枚举」那一层用"接线断言"守住（见 `SelfTest.ScreenGeometry`）。
/// </summary>
internal static class MonitorGeometry
{
    /// <summary>缩放比的可信范围。0.5 = 极小屏（200% 缩反），8 = 8 倍。</summary>
    internal const double MinScale = 0.5;
    internal const double MaxScale = 8.0;

    /// <summary>
    /// 缩放比归一。
    ///
    /// 纯函数。`GetDpiForMonitor` 失败时 `dx` 是 0 → `0/96 = 0`；
    /// 某些虚拟显示器/驱动会报出 1 以下或离谱大的值。这两种都必须回 1.0：
    /// 0 会把整条轨迹乘成 0（画出来什么都没有，而窗口、日志、自检全都正常）。
    /// </summary>
    internal static double NormalizeScale(double scale)
        => scale is >= MinScale and <= MaxScale ? scale : 1.0;

    /// <summary>矩形是不是一块真的屏（宽高都为正）。纯函数。</summary>
    internal static bool IsUsableRect(double width, double height) => width > 0 && height > 0;

    /// <summary>某台显示器的缩放比。拿不到 / 不合理都回 1.0。</summary>
    internal static double ScaleOf(IntPtr monitor)
    {
        try
        {
            if (monitor != IntPtr.Zero
                && NativeMethods.GetDpiForMonitor(monitor, NativeMethods.MDT_EFFECTIVE_DPI,
                                                  out uint dx, out _) == 0
                && dx > 0)
            {
                return NormalizeScale(dx / 96.0);
            }
        }
        catch (Exception)
        {
            /* 老系统（Win7/8）没有 Shcore.dll：DllNotFoundException 是预期内的。 */
        }
        return 1.0;
    }

    /// <summary>读一台显示器的整屏矩形（物理像素、虚拟屏坐标）。</summary>
    internal static bool TryRectOf(IntPtr monitor, out Rect bounds)
    {
        bounds = Rect.Empty;
        if (monitor == IntPtr.Zero) return false;
        try
        {
            var mi = new NativeMethods.MONITORINFO
            {
                cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>(),
            };
            if (!NativeMethods.GetMonitorInfo(monitor, ref mi)) return false;

            var rc = mi.rcMonitor;
            if (!IsUsableRect(rc.Width, rc.Height)) return false;

            bounds = new Rect(rc.Left, rc.Top, rc.Width, rc.Height);
            return true;
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "读显示器矩形");
            return false;
        }
    }

    /// <summary>
    /// 指针**所在那一台**显示器的整屏矩形。角落/贴边/热角/任务栏判定全都走这里。
    ///
    /// `MONITOR_DEFAULTTONEAREST` 是必须的：指针落在两块屏之间的缝隙（或虚拟桌面
    /// 的外接矩形里但没有真实显示器覆盖的那块）时，它会给出最近的一台 ——
    /// 换成 `MONITOR_DEFAULTTOPRIMARY` 就会在副屏边缘莫名其妙按主屏算。
    /// </summary>
    internal static bool TryRectAt(double px, double py, out Rect bounds)
    {
        bounds = Rect.Empty;
        try
        {
            var pt = new NativeMethods.POINT { X = (int)Math.Round(px), Y = (int)Math.Round(py) };
            IntPtr mon = NativeMethods.MonitorFromPoint(pt, NativeMethods.MONITOR_DEFAULTTONEAREST);
            return TryRectOf(mon, out bounds);
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "定位指针所在显示器");
            return false;
        }
    }

    /// <summary>
    /// 枚举系统里所有显示器：整屏矩形 + 该屏缩放比。
    ///
    /// 枚举失败时**不放弃**，退化成"一台覆盖窗口"（等价于每显示器覆盖之前的旧行为）：
    /// 轨迹可能画得不准，但绝不能让"一笔手势一个像素都不显示"。
    /// </summary>
    internal static List<(Rect Bounds, double Scale)> ProbeAll()
    {
        var list = new List<(Rect Bounds, double Scale)>();

        /* 委托必须先落成局部变量再传：回调是**同步执行**的（EnumDisplayMonitors 返回时
         * 已经全部调完），但 GC 不认这条约定，所以下面还有 GC.KeepAlive(proc)。
         * 少了它，极端情况下委托会在枚举过程中被回收 —— 那是"偶尔一台屏黑着"的经典成因。 */
        MonitorEnumProc proc = (IntPtr monitor, IntPtr hdc, IntPtr rect, IntPtr data) =>
        {
            /* 单台读失败不能中断枚举：return true = 继续下一台。 */
            try
            {
                if (TryRectOf(monitor, out Rect bounds))
                    list.Add((bounds, ScaleOf(monitor)));
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "读显示器信息"); }
            return true;
        };

        try
        {
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, proc, IntPtr.Zero);
            GC.KeepAlive(proc);
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "枚举显示器"); }

        if (list.Count > 0) return list;

        /* 兜底①：问主屏。 */
        try
        {
            IntPtr primary = NativeMethods.MonitorFromPoint(
                new NativeMethods.POINT(0, 0), NativeMethods.MONITOR_DEFAULTTONEAREST);
            if (TryRectOf(primary, out Rect bounds))
            {
                list.Add((bounds, ScaleOf(primary)));
                return list;
            }
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "读主显示器信息"); }

        /* 兜底②：整个虚拟桌面外接矩形、缩放 1.0。 */
        list.Add((new Rect(
            SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            Math.Max(1, SystemParameters.VirtualScreenWidth),
            Math.Max(1, SystemParameters.VirtualScreenHeight)), 1.0));
        return list;
    }

    /// <summary>
    /// 点落在哪一块屏上（纯函数，参数是矩形表）。用于把"物理坐标"分派到某一块覆盖层。
    /// 不落在任何一块上时回 -1 —— 调用方必须显式处理，不能默认取 0
    /// （默认取 0 会让副屏上的轨迹全部画到主屏）。
    ///
    /// 判据是**半边开区间** <c>[Left, Right) × [Top, Bottom)</c>：
    /// · 两块屏的接缝只归右边/下面那一台（接缝上永远有且只有一个答案）；
    /// · 点在虚拟桌面外面 → -1，调用方跳过这一个点而不是抛异常；
    /// · 两块屏重叠（克隆模式、显卡驱动摆出来的怪布局）→ 取列表里靠前那台，
    ///   枚举顺序由系统给，稳定可复现；
    /// · 退化矩形（宽或高 ≤ 0.5）直接跳过：那是"枚举到一台假显示器"的现场，
    ///   让它参与判定等于让一个点随机归给一台看不见的屏。
    /// </summary>
    internal static int IndexAt(IReadOnlyList<Rect>? monitors, double px, double py)
    {
        if (monitors == null) return -1;
        for (int i = 0; i < monitors.Count; i++)
        {
            Rect r = monitors[i];
            if (r.Width <= 0.5 || r.Height <= 0.5) continue;
            if (px >= r.Left && px < r.Right && py >= r.Top && py < r.Bottom) return i;
        }
        return -1;
    }

    // ───────────────────── Win32 ─────────────────────
    //
    // 这两条声明原来住在 GestureOverlayHost 里（`private`）。跟着实现搬到这里：
    // 声明在一处、实现在另一处，就是"同一个接口两份真值"的另一种写法。

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, IntPtr rect, IntPtr data);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);
}
