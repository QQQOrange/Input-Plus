using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using InputPlus.Core.Input;
using InputPlus.Core.Interop;
using InputPlus.Core.Settings;
using InputPlus.Core.Windows;
using InputPlus.Wheelflow;

namespace InputPlus.Core.Scroll;

/// <summary>
/// 平滑滚动的**宿主侧适配层**：把钩子收到的滚轮事件翻译成引擎输入、把引擎输出的
/// 帧位移注入回系统。数学（曲线核 / 叠加 / 分帧 / 取整 / 路由）全部在
/// <c>InputPlus.Wheelflow</c> 里，这里只留三件事：系统相关的闸门、注入、定时器。
///
/// ## 闸门顺序（承重 —— 重排会变成"吞了不滚"或"滚轮失效"）
///
///   0. 触发键绑定占着（<see cref="WheelBindingHeld"/>）—— 用户的显式绑定先挑；
///   1. 全局暂停（<see cref="Suspended"/>）；
///   2. 注不进去（全局熔断 / 启动静默 / 滚轮自己的注入冷却）—— 必须早于"吞"；
///   3. 回声冷却 / 回声判死 —— 吞了没回响就退化成原生滚动；
///   4. 自己注入的（引擎 <see cref="WheelReject.Injected"/>）—— 最先走，绝不读设置；
///   5. 全局开关关着（引擎同样会判 <see cref="WheelReject.Disabled"/>）；程序例外的
///      "禁用"由引擎判成 <see cref="WheelReject.DisabledForApplication"/>；
///   6. 零增量（驱动空事件，不记账）；
///   7. System32 程序 / 经典控件（<c>delta / 120</c> 整数除法会丢掉小 delta）；
///   8. Ctrl / Alt 按住（仅非横向）—— 缩放 / 切层，放行；
///   9. 触摸板细碎 delta（引擎 <see cref="WheelReject.Touchpad"/>）；
///  10. Shift 转横向并**取反**（宿主做完再交给引擎，引擎不做取反）；
///  11. 横向关着（引擎 <see cref="WheelReject.HorizontalDisabled"/>）；
///  12. 像素换算 / 加速 / 反向（引擎）；
///  13. 分帧 / 取整（引擎）；
///  14. 结算（换轴 / 反向 / 规则禁用时 <see cref="WheelProcessResult.Settled"/> 同调用立刻发出）。
///
/// ## 时间戳单调（引擎的硬约束）
///
/// <see cref="WheelEngine.Advance"/> 与 <see cref="ImpulseTrajectory.Push"/> 都要求时间戳
/// 不回退（否则抛 <see cref="ArgumentOutOfRangeException"/>）。钩子线程（OnWheel）与定时器
/// 线程（Tick）都会给引擎时间戳，所以全部走 <see cref="Stamp"/>：在 <see cref="_gate"/>
/// 里取"当前微秒数 与 已发出的最大时间戳"的较大者。**调用 Stamp 必须持 _gate。**
/// </summary>
public sealed class ScrollPump : IDisposable
{
    private readonly Func<AppSettings> _settings;
    private readonly object _gate = new();

    /// <summary>注入串行化：帧线程与钩子线程（换轴补发）都可能发，别让两条 delta 交错。</summary>
    private static readonly object SendGate = new();

    private readonly WheelRouter _router = new();
    private readonly WheelDiagnostics _diagnostics = new();
    private WheelEngine _engine;
    private WheelRoutingTable _table = new();

    private KeyboardHook? _hook;
    private Timer? _timer;

    /// <summary>
    /// 常驻定时器**此刻是不是已经排上了一次触发**（全部在 <see cref="_gate"/> 里改）。
    ///
    /// ★ 这个标志是"平滑滚动整场失效"那条 bug 的修复本体。
    ///
    /// 定时器是**常驻**的：只建一次、之后只 `Change`，队列空了就 `Change(Infinite)` 停表、
    /// **不 Dispose**。而以前的守卫写的是 `if (_timer != null) return;` —— 常驻之后它恒为真：
    /// **停过表以后再也不会被重新排上**。
    ///
    /// 后果是确定性的，不是偶发：一次会话里只有**第一段**动画会滚（那时 `_timer` 还是 null），
    /// 走完就停表，此后每一格滚轮都被吞掉、队列里堆着脉冲，却没有任何一帧被排上 ——
    /// 屏幕上 0 像素。拖到回响判死之后才退化成原生滚动，用户看到的就是「平滑滚动失效」。
    /// 所以守卫必须是"**表在不在跑**"，不是"对象建没建过"。
    /// </summary>
    private bool _timerArmed;

    /// <summary>本实例是否正占着一份 1ms 定时器精度（配平 RaiseResolution / DropResolution）。</summary>
    private bool _resolutionHeld;

