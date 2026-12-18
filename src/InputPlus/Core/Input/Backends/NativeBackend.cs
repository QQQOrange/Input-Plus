using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using static InputPlus.Core.Interop.NativeMethods;

namespace InputPlus.Core.Input;

/// <summary>
/// 拓扑①：原生 `iphook.dll`（默认路径）。
///
/// 原生接管的**只有键盘**：鼠标钩子仍然由本进程装（原生库里没有鼠标那套 ——
/// 手势、滚轮分流、设备识别全在 C# 侧），而且必须装在**自己的专用线程**上。
/// 所以这条 backend 的"载体线程"是**鼠标钩子线程**：`ThreadId` 报的就是它，
/// 看门狗/重装的 `WM_APP_REARM` 也投给它。
///
/// 为什么默认走原生：托管线程会被 GC 的 stop-the-world 暂停，而 Windows 只给低级钩子
/// 回调 300ms 预算。文件索引重建那阵子主进程 300% CPU + 68 线程，Alt 的 KEYUP 丢掉，
/// 系统认为 Alt 一直按着 —— 用户按什么都是 Alt 组合键，就是"键盘失灵"。
/// 原生回调实测 0.3 微秒，跟这个不是一个数量级。
///
/// 这条路**失败就是退回**：dll 不在 / 导出不全 / 钩子装不上，`Install()` 返回 false，
/// 调用方继续走托管线程，行为与没有原生库时完全一致。
/// </summary>
internal sealed class NativeBackend : HookBackendBase
{
    /// <summary>
    /// 这条实例是不是**自己**把进程级的 iphook 启起来的。
    ///
    /// iphook 是进程级单例，而 <see cref="KeyboardHook"/> 可以有多个实例（引擎一条、
    /// 手势模块自建一条）。2026-12-03 现场：手势那条在改"复用引擎鼠标钩子"之后被 Dispose，
    /// `Stop()` 里无条件的 `NativeHook.Stop()` 把**整个进程**的原生钩子停了，
    /// 引擎那条仍以为自己还在跑 —— "启动 2 秒后键盘全哑，十几秒后看门狗重装才恢复"。
    ///
    /// 规矩：谁 TryStart 成功谁负责 Stop，别的实例一律不许替它停。
    /// </summary>
    private volatile bool _ownsNative;

    /// <summary>原生事件的消费线程。</summary>
    private Thread? _pump;

    /// <summary>
    /// 泵线程的代次（每次重建 +1）。
    ///
    /// 为什么泵要单独一份而不是共用载体代次：泵和鼠标钩子线程是两条命，
    /// 共用一份会让"补泵"顺手把别的东西判成旧代。
    /// 用途只有一条：`EnsurePump` 重建之后，万一旧泵还卡在某一轮里没退，
    /// 它不许再往引擎里交付事件（两条泵同时消费就是丢事件 + down/up 乱序）。
    /// </summary>
    private int _pumpGen;

    /// <summary>
    /// 是否已经成功给 ring 绑定过消费代次（只有新 dll 才会置位）。
    /// 没绑定过时泵一律走老的 <see cref="NativeHook.Drain"/> —— 默认关时行为与现网逐字一致。
    /// </summary>
    private volatile bool _epochBindingActive;

    /// <summary>起泵的单飞闸（0/1）—— 两条泵抢同一个环形队列会丢事件、乱序。</summary>
    private int _pumpStarting;

    /// <summary>泵线程心跳计数（每轮 +1）。</summary>
    private long _pumpBeats;

    /// <summary>泵线程最后一次心跳的时刻（TickCount64；0 = 还没跑过）。</summary>
    private long _pumpBeatAtMs;

    /// <summary>鼠标钩子线程（这条 backend 的载体）。</summary>
    private Thread? _mouseThread;

    /// <summary>鼠标钩子线程的 tid；0 = 没有。</summary>
    private uint _mouseTid;

