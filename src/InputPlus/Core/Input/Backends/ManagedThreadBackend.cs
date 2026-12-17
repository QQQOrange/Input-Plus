using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using static InputPlus.Core.Interop.NativeMethods;

namespace InputPlus.Core.Input;

/// <summary>
/// 拓扑②：托管专用线程 —— 自己 `SetWindowsHookEx(WH_KEYBOARD_LL)`，自己在同一条线程上
/// 装鼠标钩子，自己泵消息。
///
/// 为什么必须是**专用线程**而不是界面线程：低级钩子的事件只投递给装它的那条线程的
/// 消息队列，那条线程必须一直泵消息；界面线程忙起来（布局、GC、建索引）就不泵了，
/// 系统等 300ms 就把钩子摘掉。摘掉之后句柄仍非零，没有任何 API 能查出来。
///
/// 原生路径（<see cref="NativeBackend"/>）走不通时才会到这里 —— dll 没随程序发布、
/// 或者 `CLP_NATIVE_HOOK=0` 强制排查。这条路**必须永远可用**。
/// </summary>
internal sealed class ManagedThreadBackend : HookBackendBase
{
    public ManagedThreadBackend(IHookBackendHost host, bool mouseOnly, bool keyboardOnly = false)
        : base(host, mouseOnly, keyboardOnly) { }

    public override string Name => "托管专用线程";

    /// <summary>
    /// 只装鼠标的实例（手势 / 平滑滚动那条）没有键盘句柄，它的"可用"判据是鼠标钩子 ——
    /// 与拆分前 `IsRunning` 的三目分支逐字一致。
    /// </summary>
    public override bool IsAlive => IsStarted && (MouseOnly ? Host.MouseHookInstalled : Hook != IntPtr.Zero);

