using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using InputPlus.Core.Interop;
using static InputPlus.Core.Interop.NativeMethods;

namespace InputPlus.Core.Input;

/// <summary>
/// 全局低级键盘钩子（WH_KEYBOARD_LL）。
/// 只做“判断 + 排队”，任何耗时动作都要通过回调交给动作队列执行，
/// 否则系统会因为钩子超时把钩子静默移除。
/// </summary>
public sealed class KeyboardHook : IDisposable, IHookBackendHost
{
    /* 只装鼠标钩子。
     *
     * 手势服务需要一颗“自己的”鼠标钩子：宿主模式（--hookhost）下键盘/鼠标钩子
     * 在最小进程里，主进程的 Engine.Hook 根本没装 —— 手势订阅它等于订阅空气。 */
    /* ── 按键 trace 的明文出口 ──────────────────────────────────────────────
     *
     * 为什么需要：`--trace` 原本写 `logs\app.log`，而那个文件是 SecureFile.AppendBlock
     * 写的 `CLP2:` 加密块 —— 2026-12-01 排查"某个键失灵"时，一条明文都搜不出来，
     * 唯一的定位手段是黑的。
     *
     * 为什么不在回调里直接写文件：这里跑在**低级钩子线程**上，一次 AppendAllText
     * 就是几百微秒，累积起来会吃掉 300ms 的回调预算。所以回调里只入队，
     * 一个后台 Timer 每秒批量刷一次盘。
     *
     * 为什么要环形上限：用户可能开着 trace 用一整天。到顶就丢最老的，
     * 绝不无界增长 —— 内存涨到把进程拖垮比丢几行 trace 严重得多。 */
    private static readonly ConcurrentQueue<string> TraceRing = new();
    private const int TraceRingCap = 4000;
    private static int _traceRingCount;   // 自己记数：ConcurrentQueue.Count 要遍历段，不该在钩子线程里每键调两次
    private static bool _traceFlushLogged;   // 写盘失败只报一次，别把日志刷爆
    private static readonly object TraceFlushGate = new();
    private static Timer? _traceFlushTimer;

    private bool _mouseOnly;

    /// <summary>
    /// 这条实例只装键盘钩子（按住拖拽触发键专用）。
    ///
    /// 与 <see cref="_mouseOnly"/> 相对：不是"只要鼠标"，而是"只要键盘"。
    /// 只装键盘的实例固定走托管专用线程，不碰进程级原生 iphook（那是引擎的键盘钩子），
    /// 也不装鼠标钩子（鼠标链继续由手势共用那条 mouse-only 实例承担）。
    /// </summary>
    private bool _keyboardOnly;

    /// <summary>是否「只装键盘」实例（诊断/自检用）。</summary>
    public bool KeyboardOnly => _keyboardOnly;

    /// <summary>
    /// 当前**在跑的那一条拓扑**（<see cref="IHookBackend"/>）。null = 没在跑。
    ///
    /// 为什么是"一个对象"而不是四个字段：这个类原先用
    /// `_nativeMode` / `_running` / `_threadId` / `_hook` 四个**共享字段**承载三条互斥拓扑
    /// （原生 iphook / 托管专用线程 / 界面线程）。共享的后果不是难看，而是
    /// **任何一处新写的 `_running = ...` 都可能跨拓扑生效** —— 旧拓扑的收尾线程把新一代的
    /// `_running` 清掉，句柄还在、界面全绿、一个键都收不到。上一轮的代次闸
    /// （<see cref="ShouldClearLifecycle"/>）、泵代次闸是对症的止血；根因是字段共享，
    /// 所以这里把"跑起来的那一份状态"整体搬进 backend 对象：本类**只留**
    /// "选一个 backend + 转发"，鼠标钩子（`_mouseHook` / `_mouseProc`）仍归本类。
    ///
    /// `volatile`：读它的有看门狗线程、探针线程、以及 WPF 界面线程。
    /// </summary>
    private volatile IHookBackend? _backend;

    /// <summary>
    /// 这条（正在退出的）线程还允不允许改生命周期字段。纯函数，自检逐格钉住。
    ///
    /// `myGen == curGen` 才允许：退出的线程只有在**自己仍是当前代**时才有资格
    /// 把生命周期字段清掉。旧代退出不动新一代 —— 新一代的"意愿"标志只会由它自己的
    /// 收尾或 `Stop()` 写。
    ///
    /// 拆分之后这条判据**没删**，而且仍然是唯一一份：每条 backend 的代次账本
    /// （<see cref="HookRunGeneration.ClearIfCurrent"/>）都调它。两层闸各管一件事 ——
    /// 它管"同一条 backend 内两代线程"，backend 实例隔离管"两条拓扑之间"。
    /// </summary>
    internal static bool ShouldClearLifecycle(int myGen, int curGen) => myGen == curGen;

    /// <summary>当前拓扑名（没有 backend 时报"未启动"）。诊断/自检用。</summary>
    internal string BackendName => _backend?.Name ?? "(未启动)";

    private System.Threading.Timer? _watchdog;

    /// <summary>首次巡检延迟：覆盖"装钩失败"这种一开始就不工作的情况。</summary>
    private const int WatchdogFirstDelayMs = 5_000;

    /// <summary>
    /// 巡检周期。重装只有几微秒，但没必要太频繁。
    ///
    /// 2026-12-02 从 180 秒收到 30 秒：现场两次"钩子被静默摘掉"（17:24:30 / 18:57:18）
    /// 都发生在两次巡检之间，用户先撞上"10 秒没收到按键"的兜底提示才被重装救回来。
    /// 30 秒一次的原位重装（卸+装，微秒级）能把"钩子不在链上"的窗口压到 30 秒以内，
    /// 用户基本不会察觉。
    /// </summary>
    private const int WatchdogIntervalMs = 30_000;

    /// <summary>
    /// 按键事件回调：vk、是否按下、是否注入事件；返回 true 表示吞掉这个按键
    /// （不再传给前台程序）。回调必须极快，不能阻塞。
    /// </summary>
    /// <summary>
    /// 键盘事件回调：(vk, down, injectionLevel, nativeFlags) → 是否吞掉。
    ///
    /// 第三个参数 2026-12-01 从 <c>bool injectedByUs</c> 升成 <c>int injectionLevel</c>
    /// （注入深度）：
    ///   · &lt; 0  → 不是本程序发的，正常判定
    ///   · 0..254 → 本程序的普通动作注入
    ///   · <see cref="InputSender.LevelSelfTest"/> → 自检探针，只放行、不进判定
    ///
    /// 第四个参数 <c>nativeFlags</c> 是 2026-12-04（BUG-04）新加的**事实通道**：
    /// 原生层在钩子回调里就已经按表决定了这颗键吞不吞，并把结果写进事件的 bit31
    /// （iphook 的 <c>FLAG_SWALLOWED = 0x8000_0000</c>）。以前这个信息只进了 trace
    /// （<see cref="EnqueueTrace"/>），判定侧拿不到 —— 于是"预装吞空格的补发判据"
    /// 只能靠 C# 侧的 <c>_snippetSpaceArmed</c> 去**猜**「原生刚才有没有吞这一颗」。
    /// 两者之间隔着环形队列与泵滞后，任何一次 disarm 都会让推断失效 → 空格永久丢失。
    /// 托管钩子那条路（<see cref="HookCallback"/>）没有原生表，一律传 0。
    /// </summary>
    public event Func<int, bool, int, uint, bool>? KeyEvent;

    /// <summary>
    /// 钩子重装之后触发（在钩子线程上）。
    ///
    /// 重装时最怕的不是"漏几个键"，
    /// 而是**新钩子带着旧的状态表进场** —— 旧钩子被摘之前按下、没来得及抬起的键，
    /// 在新钩子里会变成永久的"幽灵按住"。
    ///
    /// "先卸再装"可以在装之前清状态表；
    /// InputPlus 是**先装新的、再卸旧的**（为了没有 80ms 全放行空窗，那个空窗会让 Tab 漏给前台）。
    /// 顺序反过来了，复位的正确时机也跟着反：**卸掉旧钩子之后**。
    /// 那一刻旧事件不会再进来、新钩子还没收到东西，窗口才是闭合的。
    /// </summary>
    public event Action? Rearmed;

    /// <summary>
    /// 回调抛异常时的兜底：由引擎判断这个键是否仍要吞掉（fail-closed）。
    ///
    /// 默认行为是"异常即放行"（fail-open）—— 对普通按键无害，但对触发键
    /// 与层内按键是灾难：层明明已经生效，Tab 却连每一次自动重复都被漏给
    /// 前台，用户看到的就是"切完层焦点还在跳"。
    /// 这里把决定权交回引擎，由它按"当前是否处于层语义"给答案。
    /// </summary>
    public Func<int, bool>? SwallowOnError { get; set; }

    /// <summary>鼠标滚轮回调：滚动格数（上正下负）、是否按住 Caps。</summary>
    public event Action<int, bool, bool>? WheelEvent;

    /// <summary>
    /// 鼠标按键回调：屏幕物理坐标 x、y 和鼠标消息（WM_LBUTTONDOWN 等）。
    /// 只在本程序自己没注入时才触发。回调运行在钩子线程，必须极快。
    ///
    /// 用途：Qbar 面板打开期间判断"点没点到面板外面" —— 任务栏这类
    /// 不会换前台的地方不会产生 Deactivated，只能靠全局钩子兜底。
    /// </summary>
    public event Action<int, int, int>? MouseDownEvent;

    /// <summary>
    /// 鼠标按键的"按下/抬起"，与键盘的 <see cref="KeyEvent"/> 完全同构：
    /// 参数 (vk, down, injected) → 返回 true 表示吞掉这次事件。
    ///
    /// vk 用 0x01~0x06（VK_LBUTTON / RBUTTON / MBUTTON / XBUTTON1 / XBUTTON2），
    /// 与 <see cref="KeyName"/> 里的 mouseLeft… 一一对应 —— 这样改键、层绑定、
    /// 触发键都能复用同一套按键名，不必再维护第二套标识。
    ///
    /// 只在 nCode 有效时触发；注入事件也会送进来（injected = true），
    /// 由引擎统一放行，保证"自己注入的键不会被自己再改一次"。
    /// </summary>
    public event Func<int, bool, bool, bool>? MouseButtonEvent;

    /// <summary>
    /// 手势的**前置**鼠标按键回调：(vk, down, injected) → 是否吞掉。
    ///
    /// 必须先于 <see cref="MouseButtonEvent"/> 触发：用户把侧键配成手势起点时，
    /// 这颗键就不该再走"改键 / 层内动作"那套逻辑，否则同一次按下会既开始画手势
    /// 又执行一遍绑定。返回 true 时后面的回调一概不跑，事件直接吞掉。
    ///
    /// 注入事件也会送进来（injected = true），由手势服务自己决定放行 ——
    /// 这样"识别失败时补发的单击"不会被当成用户又按了一次。
    /// </summary>
    public Func<int, bool, bool, bool>? GestureButtonEvent;

    /// <summary>
    /// 手势的前置滚轮回调：(方向, injected, 是否水平) → 是否吞掉。
    /// 方向：垂直 +1 上滚 / -1 下滚；水平 +1 右拨 / -1 左拨。
    /// 与 <see cref="WheelEvent"/> 的区别同按键：手势优先，没接手才轮到改键/滚动逻辑。
    /// </summary>
    public Func<int, bool, bool, bool>? GestureWheelEvent;