    /// <summary>鼠标钩子线程自己的代次账本（它和"键盘线程"不是同一条命，见 <see cref="_pumpGen"/> 的说明）。</summary>
    private readonly HookRunGeneration _mouseGen = new();

    /// <summary>`CLP_HOOK_WATCH=1` 时的每秒看护日志。</summary>
    private Timer? _watch;

    public NativeBackend(IHookBackendHost host) : base(host, mouseOnly: false) { }

    public override string Name => "原生 iphook.dll";

    /// <summary>拆叠前 `HookInstalled` 的原生分支：只问原生钩子是否可用。</summary>
    public override bool HandleInstalled => NativeHook.IsActive;

    /// <summary>拆叠前 `IsRunning` 的原生分支：意愿 + 句柄（**不含**泵，泵只由 Ping 判）。</summary>
    public override bool IsAlive => IsStarted && NativeHook.IsActive;

    /// <summary>原生模式下 `_threadId` 报的是**鼠标钩子线程**（键盘在 iphook 里，没有 C# 线程）。</summary>
    public override uint ThreadId => Volatile.Read(ref _mouseTid);

    public override Thread? CarrierThread => _mouseThread;

    /// <summary>泵线程还活着吗。</summary>
    internal bool PumpAlive => !IsStarted || _pump is { IsAlive: true };

    /// <summary>泵累计心跳。</summary>
    internal long PumpBeats => Interlocked.Read(ref _pumpBeats);

    /// <summary>泵线程**还活着**吗（只看线程对象，不看心跳）。</summary>
    internal bool PumpThreadAlive => _pump is { IsAlive: true };

    /// <summary>
    /// 泵心跳停了多少毫秒（0 = 正在动；-1 = 泵还没跑过第一轮）。
    ///
    /// 分不清"线程退出"和"线程卡住"就只能瞎修：退出可以重建，卡住重建没用
    /// （还会有两条泵抢同一个环形队列）。
    /// </summary>
    internal long PumpStalledMs
    {
        get
        {
            long at = Interlocked.Read(ref _pumpBeatAtMs);
            if (at == 0) return -1;
            return Environment.TickCount64 - at;
        }
    }

    public override bool Install()
    {
        /* 默认启用；`CLP_NATIVE_HOOK=0` 可以强制退回 C# 那套（排查用）。
         *
         * 为什么敢默认开：这条路**失败就是退回**，不会变差。
         *   · dll 不在 / 导出不全 → NativeHook.TryStart 返回 false → 走 C# 钩子
         *   · 钩子装不上 → 同上
         *   · 原生起来之后 C# 的 KeyEvent 返回值被忽略，吞不吞看预下发的表 ——
         *     表在启动、进层、退层、切子层时都会重推（见 PushSwallowTableToNative）。
         *
         * 2026-12-02 实测过三条：触发键被吞（physical=0x0000）、表外键放行（0x8001）、
         * 进层后表从 3 个 vk 扩到 71 个、caps+a 被吞且 moveWordLeft 的 Ctrl+Left 正常发出。 */
        if (Environment.GetEnvironmentVariable("CLP_NATIVE_HOOK") == "0")
        {
            return false;
        }

        if (!NativeHook.TryStart())
        {
            return false;
        }

        _ownsNative = true;      // 记下"是我启的"：只有我能停（见 _ownsNative 的说明）
        Running = true;
        ResetSettled();

        /* K2：Win 组合键被吞后补一次 Ctrl，别让开始菜单弹出来。
         * 只在"真的吞掉了 Win 组合"那一刻由原生层注入，没吞就一个事件都不发。 */
        NativeHook.SetDisguise(true);

        /* ★ 鼠标钩子必须装在**自己的专用线程**上（2026-12-02 二次修）。
         *
         * 上一版在 `Start()` 里直接装在调用线程（WPF 界面线程）上，三个后果全都实测过：
         *   1. 界面线程一旦卡住（建索引时的 GC、打开 Qbar、切设置页），鼠标事件就排队
         *      等着，超过 LowLevelHooksTimeout(300ms) 系统**静默摘钩**；
         *   2. 摘掉之后句柄还是非零、`IsRunning` 又只看键盘，没人会发现，也没有自愈；
         *   3. 自愈路径跑在线程池线程上，在那里装出来的钩子没有消息泵，
         *      **从那一刻起永远收不到鼠标事件** —— 手势 / 按住拖拽 / 平滑滚动全哑。
         *
         * 这就是用户报的"鼠标经常失灵"。装到专用线程上之后：`ThreadId` 有值了，
         * 看门狗和 WM_APP_REARM 才有地方投递；重装永远发生在这条线程上；
         * 界面线程再忙，鼠标回调也不受影响。 */
        StartMouseHookThread();

        StartPump();

        /* 诊断复现：`CLP_HOOK_STRIP_AFTER=<秒>` 到点把键盘钩子**静默摘掉**
         * （卸掉、句柄仍非零，和"被系统/安全软件摘钩"完全一样）。
         * 之后应当能观察到：钩子静默 → Raw Input 兜底触发 → 自动重装 → 恢复。
         * 正常启动不设这个变量就没有任何行为。 */
        if (int.TryParse(Environment.GetEnvironmentVariable("CLP_HOOK_STRIP_AFTER"), out int stripAfter)
            && stripAfter > 0)
        {
            CoreLog.Warn($"[诊断] {stripAfter} 秒后强制摘掉键盘钩子（CLP_HOOK_STRIP_AFTER）");
            _ = System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(stripAfter))
                .ContinueWith(_ => NativeHook.ForceStrip(), System.Threading.Tasks.TaskScheduler.Default);
        }

