using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using static InputPlus.Core.Interop.NativeMethods;

namespace InputPlus.Core.Memory;

/// <summary>
/// 空闲内存回收：把"已经不用了"的页从工作集里换出去。
///
/// 为什么需要它：
///   WPF 在首次渲染界面时会申请一批临时的渲染缓冲与位图（4K@200% 下一块整屏就是
///   31.6 MB），这些页在界面稳定后仍然驻留在工作集里，任务管理器看起来就是"很占内存"。
///   窗口显示后调用 <c>SetProcessWorkingSetSize(-1,-1)</c> 可以让系统把这些暂时不用的
///   页换出去，常驻内存明显下降，而再次打开界面时系统会按需换回来，不影响使用。
///
/// 它**不能**做什么：
///   · 不能让"提交大小"下降——提交是已经向系统要下来的额度，只有进程退出才还；
///   · 不能替代"别再创建这个窗口"——只 Trim 不关窗，页马上又会被摸回来；
///   · 不适合放在按键热路径上——Trim 之后第一次缺页会明显变慢（几毫秒到几十毫秒）。
///
/// 所以本类的定位是：**关掉一个贵窗口之后的收尾**，不是运行期的常态操作。
/// 相关：<see cref="IdleReclaimer"/> 负责"什么时候关"，本类负责"关完怎么把页还回去"。
/// </summary>
public static class MemoryTrimmer
{
    /// <summary>上一次 Trim 的时刻。默认 30 秒节流，避免频繁抖动（见 <see cref="Trim"/>）。</summary>
    private static DateTime _lastTrim = DateTime.MinValue;

    /// <summary>把当前进程的工作集收缩到最小（内部有 30 秒节流，<paramref name="force"/> 可绕过）。</summary>
    public static void Trim(bool force = false)
    {
        if (!force && (DateTime.Now - _lastTrim).TotalSeconds < 30) return;
        _lastTrim = DateTime.Now;
        try
        {
            using var p = Process.GetCurrentProcess();
            if (SetProcessWorkingSetSize(p.Handle, new IntPtr(-1), new IntPtr(-1)))
            {
                CoreLog.Info("已回收空闲内存页");
            }
            else
            {
                // 某些受管环境（沙箱、组策略）会拒绝这个调用，属于可忽略的非致命情况
                CoreLog.Info($"回收内存页被系统拒绝（错误码 {Marshal.GetLastWin32Error()}），继续正常运行");
            }
        }
        catch (Exception ex)
        {
            CoreLog.Info("回收内存页跳过：" + ex.Message);
        }
    }

    /// <summary>
    /// 关掉一个"贵窗口"之后的统一收尾：先收托管堆，再收缩工作集。
    ///
    /// 为什么两步都少不了：
    ///   · <c>Window.Close()</c> 只是把窗口从可视树摘下来，WPF 的
    ///     <c>BitmapSource</c> / <c>HwndTarget</c> / 绘图资源要等终结器跑完才真正释放；
    ///   · 只 Trim 不 GC，那些页还被托管对象引用着，系统根本换不出去
    ///     （实测：只 Close 时工作集回到 278 MB，Close+GC+Trim 才回到 182 MB）。
    ///
    /// 代价与边界：
    ///   · 一次全量 GC 在界面线程上是 10–50 ms 量级的停顿，所以**只在关窗这种低频路径**调用，
    ///     绝不能放进按键/滚轮/手势采样这些每帧都跑的路径；
    ///   · <c>compacting: true</c> 会整理大对象堆，顺带把 LOH 碎片收掉——这里开着更划算。
    /// </summary>
    /// <param name="what">日志里用的窗口名（"手势覆盖层" / "文件对话框浮层"），便于事后对账。</param>
    public static void AfterHeavyWindowClosed(string what)
    {
        try
        {
            /* 收两轮：第一轮让 WPF 的终结器把原生资源放掉，第二轮把第一轮产生的
             * 可回收对象（终结器队列里的包装对象）也清干净。少一轮就会看到
             * "关了一次、内存只降了一半"。 */
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);

            Trim(force: true);
            CoreLog.Info($"[内存] {what} 已关闭：回收托管堆并收缩工作集");
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "关闭窗口后回收内存");
        }
    }
}
