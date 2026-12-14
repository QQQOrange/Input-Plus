using System;
using System.Runtime.InteropServices;
using System.Text;
using static InputPlus.Core.Interop.NativeMethods;

namespace InputPlus.Core.Input;

/// <summary>
/// 三条拓扑都要用的那几样 Win32 东西。
///
/// 为什么单独一个类而不是继续留在 <see cref="KeyboardHook"/> 里：拆分之后
/// `GetMessage` / `DispatchMessage` / `SetThreadPriority` 的调用点全在 backend 里，
/// 而它们在 <see cref="KeyboardHook"/> 里是 `private static extern` —— backend 是另一个类，
/// 够不着。把声明搬到这里，"消息泵怎么写"就只有这一份，三条拓扑也不会各写一套。
///
/// `SetWindowsHookEx` / `UnhookWindowsHookEx` / `PostThreadMessage` / `GetCurrentThreadId` /
/// 桌面相关的导出仍然用 <see cref="NativeMethods"/> 里的那份（那些本来就是共享的），
/// 这里只补它没有的几项。
/// </summary>
internal static class HookBackendInterop
{
    /* 看门狗投递给钩子线程的自定义消息。
     * 放在这里而不是 KeyboardHook：宿主（发消息的一方）与 backend（收消息的一方）
     * 必须用同一个值，分两份 const 迟早会漂。 */
    internal const uint WM_APP_REARM = 0x8001;

    /// <summary>探活：确认钩子线程还在跑（不是被摘 / 卡死）。</summary>
    internal const uint WM_APP_PING = 0x0400 + 0x2A;

    /// <summary>投给钩子线程让它退出（`GetMessage` 返回 0）。</summary>
    internal const uint WM_QUIT = 0x0012;

    /// <summary>
    /// 钩子线程优先级（照 AutoHotkey hook.cpp:3880）：TIME_CRITICAL(15)。
    ///
    /// AHK 的注释把话说得很直白：钩子线程用这个优先级，别的进程再忙，
    /// 键盘鼠标也不会被挤到后面去 —— 那正是"光标一顿一顿、按键有延迟"的来源。
    /// 回调只跑几十微秒却卡在整机输入路径上，普通优先级在机器一忙时会被排到后面。
    /// </summary>
    private const int ThreadPriorityTimeCritical = 15;

    [DllImport("user32.dll")]
    internal static extern int GetMessage(out HookMsg lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    internal static extern bool TranslateMessage(ref HookMsg lpMsg);

    [DllImport("user32.dll")]
    internal static extern IntPtr DispatchMessage(ref HookMsg lpMsg);

    [DllImport("kernel32.dll")]
    internal static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll")]
    internal static extern bool SetThreadPriority(IntPtr hThread, int nPriority);

    /// <summary>
    /// 与 <c>user32.MSG</c> 同布局。
    ///
    /// 不能复用 <see cref="KeyboardHook"/> 里那个私有的 <c>MSG</c>：它是嵌套私有类型。
    /// 字段顺序与大小必须与 Win32 一致 —— 错一个字段，`GetMessage` 就会写坏调用方栈上的内存。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct HookMsg
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    /// <summary>把当前线程提到 TIME_CRITICAL；失败只记一条（不影响功能）。</summary>
    internal static void TryRaisePriority(string what)
    {
        try { SetThreadPriority(GetCurrentThread(), ThreadPriorityTimeCritical); }
        catch (Exception ex) { CoreLog.Swallow(ex, what); }
    }

    /// <summary>取桌面对像的名字（Default / Winlogon / …）。</summary>
    internal static string DesktopName(IntPtr h)
    {
        if (h == IntPtr.Zero) return "(空)";
        var sb = new StringBuilder(256);
        return GetUserObjectInformation(h, 2 /*UOI_NAME*/, sb, sb.Capacity, out _) ? sb.ToString() : "(未知)";
    }

    /// <summary>
    /// 把当前线程切到**输入桌面**上（如果本来不是）。
    ///
    /// 必须在装钩子之前调用：钩子绑定的是线程当时的桌面，装完再切无效。
    /// 返回一段可直接写进日志的描述。
    /// </summary>
    internal static string AlignToInputDesktop()
    {
        string mine = DesktopName(GetThreadDesktop(GetCurrentThreadId()));

        IntPtr input = OpenInputDesktop(0, false, 0x000F01FF /*DESKTOP_ALL*/);
        if (input == IntPtr.Zero)
            return $"钩子桌面={mine}；输入桌面打不开（错误码 {Marshal.GetLastWin32Error()}）";

        try
        {
            string theirs = DesktopName(input);
            if (string.Equals(mine, theirs, StringComparison.Ordinal))
                return $"钩子桌面={mine}（与输入桌面一致）";

            if (SetThreadDesktop(input))
                return $"钩子桌面={mine} → 已切到输入桌面={theirs}（原来不在同一桌面，钩子收不到按键）";

            return $"钩子桌面={mine} 输入桌面={theirs}，切换失败（错误码 {Marshal.GetLastWin32Error()}）";
        }
        finally { CloseDesktop(input); }
    }
}