    /// <summary>单调微秒时间戳（见类注释"时间戳单调"）。只在 <see cref="_gate"/> 里改。</summary>
    private long _stampUs;

    /// <summary>缓存的显示刷新率（10 秒 TTL，见 <see cref="RefreshHzNowLocked"/>）。</summary>
    private int _refreshHz = VblankProbe.DefaultRefreshHz;
    private long _refreshProbedAtUs;

    private long _smoothCount;
    private long _sentPixels;
    private long _injectionFailures;

    /* ---- 诊断计数：为什么没平滑 ----
     * 滚轮是整机最高频的事件之一，不能每次都写日志（会拖垮钩子、还可能被系统摘钩）。
     * 这里只累加计数，由 --scroll-probe / 设置页状态行按需读取。 */
    private long _rejectedInjected;
    private long _rejectedDisabled;
    private long _rejectedBinding;
    private long _rejectedRule;
    private long _rejectedTouchpad;
    private long _rejectedBlocked;

    /* ── 回声校验 ────────────────────────────────────────────────────
     * 钩子是唯一能证明"注进去的滚轮真的到了"的证人，所以让它计数、这里比对。
     * 只记"接下来 N 格不接管"（按格数，不按秒），事件一恢复就自然回正。 */
    internal Func<long>? InjectedEcho { get; set; }

    private long _lastEcho;      // 上次看到的回响累计数
    private long _pendingSince;  // 开始等回响的时刻（TickCount64）；0 = 没在等
    private long _swallowWithoutEcho;

    /// <summary>
    /// 接下来还有几格不接管（回声判死后的冷却，按格数计）。
    ///
    /// 钩子线程读-改-写减一、帧线程在注入失败时覆盖成冷却值 —— 两颗线程都在碰它，
    /// 所以统一走 Volatile/Interlocked（不加 volatile：与 Interlocked 混用会触发 CS0420）。
    /// </summary>
    private int _passNotches;

    /// <summary>多久看不到注入回响就判定"注了也不响"（150ms：健康链路第一帧 8~16ms 就进队列）。</summary>
    private const int EchoDeadlineMs = 150;

    /// <summary>判死之后放行几格再重新试探（3 格 ≈ 一次连滚的长度）。</summary>
    private const int EchoCoolOffNotches = 3;

    /* ── 目标窗口解析（按 HWND 缓存）──────────────────────────────────
     * 滚轮去的是**指针下**那个窗口（Win10 起默认"悬停滚动非活动窗口"），不是前台那个。
     * 程序路径解析（OpenProcess + QueryFullProcessImageNameW）不能放在钩子回调里：
     * 低级钩子回调超过 LowLevelHooksTimeout（默认 300ms）会被系统静默摘钩。
     * 所以：类名（GetClassName，不跨进程）就地取；程序路径交给线程池异步入
     * AppPathByHwnd。解析没完成的那一格按"没有程序例外"处理（fail-open）。 */
    private static IntPtr _targetHwnd;
    private static string _targetClass = "";
    private static string _targetApp = "";
    private static bool _targetAppReady;

    /// <summary>HWND → 程序完整路径（异步解析写、钩子线程读）。</summary>
    private static readonly ConcurrentDictionary<IntPtr, string> AppPathByHwnd = new();

    /// <summary>正在解析的 HWND（去重，避免连滚十几格排十几个工作项）。</summary>
    private static readonly ConcurrentDictionary<IntPtr, byte> AppResolving = new();

    /// <summary>
    /// 问一句"这个方向、这个轴向的滚轮是不是被用户的触发键绑定占着"。
    /// 命中就不平滑 —— 否则注入事件带着标记回来，绑定再也收不到真滚轮。
    /// 参数是（滚动方向 +1/-1，是否横向）：横向的绑定组合名是另一组，不能拿竖向的去问。
    /// </summary>
    public Func<int, bool, bool>? WheelBindingHeld { get; set; }

    public bool Installed => _hook != null;

    /// <summary>
    /// 全局暂停（标题栏的「暂停」按钮）。和"关掉平滑滚动"不是一回事：暂停不改用户的设置，
    /// 只是因为整个软件被按了暂停，滚轮就该原样交给系统。恢复时这面旗子落回去，设置照旧生效。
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
                try { _engine.Reset(); } catch { }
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

    /// <summary>注入失败的次数（滚轮注入被系统拦截，通常因为前台窗口权限更高）。</summary>
    public long InjectionFailures => Interlocked.Read(ref _injectionFailures);

    /// <summary>吞了却等不到回响的次数（诊断用）。</summary>
    public long SwallowWithoutEcho => Interlocked.Read(ref _swallowWithoutEcho);