    /// <summary>
    /// 旁观用的按键通知：(vk, down, injected)。**没人看返回值**，纯通知 ——
    /// 不会改变这个键是吞还是放行。
    ///
    /// 用途只有一处：多步手势里的「按一组键」那一步要记账（v1.5.0）。
    /// 为什么不用 <see cref="KeyEvent"/>：那条链路是改键引擎的，返回 true 就会吞键；
    /// 多步手势只是"看着你按了什么"，不该改变按键本身的行为。
    /// 自己注入的键也会报进来（injected = true），由调用方忽略。
    /// </summary>
    public Action<int, bool, bool>? KeySeen;

    /// <summary>
    /// 原始鼠标移动：(屏幕 X, 屏幕 Y)。
    ///
    /// 为什么要有：手势的轨迹采样原先只靠一个 8ms 的 DispatcherTimer，实测在整盘扫索引
    /// 期间它被饿到"一笔只采到 2 个点"，而 DrawnStroke 要求 ≥3 点 —— 表现就是
    /// "鼠标手势全失效（偏差 1.000）"。钩子本身是消息驱动的，每来一条移动就记一点，
    /// 不依赖任何定时器。只在鼠标钩子装上时有效。
    /// </summary>
    public Action<int, int>? MouseMoveEvent;

    /// <summary>
    /// 平滑滚动的前置滚轮回调：(原始 delta, injected, 是否水平) → 是否吞掉。
    ///
    /// 位置在手势之后、<see cref="WheelEvent"/> / 改键之前：手势优先，其次是
    /// "这个滚轮是不是用户的显式绑定"（由滚动服务自己去问引擎），最后才轮到
    /// 平滑滚动。返回 true 时原始事件被吞掉，改由滚动服务分帧注入小 delta。
    ///
    /// 与 <see cref="GestureWheelEvent"/> 的另一个差别：这里给的是**原始 delta**。
    /// 一格是 120，触摸板会发 15/30 这种细碎值 —— 平滑滚动要靠它区分
    /// "这是一格鼠标滚轮"还是"这是触摸板的连续滑动"。
    /// </summary>
    public Func<int, bool, bool, bool>? ScrollWheelEvent;

    /// <summary>
    /// 优先订阅的鼠标键回调：(vk, down, injected, x, y) → 是否吞掉。
    ///
    /// 为什么不挂到 <see cref="MouseButtonEvent"/> 上：那是多播委托，返回值只取**最后一个**
    /// 订阅者的 —— 两个消费者挂上去，前一个的"吞"会被后一个的"不吞"冲掉。这里单独一张
    /// 按 priority 升序的表（小的先问），任一返回 true 就吞掉，后面的手势/改键不再看到它。
    /// 目前只有「按住拖拽」用（priority = 10）。
    /// </summary>
    private readonly List<(int Priority, Func<int, bool, bool, int, int, bool> Handler)> _priorityMouse = new();

    /// <summary>优先订阅的滚轮回调：(原始 delta, injected, 是否水平) → 是否吞掉。同上，只有按住拖拽在用。</summary>
    private readonly List<(int Priority, Func<int, bool, bool, bool> Handler)> _priorityWheel = new();

    private readonly object _priorityGate = new();

    internal void AddPriorityMouseHook(int priority, Func<int, bool, bool, int, int, bool> handler)
    {
        lock (_priorityGate)
        {
            _priorityMouse.Add((priority, handler));
            _priorityMouse.Sort((a, b) => a.Priority.CompareTo(b.Priority));
        }
    }

    internal void RemovePriorityMouseHook(Func<int, bool, bool, int, int, bool> handler)
    {
        lock (_priorityGate) _priorityMouse.RemoveAll(e => e.Handler == handler);
    }

    internal void AddPriorityWheelHook(int priority, Func<int, bool, bool, bool> handler)
    {
        lock (_priorityGate)
        {
            _priorityWheel.Add((priority, handler));
            _priorityWheel.Sort((a, b) => a.Priority.CompareTo(b.Priority));
        }
    }

    internal void RemovePriorityWheelHook(Func<int, bool, bool, bool> handler)
    {
        lock (_priorityGate) _priorityWheel.RemoveAll(e => e.Handler == handler);
    }

    private bool RaisePriorityMouse(int vk, bool down, bool injected, int x, int y)
    {
        (int Priority, Func<int, bool, bool, int, int, bool> Handler)[] snapshot;
        lock (_priorityGate)
        {
            if (_priorityMouse.Count == 0) return false;
            snapshot = _priorityMouse.ToArray();
        }
        foreach ((int _, Func<int, bool, bool, int, int, bool> handler) in snapshot)
        {
            try
            {
                if (handler(vk, down, injected, x, y)) return true;
            }
            catch (Exception ex)
            {
                CoreLog.Error("优先鼠标回调异常", ex);
            }
        }
        return false;
    }

    private bool RaisePriorityWheel(int delta, bool injected, bool horizontal)
    {
        (int Priority, Func<int, bool, bool, bool> Handler)[] snapshot;
        lock (_priorityGate)
        {
            if (_priorityWheel.Count == 0) return false;
            snapshot = _priorityWheel.ToArray();
        }
        foreach ((int _, Func<int, bool, bool, bool> handler) in snapshot)
        {
            try
            {
                if (handler(delta, injected, horizontal)) return true;
            }
            catch (Exception ex)
            {
                CoreLog.Error("优先滚轮回调异常", ex);
            }
        }
        return false;
    }

    /// <summary>
    /// 把 <see cref="KeyEvent"/> 的多播委托**逐个**调用，任一返回 true 即视为吞掉。
    ///
    /// 不能直接 <c>?.Invoke</c>：多播只返回**最后一个**订阅者的结果 —— 按住拖拽
    /// （吞触发键）排在改键引擎前面时，它的"吞"会被后面那位返回的 false 冲掉。
    /// </summary>
    private bool RaiseKeyEvent(int vk, bool down, int injectionLevel, uint nativeFlags)
    {
        Func<int, bool, int, uint, bool>? handler = KeyEvent;
        if (handler is null) return false;
        bool swallowed = false;
        Delegate[] list = handler.GetInvocationList();
        for (int i = 0; i < list.Length; i++)
        {
            if (list[i] is Func<int, bool, int, uint, bool> callback && callback(vk, down, injectionLevel, nativeFlags))
            {
                swallowed = true;
            }
        }
        return swallowed;
    }

    /// <summary>
    /// 自检专用：按真实钩子回调的**同一广播入口**（<see cref="RaiseKeyEvent"/>）发一颗
    /// 物理按键事件，不装任何系统钩子、不经系统输入。
    ///
    /// 用途：钉住"按住拖拽的触发键必须从会发 KeyEvent 的键盘钩子进来"这条接线 ——
    /// 不启动钩子线程也能走完订阅者链与吞键返回值，避免自检去动全机钩子链。
    /// </summary>
    internal bool RaiseKeyEventForTest(int vk, bool down)
        => RaiseKeyEvent(vk, down, injectionLevel: -1, nativeFlags: 0);

    private HookProc? _mouseProc;
    private IntPtr _mouseHook = IntPtr.Zero;

    /// <summary>
    /// 键盘低级钩子回调的委托实例。
    ///
    /// **必须由本类持有引用**：`SetWindowsHookEx` 只存函数指针，不负责让托管委托活着；
    /// 委托一旦被 GC 回收，回调就变成野指针 —— 表现是"钩子时灵时不灵，重装也没用"。
    /// 三条 backend 都通过 <see cref="IHookBackendHost.KeyboardProc"/> 拿它。
    /// </summary>
    private readonly HookProc _proc;

    /// <summary>
    /// 钩子是否真正可用。
    /// 不能只看"意愿"标志 —— 钩子句柄为 0 时说明安装失败或被系统摘掉，
    /// 此时意愿仍是 true，自愈监控会一直以为一切正常。
    ///
    /// 语义一个字都没改：答案由 backend 的 <see cref="IHookBackend.IsAlive"/> 给
    /// （原生那条 = 意愿 + `NativeHook.IsActive`；C# 那两条 = 意愿 + 句柄）。
    /// </summary>
    public bool IsRunning => _backend is { IsAlive: true };

    /// <summary>钩子最近一次异常/失效的时间，用于自愈监控。</summary>
    public DateTime LastErrorTime { get; private set; } = DateTime.MinValue;

    /// <summary>已安装的钩子句柄（供自检使用）。</summary>
    /// <remarks>
    /// 原生模式问的是 <see cref="NativeHook.IsActive"/>、C# 模式问的是键盘句柄 ——
    /// 这个二选一与拆分前逐字一致（`_nativeMode ? NativeHook.IsActive : _hook != 0`），
    /// 只是那个答案现在由 backend 自己给（<see cref="IHookBackend.HandleInstalled"/>），
    /// 于是这里不再需要"先判断是哪条拓扑"的第二份知识。
    /// </remarks>
    public bool HookInstalled => _backend?.HandleInstalled ?? false;

    /// <summary>键盘钩子当前是否由 iphook.dll 接管。上层据此决定要不要预下发吞键表。</summary>
    public bool NativeMode => _backend is NativeBackend;
    public bool MouseHookInstalled => _mouseHook != IntPtr.Zero;

    /// <summary>
    /// 诊断开关 <c>CLP_NO_MOUSE_HOOK=1</c> 时，这一条钩子仍然要装（v1.7.51）。
    ///
    /// 那个变量本来是"把引擎的鼠标钩子关掉、看还能不能活"的排查开关。可附加菜单的
    /// **会话级观察员钩子**恰恰是用来验证"引擎钩子没了，点外面还能不能收"——
    /// 它要是也被同一个开关关掉，这一行验收就永远是假绿。所以只有它把这个属性打开。
    /// </summary>
    public bool IgnoreNoMouseHookSwitch { get; set; }

    private bool MouseHookDisabledByEnv =>
        !IgnoreNoMouseHookSwitch && Environment.GetEnvironmentVariable("CLP_NO_MOUSE_HOOK") == "1";

    /// <summary>诊断开关：把收到的每个按键写进日志（排查“按键没反应”时打开）。</summary>
    /// <summary>
    /// 记录每个按键（`--trace`）。打开后按键事件同时进内存环形缓冲，
    /// 由后台每秒刷进 `logs\keys-trace.log`（明文，不是 app.log 那种加密块）。
    /// </summary>
    private bool _traceKeys;
    public bool TraceKeys
    {
        get => _traceKeys;
        set
        {
            if (_traceKeys == value) return;
            _traceKeys = value;
            if (value)
            {
                StartTraceFlush();
                /* 立刻记下"开启那一刻钩子在不在" —— 排查"trace 一条都没记到"时，
                 * 第一个要分清的就是"钩子没装"还是"装了但收不到"。
                 * `kbHandle` 现在报 HookInstalled（原生模式下即 `NativeHook.IsActive`）：
                 * 拆分前这里读的是 C# 字段 `_hook`，在原生模式下恒为 0、永远打 NULL，
                 * 于是这一行在最常见的拓扑上等于没写。 */
                EnqueueTraceRaw($"trace on: kbHandle={(HookInstalled ? "set" : "NULL")} " +
                                $"mouseHandle={(_mouseHook != IntPtr.Zero ? "set" : "NULL")} " +
                                $"tid={_backend?.ThreadId ?? 0} backend={BackendName}");
            }
        }
    }

    private static void StartTraceFlush()
    {
        lock (TraceFlushGate)
        {
            if (_traceFlushTimer != null) return;

            /* 塞一行"我启动了"当哨兵：trace 文件里如果连这行都没有，
             * 说明根本没走到这里，别去怀疑写盘路径。 */
            TraceRing.Enqueue(DateTime.Now.ToString("HH:mm:ss.fff") + "  ---- trace started ----");
            Interlocked.Increment(ref _traceRingCount);
            _traceFlushTimer = new Timer(_ => FlushTrace(), null, 200, 1000);
        }
    }