    public override bool Install()
    {
        Running = true;

        /* 新一代起来之前清掉上一代留下的"装完了"信号（见 HookBackendBase.Settled）。 */
        ResetSettled();

        /* 代次号：这条线程是第几代。线程体收尾时只许清**自己这一代**的生命周期
         * （见 HookRunGeneration）。必须先加再起线程 —— 反过来的话旧线程可能
         * 在"新一代已经加过"之前就把意愿标志清掉。 */
        int myGen = Gen.Next();

        var t = new Thread(() => KeyboardThreadBody(myGen))
        {
            IsBackground = true,
            Name = "InputPlus.KeyboardHook",
        };
        Carrier = t;
        t.Start();

        /* 等钩子装好，避免界面已经显示但按键还不生效。
         *
         * ★ 判据是 `Settled` 而不是 `Hook != IntPtr.Zero`。键盘句柄在 81 行先写，
         * 鼠标钩子要到 86 行才装，中间还隔着一条 `CoreLog.Info`（落盘）。只等键盘句柄
         * 的话，`Start()` 返回时鼠标钩子可能还没装 —— 主实例的手势 / 平滑滚动
         * 会在开头几十毫秒收不到鼠标事件。
         *
         * 等 `Settled` 不增加启动延迟：线程体两条失败日志之后立刻置位，
         * **装失败也一样结束等待**（不会白等满 1500ms）。 */
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 1500 && Running && !Settled) Thread.Sleep(10);
        return true;
    }

    private void KeyboardThreadBody(int myGen)
    {
        /* tid 必须与 `Tid` 同类型（uint）：`Interlocked.CompareExchange` 的重载按类型选，
         * 传 int 会挑到 double 那个重载、编不过。 */
        uint myTid = GetCurrentThreadId();
        Tid = myTid;

        /* 钩子线程提到 TIME_CRITICAL：回调只跑几十微秒，却卡在整机输入路径上。
         * 机器一忙（建索引、编译、GC）普通优先级会被排到后面，
         * 用户看到的就是"光标一顿一顿""按键有延迟"。 */
        HookBackendInterop.TryRaisePriority("提升钩子线程优先级");

        /* 句柄必须**先用局部变量接着**。
         *
         * 以前这里是直接写字段、退出时也照字段卸 —— 一旦出现"旧线程还没退、新线程
         * 已经装好"（Stop 的 Join 超时就会这样），旧线程退出时卸掉的是**新线程的句柄**：
         * 新钩子从此不在链上，句柄非零、线程还活着、状态全正常，但一个按键都收不到。
         * 这正好是"钩子时好时坏、重装也救不回来"的成因。
         *
         * 拆分之后这条规矩还多了一层保障：`Hook` 是**这个 backend 对象自己的**字段，
         * 旧线程压根看不到新一代的句柄。 */
        string desktopText = HookBackendInterop.AlignToInputDesktop();
        var myHook = MouseOnly
            ? IntPtr.Zero
            : SetWindowsHookEx(WH_KEYBOARD_LL, Host.KeyboardProc, GetModuleHandle(null), 0);
        Hook = myHook;
        CoreLog.Info($"钩子线程 tid={myTid} 安装结果=0x{myHook.ToInt64():X}；{desktopText}");

        /* 鼠标钩子装在**同一条线程**上（低级钩子事件只投给装它的线程）。
         * 句柄仍归宿主（`_mouseHook`），这里只是"在正确的线程上把它装起来"。
         * 只装键盘的实例（按住拖拽触发键那条）跳过这一步：它只要键盘回调，
         * 多装一条 WH_MOUSE_LL 只会让每次指针移动多绕一圈钩子链。 */
        var myMouseHook = KeyboardOnly ? IntPtr.Zero : Host.InstallMouseHook();

        /* trace 自证：钩子到底装上没有、句柄是多少。
         * 排查"trace 一条按键都没记到"时，这一行是分水岭 ——
         * 没有它就只能猜是"钩子没装"还是"装了收不到"。 */
        KeyboardHook.TraceNote($"hook installed tid={myTid} kb=0x{myHook.ToInt64():X} " +
                               $"mouse=0x{myMouseHook.ToInt64():X} {desktopText}");

        if (!MouseOnly && myHook == IntPtr.Zero)
            Host.MarkHookError("键盘钩子安装失败", Marshal.GetLastWin32Error());
        if (!KeyboardOnly && myMouseHook == IntPtr.Zero && !Host.MouseHookSuppressed)
            Host.MarkHookError("鼠标钩子安装失败", Marshal.GetLastWin32Error());

        /* 两个钩子都试过了 —— 放行 `Install()` 的等待循环。
         * 必须在这两条失败日志**之后**：否则"装完了"会比"装失败了"先到，
         * 日志里的错误码就晚一拍才被人读。 */
        MarkSettled();

        PumpMessages(myGen);

        /* ★ 三种"泵停下来"必须分开记，不能一律记成故障。
         *
         * 改造前这里无条件记一条 `[ERROR] 钩子线程退出（_running=False）：从此不再收到任何按键`，
         * 于是**每次正常退出程序**都会在日志里留下一条"键盘再也不工作了"的假故障
         * （2026-12-13/14 实测：21:03、09:21、12:01、14:09、19:20 五条，全部对得上
         * 部署后重启的时间点）。日志里最刺眼的那条如果是假的，真出事时就没人看它了。
         * 判据见 <see cref="HookBackendBase.ClassifyHookExit"/>（纯函数，自检钉住）。 */
        switch (ClassifyHookExit(Running, Gen.IsCurrent(myGen)))
        {
            case HookExitKind.Requested:
                CoreLog.Info($"钩子线程按要求退出（代次={myGen}/{Gen.Current}）："
                             + "这是 Stop/Uninstall 的结果，键盘随后由新一代接管或随程序一起停");
                break;
            case HookExitKind.Superseded:
                CoreLog.Info($"[钩子] 旧线程（代次 {myGen}/{Gen.Current}）让位退出：新一代已在跑，键盘不受影响");
                break;
            default:
                CoreLog.Error($"钩子线程意外退出（_running={Running} 代次={myGen}/{Gen.Current}）："
                              + "从此不再收到任何按键，看门狗应重装");
                break;
        }

        /* ★ 只清**自己这一代**的生命周期。
         *
         * 线程没了，管理器里的状态本来就必须跟着清（否则看门狗看到
         * "意愿=true" + "tid!=0" 就以为还有救）。区别只在于：清的权力归"当前这一代"。
         * 旧代调用返回 false，**一个字都不写** —— 新一代的意愿标志只会由它自己
         * 的收尾或 `Stop()` 写。 */
        if (!Gen.ClearIfCurrent(myGen, () =>
            {
                Running = false;
                /* 只清**自己**那个 tid：用 CAS 写出来是为了不依赖"同代只有一条线程"这个假设。 */
                Interlocked.CompareExchange(ref Tid, 0u, myTid);
            }))
        {
            CoreLog.Warn($"[钩子] 旧线程（代次 {myGen}）退出，当前已是代次 {Gen.Current}：不动新一代的生命周期");
        }

        /* 只卸**自己装的**那两个句柄；如果字段已经被新线程换掉，不能动它。 */
        if (myHook != IntPtr.Zero) UnhookWindowsHookEx(myHook);
        if (myMouseHook != IntPtr.Zero) Host.UninstallMouseHook(myMouseHook);
        if (Hook == myHook) Hook = IntPtr.Zero;
    }

    public override void Uninstall()
    {
        Running = false;
        if (Tid != 0) PostThreadMessage(Tid, HookBackendInterop.WM_QUIT, IntPtr.Zero, IntPtr.Zero);

        /* Join 必须等到线程真的退出。
         *
         * 只等一次 1.5 秒是不够的：回调正在跑（比如刚被我们自己的自检注入打断）时
         * 线程会晚一点退，这时如果直接 Start()，就会出现"两条钩子线程"，
         * 旧线程退出时把新钩子卸掉 —— 见线程体里的注释。
         * 这里最多等 3 秒，仍未退出就明确记一条，让日志能看出这次重装是"带病重装"。 */
        var t = Carrier;
        if (t != null && t.IsAlive && !t.Join(3000))
            CoreLog.Warn("钩子线程 3 秒内没有退出（回调可能被卡住），本次重装可能不彻底");

        Carrier = null;
        Tid = 0;

        /* 兜底：线程自己没来得及卸的键盘句柄，这里补卸。
         * 鼠标句柄由宿主 `Stop()` 的兜底那一步统一卸（句柄归宿主）。 */
        var h = Hook;
        Hook = IntPtr.Zero;
        if (h != IntPtr.Zero) UnhookWindowsHookEx(h);
    }
}
