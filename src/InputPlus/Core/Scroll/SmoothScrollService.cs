using System;
using System.Collections.Generic;
using System.Threading;
using InputPlus.Core.Gestures;
using InputPlus.Core.Input;
using InputPlus.Core.Interop;
using InputPlus.Core.Settings;
using InputPlus.Core.Windows;

namespace InputPlus.Core.Scroll;

/// <summary>
/// 平滑滚动（功能名与参数语义来自 SmoothScroll，动画模型按它的原生引擎重写）。
///
/// 工作方式：滚轮事件在鼠标钩子里被截下来，换算成"要滚多少像素"，然后
/// **每一格各开一段动画**，由一个自校正的帧定时器按缓动曲线分帧注入
/// <c>MOUSEEVENTF_WHEEL</c> 的小 delta。
/// 注入的事件带 <see cref="InputSender.InjectionTag"/>，钩子会认出是自己发的并放行，
/// 所以不会自己喂自己。
///
/// 三条铁律（按顺序判，任一不满足就原样放行）：
///   1. 手势先挑 —— 钩子已经把"按住起始键滚轮"交给手势服务了，走到这里说明没被吞；
///   2. 触发键上的滚轮绑定先挑 —— Caps+Alt+滚轮 这类组合键是用户的显式绑定；
///   3. 用户关了、或这个程序在例外表里被关掉，就一个字节都不改。
///
/// 为什么是"多段动画"而不是"一条动画随时改目标"：
/// 后者每来一格就要把时间线重置一次（曲线回到起点、速度回到 0），连滚时表现是
/// "每一格都重新起步"；前者是各段并行、每帧求和，连滚时速度是叠上去的。
/// 这是"不如原版丝滑"最主要的一条，详见 <see cref="ScrollPulse"/>。
/// </summary>
public sealed class SmoothScrollService : IDisposable
{
    private readonly Func<AppSettings> _settings;
    private readonly object _gate = new();

    /// <summary>注入串行化：帧线程与钩子线程（换轴补发）都可能发，别让两条 delta 交错。</summary>
    private static readonly object SendGate = new();

    private KeyboardHook? _hook;
    private Timer? _timer;

    /// <summary>
    /// 常驻定时器**此刻是不是已经排上了一次触发**（全部在 <see cref="_gate"/> 里改）。
    ///
    /// ★ 2026-12-04：这个标志是"平滑滚动整场失效"那条 bug 的修复本体。
    ///
    /// 定时器在 2026-12-03 改成**常驻**（见 <see cref="StartTimerLocked"/>）：只建一次、
    /// 之后只 `Change`，队列空了就 `Change(Infinite)` 停表、**不 Dispose**。
    /// 但 `StartTimerLocked` 的守卫还是原来那句 `if (_timer != null) return;` ——
    /// 常驻之后它恒为真：**停过表以后再也不会被重新排上**。
    ///
    /// 后果是确定性的，不是偶发：一次会话里只有**第一段**动画会滚（那时 `_timer` 还是 null），
    /// 走完 `StopTimerLocked` 停表，此后每一格滚轮都被 `OnWheel` 吞掉、队列里堆着脉冲，
    /// 却没有任何一帧被排上 —— 屏幕上 0 像素。拖到回响判死之后才退化成原生滚动，
    /// 用户看到的就是「平滑滚动失效」。所以守卫必须是"**表在不在跑**"，不是"对象建没建过"。
    /// </summary>
    private bool _timerArmed;

    /// <summary>
    /// 帧间隔（毫秒）。照上游：原版是**vblank 对齐**（`D3DKMTWaitForVerticalBlankEvent` + `Sleep(2)`），
    /// 拿不到 vblank 时退到 `Sleep(15)`。这里取 16ms（≈60Hz）而不是 8ms：
    ///
    /// 同一段 360ms 的动画，8ms 要切 45 帧、每帧位移只有 2~5 单位，而 Windows 的经典控件
    /// （EDIT / ListBox / 老 listview）是 `delta / 120` 的**整数除法**，小于 120 的全丢 ——
    /// 帧切得越细，丢得越干净，用户看到的就是"滚轮没反应"。16ms 把每帧位移做大一倍，
    /// 再叠加 OnWheel 里的"经典控件直接放行"，才不会出现"平滑了但滚不动"。
    ///
    /// ★ 2026-12-03：16 从"硬编码"变成**上限**。真正的帧间隔按显示器刷新率算
    /// （见 <see cref="FrameIntervalNow"/>）：60Hz → 16ms（与以前完全一致），
    /// 120/144/165Hz → 8/7/6ms。以前统一 16ms，在 144Hz 屏上一段 360ms 的动画
    /// 只能切 22 帧，肉眼是"台阶"而不是"滑动" —— 这才是高刷屏上"不够丝滑"的真原因。
    /// 下限 6ms：再快就既超出刷新率、又把每帧位移压到经典控件的整数除法会丢的量级。
    ///
    /// ★ 2026-12-15：数值与 clamp 规则搬进 <see cref="FrameClock.IntervalForHz"/>
    /// （纯函数，自检逐格钉住），这里只留别名，免得两处各写一套 clamp 又慢慢跑偏。
    /// 真正的"丝滑"还差一层：**节拍相位**。帧间隔对了只保证"每帧一样长"，
    /// 不保证"每帧落在 vblank 之后" —— 见 <see cref="AlignFramePhase"/>。
    /// </summary>
    private const int FrameIntervalMs = FrameClock.MaxIntervalMs;      // 上限（60Hz）
    private const int FrameIntervalMinMs = FrameClock.MinIntervalMs;   // 下限（≈165Hz）

    private int _frameInterval = FrameIntervalMs;
    private long _frameIntervalProbedAt;

    /// <summary>
    /// 观测到的一次 vblank 时刻（毫秒，`ScrollClock` 基准）。只用来算相位（模帧间隔的余数），
    /// 绝对值本身没有意义。
    /// </summary>
    private long _vblankPhase;

    /// <summary>上次观测相位的时刻。0 = 还没观测过。带 TTL：换显示器/改刷新率之后要重测。</summary>
    private long _vblankPhaseAt;

    /// <summary>相位观测成功过（合成器在）。false = 自由跑，别再去撞 DwmFlush。</summary>
    private bool _vblankPhaseValid;

    /// <summary>这一段动画已经试过相位对齐了（成功失败都算，一段只试一次）。</summary>
    private bool _phaseAligned;


    // ---- 正在跑的动画（全部在 _gate 里改）----
    private readonly List<ScrollPulse> _pulses = new();
    private bool _horizontal;
    private double _scale = 4;
    private long _nextFrameTick;

    // ---- 加速 ----
    private long _lastWheelTick;

    /// <summary>
    /// 不足一像素的零头，攒到下一格。只在钩子线程上改（<see cref="OnWheel"/> 是唯一写点）。
    /// 恒在 ±0.5 之间，所以不会出现"多滚一格"这种可见副作用。
    /// </summary>
    private double _pixelCarry;

    private long _smoothCount;
    private long _sentPixels;

    /* ---- 诊断计数：为什么没平滑 ----
     * 滚轮是整机最高频的事件之一，不能每次都写日志（会拖垮钩子、还可能被系统摘钩）。
     * 这里只累加计数，由 --scroll-probe / 设置页状态行按需读取。 */
    private long _rejectedInjected;
    private long _rejectedDisabled;
    private long _rejectedBinding;
    private long _rejectedRule;
    private long _rejectedTouchpad;

    /// <summary>因为"注不进去"而放行的格数（见 OnWheel 里 InjectionBlocked 那一段）。</summary>
    private long _rejectedBlocked;

    /// <summary>注入被挡而放行的次数。它一涨就说明"滚了不动"不是设置问题，是注入被拦了。</summary>
    public long RejectedBlocked => Interlocked.Read(ref _rejectedBlocked);

    /* ── 回声校验（见 EchoLooksDead / NoteSwallow）──────────────────
     * 钩子是唯一能证明"注进去的滚轮真的到了"的证人，所以让它计数、这里比对。
     *
     * 和上一版最大的差别：**没有 static、没有时间窗、没有递增退避**。
     * 上游（SmoothScroll）里根本不存在"停接管 30 秒"这种状态 —— 它只在
     * 这一格判断"能不能做"，做不了就原样放行。上一版把状态做成 static + 30s→5min，
     * 结果一次误判（驱动清掉 dwExtraInfo、远程桌面、宿主通道丢回响）就让平滑
     * 消失好几分钟，探针和多实例还互相污染。现在只记"接下来 N 格不接管"，
     * 用格数而不是秒数表达，事件一恢复就自然回正。 */
    internal Func<long>? InjectedEcho { get; set; }

