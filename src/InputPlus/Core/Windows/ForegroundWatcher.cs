using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using static InputPlus.Core.Interop.NativeMethods;

namespace InputPlus.Core.Windows;

/// <summary>
/// 前台窗口监听：当前前台窗口属于哪个进程。
///
/// 用于「按应用自动启用层」——切到 IDE 自动叠加开发层，切回浏览器自动回基础层。
///
/// ## 为什么用 SetWinEventHook 而不是轮询
///
/// 轮询要么太频繁（耗电），要么太迟钝（切过去半秒还不对）。
/// `EVENT_SYSTEM_FOREGROUND` 是系统主动通知，代价接近零。
///
/// ## 隐私
///
/// **只取进程名**（`code.exe`），不取窗口标题、不取路径、不上传。
/// 这一点在设置页也写明了 —— 监听前台容易被误读成"监视"。
/// </summary>
public sealed class ForegroundWatcher : IDisposable
{
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;

    /// <summary>
    /// "跳过本进程窗口的事件"。**故意不用它** —— 见 <see cref="Start"/> 里的说明：
    /// 带上它，本进程窗口成为前台时我们收不到通知，`Current` 会一直停在别的程序上，
    /// 所有"前台是不是我自己"的判据都跟着失效。留这个常量只为让下一个人看到
    /// "这不是漏了，是拿掉了"。
    /// </summary>
    private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
    private const int PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    private delegate void WinEventDelegate(
        IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
        int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr mod,
        WinEventDelegate proc, uint pid, uint tid, uint flags);

    /// <summary>前台进程变化（参数是规范化的进程名，如 code.exe）。</summary>
    public event Action<string>? Changed;

    /// <summary>当前前台进程名；取不到时为空串。</summary>
    public string Current { get; private set; } = "";

    private WinEventDelegate? _proc;     // 必须保存引用，否则会被 GC 回收导致回调消失
    private IntPtr _hook = IntPtr.Zero;

    public bool Start()
    {
        if (_hook != IntPtr.Zero) return true;

        _proc = OnWinEvent;
        /* ★ 2026-12-03：这里**不能**再带 `WINEVENT_SKIPOWNPROCESS`。
         *
         * 那个标志的意思是"跳过本进程的窗口产生的事件"。当初加它只是省一次无用的回调，
         * 代价却是**本进程窗口成为前台时我们永远不知道**：`Current` 会一直停在上一个
         * 别的程序上。Qbar 现场就是这样 —— 面板明明是前台，每条诊断都写着
         * `fg=mydouyin.exe own=0`，于是所有"前台是不是我自己"的判据
         * （`HotkeyEngine.OwnWindowInputMode`、以及整整一条"自家窗口时改走 Raw Input"
         * 的兜底通道）**全是死代码**，一次都没生效过。
         *
         * 为什么选"去掉标志"而不是"保留标志 + 再加一条直接信号"
         * （Qbar / 设置页在激活时主动告诉引擎"自己在前台"）：
         *   · 直接信号要改的地方是 N 个窗口 × 2 条路径（激活/失活），
         *     而漏掉任何一个窗口的表现都是"那个窗口里键全丢"—— 这个 bug 我们已经
         *     修过三次了，不该再靠"记得在每个窗口里都调一下"来保证正确；
         *   · 监听本身是系统主动通知，多收一条自己的事件代价接近零（Qbar 一次会话
         *     只有几次前台切换，不是按键级热路径）；
         *   · 一条通路只有一个事实来源，排查时 `fg=inputplus.exe` 直接可见 ——
         *     而不是"某个窗口忘了发信号所以看起来像没切"。
         *
         * 下游唯一要照顾的是"层规则按进程名匹配"：本进程名 `inputplus.exe` 一般不在
         * 用户的规则里，最坏结果是切回基础层，而且 AppHost.OnForegroundChanged 里
         * 对"前台是自己"做了显式早退（不动叠加层、不弹提示），见那里的说明。
         *
         * `WINEVENT_OUTOFCONTEXT` 必须保留：回调要投递到我们自己的消息循环，
         * 用 INCONTEXT 会让系统在目标线程的上下文里等我们返回，等于把前台切换
         * 和我们这条链绑死（我们一卡，用户切窗口就卡）。 */
        _hook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND,
            IntPtr.Zero, _proc, 0, 0, WINEVENT_OUTOFCONTEXT);

        if (_hook == IntPtr.Zero)
        {
            CoreLog.Warn("前台窗口监听安装失败（按应用自动切层将不可用）");
            return false;
        }

        Refresh();      // 先按当前前台算一次，避免"必须先切一次窗口才生效"
        return true;
    }

    /// <summary>重新读一次当前前台（设置里改了规则后调用）。</summary>
    public void Refresh()
    {
        string name = ProcessNameOf(GetForegroundWindow());
        if (name.Length == 0) return;

        Current = name;
        try { Changed?.Invoke(name); } catch (Exception ex) { CoreLog.Warn("前台变更处理失败：" + ex.Message); }
    }

    private void OnWinEvent(IntPtr hook, uint evt, IntPtr hwnd,
        int idObject, int idChild, uint thread, uint time)
    {
        // 只关心窗口本身（会话里的 OBJECTID_SELF），过滤掉菜单/光标等子对象
        if (idObject != 0 || idChild != 0) return;

        string name = ProcessNameOf(hwnd);
        if (name.Length == 0) return;

        Current = name;
        try { Changed?.Invoke(name); } catch (Exception ex) { CoreLog.Warn("前台变更处理失败：" + ex.Message); }
    }

    /// <summary>当前前台窗口句柄（宏条件求值用）。</summary>
    public static IntPtr ForegroundWindow() => GetForegroundWindow();

    /// <summary>取窗口标题（宏条件求值用）。取不到返回空串。</summary>
    public static string TitleOf(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return "";

        try
        {
            /* 卡住的窗口不要去问标题：GetWindowText 对别的进程是
             * SendMessage(WM_GETTEXT)，目标没响应时会一直等到系统超时。
             * 宏条件（"前台是 X"）是在按键动作线程上求值的，
             * 一旦堵住就是"所有快捷键失灵"，比读不到标题严重得多。 */
            if (IsHungAppWindow(hwnd)) return "";

            int len = GetWindowTextLength(hwnd);
            if (len <= 0) return "";

            var sb = new System.Text.StringBuilder(len + 2);
            int got = GetWindowText(hwnd, sb, sb.Capacity);
            return got > 0 ? sb.ToString(0, got) : "";
        }
        catch { return ""; }
    }

    /// <summary>取窗口所属进程名（小写，含 .exe）。</summary>
    public static string ProcessNameOf(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return "";

        try
        {
            /* 走 WindowService.GetProcessPath：那里有 700ms 缓存，而且**只此一份**实现。
             *
             * 这里原来自己又写了一遍 OpenProcess + QueryFullProcessImageName ——
             * 同一个跨进程调用在仓库里有两份代码，两份都要各自改、各自加缓存。
             * 而它的调用点正是平滑滚动的热路径（每滚一格一次），
             * 所以合并到 WindowService 之后滚动这条路顺带就跟着缓存了。 */
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return "";

            string path = WindowService.GetProcessPath(pid);
            return path.Length == 0 ? "" : Path.GetFileName(path).ToLowerInvariant();
        }
        catch { return ""; }
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero)
        {
            try { UnhookWinEvent(_hook); } catch { }
            _hook = IntPtr.Zero;
        }
        _proc = null;
    }
}
