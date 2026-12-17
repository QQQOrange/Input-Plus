using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using InputPlus.Core.Input;
using InputPlus.Core.Interop;
using InputPlus.Core.Settings;
using InputPlus.Core.Windows;
using InputPlus.HoldDrag;
using Host = InputPlus.Host;

namespace InputPlus.Core.HoldDrag;

/// <summary>
/// 「按住拖拽」的宿主适配层 —— 唯一同时认识 <c>InputPlus.HoldDrag</c> / <c>InputPlus.Host</c>
/// 两个库与主仓设置、钩子栈的文件。
///
/// 事件链（每条都是实测过的接线次序）：
///   1. 触发键按下（键盘走 <see cref="KeyboardHook.KeyEvent"/>，鼠标侧键走优先鼠标表）且设备匹配
///      → <c>_triggerDown = true</c>，记下 <c>_triggerDownUs</c>（长按计时从这里起算）；
///   2. 鼠标键按下、触发键正按着、该键被配成 Move / Resize
///      → <see cref="DragController.PointerDown"/>（最大化窗口走 <c>PointerDownMaximized</c>），
///        并把"这颗键被配成移动还是缩放"作为 <see cref="DragMode"/> 强制意图传下去（D2）；
///        配成 Close / Minimize / Lower / AlwaysOnTop / Center 的直接执行一次，不进引擎；
///   3. 鼠标移动 → <c>controller.PointerMove(逻辑坐标, nowUs, 修饰键)</c>；
///   4. 滚轮 → 仅当 <c>WheelResizes</c> 为真且正在拖/缩 → <c>controller.PointerWheel(原始 delta, nowUs)</c>；
///   5. 鼠标键抬起 → <c>controller.PointerUp</c>；Esc → <c>controller.Cancel()</c>；
///   6. 每 8 ms <see cref="OnTick"/> → <c>controller.Tick(nowUs)</c>（长按到点推进），并把
///      <c>Committer</c> 新提交的矩形排进几何泵；
///   7. 几何泵线程（<see cref="GeometryPump"/>）异步落窗：钩子回调只做纯计算与登记，
///      真正慢的 <c>SetWindowPos</c> / 透明度写入都在泵线程；泵只保留最新一份待写矩形，
///      慢窗口追不上时自动丢弃过期帧、绝不拖住鼠标钩子回调；
///   8. Raw Input 的第二路触发键来源（<see cref="NotifyRawKey"/>）：低级键盘钩子看不到
///      投递给本进程窗口的按键（提权时前台是自家窗口：现场日志 Raw 收到 N 颗、钩子 0 颗），
///      触发键的抬起只走这一路 —— 没有它 _triggerDown 会一直停在"按着"，
///      松开触发键后左右键照样拖 / 缩（2026-12-17 反馈）。
///
/// 坐标约定：进 <see cref="DragController"/> 的一切坐标/矩形都是**逻辑单位**（按所在显示器的
/// DPI 用 <see cref="DragTap.ToLogical"/> 换算），出 <c>Committer.Committed</c> 后按同一比例转回
/// 物理像素再 <c>TryMoveWindow</c>。
///
/// 透明度兜底：引擎的 <c>OpacityLedger</c> 是实例字段，进程崩了没人还原；适配层在自己压暗一个
/// 窗口之前先记下它的原始 alpha（<see cref="Dimmed"/>），<see cref="RestoreAllAlphas"/> 在
/// <see cref="WindowService.RestoreAllOpacity"/> 的同位置与 <see cref="Dispose"/> 各还原一次。
/// </summary>
internal sealed class HoldDragHostAdapter : IDisposable
{
    /// <summary>优先钩子表里的序号：小的先问。按住拖拽排在鼠标手势（尚未接入时也是 20）之前。</summary>
    public const int Priority = 10;

    private const int TickIntervalMs = 8;
    private const int VkShift = 0x10;
    private const int VkControl = 0x11;
    private const int VkMenu = 0x12;
    private const int VkEscape = 0x1B;
    private const int VkSpace = 0x20;
    private const int VkLShift = 0xA0;
    private const int VkRShift = 0xA1;
    private const int VkLControl = 0xA2;
    private const int VkRControl = 0xA3;
    private const int VkLMenu = 0xA4;
    private const int VkRMenu = 0xA5;
    private const int SwMinimize = 6;
    private const int SwMaximize = 3;
    private const int SwRestore = 9;
    private const int WsExTopMost = 0x00000008;
    private const int MaxNeighbors = 48;

    private static readonly Stopwatch Clock = Stopwatch.StartNew();

    /// <summary>被本程序压暗过、还没还原的窗口 → 它的原始 alpha。</summary>
    private static readonly Dictionary<nint, byte> Dimmed = new();

    private static readonly object DimGate = new();

    private readonly Func<AppSettings> _settings;
    private readonly Host.IHostPlatform _platform;
    private readonly object _gate = new();
    private readonly List<Host.MonitorInfo> _monitors = new();
    private readonly WindowRestoreLedger _ledger = new();
    private readonly Timer _timer;

    // ---- 几何泵（窗口落地线程） ----
    private readonly object _geoGate = new();
    private readonly AutoResetEvent _geoSample = new(false);
    private readonly Thread _geoThread;
    private bool _geoStop;
    private readonly Dictionary<nint, PendingGeometry> _geoPending = new();
    private readonly Dictionary<nint, PendingSnapshot> _geoDraining = new();

    private KeyboardHook? _hook;

    /// <summary>
    /// 触发键的键盘来源。必须是一条**真的装了键盘钩子**的实例（只装键盘的专用实例）：
    /// 手势共用那条 <see cref="_hook"/> 是 mouse-only 的，只装 WH_MOUSE_LL，`KeyEvent`
    /// 永远不会触发；hook-host 模式与原生 iphook 模式下吞键又都不看 C# 返回值。
    /// </summary>
    private KeyboardHook? _keyHook;

    private HoldDragEffective? _effective;
    private bool _suspended;
    private bool _active;
    private bool _disposed;
    private string _lastError = "";
    private int _rearms;

    // ---- 触发键状态 ----
    private bool _triggerDown;
    private bool _triggerSwallowed;   // 这颗触发键的按下是钩子吞掉的（短按未拖成时松手要补发）
    private long _triggerDownUs;

    // ---- 当前会话 ----
    private DragController? _controller;
    private nint _sessionHwnd;
    private int _sessionVk;
    private HoldDragAction _sessionAction;
    private int _appliedCount;
    private int _alphaOnWindow = 255;
    private double _activeScale = 1.0;
    private int _cursorX;
    private int _cursorY;

    // ---- 修饰键 / 自动再最大化 ----
    private bool _spaceHeld;
    private Host.PixelRect _startMonitorBounds;
    private bool _sessionStartedMaximized;
    private bool _remaximized;
    private long _remaximizedAtMs;
    private bool _autoLocked;
    private int _refreshDelayMs;

    // ---- 双击判据（第一次抬键时窗口没动才算一下点击） ----
    private long _tapAtMs;
    private nint _tapHwnd;
    private int _tapVk;