    private long _lastEcho;      // 上次看到的回响累计数
    private long _pendingSince;  // 开始等回响的时刻（TickCount64）；0 = 没在等
    private long _swallowWithoutEcho;

    /// <summary>吞了却等不到回响的次数（诊断用）。</summary>
    public long SwallowWithoutEcho => Interlocked.Read(ref _swallowWithoutEcho);

    /// <summary>
    /// 接下来还有几格不接管（回声判死后的冷却，按格数计）。
    ///
    /// ★ 2026-12-15：**两颗线程都在碰它** —— `OnWheel`（低级鼠标钩子线程）读-改-写减一，
    /// `Send`（帧定时器线程）在注入失败时覆盖成冷却值。以前它是普通 `int`：
    /// 写侧的赋值可能对读侧不可见、读侧的 `--` 会把刚设的冷却值吃掉，
    /// 而这个字段是"注入失败时别再吞滚轮"的**唯一**保护 —— 丢了它就继续吞、继续
    /// 一像素不注入，用户看到的是"滚轮完全没反应"。所以统一走 Volatile/Interlocked。
    /// （不加 `volatile` 关键字：与 Interlocked 混用会触发 CS0420，语义也重复。）
    /// </summary>
    private int _passNotches;

    /// <summary>F05 接线探针：EchoCooldown 分支"减成负数后尝试清 0"的次数（只增，自检读）。</summary>
    private int _cooldownClearAttempts;
    internal int CooldownClearAttemptsForTest => Volatile.Read(ref _cooldownClearAttempts);

    /// <summary>
    /// F05 判据：回声冷却递减后允许清 0 的条件。
    /// 只有"减出来的就是负数，而且此刻槽里仍是这个负数"才允许清 0；
    /// 槽里已经是别的值（Send/ EchoDead 写入的冷却）就绝不能动它。
    /// </summary>
    internal static bool CooldownClearAllowed(int observedValue, int leftNotches)
        => leftNotches < 0 && observedValue == leftNotches;


    /// <summary>
    /// 多久看不到注入回响就判定"注了也不响"。150ms 是**故意压短**的：
    /// 健康链路第一帧就在 8~16ms 内进队列，150ms 已经是十帧左右；
    /// 而连滚时两格之间通常 60~120ms，压到 150 才能在**同一次连滚里**就放行。
    /// </summary>
    private const int EchoDeadlineMs = 150;

    /// <summary>判死之后放行几格再重新试探。3 格 ≈ 一次连滚的长度，够短不难受。</summary>
    private const int EchoCoolOffNotches = WheelGate.EchoCoolOffNotches;

    /* ── 目标窗口解析（按 HWND 缓存，照上游 FUN_140069ba0） ──────────
     * 上游不是查前台窗口，而是 `GetCursorPos + WindowFromPoint`：Win10 起默认
     * "悬停滚动非活动窗口"，滚轮去的是**指针下**那个窗口，不是前台那个。
     * 解析结果按 HWND 缓存，句柄不变就不重新 OpenProcess。
     *
     * ★ 2026-12-03：**程序路径的解析搬出钩子回调**（S1）。
     *
     * 换窗口后的第一格滚轮，以前要在回调里走完
     * `GetAncestor` + `GetWindowThreadProcessId` + `OpenProcess` + `QueryFullProcessImageNameW`。
     * 上游 SmoothScroll 也是这么干的，而这是它自己最明确的一处性能风险
     * （反编译 FUN_14005bc60 里唯一会碰内核的路径）。低级钩子回调超过
     * `LowLevelHooksTimeout`（默认 300ms）就会被系统静默摘钩 —— 为了一个
     * 只在换窗口时才会走的分支冒这个风险不值得。
     *
     * 现在：类名（`GetClassName`，不跨进程、微秒级）照旧就地取；
     * 程序路径交给线程池异步解析，结果进 `AppPathByHwnd`。
     * 解析没完成的那一格**原样放行**（fail-open），下一格就有答案了 ——
     * 换窗口后的第一格不平滑，比"整台机器滚一格卡一下"划算得多。 */
    private static IntPtr _targetHwnd;
    private static string _targetClass = "";
    private static string _targetApp = "";
    /// <summary>false = 程序路径还没解析出来（见上面那段）。</summary>
    private static bool _targetAppReady;

    /* 目标程序的三个**预计算匹配键**，跟着 _targetApp 一起在换窗口时算一遍
     * （见 SetTargetApp）。为什么不在这里算：`Path.GetFullPath` /
     * `GetFileNameWithoutExtension` / `ToLowerInvariant` 都是分配，
     * 而例外表要**每格滚轮**查一次 —— 钩子回调里不能有分配。
     * 它们和 _targetApp 一样是 static，是为了与既有的目标缓存保持一致
     * （四个 static 一起被 ApplySettingsCore 重置）。 */
    private static string _targetAppFull = "";
    private static string _targetAppStem = "";
    private static string _targetAppRoot = "";

    /// <summary>HWND → 程序完整路径。异步解析写、钩子线程读。</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<IntPtr, string> AppPathByHwnd = new();

    /// <summary>正在解析的 HWND（去重，避免连滚十几格排十几个工作项）。</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<IntPtr, byte> AppResolving = new();

    /* ── 规则快照 ─────────────────────────────────────────────
     * 以前每格 `rules.ToArray()` —— 钩子回调里每格一次分配，GC 一抖就顶到摘钩线。
     * 现在只在设置变更时重建一次（见 ApplySettings）。
     *
     * 快照里存的是**预计算好的匹配键**（RuleKey），不是 ScrollAppRule 本身：
     * 判定要用的全路径/主干/安装目录全在建快照时算完，钩子线程上只剩
     * `string.Equals` —— 与上游 FUN_14005bc60 在回调里做的那点活等价。 */
    private RuleKey[] _ruleSnapshot = Array.Empty<RuleKey>();

    /// <summary>诊断：被判定为"本程序自己注入"而放行的次数。</summary>
    public long RejectedInjected => Interlocked.Read(ref _rejectedInjected);
    public long RejectedDisabled => Interlocked.Read(ref _rejectedDisabled);
    public long RejectedBinding => Interlocked.Read(ref _rejectedBinding);
    public long RejectedRule => Interlocked.Read(ref _rejectedRule);
    public long RejectedTouchpad => Interlocked.Read(ref _rejectedTouchpad);

    public SmoothScrollService(Func<AppSettings> settings) => _settings = settings;

    /// <summary>
    /// 问一句"这个方向、这个轴向的滚轮是不是被用户的触发键绑定占着"。
    /// 命中就不平滑 —— 否则注入事件带着标记回来，绑定再也收不到真滚轮，
    /// 表现是"开了平滑滚动之后 Caps+Alt+滚轮 失灵"。
    ///
    /// ★ v1.9.43：参数从"方向"变成"方向 + 是否横向"。横向的触发组合名是
    /// <c>caps_lalt_wheelLeft/Right</c>，以前拿横向的符号去问竖向的组合名，
    /// 于是 Caps+Alt+横拨 的绑定被平滑静默吞掉。
    /// </summary>
    public Func<int, bool, bool>? WheelBindingHeld { get; set; }

    public bool Installed => _hook != null;

    /// <summary>
    /// 全局暂停（标题栏的「暂停」按钮）。
    ///
    /// 和"关掉平滑滚动"不是一回事：暂停不改用户的设置，只是因为整个软件被按了
    /// 暂停，滚轮就该原样交给系统。恢复时这面旗子落回去，设置照旧生效。
    /// </summary>
    private volatile bool _suspended;
    public bool Suspended
    {
        get => _suspended;
        set
        {
            if (_suspended == value) return;
            _suspended = value;
            if (!value) return;

            /* 正在缓动的那几段立刻停手：暂停之后还在替用户滚屏幕很奇怪。
             * 和"关开关"不同，这里**不补发余量** —— 用户按暂停就是要立刻停住。 */
            lock (_gate)
            {
                _pulses.Clear();
                StopTimerLocked();
            }
        }
    }

    /// <summary>
    /// 仅供自检：替换真正的注入口。
    /// 否则一跑自检就会真的滚一下桌面 —— 那种"测试通过但桌面被滚跑了"的行为
    /// 和 InputSender.SenderForTest 是同一个道理。
    /// </summary>
    internal static Action<int, bool>? SendForTest { get; set; }

