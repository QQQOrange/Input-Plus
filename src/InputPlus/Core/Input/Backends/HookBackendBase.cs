using System;
using System.Runtime.InteropServices;
using System.Threading;
using static InputPlus.Core.Interop.NativeMethods;

namespace InputPlus.Core.Input;

/// <summary>
/// 三条 backend 共用的那一层：**自己那份**生命周期字段 + 消息泵 + C# 侧就地重装。
///
/// 字段全是 `protected` **实例**字段（<c>Hook</c> / <c>Tid</c> / <c>Running</c> / <c>Carrier</c>），
/// 不是 static 也不在 <see cref="KeyboardHook"/> 上 —— 这正是这次拆分的全部意义：
/// 上一代线程收尾时清的是**它自己那个 backend 对象**的 `Running`，
/// 碰不到新一代的任何一个字段（拆分前它们是同一个 `_running`）。
/// </summary>
internal abstract class HookBackendBase : IHookBackend
{
    protected readonly IHookBackendHost Host;

    /// <summary>这条 backend 自己的载体代次（见 <see cref="HookRunGeneration"/>）。</summary>
    protected readonly HookRunGeneration Gen = new();

    /// <summary>`Start(mouseOnly: true)` 起的实例（手势 / 平滑滚动那条）：只装鼠标钩子。</summary>
    protected readonly bool MouseOnly;

    /// <summary>
    /// `Start(mouseOnly: false, keyboardOnly: true)` 起的实例（按住拖拽的触发键那条）：
    /// 只装键盘钩子，**不装鼠标钩子**。
    ///
    /// 为什么需要它：手势共用那条是 mouse-only 的（没有键盘句柄，`KeyEvent` 永不触发），
    /// 而按住拖拽的触发键必须从一条真的会回调的键盘钩子上听，并且吞键靠的是回调返回值
    /// （原生 iphook 忽略 C# 的 KeyEvent 返回值，装进原生表又分不清设备范围）。
    /// 单独起一条只装键盘的托管钩子，既不动手势的鼠标链，也不依赖引擎钩子归谁。
    /// </summary>
    protected readonly bool KeyboardOnly;

    /// <summary>键盘钩子句柄（原生模式恒 <see cref="IntPtr.Zero"/>，键盘在 iphook 里）。</summary>
    protected IntPtr Hook;

    /// <summary>装钩子的那条线程的 tid；0 = 没有。</summary>
    protected uint Tid;

    /// <summary>
    /// "这一代该装的两个钩子**都试过一遍了**（成没成都算）"。
    ///
    /// 为什么不能拿 `Hook != IntPtr.Zero` 当"装好了"用：键盘句柄先写、鼠标钩子后装，
    /// 中间还夹着一条 `CoreLog.Info`（落盘，可能几毫秒）。`Install()` 的等待循环
    /// 一看到键盘句柄非零就返回，此时鼠标钩子**可能还没装** —— 调用方立刻查
    /// `MouseHookInstalled` 会得到 false。旧实现在同两行之间也是这个顺序，
    /// 只是那个窗口一直没被踩中。
    ///
    /// 影响是真的：主实例 `Start()` 之后手势 / 平滑滚动有几十毫秒收不到鼠标事件。
    /// </summary>
    private volatile bool _settled;

    /// <summary>两个钩子的安装尝试都结束了（不论成功失败）。见 <see cref="_settled"/>。</summary>
    public bool Settled => _settled;

    /// <summary>由线程体在"两个钩子都装过"那一刻置位。必须放在两条失败日志**之后**。</summary>
    protected void MarkSettled()
    {
        _settled = true;
    }

    /// <summary>新一代起来之前清掉上一代留下的"装完了"信号。</summary>
    protected void ResetSettled()
    {
        _settled = false;
    }

    /// <summary>"意愿"标志（等价于拆分前的 `_running`）。</summary>
    protected volatile bool Running;

    private Thread? _carrier;

    protected HookBackendBase(IHookBackendHost host, bool mouseOnly, bool keyboardOnly = false)
    {
        Host = host;
        MouseOnly = mouseOnly;
        KeyboardOnly = keyboardOnly && !mouseOnly;
    }