    /// <summary>把一个按键事件放进环形缓冲（钩子线程调用：**只入队，不做任何 IO**）。</summary>
    private static void EnqueueTrace(int vk, bool down, int injectLevel, uint flags)
    {
        /* bit31 是原生层加的"这条被我们吞了"标记（见 iphook 的 FLAG_SWALLOWED）。
         * 不认这一位的话，trace 里只能看到"收到了这个键"，看不到"它没到前台" ——
         * 而"按了没反应"要区分的正是这两种。 */
        bool swallowedByUs = (flags & 0x8000_0000u) != 0;
        uint shown = flags & 0x7FFF_FFFFu;
        string line = string.Format(
            "{0:HH:mm:ss.fff} vk=0x{1:X2} {2} lvl={3,3} flags=0x{4:X}{5}  {6}",
            DateTime.Now, vk, down ? "down" : "up  ", injectLevel, shown,
            swallowedByUs ? "  [吞]" : "", ForegroundTag());
        EnqueueRaw(line);
    }

    /* ── trace 里的"这一下按给了谁" ──
     *
     * 每条记录都带目标窗口。没有这一列的时候，
     * 用户说"组合键在这个程序里没反应"，我们只能问"那你当时在哪个程序"。
     *
     * 只在 trace 打开时才会被调用（调用点在 `if (_traceKeys)` 里面），
     * 而且 500ms 内的同一个窗口直接复用上次结果 —— 不给钩子线程添负担。 */
    private static string _fgTag = "";
    private static IntPtr _fgHwnd;
    private static long _fgAt;
    private static readonly object FgGate = new();

    private static string ForegroundTag()
    {
        try
        {
            long now = Environment.TickCount64;
            IntPtr h = GetForegroundWindow();
            lock (FgGate)
            {
                if (h == _fgHwnd && now - _fgAt < 500) return _fgTag;
                _fgHwnd = h;
                _fgAt = now;
                _fgTag = DescribeWindow(h);
                return _fgTag;
            }
        }
        catch { return "win=?"; }
    }

    private static string DescribeWindow(IntPtr h)
    {
        if (h == IntPtr.Zero) return "win=(无)";
        var sb = new StringBuilder(96);
        string cls = GetClassName(h, sb, sb.Capacity) > 0 ? sb.ToString() : "?";
        var tb = new StringBuilder(96);
        string title = GetWindowText(h, tb, tb.Capacity) > 0 ? tb.ToString() : "";
        title = title.Replace('\r', ' ').Replace('\n', ' ');
        if (title.Length > 32) title = title[..32] + "…";
        return $"win={cls}[{title}]";
    }

    /// <summary>往 trace 里塞一行任意文本（装钩子/重装这类"自证"信息走这里）。</summary>
    private static void EnqueueTraceRaw(string text)
        => EnqueueRaw(DateTime.Now.ToString("HH:mm:ss.fff") + "  " + text);

    /// <summary>
    /// 给别的组件用的 trace 出口（吞键表下发、原生状态这类）。
    /// trace 没开时是空操作。
    /// </summary>
    public static void TraceNote(string text)
    {
        if (_traceFlushTimer == null)
        {
            return;
        }
        EnqueueTraceRaw(text);
    }

    private static void EnqueueRaw(string line)
    {
        /* 自己记数，不用 ConcurrentQueue.Count（那个要遍历段）。
         * 到顶就丢最老的一条，绝不无界增长。 */
        if (Interlocked.Increment(ref _traceRingCount) > TraceRingCap
            && TraceRing.TryDequeue(out _))
        {
            Interlocked.Decrement(ref _traceRingCount);
        }
        TraceRing.Enqueue(line);
    }