    /// <summary>已接管的滚轮事件数（界面状态行用）。</summary>
    public long SmoothCount => Interlocked.Read(ref _smoothCount);

    /// <summary>已经注入出去的像素总量（绝对值，自检与调试用）。</summary>
    public long SentPixels => Interlocked.Read(ref _sentPixels);

    public void Attach(KeyboardHook? hook)
    {
        if (hook == null || ReferenceEquals(_hook, hook)) return;
        /* G5（2026-12-03）：换钩子时先把旧的退订掉。
         * 以前只改 `_hook` 字段、不退订 —— 手势服务把自建钩子换成引擎钩子之后，
         * 旧的（已 Dispose）对象上还挂着 OnWheel，等于一个不回收的引用；
         * 更糟的是如果旧钩子还活着，一次滚轮会被处理两遍。 */
        if (_hook != null)
        {
            try { _hook.ScrollWheelEvent -= OnWheel; } catch { }
        }
        _hook = hook;
        hook.ScrollWheelEvent -= OnWheel;
        hook.ScrollWheelEvent += OnWheel;
    }

    /// <summary>设置变更后调用：重建例外表快照；关掉开关时把没滚完的余量补完再停。</summary>
    public void ApplySettings()
    {
        ApplySettingsCore();
        if (_settings().Scroll?.Enabled != false) return;
        lock (_gate) FlushLocked();
    }

    /// <summary>
    /// 钩子入口。返回 true = 这次滚轮已经被接管，钩子要吞掉原事件。
    /// </summary>
    public bool OnWheel(int delta, bool injected, bool horizontal)
    {
        bool Pass(string why)
        {
            Trace(why, delta);
            return false;
        }

        /* ── 第 0 段：连设置都不用读的两条闸 ──────────────────────────
         *
         * 判定本身搬进了 WheelGate（纯函数，15 条分支逐条可断言），
         * 这里只负责**把观测值喂进去**和**处理两条带副作用的分支**。
         *
         * 以前这一段是 150 行里散着的 `if (...) { Interlocked.Increment(...); return Pass(...); }`，
         * 顺序只写在注释里 —— 注释里那句"回声冷却必须放在绑定判定之前"只要被一次
         * 无关重排打乱，代码照样编译照样跑，只是变成"吞了不滚"（比不平滑严重得多）。
         * 现在顺序是函数的**分行**，自检按"更低优先级的闸全开、只看一票否决"的表逐条钉住。
         *
         * ★ 为什么「注入的滚轮」必须走在 `_settings()` 之前：自回响每帧一次，
         *   60/144/165Hz 就是每秒几十到一百多次。读设置在正常情况下只是一次字段取值，
         *   但它是**可配置的**（多用户/漫游配置下可能变贵），不该被自回响高频踩。
         *   `WheelGate.EvaluatePre` 与 `EvaluateCheap` 分成两段，就是为了让这个前提
         *   由函数签名表达出来，而不是靠这里的一行注释维持。 */
        var pre = WheelGate.EvaluatePre(new WheelInput
        {
            Delta = delta,
            Injected = injected,
            Horizontal = horizontal,
        });
        if (pre.Kind == WheelVerdictKind.Pass)
        {
            BumpReject(pre.Branch);
            return Pass(pre.Reason);
        }

        AppSettings settings;
        try { settings = _settings(); } catch { return Pass("读设置失败"); }

        var o = settings.Scroll ?? new ScrollOptions();

        var cheap = WheelGate.EvaluateCheap(new WheelInput
        {
            Delta = delta,
            Horizontal = horizontal,
            Suspended = Suspended,
            Enabled = o.Enabled,
            InjectionBlocked = InputSender.InjectionBlocked,
            WheelInjectBlocked = InputSender.WheelInjectionBlocked,
            SendingMuted = InputSender.SendingMuted,
            NotchesLeft = Volatile.Read(ref _passNotches),
            EchoDead = EchoLooksDead(),
            BindingHeld = WheelBindingHeld,
        });

        if (cheap.Kind == WheelVerdictKind.Pass)
        {
            /* 这两条分支改的是**冷却状态机**，不是判定：
             * · 冷却中 → 消耗一格（并夹到 0，避免连滚之后留下负数）；
             * · 刚判死 → 给冷却装填格数。
             * 副作用必须在这里生效且有先后顺序 —— 放行之后，下一格还要看到新状态。 */
            switch (cheap.Branch)
            {
                case WheelBranch.EchoCooldown:
                {
                    int leftNotches = Interlocked.Decrement(ref _passNotches);
                    if (leftNotches < 0)
                    {
                        /* F05：只清"我自己减出来的那个负数"。
                         * 原来这里无条件 Exchange(0)：只要 Send()（帧线程，lock(SendGate) 内）或
                         * EchoDead 分支恰好在 Decrement 与 Exchange 之间写入 EchoCoolOffNotches，
                         * 冷却就被抹成 0 —— 而 Send() 写冷却的原因正是"注入一直失败"，
                         * 抹掉 = 坏环境里回响连发、滚轮炸裂。CAS 在槽值已被别人改过时直接失败，什么都不动。 */
                        Interlocked.Increment(ref _cooldownClearAttempts);
                        Interlocked.CompareExchange(ref _passNotches, 0, leftNotches);
                    }
                    break;
                }
                case WheelBranch.EchoDead:
                    Interlocked.Exchange(ref _passNotches, EchoCoolOffNotches);
                    break;
            }

            BumpReject(cheap.Branch);
            return Pass(cheap.Reason);
        }

        /* 目标窗口取**指针下**那个（上游 GetCursorPos + WindowFromPoint）。
         * Win10 起默认"悬停滚动非活动窗口"，滚轮是给指针下那个窗口的，
         * 不是给前台那个 —— 以前按前台判规则，双窗口下会套错程序例外。 */
        ResolveTarget();
        string app = _targetApp;

        /* 程序路径是**异步**解析的（S1：回调里绝不 OpenProcess），所以换窗口后的
         * 第一格 `app` 还是空串。这里**按"没有程序例外"处理**、照常平滑 ——
         * 与改造前逐字一致：`IsSystemProgram("")` 是 false、规则表也查不到，
         * 走的就是最普通的那条路。真正的 System32 闸在第二格起生效。
         *
         * 为什么不在这里 fail-open 放行：那样"换窗口后的第一格永远不平滑"，
         * 而经典控件那道闸（类名，不跨进程）本来就已经在回调里挡着了。 */

        var rule = FindRuleCached(settings.ScrollApps, app);

        /* ── 后半段：解析出目标窗口之后才能做的闸 ────────────────────
         * 顺序：System32 → 经典控件 → 程序例外禁用 → Ctrl/Alt → 触摸板 →
         *        Shift 转横向 → 横向关着。见 WheelGate.EvaluateTarget。 */
        var target = WheelGate.EvaluateTarget(new WheelInput
        {
            Delta = delta,
            Horizontal = horizontal,
            AppIsSystem = IsSystemProgram(app),
            ClassIsClassic = IsClassicScrollControl(_targetClass),
            RuleDisabled = rule is { Enabled: false },
            CtrlOrAltDown = IsDown(VK.Control) || IsDown(VK.Menu),
            /* 只在竖向时问 Shift：横向滚轮根本不用它，而这是一次系统调用。 */
            ShiftDown = !horizontal && IsDown(VK.Shift),
            IgnoreTouchpad = o.IgnoreTouchpad,
            HorizontalEnabled = o.Horizontal,
            HorizontalShift = o.HorizontalShift,
        });

        if (target.Kind == WheelVerdictKind.Pass)
        {
            BumpReject(target.Branch);
            /* 命中的规则本身要带上：用户报"禁了还在平滑"时，日志得能直接看出
             * 命中的是哪一条、目标程序是哪个 —— 否则只能靠猜（见 RuleMatches）。 */
            string why = target.Branch switch
            {
                WheelBranch.SystemProgram => target.Reason + "：" + app,
                WheelBranch.ClassicControl => target.Reason + "：" + _targetClass,
                WheelBranch.RuleDisabled => rule == null
                    ? target.Reason
                    : target.Reason + "：" + app + "（规则 " + rule.AppPath + "）",
                _ => target.Reason,
            };
            return Pass(why);
        }

        /* Shift+滚轮 = 横向。Windows 的惯例是"上滚 = 往左"，
         * 所以换算成横向时 delta 已经取反（见 EvaluateTarget）。 */
        if (target.FlipHorizontal) horizontal = true;
        delta = target.Delta;

        double step = rule?.StepSize ?? o.StepSize;
        double duration = rule?.AnimationTime ?? o.AnimationTime;
        double scale = o.PulseScale;

        /* 加速：按"两次滚轮隔了多久"算一个连续倍数，不记忆状态。
         * 详情见 ScrollMath.AccelerationFactor —— 原版就是这么算的，
         * 阶跃式的"每快一格 +0.5 倍"在连滚松手时会突然窜一下。 */
        long now = ScrollClock.NowMs;
        double gap = now - _lastWheelTick;
        _lastWheelTick = now;
        double accel = o.Acceleration ? ScrollMath.AccelerationFactor(gap, o.AccelerationDelta, o.AccelerationMax) : 1;

        double pixels = ScrollMath.PixelsFor(delta, step, accel, o.Reverse);
        if (Math.Abs(pixels) < 0.01) return Pass("算出来是 0");

        /* 换算出来的像素不一定是整数：步长允许写成 137.5（界面是 double.TryParse），
         * 加速倍数更是小数。每格都四舍五入的话，误差会朝同一个方向累积
         * （连滚一百格能差出去几十像素），这里把不足一像素的零头攒到下一格。 */
        int whole = TakeWholePixels(pixels, ref _pixelCarry);
        if (whole != 0)
        {
            Enqueue(whole, horizontal, duration, scale);
        }
        else
        {
            /* 这一格凑不出整像素（步长很小 / 加速倍数是小数）：**别吞**。
             * 吞掉却不排动画 = 用户滚了一格、屏幕上什么都没动；连滚时这种格子
             * 一多，表现就是"滚轮失效"。队列里还有没跑完的段才算安全 ——
             * 那一格会在下一帧补上。 */
            lock (_gate)
            {
                if (_pulses.Count == 0)
                {
                    Interlocked.Increment(ref _rejectedBlocked);
                    return Pass("这一格凑不出整像素");
                }
            }
        }

        /* 只记第一次：滚轮是高频事件，每次写日志会拖慢钩子（还可能被系统摘钩）。
         * 有这一行，"开了没效果"到底是没接管、还是注入了没反应，一眼能分清。 */
        if (Interlocked.Increment(ref _smoothCount) == 1)
            CoreLog.Info($"[平滑滚动] 首次接管滚轮：delta={delta} 目标={whole}px 时长={duration:0}ms 加速度={accel:0.##} 前台={app}");

        NoteSwallow();
        return true;
    }