    /// <summary>诊断：被判定为"本程序自己注入"而放行的次数。</summary>
    public long RejectedInjected => Interlocked.Read(ref _rejectedInjected);
    public long RejectedDisabled => Interlocked.Read(ref _rejectedDisabled);
    public long RejectedBinding => Interlocked.Read(ref _rejectedBinding);
    public long RejectedRule => Interlocked.Read(ref _rejectedRule);
    public long RejectedTouchpad => Interlocked.Read(ref _rejectedTouchpad);

    /// <summary>因为"注不进去"而放行的格数。它一涨就说明"滚了不动"是注入被拦了，不是设置问题。</summary>
    public long RejectedBlocked => Interlocked.Read(ref _rejectedBlocked);

    public ScrollPump(Func<AppSettings> settings)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));

        WheelTuning tuning;
        WheelRoutingTable table;
        try
        {
            AppSettings s = _settings();
            tuning = ScrollTuningProjection.ToTuning(s.Scroll);
            table = ScrollTuningProjection.BuildTable(s.ScrollApps);
        }
        catch
        {
            tuning = ScrollTuningProjection.ToTuning(null);
            table = new WheelRoutingTable();
        }
        _table = table;
        _engine = new WheelEngine(tuning, table, _router, _diagnostics);
    }

    public void Attach(KeyboardHook? hook)
    {
        if (hook == null || ReferenceEquals(_hook, hook)) return;
        /* 换钩子时先把旧的退订掉：只改字段不退订，旧的（已 Dispose）对象上还挂着
         * OnWheel；更糟的是如果旧钩子还活着，一次滚轮会被处理两遍。 */
        if (_hook != null)
        {
            try { _hook.ScrollWheelEvent -= OnWheel; } catch { }
        }
        _hook = hook;
        hook.ScrollWheelEvent -= OnWheel;
        hook.ScrollWheelEvent += OnWheel;
    }

    /// <summary>设置变更后调用：重建路由表 / 更新旋钮；关掉开关时把没滚完的余量补完再停。</summary>
    public void ApplySettings()
    {
        WheelTuning tuning;
        WheelRoutingTable table;
        try
        {
            AppSettings s = _settings();
            tuning = ScrollTuningProjection.ToTuning(s.Scroll);
            table = ScrollTuningProjection.BuildTable(s.ScrollApps);
        }
        catch { return; }

        // 例外表变了才重建引擎（引擎的路由表是构造时注入的只读字段）。
        bool tableChanged = !SameRules(_table, table);

        lock (_gate)
        {
            if (!tuning.Enabled)
            {
                /* 关开关：未播完的余量必须一次补完（旧路径：SettingsChanged →
                 * ApplySettings → FlushAll；AppHost 依赖这条把状态行归零）。 */
                FlushAllLocked();
            }

            if (tableChanged)
            {
                FlushAllLocked();   // 重建引擎会丢在飞的轨迹 ⇒ 先把余量结算掉
                _table = table;
                _engine = new WheelEngine(tuning, table, _router, _diagnostics)
                {
                    RefreshHz = _engine.RefreshHz,
                };
            }
            else
            {
                _engine.UpdateTuning(tuning);
            }
        }

        // 例外表 / 设置变了，缓存的"目标窗口 → 程序路径"也可能过期：下次滚轮重新解析。
        _targetHwnd = IntPtr.Zero;
        _targetClass = "";
        _targetApp = "";
        _targetAppReady = false;
        AppPathByHwnd.Clear();
    }

    private static bool SameRules(WheelRoutingTable a, WheelRoutingTable b)
    {
        if (ReferenceEquals(a, b)) return true;
        var x = a.Rules;
        var y = b.Rules;
        if (x.Count != y.Count) return false;
        for (int i = 0; i < x.Count; i++)
        {
            if (!Equals(x[i], y[i])) return false;
        }
        return true;
    }

    /// <summary>
    /// 钩子入口。返回 true = 这次滚轮已经被接管，钩子要吞掉原事件。
    /// 在钩子线程上跑：**不许分配**（规则表 / 参数在别处备好）。
    /// </summary>
    internal bool OnWheel(int delta, bool injected, bool horizontal)
    {
        bool Pass(string why)
        {
            Trace(why, delta);
            return false;
        }

        /* #4 自己注入的回声：最先走（每帧一次，60~165 次/秒）—— 绝不能读设置 / 碰绑定表。 */
        if (injected)
        {
            Interlocked.Increment(ref _rejectedInjected);
            return Pass("自己注入的，放行");
        }

        /* 驱动空事件：不是一次滚动，不记账（与旧实现一致：零增量早于读设置/任何闸）。 */
        if (delta == 0) return Pass("零增量");

        AppSettings settings;
        try { settings = _settings(); } catch { return Pass("读设置失败"); }

        ScrollOptions o = settings.Scroll ?? new ScrollOptions();
        WheelTuning tuning;
        try { tuning = ScrollTuningProjection.ToTuning(o); } catch { return Pass("设置无法投影"); }

        /* #1 全局暂停（整个软件被按了暂停：滚轮原样交给系统）。 */
        if (Suspended) return Pass("全局暂停");

        /* #5 全局开关关着：引擎同样会判 Disabled；这里前置，保持旧梯子的计数优先级
         *    （"关着"要记 Disabled，不能因为注入熔断同时命中就记成 Blocked）。 */
        if (!tuning.Enabled)
        {
            Interlocked.Increment(ref _rejectedDisabled);
            return Pass("平滑滚动关着");
        }

        /* #2 注不进去（全局熔断 / 启动静默 / 滚轮自己的注入冷却）——
         *    必须在"吞"之前：吞了却注不进去 = 滚轮彻底不动。 */
        if (InputSender.InjectionBlocked)
        {
            Interlocked.Increment(ref _rejectedBlocked);
            return Pass("注入熔断中");
        }
        if (InputSender.SendingMuted)
        {
            Interlocked.Increment(ref _rejectedBlocked);
            return Pass("启动静默期");
        }
        if (InputSender.WheelInjectionBlocked)
        {
            Interlocked.Increment(ref _rejectedBlocked);
            return Pass("滚轮注入冷却中");
        }

        /* #3 回声冷却 / 回声判死 —— 必须在绑定判定之前：吞了不滚比不平滑严重得多。 */
        if (Volatile.Read(ref _passNotches) > 0)
        {
            int left = Interlocked.Decrement(ref _passNotches);
            if (left < 0)
            {
                /* F05：只清"我自己减出来的那个负数"。无条件 Exchange(0) 会把帧线程
                 * 刚写进去的冷却抹掉 —— 而那个冷却的原因正是"注入一直失败"。
                 * （判据直接写成 CompareExchange 的"值仍等于 left 才写 0"，不再单独抽 helper：
                 *  旧 F05 竞态自检已随旧平滑滚动自检一起退役，单留一个无调用点的判定函数只会被误读。） */
                Interlocked.CompareExchange(ref _passNotches, 0, left);
            }
            Interlocked.Increment(ref _rejectedBlocked);
            return Pass("回声冷却中");
        }
        if (EchoLooksDead())
        {
            Interlocked.Exchange(ref _passNotches, EchoCoolOffNotches);
            Interlocked.Increment(ref _rejectedBlocked);
            return Pass("上一格没回响");
        }

        /* #0 触发键绑定占用：用户的显式绑定先挑。
         *    Shift 状态用钩子记的物理修饰键（不跨进程）；只有竖向事件才需要问 Shift。 */
        bool shiftDown = !horizontal && IsDown(VK.Shift);
        if (WheelBindingHeld is { } held)
        {
            (int direction, bool horizontalBinding) = BindingQuery(delta, horizontal, shiftDown, tuning);
            if (held(direction, horizontalBinding))
            {
                Interlocked.Increment(ref _rejectedBinding);
                return Pass("触发键绑定占着");
            }
        }

        /* 目标窗口取**指针下**那个（Win10 默认"悬停滚动非活动窗口"）。程序路径异步解析：
         * 换窗口后的第一格 app 还是空串 ⇒ 按"没有程序例外"处理，与旧实现逐字一致。 */
        ResolveTarget();
        string app = _targetApp;

        /* #7 System32 程序 / 经典控件：放行（注入的小 delta 会被 delta/120 丢掉）。
         *    计数器只进引擎诊断键，不进 --scroll-probe 的六个契约字段（旧报告也不打印它们）。 */
        if (IsSystemProgram(app))
        {
            _diagnostics.Increment("reject.SystemProgram");
            return Pass("System32 程序：" + app);
        }
        if (IsClassicScrollControl(_targetClass))
        {
            _diagnostics.Increment("reject.ClassicControl");
            return Pass("经典控件：" + _targetClass);
        }

        /* #8 Ctrl / Alt 按住（仅非横向）：缩放 / 切层，放行。
         *    旧实现把它记在"触发键绑定"那个桶里（RejectedBinding），这里一致。 */
        if (!horizontal && (IsDown(VK.Control) || IsDown(VK.Menu)))
        {
            Interlocked.Increment(ref _rejectedBinding);
            return Pass("Ctrl/Alt 按住");
        }

        /* #10 Shift + 滚轮 = 横向，且按 Windows 惯例取反方向（上滚 = 往左）。
         *     取反在宿主做完，再交给引擎 —— 引擎只认"这个事件是横的还是竖的"。 */
        if (!horizontal && shiftDown && tuning.HorizontalShift && tuning.Horizontal)
        {
            horizontal = true;
            delta = -delta;
        }

        /* #9 / #11 / #12 / #14 交给引擎（触摸板 → 横向关着 → 像素换算/加速/反向 → 结算）。 */
        WheelProcessResult result;
        lock (_gate)
        {
            long stamp = Stamp();
            try
            {
                /* 引擎的帧钟从 0 起（Reset 也归 0）。首格先把帧钟对到当前时刻，
                 * 否则第一次 Advance 会从 0 一路积到"现在"（几万个空子步）。 */
                if (_engine.FrameTimeUs == 0) _engine.Advance(stamp);

                result = _engine.Process(new WheelInput
                {
                    Delta = delta,
                    AtUs = stamp,
                    IsInjected = false,
                    /* 触摸板细碎 delta 闸（#9）只对竖向事件生效 —— 旧 WheelVerdict.EvaluateTarget
                     * 就是在 `if (!x.Horizontal)` 里判的：横向滚轮（硬件 HWHEEL、或 Shift 翻轴后）
                     * 从不按触摸板拒绝，否则高精度横向滚轮（±30/±60 这类非 120 倍数的 delta）
                     * 会在 IgnoreTouchpad=true（出厂默认）时被整条放行，横向平滑直接失效。 */
                    IsTouchpad = !horizontal && !LooksLikeNotchDelta(delta),
                    IsShift = false,       // Shift 的取反已在宿主做完（见 #10）
                    IsHorizontalWheel = horizontal,
                    Application = app,
                });
            }
            catch (Exception ex)
            {
                CoreLog.Swallow(ex, "平滑滚动判定");
                return Pass("引擎异常");
            }

            if (result.Decision.Accepted && _engine.IsAnimating) StartTimerLocked(stamp);
        }

        /* #14 引擎同步结算的余量（换轴 / 反向 / 规则禁用）：同一调用里立刻发出去。 */
        Emit(result.Settled);

        if (!result.Decision.Accepted)
        {
            switch (result.Decision.Reject)
            {
                case WheelReject.Disabled:
                    Interlocked.Increment(ref _rejectedDisabled); break;
                case WheelReject.DisabledForApplication:
                    Interlocked.Increment(ref _rejectedRule); break;
                case WheelReject.Touchpad:
                    Interlocked.Increment(ref _rejectedTouchpad); break;
                case WheelReject.Injected:
                    Interlocked.Increment(ref _rejectedInjected); break;
                default:
                    break;  // ZeroDelta / HorizontalDisabled：旧实现不记账
            }
            return Pass("引擎放行：" + result.Decision.Reject);
        }

        if (Interlocked.Increment(ref _smoothCount) == 1)
            CoreLog.Info($"[平滑滚动] 首次接管滚轮：delta={delta} 程序={app}");

        NoteSwallow();
        return true;
    }

    /// <summary>
    /// 触发键绑定的查询参数：(滚轮方向 +1/-1, 是否按横向组合查)。
    ///
    /// Shift+滚轮在本机是"转成横向并取反"（见 <see cref="OnWheel"/> #10），所以这里返回的是
    /// **转换之后**会被执行的方向与轴向：一个会被转成横向的事件就该去问横向组合，
    /// 否则它会被一个它根本不会走的竖向组合误吞。（v1.9.43 A1 的回归护栏就钉在这里。）
    /// </summary>
    internal static (int Direction, bool Horizontal) BindingQuery(
        int delta, bool horizontal, bool shift, WheelTuning tuning)
    {
        WheelTuning t = (tuning ?? WheelTuning.Default).Normalize();
        bool flip = !horizontal && shift && t.HorizontalShift && t.Horizontal;
        int direction = delta > 0 ? 1 : -1;
        if (flip)
        {
            horizontal = true;
            direction = -direction;
        }
        return (direction, horizontal);
    }

    /// <summary>
    /// 吞掉一格之前问一次的问题：**自己注进去的滚轮有没有回到钩子上**。
    /// 判定必须放在吞之前 —— 用户滚两格就停手时，"吞完再判"永远轮不到。
    /// 150ms 内没有回响就判死（退化成原生滚动，并冷却 3 格再试探）。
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

    /* ── 目标窗口解析 ───────────────────────────────────────────── */

    private void ResolveTarget()
    {
        /* 自检必须能给定"目标窗口"，否则用例结果取决于跑自检时鼠标停在哪。 */
        var spy = TargetForTest?.Invoke() ?? DefaultTargetForTest;
        if (spy is { } target)
        {
            _targetClass = target.Class;
            _targetApp = target.App ?? "";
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
            /* 类名不跨进程，就地取；程序路径要 OpenProcess，交给后台。 */
            _targetClass = ClassOf(hwnd);
            _targetApp = "";
            _targetAppReady = false;
        }

        if (_targetAppReady) return;

        if (hwnd == IntPtr.Zero)
        {
            /* 指针底下什么都没有（桌面空白）：没有程序例外可言，直接算已知。 */
            _targetApp = "";
            _targetAppReady = true;
            return;
        }

        if (AppPathByHwnd.TryGetValue(hwnd, out string? cached))
        {
            _targetApp = cached ?? "";
            _targetAppReady = true;
            return;
        }

        QueueAppResolve(hwnd);   // 这一格先用"未知"（放行），下一格就有答案
    }

    /// <summary>
    /// 线程池上解析"窗口 → 程序完整路径"，结果进 <see cref="AppPathByHwnd"/>。
    /// 用 UnsafeQueueUserWorkItem 而不是 Task.Run：不需要流动执行上下文，少一次捕获少一次分配。
    /// </summary>
    private static void QueueAppResolve(IntPtr hwnd)
    {
        if (!AppResolving.TryAdd(hwnd, 0)) return;
        try
        {
            ThreadPool.UnsafeQueueUserWorkItem(static state =>
            {
                IntPtr w = (IntPtr)state!;
                try
                {
                    /* 程序路径要从**根窗口**取：WindowFromPoint 给的是最深的子窗口。 */
                    IntPtr root = NativeMethods.GetAncestor(w, 2 /* GA_ROOT */);
                    if (root == IntPtr.Zero) root = w;
                    uint pid = NativeMethods.GetWindowThreadProcessId(root, out _);
                    string app = WindowService.GetProcessPath(pid) ?? "";
                    if (AppPathByHwnd.Count > 512) AppPathByHwnd.Clear();   // 简单上限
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

    /// <summary>仅供自检：全局默认的目标窗口。</summary>
    internal static (string Class, string App)? DefaultTargetForTest { get; set; }

    /// <summary>仅供自检：替代 InputSender.IsPhysicallyDown（否则按住 Ctrl 跑自检会全红）。</summary>
    internal Func<int, bool>? IsKeyDownForTest { get; set; }

    /// <summary>仅供自检：同上，全局默认。</summary>
    internal static Func<int, bool>? DefaultIsKeyDownForTest { get; set; }

    private bool IsDown(int vk)
        => IsKeyDownForTest is { } t ? t(vk)
         : DefaultIsKeyDownForTest is { } d ? d(vk)
         /* 用钩子记的**物理**状态，不用 GetAsyncKeyState：别的程序注射的 Ctrl/Alt
          * 会被后者算成"按着"，那样"Ctrl+滚轮放行"就会时真时假 = "滚轮有时候失效"。 */
         : _hook is { } h ? h.IsPhysicalModifierDown(vk)
         : InputSender.IsPhysicallyDown(vk);

    private static string ClassOf(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return "";
        try
        {
            var sb = new StringBuilder(64);
            int n = NativeMethods.GetClassName(hwnd, sb, sb.Capacity);
            return n > 0 ? sb.ToString(0, n) : "";
        }
        catch { return ""; }
    }

    /// <summary>
    /// 硬闸：<c>%System32%</c>（及 <c>SysWOW64</c>）下的程序一律不平滑 —— 它们是经典控件
    /// （记事本 / 控制台 / 资源管理器的一部分面板），注入的 &lt;120 单位会被
    /// <c>delta / 120</c> 的整数除法丢掉，表现就是"滚轮失效"。
    /// </summary>
    internal static bool IsSystemProgram(string? appPath)
    {
        if (string.IsNullOrEmpty(appPath)) return false;
        return appPath!.IndexOf(@"\Windows\System32\", StringComparison.OrdinalIgnoreCase) >= 0
            || appPath.IndexOf(@"\Windows\SysWOW64\", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    /// <summary>
    /// 经典滚动控件：吃 <c>delta/120</c> 整数除法，注入小 delta 等于没滚。
    /// 第三方程序里的同名控件照样会中招，所以单独列出来。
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
    /// 这一格 delta 像不像"鼠标在滚一格"：只认 120 / 100 的整数倍且不小于 50。
    /// 触摸板 / 精密滚轮发的是 1~30 这种连续小量，60/30 这种半格 delta 多来自远程桌面
    /// 或特殊驱动；而 100 一格（部分罗技驱动）必须认下来，否则整只鼠标像触摸板一样被放行。
    /// </summary>
    internal static bool LooksLikeNotchDelta(int delta)
    {
        int mag = Math.Abs(delta);
        if (mag < 50) return false;
        return mag % 120 == 0 || mag % 100 == 0;
    }

    /* ── 帧循环 ─────────────────────────────────────────────────── */

    private void Tick()
    {
        WheelFrameDelta frame = default;

        lock (_gate)
        {
            if (!_engine.IsAnimating)
            {
                StopTimerLocked();
                return;
            }

            long nowUs = Stamp();
            try
            {
                frame = _engine.Advance(nowUs);
            }
            catch (Exception ex)
            {
                CoreLog.Swallow(ex, "平滑滚动帧推进");
                try { _engine.Reset(); } catch { }
                StopTimerLocked();
                return;
            }

            if (!_engine.IsAnimating)
            {
                /* 全部走完：停表、把系统定时器精度还回去（一直提着 1ms 精度很费电）。 */
                StopTimerLocked();
            }
            else
            {
                /* 下一帧排在本帧之后的下一个刷新周期格点上（Pacer.NextDeadline 从当前
                 * 时刻往前找下一个格点，天然不自累加延迟；某一帧迟到只会丢掉一帧）。 */
                long nextUs = FramePacer.NextDeadline(nowUs, _engine.RefreshHz);
                try { _timer?.Change(DelayMs(nextUs, nowUs), Timeout.Infinite); } catch { }
            }
        }

        Emit(frame);
    }

    private void StartTimerLocked(long nowUs)
    {
        /* ★ 守卫看的是"表是不是已经排上了"，不是"_timer != null"（见 _timerArmed 的事故注释）。 */
        if (_timerArmed) return;

        _engine.RefreshHz = RefreshHzNowLocked();
        long nextUs = FramePacer.NextDeadline(nowUs, _engine.RefreshHz);

        if (_timer == null)
        {
            /* 常驻一个定时器，只 Change 不重建：滚轮是整机最高频的事件，每段动画都
             * new Timer / Dispose 是纯开销，而定时器本身没有任何状态。 */
            _timer = new Timer(static state => ((ScrollPump)state!).Tick(), this,
                Timeout.Infinite, Timeout.Infinite);
        }

        try { _timer.Change(DelayMs(nextUs, nowUs), Timeout.Infinite); } catch { }
        _timerArmed = true;
        if (!_resolutionHeld)
        {
            _resolutionHeld = true;
            RaiseResolution();
        }
    }

    /// <summary>
    /// 停表（队列空了 / 挂起 / 关开关 / 拆实例）。**不 Dispose 定时器** —— 它是常驻的，
    /// 只把下一次触发推到无限远。`Dispose` 里才真正拆。
    /// 必须把 <see cref="_timerArmed"/> 一起放下来：常驻定时器的"对象在"与"表在跑"是两件事。
    /// </summary>
    private void StopTimerLocked()
    {
        try { _timer?.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
        _timerArmed = false;
        if (_resolutionHeld)
        {
            _resolutionHeld = false;
            DropResolution();
        }
    }

    /// <summary>
    /// 当前主屏刷新率（10 秒 TTL 的缓存）。`GetDeviceCaps` 一次 GDI 调用，不能在每帧里问；
    /// 拿不到（0/1 是哨兵值）按 60Hz 自由跑。
    /// </summary>
    private int RefreshHzNowLocked()
    {
        long nowUs = _stampUs;
        if (_refreshProbedAtUs != 0 && nowUs - _refreshProbedAtUs < 10_000_000 && nowUs >= _refreshProbedAtUs)
            return _refreshHz;
        _refreshProbedAtUs = nowUs == 0 ? 1 : nowUs;
        _refreshHz = VblankProbe.TryMeasureRefreshHz();
        return _refreshHz;
    }

    private static int DelayMs(long nextUs, long nowUs)
    {
        long deltaUs = nextUs - nowUs;
        if (deltaUs < 1_000) deltaUs = 1_000;
        long ms = (deltaUs + 999) / 1_000;
        if (ms > int.MaxValue) ms = int.MaxValue;
        return (int)ms;
    }

    /* ── 时间戳与注入 ───────────────────────────────────────────── */

    /// <summary>单调微秒时钟的起点（进程内固定，所有时间戳都是"相对它"的）。</summary>
    private static readonly long ClockOrigin = Stopwatch.GetTimestamp();
    private static readonly double UsPerTick = 1_000_000.0 / Stopwatch.Frequency;

    private static long NowUs() => (long)((Stopwatch.GetTimestamp() - ClockOrigin) * UsPerTick);

    /// <summary>
    /// 单调微秒时间戳：`max(已发出的最大值, 现在)`。**必须在 _gate 里调**（见类注释）。
    /// 引擎两个入口在时间戳回退时会抛异常 —— 钩子线程上的异常绝不能穿出去。
    /// </summary>
    private long Stamp()
    {
        long now = NowUs();
        if (now < _stampUs) now = _stampUs;
        _stampUs = now;
        return now;
    }

    private void Emit(WheelFrameDelta frame)
    {
        if (frame.Vertical != 0)
        {
            try
            {
                Send(frame.Vertical, false);
                Interlocked.Add(ref _sentPixels, Math.Abs((long)frame.Vertical));
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "注入平滑滚动"); }
        }
        if (frame.Horizontal != 0)
        {
            try
            {
                Send(frame.Horizontal, true);
                Interlocked.Add(ref _sentPixels, Math.Abs((long)frame.Horizontal));
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "注入平滑滚动"); }
        }
    }

    /// <summary>把当前所有余量一次发完并停表（关开关 / 拆实例 / 例外表重建）。</summary>
    private void FlushAllLocked()
    {
        WheelFrameDelta rest = default;
        if (_engine.IsAnimating)
        {
            try { rest = _engine.FlushAll(); }
            catch (Exception ex)
            {
                CoreLog.Swallow(ex, "补发平滑滚动余量");
                try { _engine.Reset(); } catch { }
            }
        }
        StopTimerLocked();
        Emit(rest);
    }

    private void Send(int delta, bool horizontal)
    {
        if (delta == 0) return;

        /* 串行化注入：帧线程和钩子线程都可能进来（换轴补发），两条 delta 交错会把
         * "先横后竖"变成"先竖后横"。 */
        lock (SendGate)
        {
            if (SendForTest is { } spy) { spy(delta, horizontal); return; }
            if (!InputSender.WheelDelta(delta, horizontal))
            {
                /* SendInput 失败最常见的原因是前台窗口权限更高（UIPI）。只记第一次，
                 * 否则每个动画帧都会刷一行。 */
                if (Interlocked.Increment(ref _injectionFailures) == 1)
                    CoreLog.Warn("[平滑滚动] 注入滚轮失败（前台程序权限更高时会被系统拦截），后续同类失败不再记录");
                /* 注不进去就冷却几格：否则物理滚轮被我们吃掉、屏幕上却一像素没动。 */
                Interlocked.Exchange(ref _passNotches, EchoCoolOffNotches);
            }
        }
    }

    /* 1ms 定时器精度：动画期间提起、停表就还回去（进程级引用计数，多实例配平）。 */
    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint milliseconds);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint milliseconds);

    private static readonly object ResolutionGate = new();
    private static int _resolutionUsers;

    private static void RaiseResolution()
    {
        lock (ResolutionGate)
        {
            if (_resolutionUsers++ == 0)
            {
                try { TimeBeginPeriod(1); } catch { /* 拿不到 1ms 精度就退回系统默认，不影响正确性 */ }
            }
        }
    }

    private static void DropResolution()
    {
        lock (ResolutionGate)
        {
            if (_resolutionUsers == 0) return;
            if (--_resolutionUsers == 0)
            {
                try { TimeEndPeriod(1); } catch { }
            }
        }
    }

    /* ── 诊断：--scroll-probe 读取 ──────────────────────────────── */

    /// <summary>
    /// 给 <see cref="ScrollProbeCli"/> 的计数快照：六个拒绝计数 + 已接管数 / 已注入像素。
    /// 钩子侧的三个计数（收到滚轮 / 无标记 / 带标记）由探针壳自己填。
    /// </summary>
    public ScrollProbeCounters SnapshotCounters() => new(
        WheelEvents: 0,
        PhysicalWheelEvents: 0,
        InjectedWheelEvents: 0,
        SmoothCount: SmoothCount,
        SentPixels: SentPixels,
        RejectedInjected: RejectedInjected,
        RejectedDisabled: RejectedDisabled,
        RejectedBinding: RejectedBinding,
        RejectedRule: RejectedRule,
        RejectedTouchpad: RejectedTouchpad,
        RejectedBlocked: RejectedBlocked);

    /// <summary>
    /// 诊断：`CLP_SCROLL_TRACE=1` 时把每格的**判定理由**写进 `%TEMP%\clp-scroll.log`
    /// （前 200 行，之后自己闭嘴，别把钩子拖垮）。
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

    /// <summary>仅供自检：把回声校验/冷却的状态清回初始值。</summary>
    internal void ResetEchoForTest()
    {
        Volatile.Write(ref _pendingSince, 0);
        Interlocked.Exchange(ref _lastEcho, 0);
        Interlocked.Exchange(ref _passNotches, 0);
        Interlocked.Exchange(ref _swallowWithoutEcho, 0);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            FlushAllLocked();
            /* 常驻定时器到这里才真正拆。 */
            try { _timer?.Dispose(); } catch { }
            _timer = null;
            _timerArmed = false;
            if (_resolutionHeld)
            {
                _resolutionHeld = false;
                DropResolution();
            }
        }
        if (_hook != null)
        {
            try { _hook.ScrollWheelEvent -= OnWheel; } catch { }
            _hook = null;
        }
    }
}
