using System;
using System.Runtime.InteropServices;
using System.Threading;
using static InputPlus.Core.Interop.NativeMethods;

namespace InputPlus.Core.Input;

/// <summary>
/// 拓扑③：`CLP_HOOK_UI_THREAD=1` 时把钩子装在**调用线程**（WPF 界面线程）上。
///
/// 依据：程序里的 `--diag` / `KeyDiagnostics` 就是装在自己的线程上，
/// 在所有的测试里从未失效过；而装在后台线程上的那条链路会时好时坏。
/// 所以这条实验路保留着，用来对照"是不是线程的问题"。
///
/// 与托管线程那套的区别只有两点：
///   · 没有自己的线程，也没有自己的消息泵 —— 界面线程的 WPF 消息循环顺手就把
///     `WM_APP_REARM` / `WM_APP_PING` 泵过去了（所以 `ThreadId` 是**当前**线程的 tid，
///     `CarrierThread` 恒为 null，`ThreadState` 会如实报"(无线程)"）；
///   · 卸载不能"停线程"，只能把句柄摘掉。
/// </summary>
internal sealed class UiThreadBackend : HookBackendBase
{
    public UiThreadBackend(IHookBackendHost host) : base(host, mouseOnly: false) { }

    public override string Name => "界面线程（CLP_HOOK_UI_THREAD）";

    /// <summary>界面线程模式没有"载体线程"这个概念（线程是调用方的，不归我们停）。</summary>
    public override Thread? CarrierThread => null;

    public override bool Install()
    {
        /* 界面线程模式也算"新的一代"：以前起过又没退干净的钩子线程（Stop 的 Join 超时）
         * 会在自己收尾时把意愿标志清掉，界面线程这套钩子就跟着哑了。
         * 加一次代次让它立刻变成"旧代"，收尾时一个字都不许写。 */
        Gen.Next();
        ResetSettled();

        Tid = GetCurrentThreadId();
        string desktopText = HookBackendInterop.AlignToInputDesktop();
        var h = SetWindowsHookEx(WH_KEYBOARD_LL, Host.KeyboardProc, GetModuleHandle(null), 0);
        Hook = h;

        KeyboardHook.TraceNote($"hook installed tid={Tid} handle=0x{h.ToInt64():X}");
        CoreLog.Info($"钩子装在当前线程 tid={Tid} 安装结果=0x{h.ToInt64():X}；{desktopText}");
        if (h == IntPtr.Zero) Host.MarkHookError("键盘钩子安装失败", Marshal.GetLastWin32Error());

        /* 鼠标钩子也装在当前（界面）线程上 —— 这条实验路本来就是要复现
         * "装在界面线程上到底行不行"，所以不另起线程。 */
        Host.InstallMouseHook();

        /* 意愿标志放到最后：与拆分段前的 `InstallOnCurrentThread` 同序 ——
         * 装完才声明"我在跑了"，中途抛异常时外面不会看到一个假"运行中"。 */
        Running = true;

        /* 这条拓扑是同步装完才返回的，所以"装完了"就是这一行。
         * 置位是为了让 `Settled` 在三条拓扑上语义一致（见 HookBackendBase.Settled）。 */
        MarkSettled();
        return true;
    }

    public override void Uninstall()
    {
        Running = false;

        var h = Hook;
        Hook = IntPtr.Zero;
        if (h != IntPtr.Zero) UnhookWindowsHookEx(h);

        Tid = 0;
        /* 鼠标句柄归宿主：`KeyboardHook.Stop()` 的兜底那一步会卸（见那里注释）。 */
    }

    /// <summary>
    /// 界面线程上的就地重装：直接走 C# 侧那套（先装新的再卸旧的，无空窗）。
    /// 之所以不用投消息：这条 backend 没有自己的线程，调用方**就是**界面线程。
    /// </summary>
    public override void Rearm() => base.Rearm();
}