    /// <summary>
    /// 按"哪条分支"记诊断计数。归属真值在 <see cref="WheelGate.BucketOf"/>（纯函数、可断言）——
    /// 这里只是把桶名翻成一个 <c>Interlocked.Increment</c>。
    ///
    /// 为什么值得单独一个方法：以前 15 条分支各自写 `Interlocked.Increment(ref _rejectedXxx)`，
    /// 于是"哪两条共用同一个桶"完全看不出来（`InjectionBlocked` 与 `SendingMuted` 是同一个桶，
    /// `ZeroDelta` 根本不记账）。把归属提成纯函数之后，这两种情况变成了断言。
    /// </summary>
    private void BumpReject(WheelBranch branch)
    {
        switch (WheelGate.BucketOf(branch))
        {
            case WheelCounter.Injected: Interlocked.Increment(ref _rejectedInjected); break;
            case WheelCounter.Disabled: Interlocked.Increment(ref _rejectedDisabled); break;
            case WheelCounter.Blocked: Interlocked.Increment(ref _rejectedBlocked); break;
            case WheelCounter.Binding: Interlocked.Increment(ref _rejectedBinding); break;
            case WheelCounter.Rule: Interlocked.Increment(ref _rejectedRule); break;
            case WheelCounter.Touchpad: Interlocked.Increment(ref _rejectedTouchpad); break;
        }
    }

    /// <summary>
    /// 吞掉一格之前/之后各问一次的问题：**自己注进去的滚轮有没有回到钩子上**。
    ///
    /// 为什么要有这一条（用户 2026-11-24 报"滚轮失效"）：前面那几条 fail-open
    /// 都只看 `SendInput` 的返回值，可真正要命的是"返回成功、事件却没到"的那一类：
    ///   · 管理员模式把事件下沉给钩子宿主，宿主没接住（TryForwardToRelay 只保证送出去）；
    ///   · 各种过滤驱动把注入吃掉，条数照旧；
    ///   · 钩子宿主→主进程那条通道是**可丢**的，滚轮事件丢了主进程连"要不要接管"都不知道。
    /// 这些情形下每一格都被吞掉、每一格都没反应，而且不会自愈 —— 滚轮就此"死了"。
    ///
    /// 钩子是整个会话里唯一看得见"输入队列里到底有没有东西"的地方，所以让它当证人。
    /// <see cref="EchoDeadlineMs"/> 内没有回响就退化成原生滚动。
    ///
    /// 判定必须放在**吞之前**（<see cref="EchoLooksDead"/>），不能在吞之后：
    /// 用户滚两格就停手时，"吞完再判"永远轮不到 —— 而他看到的是滚轮一点反应都没有。
    /// 吞之后的 <see cref="NoteSwallow"/> 只负责记下"该看到回响了"。
    /// </summary>
    private bool EchoLooksDead()
    {
        Func<long>? echo = InjectedEcho;
        if (echo == null) return false;

        long since = Volatile.Read(ref _pendingSince);
        if (since == 0) return false;
        if (Environment.TickCount64 - since < EchoDeadlineMs) return false;

        long seen;
        try { seen = echo(); } catch { return false; }
        if (seen < 0) return false;

        if (seen != Interlocked.Read(ref _lastEcho))
        {
            /* 迟到的回响总比没有好：链路是活的，清干净继续接管。 */
            Interlocked.Exchange(ref _lastEcho, seen);
            Volatile.Write(ref _pendingSince, 0);
            return false;
        }

        /* 判死：这一格不吞，并冷却若干**格**（不是若干秒）。
         * 上游连这个状态都没有，只在"这一格能不能做"上判断；我们保留一条**有界**的
         * 冷却，是因为注入侧还可能被 UIPI / 下沉通道静默吃掉 —— 但不能像上一版那样
         * 一停就是 30 秒到 5 分钟，那等于把"平滑"整个关掉。 */
        Volatile.Write(ref _pendingSince, 0);
        Interlocked.Increment(ref _swallowWithoutEcho);
        return true;
    }

    /// <summary>吞下一格之后记一笔：从现在开始等回响（<see cref="EchoLooksDead"/> 会看它）。</summary>
    private void NoteSwallow()
    {
        Func<long>? echo = InjectedEcho;
        if (echo == null) return;

        long seen;
        try { seen = echo(); } catch { return; }
        if (seen < 0) return;

        if (seen != Interlocked.Read(ref _lastEcho))
        {
            /* 有回响：注入链路是活的。 */
            Interlocked.Exchange(ref _lastEcho, seen);
            Volatile.Write(ref _pendingSince, 0);
            Interlocked.Exchange(ref _passNotches, 0);
        }
        else if (Volatile.Read(ref _pendingSince) == 0)
        {
            Volatile.Write(ref _pendingSince, Environment.TickCount64);
        }
    }

    /* ── 目标窗口与四道闸（照上游） ────────────────────────────── */

    /// <summary>
    /// 解析**指针下**那个窗口的类名与所属程序，按 HWND 缓存。
    /// 上游 FUN_140069ba0 就是这么做的：HWND 不变不重新 OpenProcess。
    /// </summary>
    private void ResolveTarget()
    {
        /* 自检必须能给定"目标窗口"，否则用例结果取决于跑自检时鼠标停在哪 ——
         * 停在记事本上就会被 System32 闸放行，用例随机红。 */
        var spy = TargetForTest?.Invoke() ?? DefaultTargetForTest;
        if (spy is { } target)
        {
            _targetClass = target.Class;
            SetTargetApp(target.App);
            _targetAppReady = true;
            _targetHwnd = new IntPtr(1);
            return;
        }

        IntPtr hwnd = IntPtr.Zero;
        try
        {
            if (NativeMethods.GetCursorPos(out var pt)) hwnd = NativeMethods.WindowFromPoint(pt);
        }
        catch { /* 拿不到就按"没有目标"处理，后面所有闸都会放行 */ }

        if (hwnd != _targetHwnd || _targetClass.Length == 0)
        {
            _targetHwnd = hwnd;
            /* 类名不跨进程，就地取；程序路径要 OpenProcess，交给后台（见字段区注释）。 */
            _targetClass = ClassOf(hwnd);
            SetTargetApp("");
            _targetAppReady = false;
        }

        if (_targetAppReady) return;

        if (hwnd == IntPtr.Zero)
        {
            /* 指针底下什么都没有（桌面空白）：没有程序例外可言，直接算已知。 */
            SetTargetApp("");
            _targetAppReady = true;
            return;
        }

        if (AppPathByHwnd.TryGetValue(hwnd, out string? cached))
        {
            SetTargetApp(cached);
            _targetAppReady = true;
            return;
        }

        QueueAppResolve(hwnd);   // 这一格先用"未知"（放行），下一格就有答案
    }