    public abstract string Name { get; }
    public abstract bool Install();
    public abstract void Uninstall();

    /// <summary>"意愿"标志：`Start` 已经生效、`Stop` 还没叫停。</summary>
    public bool IsStarted => Running;

    public virtual bool IsAlive => IsStarted && HandleInstalled;

    public virtual bool HandleInstalled => Hook != IntPtr.Zero;

    public virtual IntPtr HookHandle => Hook;

    /// <summary>载体线程的 tid。base 给的是"装键盘钩子那条线程"，原生那条会覆盖。</summary>
    public virtual uint ThreadId => Volatile.Read(ref Tid);

    public virtual Thread? CarrierThread => _carrier;

    /// <summary>
    /// 载体线程（写入口）。用私有字段 + 属性而不是直接叫 `Thread`：
    /// 后者会把 `Thread` 类型名遮住，函数体里 `new Thread(...)` 就编不过了。
    /// </summary>
    protected Thread? Carrier
    {
        get => _carrier;
        set => _carrier = value;
    }

    /// <summary>把重装请求投给装钩子的那条线程（0 = 投不进去）。</summary>
    public virtual bool PostRearm()
    {
        uint tid = ThreadId;
        if (tid == 0) return false;
        return PostThreadMessage(tid, HookBackendInterop.WM_APP_REARM, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>
    /// 就地重装 C# 侧的两个钩子：**先装新的、再卸旧的**。
    ///
    /// 为什么不能 `Stop()` + `Start()`：那中间有 80ms 全放行窗口，若恰好落在切层瞬间，
    /// 就会表现为"层已经切好，Tab 还是漏出去了"。原子替换没有这个缺口。
    ///
    /// 托管线程与界面线程共用这一份（两者都是"钩子装在 C# 能泵消息的一条线程上"，
    /// 差别只在谁提供消息循环）；原生那条覆盖成"只重装鼠标 + 让 iphook 自己重装键盘"。
    /// </summary>
    public virtual void Rearm()
    {
        var fresh = MouseOnly
            ? IntPtr.Zero
            : SetWindowsHookEx(WH_KEYBOARD_LL, Host.KeyboardProc, GetModuleHandle(null), 0);

        if (!MouseOnly)
        {
            if (fresh != IntPtr.Zero)
            {
                var old = Hook;
                Hook = fresh;
                if (old != IntPtr.Zero) UnhookWindowsHookEx(old);

                /* 旧钩子已经不在链上了，此刻让上层把按键状态表清一遍
                 * （见 KeyboardHook.Rearmed 的注释：新钩子不能带着旧状态进场：
                 * 旧钩子被摘之前按下、没来得及抬起的键，在新钩子里会变成永久的
                 * "幽灵按住"）。异常要吞掉：这里在钩子线程里，抛出去会把整条钩子链带崩。 */
                Host.RaiseRearmed();
            }
            else
            {
                Host.MarkHookError("键盘钩子重装失败", Marshal.GetLastWin32Error());
            }
        }
        /* （MouseOnly 的实例本来就没有键盘句柄，重装只走下面这段鼠标路径。） */

        /* 只装键盘的实例本来就没有鼠标句柄：重装不能顺手装回一条鼠标钩子，
         * 否则又回到"多一条 WH_MOUSE_LL"的老路上。 */
        if (KeyboardOnly) return;

        /* 实验开关 CLP_NO_MOUSE_HOOK=1 时 Start 不装鼠标钩子；看门狗也必须认这个开关，
         * 否则 5 秒后的第一次重装就把它装回去了，排查"键盘钩子被摘"的实验结论被悄悄推翻。 */
        if (Host.MouseHookSuppressed) return;

        if (Host.ReinstallMouseHook() == IntPtr.Zero)
        {
            Host.MarkHookError("鼠标钩子重装失败", Marshal.GetLastWin32Error());
        }
    }

    /// <summary>
    /// 消息泵：直到"意愿"归零 / 这一代被换掉 / 收到 WM_QUIT。
    ///
    /// `IsStarted` 要留着：`Stop()` 的 WM_QUIT 有可能没投到（线程还没建消息队列），
    /// 那种情况下唯一能退出的路就是这条布尔。代次判据解决的是**另一件事** ——
    /// 旧线程不许改写新一代的状态。
    ///
    /// 看门狗的重装请求必须在本线程处理：`SetWindowsHookEx` 装出来的钩子绑定的是
    /// "调用它的线程"，换线程装会得到一个没有消息循环的钩子，等于装了个不会回调的空壳。
    /// </summary>
    protected void PumpMessages(int myGen)
    {
        PumpMessages(Gen, myGen);
    }

    /// <summary>
    /// 同上，但显式指定代次账本。
    ///
    /// ★ 为什么需要这个重载：`NativeBackend` 的鼠标钩子线程和它的"载体代次"是**两条命**
    /// （原生模式下键盘在 iphook 里，那条 C# 泵也不归 `Gen` 管），它用的是自己的
    /// `_mouseGen`。以前这里硬读 `Gen` —— 而原生模式从不调 `Gen.Next()`，
    /// `Gen.Current` 恒为 0，于是 `Gen.IsCurrent(1)` 永远是 false：
    /// **鼠标钩子装上了，泵循环第一圈就退出，线程收尾又把它卸掉**。
    /// 表现在自检里就是「鼠标钩子安装成功」一条 FAIL，在真机上则是手势 / 按住拖拽 /
    /// 平滑滚动全哑 —— 而且 `IsRunning` / `HookInstalled` 一度还都报绿。
    ///
    /// 判据必须以"这条线程属于哪本账"为准，不能以"哪本账先被测到"为准。
    /// </summary>
    protected void PumpMessages(HookRunGeneration gen, int myGen)
    {
        while (Running && gen.IsCurrent(myGen)
               && HookBackendInterop.GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            if (msg.message == HookBackendInterop.WM_APP_REARM) { Rearm(); continue; }
            if (msg.message == HookBackendInterop.WM_APP_PING) { Host.AckPing(); continue; }

            HookBackendInterop.TranslateMessage(ref msg);
            HookBackendInterop.DispatchMessage(ref msg);
        }
    }

    /// <summary>
    /// 消息泵停下来之后，这次退出**是谁要求的**。
    ///
    /// 为什么把判据单独抽出来：`PumpMessages` 只有三个退出条件
    /// （意愿归零 / 代次被换掉 / GetMessage 报错），而线程收尾那段改造前把三种
    /// 一律记成 `[ERROR] … 从此不再收到任何按键` —— 于是**每次正常退出程序**
    /// 都在日志里留一条"键盘再也不工作了"的假故障（2026-12-13/14 实测 5 条，
    /// 全部对得上部署重启的时间点）。日志里最刺眼的那条如果是假的，真出事时就没人看它。
    ///
    /// 抽成纯函数是为了能被自检钉住：线程体里那段 if 分支没法在自检里跑起来
    /// （要真起一条窗口线程），判据本身却可以逐格验。
    /// </summary>
    /// <param name="running">线程收尾那一刻的意愿标志：false = `Stop`/`Uninstall` 要求的。</param>
    /// <param name="genCurrent">这一代是否还是当前代：false = 新一代已接替。</param>
    internal static HookExitKind ClassifyHookExit(bool running, bool genCurrent)
    {
        if (!running) return HookExitKind.Requested;
        return genCurrent ? HookExitKind.Crashed : HookExitKind.Superseded;
    }
}

/// <summary>钩子线程退出原因（见 <see cref="HookBackendBase.ClassifyHookExit"/>）。</summary>
internal enum HookExitKind
{
    /// <summary>`Stop`/`Uninstall` 主动退出：正常，不是故障。</summary>
    Requested,

    /// <summary>新一代已经接上，旧线程让位：键盘不断，也不是故障。</summary>
    Superseded,

    /// <summary>没人要求、代次也没换 —— 泵真死了，从此收不到按键。</summary>
    Crashed,
}