        CoreLog.Info("[钩子] 已切到原生模式：" + NativeHook.Describe());
        /* 同时写一份到明文 trace —— CoreLog 是 CLP2 加密块，排查时一条都搜不出来。 */
        KeyboardHook.TraceNote("native: " + NativeHook.Describe());
        /* 键盘在 iphook 里、鼠标在 `StartMouseHookThread` 里（它自己等到了鼠标句柄），
         * 所以到这里两个都试过了。置位是为了让 `Settled` 在三条拓扑上语义一致。 */
        MarkSettled();
        return true;
    }

    public override void Uninstall()
    {
        Running = false;

        /* 先让鼠标钩子线程自己退：它必须在**自己的线程里**卸钩子，
         * 否则会留下一个没有消息泵的空钩子（见 StartMouseHookThread 的注释）。 */
        uint mouseTid = Volatile.Read(ref _mouseTid);
        if (mouseTid != 0) PostThreadMessage(mouseTid, HookBackendInterop.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        try
        {
            if (_mouseThread is { IsAlive: true } mt && !mt.Join(2000))
                CoreLog.Warn("鼠标钩子线程 2 秒内没退出");
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "停鼠标钩子线程"); }
        _mouseThread = null;

        try { _pump?.Join(1000); } catch (Exception ex) { CoreLog.Swallow(ex, "停原生泵线程"); }
        _pump = null;
        _epochBindingActive = false;
        _watch?.Dispose();
        _watch = null;

        /* ★ 只有"启它的人"才能停它。别的实例（例如手势那条自建钩子）走到这里，
         * 一旦无条件 Stop，就会把引擎正在用的进程级原生钩子一起停掉 —— 见 _ownsNative。 */
        if (_ownsNative)
        {
            _ownsNative = false;
            NativeHook.Stop();
        }

        Volatile.Write(ref _mouseTid, 0u);
    }

    /// <summary>
    /// 原生模式下的就地重装：键盘交给 iphook 在**它自己那条线程**上重装，鼠标在这条线程上重装。
    ///
    /// 别顺手把键盘钩子也在这条线程上装一遍 —— 那会在链上多出一个 C# 钩子，
    /// 同一个键被两边各判一次（重复触发）。
    /// </summary>
    public override void Rearm()
    {
        /* 键盘在 iphook 里：只能在它自己的线程上重装，所以走原生导出。 */
        NativeHook.Rearm();

        if (Host.MouseHookSuppressed) return;

        /* 先装新的、再卸旧的（`ReinstallMouseHook` 内部就是那个顺序）。
         * 原实现在这里**不记失败日志**：鼠标钩子装不上时手柄/手势本就有自己的探针，
         * 再叠一条每分钟的 ERROR 只会把日志刷满。保持原样。 */
        Host.ReinstallMouseHook();
    }

    /// <summary>
    /// 专门给鼠标钩子用的线程：装钩子 + 泵消息，别的一概不做。
    ///
    /// 同时这条线程还承担看门狗的重装请求（<see cref="HookBackendInterop.WM_APP_REARM"/>）——
    /// 重装必须和安装同一条线程，否则装出来的是个没有消息泵的空壳。
    /// </summary>
    internal void StartMouseHookThread()
    {
        if (Host.MouseHookSuppressed) return;
        if (_mouseThread is { IsAlive: true }) return;

        int myGen = _mouseGen.Next();
        var t = new Thread(() => MouseThreadBody(myGen))
        {
            IsBackground = true,
            Name = "InputPlus.MouseHook",
        };
        _mouseThread = t;
        t.Start();

        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 800 && Running && !Host.MouseHookInstalled) Thread.Sleep(5);
    }

    /// <summary>看门狗/重装路径用：没有活着的鼠标钩子线程就补一条（幂等）。</summary>
    internal void EnsureMouseThread() => StartMouseHookThread();

    private void MouseThreadBody(int myGen)
    {
        uint myTid = GetCurrentThreadId();
        Volatile.Write(ref _mouseTid, myTid);

        /* 让 Windows 优先调度这条线程：
         * 钩子回调只跑几十微秒，却卡在整机的输入路径上；机器一忙（建索引、编译），
         * 普通优先级的钩子线程会被挤到后面，用户看到的就是"鼠标一顿一顿""点了没反应"。
         * 提到 TIME_CRITICAL 只影响它被唤醒的那一刻，不会长期占 CPU。 */
        HookBackendInterop.TryRaisePriority("提升鼠标钩子线程优先级");

        string desktopText = HookBackendInterop.AlignToInputDesktop();
        var myMouseHook = Host.InstallMouseHook();
        CoreLog.Info($"鼠标钩子线程 tid={myTid} 安装结果=0x{myMouseHook.ToInt64():X}；{desktopText}");
        if (myMouseHook == IntPtr.Zero && !Host.MouseHookSuppressed)
            Host.MarkHookError("鼠标钩子安装失败", Marshal.GetLastWin32Error());
        KeyboardHook.TraceNote($"mouse hook thread tid={myTid} handle=0x{myMouseHook.ToInt64():X}");

        /* ★ 必须传 `_mouseGen`，不能走 `PumpMessages(myGen)` 那个默认重载
         * （它读的是 base 的 `Gen`）。原生模式从不推进 `Gen`，`Gen.Current` 恒为 0，
         * 默认重载会让这条泵循环第一圈就退出 —— 鼠标钩子刚装上就被线程收尾卸掉，
         * 手势 / 按住拖拽 / 平滑滚动全哑，而 `HookInstalled` 一度还报绿。 */
        PumpMessages(_mouseGen, myGen);

        /* 只卸自己装的那个句柄：`_mouseHook` 可能已经被 Rearm 换成新的，
         * 那时旧句柄早已在 `ReinstallMouseHook` 里卸掉了（宿主会判等再清字段）。 */
        if (myMouseHook != IntPtr.Zero) Host.UninstallMouseHook(myMouseHook);

        /* 只清自己这一代的 tid —— 新一代已经起来时清掉它会让看门狗彻底失去投递目标。 */
        _mouseGen.ClearIfCurrent(myGen, () => Interlocked.CompareExchange(ref _mouseTid, 0u, myTid));

        CoreLog.Info($"鼠标钩子线程退出（_running={Running} 代次={myGen}/{_mouseGen.Current}）");
    }

    /// <summary>
    /// 原生事件的消费循环。
    ///
    /// ★ 这条线程是原生模式下**唯一**的事件消费端，所以有三条硬规矩：
    ///   1. **任何异常都不许把它带走**。泵一死，`IsRunning` / `HookInstalled` / `Ping`
    ///      照样全报"正常"（它们只看意愿标志 + `NativeHook.IsActive`），
    ///      而实际一个键都收不到 —— 日志里那句"句柄非零=True、线程=存活、探活=有响应、
    ///      最长回调=0ms"就是这个假绿。
    ///   2. 允许被重建（<see cref="EnsurePump"/>），起泵必须防重入。
    ///   3. 心跳要能被外面看见（<see cref="PumpBeats"/> / <see cref="PumpStalledMs"/>），
    ///      否则分不清"线程退出"和"线程卡住"。
    ///
    /// 为什么需要这几条：`NativeHook.Rearm()` 只让 iphook 在**它自己**的线程里
    /// "卸了再装"，从不重建这条 C# 泵。泵一死 → 探针永远失败 → 每轮重装都白做。
    /// 现场（2026-12-14 用户报"录制的时候键盘钩子掉了"）就是每 10 秒
    /// "自检失败 → 正在重装 → 重装后仍然失败"连刷 9 轮，只能重启进程。
    /// </summary>
    private void StartPump(bool force = false)
    {
        if (Interlocked.CompareExchange(ref _pumpStarting, 1, 0) != 0)
        {
            /* ★ 1.9.18（R2）：抢不到闸 ≠ 没起成。
             *
             * 另一条线程已经把 `_pumpStarting` 抢走了，但它可能刚执行完
             * `_pump = new Thread(...)` 而**还没来得及 `Start()`** ——
             * 此刻直接返回，`EnsurePump` 会读到 `IsAlive == false` 并返回 false，
             * 调用方的反应是"泵没建成，去 `NativeHook.Rearm()`"，白造一次钩子链空窗；
             * 探针那边还会打一句错的"本次没能重建"，把这一轮从"立即复验"退到 30 秒后。
             *
             * 所以做**有界等待**：最多 50ms，每 5ms 看一次真实 `IsAlive`，活起来就返回。
             * 调用方全是后台线程（30 秒看门狗、探针 tick），这 50ms 完全可以接受。 */
            for (int i = 0; i < 10; i++)
            {
                Thread.Sleep(5);
                if (_pump is { IsAlive: true }) return;
            }
            return;
        }
        try
        {
            /* 已经有一条活泵就不要再起第二条 —— 这是重建路径的兜底保险。
             * force 例外：强制重建就是要顶掉那条"还活着但心跳停了"的泵。 */
            if (_pump is { IsAlive: true } && !force) return;

            /* 先加代次再起线程：旧泵即使还卡在某一轮里，下一圈也会看到自己不是当前代。 */
            int pumpGen = Interlocked.Increment(ref _pumpGen);
            if (force)
            {
                /* 原子交接：先把 ring 的消费者绑定到新代次 —— 旧泵从此一行都取不到，
                 * 积压也一并丢弃；seq 仍单调，新泵接手不会重复/乱序。
                 * 旧 dll 缺导出时 BindConsumer 自己降级，这里据标志退回老 Drain。 */
                NativeHook.BindConsumer((ulong)pumpGen);
                _epochBindingActive = NativeHook.EpochBindingSupported;
                CoreLog.Info($"[钩子] ring 消费代次已绑定到 gen={pumpGen}"
                             + (_epochBindingActive ? "" : "（旧 dll 不支持，退回普通 drain）"));
            }
            _pump = new Thread(() => PumpLoop(pumpGen))
            {
                IsBackground = true,
                Name = "iphook-pump",
            };
            _pump.Start();
        }
        finally
        {
            Interlocked.Exchange(ref _pumpStarting, 0);
        }

        /* 诊断：`CLP_HOOK_WATCH=1` 时每秒把"原生钩子到底还在不在"写进日志。
         * 排查"钩子静默收不到键"时，这一行能直接分清两件事：
         *   · iphook 的事件数也不动了 → Windows 把钩子从链上摘了（原生侧问题）；
         *   · iphook 事件数在涨、C# 计数不涨 → 泵线程没跑（托管侧问题）。 */
        if (Environment.GetEnvironmentVariable("CLP_HOOK_WATCH") == "1") StartWatch();
    }

    private void PumpLoop(int pumpGen)
    {
        while (Running && IsCurrentPumpGen(pumpGen))
        {
            /* 心跳：每轮 +1 并记时刻。外面靠"心跳有没有动"分三种情况：
             * 还在消费（泵忙）/ 卡在某次回调 / 线程已经退出。
             * 见 HookPumpPolicy 与 AppHost.ProbeHookOnce。 */
            Interlocked.Increment(ref _pumpBeats);
            Interlocked.Exchange(ref _pumpBeatAtMs, Environment.TickCount64);

            try
            {
                PumpOnce(pumpGen);
            }
            catch (Exception ex)
            {
                /* ★ 绝不让异常把线程带走。睡 10ms 是怕坏掉时变成满速刷日志。 */
                CoreLog.Error("原生泵线程异常（已忽略并继续，不允许线程退出）", ex);
                try { Thread.Sleep(10); } catch { /* 关机中，忽略 */ }
            }
        }

        /* 只有意愿归零 / 被切代才会走到这里（正常停止或换 backend）。
         * 留这条日志是因为"泵悄悄没了"正是这次事故里最难查的一环。 */
        CoreLog.Info($"[钩子] 原生泵线程退出（_running={Running} nativeMode={IsStarted}）：" +
                     $"累计心跳={Interlocked.Read(ref _pumpBeats)}，" +
                     $"累计交付按键={Host.DeliveredKeyCount}");
    }

    /// <summary>这条泵还是不是当前这一代。</summary>
    private bool IsCurrentPumpGen(int pumpGen) => Volatile.Read(ref _pumpGen) == pumpGen;

    /// <summary>
    /// 泵的一轮：取一批事件 → 逐条交给宿主 → 队列空就等。
    ///
    /// 抽成方法只是为了让"不许死"的兜底一眼看得见。逐条交付的活（计数 / trace /
    /// 回调打点 / `KeyEvent` / `KeySeen`）在宿主里，因为那些字段与托管回调共用。
    /// </summary>
    private void PumpOnce(int pumpGen)
    {
        NativeHook.HookEvent[] buf = [];
        int n;
        try
        {
            /* 默认（没强制重建过）走老 Drain，行为与现网逐字一致；
             * 只有绑定的新代次存在时才用 epoch 取事件 —— 旧泵自动失效。 */
            n = _epochBindingActive
                ? (int)NativeHook.DrainEpoch((ulong)pumpGen, out buf, 256)
                : NativeHook.Drain(out buf, 256);
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "drain 原生事件"); n = 0; }

        if (n == 0)
        {
            /* ★ 2026-12-03（K1）：等事件，不再 `Thread.Sleep(2)` 空转。
             *
             * 以前这里每秒醒 500 次，托盘常驻一整夜就是 4300 万次唤醒 ——
             * 全是"队列空、再睡 2ms"的纯空转，笔记本上直接体现为耗电。
             * 现在原生侧在 `push_event` 里 `SetEvent`，这里阻塞到真有按键。
             *
             * 超时 100ms 是兜底：原生 dll 太旧没有 `iphook_wait` 时
             * （`WaitUnsupported`）退回 2ms，保持原来的响应速度；
             * 正常路径下超时只用于让"意愿归零"的退出能被看见。
             *
             * ⚠ 注意 `NativeHook.Drain` 在 `!IsActive` 时直接返回 0，
             * 所以"钩子被摘"和"没人按键"在这里长得一模一样 ——
             * 判断时要用 `NativeHook.IsActive` 一起区分（见 HookPumpPolicy 的注释）。 */
            if (!NativeHook.WaitUnsupported && NativeHook.IsActive)
            {
                NativeHook.WaitForEvent(100);
            }
            else
            {
                /* 原生钩子已经不在（被摘 / 正在重装）：**必须睡**，
                 * 否则 `WaitForEvent` 立刻返回 → 这个循环变成满速自旋，
                 * 比原来的 2ms 轮询糟糕一个数量级。 */
                Thread.Sleep(2);
            }
            return;
        }

        /* 代次判据：这一批取到之后如果泵已经被重建（旧泵还卡在这里没退），
         * 剩下的条目一律不交付 —— 新泵会从环形队列里取到它们。
         * 只看意愿标志的话，两条泵同时消费就是丢事件 + down/up 乱序。 */
        for (int i = 0; i < n && Running && IsCurrentPumpGen(pumpGen); i++)
        {
            Host.DeliverNativeEvent(buf[i]);
        }
    }

    /// <summary>
    /// 泵线程死了就重建它 —— **只重建泵，不碰钩子**。
    ///
    /// 为什么要单独一个入口：`NativeHook.Rearm()` 让 iphook 在它自己线程里"卸了再装"，
    /// 它修的是**钩子链**；而"收不到事件"的另一种坏法是**消费端没了**，
    /// 这种情况 Rearm 一万次也没用（还会在钩子链上白白制造空窗）。
    ///
    /// 只在 `IsAlive == false` 时重建：线程还活着但卡住时，多起一条泵会让两条线程
    /// 抢同一个环形队列（丢事件、down/up 乱序），比不修更糟。
    /// </summary>
    /// <returns>真的重建了吗</returns>
    internal bool EnsurePump(string why, bool force = false)
    {
        /* ★ force 覆盖"线程还活着就不重建"的拒绝：PumpStalled 那一格线程还活着但
         * 心跳停了，不 force 就永远修不了（见 HookPumpPolicy）。默认 false 的老
         * 调用点（宏录制前预检、探针的 PumpExited 分支）行为一个字不变。 */
        if (_pump is { IsAlive: true } && !force) return false;

        CoreLog.Warn($"[钩子] 原生泵线程{(force ? "（强制重建）" : "")}不在了（{why}）：重建泵线程（**不重装钩子**）—— " +
                     $"钩子侧 IsActive={NativeHook.IsActive}，" +
                     $"原生累计事件={NativeHook.EventCount()}，C# 累计交付={Host.DeliveredKeyCount}，" +
                     $"累计心跳={Interlocked.Read(ref _pumpBeats)}，最后一次心跳在 " +
                     $"{(PumpStalledMs < 0 ? "从未跑过" : PumpStalledMs + "ms 前")}");
        StartPump(force);
        return _pump is { IsAlive: true };
    }

    /// <summary>
    /// 强制重建泵（PumpStalled 那一格的唯一修法）：先在 ring 上绑定新消费代次，
    /// 让卡住的老泵彻底失效，再起新泵。只重建泵，不碰键盘钩子链。
    /// </summary>
    internal bool ForceRebuildPump(string why) => EnsurePump(why, force: true);

    /// <summary>诊断用：每秒记录一次原生钩子与泵线程的计数（`CLP_HOOK_WATCH=1`）。</summary>
    private void StartWatch()
    {
        _watch ??= new Timer(_ =>
        {
            try
            {
                CoreLog.Info($"[钩子看护] nativeRunning={NativeHook.IsActive} " +
                             $"installed={NativeHook.HookInstalled} eventCount={NativeHook.EventCount()} " +
                             $"rearms={NativeHook.Rearms()} osStripped={NativeHook.OsStripped()} " +
                             $"dropped={NativeHook.Dropped()} pumpSeen={Host.DeliveredKeyCount} " +
                             $"pumpBeats={Interlocked.Read(ref _pumpBeats)} " +
                             $"running={Running} nativeMode={IsStarted}");
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "钩子看护"); }
        }, null, 0, 1000);
    }
}