    /// <summary>
    /// 设"指针下那个窗口的程序路径"，并把例外匹配要用的三个键一起算好。
    ///
    /// 为什么必须走这一个入口：`_targetApp` 有 5 个赋值点，任何一个漏了派生键，
    /// 例外表就会"有时候生效有时候不"。派生键只在**换窗口**时算一次
    /// （同一个路径直接返回），不在每格滚轮上算 —— 路径解析是唯一允许分配的地方，
    /// 而它已经在上面被搬出钩子热路径了。
    /// </summary>
    private static void SetTargetApp(string? app)
    {
        string next = app ?? "";
        if (string.Equals(next, _targetApp, StringComparison.Ordinal)) return;

        _targetApp = next;
        _targetAppFull = FullPathOf(next);
        _targetAppStem = StemOf(next);
        _targetAppRoot = InstallRootOf(next);
    }

    /// <summary>
    /// 线程池上解析"窗口 → 程序完整路径"，结果进 <see cref="AppPathByHwnd"/>。
    ///
    /// 用 `UnsafeQueueUserWorkItem` 而不是 `Task.Run`：这里不需要流动执行上下文，
    /// 也不需要同步上下文 —— 少一次捕获就是少一次分配，而它会在每次换窗口时触发。
    /// </summary>
    private static void QueueAppResolve(IntPtr hwnd)
    {
        if (!AppResolving.TryAdd(hwnd, 0)) return;
        try
        {
            System.Threading.ThreadPool.UnsafeQueueUserWorkItem(static state =>
            {
                IntPtr w = (IntPtr)state!;
                try
                {
                    /* 程序路径要从**根窗口**取：WindowFromPoint 给的是最深的子窗口，
                     * 子窗口的 pid 与根窗口一致，但 GetAncestor 更稳（有的控件是跨进程的）。 */
                    IntPtr root = NativeMethods.GetAncestor(w, 2 /* GA_ROOT */);
                    if (root == IntPtr.Zero) root = w;
                    uint pid = NativeMethods.GetWindowThreadProcessId(root, out _);
                    string app = WindowService.GetProcessPath(pid) ?? "";
                    if (AppPathByHwnd.Count > 512) AppPathByHwnd.Clear();   // 简单上限，够了
                    AppPathByHwnd[w] = app;
                }
                catch { }
                finally
                {
                    AppResolving.TryRemove(w, out _);
                }
            }, hwnd);
        }
        catch
        {
            AppResolving.TryRemove(hwnd, out _);
        }
    }

    /// <summary>仅供自检：给定目标窗口的类名/程序路径，跳过真实 HWND 解析。</summary>
    internal Func<(string Class, string App)>? TargetForTest { get; set; }

    /// <summary>仅供自检：全局默认的目标窗口（用例里每处 new 都要配一遍太啰嗦）。</summary>
    internal static (string Class, string App)? DefaultTargetForTest { get; set; }

    /// <summary>仅供自检：替代 InputSender.IsPhysicallyDown（否则按住 Ctrl 跑自检就全红）。</summary>
    internal Func<int, bool>? IsKeyDownForTest { get; set; }

    /// <summary>仅供自检：同上，全局默认。</summary>
    internal static Func<int, bool>? DefaultIsKeyDownForTest { get; set; }

    private bool IsDown(int vk)
        => IsKeyDownForTest is { } t ? t(vk)
         : DefaultIsKeyDownForTest is { } d ? d(vk)
         /* 用钩子记的**物理**状态，不用 GetAsyncKeyState：别的程序注射的 Ctrl/Alt
          * 会被后者算成"按着"（现场就有一个 QSELF 工具在狂发 Ctrl+C），
          * 那样"Ctrl+滚轮放行"就会时真时假 = "滚轮有时候失效"。 */
         : _hook is { } h ? h.IsPhysicalModifierDown(vk)
         : InputSender.IsPhysicallyDown(vk);

    private static string ClassOf(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return "";
        try
        {
            var sb = new System.Text.StringBuilder(64);
            int n = NativeMethods.GetClassName(hwnd, sb, sb.Capacity);
            return n > 0 ? sb.ToString(0, n) : "";
        }
        catch { return ""; }
    }