    public HoldDragHostAdapter(Func<AppSettings> settings, Host.IHostPlatform platform)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _platform = platform ?? throw new ArgumentNullException(nameof(platform));
        _timer = new Timer(_ => OnTick(), null, Timeout.Infinite, Timeout.Infinite);
        _geoThread = new Thread(GeometryPump)
        {
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
            Name = "InputPlus.HoldDrag.GeometryPump",
        };
        _geoThread.Start();
        RefreshMonitors();
    }

    /// <summary>按设备区分触发键（AppHost 接的是 KeyboardDeviceTracker）。返回 null 表示认不出来。</summary>
    public Func<int, string?>? DeviceResolver { get; set; }

    /// <summary>钩子装着且开关开着（界面状态行用）。</summary>
    public bool Installed => _hook is not null && _keyHook is not null && _active;

    /// <summary>已经接上的键盘钩子（诊断/自检用）。</summary>
    internal KeyboardHook? KeyHook => _keyHook;

    /// <summary>已经接上的鼠标钩子（诊断/自检用）。</summary>
    internal KeyboardHook? PointerHook => _hook;

    /// <summary>触发键按着，或者正在拖 / 缩 —— 鼠标手势看到它就这一笔让路。</summary>
    public bool TriggerHeld
    {
        get
        {
            lock (_gate) return _triggerDown || _controller is not null;
        }
    }

    /// <summary>钩子被系统重装（自愈）的次数。</summary>
    public int Rearms
    {
        get
        {
            lock (_gate) return _rearms;
        }
    }

    /// <summary>最后一次出错的原因，空串表示没出过问题。</summary>
    public string LastError
    {
        get
        {
            lock (_gate) return _lastError;
        }
    }

    /// <summary>全局暂停（标题栏的「暂停」按钮）：保持订阅，但一概不接管。</summary>
    public void Suspend(bool on)
    {
        lock (_gate) _suspended = on;
        Apply();
    }

    /// <summary>按当前设置刷新投影：开关、触发键、tuning、黑名单都以这一份为准。</summary>
    public void Apply()
    {
        if (_disposed) return;
        lock (_gate)
        {
            try
            {
                AppSettings? settings = _settings();
                bool enabled = settings is not null && settings.HoldDragEnabled && !_suspended;
                _effective = HoldDragConfigProjection.Project(settings?.HoldDragJson);
                _refreshDelayMs = _effective.Tuning.RefreshDelayMs;
                bool wasActive = _active;
                _active = enabled && _hook is not null && _keyHook is not null;
                if (wasActive != _active)
                {
                    CoreLog.Info($"[按住拖拽] 接管状态 active={_active}（开关={enabled} 鼠标钩子={_hook is not null} "
                                 + $"触发键钩子={_keyHook is not null} 配置={_effective is not null} 暂停={_suspended}）");
                }
                if (!_active)
                {
                    if (_controller is not null) EndSession(_cursorX, _cursorY, NowUs(), cancel: true);
                    _triggerDown = false;
                    _triggerSwallowed = false;
                }
            }
            catch (Exception ex)
            {
                Report(ex, "应用按住拖拽设置");
            }
        }
    }

    /// <summary>
    /// 挂到主仓的钩子栈上：鼠标侧挂手势共用那条（<paramref name="hook"/>），
    /// 触发键挂真正装了键盘钩子的专用实例（<paramref name="keyHook"/>）。
    /// 幂等：同一对 hook 再调一次只刷新投影；换 hook 会先把旧的退订干净。
    /// </summary>
    public void Attach(KeyboardHook? hook, KeyboardHook? keyHook)
    {
        if (_disposed) return;
        lock (_gate)
        {
            if (ReferenceEquals(_hook, hook) && ReferenceEquals(_keyHook, keyHook))
            {
                // 同两条钩子：不重复订阅，交给下面的 Apply 刷新投影。
            }
            else
            {
                DetachHookLocked();
                if (hook is not null)
                {
                    _hook = hook;
                    hook.MouseMoveEvent += OnMoveHook;
                    hook.AddPriorityMouseHook(Priority, OnMousePriority);
                    hook.AddPriorityWheelHook(Priority, OnWheelPriority);
                    hook.Rearmed += OnHookRearmed;
                }
                if (keyHook is not null)
                {
                    _keyHook = keyHook;
                    keyHook.KeyEvent += OnKeyHook;
                    keyHook.Rearmed += OnHookRearmed;
                }
            }
            if (_hook is not null && _keyHook is not null) _timer.Change(TickIntervalMs, TickIntervalMs);
            else _timer.Change(Timeout.Infinite, Timeout.Infinite);
        }
        Apply();
    }

    /// <summary>
    /// Raw Input 看到的触发键事件（AppHost 从 <c>KeyboardDeviceTracker.RawKeyResolved</c> 转来）。
    ///
    /// 低级键盘钩子看不到**投递给本进程窗口**的按键（提权时前台是 inputplus.exe 的现场日志：
    /// Raw 收到 70 颗、钩子 0 颗）—— 触发键的抬起只走这条路。没有它，_triggerDown 会一直停在
    /// "按着"，之后不按触发键点左右键照样拖窗口 / 改大小（2026-12-17 反馈）。
    /// 与钩子那一路幂等：同一次按下 / 抬起两边都到只算一次；设备名单直接用 Raw 解析出的设备判，
    /// 不再经过会阻塞的 <c>DeviceResolver</c>。
    /// 在 UI 线程调用：锁内只跑状态机，补发在锁外（理由见 <c>HandleTrigger</c> 的说明）。
    /// </summary>
    public void NotifyRawKey(int vk, bool down, bool physical, string? deviceId)
    {
        int replay = 0;
        lock (_gate)
        {
            if (_disposed || !_active || _effective is null) return;
            if (!physical) return;                    // 注入键（含探针 / 远程工具注入）不当触发键
            if (_effective.TriggerIsMouse) return;    // 鼠标触发键走优先鼠标表
            if (vk != _effective.TriggerVk) return;
            try { HandleTrigger(down, vk, NowUs(), TriggerSource.Raw, deviceId, out replay); }
            catch (Exception ex) { Report(ex, "处理按住拖拽 Raw 触发键"); }
        }
        if (replay != 0) ReplayTriggerTap(replay);
    }

    /// <summary>
    /// 锁屏 / 睡眠唤醒 / 会话切换之后把"触发键按着"的状态强制清掉（<see cref="InputSafety"/> 的
    /// 同款理由：那段时间低级钩子不在链上，抬起没人收）。不清的话解锁回来还停在按住态，
    /// 左右键会继续拖窗口 / 改大小。
    /// </summary>
    public void ReleaseTrigger(string reason)
    {
        lock (_gate)
        {
            if (!_triggerDown) return;
            _triggerDown = false;
            _triggerSwallowed = false;
            CoreLog.Info($"[按住拖拽] 强制退出触发键按住态（{reason}）");
        }
    }

    /// <summary>计时器回调：长按到点（HoldWait → Armed）；提交已改为即时，这里只做相位推进与兜底下发。</summary>
    internal void OnTick()
    {
        lock (_gate)
        {
            if (!_active || _disposed) return;
            DragController? controller = _controller;
            if (controller is null) return;
            try
            {
                controller.Tick(NowUs());
                SyncFromController();
                MaybeRestoreRemaximized();
            }
            catch (Exception ex)
            {
                Report(ex, "按住拖拽计时");
            }
        }
    }

    /// <summary>
    /// 进程退出 / 崩溃兜底：把所有被我们压暗过的窗口还原成它们原来的 alpha。
    /// 在 <see cref="WindowService.RestoreAllOpacity"/> 的第一遍与 <see cref="Dispose"/> 各调一次。
    /// </summary>
    internal static List<WindowService.OpacityRestore> RestoreAllAlphas()
    {
        var done = new List<WindowService.OpacityRestore>();
        nint[] handles;
        byte[] originals;
        lock (DimGate)
        {
            if (Dimmed.Count == 0) return done;
            handles = new nint[Dimmed.Count];
            originals = new byte[Dimmed.Count];
            int i = 0;
            foreach (KeyValuePair<nint, byte> pair in Dimmed)
            {
                handles[i] = pair.Key;
                originals[i] = pair.Value;
                i++;
            }
            Dimmed.Clear();
        }

        for (int i = 0; i < handles.Length; i++)
        {
            nint hwnd = handles[i];
            try
            {
                if (hwnd == nint.Zero || !NativeMethods.IsWindow(hwnd)) continue;
                if (!NativeMethods.SetLayeredWindowAttributes(hwnd, 0, originals[i], 0x2 /*LWA_ALPHA*/)) continue;
                string proc = "";
                string title = "";
                try
                {
                    WindowInfo? info = WindowService.Describe(hwnd);
                    if (info is not null)
                    {
                        proc = info.ExeName ?? "";
                        title = info.Title ?? "";
                    }
                }
                catch
                {
                }
                done.Add(new WindowService.OpacityRestore(hwnd, 0, originals[i], proc, title));
            }
            catch
            {
                // 单个窗口失败不能中断整轮：剩下的还得救。
            }
        }
        return done;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_gate)
        {
            if (_controller is not null) EndSession(_cursorX, _cursorY, NowUs(), cancel: true);
            DetachHookLocked();
            _timer.Change(Timeout.Infinite, Timeout.Infinite);
        }
        try { _timer.Dispose(); } catch { }
        lock (_geoGate)
        {
            _geoStop = true;
            _geoSample.Set();
        }
        try { if (_geoThread.IsAlive) _geoThread.Join(500); } catch { }
        RestoreAllAlphas();
    }

    // ---------------- 钩子回调 ----------------

    /// <summary>键盘：触发键 / Esc 取消。返回 true 表示吞掉这颗键。</summary>
    private bool OnKeyHook(int vk, bool down, int injectionLevel, uint nativeFlags)
    {
        bool swallow = false;
        int replay = 0;
        lock (_gate)
        {
            if (!_active || _effective is null) return false;
            bool injected = injectionLevel >= 0;
            long now = NowUs();
            try
            {
                if (_controller is not null && vk == VkEscape)
                {
                    if (down) EndSession(_cursorX, _cursorY, now, cancel: true);
                    // 取消归取消，键仍透传（回退钩子模式下返回值才生效）：与 native 路径和"Esc 不吞"一致。
                    return false;
                }
                // 拖动期间的修饰键：空格临时关吸附（连键吞掉，防漏进目标程序）；
                // Shift 切细调档并锁单轴（同样吞掉，防输入法/选区）。
                // 触发键本身若就被设成修饰键或空格：仍喂给触发状态机（否则拖动中抬起被吞，
                // _triggerDown 一直挂着，之后不按触发键也会拖窗口），且不能把它当约束键。
                if (_controller is not null
                    && _controller.Phase is DragPhase.Dragging or DragPhase.Resizing
                    && !injected)
                {
                    bool triggerKey = !_effective.TriggerIsMouse && vk == _effective.TriggerVk;
                    if (triggerKey)
                    {
                        HandleTrigger(down, vk, now, TriggerSource.KeyHook, null, out replay);
                        // 与常规触发键路径同一吞键口径：只在仍处于按住态时吞（抬起放行）；
                        // 拖动中 HandleTrigger 不会产出补发（_controller 非空），可直接返回。
                        return _effective.Document.ConsumeTrigger && _triggerDown;
                    }
                    if (vk == VkSpace)
                    {
                        _spaceHeld = down;
                        return true;
                    }
                    if (IsModifierVk(vk))
                    {
                        return true;
                    }
                }
                if (vk == VkSpace && !down) _spaceHeld = false;
                if (_effective.TriggerIsMouse) return false;
                if (vk != _effective.TriggerVk) return false;
                if (injected) return false;
                HandleTrigger(down, vk, now, TriggerSource.KeyHook, null, out replay);
                swallow = _effective.Document.ConsumeTrigger && _triggerDown;
            }
            catch (Exception ex)
            {
                Report(ex, "处理按住拖拽按键");
                return false;
            }
        }
        if (replay != 0) ReplayTriggerTap(replay);
        return swallow;
    }

    /// <summary>
    /// 优先鼠标键回调（先于手势与改键）：(vk, down, injected, 屏幕 x, 屏幕 y) → 是否吞掉。
    /// 这是"按住拖拽先挑、手势再挑"的落点 —— 不靠订阅先后，靠显式 priority。
    /// </summary>
    private bool OnMousePriority(int vk, bool down, bool injected, int x, int y)
    {
        bool swallow = false;
        int replay = 0;
        lock (_gate)
        {
            if (!_active || _effective is null) return false;
            long now = NowUs();
            try
            {
                if (_effective.TriggerIsMouse && vk == _effective.TriggerVk)
                {
                    if (injected) return false;
                    HandleTrigger(down, vk, now, TriggerSource.MouseHook, null, out replay);
                    swallow = _effective.Document.ConsumeTrigger && _triggerDown;
                }
                else
                {
                    if (injected) return false;

                    if (!down)
                    {
                        if (_controller is not null && vk == _sessionVk)
                        {
                            EndSession(x, y, now, cancel: false);
                            return true;
                        }
                        return false;
                    }

                    if (!_triggerDown) return false;

                    if (_controller is not null)
                    {
                        // 已有会话在拖：其余鼠标键按下不另开会话（否则旧会话的账本 / 透明度记录被覆盖）；
                        // 这颗键吞不吞仍按「吞掉触发键」设置。
                        return _effective.Document.ConsumeTrigger && _triggerDown;
                    }

                    HoldDragAction action = HoldDragActions.ToAction(_effective.Document.ActionFor(vk));
                    CoreLog.Info($"[按住拖拽] 鼠标键 vk=0x{vk:X2} ↓ 触发键已按住 → 动作={action} ({x},{y})");
                    switch (action)
                    {
                        case HoldDragAction.Move:
                        case HoldDragAction.Resize:
                            return BeginSession(vk, action, x, y);
                        case HoldDragAction.Close:
                        case HoldDragAction.Minimize:
                        case HoldDragAction.Lower:
                        case HoldDragAction.AlwaysOnTop:
                        case HoldDragAction.Center:
                            return RunOneShot(action, vk, x, y);
                        default:
                            return false;
                    }
                }
            }
            catch (Exception ex)
            {
                Report(ex, "处理按住拖拽鼠标键");
                return false;
            }
        }
        if (replay != 0) ReplayTriggerTap(replay);
        return swallow;
    }

    /// <summary>优先滚轮回调：拖 / 缩期间滚一格 = 按最近边缩放一档（<c>WheelResizes</c> 为闸）。</summary>
    private bool OnWheelPriority(int delta, bool injected, bool horizontal)
    {
        lock (_gate)
        {
            if (!_active || _effective is null || injected || horizontal) return false;
            if (_controller is null || !_effective.Document.WheelResizes || delta == 0) return false;
            DragPhase phase = _controller.Phase;
            if (phase is not (DragPhase.Dragging or DragPhase.Resizing)) return false;
            try
            {
                _controller.PointerWheel(delta, NowUs(), ReadModifiers());
                SyncFromController();
                return true;
            }
            catch (Exception ex)
            {
                Report(ex, "处理按住拖拽滚轮");
                return false;
            }
        }
    }

    /// <summary>鼠标移动：只有会话进行中才喂引擎；镜像坐标记下来给抬起/取消时用。</summary>
    private void OnMoveHook(int x, int y)
    {
        lock (_gate)
        {
            _cursorX = x;
            _cursorY = y;
            if (!_active || _controller is null) return;
            try
            {
                PointD position = ToLogicalPoint(x, y);
                _controller.PointerMove(position, NowUs(), ReadModifiers());
                SyncFromController();
                TryAutoRemaximize(x, y);
            }
            catch (Exception ex)
            {
                Report(ex, "处理按住拖拽移动");
            }
        }
    }

    private void OnHookRearmed()
    {
        lock (_gate)
        {
            // 钩子重装缝隙里的按键都丢了：把"按下过"的状态清掉，否则会留下一个永远收不到
            // 抬起的触发键（表现就是"按住触发键点鼠标没反应"）。
            if (_triggerDown) CoreLog.Info("[按住拖拽] 钩子重装：清掉残留的触发键按住状态");
            _triggerDown = false;
            _triggerSwallowed = false;
            _rearms++;
        }
    }

    // ---------------- 触发键与动作 ----------------

    /// <summary>触发键事件的来路：键盘钩子 / 鼠标钩子 / Raw Input 第二路（钩子盲区）。</summary>
    private enum TriggerSource
    {
        KeyHook,
        MouseHook,
        Raw,
    }

    /// <summary>
    /// 触发键状态机：<paramref name="down"/> 置位 / 清位；抬起那一颗若"钩子吞过按下且没拖成"，
    /// 经 <paramref name="replayVk"/> 交回给调用方补发（0 = 不用补）。
    ///
    /// 补发**不在这里做**：调用方在锁外调 <see cref="ReplayTriggerTap"/>。Raw 那一路在 UI 线程上，
    /// 而 SendInput 注入的键会在发送内部同步回调钩子 —— 持着 _gate 等它，钩子回调又等在 _gate 上
    /// 就互相卡死了（钩子那两路走同一条出口也一样安全）。
    /// </summary>
    private void HandleTrigger(bool down, int vk, long nowUs, TriggerSource source, string? rawDevice, out int replayVk)
    {
        replayVk = 0;
        DragSettings doc = _effective!.Document;
        bool fromHook = source != TriggerSource.Raw;
        if (down)
        {
            if (_triggerDown)
            {
                // 自动重复：不重置长按计时。钩子看到的这一下确实被吞了 → 记下短按要补发。
                if (fromHook && doc.ConsumeTrigger && !_effective.TriggerIsMouse) _triggerSwallowed = true;
                return;
            }

            string? device;
            if (fromHook)
            {
                device = null;
                try { device = DeviceResolver?.Invoke(vk); }
                catch { }
            }
            else
            {
                device = rawDevice;                // Raw 已解析出设备：不阻塞、直接判名单
            }
            if (!HoldDragDeviceScope.Allows(doc.DeviceScope, device))
            {
                CoreLog.Warn($"[按住拖拽] 触发键被设备名单拦下 vk=0x{vk:X2} 设备={device ?? "(空)"} 名单={doc.DeviceScope}"
                             + (fromHook ? "" : "（Raw）"));
                return;
            }
            _triggerDown = true;
            _triggerDownUs = nowUs;
            _triggerSwallowed = fromHook && doc.ConsumeTrigger && !_effective.TriggerIsMouse;
            if (!fromHook)
            {
                CoreLog.Info($"[按住拖拽] 触发键按下走 Raw（钩子没收到）vk=0x{vk:X2} 设备={device ?? "(空)"}");
            }
            return;
        }

        if (!_triggerDown) return;
        _triggerDown = false;
        bool swallowed = _triggerSwallowed;
        _triggerSwallowed = false;
        if (!fromHook) CoreLog.Info($"[按住拖拽] 触发键松开走 Raw（钩子没收到）vk=0x{vk:X2}");
        if (_controller is not null) return;   // 拖拽中松触发键不算结束：松鼠标键才算
        if (swallowed && !_effective.TriggerIsMouse) replayVk = vk;
    }

    /// <summary>短按（没拖）的那一下在松手时补发一次，Enter 照常能打字。必须在锁外调用。</summary>
    private void ReplayTriggerTap(int vk)
    {
        try
        {
            InputSender.KeyDown(vk);
            InputSender.KeyUp(vk);
        }
        catch (Exception ex)
        {
            Report(ex, "补发触发键");
        }
    }

    private bool BeginSession(int vk, HoldDragAction action, int x, int y)
    {
        HoldDragEffective eff = _effective!;
        if (!_platform.TryGetForegroundWindow(out Host.WindowSnapshot window)) { Reject("取前台窗口失败"); return false; }
        nint hwnd = (nint)window.Handle;
        if (hwnd == nint.Zero) { Reject("前台窗口句柄为 0"); return false; }
        if (!AllowsTargetWindow(OwnWindowRegistry.IsAllowed(hwnd), IsOwnProcess(window), HasCaption(hwnd)))
        {
            // 自家窗口：登记过的主窗口放行；其余只放行有系统标题栏的（设置窗、对话框），
            // 附加菜单 / 覆盖层 / Toast 一律不拖。**别的程序的窗口不受这条限制。**
            Reject($"本程序的无标题栏窗口不允许拖动 hwnd=0x{hwnd:X}");
            return false;
        }
        if (NativeMethods.IsIconic(hwnd)) { Reject("窗口已最小化"); return false; } // 最小化窗口不接管

        if (TryDoubleTap(vk, action, hwnd, x, y)) { CoreLog.Info("[按住拖拽] 双击判据命中，直接执行"); return true; }

        RefreshMonitors();
        Host.MonitorInfo monitor = MonitorFor(x, y);
        double scale = monitor.Dpi > 0 ? monitor.Dpi / 96.0 : 1.0;
        PointD position = new DragTap(x, y, 0).ToLogical(ToHdMonitor(monitor));
        Rect visible = ToLogicalRect(window.Bounds, scale);
        Rect restored = visible;
        bool maximized = NativeMethods.IsZoomed(hwnd);
        if (maximized && !TryGetNormalBounds(hwnd, out restored, scale)) { Reject("最大化窗口取还原矩形失败"); return false; }

        DragMode forced = action == HoldDragAction.Resize ? DragMode.Resize : DragMode.Move;
        var controller = new DragController(
            BuildSnapshot(), eff.Tuning, _ledger, eff.Snap, null, eff.Blacklist);
        controller.SetNeighbors(CollectNeighbors(hwnd));
        DragStep step = maximized
            ? controller.PointerDownMaximized(hwnd, visible, restored, position, _triggerDownUs, window.ClassName, window.ProcessName, forced, window.Title)
            : controller.PointerDown(hwnd, visible, position, _triggerDownUs, window.ClassName, window.ProcessName, forced, window.Title);
        if (step.Phase == DragPhase.Idle)
        {
            var rule = controller.LastBlockedRule;
            Reject($"黑名单拦下 class={window.ClassName} proc={window.ProcessName} title={window.Title} "
                   + $"规则={(rule is null ? "?" : rule.Pattern + "|" + rule.ClassPattern)}");
            return false; // 黑名单拦下了：这颗键放回去
        }

        _controller = controller;
        CoreLog.Info($"[按住拖拽] 会话开始 hwnd=0x{hwnd:X} vk=0x{vk:X2} 动作={action} 阶段={step.Phase} "
                     + $"class={window.ClassName} proc={window.ProcessName} 矩形={visible}");
        _sessionHwnd = hwnd;
        _sessionVk = vk;
        _sessionAction = action;
        _appliedCount = 0;
        _cursorX = x;
        _cursorY = y;
        _activeScale = scale;
        _alphaOnWindow = ReadAlpha(hwnd);
        _spaceHeld = false;
        _startMonitorBounds = monitor.Bounds;
        _sessionStartedMaximized = maximized;
        _remaximized = false;
        _remaximizedAtMs = 0;
        _autoLocked = false;
        controller.SetWindowAlpha(_alphaOnWindow);
        if (eff.Tuning.AutoFocus && action == HoldDragAction.Move)
        {
            try { NativeMethods.SetForegroundWindow(hwnd); } catch { }
        }
        return true;
    }

    private void EndSession(int x, int y, long nowUs, bool cancel)
    {
        DragController? controller = _controller;
        if (controller is null) return;
        try
        {
            PointD position = ToLogicalPoint(x, y);
            if (cancel) controller.Cancel();
            else controller.PointerUp(position, nowUs, ReadModifiers());
            SyncFromController();
            CoreLog.Info($"[按住拖拽] 会话结束 cancel={cancel} 提交次数={controller.Committer.AppliedCount} 阶段={controller.Phase}");

            if (!cancel && _sessionAction is HoldDragAction.Move or HoldDragAction.Resize && controller.Committer.AppliedCount == 0)
            {
                // 没挪过 = 一下点击，双击判据从这一刻起算。Esc 取消不算点击。
                _tapAtMs = NowMs();
                _tapHwnd = _sessionHwnd;
                _tapVk = _sessionVk;
            }
            else
            {
                _tapAtMs = 0;
                if (cancel) { _tapHwnd = 0; _tapVk = 0; }
            }
        }
        catch (Exception ex)
        {
            Report(ex, "结束按住拖拽");
        }
        finally
        {
            _controller = null;
            _sessionHwnd = nint.Zero;
            _sessionVk = 0;
            _spaceHeld = false;
            _remaximized = false;
            _remaximizedAtMs = 0;
            _autoLocked = false;
            _sessionStartedMaximized = false;
        }
    }

    private bool RunOneShot(HoldDragAction action, int vk, int x, int y)
    {
        if (!_platform.TryGetForegroundWindow(out Host.WindowSnapshot window)) return false;
        nint hwnd = (nint)window.Handle;
        if (hwnd == nint.Zero) return false;
        if (!AllowsTargetWindow(OwnWindowRegistry.IsAllowed(hwnd), IsOwnProcess(window), HasCaption(hwnd))) return false;
        HoldDragEffective eff = _effective!;
        if (eff.Blacklist.IsBlocked(window.ClassName, window.ProcessName, window.Title, BlockedActions.Move, out _)) return false;

        try
        {
            switch (action)
            {
                case HoldDragAction.Close:
                    NativeMethods.PostMessage(hwnd, 0x0010 /*WM_CLOSE*/, IntPtr.Zero, IntPtr.Zero);
                    return true;
                case HoldDragAction.Minimize:
                    NativeMethods.ShowWindow(hwnd, SwMinimize);
                    return true;
                case HoldDragAction.Lower:
                    NativeMethods.SetWindowPos(
                        hwnd, NativeMethods.HWND_BOTTOM, 0, 0, 0, 0,
                        NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
                    return true;
                case HoldDragAction.AlwaysOnTop:
                {
                    bool topMost = (NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE) & WsExTopMost) != 0;
                    NativeMethods.SetWindowPos(
                        hwnd, topMost ? NativeMethods.HWND_NOTOPMOST : NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                        NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
                    return true;
                }
                case HoldDragAction.Center:
                    WindowService.Center(hwnd);
                    return true;
                default:
                    return false;
            }
        }
        catch (Exception ex)
        {
            Report(ex, "执行按住拖拽一次性动作");
            return false;
        }
    }

    private bool TryDoubleTap(int vk, HoldDragAction action, nint hwnd, int x, int y)
    {
        if (_tapAtMs == 0 || _tapHwnd != hwnd || _tapVk != vk) return false;
        long nowMs = NowMs();
        long window = (long)GetDoubleClickTime();
        if (window <= 0) window = 500;
        if (nowMs - _tapAtMs > window)
        {
            _tapAtMs = 0;
            return false;
        }
        _tapAtMs = 0;
        _tapHwnd = 0;
        _tapVk = 0;

        if (action == HoldDragAction.Move)
        {
            NativeMethods.ShowWindow(hwnd, NativeMethods.IsZoomed(hwnd) ? SwRestore : SwMaximize);
        }
        else
        {
            // 双击右键：按抓点在窗口内的 3x3 格把窗口停靠到对应半屏/四分之一屏；
            // 正中间一格不改。最大化窗口先还原再落位。
            RefreshMonitors();
            Host.MonitorInfo monitor = MonitorFor(x, y);
            double scale = monitor.Dpi > 0 ? monitor.Dpi / 96.0 : 1.0;
            PointD cursor = new DragTap(x, y, 0).ToLogical(ToHdMonitor(monitor));
            Rect windowLogical = ReadWindowRect(hwnd, scale);
            if (windowLogical.Width <= 0.0 || windowLogical.Height <= 0.0) return true;
            AeroDockZone zone = AeroZones.DockByPosition(windowLogical, cursor);
            if (zone == AeroDockZone.None) return true;
            Rect target = AeroZones.TargetRect(zone, ToLogicalRect(monitor.WorkArea, scale));
            if (NativeMethods.IsZoomed(hwnd)) NativeMethods.ShowWindow(hwnd, SwRestore);
            var physical = new Host.PixelRect(
                (int)Math.Round(target.Left * scale),
                (int)Math.Round(target.Top * scale),
                (int)Math.Round((target.Left + target.Width) * scale),
                (int)Math.Round((target.Top + target.Height) * scale));
            _platform.TryMoveWindow(hwnd, physical);
        }
        return true;
    }

    private static bool IsModifierVk(int vk) =>
        vk is VkShift or VkLShift or VkRShift or VkControl or VkLControl or VkRControl or VkMenu or VkLMenu or VkRMenu;

    private static Rect ReadWindowRect(nint hwnd, double scale)
    {
        if (!NativeMethods.GetWindowRect(hwnd, out NativeMethods.RECT rect)) return default;
        return ToLogicalRect(new Host.PixelRect(rect.Left, rect.Top, rect.Right, rect.Bottom), scale);
    }

    /// <summary>
    /// 最大化窗口被拖到另一台显示器：按 <see cref="DragTuning.AutoRemaximize"/> 在目标屏重新最大化
    /// （模式 2 一秒后在 <see cref="MaybeRestoreRemaximized"/> 里还原回普通窗口继续拖）。
    /// </summary>
    private void TryAutoRemaximize(int x, int y)
    {
        if (!_sessionStartedMaximized || _remaximized || _autoLocked) return;
        HoldDragEffective? eff = _effective;
        DragController? controller = _controller;
        if (eff is null || controller is null || eff.Tuning.AutoRemaximize <= 0) return;
        if (_sessionAction != HoldDragAction.Move || controller.Phase != DragPhase.Dragging) return;
        Host.MonitorInfo monitor = MonitorFor(x, y);
        if (monitor.Bounds.Left == _startMonitorBounds.Left && monitor.Bounds.Top == _startMonitorBounds.Top
            && monitor.Bounds.Width == _startMonitorBounds.Width && monitor.Bounds.Height == _startMonitorBounds.Height)
        {
            return;
        }
        double scale = monitor.Dpi > 0 ? monitor.Dpi / 96.0 : 1.0;
        Rect target = ToLogicalRect(monitor.WorkArea, scale);
        var physical = new Host.PixelRect(
            (int)Math.Round(target.Left * scale),
            (int)Math.Round(target.Top * scale),
            (int)Math.Round((target.Left + target.Width) * scale),
            (int)Math.Round((target.Top + target.Height) * scale));
        _platform.TryMoveWindow(_sessionHwnd, physical);
        NativeMethods.ShowWindow(_sessionHwnd, SwMaximize);
        _remaximized = true;
        _remaximizedAtMs = NowMs();
        // 模式 1 整个会话把窗口钉在最大化；模式 2 在还原前（_remaximizedAtMs != 0）
        // 同样冻结几何同步（见 SyncFromController），否则下一帧 SetWindowPos 就把最大化冲掉。
        if (eff.Tuning.AutoRemaximize == 1) _autoLocked = true;
    }

    private void MaybeRestoreRemaximized()
    {
        // _remaximized 表示"本次会话已自动再最大化过"（用于阻止重复触发）；
        // _remaximizedAtMs 非 0 才表示"还在等这一秒的还原时刻"。
        if (!_remaximized || _remaximizedAtMs == 0 || _controller is null) return;
        HoldDragEffective? eff = _effective;
        if (eff is null || eff.Tuning.AutoRemaximize != 2) return;
        if (NowMs() - _remaximizedAtMs < 1000) return;
        _remaximizedAtMs = 0;   // 解除几何同步冻结；_remaximized 保持 true：一秒后不再反复最大化/还原
        try
        {
            NativeMethods.ShowWindow(_sessionHwnd, SwRestore);
            _autoLocked = false;
            // 冻结期间 Committer 仍在推进而 _appliedCount 没跟：-1 保证立刻把最新矩形补推给窗口。
            _appliedCount = -1;
            SyncFromController();
        }
        catch (Exception ex)
        {
            Report(ex, "还原自动再最大化窗口");
        }
    }

    /// <summary>
    /// 自动再最大化把窗口钉在最大化态的这段时间里，不能把引擎的普通矩形推给窗口：
    /// 模式 1 整个会话冻结（<c>_autoLocked</c>）；模式 2 冻结到一秒后还原为止
    /// （<c>_remaximizedAtMs != 0</c>）。
    /// </summary>
    private bool IsGeometryFrozen() => _autoLocked || (_remaximized && _remaximizedAtMs != 0);

    // ---------------- 引擎 → 窗口 ----------------

    /// <summary>
    /// 把 <c>Committer</c> 新提交的矩形与引擎当前的 alpha 排进几何泵。只做坐标换算与
    /// 登记（微秒级，不碰 win32 窗口写入），因此可以在鼠标钩子回调里直接调用；真正的
    /// <c>TryMoveWindow</c> / <c>TrySetLayeredAlpha</c> 由 <see cref="GeometryPump"/> 线程执行。
    /// </summary>
    private void SyncFromController()
    {
        DragController controller = _controller!;
        try
        {
            if (!IsGeometryFrozen() && controller.Committer.AppliedCount != _appliedCount)
            {
                _appliedCount = controller.Committer.AppliedCount;
                Rect logical = controller.CommittedRect;
                var physical = new Host.PixelRect(
                    (int)Math.Round(logical.X * _activeScale),
                    (int)Math.Round(logical.Y * _activeScale),
                    (int)Math.Round((logical.X + logical.Width) * _activeScale),
                    (int)Math.Round((logical.Y + logical.Height) * _activeScale));
                EnqueueMove(_sessionHwnd, physical, _appliedCount);
            }

            int alpha = controller.AppliedAlpha;
            if (alpha != _alphaOnWindow)
            {
                if (alpha < 255) Remember(hwnd: _sessionHwnd, original: _alphaOnWindow);
                EnqueueAlpha(_sessionHwnd, (byte)alpha);
                _alphaOnWindow = alpha;
                if (alpha >= 255) Forget(_sessionHwnd);
            }
        }
        catch (Exception ex)
        {
            Report(ex, "提交按住拖拽几何");
        }
    }

    private void EnqueueMove(nint hwnd, Host.PixelRect rect, int ordinal)
    {
        lock (_geoGate)
        {
            if (!_geoPending.TryGetValue(hwnd, out PendingGeometry? pending))
            {
                pending = new PendingGeometry();
                _geoPending[hwnd] = pending;
            }
            pending.HasMove = true;
            pending.Rect = rect;
            pending.Ordinal = ordinal;
        }
        _geoSample.Set();
    }

    private void EnqueueAlpha(nint hwnd, byte alpha)
    {
        lock (_geoGate)
        {
            if (!_geoPending.TryGetValue(hwnd, out PendingGeometry? pending))
            {
                pending = new PendingGeometry();
                _geoPending[hwnd] = pending;
            }
            pending.HasAlpha = true;
            pending.Alpha = alpha;
        }
        _geoSample.Set();
    }

    private sealed class PendingGeometry
    {
        public bool HasMove;
        public Host.PixelRect Rect;
        public int Ordinal;
        public bool HasAlpha;
        public byte Alpha;
    }

    private struct PendingSnapshot
    {
        public bool HasMove;
        public Host.PixelRect Rect;
        public int Ordinal;
        public bool HasAlpha;
        public byte Alpha;
    }

    /// <summary>
    /// 几何泵：同一窗口只保留最新一份待写矩形/透明度，慢窗口追不上时丢弃过期帧而不是排队 ——
    /// 指针停下时窗口最终一定落在最后那一份矩形上，不会出现"松手后还在往前滑"。
    /// 钩子线程因此永远不被 <c>SetWindowPos</c> 阻塞；不同窗口的收尾操作分键保存，新会话不会覆盖旧窗口的最终落位/透明度还原。
    /// </summary>
    private void GeometryPump()
    {
        while (true)
        {
            _geoSample.WaitOne();
            while (true)
            {
                bool stopping;
                lock (_geoGate)
                {
                    stopping = _geoStop;
                    if (_geoPending.Count == 0)
                    {
                        if (stopping) return;
                        break;
                    }
                    _geoDraining.Clear();
                    foreach (KeyValuePair<nint, PendingGeometry> pair in _geoPending)
                    {
                        PendingGeometry pending = pair.Value;
                        if (!pending.HasMove && !pending.HasAlpha) continue;
                        _geoDraining[pair.Key] = new PendingSnapshot
                        {
                            HasMove = pending.HasMove,
                            Rect = pending.Rect,
                            Ordinal = pending.Ordinal,
                            HasAlpha = pending.HasAlpha,
                            Alpha = pending.Alpha,
                        };
                        pending.HasMove = false;
                        pending.HasAlpha = false;
                    }
                }
                foreach (KeyValuePair<nint, PendingSnapshot> pair in _geoDraining)
                {
                    PendingSnapshot item = pair.Value;
                    try
                    {
                        if (item.HasMove)
                        {
                            bool ok = _platform.TryMoveWindow(pair.Key, item.Rect);
                            if (item.Ordinal == 1 || !ok)
                            {
                                CoreLog.Info($"[按住拖拽] 窗口落位 第{item.Ordinal}次 成功={ok} hwnd=0x{pair.Key:X} "
                                             + $"矩形={item.Rect.Left},{item.Rect.Top},{item.Rect.Width}x{item.Rect.Height}");
                            }
                            // 节流：每写完一帧按设置歇一会儿，让被拖的慢窗口跟上再放下帧。
                            int delay = _refreshDelayMs;
                            if (ok && delay > 0) Thread.Sleep(delay);
                        }
                        if (item.HasAlpha)
                        {
                            _platform.TrySetLayeredAlpha(pair.Key, item.Alpha);
                        }
                    }
                    catch (Exception ex)
                    {
                        Report(ex, "提交按住拖拽几何");
                    }
                }
                if (stopping) return;
            }
        }
    }

    private void Remember(nint hwnd, int original)
    {
        lock (DimGate)
        {
            if (!Dimmed.ContainsKey(hwnd)) Dimmed[hwnd] = (byte)Math.Clamp(original, 0, 255);
        }
    }

    private void Forget(nint hwnd)
    {
        lock (DimGate) Dimmed.Remove(hwnd);
    }

    // ---------------- 平台小工具 ----------------

    private void RefreshMonitors()
    {
        try
        {
            IReadOnlyList<Host.MonitorInfo> fresh = _platform.EnumerateMonitors();
            if (fresh.Count == 0) return;
            _monitors.Clear();
            _monitors.AddRange(fresh);
        }
        catch (Exception ex)
        {
            Report(ex, "枚举显示器");
        }
    }

    private Host.MonitorInfo MonitorFor(int x, int y)
    {
        if (_monitors.Count == 0) RefreshMonitors();
        if (_monitors.Count == 0) return new Host.MonitorInfo("", new Host.PixelRect(0, 0, 1920, 1080), new Host.PixelRect(0, 0, 1920, 1040), 96);
        var point = new Host.PixelPoint(x, y);
        foreach (Host.MonitorInfo monitor in _monitors)
        {
            if (monitor.Bounds.Contains(point)) return monitor;
        }
        return _monitors[0];
    }

    private DesktopSnapshot BuildSnapshot()
    {
        var monitors = new List<InputPlus.HoldDrag.MonitorInfo>(_monitors.Count);
        foreach (Host.MonitorInfo monitor in _monitors)
        {
            double scale = monitor.Dpi > 0 ? monitor.Dpi / 96.0 : 1.0;
            monitors.Add(new InputPlus.HoldDrag.MonitorInfo(
                ToLogicalRect(monitor.Bounds, scale),
                ToLogicalRect(monitor.WorkArea, scale),
                monitor.Dpi > 0 ? (int)monitor.Dpi : 96));
        }
        if (monitors.Count == 0)
        {
            monitors.Add(new InputPlus.HoldDrag.MonitorInfo(
                new Rect(0, 0, 1920, 1080), new Rect(0, 0, 1920, 1040), 96));
        }
        return new DesktopSnapshot(monitors);
    }

    private static InputPlus.HoldDrag.MonitorInfo ToHdMonitor(Host.MonitorInfo monitor)
    {
        double scale = monitor.Dpi > 0 ? monitor.Dpi / 96.0 : 1.0;
        return new InputPlus.HoldDrag.MonitorInfo(
            ToLogicalRect(monitor.Bounds, scale),
            ToLogicalRect(monitor.WorkArea, scale),
            monitor.Dpi > 0 ? (int)monitor.Dpi : 96);
    }

    private PointD ToLogicalPoint(int x, int y)
    {
        Host.MonitorInfo monitor = MonitorFor(x, y);
        _activeScale = monitor.Dpi > 0 ? monitor.Dpi / 96.0 : 1.0;
        return new DragTap(x, y, 0).ToLogical(ToHdMonitor(monitor));
    }

    private static Rect ToLogicalRect(Host.PixelRect rect, double scale)
    {
        double factor = scale > 0 ? scale : 1.0;
        return new Rect(rect.Left / factor, rect.Top / factor, rect.Width / factor, rect.Height / factor);
    }

    private static bool TryGetNormalBounds(nint hwnd, out Rect logical, double scale)
    {
        logical = default;
        var placement = new WindowPlacement { Length = Marshal.SizeOf<WindowPlacement>() };
        if (!GetWindowPlacement(hwnd, ref placement)) return false;
        Rect placementRect = new(
            placement.NormalPosition.Left,
            placement.NormalPosition.Top,
            Math.Max(0, placement.NormalPosition.Right - placement.NormalPosition.Left),
            Math.Max(0, placement.NormalPosition.Bottom - placement.NormalPosition.Top));
        logical = ToLogicalRect(
            new Host.PixelRect(
                placement.NormalPosition.Left,
                placement.NormalPosition.Top,
                placement.NormalPosition.Right,
                placement.NormalPosition.Bottom),
            scale);
        return placementRect.Width > 0 && placementRect.Height > 0;
    }

    private List<Rect> CollectNeighbors(nint dragged)
    {
        var result = new List<Rect>();
        List<string> allow = _effective?.CaptionlessSnapClasses ?? new List<string>();
        try
        {
            NativeMethods.EnumWindows((hwnd, _) =>
            {
                try
                {
                    if (hwnd == dragged || hwnd == nint.Zero) return true;
                    if (!NativeMethods.IsWindowVisible(hwnd) || NativeMethods.IsIconic(hwnd)) return true;
                    int style = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_STYLE);
                    if ((style & NativeMethods.WS_CAPTION) != NativeMethods.WS_CAPTION && !MatchesAny(allow, hwnd)) return true;
                    if (!NativeMethods.GetWindowRect(hwnd, out NativeMethods.RECT rect)) return true;
                    if (rect.Right <= rect.Left || rect.Bottom <= rect.Top) return true;
                    var pixel = new Host.PixelRect(rect.Left, rect.Top, rect.Right, rect.Bottom);
                    Host.MonitorInfo monitor = MonitorFor((rect.Left + rect.Right) / 2, (rect.Top + rect.Bottom) / 2);
                    double scale = monitor.Dpi > 0 ? monitor.Dpi / 96.0 : 1.0;
                    result.Add(ToLogicalRect(pixel, scale));
                    return result.Count < MaxNeighbors;
                }
                catch
                {
                    return true;
                }
            }, nint.Zero);
        }
        catch (Exception ex)
        {
            Report(ex, "枚举吸附邻居窗口");
        }
        return result;
    }

    private static bool MatchesAny(List<string> patterns, nint hwnd)
    {
        if (patterns.Count == 0) return false;
        var buffer = new StringBuilder(256);
        int length = NativeMethods.GetClassName(hwnd, buffer, buffer.Capacity);
        if (length <= 0) return false;
        string className = buffer.ToString(0, length);
        foreach (string pattern in patterns)
        {
            if (HoldDragGlob.IsMatch(pattern, className)) return true;
        }
        return false;
    }

    private static int ReadAlpha(nint hwnd)
    {
        try
        {
            if ((NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE) & NativeMethods.WS_EX_LAYERED) == 0) return 255;
            if (!NativeMethods.GetLayeredWindowAttributes(hwnd, out _, out byte alpha, out uint flags)) return 255;
            return (flags & 0x2 /*LWA_ALPHA*/) != 0 ? alpha : 255;
        }
        catch
        {
            return 255;
        }
    }

    private static bool IsOwnProcess(Host.WindowSnapshot window)
    {
        try
        {
            return window.ProcessId == (uint)Environment.ProcessId;
        }
        catch
        {
            return false;
        }
    }

    private static bool HasCaption(nint hwnd)
    {
        try
        {
            int style = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_STYLE);
            return (style & NativeMethods.WS_CAPTION) == NativeMethods.WS_CAPTION;
        }
        catch
        {
            return false;
        }
    }

    private DragModifiers ReadModifiers()
    {
        DragModifiers modifiers = DragModifiers.None;
        HoldDragEffective? eff = _effective;
        int triggerVk = eff is not null && !eff.TriggerIsMouse ? eff.TriggerVk : 0;
        // 触发键自己若是修饰键 / 空格（Alt、Shift、Ctrl、空格都能设成触发键）：
        // 它全程按着是"触发"，不是"约束"，不能读成夹屏 / 锁轴 / 细调 / 关吸附。
        bool shiftIsTrigger = triggerVk is VkShift or VkLShift or VkRShift;
        bool ctrlIsTrigger = triggerVk is VkControl or VkLControl or VkRControl;
        bool altIsTrigger = triggerVk is VkMenu or VkLMenu or VkRMenu;
        bool spaceIsTrigger = triggerVk == VkSpace;
        if (!shiftIsTrigger && ((NativeMethods.GetAsyncKeyState(VkShift) & 0x8000) != 0 || (NativeMethods.GetAsyncKeyState(VkLShift) & 0x8000) != 0 || (NativeMethods.GetAsyncKeyState(VkRShift) & 0x8000) != 0)) modifiers |= DragModifiers.Shift;
        if (!ctrlIsTrigger && ((NativeMethods.GetAsyncKeyState(VkControl) & 0x8000) != 0 || (NativeMethods.GetAsyncKeyState(VkLControl) & 0x8000) != 0 || (NativeMethods.GetAsyncKeyState(VkRControl) & 0x8000) != 0)) modifiers |= DragModifiers.Control;
        if (!altIsTrigger && ((NativeMethods.GetAsyncKeyState(VkMenu) & 0x8000) != 0 || (NativeMethods.GetAsyncKeyState(VkLMenu) & 0x8000) != 0 || (NativeMethods.GetAsyncKeyState(VkRMenu) & 0x8000) != 0)) modifiers |= DragModifiers.Alt;
        if (!spaceIsTrigger && (_spaceHeld || (NativeMethods.GetAsyncKeyState(VkSpace) & 0x8000) != 0)) modifiers |= DragModifiers.Space;
        return modifiers;
    }

    private void DetachHookLocked()
    {
        KeyboardHook? hook = _hook;
        KeyboardHook? keyHook = _keyHook;
        _hook = null;
        _keyHook = null;
        if (hook is not null)
        {
            try { hook.MouseMoveEvent -= OnMoveHook; } catch { }
            try { hook.RemovePriorityMouseHook(OnMousePriority); } catch { }
            try { hook.RemovePriorityWheelHook(OnWheelPriority); } catch { }
            try { hook.Rearmed -= OnHookRearmed; } catch { }
        }
        if (keyHook is not null)
        {
            try { keyHook.KeyEvent -= OnKeyHook; } catch { }
            try { keyHook.Rearmed -= OnHookRearmed; } catch { }
        }
    }

    /// <summary>
    /// 前台窗口能不能被接管（拖拽 / 一次性窗口动作共用）。
    ///
    /// 这里是**白名单只针对自家窗口**：别的程序的窗口一律放行；本程序自己的窗口只放行
    /// 登记过的主窗口（<paramref name="ownAllowed"/>）与有系统标题栏的（设置窗、对话框），
    /// 附加菜单 / 手势覆盖层 / OSD / Toast 这些无标题栏的自绘窗不接管，否则会先拖走它们。
    ///
    /// 旧写法是 `if (!ownAllowed &amp;&amp; !(isOwnProcess &amp;&amp; hasCaption)) return false` ——
    /// 对**别家窗口** `ownAllowed` 恒为 false、`isOwnProcess` 也是 false，整条门恒拒：
    /// 所有第三方窗口都拖不动（且只在适配层静默 `return false`，日志一条没有）。
    /// 抽成纯函数由自检钉住四象限，别再写反。
    /// </summary>
    internal static bool AllowsTargetWindow(bool ownAllowed, bool isOwnProcess, bool hasCaption)
        => ownAllowed || !isOwnProcess || hasCaption;

    private static void Reject(string why) => CoreLog.Warn($"[按住拖拽] 未接管：{why}");

    private void Report(Exception ex, string what)
    {
        _lastError = what + "：" + ex.Message;
        try { CoreLog.Swallow(ex, what); } catch { }
    }

    private static long NowUs() => (long)(Clock.ElapsedTicks * 1_000_000.0 / Stopwatch.Frequency);

    private static long NowMs() => Environment.TickCount64;

    [DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    [DllImport("user32.dll")]
    private static extern bool GetWindowPlacement(nint hWnd, ref WindowPlacement placement);

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPlacement
    {
        public int Length;
        public int Flags;
        public int ShowCommand;
        public Win32Point MinPosition;
        public Win32Point MaxPosition;
        public Win32Rect NormalPosition;
    }
}
