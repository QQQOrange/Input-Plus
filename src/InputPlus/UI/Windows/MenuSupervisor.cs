using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace InputPlus.UI.Windows;

/// <summary>
/// 附加菜单的**监视线程**（v1.7.50）。
///
/// 为什么必须是一条独立线程，而不是再来一个 DispatcherTimer：
/// 菜单所有"该收了"的判据以前都长在界面线程上（Deactivated / 关闭保险 / 悬停轮询），
/// 界面线程一卡，它们一起死 —— 而"界面线程卡住"正是这类现场最要命的形态。
/// 这条线程只做两件与 WPF 无关的事：
///
///   ① <c>SetWinEventHook(EVENT_SYSTEM_FOREGROUND)</c>：前台一变就通知（不轮询）；
///   ② 每 250ms 往界面线程投一个 ping，1.5 秒没回就置
///      <see cref="MenuSession.UiStuck"/> —— 钩子读到它就整个放行鼠标（fail-open）。
///
/// 它**不碰任何 WPF 对象**：回调只把"前台换成了哪个窗口"抛给宿主，
/// 宿主自己决定收不收；要收也只是往界面线程投一个 BeginInvoke。
/// </summary>
internal static class MenuSupervisor
{
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;

    /// <summary>界面线程超过这么久没回 ping 就判"卡死"。</summary>
    private const int UiStuckMs = 1500;

    private delegate void WinEventProc(IntPtr hook, uint evt, IntPtr hwnd,
        int idObject, int idChild, uint thread, uint time);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module,
        WinEventProc proc, uint pid, uint tid, uint flags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hook);

    private static readonly object Gate = new();
    private static Thread? _thread;
    private static Dispatcher? _dispatcher;
    private static WinEventProc? _proc;          // 必须存引用，否则被 GC 就再也不回调
    private static IntPtr _hook;
    private static volatile bool _running;
    private static Action<IntPtr>? _onForeground;

    private static long _lastAck;
    private static long _pingAt;
    private static int _stuck;

    /// <summary>
    /// 起一条监视线程（幂等）。<paramref name="onForeground"/> 在**监视线程**上被调用，
    /// 参数是新的前台窗口句柄；实现里不许碰 WPF，只能做判断 + Dispatcher.BeginInvoke。
    /// </summary>
    internal static void EnsureStarted(Action<IntPtr> onForeground)
    {
        _onForeground = onForeground;
        lock (Gate)
        {
            if (_running) return;
            _running = true;
            _thread = new Thread(Loop)
            {
                IsBackground = true,
                Name = "InputPlus.MenuSupervisor",
            };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
        }
    }

    private static void Loop()
    {
        _dispatcher = Dispatcher.CurrentDispatcher;
        _proc = OnWinEvent;
        try
        {
            _hook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero, _proc, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
            InputPlus.Core.CoreLog.Info($"附加菜单监视线程已启动（hook=0x{_hook.ToInt64():X}）");
        }
        catch (Exception ex)
        {
            InputPlus.Core.CoreLog.Swallow(ex, "附加菜单：装前台监视钩子");
        }

        var timer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(250),
        };
        timer.Tick += (_, _) => PingUi();
        _lastAck = Environment.TickCount64;   // 头一拍不算"没响应"
        timer.Start();

        try { Dispatcher.Run(); }
        catch (Exception ex) { InputPlus.Core.CoreLog.Swallow(ex, "附加菜单：监视线程退出"); }
    }

    private static void OnWinEvent(IntPtr hook, uint evt, IntPtr hwnd,
        int idObject, int idChild, uint thread, uint time)
    {
        if (evt != EVENT_SYSTEM_FOREGROUND) return;
        try { _onForeground?.Invoke(hwnd); }
        catch (Exception ex) { InputPlus.Core.CoreLog.Swallow(ex, "附加菜单：前台监视回调"); }
    }

    /// <summary>
    /// 往界面线程投一个 ping，看它多久没回。
    ///
    /// 只用 BeginInvoke：界面线程卡在某个同步调用里时，BeginInvoke 立刻返回（排队），
    /// 不会把监视线程一起拖死 —— 这正是 Invoke 不能用的原因。
    /// </summary>
    private static void PingUi()
    {
        Application? app = Application.Current;
        if (app == null) return;

        Interlocked.Exchange(ref _pingAt, Environment.TickCount64);
        try
        {
            app.Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
            {
                Interlocked.Exchange(ref _lastAck, Environment.TickCount64);
                if (Interlocked.Exchange(ref _stuck, 0) == 1)
                {
                    MenuSession.UiStuck = false;
                    InputPlus.Core.CoreLog.Warn("[附加菜单] 界面线程恢复响应 → 解除鼠标放行");
                }
            }));
        }
        catch { return; }

        long ack = Interlocked.Read(ref _lastAck);
        if (Environment.TickCount64 - ack <= UiStuckMs) return;

        if (Interlocked.Exchange(ref _stuck, 1) == 1) return;
        MenuSession.UiStuck = true;
        InputPlus.Core.CoreLog.Warn(
            $"[附加菜单] 界面线程 {UiStuckMs}ms 没响应 → 钩子停止接管鼠标（fail-open），窗口等界面线程回来再收");
    }

    /// <summary>退出时卸钩子（进程结束其实也不需要，留着给自检用）。</summary>
    internal static void Shutdown()
    {
        lock (Gate)
        {
            if (!_running) return;
            _running = false;
            try { if (_hook != IntPtr.Zero) UnhookWinEvent(_hook); } catch { }
            _hook = IntPtr.Zero;
            try { _dispatcher?.BeginInvokeShutdown(DispatcherPriority.Send); } catch { }
        }
    }
}
