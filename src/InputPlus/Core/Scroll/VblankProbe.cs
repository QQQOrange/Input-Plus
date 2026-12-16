using System;
using System.Diagnostics;
using InputPlus.Core.Interop;

namespace InputPlus.Core.Scroll;

/// <summary>
/// 显示刷新率的探测（宿主能力，纯平台调用；算术全部在 <c>InputPlus.Wheelflow.FramePacer</c>）。
///
/// 为什么单独留这一个文件：旧实现里节拍、相位、刷新率归一混在一个 149 行的类里，其中
/// 只有"问 GDI 主屏刷新率多少"和"问一次合成器下一次 vblank 在哪"这两件事真的碰系统 ——
/// 其余是纯算术，已经交给引擎侧的 <see cref="InputPlus.Wheelflow.FramePacer"/>。
///
/// 两条都是"拿不到就照旧跑"：远程桌面 / DWM 被关 / 虚拟机 / dwmapi 缺失时必须能返回
/// 失败或默认值，绝不能把平滑滚动整个停掉。
/// </summary>
internal static class VblankProbe
{
    /// <summary>探不到刷新率时的假定值（60Hz → 16.6ms 一帧）。</summary>
    internal const int DefaultRefreshHz = 60;

    /// <summary>可信刷新率的下限：低于它（0 = 未知、1 = GDI 默认哨兵）一律按默认值。</summary>
    internal const int MinRefreshHz = 20;

    /// <summary>可信刷新率的上限：驱动乱报（如 1000）时也按默认值。</summary>
    internal const int MaxRefreshHz = 360;

    /// <summary>
    /// 问 GDI 主屏刷新率（<c>GetDeviceCaps(VREFRESH)</c>）并归一；拿不到给
    /// <see cref="DefaultRefreshHz"/>。这是一次 GDI 调用，调用方要自己缓存（见 ScrollPump 的 10 秒 TTL）。
    /// </summary>
    internal static int TryMeasureRefreshHz()
    {
        int refresh = 0;
        try
        {
            IntPtr hdc = NativeMethods.GetDC(IntPtr.Zero);
            if (hdc != IntPtr.Zero)
            {
                refresh = NativeMethods.GetDeviceCaps(hdc, 116 /* VREFRESH */);
                NativeMethods.ReleaseDC(IntPtr.Zero, hdc);
            }
        }
        catch { /* 拿不到就按 60Hz 自由跑 */ }
        return NormalizeHz(refresh);
    }

    /// <summary>把驱动报的刷新率归一成可信值（0/1 是 GDI 的"未知/默认"哨兵，不能拿去算周期）。</summary>
    internal static int NormalizeHz(int hz)
        => hz is >= MinRefreshHz and <= MaxRefreshHz ? hz : DefaultRefreshHz;

    /// <summary>
    /// 等下一次 vblank，并用调用方给的时钟（微秒）打时间戳。
    ///
    /// 拿不到合成器（远程桌面、DWM 被关、dwmapi 缺失）返回 false —— 调用方必须能照旧跑。
    /// 这是本类唯一的阻塞入口，所以**只在起手时调**（每帧调等于把节拍交给合成器）。
    /// </summary>
    internal static bool TryMeasurePhaseUs(Func<long> clock, out long phaseUs)
    {
        ArgumentNullException.ThrowIfNull(clock);
        phaseUs = 0;
        try
        {
            if (NativeMethods.DwmFlush() != 0) return false;
            phaseUs = clock();
            return true;
        }
        catch
        {
            /* dwmapi.dll 在 Server Core / 精简系统上可能整个不存在（DllNotFound）。
             * 抛出去会打断整段动画的起手 —— 没有合成器的机器只是相位对不齐，不该不能平滑。 */
            return false;
        }
    }
}