    /// <summary>
    /// 上游那条硬闸：`%System32%` 下的程序一律不平滑。
    /// 它们是经典控件（记事本 / 控制台 / 资源管理器的一部分面板），注入的
    /// &lt;120 单位会被 `delta / 120` 的整数除法丢掉 —— 那正是"滚轮失效"。
    ///
    /// ★ 2026-12-15：`SysWOW64` 一起排除。64 位 Windows 上的 32 位程序
    /// （32 位记事本 / 注册表编辑器 / 32 位控制台）全在 `%SystemRoot%\SysWOW64\`
    /// 下，它们用的是同一批经典控件 —— 漏了这一段，那些窗口就会被"吞掉 + 注入
    /// &lt;120 delta"，表现同样是滚不动。
    /// </summary>
    internal static bool IsSystemProgram(string? appPath)
    {
        if (string.IsNullOrEmpty(appPath)) return false;
        return appPath!.IndexOf(@"\Windows\System32\", StringComparison.OrdinalIgnoreCase) >= 0
            || appPath.IndexOf(@"\Windows\SysWOW64\", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    /// <summary>
    /// 经典滚动控件：吃 `delta/120` 整数除法，注入小 delta 等于没滚。
    /// 上游没有这个名单（靠 System32 排除间接覆盖），第三方程序里的同名控件
    /// 照样会中招，所以单独列出来。
    /// </summary>
    internal static bool IsClassicScrollControl(string? className)
    {
        if (string.IsNullOrEmpty(className)) return false;
        switch (className)
        {
            case "Edit":
            case "RichEdit":
            case "RichEdit20A":
            case "RichEdit20W":
            case "RichEdit50W":
            case "RichEditD2DPT":
            case "ListBox":
            case "ComboBox":
            case "ComboBoxL":
            case "ScrollBar":
            case "SysListView32":
            case "SysTreeView32":
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// 这一格 delta 像不像"鼠标在滚一格"。
    ///
    /// 上游口径（伪代码 FUN_14005bc60）：`|delta| &lt; 0x32` 直接放行；
    /// 并且只对 120（一格）或 100 的整数倍做平滑 —— 触摸板/精密滚轮发的是
    /// 1~30 这种连续小量，60/30 这种半格 delta 多来自远程桌面或特殊驱动。
    /// 差别：上游要求"最近三次都是 120/100 倍数"才动，我们**单格**就判 ——
    /// 否则每一段连滚的头三格都会漏给系统，手感更差（这是有意偏离，写在注释里）。
    /// </summary>
    internal static bool LooksLikeNotchDelta(int delta) => WheelGate.LooksLikeNotchDelta(delta);

    private void ApplySettingsCore()
    {
        /* 快照只在设置变更时重建：钩子回调里再也不能出现 ToArray 分配。
         * 匹配要用的键（全路径/主干/安装目录）也在这里一次算完 —— 见 RuleKey。 */
        var rules = _settings().ScrollApps;
        _ruleSnapshot = RuleSnapshotOf(rules);
        _targetHwnd = IntPtr.Zero;      // 例外表变了，缓存的解析结果也可能过期
        _targetClass = "";
        SetTargetApp("");
        _targetAppReady = false;
        AppPathByHwnd.Clear();
    }

    /// <summary>
    /// 在快照上找这个程序的例外（钩子线程上跑，**无分配**）。
    ///
    /// 以前这里是唯一的生产判据，但它用的是 `GestureTriggerMap.SameApp`（只比裸名主干），
    /// 而账面上"正确"的那一份（当时的 `FindRule` → 已删的 `SameAppOrFamily`，带 WPS 套件同安装目录判定）
    /// 只有自检在调 —— 于是 2026-11-26 报的"禁了 wps.exe，在 et.exe 里照样平滑"
    /// 那条修复**从未在生产路径执行过**，而自检断言的恰是那个死函数，
    /// 9930 条全绿给了它假阴性。现在两份合成一份（见 RuleMatches）。
    /// </summary>
    private ScrollAppRule? FindRuleCached(List<ScrollAppRule>? rules, string app)
    {
        var snapshot = _ruleSnapshot;
        if (snapshot.Length == 0 && rules is { Count: > 0 })
        {
            ApplySettingsCore();
            snapshot = _ruleSnapshot;
        }
        if (snapshot.Length == 0) return null;

        /* 目标侧的三个键在换窗口时就算好了（见 SetTargetApp），这里绝不能重算：
         * `Path.GetFullPath` / `GetFileNameWithoutExtension` 是每格一次的分配。
         * 万一调用方传了个和 `_targetApp` 不同的串（现在没有，但留着不脆），才现算。 */
        string full, stem, root;
        if (ReferenceEquals(app, _targetApp) || string.Equals(app, _targetApp, StringComparison.Ordinal))
        {
            full = _targetAppFull;
            stem = _targetAppStem;
            root = _targetAppRoot;
        }
        else
        {
            full = FullPathOf(app);
            stem = StemOf(app);
            root = InstallRootOf(app);
        }

        for (int i = 0; i < snapshot.Length; i++)
        {
            if (RuleMatches(snapshot[i], full, stem, root)) return snapshot[i].Rule;
        }
        return null;
    }

    /// <summary>把这一格排进动画队列：新开一段，不碰已经在跑的其它段。</summary>
    private void Enqueue(double pixels, bool horizontal, double duration, double scale)
    {
        lock (_gate)
        {
            /* 换轴必须先把另一条轴的余量发完：一次注入只能带一个方向的 delta，
             * 混在一起会把横向位移当纵向发出去。（原版这里是直接把新事件的
             * dwFlags 套到所有段上，横向纵向会串 —— 这点不跟它保持一致。） */
            if (_pulses.Count > 0 && _horizontal != horizontal) FlushLocked();

            _horizontal = horizontal;
            _scale = scale;

            long now = ScrollClock.NowMs;
            ScrollPulses.Add(_pulses, pixels, now, Math.Clamp(duration, 40, 2000));
            StartTimerLocked(now);
        }
    }

    /// <summary>没有在跑的动画就起一段；已经在跑就让它继续按自己的节拍走。</summary>
    private void StartTimerLocked(long now)
    {
        /* ★ 2026-12-04：守卫从「定时器对象建过没有」改成「**表是不是已经排上**」。
         *
         * 原来这里是 `if (_timer != null) return;`。在"每段动画各建一个定时器、跑完
         * Dispose"的旧模型下它是成立的；改成常驻定时器之后它恒为真 ——
         * 于是 `StopTimerLocked` 把表停到 Infinite 之后，**再也没有任何代码把它排回来**：
         * 整个会话里只有第一段动画会滚，之后每一格都被吞掉、队列里堆着脉冲却永不推进。
         * 这不是"偶发不丝滑"，是"平滑滚动失效"（用户报的就是这个）。
         *
         * 现在只有"表确实在跑"才提前返回；否则重排一次。_frameInterval 也顺手重探
         * （`FrameIntervalNow` 自带 10 秒缓存，换显示器/改刷新率之后这里能跟上）。 */
        if (_timerArmed) return;

        _frameInterval = FrameIntervalNow();
        _nextFrameTick = now + _frameInterval;
        /* 每一段动画重新给相位一次机会（换过显示器、刚从远程桌面回来都要重测）。
         * 这里**不**观测：本方法在钩子线程上跑，DwmFlush 最坏要等一整帧 —— 见 Tick。 */
        _phaseAligned = false;
        ScrollClock.RaiseResolution();

        /* 常驻一个定时器，只 `Change` 不重建（2026-12-03）。
         *
         * 以前每段动画都 `new Timer(...)`、跑完 `Dispose()`：一次滚轮就在线程池上
         * 排一次工作项、建一个内核定时器对象、再拆掉。滚轮是整机最高频的事件，
         * 连滚十几格就是十几次建/拆 —— 全是纯开销，而定时器本身没有任何状态。
         *
         * 现在 Timer 跟着服务活：第一次用到时建一个（`Timeout.Infinite` 不自转），
         * 之后只 `Change`。`_pulses.Count == 0` 时 `Change(Infinite)` 停表，
         * 并把 1ms 定时器精度还回去（见 StopTimerLocked）。 */
        if (_timer == null)
        {
            _timer = new Timer(static state => ((SmoothScrollService)state!).Tick(), this,
                Timeout.Infinite, Timeout.Infinite);
        }
        _timer.Change(_frameInterval, Timeout.Infinite);
        _timerArmed = true;
    }

    /// <summary>
    /// 当前显示器刷新率对应的帧间隔（毫秒，clamp 到 <see cref="FrameIntervalMinMs"/>..<see cref="FrameIntervalMs"/>）。
    ///
    /// 只探一次并按"换过显示器"重探：`GetDeviceCaps(VREFRESH)` 是每段动画起手时的
    /// 一次 GDI 调用，放在钩子回调外面（`StartTimerLocked` 由 `Enqueue` 调，仍在钩子线程上，
    /// 所以结果缓存起来，只在第一次或分辨率/主屏变化后才再问一次）。
    /// 拿不到（返回 0/1 = "未知"或"默认"）就按 60Hz。
    ///
    /// ★ 2026-12-15：归一与 clamp 搬进 <see cref="FrameClock.IntervalForHz"/>（纯函数），
    /// 这里只负责"多久问一次 GDI"。以前这段 clamp 写在这里，自检只能整段跳过 GDI 才测得到，
    /// 于是"0 和 1 是哨兵值"这条关键判据一直没被断言过。
    /// </summary>
    private int FrameIntervalNow()
    {
        /* 每 10 秒最多问一次：`StartTimerLocked` 在钩子线程上跑，
         * 而 `GetDC(NULL)` 是一次 GDI 调用 —— 不能每段动画都问。 */
        long now = ScrollClock.NowMs;
        if (_frameIntervalProbedAt != 0 && now - _frameIntervalProbedAt < 10_000)
            return _frameInterval;
        _frameIntervalProbedAt = now == 0 ? 1 : now;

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
        catch { }

        _frameInterval = FrameClock.IntervalForHz(refresh);
        return _frameInterval;
    }

    /// <summary>
    /// 把下一帧对齐到 vblank 相位；拿不到合成器就原样返回自由跑的节拍。
    ///
    /// 只在**每段动画的第一个 Tick** 上试一次（<see cref="_phaseAligned"/>）。
    /// 为什么不在起手时试：`StartTimerLocked` 在钩子线程上，`DwmFlush` 最坏要等一整帧
    /// （16ms），把钩子回调拖住 16ms 是不该付的代价 —— 起手对齐的意义本来就不大，
    /// 用户感知到的“丝滑”取决于**后面几十帧**相位是否稳定，那几十帧全在这里对齐。
    ///
    /// 代价说明：本方法在 `Tick` 的 `_gate` 里被调用，最坏会让并发的 `OnWheel`
    /// 多等一帧。一段动画只发生一次，且 `OnWheel` 只是把脉冲入队、没有实时性要求。
    /// </summary>
    private long AlignFramePhase(long now)
    {
        long stamp = now == 0 ? 1 : now;

        bool stale = _vblankPhaseAt == 0 || now - _vblankPhaseAt >= 10_000;
        if (stale)
        {
            _vblankPhaseAt = stamp;
            _vblankPhaseValid = FrameClock.TryMeasureVblank(out long phase,
                static () => ScrollClock.NowMs);
            if (_vblankPhaseValid) _vblankPhase = phase;
        }

        /* 没合成器（远程桌面、DWM 被关、dwmapi 缺失）：照旧自由跑。
         * 相位错了顶多"慢半拍"，而没有相位就停掉平滑滚动才是真的坏。 */
        return _vblankPhaseValid
            ? FrameClock.AlignTick(stamp, _frameInterval, _vblankPhase)
            : now + _frameInterval;
    }

    private void Tick()
    {
        int delta = 0;
        bool horizontal = false;

        lock (_gate)
        {
            if (_pulses.Count == 0)
            {
                StopTimerLocked();
                return;
            }

            delta = ScrollPulses.Step(_pulses, ScrollClock.NowMs, _scale);
            horizontal = _horizontal;

            if (_pulses.Count == 0)
            {
                /* 全部走完：停表、把系统定时器精度还回去。
                 * 一直提着 1ms 精度会让整机每秒多醒 1000 次，笔记本上很费电。 */
                StopTimerLocked();
            }
            else
            {
                /* 节拍自校正：下一帧排在上一个目标时刻 + 帧间隔，而不是"从现在起 N ms"。
                 * 后者会把每次回调的延迟一路累加（定时器只会晚不会早），
                 * 表现是整体越来越慢、帧间距忽长忽短 —— 这正是"看着在动但就是不丝滑"。
                 * 落后超过一整帧就别补了（连发只会让画面更抖），重新对齐。
                 * 判据本身搬进 FrameClock.CatchUpTarget（纯函数，自检逐格钉住）。 */
                long now = ScrollClock.NowMs;
                _nextFrameTick = FrameClock.CatchUpTarget(_nextFrameTick, now, _frameInterval);

                /* 每段动画的第一个 Tick 试一次 vblank 相位对齐（见 AlignFramePhase 的说明）。
                 * 放在自校正**之后**：对齐只改"目标时刻"，不改"这一步该走多少像素"。 */
                if (!_phaseAligned)
                {
                    _phaseAligned = true;
                    _nextFrameTick = AlignFramePhase(now);
                    now = ScrollClock.NowMs;
                }

                int delay = (int)Math.Max(1, _nextFrameTick - now);
                _timer?.Change(delay, Timeout.Infinite);
            }
        }

        if (delta == 0) return;

        try
        {
            Send(delta, horizontal);
            Interlocked.Add(ref _sentPixels, Math.Abs((long)delta));
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "注入平滑滚动"); }
    }

    /// <summary>把当前所有段剩下的像素一次发完（换轴、关开关、退出时用）。</summary>
    private void FlushLocked()
    {
        if (_pulses.Count == 0) { StopTimerLocked(); return; }

        int rest = ScrollPulses.Rest(_pulses);
        bool horizontal = _horizontal;
        _pulses.Clear();
        StopTimerLocked();

        if (rest == 0) return;
        try { Send(rest, horizontal); }
        catch (Exception ex) { CoreLog.Swallow(ex, "补发平滑滚动余量"); }
    }

    private void Send(int delta, bool horizontal)
    {
        if (delta == 0) return;

        /* 串行化注入：帧线程和钩子线程都可能进来（换轴补发），
         * 两条 delta 交错会让"先横后竖"变成"先竖后横"。 */
        lock (SendGate)
        {
            if (SendForTest is { } spy) { spy(delta, horizontal); return; }
            if (!InputSender.WheelDelta(delta, horizontal))
            {
                /* SendInput 失败最常见的原因是前台窗口权限更高（UIPI）。
                 * 只记第一次：否则每个动画帧都会刷一行，日志会炸。 */
                if (Interlocked.Increment(ref _injectionFailures) == 1)
                    CoreLog.Warn("[平滑滚动] 注入滚轮失败（前台程序权限更高时会被系统拦截），后续同类失败不再记录");
                /* 注不进去就冷却几格：否则物理滚轮被我们吃掉、屏幕上却一像素没动 ——
                 * 用户看到的就是"滚轮彻底失效"，而且每一格都继续被吞。 */
                Interlocked.Exchange(ref _passNotches, EchoCoolOffNotches);
            }
        }
    }

    private static long _injectionFailures;
    public long InjectionFailures => Interlocked.Read(ref _injectionFailures);

    /* 上一版这里有一段 static 的"暂时别接管滚轮"（30 秒 → 5 分钟递增退避）。
     * 它和上游的模型正好相反：上游没有任何跨事件的状态，只回答"这一格能不能做"，
     * 做不了就原样放行。static 还让它跨实例、跨 --scroll-probe 互相污染 ——
     * 一次误判就让平滑消失好几分钟，而且没人知道为什么。
     * 现在只剩 OnWheel 里那个按**格数**的 _passNotches 冷却。 */

    /// <summary>
    /// 仅供自检：把回声校验/冷却的状态清回初始值。
    ///
    /// 现在这些都是**实例**字段（上一版是 static，会跨实例、跨探针互相污染），
    /// 所以自检只要对自己的实例调它就行。
    /// </summary>
    internal void ResetEchoForTest()
    {
        Volatile.Write(ref _pendingSince, 0);
        Interlocked.Exchange(ref _lastEcho, 0);
        Interlocked.Exchange(ref _passNotches, 0);
    }

    /// <summary>仅供自检：读/写回声冷却剩余格数（F05 接线断言要构造"求值后槽被别人改掉"的窗口）。</summary>
    internal int PassNotchesForTest
    {
        get => Volatile.Read(ref _passNotches);
        set => Interlocked.Exchange(ref _passNotches, value);
    }

    /// <summary>
    /// 仅供自检：把一段动画直接排进队列，绕过 <see cref="OnWheel"/> 前面那些闸门。
    ///
    /// 为什么要绕过：那些闸门（System32 / 经典控件 / 前台程序例外）依赖**指针下那个窗口**，
    /// 在自检里是随机环境，测出来会随机器变。而"排进队列之后表会不会推进"是纯时间轴，
    /// 与环境无关 —— 2026-12-04 那条"只有第一段会滚"的回归恰好只在这一段。
    /// </summary>
    internal void EnqueueForTest(double pixels, bool horizontal = false,
        double duration = 200, double scale = 4)
        => Enqueue(pixels, horizontal, duration, scale);

    /// <summary>仅供自检：定时器此刻**排着一次触发**吗（见 <see cref="_timerArmed"/>）。</summary>
    internal bool TimerArmedForTest { get { lock (_gate) return _timerArmed; } }

    /// <summary>仅供自检：队列里还剩几段没走完。</summary>
    internal int PendingPulsesForTest { get { lock (_gate) return _pulses.Count; } }

    /// <summary>
    /// 诊断：`CLP_SCROLL_TRACE=1` 时把每一格的**判定理由**写进 `%TEMP%\clp-scroll.log`
    /// （前 200 行，之后自己闭嘴，别把钩子拖垮）。
    ///
    /// 为什么需要：`--scroll-probe` 只能证明"钩子收到了、有没有带标记的注入"，
    /// 分不清"OnWheel 根本没被调用"和"被某道闸放行了"。有了这一行，滚一格就能看出
    /// 是 System32 闸、经典控件闸、delta 口径，还是压根没进来。
    /// </summary>
    private static void Trace(string reason, int delta)
    {
        if (!_traceOn) return;
        if (Interlocked.Increment(ref _traceLines) > 200) return;
        try
        {
            string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "clp-scroll.log");
            System.IO.File.AppendAllText(path,
                $"{DateTime.Now:HH:mm:ss.fff} delta={delta,5} {reason}{Environment.NewLine}");
        }
        catch { }
    }

    private static readonly bool _traceOn =
        Environment.GetEnvironmentVariable("CLP_SCROLL_TRACE") == "1";
    private static int _traceLines;

    /// <summary>
    /// 停表（队列空了 / 挂起 / 关开关）。**不 Dispose 定时器** —— 它是常驻的（见 StartTimerLocked），
    /// 只把下一次触发推到无限远。`Dispose` 里才真正拆。
    ///
    /// ★ 必须把 <see cref="_timerArmed"/> 一起放下来：常驻定时器的"对象在"与"表在跑"
    /// 是两件事，<see cref="StartTimerLocked"/> 只认后者 —— 不放下来就等于告诉它
    /// "表还在跑、别排"，下一段动画永远起不来（这正是 2026-12-04 修的那条）。
    /// </summary>
    private void StopTimerLocked()
    {
        _timer?.Change(Timeout.Infinite, Timeout.Infinite);
        _timerArmed = false;
        ScrollClock.DropResolution();
    }

    // ---------------- 纯函数（自检直接对着跑）----------------

    /// <summary>
    /// 取整数像素，把小数零头留在 <paramref name="carry"/> 里带到下一格。
    ///
    /// 为什么不能直接 <c>Math.Round</c> 掉：一格 137.5 像素，四舍五入每次都往上偏
    /// 0.5，十格就差 5 像素、一百格差 50 像素 —— 用户看到的是"滚着滚着比原生滚得远"。
    /// 用 <c>AwayFromZero</c> 而不是默认的银行家舍入，是为了 0.5 永远朝远离零的方向进位，
    /// 正反两个方向对称（银行家舍入在正方向会一半舍一半进，手感上像抽帧）。
    /// </summary>
    internal static int TakeWholePixels(double pixels, ref double carry)
    {
        double want = pixels + carry;
        double whole = Math.Round(want, MidpointRounding.AwayFromZero);
        carry = want - whole;
        return (int)whole;
    }

    /* ── 例外规则的匹配 ──────────────────────────────────────────────
     *
     * 判据**只有一份**：RuleKey（预计算键）+ RuleMatches（判定）。
     * 生产走 _ruleSnapshot → FindRuleCached，自检/诊断走 FindRule，
     * 两条入口最后都落到同一个 RuleMatches。
     *
     * ★ 2026-12-15：以前是两份。生产唯一调用点是 `FindRuleCached`，它用
     * `GestureTriggerMap.SameApp`（只比裸文件名主干）；而账面上"正确"的那一份
     * （当时的 `FindRule` → 已删的 `SameAppOrFamily`，带同族进程 + WPS 套件同安装目录判定）
     * **只有自检在调**。于是 2026-11-26 报的"禁了 wps.exe，在 et.exe 里照样平滑"
     * 那条修复从未在生产路径执行过 —— 而自检断言的恰是那个死函数，
     * 9930 条全绿给了它假阴性。
     *
     * 规则分两种写法，判据不同（见 RuleMatches）：
     *   · 带路径（用户在设置里挑了个 exe）→ 只认那一条全路径；
     *   · 只有文件名（用户手打了个 "code.exe"）→ 退化成按文件名主干比。
     */

    /// <summary>一条例外规则的**预计算匹配键**（见 <see cref="RuleMatches"/>）。</summary>
    private readonly struct RuleKey
    {
        public readonly ScrollAppRule Rule;

        /// <summary>规则里写了路径 → 归一后的全路径；只写了文件名则为空串。</summary>
        public readonly string Full;

        /// <summary>文件名主干（小写、无扩展名）。</summary>
        public readonly string Stem;

        /// <summary>WPS 套件判定用的安装目录（`…\office6\` 之前那一段）；拿不到为空串。</summary>
        public readonly string Root;

        private RuleKey(ScrollAppRule rule, string full, string stem, string root)
        {
            Rule = rule;
            Full = full;
            Stem = stem;
            Root = root;
        }

        public static RuleKey Of(ScrollAppRule rule)
        {
            string path = rule.AppPath ?? "";
            return new RuleKey(
                rule,
                HasPathIn(path) ? FullPathOf(path) : "",
                StemOf(path),
                InstallRootOf(path));
        }
    }

    /// <summary>把规则表拍成快照并算好每条规则的键（只在设置变更时调）。</summary>
    private static RuleKey[] RuleSnapshotOf(List<ScrollAppRule>? rules)
    {
        if (rules == null || rules.Count == 0) return Array.Empty<RuleKey>();

        var keys = new RuleKey[rules.Count];
        int n = 0;
        for (int i = 0; i < rules.Count; i++)
        {
            var rule = rules[i];
            if (rule == null) continue;
            keys[n++] = RuleKey.Of(rule);
        }
        if (n == keys.Length) return keys;

        var trimmed = new RuleKey[n];
        Array.Copy(keys, trimmed, n);
        return trimmed;
    }

    /// <summary>
    /// 这个目标程序有没有命中这条例外规则。**唯一判据**，生产与自检都走它。
    ///
    /// 目标侧的三个键由 <see cref="SetTargetApp"/> 预算好（钩子线程上不能再算）。
    /// </summary>
    private static bool RuleMatches(in RuleKey key, string targetFull, string targetStem, string targetRoot)
    {
        /* ① 路径 / 文件名。规则带路径就**只认那一条全路径** —— 这才是用户
         *    "我给这一个程序设了例外"的本来意思（归一化两边都做了，所以
         *    `C:/a/b.exe` 与 `C:\a\b.exe` 算同一条，`D:\tools\b.exe` 不算）。 */
        if (key.Full.Length > 0)
        {
            if (targetFull.Length > 0
                && string.Equals(key.Full, targetFull, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        else if (key.Stem.Length > 0
                 && string.Equals(key.Stem, targetStem, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        /* ② 同族进程（wps / wpspdf / wpscloudsvr 是一家；msedge / identity_helper 不是）。
         *    WPS 的 PDF 阅读器是单独进程，用户"禁了 WPS"之后切到 PDF 里滚动照样平滑。
         *
         *    但**只对裸名规则放开**，或者两者装在同一份 WPS 里：否则给
         *    `C:\A\wps.exe` 写的那条规则会连 `D:\B\wps.exe` 一起禁掉，
         *    等于又把"路径规则"退化成了"名字规则"。 */
        if (key.Stem.Length >= 3 && targetStem.Length >= 3
            && ForegroundFileProbe.SameFamily(key.Stem, targetStem)
            && (key.Full.Length == 0 || SameInstall(key.Root, targetRoot)))
            return true;

        /* ③ WPS 套件：wps / et / wpp / wpspdf 装在同一个 `…\office6\` 下，是同一份安装。
         *    它们既不同名也不是前缀（et 与 wps），所以必须单独判一次。
         *    要求同一个 office6 目录，是为了不把别人家恰好叫 et.exe 的一起禁掉。 */
        return IsWpsSuiteName(key.Stem) && IsWpsSuiteName(targetStem)
            && SameInstall(key.Root, targetRoot);
    }

    private static bool SameInstall(string a, string b)
        => a.Length > 0 && b.Length > 0 && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 在给定规则表上找例外。仅供自检/诊断 —— 但**内部走生产同一份判据**
    /// （RuleKey + RuleMatches），不再有第二套逻辑。
    /// 快照每次现拍：它不在钩子线程上，分配无所谓。
    /// </summary>
    internal static ScrollAppRule? FindRule(List<ScrollAppRule>? rules, string app)
    {
        RuleKey[] snapshot = RuleSnapshotOf(rules);
        if (snapshot.Length == 0) return null;

        string target = app ?? "";
        string full = FullPathOf(target), stem = StemOf(target), root = InstallRootOf(target);
        for (int i = 0; i < snapshot.Length; i++)
        {
            if (RuleMatches(snapshot[i], full, stem, root)) return snapshot[i].Rule;
        }
        return null;
    }

    /// <summary>这个标识里写了路径没有（而不是光一个文件名）。</summary>
    private static bool HasPathIn(string s)
        => s.IndexOf('\\') >= 0 || s.IndexOf('/') >= 0 || s.IndexOf(':') >= 0;

    /// <summary>归一成全路径；拿不到就空串（调用方按"不匹配"处理）。</summary>
    private static string FullPathOf(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        try { return Path.GetFullPath(path!); } catch { return ""; }
    }

    /// <summary>文件名主干（小写、无扩展名）。</summary>
    private static string StemOf(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        try { return Path.GetFileNameWithoutExtension(path).ToLowerInvariant(); }
        catch { return ""; }
    }

    /// <summary>WPS 套件里的几个主程序名（去扩展名、小写）。</summary>
    private static readonly string[] WpsSuiteNames = { "wps", "et", "wpp", "wpspdf", "wpscloudsvr", "wpsoffice" };

    private static bool IsWpsSuiteName(string stem) =>
        stem.Length > 0 && Array.IndexOf(WpsSuiteNames, stem) >= 0;

    /// <summary>
    /// `…\office6\` 之前那一段（同一份 WPS 安装的根）。拿不到（规则里只写了文件名、
    /// 或不是 WPS 的目录结构）就返回空串 —— 宁可让规则不生效，
    /// 也不能凭一个裸名字把别人家同名的 exe 一起禁了。
    /// </summary>
    private static string InstallRootOf(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        try
        {
            string full = Path.GetFullPath(path!);
            int at = full.LastIndexOf(@"\office6\", StringComparison.OrdinalIgnoreCase);
            return at > 0 ? full[..at] : "";
        }
        catch { return ""; }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            FlushLocked();
            /* 常驻定时器到这里才拆（见 StartTimerLocked 的注释）。 */
            _timer?.Dispose();
            _timer = null;
            _timerArmed = false;
        }
        if (_hook != null)
        {
            _hook.ScrollWheelEvent -= OnWheel;
            _hook = null;
        }
    }
}