    /// <summary>后台批量刷盘。一次最多 512 行，避免长时间占用线程。</summary>
    private static void FlushTrace()
    {
        if (TraceRing.IsEmpty) return;

        var sb = new StringBuilder();
        int n = 0;
        while (n < 512 && TraceRing.TryDequeue(out string? line))
        {
            Interlocked.Decrement(ref _traceRingCount);
            sb.Append(line).Append('\n');
            n++;
        }
        if (n == 0) return;

        try
        {
            string dir = Path.Combine(InputPlus.Core.AppPaths.DataDir, "logs");
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "keys-trace.log");

            /* 单文件封顶 2 MB，超了就滚成 .1 —— trace 是拿来复盘最近一次问题的，
             * 不是拿来归档的，无限增长最后会把磁盘和启动扫描都拖坏。 */
            var fi = new FileInfo(path);
            if (fi.Exists && fi.Length > 2 * 1024 * 1024)
                File.Move(path, path + ".1", overwrite: true);

            File.AppendAllText(path, sb.ToString(), Encoding.UTF8);
        }
        catch (Exception ex)
        {
            /* 数据目录写不进去时退到 %TEMP% —— 宿主进程的数据目录解析可能和主进程不同，
             * 不能让"trace 能不能落盘"取决于这一点。 */
            try
            {
                string tmp = Path.Combine(Path.GetTempPath(), "inputplus-keys-trace.log");
                File.AppendAllText(tmp, sb.ToString(), Encoding.UTF8);
            }
            catch { }

            if (!_traceFlushLogged)
            {
                _traceFlushLogged = true;
                CoreLog.Warn("[trace] 按键 trace 写数据目录失败，已退到 %TEMP%\\inputplus-keys-trace.log：" + ex.Message);
            }
        }
    }


    /// <summary>累计收到的按键数（诊断用）。</summary>
    public long KeyEventCount => Interlocked.Read(ref _keyEvents);
    private long _keyEvents;

    /// <summary>
    /// 原生钩子**自己**收到的事件累计数（iphook 侧；C# 模式恒 0）。
    ///
    /// ★ 2026-12-14：和 <see cref="KeyEventCount"/> 做差就能分清两种坏法 ——
    /// 这个在涨、那个不涨 ⇒ 钩子明明收到了事件，是**我们的泵**没把事件交出来；
    /// 两个都不涨 ⇒ 钩子真被摘掉了。以前只有后者能被发现，前者只能重启进程。
    /// </summary>
    public long NativeEventCount => _backend is NativeBackend ? unchecked((long)NativeHook.EventCount()) : 0;

    /// <summary>
    /// 原生泵线程的"心跳"：每转一圈 +1（`CLP_HOOK_WATCH=1` 诊断用）。
    ///
    /// 为什么需要它：`eventCount=0` 只能说明"钩子回调没被调用"，但分不清
    ///   · 泵线程自己卡死/退出（托管侧问题）；还是
    ///   · 泵活着、系统不再把回调投递给它（原生/系统问题）。
    /// 心跳在跑而 `eventCount` 不涨 ⇒ 后者。
    ///
    /// 心跳字段本身搬到了 <see cref="NativeBackend"/>（它是泵线程自己的账），
    /// 这里只是转发 —— 非原生模式恒 0，与拆分前一致。
    /// </summary>
    public long NativePumpBeats => (_backend as NativeBackend)?.PumpBeats ?? 0;

    /// <summary>
    /// 原生泵线程**还活着**吗。非原生模式恒为 true（这条判据只对原生模式有意义）。
    ///
    /// ★ 2026-12-14：`IsRunning` / `HookInstalled` 都只看意愿标志 + `NativeHook.IsActive`，
    /// 而事件是由**泵线程**消费的 —— 泵线程一死，那两条判据照样全绿，日志里就是
    /// "句柄非零=True、线程=存活、探活=有响应、最长回调=0ms"，而用户一个键都收不到
    /// （现场 13:50:44~13:52:08）。这条判据是"消费端"的唯一真话，只给新日志/探针用，
    /// **不改** `IsHookAlive` 的既有语义（别的地方在用，改了会连带改坏）。
    /// </summary>
    public bool NativePumpAlive => _backend is not NativeBackend nb || nb.PumpAlive;

    /// <summary>
    /// 泵心跳停了多少毫秒（0 = 正在动，或压根不是原生模式；-1 = 泵还没跑过第一轮）。
    ///
    /// 分不清"线程退出"和"线程卡住"就只能瞎修：退出可以重建，卡住重建没用
    /// （还会有两条泵抢同一个环形队列）。
    /// </summary>
    public long NativePumpStalledMs => _backend is NativeBackend nb ? nb.PumpStalledMs : 0;


    /// <summary>累计收到的滚轮事件数（垂直 + 水平，含注入；诊断用）。</summary>
    public long WheelEventCount => Interlocked.Read(ref _wheelEvents);    private long _wheelEvents;
    private long _physicalWheelEvents;
    private long _injectedWheelEvents;

    /// <summary>其中"不带本程序标记"的滚轮数（真正的手拨；诊断用）。</summary>
    public long PhysicalWheelEventCount => Interlocked.Read(ref _physicalWheelEvents);

    /// <summary>其中"带本程序注入标记"的滚轮数（平滑滚动自己发的；诊断用）。</summary>
    public long InjectedWheelEventCount => Interlocked.Read(ref _injectedWheelEvents);

    /// <summary>LLKHF_INJECTED：这个键是别的程序注射的，不是人的手按的。</summary>
    private const uint LLKHF_INJECTED = 0x10;

    /// <summary>
    /// 托管钩子自己记的物理修饰键位图（**与 iphook 同一套位布局**）。
    ///
    /// 为什么改成位图而不是三个 int：以前 Ctrl/Alt/Shift 各占一位、左右键共用，
    /// 于是"左 Ctrl 抬起"会把"右 Ctrl 还按着"一起清掉 —— 左右手同时按着同一族键时，
    /// 谁的 up 先到就算谁赢。位图里左右各一位，各清各的。
    ///
    /// 位布局照 `iphook/src/lib.rs:375-382`：bit0=LCTRL bit1=RCTRL bit2=LALT bit3=RALT
    /// bit4=LSHIFT bit5=RSHIFT bit6=LWIN bit7=RWIN。**必须与原生侧逐位一致** ——
    /// `BitsDown` 是两条拓扑共用的判定，布局一旦分叉，"Ctrl+滚轮放行"会在两条路上
    /// 给出不同答案（这类不一致最难查，因为换一台机器/关掉原生开关就复发）。
    /// </summary>
    private static uint _physMods;

    /// <summary>修饰键 → 物理键位图的位（0 = 不是修饰键）。</summary>
    internal static uint ModMaskOf(int vk) => vk switch
    {
        VK.LControl => 0x01,
        VK.RControl => 0x02,
        VK.LMenu => 0x04,
        VK.RMenu => 0x08,
        VK.LShift => 0x10,
        VK.RShift => 0x20,
        VK.LWin => 0x40,
        VK.RWin => 0x80,
        /* 中立键：部分驱动 / 远程桌面 / 触摸键盘只报 VK_CONTROL(0x11)、
         * VK_MENU(0x12)、VK_SHIFT(0x10)，不报左右。两边都算 ——
         * 宁可多认一颗"可能按着"，也不能把真按着的当没按（那会让闸门失效）。 */
        VK.Control => 0x03,
        VK.Menu => 0x0C,
        VK.Shift => 0x30,
        _ => 0,
    };

    /// <summary>位图里这个 vk 对应的位有没有置起来（纯函数，自检逐格钉住）。</summary>
    internal static bool BitsDown(uint mods, int vk)
    {
        uint bit = ModMaskOf(vk);
        return bit != 0 && (mods & bit) != 0;
    }

    /// <summary>
    /// 人此刻是否**真的**按着这个修饰键（注射来的不算）。
    ///
    /// `GetAsyncKeyState` 会把别的程序注射的 Ctrl/Alt 也算成"按着"。
    /// 现场就有一个工具在按 Ctrl+C 打点（`dwExtraInfo=0x5153454C46`，一秒几十次），
    /// 于是"Ctrl+滚轮放行"那道闸时真时假 —— 用户看到的是"滚轮有时候失效"。
    /// 修饰键的语义必须只认物理事件。
    ///
    /// ★ 2026-12-16：三级取真，顺序不能换。
    ///   ① 原生模式：`iphook` 的 `PHYS_MODS` 是**唯一在回调现场**记的账
    ///      （`lib.rs:631-640`：只认非注入事件，并把中立 VK_SHIFT/CONTROL/MENU 按扫描码
    ///      归一成左右键，见 `normalize_vk`）。这份账一直都在，只是以前没人读 ——
    ///      `NativeHook.PhysicalModifiers()` 全仓唯一的消费者是它自己那句日志字符串。
    ///      而本方法以前读的三个 int **只由托管回调写**，原生模式下那个回调根本不装
    ///      （`Start()` 第一句就 `TryStartNative()` 返回了），于是答案恒 false：
    ///      「Ctrl/Alt+滚轮放行」和「Shift+滚轮=横向」两条闸永久失效。
    ///      这不是新增能力，是把已经存在的原生账本接上。
    ///   ② 托管钩子在跑：用自己记的那份。
    ///   ③ 两个都不在（提权 `--hookhost` 模式、钩子刚崩的窗口）：退回
    ///      `GetAsyncKeyState` 的语义。它不精确（会算进注射），但比恒 false 强得多 ——
    ///      兜底**必须存在**，否则提权模式下这两条闸永远是关的。
    /// </summary>
    public bool IsPhysicalModifierDown(int vk)
    {
        /* ①②取"原生/托管账本"，③是兜底。①额外与 `GetAsyncKeyState` **与**一下，
         * 理由只有一个但很硬：原生账本在"钩子被系统摘掉"时会**冻住** ——
         * 摘钩那一刻按着 Ctrl，那颗 KEYUP 永远不会到，`PHYS_MODS` 里的位就再也清不掉
         * （`iphook_stop` 才清，而摘钩不经过它）。只读原生位的话，"Ctrl+滚轮放行"
         * 会永久生效 = 滚轮彻底失灵，而且重启前不会自己好。
         *
         * 与而不是或：注射来的 Ctrl（宏回放、别的工具）在 `GetAsyncKeyState` 里是
         * "按着"的，但原生账本不给它置位 —— 与一下正好把它挡掉，这也正是当初
         * 不用 `GetAsyncKeyState` 的原因。物理按下两边都为真，不受影响。
         *
         * 已知代价（刻意接受）：`GetAsyncKeyState` 受 UIPI 限制，前台是**更高完整性级别**
         * 的窗口（以管理员运行的程序）时它可能读不到键 —— 那一瞬间本方法会答"没按着"，
         * 于是"Ctrl+滚轮放行"少生效一次。方向是**少放行**（我们自己平滑滚），
         * 不是"永久放行"（滚轮彻底失灵、重启才好）。两个方向的代价不对等，所以选前者。
         * 提权 `--hookhost` 模式下这段跑在提权进程里，那条限制不存在。 */
        if (_backend is NativeBackend { IsAlive: true })
            return BitsDown(NativeHook.PhysicalModifiers(), vk) && InputSender.IsPhysicallyDown(vk);
        if (_backend is { IsStarted: true, HandleInstalled: true })
            return BitsDown(Volatile.Read(ref _physMods), vk);
        return InputSender.IsPhysicallyDown(vk);
    }

    public KeyboardHook()
    {
        _proc = HookCallback;
        _mouseProc = MouseCallback;
    }

    /// <summary>
    /// 选一条拓扑装钩子 —— **这是本类唯一"决定装哪套"的地方**。
    ///
    /// 顺序与拆分前逐字一致：
    ///   ① 原生 `iphook.dll`（默认；`CLP_NATIVE_HOOK=0` 可强制退回）——
    ///      失败就是退回，不会变差；
    ///   ② `CLP_HOOK_UI_THREAD=1` 的界面线程实验路；
    ///   ③ 托管专用线程（**必须永远可用**：dll 没随程序发布时全靠它）。
    ///
    /// 装完之后 <see cref="_backend"/> 就是"在跑的那一份状态"的唯一拥有者：
    /// 意愿标志、句柄、载体线程、代次、泵全在它自己身上，本类只剩转发与鼠标钩子。
    /// </summary>
    public void Start(bool mouseOnly = false, bool keyboardOnly = false)
    {
        /* 判"已经有一条在跑"：语义与拆分前的 `if (_running) return;` 一致 ——
         * 重复 Start 绝不会装出第二条钩子（那正是"同一个键被两边各判一次"的来源）。 */
        if (_backend is { IsStarted: true }) return;
        if (mouseOnly) keyboardOnly = false;
        _mouseOnly = mouseOnly;
        _keyboardOnly = keyboardOnly;

        /* 新一次安装从干净的修饰键账开始：上一次停止时可能有键正按着、
         * 它那颗抬起永远不会来（钩子已经不在链上），账留着就会让
         * "Ctrl+滚轮放行"在下次启动的头几秒一直生效。 */
        Volatile.Write(ref _physMods, 0);

        /* ★ 原生优先（2026-12-02）。iphook.dll 起来之后键盘钩子交给它，本类只留鼠标钩子。
         *
         * 为什么：托管线程会被 GC 的 stop-the-world 暂停，而 Windows 只给低级钩子
         * 回调 300ms 预算。文件索引重建那阵子主进程 300% CPU + 68 线程，Alt 的 KEYUP
         * 丢掉，系统认为 Alt 一直按着 —— 用户按什么都是 Alt 组合键，就是"键盘失灵"。
         * 原生回调实测 0.3 微秒，跟这个不是一个数量级。
         *
         * 起不来的话**原样往下走**，下面两条路一个字都不改。 */
        if (!mouseOnly && !keyboardOnly)
        {
            var native = new NativeBackend(this);
            /* 先把"在跑的那一份"挂上，再让它装：装的过程中泵已经在交付事件，
             * `IsPhysicalModifierDown` / `HookInstalled` 这类诊断必须已经能报对拓扑
             * （拆分前的顺序就是 `_nativeMode = true` 在起泵之前）。 */
            _backend = native;
            if (native.Install())
            {
                StartWatchdog();
                return;
            }
            /* 这条路走不通：退回下面两套。属性跟着回到"没在跑"，
             * 不能留下一个半装的原生 backend 让 `NativeMode` 继续报 true。 */
            _backend = null;
        }

        /* 实验：CLP_HOOK_UI_THREAD=1 时把钩子装在**调用线程**（界面线程）上。
         *
         * 依据：程序里的 --diag / KeyDiagnostics 就是装在自己的线程上，
         * 在我们的所有测试里从未失效过；而装在后台线程上的那条链路会时好时坏。 */
        if (!keyboardOnly && Environment.GetEnvironmentVariable("CLP_HOOK_UI_THREAD") == "1")
        {
            var ui = new UiThreadBackend(this);
            _backend = ui;
            ui.Install();
            StartWatchdog();
            return;
        }

        /* 托管专用线程。这条**必须永远可用**：dll 没随程序发布、或者
         * `CLP_NATIVE_HOOK=0` 强制退回时，全靠它。 */
        var managed = new ManagedThreadBackend(this, mouseOnly, keyboardOnly);
        _backend = managed;
        managed.Install();
        StartWatchdog();
    }

    /// <summary>
    /// 键盘钩子句柄（原生模式恒 0 —— 键盘在 iphook 里）。
    ///
    /// `HookCallback` 的 `CallNextHookEx` 要用它：必须传**装钩子时拿到的那个**句柄，
    /// 传错会让钩子链从我们这里断掉（排在后面的钩子一个都收不到）。
    /// 拆分前这里直接读共享字段 `_hook`，原生模式下恒为 0 —— 那条回调本来也不装，
    /// 所以没有实际后果；现在改成"问当前 backend"是为了让三条拓扑只有一处答案。
    /// </summary>
    private IntPtr KeyboardHookHandle => _backend?.HookHandle ?? IntPtr.Zero;

    // ── IHookBackendHost：backend 要宿主代劳的那几件事 ─────────────────────────────
    // 这些全是"把散在本类里的既有语义搬到知道答案的那一侧"，没有一条是新能力。
    // 一律**显式实现**：本类是 public，而宿主契约是 internal 的，不该把这些内部出口
    // 漏成公共 API（`Start` / `Stop` / `Ping` / `Restart` 才是对外的）。

    /// <summary>键盘低级钩子回调的委托实例（必须被本类持有，否则会被 GC 回收导致回调随机失灵）。</summary>
    HookProc IHookBackendHost.KeyboardProc => _proc;

    /// <summary>`CLP_NO_MOUSE_HOOK=1` 等开关是否压制了鼠标钩子。</summary>
    bool IHookBackendHost.MouseHookSuppressed => MouseHookDisabledByEnv;

    /// <summary>
    /// 在**调用线程**上装鼠标钩子：低级钩子的事件只投递给**装它的那条线程**，
    /// 所以必须由载体线程调（界面线程 / 专用线程）。装好之后写回本类的 `_mouseHook`。
    /// </summary>
    /// <returns>句柄；0 = 没装（被开关压制 / `SetWindowsHookEx` 失败）</returns>
    IntPtr IHookBackendHost.InstallMouseHook()
    {
        /* 实验开关的判定放在这里而不是各 backend：三条拓扑必须认同同一个开关，
         * 分开写迟早有一条忘掉 —— 那种"5 秒后看门狗又把钩子装回去"的假实验
         * 排查起来比不装还费劲。 */
        if (MouseHookDisabledByEnv) return IntPtr.Zero;

        var h = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc!, GetModuleHandle(null), 0);
        _mouseHook = h;
        return h;
    }

    /// <summary>先装新的鼠标钩子、再卸旧的（无空窗），返回新句柄（0 = 没装成）。</summary>
    IntPtr IHookBackendHost.ReinstallMouseHook()
    {
        if (MouseHookDisabledByEnv) return IntPtr.Zero;

        var fresh = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc!, GetModuleHandle(null), 0);
        if (fresh == IntPtr.Zero) return IntPtr.Zero;

        var old = _mouseHook;
        _mouseHook = fresh;
        if (old != IntPtr.Zero) UnhookWindowsHookEx(old);
        return fresh;
    }

    /// <summary>卸掉指定鼠标钩子句柄；若它仍是宿主的当前句柄则一并清空。</summary>
    void IHookBackendHost.UninstallMouseHook(IntPtr hook)
    {
        if (hook == IntPtr.Zero) return;
        UnhookWindowsHookEx(hook);
        if (_mouseHook == hook) _mouseHook = IntPtr.Zero;
    }

    /// <summary>
    /// 重装之后通知上层把按键状态表清一遍（<see cref="Rearmed"/>）。
    ///
    /// 异常要吞掉：这里在钩子线程里，抛出去会把整条钩子链带崩。
    /// </summary>
    void IHookBackendHost.RaiseRearmed()
    {
        try { Rearmed?.Invoke(); }
        catch (Exception ex) { CoreLog.Swallow(ex, "钩子重装后复位"); }
    }

    /// <summary>应答一次 <c>WM_APP_PING</c> 探活（<see cref="Ping"/> 在另一头等它变）。</summary>
    void IHookBackendHost.AckPing() => Interlocked.Increment(ref _pingAcks);

    /// <summary>宿主累计交付给引擎的原生按键数（泵重建日志要对账）。</summary>
    long IHookBackendHost.DeliveredKeyCount => Interlocked.Read(ref _keyEvents);

    /// <summary>记一次钩子安装/重装失败（<see cref="LastErrorTime"/> + 中文错误日志）。</summary>
    void IHookBackendHost.MarkHookError(string what, int win32Error)
    {
        LastErrorTime = DateTime.Now;
        CoreLog.Error($"{what}，错误码 {win32Error}");
    }

    /// <summary>
    /// 原生泵取到一条事件时的交付口：计数、trace、回调打点、<see cref="KeyEvent"/>、<see cref="KeySeen"/>。
    ///
    /// 为什么这些留在宿主：它们共用本类的 `_keyEvents` / `_traceKeys` /
    /// `_callbackStartedTick` —— 而那几样是**两条拓扑共用**的诊断账
    /// （<see cref="KeyEventCount"/>、<see cref="CallbackStuckMs"/>、`--hooktest` 都读它）。
    /// backend 只负责"从环形队列里取"，"取到之后算不算一条按键"仍归宿主。
    /// </summary>
    void IHookBackendHost.DeliverNativeEvent(NativeHook.HookEvent e)
    {
        bool down = e.Down != 0;

        /* ★ 原生模式下**必须在这里自己数**。
         *
         * 以前只有 C# 的 HookCallback 会 `_keyEvents++`，而原生模式根本
         * 不装那条回调 —— 于是这个计数恒为 0。连锁后果有三条，
         * 全都表现为"钩子好像坏了"：
         *   1. `SelfProbe()` 等的是这个计数，永远等不到 → 每 60 秒判一次
         *      "钩子被系统摘掉了"，弹出那个提示（2026-12-02 用户报的"经常提示")；
         *   2. `CheckHookTraffic` 看它不涨，会把吞键关掉（热键能触发但键漏出去）；
         *   3. 诊断面板/日志里的"钩子收到 N 个按键"永远是 0。 */
        Interlocked.Increment(ref _keyEvents);

        /* 原生模式下按键不经过 HookCallback，这里必须自己写 trace，
         * 否则 `--trace` 在原生模式里是聋的。 */
        if (_traceKeys)
        {
            EnqueueTrace((int)e.Vk, down, e.Level, e.Flags);
        }

        /* ★ 2026-12-14：回调"进行中"打点。原生模式下**这条泵就是回调线程**，
         * 卡在这里和托管模式里回调卡住等价（用户一样收不到键）。
         * 记进同一对字段，`CallbackStuckMs` / `StuckVk` 在原生模式下才有意义 ——
         * 以前它们恒为 0，日志里"回调卡住=0ms"是另一个假绿。
         * 泵卡死时它是唯一的线索（线程还活着，重建没用，只能把 vk 报出来）。 */
        Interlocked.Exchange(ref _callbackVk, (int)e.Vk);
        Interlocked.Exchange(ref _callbackStartedTick, Environment.TickCount64);
        try
        {
            /* 返回值忽略：吞键在原生层按表执行，这里只做判定与状态更新。
             *
             * ★ 2026-12-04（BUG-04）：但"这一条在原生层被吞了"是**事实**，
             * 必须原样交给引擎 —— 预装吞空格的补发判据只能靠它
             * （见 HotkeyEngine.OnKeyEventCore 的 spaceSwallowedByTable）。
             * 以前这里只传 3 个参数，bit31 只进了 trace，判定侧拿不到。 */
            KeyEvent?.Invoke((int)e.Vk, down, e.Level, e.Flags);
        }
        catch (Exception ex)
        {
            CoreLog.Error($"原生按键回调异常 vk=0x{e.Vk:X2} down={down}", ex);
        }
        finally { Interlocked.Exchange(ref _callbackStartedTick, 0); }

        /* ★ 2026-12-03（G5）：**原生模式也要发 KeySeen**。
         *
         * 以前只有 C# 那条 `HookCallback` 会发它，而原生模式根本不装那条回调 ——
         * 于是 `KeySeen` 一次都不会触发。手势服务的多步手势要靠它记「按了一组键」
         * 那一步（见 GestureService.OnKeySeen），鼠标钩子又是 `mouseOnly` 起的、
         * 连键盘句柄都没有 —— 两头都不发，那一步就永远记不到，
         * 用户看到的是"多步手势里的按键步怎么按都没反应"。
         *
         * 放在 KeyEvent 之后：消费方（层/改键）先跑完，旁观者再记账。 */
        if (KeySeen is { } seen)
        {
            try { seen((int)e.Vk, down, e.Level >= 0); }
            catch (Exception ex) { CoreLog.Error("按键旁观回调异常（原生）", ex); }
        }
    }

    /// <summary>
    /// 泵线程死了就重建它 —— **只重建泵，不碰钩子**。
    ///
    /// 为什么要单独一个入口：`NativeHook.Rearm()` 让 iphook 在它自己线程里"卸了再装"，
    /// 它修的是**钩子链**；而"收不到事件"的另一种坏法是**消费端没了**，
    /// 这种情况 Rearm 一万次也没用（还会在钩子链上白白制造空窗）。
    ///
    /// 拆分之后这具身体搬进了 <see cref="NativeBackend"/>（泵、泵代次、心跳都是它自己的账），
    /// 本方法原样转发 —— 调用点（<c>HotkeyEngine.EnsureHookPump</c>、自检）一个字都不用改。
    /// </summary>
    /// <returns>真的重建了吗</returns>
    public bool EnsureNativePump(string why) => (_backend as NativeBackend)?.EnsurePump(why) ?? false;

    /// <summary>
    /// 强制重建泵（仅 PumpStalled 且开关打开时走）：先绑定新消费代次再起新泵。
    /// 非原生模式下是 no-op（返回 false），与 <see cref="EnsureNativePump"/> 的中性语义一致。
    /// </summary>
    internal bool ForceRebuildNativePump(string why)
        => (_backend as NativeBackend)?.ForceRebuildPump(why) ?? false;

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        long t0 = Stopwatch.GetTimestamp();
        /* 进程累计 GC 停顿的入口快照（.NET 7+）。为什么要它见 ObserveCallbackCost：
         * 回调慢有两种完全不同的原因 —— "我们的活重"和"整个进程被 GC 挂起"，
         * 计时器分不出来，只有对 GC 停顿做差才分得出来。一次 QCall 十几纳秒，
         * 键盘这条路一秒也就十几次，可以忽略。 */
        double gcPauseMs0 = GC.GetTotalPauseDuration().TotalMilliseconds;
        try
        {
        if (nCode < 0) return CallNextHookEx(KeyboardHookHandle, nCode, wParam, lParam);
        try
        {
            var data = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            int msg = (int)wParam;
            bool isDown = msg is WM_KEYDOWN or WM_SYSKEYDOWN;
            bool isUp = msg is WM_KEYUP or WM_SYSKEYUP;
            if (isDown || isUp)
            {
                Interlocked.Increment(ref _keyEvents);
                // 只忽略“本程序自己发的”按键：靠 dwExtraInfo 标记判断。
                //
                // 不要用 LLKHF_INJECTED —— 它会把所有合成按键都算进去，
                // 包括触摸键盘、屏幕键盘、其他自动化工具和远程桌面输入。
                // 那样一来，用这些方式输入时 Caps 组合键会全部失效。
                int injectLevel = InputSender.LevelOf(data.dwExtraInfo);
                bool injectedByUs = injectLevel >= 0;

                /* 物理修饰键状态：只认**非注射**事件（LLKHF_INJECTED = 0x10）。
                 *
                 * 为什么要单独记一份：`GetAsyncKeyState` 分不清"人按着 Ctrl"和
                 * "别的程序正在注射 Ctrl"。现场就有一个工具在按 Ctrl+C 打点
                 * （`dwExtraInfo=0x5153454C46` = "QSELF"），一秒几十次 —— 于是
                 * 平滑滚动里"Ctrl+滚轮放行"那道闸时真时假，用户看到的就是
                 * "滚轮有时候失效"。修饰键的语义必须是"人的手按着"。 */
                if ((data.flags & LLKHF_INJECTED) == 0)
                {
                    /* 与 iphook 同一套位布局（bit0=LCTRL … bit7=RWIN），
                     * 判定共用 BitsDown，两条拓扑就不会各写一套左右键规则。
                     * 以前是三个 int（Ctrl/Alt/Shift 各一位、左右共用）：左右手
                     * 同时按同一族键时，先到的 up 会把另一颗一起清掉。
                     *
                     * 只认非注射事件（LLKHF_INJECTED）：别的程序正在注射 Ctrl+C 时
                     * 这里不能当成"人的手按着 Ctrl"，否则闸门时真时假。 */
                    uint bit = ModMaskOf((int)data.vkCode);
                    if (bit != 0)
                    {
                        if (isDown) Interlocked.Or(ref _physMods, bit);
                        else Interlocked.And(ref _physMods, ~bit);
                    }
                }
                if (TraceKeys)
                {
                    CoreLog.Info($"钩子收到 vk=0x{data.vkCode:X2} down={isDown} " +
                                 $"flags=0x{data.flags:X} extra=0x{data.dwExtraInfo.ToInt64():X} 自己发的={injectedByUs}");
                    EnqueueTrace((int)data.vkCode, isDown, injectLevel, data.flags);
                }
                bool swallow = false;
                Volatile.Write(ref _callbackVk, (int)data.vkCode);
                Interlocked.Exchange(ref _callbackStartedTick, Environment.TickCount64);
                try
                {
                    /* 托管钩子这条路的吞键由**返回值**执行（下面 `if (swallow) return 1`），
                     * 没有"原生层已经先吞了"这回事 → bit31 恒为 0。
                     *
                     * ★ 2026-12-14：但 `data.flags` 里还有 **LLKHF_INJECTED(0x10)**，
                     * 以前这里传的是常量 `0u`，把它一起扔掉了。原生那条路一直带着它，
                     * 托管这条路却丢 —— 于是"这颗键是不是别的程序注入的"在两条路上
                     * 答案不一样，排查"没人按却触发了功能"时完全没法对齐。
                     * flags 传下去不影响吞键：`SwallowedByNativeFlag` 只看 bit31。 */
                    swallow = RaiseKeyEvent((int)data.vkCode, isDown, injectLevel, data.flags);
                }
                catch (Exception ex)
                {
                    /* 异常绝不能等于"放行"。
                     *
                     * 早先是 swallow=false 直接落到 CallNextHookEx：只要引擎在
                     * 层内分支上抛一次（空引用、绑定数据异常、P/Invoke 失败），
                     * 这个键的**每一次自动重复**都会被漏给前台 ——
                     * 表现正是"层已经切好，Tab 还在别的程序里跳焦点"。
                     *
                     * 现在把决定权交回引擎：处于层语义就吞，宁可这次按键
                     * 没反应，也不要把按键漏出去。 */
                    CoreLog.Error($"按键处理回调异常 vk=0x{data.vkCode:X2} down={isDown}", ex);
                    try { swallow = SwallowOnError?.Invoke((int)data.vkCode) ?? false; }
                    catch { swallow = false; }
                }
                finally { Interlocked.Exchange(ref _callbackStartedTick, 0); }

                if (KeySeen != null)
                {
                    try { KeySeen((int)data.vkCode, isDown, injectedByUs); }
                    catch (Exception ex) { CoreLog.Error("按键旁观回调异常", ex); }
                }

                // 返回 1（非零）且不调用 CallNextHookEx 即可吞掉该按键
                if (swallow) return new IntPtr(1);
            }
        }
        catch (Exception ex)
        {
            CoreLog.Error("键盘钩子回调异常", ex);
        }
            return CallNextHookEx(KeyboardHookHandle, nCode, wParam, lParam);
        }
        finally { ObserveCallbackCost(t0, lParam, gcPauseMs0); }
    }

    /// <summary>
    /// 回调"进行中"打点：进入时记时间戳，退出时清零。
    ///
    /// 用途：低级钩子回调如果**卡住不返回**，系统会等它（最长 300ms）然后丢弃这次输入、
    /// 并可能把钩子摘掉。这种阻塞从"回调耗时"里看不出来（它根本没返回），
    /// 只能靠另一个线程观察这个时间戳。症状是"整个系统的按键都变慢/丢，热键全失灵"。
    /// </summary>
    private long _callbackStartedTick;
    private int _callbackVk;

    /// <summary>回调是否正卡着（毫秒）。0 表示没卡。</summary>
    internal long CallbackStuckMs
    {
        get
        {
            long started = Interlocked.Read(ref _callbackStartedTick);
            if (started == 0) return 0;
            long ms = Environment.TickCount64 - started;
            return ms > 2000 ? ms : 0;
        }
    }

    /// <summary>卡住时正在处理的那个键（诊断用）。</summary>
    internal int StuckVk => Volatile.Read(ref _callbackVk);

    /// <summary>
    /// 钩子回调耗时统计。
    ///
    /// 系统有一条硬限制：低级钩子回调超过 LowLevelHooksTimeout（默认 300ms）
    /// 就会被**静默摘掉** —— 之后所有按键都收不到，而句柄还在，IsHookAlive 照样是 true。
    /// 表现就是「录制宏时一个键都没有」「组合键突然全失灵」。
    /// 所以这里把每次回调的耗时量出来：慢的当场记一条，最快能定位是谁卡住了钩子线程。
    ///
    /// ★ 2026-12-08：光有耗时还分不清责任。一次 gen2 回收会把**所有**托管线程挂起，
    /// TIME_CRITICAL 的钩子线程也躲不掉，几十毫秒从计时器里看和"回调里干了重活"一模一样
    /// （现场就有两条 `34ms / 35ms`，照着注释去查代码，其实一行都不用改）。
    /// 所以再取一次进程累计 GC 停顿做差：差值占了大部分，就是 GC 的账。
    /// </summary>
    private void ObserveCallbackCost(long t0, IntPtr lParam, double gcPauseMs0)
    {
        double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        if (ms > _maxCallbackCostMs) _maxCallbackCostMs = ms;
        if (ms < 30) return;

        // 限流：卡住时往往连续很多次，别把日志刷爆
        long now = Environment.TickCount64;
        if (now - _lastSlowLogAt < 5000) return;
        _lastSlowLogAt = now;

        int vk = 0;
        try { vk = (int)Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam).vkCode; } catch { }

        double gcMs = GC.GetTotalPauseDuration().TotalMilliseconds - gcPauseMs0;
        string why = IsGcAttributed(ms, gcMs)
            ? $"其中 GC 停顿 {gcMs:F0}ms —— 不是回调里的活，不用改代码"
            : "GC 没停，是本进程或别的钩子占住了这条线程";
        CoreLog.Warn($"钩子回调耗时 {ms:F0}ms（vk=0x{vk:X2}）：{why}；"
                     + "超过 300ms 系统会直接摘钩，之后不再收到任何按键");
    }

    /// <summary>
    /// 钩子自检：自己敲一个**不带标记**的 F24，看钩子能不能收到。
    ///
    /// 这是唯一能分清"钩子坏了"和"用户还没按键"的办法：
    /// 杀掉一切外部依赖，自己发一个键再自己数。
    /// 收到就说明钩子在链上且能收注入事件，收不到就是真坏了 —— 直接重装。
    /// </summary>
    /// <returns>true=钩子看到了；false=没看到；null=注入本身失败（结论未知，别当成"钩子坏了"）</returns>
    public bool? SelfProbe(int timeoutMs = 400)
    {
        if (!IsRunning) return false;

        long before = Interlocked.Read(ref _keyEvents);
        if (!InputSender.TapUntagged(0x87 /*F24*/)) return null;

        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (Interlocked.Read(ref _keyEvents) >= before + 2) return true;
            Thread.Sleep(10);
        }
        return false;
    }

    /// <summary>
    /// 鼠标钩子探活：自己挪一格鼠标再挪回来，看钩子有没有收到事件。
    ///
    /// 为什么要它：键盘有 F24 探针，鼠标以前**只有句柄**可以看，而句柄在
    /// 系统摘钩之后仍然非零 —— 也就是说"鼠标钩子死了"这件事整个程序看不见。
    /// 用户看到的就是"手势/按住拖拽/平滑滚动突然全没了，重装也没用"。
    /// 探针把这件事变成可判定的：收不到就是真死了，重装。
    /// </summary>
    /// <returns>true=钩子看到了；false=没看到；null=注入本身失败（结论未知）</returns>
    public bool? MouseSelfProbe(int timeoutMs = 300)
    {
        if (_mouseHook == IntPtr.Zero) return false;

        long before = Interlocked.Read(ref _mouseEvents);
        try
        {
            mouse_event(MouseEventMove, 1, 0, 0, UIntPtr.Zero);
            mouse_event(MouseEventMove, -1, 0, 0, UIntPtr.Zero);
        }
        catch { return null; }

        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (Interlocked.Read(ref _mouseEvents) > before) return true;
            Thread.Sleep(5);
        }
        return false;
    }

    private const uint MouseEventMove = 0x0001;

    [DllImport("user32.dll")]
    private static extern void mouse_event(uint dwFlags, int dx, int dy, uint dwData, UIntPtr dwExtraInfo);

    /// <summary>钩子线程状态描述（诊断用）。</summary>
    public string ThreadState
    {
        get
        {
            var t = _backend?.CarrierThread;
            if (t == null) return "(无线程)";
            return t.IsAlive ? $"存活（{t.ThreadState}）" : $"已退出（{t.ThreadState}）";
        }
    }

    /// <summary>
    /// 钩子回调的最长耗时（毫秒），诊断用。
    ///
    /// ★ 原生模式下必须报原生层的数字。以前的实现只有 C# 字段，而 native 模式下
    /// 那条 C# 回调根本不装 —— 于是 `--hooktest` 永远打印"最长回调=0ms"，
    /// 看起来完美通过，实际上什么都没测到（2026-12-02 的假绿）。
    /// 现在原生模式直接读 iphook 的统计。
    /// </summary>
    public double MaxCallbackCostMs =>
        _backend is NativeBackend ? NativeHook.MaxCallbackNs() / 1_000_000.0 : _maxCallbackCostMs;

    private double _maxCallbackCostMs;

    /// <summary>原生模式下平均回调耗时（微秒）；C# 模式返回 -1。</summary>
    public double NativeAvgCallbackUs => _backend is NativeBackend ? NativeHook.AvgCallbackNs() / 1000.0 : -1;

    /// <summary>原生模式下队列丢弃的事件数；C# 模式返回 -1。</summary>
    public long NativeDropped => _backend is NativeBackend ? (long)NativeHook.Dropped() : -1;

    /// <summary>
    /// **鼠标**回调的最长耗时（毫秒）。
    ///
    /// 以前只有键盘那份统计（<see cref="MaxCallbackCostMs"/>），鼠标回调完全没量过。
    /// 它值得量：回调跑在整机的输入路径上，一旦超过 LowLevelHooksTimeout(300ms)，
    /// 系统会静默摘钩 —— 之后就是"点了没反应、滚一格卡一下"。
    ///
    /// ★ 2026-12-08 更正：这里以前写着"一次按下要解析作用目标（OpenProcess）、
    /// 跑候选匹配，中键还要做 LVM_HITTEST/UIA"。**这句话是错的**，逐行核对过：
    /// 回调里一个 OpenProcess / UIA 都没有（作用目标解析在 Core/App/ElevationState，
    /// 动作执行在动作队列线程上），鼠标回调只剩取指针位置、滚轮 delta、按键分支和几次转发。
    /// 留着错话的代价是实打实的：现场出现 `34ms（msg=0x200）` 时照着它去查"命中判定"，
    /// 白查；真正的解释是 GC 停顿或线程被抢占（现在日志会直接写出来）。
    /// </summary>
    public double MaxMouseCallbackCostMs { get; private set; }

    /// <summary>鼠标回调累计次数（探活用：它不涨就说明钩子已经不在链上了）。</summary>
    public long MouseEventCount => Interlocked.Read(ref _mouseEvents);
    private long _mouseEvents;

    /// <summary>鼠标回调"进行中"打点（同键盘那份，见 <see cref="CallbackStuckMs"/>）。</summary>
    private long _mCallbackStartedTick;
    private int _mCallbackMsg;

    /// <summary>鼠标回调正卡着多久（毫秒）。0 = 没卡。</summary>
    internal long MouseCallbackStuckMs
    {
        get
        {
            long started = Interlocked.Read(ref _mCallbackStartedTick);
            if (started == 0) return 0;
            long ms = Environment.TickCount64 - started;
            return ms > 2000 ? ms : 0;
        }
    }

    /// <summary>卡住时正在处理的消息号（WM_*）。</summary>
    internal int MouseStuckMsg => Volatile.Read(ref _mCallbackMsg);

    private long _lastMouseSlowLogAt;

    /// <summary>GC 累计停顿（毫秒）的最近一次采样值。F09：热路径不再逐事件读 QCall。</summary>
    private double _gcMarkMs;
    /// <summary>上次采样时的 Environment.TickCount64。</summary>
    private long _gcMarkTick;
    /// <summary>两条采样之间至少隔多久（毫秒）。50ms 时最坏 20 次 QCall/秒，与事件频率无关。</summary>
    private const long GcMarkIntervalMs = 50;

    /// <summary>F09：是否该刷新 GC 采样标记（摊销）。与事件频率无关：高频时 ≤20 次/秒；稀疏时每个事件入口都会刷新（此刻差值最准）。</summary>
    internal static bool ShouldRefreshGcMark(long nowTick, long markTick)
        => nowTick - markTick >= GcMarkIntervalMs;

    /// <summary>
    /// F09：把"当前 GC 累计停顿 - 采样标记"夹进回调窗口 [0, ms]。
    /// 标记保证不早于入口 50ms 之前（稀疏时就是入口本身），所以差值是一个**上界**，
    /// 误差上界 = 一个采样间隔（≤50ms）；夹取保证不会报出"GC 停顿比回调本身还长"。
    /// </summary>
    internal static double ClampGcDelta(double gcNowMs, double markMs, double windowMs)
    {
        double d = gcNowMs - markMs;
        if (d < 0) return 0;
        if (d > windowMs) return windowMs;
        return d;
    }

    /// <summary>F09：慢回调的归因判据（与原 `gcMs >= ms * 0.6` 同口径，抽出来给鼠标/键盘共用 + 自检）。</summary>
    internal static bool IsGcAttributed(double callbackMs, double gcMs) => gcMs >= callbackMs * 0.6;

    private void ObserveMouseCallbackCost(long t0)
    {
        double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        if (ms > MaxMouseCallbackCostMs) MaxMouseCallbackCostMs = ms;
        if (ms < 30) return;

        long now = Environment.TickCount64;
        if (now - _lastMouseSlowLogAt < 5000) return;
        _lastMouseSlowLogAt = now;

        int msg = Volatile.Read(ref _mCallbackMsg);

        /* 先把"我们的活慢"和"整个进程被挂起"分开（理由同键盘那份）。
         * 移动消息尤其要分开：它下面只有一次 O(1) 写环和一次 BeginInvoke，
         * 而且 BeginInvoke 是"同一时刻最多排一个"（_edgeSamplePending 挡着），
         * 这条路上根本不存在能跑出几十毫秒的代码 —— 慢只可能是被抢占或 GC。 */
        /* 走到这里才读 GC（慢日志已限流到 ≥5s 一条，读一次 QCall 完全无所谓）。 */
        double gcNow = GC.GetTotalPauseDuration().TotalMilliseconds;
        /* QA 第 2 轮：`_gcMarkMs` 初值是 0，若此刻还没采过样（`_gcMarkTick == 0`，进程刚起
         * 且本次慢回调竟是第一条事件），差分会把进程累计 GC 当成本次回调的增量。
         * 没采过样就不归因（增量记 0），并把基线挪到当前值。 */
        bool neverSampled = Volatile.Read(ref _gcMarkTick) == 0;
        double gcMs = neverSampled ? 0 : ClampGcDelta(gcNow, Volatile.Read(ref _gcMarkMs), ms);
        Volatile.Write(ref _gcMarkMs, gcNow);   // 已"消费"到此刻：下次慢回调不会把老账再算一遍

        string why = IsGcAttributed(ms, gcMs)
            ? $"其中 GC 停顿 {gcMs:F0}ms —— 不是回调里的活，不用改代码"
            : msg == 512
                ? "GC 没停；移动路径只有 O(1) 写环 + 一次 BeginInvoke，慢在这里是线程被抢占"
                : "GC 没停；请查这条消息上挂的按键 / 滚轮分支";

        CoreLog.Warn($"鼠标钩子回调耗时 {ms:F0}ms（msg=0x{msg:X}）：{why}；"
                     + "超过 LowLevelHooksTimeout(300ms) 会被摘钩，期间点击/滚动全部排队");
    }

    private long _lastSlowLogAt;

    private IntPtr MouseCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        /* 计时 + 计数 + 卡点打点。
         *
         * F09：入口原来每条鼠标消息都读一次 GC.GetTotalPauseDuration()（QCall）。
         * 键盘那条路（HookCallback）一秒才十几次，这里一秒能到上千次 —— 同一句
         * "十几纳秒可以忽略"在鼠标移动上不成立。现在改成**按 50ms 摊销采样**：
         *   · 采样标记 _gcMarkMs 不早于本事件入口 50ms（稀疏事件时就在入口刷新，最准）；
         *   · 慢回调（ms>=30，且过了 5s 限流）才读一次当前值做差，夹进窗口；
         *   · 差值口径与原实现一致（gcMs >= ms*0.6 判 GC），误差上界一个采样间隔。 */
        long t0 = Stopwatch.GetTimestamp();
        long nowTick = Environment.TickCount64;          // 只取一次，下面两处复用
        Interlocked.Increment(ref _mouseEvents);
        Volatile.Write(ref _mCallbackMsg, (int)wParam);
        /* 写侧只有钩子线程；x64 上 8 字节对齐写是原子的。读侧（MouseCallbackStuckMs）照旧。 */
        Volatile.Write(ref _mCallbackStartedTick, nowTick);
        if (ShouldRefreshGcMark(nowTick, Volatile.Read(ref _gcMarkTick)))
        {
            Volatile.Write(ref _gcMarkMs, GC.GetTotalPauseDuration().TotalMilliseconds);
            Volatile.Write(ref _gcMarkTick, nowTick);
        }
        try
        {
            return MouseCallbackCore(nCode, wParam, lParam);
        }
        finally
        {
            Volatile.Write(ref _mCallbackStartedTick, 0);
            ObserveMouseCallbackCost(t0);
        }
    }

    private IntPtr MouseCallbackCore(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0) return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
        try
        {
            int msg = (int)wParam;
            if (msg == 512 && MouseMoveEvent is { } onMove)
            {
                /* 纯鼠标移动：手势要靠它采样。先做这一条，下面那些按键分支都不沾它。 */
                var md = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                onMove(md.pt.X, md.pt.Y);
            }
            else if (msg == WM_MOUSEWHEEL)
            {
                var data = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                Interlocked.Increment(ref _wheelEvents);
                // 与键盘钩子保持一致：只忽略本程序自己发的滚轮事件。
                bool injectedByUs = InputSender.LevelOf(data.dwExtraInfo) >= 0;
                if (injectedByUs) Interlocked.Increment(ref _injectedWheelEvents);
                else Interlocked.Increment(ref _physicalWheelEvents);
                if (!injectedByUs)
                {
                    int delta = (short)((data.mouseData >> 16) & 0xFFFF);
                    if (delta != 0)
                    {
                        /* 按住拖拽先问：拖拽中滚轮是"缩放窗口"，不是滚动 —— 它吞掉就不再往下走。 */
                        if (RaisePriorityWheel(delta, false, false)) return new IntPtr(1);

                        /* 手势优先：按住起始键时滚轮可能是一条手势。
                         * 手势没接手才往下走原有的滚动逻辑。
                         *
                         * 两条各自 try/catch：以前它们在一个 try 块里，手势那条一抛异常，
                         * 这一格滚轮就直接落到 CallNextHookEx —— 平滑滚动**一次都收不到**，
                         * 用户看到的是"平滑滚动时好时坏"。抛异常不该连带打死另一个功能。 */
                        if (GestureWheelEvent is { } gestureWheel)
                        {
                            bool took;
                            try { took = gestureWheel(delta > 0 ? 1 : -1, false, false); }
                            catch (Exception ex) { CoreLog.Swallow(ex, "手势滚轮回调"); took = false; }
                            if (took) return new IntPtr(1);
                        }
                        if (ScrollWheelEvent is { } scrollWheel)
                        {
                            bool took;
                            try { took = scrollWheel(delta, false, false); }
                            catch (Exception ex) { CoreLog.Swallow(ex, "平滑滚动回调"); took = false; }
                            if (took) return new IntPtr(1);
                        }
                        WheelEvent?.Invoke(delta > 0 ? 1 : -1, false, false);
                    }
                }
            }
            else if (msg == WM_MOUSEHWHEEL)
            {
                /* 水平滚轮（滚轮左右拨 / 触摸板左右滑）。
                 *
                 * 它和左右键不一样：没有"按住"，一次拨动就是一个事件。这里把它
                 * 拆成 按下 + 抬起 两条，复用同一套改键 / 替换层逻辑 —— 用户就
                 * 可以像配鼠标中键那样配"滚轮左拨 → 音量减"。
                 *
                 * delta 的正负约定和 Windows 一致：正 = 右拨，负 = 左拨。 */
                var data = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                Interlocked.Increment(ref _wheelEvents);
                int delta = (short)((data.mouseData >> 16) & 0xFFFF);
                if (delta != 0)
                {
                    bool injected = InputSender.LevelOf(data.dwExtraInfo) >= 0;
                    if (injected) Interlocked.Increment(ref _injectedWheelEvents);
                    else Interlocked.Increment(ref _physicalWheelEvents);
                    if (!injected && RaisePriorityWheel(delta, false, true)) return new IntPtr(1);
                    if (GestureWheelEvent is { } gestureWheel
                        && gestureWheel(delta > 0 ? 1 : -1, injected, true))
                        return new IntPtr(1);
                    if (ScrollWheelEvent is { } scrollWheel
                        && scrollWheel(delta, injected, true))
                        return new IntPtr(1);
                    int wheelVk = delta > 0 ? VK.WheelRight : VK.WheelLeft;
                    if (MouseButtonEvent is { } wheelHandler)
                    {
                        bool swallowed = wheelHandler(wheelVk, true, injected);
                        wheelHandler(wheelVk, false, injected);
                        if (swallowed) return new IntPtr(1);
                    }
                }
            }
            else if (TryMouseButton(msg, lParam, out int vk, out bool down, out var data))
            {
                bool injected = InputSender.LevelOf(data.dwExtraInfo) >= 0;

                /* 按住拖拽优先于手势与改键：触发键按着的时候，这颗鼠标键归拖窗口/改大小。 */
                if (RaisePriorityMouse(vk, down, injected, data.pt.X, data.pt.Y)) return new IntPtr(1);

                /* 手势优先级最高：起点键一旦被某条手势占用，就由手势服务接管
                 * 这颗键的按下/抬起（识别失败时它会补发一次单击，用户不会
                 * 丢掉"右键菜单"这类基本操作）。 */
                if (GestureButtonEvent is { } gestureButton && gestureButton(vk, down, injected))
                {
                    return new IntPtr(1);
                }

                /* Qbar 的"点面板外面就收起"只关心按下，且**只认真人操作** ——
                 * 自己注入的点击不能把面板关掉。 */
                if (down && msg is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN
                    && InputSender.LevelOf(data.dwExtraInfo) < 0)
                {
                    MouseDownEvent?.Invoke(data.pt.X, data.pt.Y, msg);
                }

                /* 改键 / 层绑定对鼠标键的处理：与键盘同一个回调约定（返回 true = 吞）。
                 * 放在 Qbar 之后 —— 面板要不要收起是"观察"，改键是"接管"，
                 * 观察必须先看到原始事件。 */
                if (MouseButtonEvent is { } handler)
                {
                    if (handler(vk, down, injected)) return new IntPtr(1);
                }
            }
        }
        catch (Exception ex)
        {
            CoreLog.Error("鼠标钩子回调异常", ex);
        }
        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    /// <summary>
    /// 鼠标消息 → (虚拟键, 是否按下)。不是按键消息返回 false。
    /// 侧键从 mouseData 的高位字取 XBUTTON1 / XBUTTON2。
    /// </summary>
    private static bool TryMouseButton(int msg, IntPtr lParam, out int vk, out bool down,
        out MSLLHOOKSTRUCT data)
    {
        vk = 0;
        down = false;
        data = default;

        switch (msg)
        {
            case WM_LBUTTONDOWN: vk = 0x01; down = true; break;
            case WM_LBUTTONUP: vk = 0x01; down = false; break;
            case WM_RBUTTONDOWN: vk = 0x02; down = true; break;
            case WM_RBUTTONUP: vk = 0x02; down = false; break;
            case WM_MBUTTONDOWN: vk = 0x04; down = true; break;
            case WM_MBUTTONUP: vk = 0x04; down = false; break;
            case WM_XBUTTONDOWN:
            case WM_XBUTTONUP:
                {
                    var x = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                    int button = (int)((x.mouseData >> 16) & 0xFFFF);
                    vk = button == 2 ? 0x06 : 0x05;    // XBUTTON2 / XBUTTON1
                    down = msg == WM_XBUTTONDOWN;
                    data = x;
                    return true;
                }
            default:
                return false;
        }

        data = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
        return true;
    }

    public void Dispose()
    {
        /* Stop 里已经卸掉当前 backend 的钩子并清了引用；这里只把鼠标句柄的字段
         * 也归零（Stop 的兜底那一步可能已经卸过它了，再写一次是幂等的）。 */
        Stop();
        _mouseHook = IntPtr.Zero;
    }

    /// <summary>
    /// 让钩子线程在"下一次空闲"时把钩子重装一遍，全程没有空窗。
    ///
    /// 为什么需要：低级钩子被系统静默摘掉（回调超过 LowLevelHooksTimeout）
    /// 之后，SetWindowsHookEx 返回的句柄**仍然非零**，没有任何 API 能查出来。
    /// 唯一可靠的兜底就是定期重装 —— 否则一旦被摘，整个程序直到重启
    /// 都不再拦截任何按键，而界面上一切正常。
    ///
    /// ★ 2026-12-14：但**先补泵**（原生那条）。看门狗是"这台机器上最后还在跑的东西"，
    /// 泵停在这儿之外没人会补。而且补过泵就不要再顺手 Rearm ——
    /// 消费端死了的时候，重装钩子一点用都没有，只会多造一次空窗。
    ///
    /// ★ 2026-12-16（TD-12）：巡检的**内容**一个字没变，变的是"问谁"：
    /// 泵在不在、鼠标线程在不在、重装请求该投给谁 —— 这三个答案只有当前 backend 知道。
    /// 拆分前这里直接读共享字段，于是原生模式下 `_threadId` 与"键盘线程"根本不是一回事，
    /// `if (_nativeMode && … && _thread is not { IsAlive: true })` 那半段等于在猜。
    /// </summary>
    private void StartWatchdog()
    {
        _watchdog ??= new System.Threading.Timer(_ =>
        {
            var backend = _backend;
            if (backend is not { IsStarted: true }) return;

            try
            {
                if (backend is NativeBackend native)
                {
                    /* 原生键盘钩子：让 iphook 在**它自己的线程**上原地重装。
                     * 系统摘钩之后句柄仍非零、没有任何 API 能查出来，定期重装是唯一兜底。 */
                    bool pumpWasDead = native.EnsurePump("看门狗巡检");
                    if (!pumpWasDead) NativeHook.Rearm();

                    /* 鼠标钩子线程死了就补一条。
                     * 以前原生模式下 `_threadId` 恒为 0，这里直接跳过 —— 看门狗等于不存在
                     * （注释却写着"照跑，只重装鼠标钩子"）。 */
                    native.EnsureMouseThread();
                }

                /* 重装请求投给**装钩子的那条线程**（换线程装出来是没有消息泵的空壳）。
                 * `PostRearm` 自己判 tid==0（投不进去），托管/原生两条都走这里统一入口。 */
                backend.PostRearm();
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "钩子看门狗"); }
        }, null, WatchdogFirstDelayMs, WatchdogIntervalMs);
    }

    /// <summary>探活的应答计数（backend 的泵每处理一次 <c>WM_APP_PING</c> 就 +1）。</summary>
    private long _pingAcks;

    /// <summary>
    /// 钩子线程还活着吗（发一条消息过去，看它有没有处理）。
    ///
    /// 为什么需要：低级钩子**被系统摘掉**之后，句柄还在、`IsRunning` 仍是 true，
    /// 但从此刻起一个按键都收不到 —— 表现就是「宏录制没反应」「组合键突然全失灵」，
    /// 而所有状态显示都正常。线程卡死（回调里死等）也是同样的症状。
    /// 探活能把这三种情况分开：正常 / 线程卡死 / 线程已退出。
    ///
    /// ★ 2026-12-13：**原生模式下这一格以前是假的**。
    ///
    /// 以前这里只有一句 `if (_nativeMode) return NativeHook.IsActive;` —— 只要句柄挂在
    /// 钩子链上就报"探活=有响应"。而现场（2026-12-13 16:06:58~16:08:18）恰恰是
    /// **句柄在、泵在、心跳正常、系统和钩子之间那段断了**：用户在日志里看到
    /// "宏录制开始：钩子响应=正常"之后一个键都收不到，回头反馈"录制过程当中键盘钩子也掉了"，
    /// 而所有状态都写着正常 —— 他看到的"正常"是我们自己写出来的假绿。
    ///
    /// 现在原生模式要求**三件事同时成立**：
    ///   ① `NativeHook.IsActive`（句柄在链上、原生库 running）；
    ///   ② <see cref="NativePumpAlive"/>（消费线程还活着 —— 泵一死，
    ///      事件照样压进环形队列，只是没人取）；
    ///   ③ 心跳没停：`NativePumpStalledMs` 在 [0, <see cref="HookSilenceVerdict.PumpStallLimitMs"/>]
    ///      （0 = 正常非原生；-1 = 泵还没跑过第一轮，同样不算"有响应"）。
    ///
    /// ⚠ 注意**只改 Ping**：`IsHookAlive` / `IsRunning` / `HookInstalled` 的既有语义一个字
    /// 都不动（别处还在用，1.9.18 明确立过这条）。它们回答的是"钩子挂在链上吗"，
    /// 而 Ping 回答的是"我现在按键，有没有人收" —— 这是两个问题。
    ///
    /// ⚠ 即便如此，**句柄在 + 泵在 + 心跳正常**仍然可能是假绿（第 ④ 格：系统停止投递）。
    /// 那一格靠 <see cref="HookSilenceVerdict.Judge"/> 用 Raw Input 的流量来判，
    /// 单靠进程内探活永远看不出来。
    /// </summary>
    public bool Ping(int timeoutMs = 400)
    {
        /* 原生模式：钩子在 iphook.dll 里，本类的线程探活无意义 ——
         * 改问三件事：句柄、泵线程、泵心跳（见上面的说明）。
         * 泵与心跳都住在 <see cref="NativeBackend"/> 里（它们是泵线程自己的账）。 */
        if (_backend is NativeBackend native)
        {
            if (!NativeHook.IsActive) return false;
            if (!native.PumpAlive) return false;

            long stalled = native.PumpStalledMs;
            return stalled >= 0 && stalled <= HookSilenceVerdict.PumpStallLimitMs;
        }

        if (!IsRunning) return false;

        /* 界面线程在跑，钩子回调就有人处理（WPF 的消息循环顺手就把回调跑了）。 */
        if (_backend is UiThreadBackend) return true;

        uint tid = _backend?.ThreadId ?? 0;
        if (tid == 0) return false;
        long before = Interlocked.Read(ref _pingAcks);
        if (!PostThreadMessage(tid, HookBackendInterop.WM_APP_PING, IntPtr.Zero, IntPtr.Zero)) return false;

        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (Interlocked.Read(ref _pingAcks) != before) return true;
            Thread.Sleep(5);
        }
        return false;
    }

    /// <summary>卸载钩子（可再次 Start 重装，用于自愈）。</summary>
    public void Stop()
    {
        var backend = _backend;
        if (backend == null) return;

        /* "怎么停"的三套写法全在 backend 里（停线程 / 停泵 / 只释放原生引用）。
         * 拆分前这里是三段互相嵌套的 `if (_nativeMode)` / `if (_uiThreadMode)` 分支，
         * 每段都得自己记得把**所有**共享字段清干净 —— 漏一处就是"旧代打死新代"。 */
        try
        {
            backend.Uninstall();
        }
        finally
        {
            /* 引用必须清掉：`IsRunning` / `HookInstalled` / `NativeMode` 三处都读它，
             * 留着一个"已经不跑了"的对象会让它们继续报绿。放在 finally 里是为了
             * "停止过程中抛了异常也不留下一个假在跑的 backend"。 */
            _backend = null;

            _watchdog?.Dispose();
            _watchdog = null;

            /* 兜底：线程自己没来得及卸的鼠标句柄在这里补卸（键盘句柄归 backend 自己卸）。 */
            if (_mouseHook != IntPtr.Zero) { UnhookWindowsHookEx(_mouseHook); _mouseHook = IntPtr.Zero; }
        }
    }

    /// <summary>重装钩子。</summary>
    public void Restart()
    {
        /* ★ 2026-12-04（BUG-05）：同一实例的「Stop → Sleep(80) → Start」必须串行。
         *
         * `RestartHook()` 有两类调用线程，它们在**同一个失联现场**的同一时间窗里
         * 各调一次：
         *   · 界面线程（Raw Input 的 HwndSource 钩子 → `FeedFromRaw` → `RestartHook`）；
         *   · 看护后台线程（`Task.Run` → `AppHost.HookHost.CheckHookTraffic` → `Engine.RestartHook`）。
         * 两条并发时 `Stop()` 与 `Start()` 会交错，跨实例的那一层由
         * `NativeHook.LifecycleGate` 兜；同一实例这一层由这把锁兜。
         *
         * 注意：`Restart` 里要 `Thread.Sleep(80)`，所以**不能**用 `lock`（会长期占着锁）——
         * 用「有人正在重装就跳过」的 CAS 守卫：第二条并发请求直接返回，
         * 反正第一条已经把钩子重装好了。 */
        if (Interlocked.CompareExchange(ref _restarting, 1, 0) != 0)
        {
            CoreLog.Info("[钩子] 另一条线程正在重装钩子，本次重装请求跳过");
            return;
        }
        try
        {
            RestartCore();
        }
        finally
        {
            Interlocked.Exchange(ref _restarting, 0);
        }
    }

    /// <summary>单飞守卫：同一时刻只允许一条 <see cref="Restart"/> 在跑。</summary>
    private int _restarting;

    /// <summary>重装的实际逻辑（调用方已持有单飞守卫）。</summary>
    private void RestartCore()
    {
        var backend = _backend;
        if (backend == null)
        {
            /* 没在跑（上一次 Stop 之后没起来）：直接按上一次的模式起来。
             * 与拆分前的 `Stop(); Sleep(80); Start(mouseOnly);` 同效，只是不用先空停一次。 */
            Start(_mouseOnly, _keyboardOnly);
            return;
        }

        /* 原生模式：键盘在 iphook 的线程里、鼠标在这条专用线程上。
         * 两边都只能"在自己线程上"重装 —— 换线程装出来的是没有消息泵的空壳。
         * 以前这条路会走 Stop()+Start()，而自愈（探针失败）发生在后台线程，
         * 于是鼠标钩子被装到一个不会泵消息的线程池线程上，从此永远收不到事件
         * —— 这就是"鼠标经常失灵"的真凶之一。 */
        if (backend is NativeBackend native)
        {
            /* ★ 2026-12-14：先确保**泵**活着，再决定要不要重装钩子。
             *
             * 以前这条路只调 `NativeHook.Rearm()`（"卸了再装"由 iphook 自己做），
             * 而它从不动 C# 这条泵 —— 泵死了就永远救不回来，只能重启进程
             * （现场：每 10 秒"自检失败→重装→仍失败"连刷 9 轮）。 */
            bool pumpWasDead = native.EnsurePump("重装钩子");

            /* 载体线程（原生那条就是鼠标钩子线程）还活着就投消息让它原地重装；
             * 死了就补一条 —— 补线程本身就是"在正确的线程上重新装一次"。 */
            if (native.ThreadId != 0 && native.CarrierThread is { IsAlive: true })
            {
                backend.PostRearm();
            }
            else
            {
                native.EnsureMouseThread();
            }

            if (NativeHook.IsActive)
            {
                /* 泵刚补回来时**不要**顺手 Rearm：问题只在消费端，钩子链上是好的，
                 * 而 Rearm 必然产生一个短暂空窗（正在按的键有可能丢）。 */
                if (!pumpWasDead) NativeHook.Rearm();
                return;
            }

            CoreLog.Warn("[钩子] 原生键盘钩子已不在（IsActive=false）：整体重装");
            Stop();
            Thread.Sleep(80);
            Start(_mouseOnly, _keyboardOnly);
            return;
        }

        /* 线程还活着：**在它自己身上原地重装**（先装新的再卸旧的，没有空窗）。
         *
         * 以前这里是 Stop()+Start()：Stop 会等线程退出（最多 3 秒），等不到就作废，
         * 于是"重装"变成了"把钩子弄没"。原地重装没有这个问题。 */
        if (backend.IsStarted && backend.ThreadId != 0 && backend.CarrierThread is { IsAlive: true })
        {
            backend.PostRearm();
            return;
        }

        /* 界面线程那条 backend 没有自己的线程，调用方**就是**界面线程：
         * 直接原地重装（先装新的再卸旧的，没有空窗）。 */
        if (backend is UiThreadBackend)
        {
            backend.Rearm();
            return;
        }

        /* 记住原来的模式再重来。
         *
         * `Start()` 有一句"已经有一条在跑就返回"，而 `Stop()` 会把意愿清掉；
         * 但 `mouseOnly` **必须传回去** —— 一个 mouse-only 实例（手势/平滑滚动用的那条）
         * 线程死过一次之后就变成"键盘钩子实例"：键盘装上了、鼠标再也不装，
         * 于是手势和滚动整场失效，而 `IsRunning` 又永远报 false。
         * 这一句是 1.6.2 顺手带进来的真 bug，这里补掉。 */
        bool mouseOnly = _mouseOnly;
        bool keyboardOnly = _keyboardOnly;
        Stop();
        Thread.Sleep(80);
        Start(mouseOnly, keyboardOnly);
    }
}
