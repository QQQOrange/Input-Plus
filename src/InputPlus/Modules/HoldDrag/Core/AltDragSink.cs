using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace InputPlus.Modules.HoldDrag;

/// <summary>
/// 拖拽引擎本体 —— 把 AltSnap / altDrag 的 hooks.c 搬成一份 IInputSink。
///
/// 移植来源：AltSnap（https://github.com/RaymondGillibert/AltSnap，GNU GPL v3 或更新版本，
/// Copyright (C) 2022 Raymond Gillibert；上游 AltDrag Copyright (C) 2015 Stefan Sundin）。
/// 行号注释里带「AltSnap」的指 AltSnap-main/hooks.c，其余的沿用更早的 altdrag-master/hooks.c。
///
/// 最重要的一条和旧引擎相反：**全部在钩子回调里同步做完**。
/// 旧的 DragEngine 把鼠标事件塞进工作线程的消息队列，队列一积压，松手之后窗口还要
/// 追着几十毫秒前的坐标跑一段；原版 hooks.c 从钩子里直接算几何、直接 MoveWindow，
/// 天生没有这条队列。这份代码照这个结构写。
///
/// 对应关系（hooks.c 行号）：
///   OnKeyboard  → :930-1097（触发键 / Shift / Space / Esc / Ctrl）
///   OnMouse     → :1099-1912（按键分派、抽帧、起拖、松手）
///   MoveMouse   → :632-928（每帧几何 + MoveWindow）
///   :1999-2008 的 MOVE_TIMER（100ms 补帧）在这里是 System.Threading.Timer。
/// </summary>
internal sealed class AltDragSink : IInputSink, IDisposable
{
	/// <summary>
	/// hooks.c:1853 的 MOVE_TIMER 间隔（毫秒）。原版只在 MoveRate/ResizeRate &gt; 1 时起它，
	/// 这里常起：既补帧（钩子被摘、别的程序 SetCursorPos 挪光标时把窗口追上去），
	/// 也顺手做「up 丢了」的体检。它只在**光标真的动了**的时候才写窗口，
	/// 所以空闲时不会凭空产生帧 —— 这是原版 MOVE_TIMER 里 state.prevpt 那句的作用。
	/// </summary>
	private const int MoveTimerMs = 100;

	/// <summary>一帧写窗口超过这个时长就记一次日志，用来抓"慢窗口"（实测 kelivo 一次 WM_SIZE 要一百多毫秒）。</summary>
	private const int SlowWriteMs = 30;

	/// <summary>
	/// 「up 丢了」的体检只有在**钩子也安静了**之后才算数（毫秒）。
	///
	/// 只看 GetAsyncKeyState 会误杀：注入输入（SendInput 脚本、宏）、触控板轻点拖动、
	/// 画笔、远程桌面/向日葵这一类环境里，物理键状态会稳定读回「松」，而钩子明明还在送事件。
	/// 只凭那个读数收尾，现象就是「拖一下就断」—— 而事件还在来就说明手还在拖。
	/// </summary>
	private const int LostUpSilenceMs = 400;

	private const int RestoreTimerDelayMs = 1000;

	private const uint SendTimeoutMs = 200u;

	private const string TooltipsClass = "tooltips_class32";

	private static readonly int CodeMove = Actions.ToCode(Actions.Move);

	private static readonly int CodeResize = Actions.ToCode(Actions.Resize);

	private readonly Func<AppConfig?> _config;

	/// <summary>钩子线程与两个定时器共用：几何必须串行，否则两帧交错会把窗口写成中间态。</summary>
	private readonly object _gate = new object();

	// —— sharedstate（hooks.c:107-111 + state 结构）：整个拖动期间的状态 ——
	private bool _alt;

	private bool _activated;

	private bool _blockAltUp;

	private bool _blockMouseUp;

	/// <summary>这次拖的是哪个鼠标键。BeginDrag 记下，"up 丢了"的体检要用它复查物理键状态。</summary>
	private MouseButton _dragButton;

	/// <summary>
	/// 写入线程连续读到「鼠标键已经松开」的次数：三次、且钩子已经安静 LostUpSilenceMs，
	/// 才认定那次 up 真的没送到（钩子被系统摘掉 / 被安全软件拦掉）。
	/// </summary>
	private int _lostUpTicks;

	/// <summary>
	/// "up 丢了"的体检只在真的按过物理键时才有意义。自检/脚本注入的拖动没有真实的键按下，
	/// GetAsyncKeyState 永远读到松 —— 这时候查下去会把正常拖动当成"up 丢了"掐掉，
	/// 所以体检先解着，只要哪一帧读到键真的按下就武装起来（真实使用第一帧就武装）。
	/// </summary>
	private bool _lostUpArmed;

	/// <summary>鼠标钩子最后一次送来事件的时刻（TickCount64）。「up 丢了」的体检靠它判断钩子是不是真的安静了。</summary>
	private long _lastMouseTick;

	private bool _ignoreCtrl;

	private bool _shift;

	private bool _ctrl;

	private bool _ctrlIsTrigger;

	/// <summary>
	/// 物理修饰键状态：只由键盘钩子写，任意线程读（和触发键那对状态同一个理由）。
	///
	/// 为什么必须自己记：MoveMouse（Ctrl 夹屏 / Shift 拉满档）会被 100ms 的补帧定时器在线程池
	/// 线程上调用，而 GetAsyncKeyState 在那个线程上会稳定读回 0 —— 实测同一毫秒内 UI 线程
	/// 0xFFFF8000、线程池线程 0x0（见 _triggerDownSeen 那段注释）。altdrag 在钩子/窗口消息
	/// 上下文里读所以没这个问题，我们的补帧是独立线程，只能自己记。
	/// </summary>
	private volatile bool _ctrlPhys;

	private volatile bool _shiftPhys;

	private int _snap;

	private int _action;

	private nint _hwnd;

	private AltState? _state;

	private Native.POINT _clickPoint;

	private long _clickTick;

	private Native.POINT _prevPoint;

	private long _frames;

	/// <summary>
	/// hooks.c:1120 的 state.updaterate：每来一个鼠标移动事件 +1，攒到 rate 个才真写一帧。
	/// 这是原版唯一的抽帧机制 —— 事件计数，不是时间片。
	/// </summary>
	private int _updaterate;

	/// <summary>
	/// 本次拖拽里 `WM_SYNCPAINT` 连续超时的次数（H1，2026-12-03）。
	///
	/// `WriteWindow` 在 `AsyncWindowPos` 分支写完窗口后会同步等一次 `WM_SYNCPAINT`
	/// （上限 120ms），目的是让"重窗口"别把 WM_MOVE 队列堆成一串、松手后还在滑。
	/// 但目标窗口已经卡死时，这个等待就变成**每帧 120ms 的纯损失** ——
	/// 低级钩子回调被拖过摘钩线，整台机器的鼠标都跟着排队。
	/// 连续三次都等不到就直接放弃这一项（本次拖拽内不再等），
	/// 卡死的窗口本来也画不出什么，让它自己慢慢消化更安全。
	/// </summary>
	private int _syncPaintMisses;

	/// <summary>本次拖拽已经写了几帧（H2：首帧必写，见抽帧那段）。</summary>
	private int _dragWrites;
	private const int SyncPaintMaxMisses = 3;

	/// <summary>自检用：节流真的生效过几次。</summary>
	private static long _throttleSleeps;

	/// <summary>自检用：节流一共打算睡多少毫秒（只统计，不等于真睡了这么久）。</summary>
	private static long _throttleSleptMs;

	/// <summary>
	/// 自检用：置 false 后节流**只计数不真睡** —— 拖拽 E2E 一帧一帧地跑，
	/// 真按上限 255ms 一帧睡下去会把整组自检拖慢几十倍。
	/// 默认 true = 生产行为就是真睡。
	/// </summary>
	internal static bool ThrottleSleepForTest { get; set; } = true;

	/// <summary>自检用：节流生效次数 / 累计计划睡眠毫秒数。</summary>
	internal static long ThrottleSleeps => Interlocked.Read(ref _throttleSleeps);

	/// <summary>自检用：节流累计计划睡眠毫秒数。</summary>
	internal static long ThrottleSleptMs => Interlocked.Read(ref _throttleSleptMs);

	/// <summary>
	/// hooks.c:3768 / hooks.c:4040 的 state.moving == DRAG_WAIT：起手那一刻不跟手，
	/// 要等光标离开按下点超过 DragOutThresholdPx 才「解锁」开始移动窗口。
	/// DragThreshold 默认 1，但只对「本来就贴着屏幕边」的窗口生效，所以日常感觉不到延迟。
	/// </summary>
	private bool _dragWait;

	/// <summary>上一次移动事件的 msg-&gt;time，给 RezTimer==1/3 的「时间戳变了才写」用。</summary>
	private uint _lastEventTime;

	/// <summary>
	/// hooks.c:1999-2008 的 MOVE_TIMER。拖动期间每 MoveTimerMs 一拍：
	/// 光标和上次记下的位置不一样才补一帧（原版就是这一句），顺带体检 up 有没有丢。
	/// </summary>
	private Timer? _moveTimer;

	/// <summary>最近一次鼠标事件给的坐标（GetCursorPos 读不到时的兜底）。</summary>
	private Native.POINT _pendingPoint;

	/// <summary>慢帧计数，只用来限流日志。</summary>
	private int _slowWrites;

	private Timer? _restoreTimer;

	private bool _disposed;

	/// <summary>1 = 触发键正按着。钩子线程写、别的模块读，所以走 Interlocked。</summary>
	private int _triggerHeld;

	/// <summary>v1.6.0：按着触发键、但还没到长按阈值的那一段（转正之前先吞住）。</summary>
	private bool _triggerPending;

	// v1.6.1：这一次还没转正的按压，到底有没有把触发键吞住。
	// 只有真吞过，抬起时才需要补发一个「按下+抬起」；没吞过再补就是两个回车。

	private int _pendingVk;

	/// <summary>
	/// v1.7.0「吞掉触发键」：这一次按压的触发键是我们吃掉的（设置里打开了 SwallowTrigger）。
	///
	/// 为什么要有这个字段：吞键是可选项，关着的时候行为必须和 v1.6.1 一模一样 ——
	/// 触发键即时透传、抬起不补发。所以「吞没吞过」得按次记账，不能只看配置。
	/// 抬起时只有它 true 才 return true（吞掉 keyup），也才有资格补发。
	/// </summary>
	private bool _triggerSwallowed;

	/// <summary>
	/// v1.7.0：这一次按压已经补发过一次按键了。长按定时器取消、设备白名单取消、抬起补发
	/// 三条路都可能想补发，同一次按压只允许补一次 —— 否则用户按一下 Enter 打出两个回车。
	/// </summary>
	private bool _triggerReplayed;

	/// <summary>
	/// v1.7.0：这一次按压真的起过拖（BeginDrag 走通了）。
	///
	/// 为什么不在 keyup 时看 _action：拖动在**鼠标抬起**时就收尾了（ResetDragState 把 _action 清成
	/// None），而触发键往往还按着几十毫秒 —— keyup 那一刻看 _action 永远看到 None，
	/// 于是一次正常的「按住拖窗口」会被误判成短按，白白补发一个回车（自检实测过）。
	/// 起拖那一刻记账才是准的。
	/// </summary>
	private bool _triggerDragSeen;

	private AppConfig? _pendingConfig;

	private Timer? _triggerTimer;

	/// <summary>长按回调抢不到 _gate 时的重排次数。</summary>
	private int _tickRetry;

	/// <summary>
	/// 触发键的按下状态，只由钩子回调写入（钩子线程写、任意线程读）。
	///
	/// 为什么不拿 GetAsyncKeyState 当主判据：异步键状态是跟着线程/输入队列走的 ——
	/// 长按定时器跑在线程池线程上，在**那个线程**读同一个键会稳定地读回 0
	/// （实测同一毫秒内：UI 线程 0xFFFF8000，Timer 线程 0x0）。于是
	/// 「按够 TriggerHoldMs 转正」这一步永远失败，用户看到的就是「按住拖拽完全没反应」。
	/// 钩子回调收到的 WM_KEYDOWN/WM_KEYUP 才是这件事最权威的来源，用它。
	/// </summary>
	private volatile bool _triggerDownSeen;

	/// <summary>钩子最后一次看到的触发键状态（true = 按下）。</summary>
	private volatile bool _triggerDown;

	/// <summary>钩子最后一次收到触发键事件的 TickCount（自动重复会不停刷新它）。</summary>
	private long _triggerEventTick;

	/// <summary>
	/// 这次按压的触发键是哪只键盘发出的 —— 由线程池线程**异步**解析后写进来。
	///
	/// 为什么不能同步问：设备解析要等 Raw Input 的 WM_INPUT（钩子永远比它早到），
	/// KeyboardDeviceTracker.ResolveDevice 里是 Thread.Sleep(1) 轮询，而系统定时器
	/// 精度只有 15.6ms —— 60 轮实际要 900 多毫秒。这段等待如果发生在键盘钩子回调里，
	/// 就是**全系统键盘卡住将近一秒**（实测 18:10:21.723 → 22.639），而且鼠标钩子
	/// 也因此晚装了一步，用户那一下点击已经过去了。
	/// 现在钩子回调里只读上一次算好的结果，解析放到线程池上跑，200ms 的长按窗口足够。
	/// </summary>
	private volatile bool _triggerDeviceAllowed = true;

	/// <summary>本次按压的设备是否已经解析出来了（false = 还没结论，按"放行"处理）。</summary>
	private volatile bool _triggerDeviceKnown;

	/// <summary>设备解析的代号：新一次按压会作废上一次还没跑完的解析。</summary>
	private int _deviceGen;

	/// <summary>钩子这么久没再见过触发键的任何一个事件，就当它已经松开了（防漏 up 卡死）。</summary>
	private const long TriggerIdleLimitMs = 60000L;

	/// <summary>v1.6.0：把按键解析成设备标识（AppHost 接的是 KeyboardDeviceTracker）。null = 不区分设备。</summary>
	internal static Func<int, string?>? DeviceResolver;

	/// <summary>
	/// 自检桩：设了之后「补发按键」不真发，交给它记账 —— 不然自检会往当前前台窗口敲一串回车。
	/// </summary>
	internal static Action<int>? ReplayProbeForTest = null;

	/// <summary>自检用：不移动真实光标也能喂坐标（null = 用 GetCursorPos）。</summary>
	internal static Func<Native.POINT?>? CursorProbeForTest = null;

	/// <summary>自检用：冒充"触发键还按着"（null = 真去问 GetAsyncKeyState）。</summary>
	internal static Func<bool>? TriggerProbeForTest = null;

	/// <summary>自检用：假造鼠标键的物理状态；null 就走 GetAsyncKeyState。</summary>
	internal static Func<MouseButton, bool>? ButtonProbeForTest = null;

	/// <summary>
	/// 自检用：**无条件**允许拖拽本进程自己的窗口，绕开 <see cref="DraggableOwnWindow"/>。
	///
	/// 正常运行时要走判据（HUD / 自绘弹层仍然跳过），而 SelfTest.HoldDrag 的靶子是本进程
	/// 造的一个 STATIC 窗口 —— 它没有标题栏，按新判据本来就不该被拖，所以那里要把它打开。
	/// </summary>
	internal static bool DragOwnWindowForTest = false;

	/// <summary>
	/// 自检用：**上一次按下为什么没能起手**（哪一道闸挡住的，起手成功就是空串）。
	///
	/// 存在的理由：那几条「按下就接管 / 按下就已经在拖动」的断言一旦红，现场只剩一个 false，
	/// 而 BeginDrag 里有十来个 return false —— 黑名单、触发键复核、自己家的浮层、
	/// 坐标下根本不是我们的窗口……每一种的处置完全不同，靠猜要白跑好几轮自检。
	/// 这里把挡路的那一条落下来，断言红的时候直接带上（只读诊断，不影响任何行为）。
	/// </summary>
	internal string LastBeginSkipForTest => _beginSkip;

	private volatile string _beginSkip = string.Empty;

	/// <summary>
	/// 按需装卸鼠标钩子（altdrag hooks.c:956 的 HookMouse / :1078 的 UnhookMouse 同款）。null = 不装。
	/// </summary>
	private readonly Action<bool>? _mouseHookWanted;

	internal AltDragSink(Func<AppConfig?> config, Action<bool>? mouseHookWanted = null)
	{
		_config = config;
		_mouseHookWanted = mouseHookWanted;
	}

	/// <summary>
	/// 告诉钩子引擎「接下来要收鼠标事件了 / 不用了」。
	///
	/// 为什么长按计时阶段（还没转正）就得装：兜底路径是在鼠标按下那一刻才 ArmTrigger 的，
	/// 靠的正是这一下点击本身 —— 鼠标钩子没装，这一下永远进不来。
	/// </summary>
	private void WantMouseHook(bool wanted)
	{
		try
		{
			_mouseHookWanted?.Invoke(wanted);
		}
		catch (Exception ex)
		{
			Log.Error(ex);
		}
	}

	/// <summary>
	/// 触发键此刻是否按着 —— 给「鼠标手势」让路用：按着触发键说明用户要拖窗口，
	/// 这颗鼠标键不能再被当成手势起笔（否则按住 Enter 点右键会画出手势）。
	/// </summary>
	internal bool TriggerHeld
	{
		get
		{
			if (Interlocked.CompareExchange(ref _triggerHeld, 0, 0) == 0)
			{
				return false;
			}
			/* 锁存位是"按下置 1、抬起清 0"的跨线程旗子，可抬起那一下未必送得到：
			 * 钩子被系统摘掉重装、被安全软件拦掉、前台在拖动中被别的程序抢走焦点……
			 * 旗子留在 1 上，鼠标手势就会被**永久**让路 —— 用户看到的现象正是
			 * "按住拖拽用过一次之后，鼠标手势全都画不出来了，非得重启"。
			 * 所以没在拖的时候用钩子自己记的按下/抬起复核一次
			 * （TriggerStillHeld 带 60 秒空闲兜底），确认触发键早松了就放下旗子。 */
			if (_action != Actions.CodeNone)
			{
				return true;
			}
			AppConfig? appConfig = _config();
			if (appConfig == null)
			{
				return true;
			}
			if (TriggerStillHeld(appConfig))
			{
				return true;
			}
			Interlocked.Exchange(ref _triggerHeld, 0);
			HookProbe.W("TriggerHeld：锁存位是上一次没收尾留下的，触发键其实已经松了 —— 清掉，让鼠标手势重新接管");
			return false;
		}
	}

	internal bool IsDragging
	{
		get
		{
			lock (_gate)
			{
				return _action != Actions.CodeNone;
			}
		}
	}

	internal int ActionForTest
	{
		get
		{
			lock (_gate)
			{
				return _action;
			}
		}
	}

	/// <summary>
	/// 自检用：这一次按压还在「长按计时」里（还没转正）。
	///
	/// 为什么要暴露它：v1.7.1 修的正是"自动重复把已经转正的那次按压重新打回 pending"，
	/// 而那个状态只能从这里看 —— 只看 TriggerHeld 是看不出来的（转正了它也是 true）。
	/// </summary>
	internal bool PendingForTest => _triggerPending;

	/// <summary>自检用：这一次按压是否已经转正（_alt），和 <see cref="TriggerHeld"/> 分开看。</summary>
	internal bool ArmedForTest => _alt;

	internal int SnapForTest
	{
		get
		{
			lock (_gate)
			{
				return _snap;
			}
		}
	}

	internal nint TargetForTest
	{
		get
		{
			lock (_gate)
			{
				return _hwnd;
			}
		}
	}

	/// <summary>自检要看的拖动状态（缩放起的那条边/那条轴，九宫格一次定死）。</summary>
	internal AltState? StateForTest
	{
		get
		{
			lock (_gate)
			{
				return _state;
			}
		}
	}

	internal long FramesWritten => Interlocked.Read(ref _frames);

	/// <summary>
	/// 自检用：当前锚点（上一帧用的光标位置）。窗口写完把光标挤走时它必须跟着更新，
	/// 否则补帧定时器会把"被挤出来的位移"当成用户又拖了一下，一圈一圈往外推。
	/// </summary>
	internal Native.POINT AnchorForTest => _prevPoint;

	/// <summary>
	/// 自检用：伪造"按下那一下到了、抬起那一下丢了"的僵尸锁存位。
	/// <paramref name="stillDown"/> 是钩子自己记的状态；false 表示触发键其实早松了。
	/// </summary>
	internal void FakeTriggerForTest(bool latch, bool stillDown)
	{
		Interlocked.Exchange(ref _triggerHeld, latch ? 1 : 0);
		_triggerDownSeen = true;
		_triggerDown = stillDown;
		Interlocked.Exchange(ref _triggerEventTick, Environment.TickCount64);
	}

	// ---------------- 键盘（hooks.c:930-1097） ----------------

	public bool OnKeyboard(bool down, ref Native.KBDLLHOOKSTRUCT kb)
	{
		AppConfig? appConfig = _config();
		if (appConfig == null)
		{
			return false;
		}
		// 自己补发的假 Ctrl 正在路上：那是 MasqueradeAsControl 干的，不是用户在按 Ctrl。
		if ((kb.flags & Native.LLKHF_INJECTED) != 0 && AltDragCore.InjectedBurst)
		{
			return false;
		}
		/* 探针：这一条在**每个**键盘事件上都走（用户打字时每秒十几次，全机生效），
		 * 而 HookProbe.W 内部才判 Enabled —— 实参在调用前就求值，探针关着也照样
		 * 拼一次字符串、做一次 ToString("X")。和 WriteWindow 那条同一类问题
		 * （审计 B 缺陷 4）：低级钩子回调只有 300ms 预算，热路径上的拼接先短路。 */
		if (HookProbe.Enabled)
		{
			HookProbe.W("sink.KB down=" + down + " vk=" + kb.vkCode + " flags=0x" + kb.flags.ToString("X"));
		}
		lock (_gate)
		{
			try
			{
				return HandleKey(appConfig, down, kb);
			}
			catch (Exception ex)
			{
				Log.Error(ex);
				return false;
			}
		}
	}

	private bool HandleKey(AppConfig cfg, bool down, Native.KBDLLHOOKSTRUCT kb)
	{
		int vk = (int)kb.vkCode;
		bool triggerHit = KeysUtil.MatchesKeyboard(cfg.TriggerKey, kb);
		/* 同上：HandleKey 也是**每个**按键都进（不只是触发键），而且这一条要多拼 8 段。
		 * 探针关着时一次分配都不做。 */
		if (HookProbe.Enabled)
		{
			HookProbe.W("HandleKey down=" + down + " vk=" + kb.vkCode + " trigger=" + cfg.TriggerKey + " hit=" + triggerHit + " alt=" + _alt + " pending=" + _triggerPending + " activated=" + _activated + " action=" + _action);
		}
		if (triggerHit)
		{
			// 触发键的权威状态只在这里更新：钩子线程收到什么就是什么。
			// 自动重复会一遍遍发 down，正好用它刷新「还按着」的时间戳。
			bool wasDown = _triggerDown;
			_triggerDown = down;
			_triggerDownSeen = true;
			Interlocked.Exchange(ref _triggerEventTick, Environment.TickCount64);
			if (down)
			{
				// v1.7.0「吞掉触发键」：设置里打开后，触发键的这一下不再送给前台窗口。
				// 出厂仍是关：Enter 当触发键时用户首先要能打字，吞键是给「不想让前台看到我按了它」的人用的。
				if (!wasDown)
				{
					_triggerSwallowed = cfg.SwallowTrigger;
					_triggerReplayed = false;
					_triggerDragSeen = false;
				}
				// v1.6.1：触发键默认即时透传 —— 不吞、不补发（SwallowTrigger=false 时就是老行为）。
				//
				// v1.6.0 是「按下先吞住，够 TriggerHoldMs 才算按住，不够就在抬起时补发一个回车」。
				// 用户感受就是「按 Enter 要愣一下才出来」；补发再被 UIPI（前台是管理员窗口）
				// 或者安全软件挡一下，这一下回车就彻底没了 —— 于是「Enter 功能失效」。
				// 触发键出厂就是 Enter，它本身得能随时打字：这里一律 return false，让系统照常
				// 把键送到前台；「按住」靠物理键状态（TriggerStillHeld）判断，一样能起手。
				if (_activated && !_alt && _action != Actions.CodeNone)
				{
					_alt = true;
				}
				if (_activated && _alt)
				{
					/* hooks.c:1015-1017 这里是 return 1：**拖动期间触发键的自动重复要吞掉**。
					 *
					 * 移植时改成了 return false（想让触发键「随时能打字」），代价是：按住触发键拖窗口的
					 * 那一两秒里，键盘每 30ms 发一次自动重复，全部原样送给前台窗口。触发键出厂是 Enter，
					 * 前台就收到一串回车 —— 在对话框里是「点了确定」，在编辑器里是一堆空行，在游戏里是乱开界面。
					 *
					 * 第一下 keydown 仍然照常透传（见下面 return false 那段注释），被吞的只有自动重复。
					 * 键码相同的 L/R 变体也算同一个键 —— AltDrag 的 Hotkeys 表里同样不分左右。 */
					return true;
				}
				// v1.6.0 设备范围：只认勾中的那几台键盘发出的触发键（配置留空 = 所有键盘）。
				//
				// v1.6.3：这里**不阻塞**。设备解析要等 Raw Input 慢半步到，同步等就要在
				// 键盘钩子回调里 Sleep 900ms（全系统键盘停摆）。改成：回调里只读上一次
				// 已经算好的结论，解析丢到线程池；200ms 后的长按定时器上再核对一次。
				if (!wasDown)
				{
					_triggerDeviceKnown = false;
					_triggerDeviceAllowed = true;
					KickDeviceResolve(cfg, (int)kb.vkCode);
				}
				if (_triggerDeviceKnown && !_triggerDeviceAllowed)
				{
					HookProbe.W("HandleKey：设备不在允许范围，放行。cfg.Device=" + cfg.Device);
					// 这一行是排障的关键：「设置里只勾了某一只键盘，用户换了一把按触发键」时，
					// 现象就是彻底没反应，而日志里必须能看出来原因。
					Log.Info("按住拖拽：这次触发键不是配置里勾选的键盘发出的（只认：" + cfg.Device + "），本次忽略");
					// 吞键模式下这一下按下已经被我们吃掉了，但这只键盘不在白名单里：它的触发键
					// 就该照常打字，所以补发一次把按键还回去，后面的自动重复也恢复透传。
					if (_triggerSwallowed)
					{
						ReplaySwallowedTap(vk);
						_triggerSwallowed = false;
					}
					return false;
				}
				// v1.6.0 长按阈值：先起个定时器，按够了才转正。
				if (cfg.TriggerHoldMs > 0)
				{
					// 键盘自动重复会一遍遍进来：已经在计时就别把阈值重新数一遍，
					// 否则按住不放永远转正不了（v1.6.0 的老 bug）。
					//
					// v1.7.1：**已经转正过**（_alt）就更不能再开一轮计时。
					// 以前这里只看 _triggerPending，而 ArmTrigger 转正时正好把它清掉了，
					// 于是按住不放时每一个自动重复都会重新点着一轮 200ms 计时：
					//   · 每 200ms 又"转正"一次 —— 日志里一串「触发键已按住」；
					//   · 松手那一下 pending 正醒着，被当成短按（见下面抬起那段），
					//     _alt/_triggerHeld 就再也不放下来了。
					if (!_triggerPending && !_alt)
					{
						BeginPendingTrigger(cfg, (int)kb.vkCode);
						HookProbe.W("HandleKey：开始长按计时 " + cfg.TriggerHoldMs + "ms");
					}
					return _triggerSwallowed;
				}
				// 阈值 0 = 按下即生效。但设备还没解析完就先别转正：否则「没勾的键盘」
				// 会在阈值 0 下先接管一次，再被长按定时器撤销，等于漏拦。
				// 解析结果回来的那一刻由 KickDeviceResolve 的回调补上一次转正。
				// 已经在按住（自动重复又发了一次 keydown）就别再转正一遍：那只会多刷一行日志，
				// 还会把 _blockAltUp/_blockMouseUp 这些"这一笔拖动"的旗子重新拍平。
				if (_triggerDeviceKnown && !_alt)
				{
					ArmTrigger(cfg);
				}
				return _triggerSwallowed;
			}
			// 这次按压还没到阈值就松开了 = 一次普通按键。
			// 没开吞键时前台本来就已经收到，这里只收拾自己的状态；开了吞键则相反 ——
			// keydown 被我们吃了，抬起时必须补发一次「按下+抬起」，用户按 Enter 还是得到一个回车。
			//
			// v1.7.1：**抬起这一下必须永远把「按住」放掉**。
			// 以前这里是"pending 就 return"，而 `_alt` 只在下面那段里清 —— 于是只要松手时
			// pending 醒着（自动重复把计时又点着了，或者按下鼠标那一刻的兜底刚转正），
			// `_alt`/`_triggerHeld` 就留在 1 上：钩子自己记的按下状态已经是"松开"，
			// 之后每一次按下鼠标都会在 BeginDrag 的「触发键复查」那一关被无声拦掉 ——
			// 用户看到的就是「按住拖拽用着用着彻底没反应，只有重启才好」。
			// 现场日志里对得上的形态：只有一串「触发键已按住」，既没有「已松开」也没有「接管」。
			bool triggerWasArmed = _alt;
			bool swallowedUp = _triggerSwallowed;
			_triggerSwallowed = false;
			if (_triggerPending)
			{
				// 没转正过：真·短按。吞过就把这一下按键还给前台，到此为止。
				// 转正过：只是"转正之后 pending 又被点着了"，不能当成短按 —— 继续往下放状态。
				CancelPendingTrigger(replay: swallowedUp && !triggerWasArmed);
				if (!triggerWasArmed)
				{
					return swallowedUp;
				}
				_triggerSwallowed = swallowedUp;
			}
			// 用户排障时最想知道的一件事：触发键到底有没有松开。这行和 BeginDrag 的"接管"结对出现，
			// 只看到"接管"、后面没有"已松开"，就说明 keyup 压根没送到钩子（钩子被系统摘了/被别的程序抢了）。
			Log.Info("按住拖拽：触发键已松开（action=" + _action + "）");
			{
				// 已经起拖（不管是真拖了窗口还是只按了鼠标键）就说明这一下是「按住」，
				// 抬起不能再补发 —— 否则拖完窗口前台白白收到一个回车。
				bool dragged = _triggerDragSeen || _action != Actions.CodeNone;
				// hooks.c:1064-1082：还有别的触发键按着就不收尾；否则把"用户按着触发键"瞒过去，
				// 然后只把 alt 放下 —— 拖动本身要继续，直到鼠标键松开（原版就是这样）。
				if (_blockAltUp || _action != Actions.CodeNone)
				{
					AltDragCore.MasqueradeAsControl(_state);
					_ignoreCtrl = false;
				}
				_alt = false;
				Interlocked.Exchange(ref _triggerHeld, 0);
				if (_action == Actions.CodeNone)
				{
					// 触发键松了、手也没在拖：ResetDragState 顺手把鼠标钩子卸掉（hooks.c:1084-1086 同款）。
					ResetDragState();
				}
				// 吞键 + 这一下从头到尾没起拖（含阈值 0 的「按下即接管」）：补一个完整的按键。
				if (swallowedUp && !dragged)
				{
					ReplaySwallowedTap(vk);
				}
				return swallowedUp;
			}
		}

		// 修饰键的物理状态无条件记账：altdrag 里这两段都在 state.alt 闸门之外（hooks.c:958-968 / 1053-1059）。
		// 老实现把它们藏在 `if (!_alt) return false` 后面，于是踩了两个坑：
		//   1) 「先按住 Shift/Ctrl、再按触发键起拖」这条最常见的顺序，那一次 keydown 直接丢了；
		//   2) 低级键盘钩子送来的是 VK_LSHIFT/VK_LCONTROL 这类左右分开的键码（altdrag 用的就是它们），
		//      只写 case VK_SHIFT / case VK_CONTROL 永远进不去 —— Shift 拉满档、Ctrl 夹屏因此从没生效过。
		bool isShiftVk = vk == Native.VK_SHIFT || vk == Native.VK_LSHIFT || vk == Native.VK_RSHIFT;
		bool isCtrlVk = vk == Native.VK_CONTROL || vk == Native.VK_LCONTROL || vk == Native.VK_RCONTROL;
		if (isShiftVk)
		{
			_shiftPhys = down;
		}
		else if (isCtrlVk)
		{
			_ctrlPhys = down;
		}

		if (isShiftVk)
		{
			if (down)
			{
				// hooks.c:958-963：Shift 无条件拉满吸附档位（不看是不是在拖）。
				_snap = 3;
				if (!_shift)
				{
					_shift = true;
					// hooks.c:2837：记下按下 Shift 那一刻的光标点 —— 四向扩张时用它锁住 x 轴。
					if (_state != null)
					{
						_state.ShiftPoint = CursorOrZero();
						_state.LockX = true;
					}
					RequestFrame();
				}
				// hooks.c:965-968：拖动中按下 Shift 要吞掉，否则窗口会收到 Shift 去改输入法/选区。
				if (_alt && _action != Actions.CodeNone)
				{
					return true;
				}
			}
			else
			{
				// hooks.c:1088-1091：抬起复位档位并补一帧，否则窗口停在"拉满"那一帧上。
				_shift = false;
				_snap = cfg.AutoSnap;
				// hooks.c:1088-1091：抬起之后不再锁轴。
				if (_state != null)
				{
					_state.LockX = false;
				}
				RequestFrame();
			}
			return false;
		}

		if (vk == Native.VK_SPACE)
		{
			// hooks.c:970-975：空格临时关掉吸附（这次拖动剩下的时间都关），拖的时候连键一起吞掉。
			if (down && _snap != 0 && (_action != Actions.CodeNone || _activated))
			{
				_snap = 0;
				if (_action != Actions.CodeNone)
				{
					return true;
				}
			}
			return false;
		}

		if (vk == Native.VK_ESCAPE)
		{
			// hooks.c:976-980：Esc 直接放弃这次拖动，而且**不吞**这个键 —— 原版这里同样不看 state.alt。
			if (down && _action != Actions.CodeNone)
			{
				CancelDrag();
			}
			return false;
		}

		if (isCtrlVk)
		{
			// hooks.c:984-993 按下 / 1053-1059 抬起。
			HandleCtrl(cfg, down);
		}
		return false;
	}

	/// <summary>hooks.c:984-993 / 1052-1059：按住 Ctrl 把光标夹在按下那一刻的显示器里。</summary>
	private void HandleCtrl(AppConfig cfg, bool down)
	{
		if (down)
		{
			if (_action != Actions.CodeNone && !_ignoreCtrl && !_ctrl)
			{
				if (_state != null)
				{
					_state.Locked = false;
					// hooks.c:988 只写了一个 origin.maximized=0，可我们的自动最大化读的是"起手时那一份"，
					// 两个都得清，否则按住 Ctrl 拖过界照样会把窗口搬到新屏再最大化。
					_state.OriginMaximized = false;
					_state.OriginMaximizedAtStart = false;
					Native.POINT pt = CursorOrZero();
					_state.OriginMonitor = Native.MonitorFromPoint(pt, Native.MONITOR_DEFAULTTONEAREST);
					// hooks.c:2892：按住 Ctrl 那一刻的光标点，四向扩张时用它锁住 y 轴。
					_state.CtrlPoint = pt;
					_state.LockY = true;
				}
				if (_hwnd != IntPtr.Zero)
				{
					Native.SetForegroundWindow(_hwnd);
				}
				RequestFrame();
				_ctrl = true;
			}
		}
		else
		{
			if (_action != Actions.CodeNone && !_ignoreCtrl)
			{
				RequestFrame();
			}
			if (_state != null)
			{
				_state.LockY = false;
			}
			_ctrl = false;
		}
	}

	// ---------------- 鼠标（hooks.c:1099-1912） ----------------

	public bool OnMouse(int msg, ref Native.MSLLHOOKSTRUCT ms)
	{
		/* 「上一次按下为什么没能起手」在**入口**就清掉，而不是只在 BeginDrag 里清。
		 *
		 * 因为不是每条路都走到 BeginDrag：没配动作、`_config()` 为 null、事件不是按下、
		 * 甚至是被别的分支先吞掉 —— 这些情况下 `LastBeginSkipForTest` 会留着上一轮的
		 * 旧值，断言红的时候就把人往完全错误的分支上引（自检里已经踩过一次：
		 * 抓点明明归我们自己，却打印出"黑名单"）。
		 * 这一行只影响诊断取值，不参与任何判断。 */
		_beginSkip = string.Empty;
		AppConfig? appConfig = _config();
		if (appConfig == null)
		{
			return false;
		}
		// 钩子把坐标换成了"本进程 DPI 空间"，几何一律用物理像素（和多显示器坐标同一套）。
		Native.POINT pt = CoordSpace.ToPhysical(ms.pt);
		// 钩子还活着的最直接证据：事件在来。「up 丢了」的体检（HealthCheckLostUp）拿它当前提，
		// 否则注入输入 / 触控板 / 远程桌面下会把正常拖动当成「up 丢了」掐掉。
		Interlocked.Exchange(ref _lastMouseTick, Environment.TickCount64);
		switch (msg)
		{
		case Native.WM_MOUSEMOVE:
			return OnMove(appConfig, pt, ms.time);
		case Native.WM_LBUTTONDOWN:
			return OnButton(appConfig, MouseButton.Left, down: true, pt);
		case Native.WM_LBUTTONUP:
			return OnButton(appConfig, MouseButton.Left, down: false, pt);
		case Native.WM_MBUTTONDOWN:
			return OnButton(appConfig, MouseButton.Middle, down: true, pt);
		case Native.WM_MBUTTONUP:
			return OnButton(appConfig, MouseButton.Middle, down: false, pt);
		case Native.WM_RBUTTONDOWN:
			return OnButton(appConfig, MouseButton.Right, down: true, pt);
		case Native.WM_RBUTTONUP:
			return OnButton(appConfig, MouseButton.Right, down: false, pt);
		case Native.WM_XBUTTONDOWN:
			return OnButton(appConfig, XButtonOf(ms), down: true, pt);
		case Native.WM_XBUTTONUP:
			return OnButton(appConfig, XButtonOf(ms), down: false, pt);
		case Native.WM_MOUSEWHEEL:
			/* 拖动中滚轮缩放（上游 AC_ZOOM / hooks.c:3649-3732）。
			 *
			 * 放的位置和其它 mouse 分支一样：都在 `_config()` 取到之后。delta 从
			 * mouseData 的高位字解（低位是类型标志），DeltaOf 按有符号 short 解释。
			 * 返回值语义与上游 DoWheelActions 一致：true = 吞掉滚轮，false = 原样放行。 */
			return OnWheel(appConfig, pt, WheelResize.DeltaOf(ms.mouseData));
		default:
			return false;
		}
	}

	private bool OnButton(AppConfig cfg, MouseButton button, bool down, Native.POINT pt)
	{
		int num = Actions.ToCode(cfg.ActionFor(button));
		lock (_gate)
		{
			try
			{
				// hooks.c:1487-1489：手上还有活儿的时候又按鼠标键 —— 吞掉。原版注释说得很直白：
				// Block mousedown so AltDrag.exe does not remove cursorwnd.
				if (down && _action != Actions.CodeNone)
				{
					_beginSkip = "手上还有一笔没收尾（_action=" + _action + "）—— 这一下被吞掉，没走起手";
					return true;
				}
				if (down)
				{
					_dragButton = button;
					_lostUpArmed = ButtonStillDown(button);
				}
				return down ? BeginDrag(cfg, num, pt) : EndDrag(cfg, num);
			}
			catch (Exception ex)
			{
				_beginSkip = "异常：" + ex.GetType().Name + "：" + ex.Message;
				Log.Error(ex);
				return false;
			}
		}
	}

	/// <summary>
	/// 拖动中滚轮缩放（AltSnap <c>AC_ZOOM</c> → <c>ActionZoom</c>，hooks.c:3649-3732）。
	///
	/// <para>**三个前置判断的顺序不能换**，它们一一对应上游 <c>DoWheelActions</c> 的三条
	/// "放行滚轮"路径（返回 0 = 交给 <c>CallNextHookEx</c>）：</para>
	/// <list type="number">
	/// <item><see cref="AppConfig.WheelResize"/> + <paramref name="delta"/> 非 0 —— 功能开关。
	/// 这里放行是最要紧的一条：滚轮和鼠标移动不同，**吞掉就没有第二次机会**，
	/// 用户想滚一下页面会彻底没反应（见 <see cref="AppConfig.WheelResize"/> 的说明）。</item>
	/// <item>正在拖：<c>_action</c> 是移动或缩放（hooks.c:4974 只在 <c>state.alt &amp;&amp; MOUVEMENT</c>
	/// 时走到）。没起拖时滚轮必须原样传出去，否则正常滚页面会全部失效。</item>
	/// <item>目标窗口能改大小（hooks.c:3651 的 <c>IsResizable</c> = 有 <c>WS_THICKFRAME</c>）。
	/// 没有这一条，滚轮会在一个改不了大小的窗口上被白吞，用户看不出任何反应。</item>
	/// </list>
	///
	/// <para>几何全部基于 <see cref="AltState.Track"/> 而不是 <c>GetWindowRect</c>：
	/// 这是"跟手"那条注释（<see cref="AltState.Track"/> 的文档）的同一根 —— 目标窗口晚一拍
	/// 也不会让滚轮缩放漂。Track 在这条路径上一定有效（起手时 <c>RecordOrigin</c> 已写好），
	/// 万一没有就当场读一次真实矩形补上。</para>
	///
	/// <para>Shift 取 <c>_shift</c> 而不用 <c>GetAsyncKeyState</c>：与文件里每一条 Shift 判断同源
	/// （键盘钩子按事件维护），不引入新的时序依赖。已知偏差：滚轮事件若比 Shift 的 keydown
	/// 先到，这一格会用上一拍的档位 —— 上游 `state.shift` 也是钩子事件维护的，同样有这个偏差。</para>
	/// </summary>
	/// <param name="cfg">当前配置（每帧从 <see cref="Func{AppConfig}"/> 取，改设置立刻生效）。</param>
	/// <param name="pt">
	/// 滚轮事件的光标位置。普通情形只用于探针：边在起手 <c>SetupResize</c> 时已经定好，
	/// 拖动中滚轮不该改边 —— 那会让"滚一格跳一下"。**例外**是最大化窗口那条路（hooks.c:3654）：
	/// 还原复用的就是 <c>SetupResize</c>，它末尾的 <c>Rebase</c>（= 上游 <c>SetEdgeAndOffset</c>）
	/// 会按这个点重选一次边；上游 <c>ActionZoom</c> 每一步也是拿 <c>state.prevpt</c> 重选，同构。
	/// </param>
	/// <param name="delta">滚轮位移，正 = 放大、负 = 缩小（见 <see cref="WheelResize.DeltaOf"/>）。</param>
	/// <returns>true = 吞掉这一下滚轮（上游返回 1）；false = 放行。</returns>
	private bool OnWheel(AppConfig cfg, Native.POINT pt, int delta)
	{
		// 钩子线程、补帧定时器和这两个定时器共用 _gate：几何必须串行。
		lock (_gate)
		{
			if (!cfg.WheelResize || delta == 0)
			{
				return false;
			}
			if (_action != CodeMove && _action != CodeResize)
			{
				return false;
			}
			AltState? alt = _state;
			if (alt == null || _hwnd == IntPtr.Zero || !Native.IsWindow(_hwnd))
			{
				return false;
			}
			if ((Native.GetWindowLong(_hwnd, Native.GWL_STYLE) & Native.WS_THICKFRAME) == 0)
			{
				return false;
			}
			if (!alt.TrackValid)
			{
				if (!Native.GetWindowRect(_hwnd, out var current))
				{
					return false;
				}
				alt.Track = current;
				alt.TrackValid = true;
			}

			Native.RECT rc = alt.Track;
			/* ---- 最大化窗口：先还原成「监视器工作区大小」，本格缩放继续（hooks.c:3653-3657）----
			 *
			 * 上游那五行：GetWindowRect(hwnd,&rc) → if (IsZoomed(hwnd)) RestoreToMonitorSize(hwnd,&rc)
			 * → ClearRestoreFlagOnResizeIfNeeded → SetEdgeAndOffset → CopyRect(&orc). 关键：
			 * **还原是就地改 rc，本格缩放接着跑，不 return**（缩小的那一格也照样算）。
			 *
			 * 复用 AltDragCore.SetupResize（起手那条路，AltDrag.cs:367-402），不新写还原逻辑：
			 * 它做 rcNormalPosition=… + showCmd=SW_RESTORE + SetWindowPlacement → MoveWindow(rcWork)
			 * → OriginWidth/OriginHeight → OriginMaximized=false → 末尾 Rebase（= 上游 :3657 的
			 * SetEdgeAndOffset，重定 EdgeX/EdgeY/OriginRight/OriginBottom）。
			 * RestoreToMonitorSize（hooks.c:2146-2183）就是「放进 MonitorFromWindow 的 rcWork、
			 * 返回前 FixDWMRect」；工作区已扣任务栏/AppBar，wnd=rcWork 同一件事。
			 *
			 * 两处既有差异**这次不动**（改了会波及拖动路径）：
			 *   · SetupResize 用 GetMonitorInfoAt(pt)（光标/滚轮所在屏），上游用 MonitorFromWindow(hwnd)；
			 *   · SetupResize 的 rcNormalPosition 写 rcMonitor，上游写 rcWork。
			 * 复用带来的副作用（起手那条路本来就有，照记）：Rebase 会把 StartPoint 挪到这一下的 pt
			 * （AdoptFollowAxis 的锚点），且用的 CenterFraction 是出厂值（SetupResize 不传 cfg）。 */
			if (Native.IsZoomed(_hwnd) || alt.OriginMaximized)
			{
				AltDragCore.SetupResize(alt, _hwnd, pt, ref rc);
			}

			/* 分母按 Shift 选；下限 T 里的 Shift 语义（1px）由 Step 自己按 shift 处理。
			 * 居中那条轴按 autoSnap=false 传（上游 CT 那个判断：居中模式不吃吸附死区），
			 * 否则居中缩放每格强制 ≥11px，用户会感觉"中间带滚起来特别粗"。 */
			int frac = _shift ? cfg.ZoomFracShift : cfg.ZoomFrac;
			int stepX = WheelResize.Step(rc.Width, frac, cfg.SnapThreshold,
				cfg.AutoSnap != 0 && alt.EdgeX != DragEdge.Center, _shift);
			int stepY = WheelResize.Step(rc.Height, frac, cfg.SnapThreshold,
				cfg.AutoSnap != 0 && alt.EdgeY != DragEdgeY.Center, _shift);

			// 最小/最大尺寸来自目标窗口自己的 WM_GETMINMAXINFO（起手时 QueryMinMax 问过一遍）。
			// 0 表示它没报（QueryMinMax 已经用系统指标兜过），这里不再二次兜 —— 只防 min > max。
			WheelResize.Apply(delta, stepX, stepY,
				alt.MinTrack.X, alt.MinTrack.Y, alt.MaxTrack.X, alt.MaxTrack.Y,
				ref rc, ref alt.EdgeX, ref alt.EdgeY);

			/* ---- 缩放之后吸边（hooks.c:3712-3719）：三步，逐条对应上游 ----
			 *   state.hwnd = hwnd;
			 *   state.snap = conf.AutoSnap;              ← 强制全档，**不是 _snap**
			 *   ResizeSnap(&x,&y,&width,&height, 阈值x, 阈值y);
			 *
			 * 为什么是 cfg.AutoSnap 而不是 _snap：空格在拖动中把 _snap 临时摁成 0，
			 * 而滚轮缩放这条路走的是「滚到边就贴上去」，上游在这里无条件回配置档 ——
			 * 空格关吸附对滚轮缩放不生效（与拖动路径的 _snap 不同，这是有意的）。
			 *
			 * 阈值不是 SnapThreshold 本身，是「这一格单边增量 − 1，封顶 SnapThreshold」
			 * （SnapThresholdFor）：非 Shift 时增量 ≥ T = SnapThreshold/2 + 1，故实际阈值≈一半，
			 * 吸住后下一格还能滚出去；Shift 细调 step=1 → 阈值 0 → 事实上不吸。 */
			int thX = WheelResize.SnapThresholdFor(stepX, cfg.SnapThreshold);
			int thY = WheelResize.SnapThresholdFor(stepY, cfg.SnapThreshold);
			// Center 轴的回退用「吸附前」那份（Apply 之后、SnapEngine 之前）。
			Native.RECT beforeSnap = rc;
			if (cfg.AutoSnap > 0 && (thX > 0 || thY > 0))
			{
				int gap = cfg.SnapGap;
				int x = rc.Left;
				int y = rc.Top;
				int w = rc.Width;
				int h = rc.Height;
				/* SnapGap.Expand/Shrink 包住 SnapEngine = 上游 ResizeSnap 自己那份 DWM 不可见边框补偿
				 * （hooks.c:1268-1281：EnumOnce(&borders) 取被拖窗口的边框再 InflateRect）。
				 * 我们这边**不要**再对 rc 做任何 borders 加减 —— SnapEngine 不做，OnWheel 也不做。 */
				SnapGap.Expand(gap, ref x, ref y, ref w, ref h);
				/* 这里的 alt.EdgeX/alt.EdgeY 是 Apply **翻过之后**的值，也就是「这一格动过的那条边」
				 * （Apply 的 Left 支动 rc.Right 再翻成 Right）—— 正好是 SnapEngine.Resize 的约定：
				 * 它四个分支按「传进来的那条边就是要吸的边」写（EdgeX==Left 吸 posx），
				 * 所以直接传，**不要**再自己镜像一次。 */
				if (thX > 0)
				{
					/* 上游是两个阈值一次 ResizeSnap；我们 SnapEngine.Resize 只有一个 threshold 参数
					 * （两条轴同一个值），本轮又不许改 SnapEngine 的签名 → 按轴各调一次：
					 * 把另一条轴传成 Center，SnapEngine 的四个分支都要求 Left/Right（或 Top/Bottom），
					 * Center 一个都不命中，那一轴完全不动。
					 * 为什么不能一次传 min(thX,thY)：400x300 的窗口 thX=20（封顶）、thY=17，
					 * 右边落在屏外 17px 时严格不等号 `right-17 < 边界` 判不中 → 该吸的不吸；
					 * 也不能传 max：阈值 > 那一格的步长 → 吸住之后一格滚不出来（死锁在边上）。
					 * 与上游的差异：上游一个循环里两条轴各用各的阈值、重叠判定读同一份（吸附前）矩形；
					 * 这里第二条轴读到的 x/宽 是第一条轴吸完之后的（只有两轴同格都命中时才不同）。
					 * 这是本轮（不许改 SnapEngine）的过渡形态：**将来若给 SnapEngine 加双阈值重载
					 * （Resize(snap, thX, thY, …)），这一段要改回一次调用**，别让「按轴两次」变成永久形态。 */
					SnapEngine.Resize(cfg.AutoSnap, thX, _hwnd, alt.EdgeX, DragEdgeY.Center, ref x, ref y, ref w, ref h);
				}
				if (thY > 0)
				{
					SnapEngine.Resize(cfg.AutoSnap, thY, _hwnd, DragEdge.Center, alt.EdgeY, ref x, ref y, ref w, ref h);
				}
				SnapGap.Shrink(gap, ref x, ref y, ref w, ref h);
				rc = new Native.RECT(x, y, x + w, y + h);
			}
			/* hooks.c:3722-3728：先吸、后钳 —— 居中轴 runaway 回退（:3725-3726）→ 按宽高反推 x/y
			 * 钉住不动的那条边（:3722-3723）→ 再 CLAMP 一次（:3727-3728）。 */
			WheelResize.ClampAfterSnap(alt.MinTrack.X, alt.MinTrack.Y, alt.MaxTrack.X, alt.MaxTrack.Y,
				ref rc, alt.EdgeX, alt.EdgeY, beforeSnap);

			if (HookProbe.Enabled)
			{
				HookProbe.W("OnWheel delta=" + delta + " pt=" + pt.X + "," + pt.Y
					+ " shift=" + _shift + " frac=" + frac + " step=" + stepX + "/" + stepY
					+ " track=" + alt.Track.Left + "," + alt.Track.Top + " " + alt.Track.Width + "x" + alt.Track.Height
					+ " edge=" + alt.EdgeX + "/" + alt.EdgeY
					+ " th=" + thX + "/" + thY + " autoSnap=" + cfg.AutoSnap
					+ " → " + rc.Left + "," + rc.Top + " " + rc.Width + "x" + rc.Height);
			}

			/* 用统一的写窗口路径（KickBack / AsyncWindowPos / 节流 / Track 回写全在里面）。
			 * 不直接 MoveWindow：滚轮缩放和拖动是同一套几何，走两条写路径迟早会有一条漏掉
			 * Track 回写，下一格就算在旧矩形上 —— 表现是"滚两下才动一下"。 */
			WriteWindow(rc.Left, rc.Top, rc.Width, rc.Height);
			return true;
		}
	}

	/// <summary>
	/// hooks.c:5476-5514 的 WM_MOUSEMOVE 全序，一行一行搬：
	///   1. SamePt 去重（同坐标的事件不记锚点、不抽帧）；
	///   2. DRAG_WAIT 死区：还在 DragOutThresholdPx 里就整帧让过，出去了先把死区里攒下的
	///      那个锚点补一帧（窗口立刻到位，不会先愣一下再跳）；
	///   3. state.prevpt = pt（锚点只在让过的事件上更新）；
	///   4. 按 conf.RezTimer 抽帧：0 = 数事件（默认）、1 = 只按事件时间、3 = 两者叠加；
	///   5. 挪过就不算双击。
	/// </summary>
	private bool OnMove(AppConfig cfg, Native.POINT pt, uint eventTime)
	{
		bool dragging = _action == CodeMove || _action == CodeResize;
		// hooks.c:5471-5474 SamePt：同一坐标被重复送来（系统重复、触控板抖动）原版直接让过 ——
		// 不记锚点、不抽帧，否则抽帧计数会被白吃一帧，手慢的时候看着就像漏帧。
		if (dragging && pt.X == _prevPoint.X && pt.Y == _prevPoint.Y)
		{
			return false;
		}
		// hooks.c:5479-5486：DRAG_WAIT 死区。
		if (_dragWait)
		{
			if (StillInsideDragOut(cfg, _prevPoint, pt))
			{
				return false;
			}
			_dragWait = false;
			try
			{
				lock (_gate)
				{
					// 先把死区里攒下的锚点补一帧（原版 MouseMove(state.prevpt)）。
					MoveMouse(cfg, _prevPoint);
				}
			}
			catch (Exception ex)
			{
				Log.Error(ex);
			}
		}
		// hooks.c:5488 —— 锚点只在真正让过的事件上更新（补帧定时器靠它判断钩子漏没漏事件）。
		_prevPoint = pt;
		if (dragging)
		{
			bool write = false;
			if (cfg.RezTimer == 1)
			{
				// hooks.c:5503-5506：只看事件时间，同一时间戳的重复事件不写。
				if (eventTime != _lastEventTime)
				{
					_lastEventTime = eventTime;
					write = true;
				}
			}
			else
			{
				// hooks.c:5508-5511：事件计数抽帧（原版默认），RezTimer==3 再叠一层时间变化。
				int rate = ((_action == CodeMove) ? cfg.MoveRate : cfg.ResizeRate);
				if (rate < 1)
				{
					rate = 1;
				}
				/* H2（2026-12-03）：**起拖后的第一帧必写**。
				 * 原版 `_updaterate = (n+1) % rate` 在 rate=2 时会把第一个移动事件抽掉，
				 * 用户"按下 → 立刻动"的那一刻窗口要先等一个事件才动，慢窗口上更明显。
				 * 只对首帧破一次例，后面的抽帧节奏与原版逐字一致。 */
				_updaterate = (_updaterate + 1) % rate;
				write = _updaterate == 0 || _dragWrites == 0;
				if (!write && cfg.RezTimer == 3 && eventTime != _lastEventTime)
				{
					write = true;
				}
				_lastEventTime = eventTime;
			}
			if (write)
			{
				try
				{
					// 和 MOVE_TIMER 互斥：两条线程同时写窗口会把两帧交错的中间态留给目标窗口。
					lock (_gate)
					{
						MoveMouse(cfg, pt);
					}
					_dragWrites++;   // H2：首帧豁免只看"这一次拖拽写过没有"
				}
				catch (Exception ex)
				{
					Log.Error(ex);
				}
			}
		}
		// hooks.c:1129-1134：手挪过一点，之前那一下就不算双击了（WM_MOUSEMOVE 有时没真动也会来）。
		if (pt.X != _clickPoint.X || pt.Y != _clickPoint.Y)
		{
			_clickTick = 0L;
		}
		return false;
	}

	/// <summary>
	/// hooks.c:454-466 的 IsPtDragOut：**还在** DragOutThresholdPx 这个方框里吗。
	/// 原版拿 conf.DragOutThresholdPx 同时当 x/y 两个方向的阈（Tx = Ty）。
	/// </summary>
	private static bool StillInsideDragOut(AppConfig cfg, Native.POINT from, Native.POINT to)
	{
		int limit = Math.Max(0, cfg.DragOutThresholdPx);
		return Math.Abs(to.X - from.X) <= limit && Math.Abs(to.Y - from.Y) <= limit;
	}

	/// <summary>
	/// 这个本进程窗口该不该让用户拖。
	///
	/// 2026-11-24 用户报"按住拖拽在 Input Plus 自己的页面里不能使"。
	/// 原来的判据是一张白名单（<c>OwnWindowRegistry</c>），只有主窗口在 Loaded 时登记；
	/// 而本程序里还有几个**正常应用窗口**——手势设置窗、菜单管理窗——它们没登记，
	/// 于是被当成浮层一律跳过。用户看到的就是"别的地方能拖，自己界面里拖不动"。
	///
	/// 2026-11-29 又报「对于 Input Plus 的窗口调整不了」。上一版改成"按窗口类型判"，
	/// 两条判据都选错了：
	///   · <c>GW_OWNER != 0</c> 被当成"弹窗所以不单独拖" —— 可本程序的二级窗口全是
	///     `Owner = Window.GetWindow(this)` 弹出来的（手势设置窗 / 手势菜单 / Lua 脚本窗 /
	///     各种 AppDialog），一条 owner 就把它们**全部**否掉了。Win32 的 owner 只表示
	///     归属与 Z 序分组，父窗口移动时子窗口并不会跟着走 —— 没有"不能拖"的理由；
	///   · <c>WS_EX_TOOLWINDOW</c> 被当成"HUD 标志" —— WPF 的 `ShowInTaskbar=False` 在
	///     Win11 上并不加这一位（实测普通窗口/对话框的 exstyle 都是 0x00000100），
	///     真正的浮层是本程序自己用 <c>OverlayWindowStyle</c> 打的
	///     `WS_EX_TRANSPARENT|WS_EX_NOACTIVATE` 认出来的。
	///
	/// 上游也没有"本进程/有 owner 就跳过"这一层：hooks.c:5102-5114 只过黑名单 +
	/// GetWindowPlacement/Rect + 全屏/最大化选项。它判断"这算不算一个正常窗口"用的是
	/// hooks.c:3047-3061 的 IsAltTabAble —— **不激活**才否掉；工具窗只要**有标题栏**照算正常。
	///
	/// 所以现在的判据（纯逻辑见 <see cref="DraggableOwnWindow"/>）：
	///   · 登记过（主窗口）→ 拖；
	///   · 点击穿透 / 不抢焦点（OverlayWindowStyle 打的标）→ 不拖：手势覆盖层、OSD、Toast、录制条；
	///   · 没有系统标题栏 → 不拖：附加菜单、Qbar、搜索面板、中键菜单这些自绘弹层
	///     （位置由宿主决定，拖走只会让界面错位）。
	/// 有标题栏的窗口（主窗口、设置窗、各种对话框）一律能拖 —— 这才是"这个程序的一个页面"。
	/// </summary>
	private static bool IsDraggableOwnWindow(nint hwnd)
	{
		if (hwnd == IntPtr.Zero) return false;
		if (InputPlus.Core.HoldDrag.OwnWindowRegistry.IsAllowed(hwnd)) return true;
		return DraggableOwnWindow(registered: false,
			style: Native.GetWindowLong(hwnd, Native.GWL_STYLE),
			exStyle: Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE));
	}

	/// <summary>
	/// 上面那条判据的纯逻辑部分：自检直接喂三个输入，不需要真窗口。
	///
	/// 顺序是有意的 —— **登记优先**：主窗口哪怕哪天被改成分层/工具窗样式，也仍然是用户
	/// 最想拖的那扇窗，不能让样式判据把它自己挡在门外。
	/// </summary>
	/// <param name="registered">在 <see cref="InputPlus.Core.HoldDrag.OwnWindowRegistry"/> 里登记过（主窗口）。</param>
	/// <param name="style">窗口样式（GWL_STYLE）。</param>
	/// <param name="exStyle">扩展样式（GWL_EXSTYLE）。</param>
	internal static bool DraggableOwnWindow(bool registered, long style, long exStyle)
	{
		if (registered)
		{
			return true;
		}
		/* 浮层的两个标（OverlayWindowStyle.Apply 同时打这两个）：
		 * 点击穿透 ⇒ 鼠标根本点不到它；不抢焦点 ⇒ 它只是贴在屏幕上的一层皮。
		 * 拖动它们没有意义，还会把覆盖层挪到屏幕外。 */
		if ((exStyle & Native.WS_EX_TRANSPARENT) != 0)
		{
			return false;
		}
		if ((exStyle & Native.WS_EX_NOACTIVATE) != 0)
		{
			return false;
		}
		/* 剩下的看有没有系统标题栏：自绘的 WindowStyle=None 弹层（附加菜单/Qbar/搜索面板/
		 * 中键菜单）都没有；而设置窗、对话框都是系统标题栏 + 自绘内容，和资源管理器里
		 * 那些普通窗口一样能被拖。 */
		return (style & Native.WS_CAPTION) == Native.WS_CAPTION;
	}

	/// <summary>hooks.c:1491-1877：按下鼠标键那一刻的全部判断与起手。</summary>
	private bool BeginDrag(AppConfig cfg, int action, Native.POINT pt)
	{
		HookProbe.W("BeginDrag action=" + action + " pt=" + pt.X + "," + pt.Y + " alt=" + _alt + " pending=" + _triggerPending + " action0=" + _action);
		_beginSkip = string.Empty;
		if (_action != Actions.CodeNone)
		{
			_beginSkip = "手上还有一笔没收尾（_action=" + _action + "）";
			return false;
		}
		// v1.7.0：这一次按压确实在拖窗口 —— 吞键模式下 keyup 就不能再补发按键了。
		_triggerDragSeen = true;
		if (!_alt && _triggerPending)
		{
			// v1.6.0：长按阈值已经过了、定时器还没跑到 —— 这一下点击算数，先转正再往下走。
			ArmTrigger(cfg);
		}
		if (!_alt)
		{
			/* v1.6.1：物理上按着触发键，就当场转正 —— 这是最后一道兜底。
			 *
			 * 为什么不能只信长按定时器：它是 Timer 回调，应用忙、系统降频、机器刚休眠，
			 * 回调都可能晚到甚至丢；而 _alt 一旦没置上，这一整次按住就彻底白按 ——
			 * 表现正是「按住 Enter 点左键、右键都没反应」。按下鼠标这一刻是最后的机会，
			 * 直接问物理键状态：按着就起手，不管前面那条链走到哪一步。
			 * 设备范围仍然要过一遍，否则"只认外接键盘"时笔记本键盘按的键会漏进来。 */
			bool deviceOk = !_triggerDeviceKnown || _triggerDeviceAllowed;
			if (!TriggerStillHeld(cfg) || !deviceOk)
			{
				HookProbe.W("BeginDrag：触发键没按着（stillHeld=" + TriggerStillHeld(cfg) + " deviceKnown=" + _triggerDeviceKnown + " deviceOk=" + deviceOk + "）—— 放弃");
				_beginSkip = "触发键没按着（stillHeld=" + TriggerStillHeld(cfg) + " deviceOk=" + deviceOk + "）";
				return false;
			}
			ArmTrigger(cfg);
		}
		// hooks.c:1491-1508：按下鼠标前复查触发键还按着没有。钩子偶尔会漏掉抬起（别的程序抢了焦点，
		// 或者键被系统截走），不查就会"手早松了还在拖着窗口"。查出来已经不在了就把状态收干净、放行这一下。
		if (!_activated && !TriggerStillHeld(cfg))
		{
			HookProbe.W("BeginDrag：复查触发键失败（TriggerStillHeld=false）—— 放弃");
			_beginSkip = "复查触发键失败";
			_alt = false;
			Interlocked.Exchange(ref _triggerHeld, 0);
			_blockAltUp = false;
			_blockMouseUp = false;
			return false;
		}
		nint num = Native.WindowFromPoint(pt);
		HookProbe.W("BeginDrag：WindowFromPoint(" + pt.X + "," + pt.Y + ")=0x" + num.ToString("X"));
		if (num == IntPtr.Zero)
		{
			HookProbe.W("BeginDrag：WindowFromPoint 返回 0");
			_beginSkip = "WindowFromPoint(" + pt.X + "," + pt.Y + ")=0";
			return false;
		}
		// hooks.c:1500-1510：Tooltip 窗口会盖住真正的目标，先藏掉再重取。
		if (string.Equals(AppRules.ClassNameOf(num), TooltipsClass, StringComparison.OrdinalIgnoreCase))
		{
			Native.ShowWindow(num, Native.SW_HIDE);
			num = Native.WindowFromPoint(pt);
		}
		nint num2 = Native.GetAncestor(num, Native.GA_ROOT);
		HookProbe.W("BeginDrag：root=0x" + num2.ToString("X") + " class=" + AppRules.ClassNameOf(num2) + " title=" + AppRules.TitleOf(num2));
		if (num2 == IntPtr.Zero)
		{
			HookProbe.W("BeginDrag：GetAncestor 返回 0");
			_beginSkip = "GetAncestor(GA_ROOT)=0";
			return false;
		}
		long windowLong = Native.GetWindowLong(num2, Native.GWL_STYLE);
		// 一处有意偏离 hooks.c:1520-1545：原版只认黑名单，而我们的进程里有设置窗、拖拽提示、
		// 各种 HUD/浮层 —— 它们铺在屏幕上，按住触发键想拖别的窗口时极易先把自家窗口拖走（实测发生：
		// 主窗口被拖到 -426,0，界面全乱）。
		// 但用户要求"按住拖拽也要能在 Input Plus 自己的窗口上用"。
		// 2026-11-24：判据从"只认登记过的主窗口"改成"按窗口类型判"——原来那几个
		// 正常应用窗口（手势设置窗/菜单管理窗）没登记，被当成浮层跳过，用户看到的就是
		// "在它自己的页面里拖不动"。
		// 2026-11-29：上一版把 owner / toolwindow 当浮层标志，结果所有以 Owner 弹出的
		// 设置窗、对话框照旧被跳过（用户原话「对于 Input Plus 的窗口调整不了」）。
		// 现在只否掉"点击穿透/不激活"和"没有系统标题栏"的自绘弹层。见 IsDraggableOwnWindow。
		uint ownPid;
		Native.GetWindowThreadProcessId(num2, out ownPid);
		if (ownPid == (uint)Environment.ProcessId && !DragOwnWindowForTest
			&& !IsDraggableOwnWindow(num2))
		{
			/* 探针里把两个样式位一起记下来：这条分支吞掉的每一次点击都是"点了没反应"，
			 * 而现场唯一的线索就是这里（生产的 Log 里不记，只进 %TEMP% 的探针文件）。 */
			HookProbe.W("BeginDrag：是本进程的浮层/菜单窗口，跳过 hwnd=0x" + num2.ToString("X")
				+ " class=" + AppRules.ClassNameOf(num2) + " title=" + AppRules.TitleOf(num2)
				+ " style=0x" + windowLong.ToString("X") + " ex=0x"
				+ Native.GetWindowLong(num2, Native.GWL_EXSTYLE).ToString("X"));
			_beginSkip = "自家浮层/菜单窗口 class=" + AppRules.ClassNameOf(num2);
			return false;
		}
		// 黑名单（进程名 / 窗口标题 | 窗口类名），语义与 hooks.c 的 blacklisted 一致。
		if (AppRules.IsBlacklisted(cfg, num2))
		{
			// 把**命中的那条规则**一起记下来：只写「在黑名单里」的话，
			// "本来不该命中" 和 "配置里真写了" 在报告里长得一样（v1.7.126 的排查教训，见 AppRules.Describe）。
			string hit = AppRules.BlacklistHit(cfg, num2);
			HookProbe.W("BeginDrag：窗口在黑名单里，跳过 hwnd=0x" + num2.ToString("X") + " 命中=" + hit);
			_beginSkip = "黑名单 class=" + AppRules.ClassNameOf(num2) + " title=" + AppRules.TitleOf(num2)
				+ " 命中=" + (hit.Length == 0 ? "(取不到规则)" : hit);
			return false;
		}
		Native.WINDOWPLACEMENT lpwndpl = new Native.WINDOWPLACEMENT
		{
			length = Marshal.SizeOf(typeof(Native.WINDOWPLACEMENT))
		};
		if (!Native.GetWindowPlacement(num2, ref lpwndpl))
		{
			HookProbe.W("BeginDrag：GetWindowPlacement 失败");
			_beginSkip = "GetWindowPlacement 失败";
			return false;
		}
		if (!Native.GetWindowRect(num2, out var wnd))
		{
			HookProbe.W("BeginDrag：GetWindowRect 失败");
			_beginSkip = "GetWindowRect 失败";
			return false;
		}
		// hooks.c:1560-1570：没有标题栏、又正好铺满整块屏幕的（全屏游戏/播放器）不接管。
		if ((windowLong & Native.WS_CAPTION) != Native.WS_CAPTION)
		{
			Native.RECT rcMonitor = Native.GetMonitorInfoAt(pt).rcMonitor;
			if (wnd.Left == rcMonitor.Left && wnd.Top == rcMonitor.Top && wnd.Right == rcMonitor.Right && wnd.Bottom == rcMonitor.Bottom)
			{
				HookProbe.W("BeginDrag：无标题栏且铺满显示器 —— 当作全屏程序，不接管。rect=" + wnd + " monitor=" + rcMonitor);
				_beginSkip = "无标题栏且铺满显示器";
				return false;
			}
		}
		// hooks.c:1616-1629：双击 = 最大化 / 半屏（先判双击，再决定这次要不要起拖）。
		if ((action == CodeMove || action == CodeResize) && _clickTick != 0L && Environment.TickCount64 - _clickTick <= Native.GetDoubleClickTime())
		{
			int num3 = action;
			_action = Actions.CodeNone;
			_clickTick = 0L;
			_blockMouseUp = true;
			StopTimers();
			if (num3 == CodeMove)
			{
				AltDragCore.DoubleClickMaximize(num2, pt);
			}
			else
			{
				AltDragCore.DoubleClickAeroHalf(num2, pt);
			}
			return true;
		}
		HookProbe.W("BeginDrag：接管 hwnd=0x" + num2.ToString("X") + " action=" + action + " rect=" + wnd.Left + "," + wnd.Top + " " + wnd.Width + "x" + wnd.Height);
		Log.Info("按住拖拽：接管 hwnd=0x" + num2.ToString("X") + "（" + AppRules.ProcessNameOf(num2) + "）action=" + action + " rect=" + wnd.Left + "," + wnd.Top + " " + wnd.Width + "x" + wnd.Height);
		_action = action;
		/* 起拖时按「当前配置 + Shift 是不是真按着」重算吸附档位。
		 *
		 * 以前这里是 `if (_snap == 0) { _snap = cfg.AutoSnap; }`，本意只有一条：
		 * 空格在拖动中把吸附临时关掉（_snap=0），下一次拖动要能恢复。
		 * 但这一条把**设置里改档位**也一起挡住了：只要 _snap 曾经是 3
		 * （上一次拖动时开着吸附，或者按过一次 Shift），之后无论 AutoSnap 改成几都不生效 ——
		 * 用户看到的就是「吸附关不掉」。v1.7.118 自检当场抓到：配置里已经写了 AutoSnap=0，
		 * 起拖仍是 snap=3，右边框被吸走 16px（420 → 436）。
		 *
		 * Shift 按着起拖仍然拉满（hooks.c:958-963 就是无条件设 3）；
		 * 空格的作用范围本来就只是"这一次拖动"，下一次起拖从配置重算正是它要的。 */
		_snap = _shift ? 3 : cfg.AutoSnap;
		_activated = true;
		_blockAltUp = true;
		_hwnd = num2;
		_prevPoint = pt;
		_dragWait = false;
		_lastEventTime = 0u;
		_state = new AltState();
		AltDragCore.RecordOrigin(_state, num2, wnd);
		// SetupMove / SetupResize 会把这个标记改掉，先留一份：AltDrag 只在"最大化窗口被还原"
		// 的移动分支里才在按下的那一刻补一帧。
		bool wasMaximized = _state.OriginMaximized;
		_state.Entry = WndDb.Touch(num2);
		if (cfg.AutoFocus)
		{
			Native.SetForegroundWindow(num2);
		}
		bool flag = IsITunes(num2);
		// hooks.c:1731-1794：其它动作做完就结束（做完仍然吞掉这一下）。
		if (action == Actions.ToCode(Actions.Minimize))
		{
			Native.SendMessageW(num2, Native.WM_SYSCOMMAND, Native.SC_MINIMIZE, IntPtr.Zero);
			return true;
		}
		if (action == Actions.ToCode(Actions.Center))
		{
			CenterWindow(num2);
			return true;
		}
		if (action == Actions.ToCode(Actions.AlwaysOnTop))
		{
			ToggleTopmost(num2);
			return true;
		}
		if (action == Actions.ToCode(Actions.Close))
		{
			Native.SendMessageW(num2, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
			return true;
		}
		if (action == Actions.ToCode(Actions.Lower))
		{
			if (IsShiftDown())
			{
				Native.SendMessageW(num2, Native.WM_SYSCOMMAND, Native.SC_MINIMIZE, IntPtr.Zero);
			}
			else
			{
				Native.SetWindowPos(num2, Native.HWND_BOTTOM, 0, 0, 0, 0, Native.SWP_NOACTIVATE | Native.SWP_NOMOVE | Native.SWP_NOSIZE);
			}
			return true;
		}
		if (action != CodeMove && action != CodeResize)
		{
			// Nothing：什么都不做，但这一下仍然吞掉（原版同样吞）。
			return true;
		}
		/* ---- 拖动半透明（AltSnap [General] MoveTrans，hooks.c:5176 / SetWindowTrans :632-666）----
		 *
		 * 为什么放在**这一行**（上面那个 `if (action != CodeMove && action != CodeResize) return true;`
		 * 的闭合括号之后），而不是更早：前面那一段把最小化 / 居中 / 置顶 / 关闭 / Lower 直接 return
		 * 掉了，那些动作不该把窗口变半透明 —— 上游也只在 `MOUVEMENT(action)` 那一支里调
		 * `SetWindowTrans`。放在判断之前，用户按"最小化"会看到窗口先淡一下再消失。
		 *
		 * 为什么在这里就设，不等 DragThreshold：上游同一句话（按下就设）。
		 * "按下 → 窗口变淡"是用户确认"抓住了这个窗口"的全部反馈，等死区过去才变淡
		 * 会把这份反馈拖后几十毫秒。
		 *
		 * `ref state.Opacity` 的记账跟着这一次拖动走（AltState），不是进程级单窗口 ——
		 * 上游那两个 static 会让"上一笔没还完"串到下一笔，见 DragOpacityState 的说明。 */
		AltState? opacityState = _state;
		if (opacityState != null)
		{
			DragOpacity.Apply(num2, cfg.MoveTrans, ref opacityState.Opacity);
		}
		// hooks.c:1619-1625：让目标窗口自己报 ptMinTrackSize / ptMaxTrackSize。
		AltDragCore.QueryMinMax(num2, pt, out var minTrack, out var maxTrack);
		_state.MinTrack = minTrack;
		_state.MaxTrack = maxTrack;
		if (action == CodeMove)
		{
			AltDragCore.SetupMove(_state, num2, pt, ref wnd);
		}
		else
		{
			AltDragCore.SetupResize(_state, num2, pt, ref wnd);
			// hooks.c:4028-4036：抓到正中间时按 ResizeCenter 决定干什么（0=固定右下、2=转移动、3=按最近边）。
			if (AltDragCore.ApplyResizeCenter(_state, wnd, pt, cfg, out bool actionMove) && actionMove)
			{
				action = CodeMove;
				_action = CodeMove;
				// 转成移动就得按移动的方式重记锚点：九宫格那套 offset（中间带记的是绝对坐标）用在移动上会把窗口甩到屏幕角。
				_state.OffsetX = pt.X - wnd.Left;
				_state.OffsetY = pt.Y - wnd.Top;
				_state.EdgeX = DragEdge.Center;
				_state.EdgeY = DragEdgeY.Center;
			}
		}
		// hooks.c:1661-1672：只有"原本最大化、起拖时被还原"的移动分支才会在按下的那一刻立刻跑
		// 一次 MouseMove，把窗口贴到光标下面。其余分支（包括缩放）第一帧要等真正的鼠标移动 ——
		// 原样照抄，不额外补帧。
		if (action == CodeMove && wasMaximized)
		{
			// 原本最大化、起手被还原的那一帧要立刻贴到光标下面，等不到下一次鼠标移动 —— 主动要一帧。
			_pendingPoint = pt;
			RequestFrame();
		}
		// hooks.c:1841-1847：告诉目标窗口"开始拖了"（iTunes 除外），并按 MoveRate/ResizeRate 起补帧定时器。
		if (!flag)
		{
			Native.SendMessageTimeoutW(num2, Native.WM_ENTERSIZEMOVE, IntPtr.Zero, IntPtr.Zero, Native.SMTO_ABORTIFHUNG, SendTimeoutMs, out var _);
		}
		_lostUpTicks = 0;
		_lostUpArmed = ButtonStillDown(_dragButton);
		// hooks.c:1850：抽帧计数归零，然后起 MOVE_TIMER。
		//
		// 体检（up 丢了没有）挂在同一拍上。注意 GetAsyncKeyState 在从没处理过输入的线程上
		// 会稳定读回 0，所以体检自带"起手读到按下才武装"的闸（见 HealthCheckLostUp），
		// 不会把正常拖动掐掉。
		_updaterate = 0;
		_syncPaintMisses = 0;   // H1：新的一次拖拽重新给三次机会
		_dragWrites = 0;        // H2：首帧必写
		// hooks.c:3768 / 4040：起手这一刻该不该先「按住不动」（DRAG_WAIT）。
		_dragWait = ShouldDragWait(cfg, action, num2);
		StartMoveTimer();
		// hooks.c:1857-1863：补一对假 Ctrl，别让目标窗口以为用户还按着触发键。
		AltDragCore.MasqueradeAsControl(_state);
		_clickTick = Environment.TickCount64;
		_clickPoint = pt;
		return true;
	}

	/// <summary>hooks.c:1879-1908：松开鼠标键 —— 结束本次拖动，并吞掉这一下。</summary>
	private bool EndDrag(AppConfig cfg, int action)
	{
		if (_blockMouseUp)
		{
			_blockMouseUp = false;
			HookProbe.W("EndDrag 被 _blockMouseUp 吞掉 action=" + action + " 当前=" + _action);
			return true;
		}
		if (_action == Actions.CodeNone || _action != action)
		{
			HookProbe.W("EndDrag 状态不符 action=" + action + " 当前=" + _action);
			return false;
		}
		int num = _action;
		// 松手这一下补最后一帧：MoveRate/ResizeRate 抽帧时，最后一个移动事件可能还没写窗口，
		// 终点就会停在半路（实测 e2e 差 15px，用户看到的是「松手了窗口还差一截」）。
		// 原版收尾前也是这个思路（hooks.c:1879-1908 走完 WM_EXITSIZEMOVE 才解钩子）。
		// 自检里光标是测试进程的真实位置（不是事件里的点），别拿它补帧，否则几何断言会被搅乱。
		if (!InlineWriteForTest && TryCursor(out var releasePoint) && (releasePoint.X != _prevPoint.X || releasePoint.Y != _prevPoint.Y))
		{
			_prevPoint = releasePoint;
			try
			{
				MoveMouse(cfg, releasePoint, last: true);
			}
			catch (Exception ex)
			{
				Log.Error(ex);
			}
		}
		StopTimers();
		/* ---- 松手还原半透明（上游 hooks.c:5648：BUTTON_UP 分支的**第一件事**）----
		 *
		 * 位置必须在下面 `if (!_alt)` **之前**：用户松手时触发键还按着的话 `_alt` 仍然是 true，
		 * 那个分支不会走 `ResetDragState()` —— 还原就漏了，窗口会半透明地停在那儿，
		 * 一直要到下一次拖动或者按 Esc 才可能被收拾。上游是在 BUTTON_UP 开头**无条件**清的，
		 * 照它。 */
		AltState? opacityState = _state;
		if (opacityState != null)
		{
			DragOpacity.Restore(_hwnd, ref opacityState.Opacity);
		}
		Log.Info("按住拖拽：拖动结束（action=" + num + "）");
		_action = Actions.CodeNone;
		_activated = false;
		if (num == CodeMove || num == CodeResize)
		{
			PostExitSizeMove(_hwnd);
		}
		if (!_alt)
		{
			ResetDragState();
		}
		return true;
	}

	/// <summary>
	/// 拖完要通知窗口「这次拖动结束了」（WM_EXITSIZEMOVE），但发消息是同步的：
	/// 慢窗口（kelivo、Electron/Flutter 一类）当时可能正卡在自己那 150~200ms 的 WM_SIZE 里，
	/// SendMessageTimeout 只能等到超时 —— 实测右键松手那一下被堵了 215ms，而低级钩子的
	/// 超时门槛是 300ms，再慢一点系统就直接把钩子摘掉（用户看到的就是「松手也不停、只能按 Esc」）。
	/// 所以这里丢线程池：通知照发，钩子回调立刻返回。
	/// </summary>
	private void PostExitSizeMove(IntPtr hwnd)
	{
		if (hwnd == IntPtr.Zero || IsITunes(hwnd))
		{
			return;
		}
		ThreadPool.QueueUserWorkItem(_ =>
		{
			try
			{
				Native.SendMessageTimeoutW(hwnd, Native.WM_EXITSIZEMOVE, IntPtr.Zero, IntPtr.Zero, Native.SMTO_ABORTIFHUNG, SendTimeoutMs, out var _);
			}
			catch (Exception ex)
			{
				Log.Error(ex);
			}
		});
	}

	/// <summary>
	/// hooks.c:2206-2392 的 MouseMoveNow：一帧几何。
	///
	/// 几何基准是 AltState.Track —— 上一帧自己写下的目标矩形，而不是每帧回读的 GetWindowRect。
	/// hooks.c:2216 那句 static RECT wnd 就是「跟手」的根：重窗口的 WM_SIZE 还没跑完时
	/// GetWindowRect 会读到滞后值，照它算下一帧就是越拖越偏；目标矩形是自洽的，写多少就是多少。
	/// 位置优先现取 GetCursorPos，拿不到才用事件里的坐标兜底（补帧定时器线程上没有事件坐标）。
	/// last = 收尾那一帧（EndDrag 补的最后一帧），走 hooks.c:1472 的 Sleep(8) 与不吸附路径。
	/// </summary>
	private void MoveMouse(AppConfig cfg, Native.POINT fallback, bool last = false)
	{
		// hooks.c:389 的 Enum() 每次都用当前设置里的 Snaplist 判断谁能参与吸附。
		SnapEngine.SnapList = cfg.SnapList;
		if (_action != CodeMove && _action != CodeResize)
		{
			return;
		}
		AltState? altState = _state;
		if (altState == null || _hwnd == IntPtr.Zero)
		{
			return;
		}
		if (!Native.IsWindow(_hwnd))
		{
			CancelDrag();
			return;
		}
		Native.POINT pt;
		if (!TryCursor(out pt))
		{
			pt = fallback;
		}
		// hooks.c:2211-2214：别的程序（鼠标捕获、全屏游戏）clip 住光标时，先按 clip 矩形夹一下，
		// 否则算出来的位置会跑到屏幕外，写窗口时被系统拽回来 —— 看着就是「拖到边上卡一下」。
		if (Native.GetClipCursor(out var clipRect) && clipRect.Right > clipRect.Left && clipRect.Bottom > clipRect.Top)
		{
			pt.X = Math.Clamp(pt.X, clipRect.Left, clipRect.Right - 1);
			pt.Y = Math.Clamp(pt.Y, clipRect.Top, clipRect.Bottom - 1);
		}
		// hooks.c:651-657：按住 Ctrl 时把光标夹在起手那块显示器里。
		// 这里在补帧定时器（线程池线程）上也可能跑，GetAsyncKeyState 在那条线程上会读回 0 —— 用钩子记的状态。
		if (!_ctrlIsTrigger && !_ignoreCtrl && altState.OriginMonitor != IntPtr.Zero && _ctrlPhys)
		{
			Native.MONITORINFO lpmi = new Native.MONITORINFO
			{
				cbSize = Marshal.SizeOf(typeof(Native.MONITORINFO))
			};
			if (Native.GetMonitorInfoW(altState.OriginMonitor, ref lpmi))
			{
				Native.RECT rcMonitor = lpmi.rcMonitor;
				if (pt.X < rcMonitor.Left)
				{
					pt.X = rcMonitor.Left;
				}
				else if (pt.X >= rcMonitor.Right)
				{
					pt.X = rcMonitor.Right - 1;
				}
				if (pt.Y < rcMonitor.Top)
				{
					pt.Y = rcMonitor.Top;
				}
				else if (pt.Y >= rcMonitor.Bottom)
				{
					pt.Y = rcMonitor.Bottom - 1;
				}
			}
		}
		// hooks.c:663-706：拖到另一块屏且原本是最大化的 —— 在新屏里居中重新最大化，锁住这一帧。
		if (_action == CodeMove && cfg.AutoRemaximize != 0 && AltDragCore.AutoRemaximize(altState, _hwnd, pt))
		{
			if (cfg.AutoRemaximize == 2)
			{
				StartRestoreTimer();
			}
			return;
		}
		if (altState.Locked)
		{
			return;
		}
		// hooks.c:2216-2228：整个拖动只在这里读一次真实矩形（首帧），之后每帧都用上一帧写下去的目标矩形。
		if (!altState.TrackValid)
		{
			if (!Native.GetWindowRect(_hwnd, out var firstRect))
			{
				return;
			}
			altState.Track = firstRect;
			altState.TrackValid = true;
		}
		Native.RECT wnd = altState.Track;
		int num = cfg.SnapThreshold;
		int posx;
		int posy;
		int wndwidth;
		int wndheight;
		if (_action == CodeMove)
		{
			posx = pt.X - altState.OffsetX;
			posy = pt.Y - altState.OffsetY;
			wndwidth = wnd.Width;
			wndheight = wnd.Height;
			AltDragCore.AeroOutcome aeroOutcome = AltDragCore.MoveAero(altState, cfg, _hwnd, pt, ref posx, ref posy, ref wndwidth, ref wndheight);
			if (aeroOutcome == AltDragCore.AeroOutcome.Maximized)
			{
				// 顶部 5px：这一帧已经把窗口最大化了，不要再写一次。
				return;
			}
			if (aeroOutcome == AltDragCore.AeroOutcome.Written)
			{
				// Aero 贴边：立刻写一次真实尺寸（这一帧不走吸附）。
				WriteWindow(posx, posy, wndwidth, wndheight);
				AltDragCore.NoteAeroWritten(altState, _hwnd);
				return;
			}
			if (_snap > 0 && num > 0)
			{
				/* SnapGap（altsnap.c:32）：把目标矩形先撑成"虚拟矩形"再交给吸附，算完缩回来。
				 *
				 * SnapEngine 命中时直接把 posx 设成绝对坐标（SnapEngine.cs 的 `posx = stickx`），
				 * 而且不告诉我们是哪条边赢的 —— 事后按边补缝隙没法做。撑开-缩回这个顺序
				 * 不需要知道赢家是哪条边，左吸右吸上下吸一次全覆盖。
				 * gap == 0（出厂值）时两个函数都是空操作，逐像素和加这个功能之前一致。 */
				int gap = cfg.SnapGap;
				SnapGap.Expand(gap, ref posx, ref posy, ref wndwidth, ref wndheight);
				SnapEngine.Move(_snap, num, _hwnd, ref posx, ref posy, wndwidth, wndheight);
				SnapGap.Shrink(gap, ref posx, ref posy, ref wndwidth, ref wndheight);
			}
		}
		else
		{
			posx = wnd.Left;
			posy = wnd.Top;
			wndwidth = wnd.Width;
			wndheight = wnd.Height;
			// hooks.c:880-918：纯九宫格几何（选边在 SetupResize，收养在 AdoptFollowAxis）。原来是"中间带那条轴先锁死、拖起来再收养"，
			// 那一版之所以失灵，是因为收养时没重算 Offset；现在收养走 AltDragCore.AdoptFollowAxis（会重算）。
			// m05425：边带抓点也让它两轴一起动 —— 斜着拖够阈值就把中间带那一轴收养到对应的边。
			// 收养必须发生在 ResizeGeometry 之前（几何只读 Edge/Offset，不改它们），收养成功就换对角光标。
			if (AltDragCore.AdoptFollowAxis(altState, pt, wnd, cfg))
			{
				AltDragCore.SetResizeCursor(altState.EdgeX, altState.EdgeY);
			}
			AltDragCore.ResizeGeometry(altState, pt, wnd, ref posx, ref posy, ref wndwidth, ref wndheight);
			if (_snap > 0 && num > 0)
			{
				// SnapGap 同上：吸附前撑开、吸附后缩回。缩放侧只改"正在拖的那条边"，
				// 但撑开-缩回是整体变换，哪条边赢都不影响它的正确性。
				int gap = cfg.SnapGap;
				SnapGap.Expand(gap, ref posx, ref posy, ref wndwidth, ref wndheight);
				SnapEngine.Resize(_snap, num, _hwnd, altState.EdgeX, altState.EdgeY, ref posx, ref posy, ref wndwidth, ref wndheight);
				SnapGap.Shrink(gap, ref posx, ref posy, ref wndwidth, ref wndheight);
			}
			/* 探针：这一帧几何的输入与输出。只在 HOLDRAG_PROBE=1 时才拼字符串 ——
			 * 钩子回调里每帧拼一串不便宜的字符串，不能白拼。 */
			if (HookProbe.Enabled)
			{
				HookProbe.W("Resize几何 pt=" + pt.X + "," + pt.Y
					+ " track=" + wnd.Left + "," + wnd.Top + " " + wnd.Width + "x" + wnd.Height
					+ " edge=" + altState.EdgeX + "/" + altState.EdgeY
					+ " off=" + altState.OffsetX + "," + altState.OffsetY
					+ " snap=" + _snap + "/" + num
					+ " → " + posx + "," + posy + " " + wndwidth + "x" + wndheight);
			}
		}
		// hooks.c:927：算完就写 —— 不挑帧、不比较几何、不交给别的线程。
		// hooks.c:2370-2382：写之前把目标矩形记进 Track，下一帧就从这个目标继续算。
		WriteWindow(posx, posy, wndwidth, wndheight, last);
	}

	/// <summary>
	/// hooks.c:927 的等价物：一帧算完就写，同步。
	///
	/// 原版就一句 `MoveWindow(hwnd, posx, posy, wndwidth, wndheight, TRUE)` —— 不比较几何、
	/// 不异步投递、不交给别的线程。照抄这一句是"跟手"的全部来源：光标事件的回调还没返回，
	/// 窗口已经在它该在的位置上，用户眼睛里没有延迟。
	///
	/// 上一版为了绕开"重窗口 WM_SIZE 要一百多毫秒"，改成 SWP_ASYNCWINDOWPOS + 一条写入线程，
	/// 代价是窗口永远落后钩子一到两帧 —— 这就是"不跟手"的根；顺带养出重复帧堆积、
	/// 松手之后窗口还在动。重窗口的负担原版是用 MoveRate/ResizeRate 抽帧解决的，这里保持一致。
	///
	/// 唯一保留的增量：写完把光标读回来当锚点。窗口的边从光标身上挪过去时系统会重新定位光标，
	/// 那不是用户动的；不修锚点，补帧定时器会把它当成新输入 —— 10Hz 自激，窗口越推越大。
	/// </summary>
	private void WriteWindow(int x, int y, int w, int h, bool last = false)
	{
		if (w < 1 || h < 1)
		{
			return;
		}
		/* 这里曾经加过"自适应抽帧"（写一帧超过 120ms 就每 N 帧少写一次），
		 * 目的是防止慢窗口把钩子回调拖过系统的 300ms 摘钩线。
		 * 实测 `--drag-e2e`：旧二进制连跑 3 次全过，加了抽帧的版本 3 次里 1 次红在
		 * 「拖左上角没有按改大小处理」—— 前两帧被抽掉时窗口看着就没动。
		 * 按规矩整条回滚，留这条注释免得下次再试一遍。
		 * 真要治"重窗口拖到一半被摘钩"，得走上游那条"几何搬到工作线程"的路，
		 * 而本文件上面那段注释记着：那个版本因为"不跟手/松手还在动"被回滚过 ——
		 * 两条路都要单独一轮带慢窗口真机验证。 */
		AltState? alt = _state;
		AppConfig? cfg = _config();
		// hooks.c:1508-1567：尺寸没变就是纯移动（走 MOVETHICKBORDERS / MOVEASYNC 那条更便宜的路）。
		bool moveOnly = alt != null && alt.TrackValid && w == alt.Track.Width && h == alt.Track.Height;
		if (last)
		{
			// hooks.c:1472：收尾那一帧原版先 Sleep(8)，让目标窗口把上一轮的 WM_SIZE 处理完再写最后一下。
			Thread.Sleep(8);
		}
		else if (cfg != null && cfg.KickBack && alt != null)
		{
			// hooks.c:1410-1465：先把这个矩形塞进 WM_SIZING，让按字符格对齐的窗口（终端、console）
			// 回一个对齐过的矩形。不然每帧都在和它自己的对齐打架，看着就是抖。
			Native.RECT rc = new Native.RECT(x, y, x + w, y + h);
			if (AltDragCore.LetWindowKickBack(_hwnd, alt, ref rc, moveOnly))
			{
				x = rc.Left;
				y = rc.Top;
				w = rc.Width;
				h = rc.Height;
			}
		}
		long started = Stopwatch.GetTimestamp();
		bool moved;
		if (cfg != null && cfg.AsyncWindowPos)
		{
			// hooks.c:1508-1567 的 MOVEASYNC：整块投递给目标窗口，写完再补一次 WM_SYNCPAINT。
			uint flags = moveOnly ? Native.MOVEASYNC : (Native.RESIZEFLAGS | Native.SWP_ASYNCWINDOWPOS);
			moved = Native.SetWindowPos(_hwnd, IntPtr.Zero, x, y, w, h, flags);
			/* H1（2026-12-03）：连续三次同步重绘都等不到就不再等 —— 见 _syncPaintMisses。 */
			if (_syncPaintMisses < SyncPaintMaxMisses)
			{
				/* fuFlags 只给 SMTO_ABORTIFHUNG（0x0002），**不给 SMTO_BLOCK（0x0001）**：
				 *   · ABORTIFHUNG —— 系统已知挂起的窗口直接返回，不必每帧白等满 120ms。
				 *     挂起窗口以前 3 帧 = 360ms，正是钩子回调被拖过摘钩线的直接原因。
				 *   · 不加 BLOCK —— 那会让**钩子线程**去泵目标窗口自己的消息队列，
				 *     正是这条路径要避免的（钩子回调一旦超时就被系统静默摘掉）。
				 *
				 * 判据保持 `painted == IntPtr.Zero`：SendMessageTimeoutW 的返回值语义是
				 * 「0 = 失败或超时 / 非 0 = 消息已成功投递并处理」，它**不是** WM_SYNCPAINT
				 * 的处理结果（那个在 out 出参里，这里丢弃）。所以 0 就是"超时或失败"的
				 * 准确判据，没有二义性 —— 不要改成 GetLastWin32Error() == 1460，
				 * 那样反而会漏掉"失败但非超时"的情况。 */
				nint painted = Native.SendMessageTimeoutW(_hwnd, Native.WM_SYNCPAINT, IntPtr.Zero, IntPtr.Zero, Native.SMTO_ABORTIFHUNG, 120u, out var _);
				if (painted == IntPtr.Zero)
				{
					_syncPaintMisses++;
					if (_syncPaintMisses == SyncPaintMaxMisses)
					{
						Log.Info("按住拖拽：目标窗口连续 " + SyncPaintMaxMisses + " 帧等不到 WM_SYNCPAINT，本次拖拽不再等（避免钩子回调被拖过摘钩线）");
					}
				}
				else if (_syncPaintMisses > 0)
				{
					_syncPaintMisses = 0;   // 又同步上了：计数归零
				}
			}
		}
		else
		{
			moved = Native.MoveWindow(_hwnd, x, y, w, h, bRepaint: true);
		}
		long costMs = (Stopwatch.GetTimestamp() - started) * 1000 / Stopwatch.Frequency;
		if (costMs >= SlowWriteMs && Interlocked.Increment(ref _slowWrites) <= 5)
		{
			Log.Info("按住拖拽：写窗口这一帧花了 " + costMs + "ms（目标窗口自己的消息处理慢，" + x + "," + y + " " + w + "x" + h + "）");
		}
		/* 探针：每写一帧就一条，是整个拖拽里**频率最高**的一处（MoveRate 出厂 2，
		 * 1000Hz 鼠标下一秒钟几百条）。HookProbe.W 内部才判 Enabled，实参在调用前就求值，
		 * 所以关着探针时这里每帧仍在做 5 次 int→string、1 次 ToString("X") 和一次拼接，
		 * 全部落在系统只给 300ms 预算的低级钩子回调里。
		 * 写法与同文件 ResizeGeometry 里那条"Resize几何"探针、以及 HookEngine 的
		 * 键盘/鼠标回调一致：开着时输出逐字节相同，关着时一次分配都不做。 */
		if (HookProbe.Enabled)
		{
			HookProbe.W("WriteWindow " + x + "," + y + " " + w + "x" + h + " ok=" + moved + " cost=" + costMs + "ms hwnd=0x" + _hwnd.ToString("X"));
		}
		if (moved)
		{
			if (alt != null)
			{
				// 写成功了才更新基准：这一帧的目标矩形就是下一帧的起点。
				alt.Track = new Native.RECT(x, y, x + w, y + h);
				alt.TrackValid = true;
			}
			Interlocked.Increment(ref _frames);
			// 自激环的断点：我们写窗口这件事本身会把光标挤走（边从光标身上挪过去 / 目标窗口拿着鼠标捕获时
			// 系统会重新定位光标）。那个位移会在下一拍被补帧定时器当成"用户又动了"，于是再写一帧、再挤
			// 一次 —— 正好 10Hz，窗口越推越大（实测 19.7 秒里 2562 宽被推到 4662），松手也不停。
			// 写完立刻把光标读回来当新锚点：补帧那边下一次比对就是"没动"，环自己断掉。
			if (TryCursor(out var after) && (after.X != _prevPoint.X || after.Y != _prevPoint.Y))
			{
				_prevPoint = after;
				/* 这一条也在每帧路径上（自激环的防护，几乎每帧都成立），同样只在开探针时拼。 */
				if (HookProbe.Enabled)
				{
					HookProbe.W("WriteWindow 写窗口把光标挤到了 " + after.X + "," + after.Y + "，锚点跟着走");
				}
			}
		}
		/* hooks.c:1496 —— `if (conf.RefreshRate) ASleep(conf.RefreshRate); // Accurate!!!`
		 *
		 * 上游就插在「SetWindowPos 写完 + WM_SYNCPAINT 等完」之后、函数返回之前：
		 * 节流的是**下一帧**，不是这一帧的写入本身 —— 所以"钩子回调没返回、窗口已经到位"
		 * 这条同步语义一点没变，变的只是两帧之间的间隔。
		 *
		 * 与 WM_SYNCPAINT 熔断（H1）互不干扰：
		 *   · 熔断判的是"要不要等"，在节流**之前**就判完了，_syncPaintMisses 一个字都没动；
		 *   · 节流判的是"写完歇多久"，睡多久只由 AppConfig.RefreshDelayMs 算。
		 * 最坏一帧 = 熔断未触发时 SendMessageTimeout 的 120ms 上限 + 节流上限 255ms（上游 UCHAR 上限）
		 * = 375ms —— **这一档会超过系统约 300ms 的摘钩线**，所以它只在用户自己把值调得很高时才出现；
		 * 出厂是 0（不节流），上游默认也是 0。熔断一旦触发，那 120ms 就不再发生了。
		 *
		 * **超过 180 的取值有摘钩风险**（180 = 300ms 摘钩线 − 120ms SendMessageTimeout 上限，
		 * 是有依据的数不是拍脑袋）；熔断触发后该风险消失（最坏降到 255ms < 300ms）。
		 * 这里**不做任何钳制** —— 上游 UCHAR 同样允许 255，钳了就比上游窄，属于自己发明；
		 * 风险靠设置页文案警示，处置方式由主理人裁定（已定为「只改文案，不改语义」）。
		 *
		 * 上游 hooks.c:879 还有一处（EndDeferWindowPosNow）：本项目没有 BeginDeferWindowPos
		 * 那条批量定位路径（已全仓 grep 确认），每帧都是单次 MoveWindow/SetWindowPos，
		 * 所以只有这一个插入点 —— 不是漏做，是没有等价路径可插。 */
		ThrottleAfterWrite(cfg);
	}

	/// <summary>
	/// hooks.c:879 / :1496 的 `if (conf.RefreshRate) ASleep(conf.RefreshRate);`。
	///
	/// 语义全部交给 <see cref="AppConfig.RefreshDelayMs"/>（纯函数，自检直接钉）：
	/// 0 = 不睡、RezTimer 模式下不睡、其余按配置里的毫秒数睡。
	/// </summary>
	private void ThrottleAfterWrite(AppConfig? cfg)
	{
		int ms = AppConfig.RefreshDelayMs(cfg);
		if (ms <= 0)
		{
			return;
		}
		Interlocked.Increment(ref _throttleSleeps);
		Interlocked.Add(ref _throttleSleptMs, ms);
		if (ThrottleSleepForTest)
		{
			Native.AccurateSleep(ms);
		}
	}


	// ---------------- 补帧定时器（hooks.c:1999-2008 的 MOVE_TIMER）+「up 丢了」体检 ----------------

	/// <summary>
	/// 自检专用：只是个"这次拖动是自检发起的"标记，用来让 EndDrag 跳过松手补帧
	/// （自检里光标是测试进程的真实位置，不是事件里的点）。写入路径已经全同步，和它无关。
	/// </summary>
	internal static bool InlineWriteForTest { get; set; }

	/// <summary>
	/// 要一帧：拿实时光标，当场上锁算一遍、同步写一次。
	///
	/// 原版没有"请求帧"这一层 —— Shift/Ctrl 变化、还原定时器、最大化起手这些地方都是直接调
	/// MouseMove()（hooks.c:962/991/1482/1671/1996）。这里照抄：不排队、不节流、不跨线程。
	/// </summary>
	private void RequestFrame()
	{
		AppConfig? appConfig = _config();
		if (appConfig == null || _state == null || _hwnd == IntPtr.Zero)
		{
			return;
		}
		Native.POINT pt = TryCursor(out var live) ? live : _pendingPoint;
		// Monitor 可重入：钩子线程本来就拿着 _gate 的调用点（BeginDrag）不会自己堵自己。
		if (!Monitor.TryEnter(_gate))
		{
			return;
		}
		try
		{
			MoveMouse(appConfig, pt);
		}
		catch (Exception ex)
		{
			Log.Error(ex);
		}
		finally
		{
			Monitor.Exit(_gate);
		}
	}

	/// <summary>
	/// hooks.c:1853 的 `SetTimer(g_hwnd, MOVE_TIMER, 100, NULL)`。
	/// 原版只在 MoveRate/ResizeRate > 1 时才起；这里常驻，因为「up 丢了」的体检也挂在同一拍上 ——
	/// 而它并不会多出帧：光标没动就一帧都不写（见 OnMoveTimer）。
	/// </summary>
	private void StartMoveTimer()
	{
		if (_moveTimer == null)
		{
			_moveTimer = new Timer(OnMoveTimer, null, -1, -1);
		}
		_moveTimer.Change(MoveTimerMs, MoveTimerMs);
	}

	/// <summary>
	/// hooks.c:2003-2007：`GetCursorPos(&pt); if (state.prevpt.x != pt.x || state.prevpt.y != pt.y) MouseMove();`
	/// —— 光标没动就一帧都不写（"空闲不出帧"靠的就是这一条，自检里松手后帧数不涨也靠它）。
	///
	/// 原版的定时器跑在 g_hwnd 的消息循环上，与钩子天然串行；这里是线程池线程，
	/// 所以只抢一次不阻塞的锁：钩子正在写就跳过这一拍，绝不反过来把钩子堵住。
	/// </summary>
	private void OnMoveTimer(object? state)
	{
		AppConfig? appConfig = _config();
		if (appConfig == null)
		{
			return;
		}
		if (!Monitor.TryEnter(_gate))
		{
			return;
		}
		try
		{
			if (_action != CodeMove && _action != CodeResize)
			{
				StopMoveTimer();
				return;
			}
			if (!HealthCheckLostUp())
			{
				return;
			}
			if (!TryCursor(out var pt) || (pt.X == _prevPoint.X && pt.Y == _prevPoint.Y))
			{
				return;
			}
			_prevPoint = pt;
			MoveMouse(appConfig, pt);
		}
		catch (Exception ex)
		{
			Log.Error(ex);
		}
		finally
		{
			Monitor.Exit(_gate);
		}
	}

	/// <summary>
	/// 体检：鼠标键还按着吗？（注入输入 / 触控板 / 远程桌面偶尔会吞掉 up）
	///
	/// 只在"拖起来那一刻读到的键确实是按下"时才武装 —— 没处理过输入的线程上读键盘会稳定返回 0，
	/// 那种环境（自检、脚本注入）体检自己闭嘴，不能反过来把正常拖动掐掉。
	/// 另外要求钩子安静 LostUpSilenceMs、连中 3 拍才判定丢 up。
	/// </summary>
	/// <returns>true = 还在拖（或已经放弃体检）；false = 判定丢了 up，已经收尾。</returns>
	private bool HealthCheckLostUp()
	{
		bool stillDown = ButtonStillDown(_dragButton);
		if (!_lostUpArmed)
		{
			_lostUpArmed = stillDown;
			return true;
		}
		if (stillDown)
		{
			_lostUpTicks = 0;
			return true;
		}
		long quietMs = Environment.TickCount64 - Interlocked.Read(ref _lastMouseTick);
		if (quietMs < LostUpSilenceMs)
		{
			_lostUpTicks = 0;
			return true;
		}
		if (++_lostUpTicks < 3)
		{
			return true;
		}
		AbortLostMouseUp();
		return false;
	}

	private void StartRestoreTimer()
	{
		if (_restoreTimer == null)
		{
			_restoreTimer = new Timer(OnRestoreTick, null, -1, -1);
		}
		_restoreTimer.Change(RestoreTimerDelayMs, -1);
	}

	private void OnRestoreTick(object? _)
	{
		AppConfig? appConfig = _config();
		if (appConfig == null)
		{
			return;
		}
		lock (_gate)
		{
			try
			{
				if (_action != CodeMove || _state == null || _hwnd == IntPtr.Zero || !Native.IsWindow(_hwnd) || !TryCursor(out var pt))
				{
					return;
				}
				AltDragCore.RestoreAfterRemaximize(_state, _hwnd, pt);
				// 还原之后立刻补一帧，把窗口贴到光标下面（hooks.c:1482 同一处理）。
				_pendingPoint = pt;
				RequestFrame();
			}
			catch (Exception ex)
			{
				Log.Error(ex);
			}
		}
	}

	private void StopMoveTimer()
	{
		// 只停拍、不 Dispose：这个回调可能正跑在计时器自己的线程上。
		_moveTimer?.Change(-1, -1);
	}

	private void StopTimers()
	{
		StopMoveTimer();
		_restoreTimer?.Change(-1, -1);
	}

	// ---------------- 状态收尾 ----------------

	/// <summary>Rearm() 被调了几次。只给自检读，产品路径不消费它。</summary>
	/// <remarks>
	/// 为什么要这个计数器：看门狗重建钩子线程那条路曾经直接调 Install()，而 Install() 不广播
	/// HooksReinstalled —— 于是本类停在被掐断那一刻的 _alt / _triggerHeld 上，用户看到
	/// 「不按触发键，点哪都拖窗口」。那条路没法用黑盒断言（那要先把钩子线程弄死），
	/// 只能数"复位到底跑了几次"。
	/// </remarks>
	private int _rearmCount;

	internal int RearmCount => Volatile.Read(ref _rearmCount);

	/// <summary>钩子被重装之后调用：缝隙里丢掉的 up 事件不再来，把状态清干净。</summary>
	internal void Rearm()
	{
		Interlocked.Increment(ref _rearmCount);
		lock (_gate)
		{
			// 钩子重装过，这一次按压的 keyup 已经不保证还会来 —— 吞键记账一起清掉，
			// 免得后面某个无关的 keyup 被当成「该补发的短按」。
			CancelPendingTrigger(replay: false);
			_triggerSwallowed = false;
			_triggerReplayed = false;
			_alt = false;
			_triggerDownSeen = false;
			_triggerDown = false;
			Interlocked.Exchange(ref _triggerEventTick, 0L);
			Interlocked.Exchange(ref _triggerHeld, 0);
			StopTimers();
			ResetDragState();
		}
	}

	/// <summary>这个鼠标键现在还按着吗。自检可以经 ButtonProbeForTest 假造。</summary>
	private static bool ButtonStillDown(MouseButton button)
	{
		Func<MouseButton, bool>? probe = ButtonProbeForTest;
		if (probe != null)
		{
			return probe(button);
		}
		int vk = button switch
		{
			MouseButton.Left => Native.VK_LBUTTON,
			MouseButton.Middle => Native.VK_MBUTTON,
			MouseButton.Right => Native.VK_RBUTTON,
			MouseButton.X1 => 5,
			_ => 6,
		};
		return (Native.GetAsyncKeyState(vk) & 0x8000) != 0;
	}

	/// <summary>
	/// 鼠标键早就松了，那次 up 却没送到（钩子被系统摘掉 / 被安全软件拦掉）—— 自己把这次拖动收干净。
	/// 鼠标键早就松了，那次 up 却没送到（钩子被系统摘掉 / 被安全软件拦掉）—— 自己把这次拖动收干净。
	/// 不收的话几何会一直算下去，用户看到的是"手撒开了窗口还在抖"，只有 Esc 能停。
	/// </summary>
	private void AbortLostMouseUp()
	{
		int num = _action;
		StopTimers();
		HookProbe.W("没收到 up 但键已经松开 —— 自动收尾 action=" + num);
		Log.Info("按住拖拽：鼠标键已经松开，但没收到松开事件（钩子被系统摘过），自动结束这次拖动（action=" + num + "）");
		_action = Actions.CodeNone;
		_activated = false;
		_lostUpTicks = 0;
		_lostUpArmed = false;
		if ((num == CodeMove || num == CodeResize) && _hwnd != IntPtr.Zero && Native.IsWindow(_hwnd))
		{
			PostExitSizeMove(_hwnd);
		}
		_blockAltUp = false;
		ResetDragState();
	}

	/// <summary>Esc：放弃这次拖动（hooks.c:976-980 只清 action，不发 EXITSIZEMOVE）。</summary>
	private void CancelDrag()
	{
		Log.Info("按住拖拽：Esc 取消这次拖动（action=" + _action + "）");
		_action = Actions.CodeNone;
		_activated = false;
		StopTimers();
		// hooks.c:977-978：Esc 里紧跟着就是 UnhookMouse()，这次拖动不再接管鼠标。
		WantMouseHook(false);
		/* 还要把这一笔拖动的状态整个拍平：_blockAltUp / _blockMouseUp / _state / _hwnd。
		 * 以前只清 _action 和 _activated —— 留下的 _blockAltUp 会让下一次松触发键
		 * 走到 "补发一对假 Ctrl" 那条路（hooks.c 里 Esc 之后这些旗子是一起清的）。 */
		ResetDragState();
	}

	/// <summary>
	/// hooks.c:3768 / 4040 的 DragThreshold 判定：
	/// 移动侧 DragThreshold &gt;= 2，或 == 1 且窗口本来就贴着边/最大化；缩放侧 &gt;= 3。
	/// 命中就先挂 DRAG_WAIT —— 光标离开按下点超过 DragOutThresholdPx 才真正开始动窗口。
	/// 默认 DragThreshold=1，只对「本来就贴着屏幕边 / 最大化」的窗口生效，所以日常没有延迟感。
	/// </summary>
	private bool ShouldDragWait(AppConfig cfg, int action, nint hwnd)
	{
		if (action == CodeMove)
		{
			return cfg.DragThreshold >= 2 || (cfg.DragThreshold == 1 && IsAnySnapped(cfg, hwnd));
		}
		if (action == CodeResize)
		{
			return cfg.DragThreshold >= 3;
		}
		return false;
	}

	/// <summary>hooks.c:1462 的 IsAnySnapped：最大化，或者已经贴着某条工作区边（Aero 半屏 / 贴边）。</summary>
	/// <param name="cfg">
	/// 只为取 <see cref="AppConfig.SnapGap"/> —— 见下面 <c>tol</c> 那条注释。
	/// 不传这个参数的话，开了 SnapGap 之后"已吸附"会判不出来。
	/// </param>
	private static bool IsAnySnapped(AppConfig cfg, nint hwnd)
	{
		if (hwnd == IntPtr.Zero)
		{
			return false;
		}
		if (Native.IsZoomed(hwnd))
		{
			return true;
		}
		if (!Native.GetWindowRect(hwnd, out var wnd))
		{
			return false;
		}
		Native.RECT rcWork = Native.GetMonitorInfoAt(new Native.POINT((wnd.Left + wnd.Right) / 2, (wnd.Top + wnd.Bottom) / 2)).rcWork;
		if (rcWork.Width < 1 || rcWork.Height < 1)
		{
			return false;
		}
		// 原版用 GetWindowPlacement 的 rcNormalPosition 比显示器的 rcMonitor/rcWork；这里直接拿窗口矩形比工作区，
		// 判据一样：有一条边贴着、另一条轴覆盖了大半屏，就是「已经吸附」的窗口。
		//
		// 容差原来是写死的 2px，加了 SnapGap 之后它就是错的：吸上之后窗口离边正好 |SnapGap| 像素，
		// SnapGap=20 时「贴着边」判不出来 → DragThreshold==1 的窗口不再走 DRAG_WAIT →
		// 用户感觉到的是"吸过的窗口反而没有起手死区"。2px 那一档是窗口边框/DWM 不可见边框的
		// 正常误差，和 gap 是两个来源，所以相加而不是取大。
		int tol = SnapGap.TouchTolerance(cfg.SnapGap);
		bool touchL = Math.Abs(wnd.Left - rcWork.Left) <= tol;
		bool touchR = Math.Abs(wnd.Right - rcWork.Right) <= tol;
		bool touchT = Math.Abs(wnd.Top - rcWork.Top) <= tol;
		bool touchB = Math.Abs(wnd.Bottom - rcWork.Bottom) <= tol;
		bool tallEnough = wnd.Height * 2 >= rcWork.Height;
		bool wideEnough = wnd.Width * 2 >= rcWork.Width;
		return (touchL && tallEnough) || (touchR && tallEnough) || (touchT && wideEnough) || (touchB && wideEnough);
	}

	/// <summary>
	/// <see cref="ShouldDragWait"/> 的自检入口。
	///
	/// 为什么必须开个口子而不是直接测 <see cref="IsAnySnapped"/>：SnapGap 那一条要验的是
	/// "容差跟着 gap 走"这件事在**真实判断链**上成立（DragThreshold==1 时会不会走 DRAG_WAIT），
	/// 拆开验就只能验到中间那一步，而这次的坑恰恰在"两步之间少了一步"。
	/// </summary>
	internal bool ShouldDragWaitForTest(AppConfig cfg, int action, nint hwnd) => ShouldDragWait(cfg, action, hwnd);

	private void ResetDragState()
	{
		/* ---- 兜底漏斗：还原拖动半透明 ----
		 *
		 * 所有"这一次拖动结束"的路最后都落到这里：CancelDrag（Esc）/ AbortLostMouseUp（up 丢了）/
		 * Dispose（程序退出）/ EndDrag 的 `if (!_alt)` 分支 / Rearm（钩子被重装）。
		 * 所以它是半透明唯一可靠的收尾点，位置必须在 `_state = null;` **之前** ——
		 * 账本就在 _state 上，清了之后再想还原，原始 alpha 已经没人知道了。
		 *
		 * Restore 是幂等的（Applied == false 立刻返回），和 EndDrag 里那次重复调用无害。 */
		AltState? dyingState = _state;
		if (dyingState != null && _hwnd != nint.Zero)
		{
			DragOpacity.Restore(_hwnd, ref dyingState.Opacity);
		}
		_state = null;
		_dragWait = false;
		_lastEventTime = 0u;
		_hwnd = IntPtr.Zero;
		_activated = false;
		_blockAltUp = false;
		_blockMouseUp = false;
		_ctrl = false;
		_lostUpTicks = 0;
		_lostUpArmed = false;
		// 手已经离开、状态也收干净了：鼠标钩子不再需要（altdrag hooks.c:1084-1086 的 UnhookMouse）。
		// 下一次按下触发键会重新按需装回来。
		WantMouseHook(false);
	}

	// ---------------- 小工具 ----------------

	private static bool TryCursor(out Native.POINT pt)
	{
		Func<Native.POINT?>? cursorProbeForTest = CursorProbeForTest;
		if (cursorProbeForTest != null)
		{
			Native.POINT? pOINT = cursorProbeForTest();
			if (pOINT.HasValue)
			{
				pt = pOINT.GetValueOrDefault();
				return true;
			}
			pt = default(Native.POINT);
			return false;
		}
		return Native.GetCursorPos(out pt);
	}

	/// <summary>
	/// hooks.c:1494-1508 的那段复查：触发键此刻还按着吗。
	///
	/// 判据顺序（v1.6.2）：
	///   1. 自检桩；
	///   2. **钩子自己记的状态** —— 唯一能跨线程读、又不受「异步键状态跟着线程走」
	///      影响的来源。老实现直接问 GetAsyncKeyState，而这段代码最常被
	///      OnTriggerHoldTick（线程池线程）调用，在那里永远读回「没按下」；
	///   3. 钩子还没见过这个键（刚启动 / 钩子没装上 / 触发键是注入进来的）才退回物理状态。
	/// </summary>
	private bool TriggerStillHeld(AppConfig cfg)
	{
		Func<bool>? triggerProbeForTest = TriggerProbeForTest;
		if (triggerProbeForTest != null)
		{
			return triggerProbeForTest();
		}
		if (_triggerDownSeen)
		{
			if (!_triggerDown)
			{
				return false;
			}
			long idle = Environment.TickCount64 - Interlocked.Read(ref _triggerEventTick);
			if (idle > TriggerIdleLimitMs)
			{
				HookProbe.W("TriggerStillHeld：钩子已经 " + idle + "ms 没再见过触发键事件，按松开处理");
				return false;
			}
			return true;
		}
		return KeysUtil.IsPhysicallyDown(cfg.TriggerKey);
	}

	/// <summary>
	/// v1.6.0：这台键盘按的触发键算不算数。配置留空 = 所有键盘都算；
	/// 解析不出设备（老系统、远程桌面、注入按键）也一律算 —— 宁可不拦，别把人挡在门外。
	/// </summary>
	/// <summary>
	/// v1.6.3：把「这只键是哪台键盘按的」丢到线程池去问，钩子回调立刻返回。
	///
	/// 解析本身会阻塞几十~几百毫秒（等 Raw Input、按 15.6ms 的定时器精度轮询），
	/// 放在钩子回调里就是全系统输入卡顿；放在线程池上则完全无害 —— 200ms 的长按
	/// 窗口足够它跑完，跑不完就按"放行"处理（宁可不拦，别把人挡在门外）。
	/// </summary>
	private void KickDeviceResolve(AppConfig cfg, int vk)
	{
		Func<int, string?>? deviceResolver = DeviceResolver;
		if (string.IsNullOrEmpty(cfg.Device) || deviceResolver == null)
		{
			_triggerDeviceAllowed = true;
			_triggerDeviceKnown = true;
			return;
		}
		int gen = Interlocked.Increment(ref _deviceGen);
		ThreadPool.QueueUserWorkItem(_ =>
		{
			bool allowed;
			try
			{
				allowed = DeviceAllows(cfg, vk);
			}
			catch
			{
				allowed = true;
			}
			// 期间又按了一次（或已经松开）就作废这次结果，别让旧结论盖住新的按压。
			if (Volatile.Read(ref _deviceGen) != gen)
			{
				return;
			}
			_triggerDeviceAllowed = allowed;
			_triggerDeviceKnown = true;
			HookProbe.W("设备解析完成：vk=" + vk + " allowed=" + allowed + " cfg.Device=" + cfg.Device);
			// 阈值 0（按下即生效）时，转正就卡在这次解析上 —— 这里补上。
			// 阈值 > 0 的不在这里转正：长按定时器到点时会自己复查设备结论。
			if (!allowed || cfg.TriggerHoldMs > 0 || !_triggerDown || _activated)
			{
				return;
			}
			if (!Monitor.TryEnter(_gate, 50))
			{
				HookProbe.W("设备解析完成，阈值 0：拿不到锁，放弃补转正。vk=" + vk);
				return;
			}
			try
			{
				if (_triggerDown && !_activated && !_alt)
				{
					HookProbe.W("设备解析完成，阈值 0：补转正。vk=" + vk);
					ArmTrigger(cfg);
				}
			}
			finally
			{
				Monitor.Exit(_gate);
			}
		});
	}

	/// <summary>
	/// 自检用：设备解析走线程池，断言必须等它落定，否则测的是「还没解析完」的中间态。
	/// </summary>
	/// <summary>
	/// 自检用：等「按住状态」变成期望值。设备解析在线程池上跑，断言不能假设它已经回来。
	/// </summary>
	internal bool WaitHeldForTest(bool expected, int timeoutMs = 1500)
	{
		long start = Environment.TickCount64;
		while (Environment.TickCount64 - start < timeoutMs)
		{
			if (TriggerHeld == expected)
			{
				Thread.Sleep(20);
				return TriggerHeld == expected;
			}
			Thread.Sleep(2);
		}
		return TriggerHeld == expected;
	}

	internal bool WaitDeviceResolvedForTest(int timeoutMs = 2000)
	{
		long start = Environment.TickCount64;
		while (!_triggerDeviceKnown && Environment.TickCount64 - start < timeoutMs)
		{
			Thread.Sleep(2);
		}
		Thread.Sleep(20);
		HookProbe.W("WaitDeviceResolved：known=" + _triggerDeviceKnown + " allowed=" + _triggerDeviceAllowed + " down=" + _triggerDown + " alt=" + _alt + " act=" + _activated + " held=" + TriggerHeld);
		return _triggerDeviceKnown;
	}

	private static bool DeviceAllows(AppConfig cfg, int vk)
	{
		string wanted = cfg.Device ?? "";
		if (wanted.Length == 0)
		{
			return true;
		}
		Func<int, string?>? deviceResolver = DeviceResolver;
		if (deviceResolver == null)
		{
			return true;
		}
		string? actual;
		try
		{
			actual = deviceResolver(vk);
		}
		catch
		{
			return true;
		}
		if (string.IsNullOrEmpty(actual))
		{
			return true;
		}
		// 多选：配置里可能勾了好几台键盘，列表里的任意一台都算数。
		return AppConfig.DeviceAllowed(wanted, actual);
	}

	/// <summary>v1.6.0：按下了触发键，但还没到长按阈值 —— 先吞住，等定时器或者抬起。</summary>
	private void BeginPendingTrigger(AppConfig cfg, int vk)
	{
		_triggerPending = true;
		_pendingVk = vk;
		_pendingConfig = cfg;
		// 还没转正就先装：兜底路径（按下鼠标那一刻才 ArmTrigger）靠的正是这一下点击本身。
		WantMouseHook(true);
		_triggerTimer ??= new Timer(OnTriggerHoldTick, null, Timeout.Infinite, Timeout.Infinite);
		_triggerTimer.Change(Math.Clamp(cfg.TriggerHoldMs, 1, 5000), Timeout.Infinite);
	}

	/// <summary>按够时间了：这就是"按住触发键"，转正。</summary>
	private void OnTriggerHoldTick(object? state)
	{
		if (_pendingConfig == null || !_triggerPending)
		{
			return;
		}
		// 这个回调跑在线程池线程上，而钩子回调、鼠标拖动都在 _gate 里改同一批状态。
		// 用 TryEnter（带超时）而不是 lock：钩子回调里可能正在等 WM_ENTERSIZEMOVE 的
		// 200ms 超时，长按回调绝不该在这条路上排队；拿不到就等下一轮。
		if (!Monitor.TryEnter(_gate, 50))
		{
			_tickRetry++;
			HookProbe.W("长按计时到点：_gate 忙，第 " + _tickRetry + " 次重排");
			if (_tickRetry <= 40 && _triggerPending)
			{
				_triggerTimer?.Change(20, Timeout.Infinite);
			}
			else
			{
				_tickRetry = 0;
				// 吞过就得还：这条路上 keyup 未必还来，先把按键补发给前台，别让用户白按一下。
				CancelPendingTrigger(replay: _triggerSwallowed);
			}
			return;
		}
		try
		{
			_tickRetry = 0;
			AppConfig? cfg = _pendingConfig;
			if (cfg == null || !_triggerPending)
			{
				return;
			}
			if (!TriggerStillHeld(cfg))
			{
				HookProbe.W("长按计时到点，但触发键已经不在了 —— 取消。hookSeen=" + _triggerDownSeen + " hookDown=" + _triggerDown + " raw=0x" + ((int)Native.GetAsyncKeyState(KeysUtil.ToVirtualKey(cfg.TriggerKey))).ToString("X"));
				// 我键都吞了，用户却已经松手：这一次按压必须还给前台，否则就是「按了没反应」。
				CancelPendingTrigger(replay: _triggerSwallowed);
				return;
			}
			// 设备范围异步解析完了就核对一下：不是勾中的键盘就别转正。
			if (_triggerDeviceKnown && !_triggerDeviceAllowed)
			{
				HookProbe.W("长按计时到点，但这只键盘不在允许范围 —— 取消。cfg.Device=" + cfg.Device);
				Log.Info("按住拖拽：这次触发键不是配置里勾选的键盘发出的（只认：" + cfg.Device + "），本次忽略");
				// 不在白名单的键盘不该被吞：补发一次，让它的触发键照常打字。
				CancelPendingTrigger(replay: _triggerSwallowed);
				return;
			}
			HookProbe.W("长按计时到点：转正。hookSeen=" + _triggerDownSeen + " hookDown=" + _triggerDown);
			ArmTrigger(cfg);
		}
		finally
		{
			Monitor.Exit(_gate);
		}
	}

	/// <summary>把触发键置成"按下"（hooks.c 里 Alt 按下那一步），从这一刻起鼠标归按住拖拽。</summary>
	private void ArmTrigger(AppConfig cfg)
	{
		HookProbe.W("ArmTrigger：转正（_alt=true, triggerHeld=1）");
		Log.Info("按住拖拽：触发键已按住（" + cfg.TriggerKey + "），鼠标交给按住拖拽");
		// 转正了：接下来这一下鼠标点击必须由我们拿到（altdrag hooks.c:956 的 HookMouse）。
		WantMouseHook(true);
		_triggerPending = false;
		_pendingConfig = null;
		_triggerTimer?.Change(Timeout.Infinite, Timeout.Infinite);
		_alt = true;
		Interlocked.Exchange(ref _triggerHeld, 1);
		_blockAltUp = false;
		_blockMouseUp = false;
		_ctrlIsTrigger = IsCtrlKey(cfg.TriggerKey);
		if (_ctrlIsTrigger)
		{
			_ignoreCtrl = true;
		}
	}

	/// <summary>
	/// 取消还没转正的那次按压。replay = 这是一次短按：把按键原样补发给前台，
	/// 用户按 Enter 就该得到回车 —— 触发键不能因为被选作触发键就把自己的功能弄丢。
	/// </summary>
	private void CancelPendingTrigger(bool replay)
	{
		if (!_triggerPending)
		{
			return;
		}
		_triggerPending = false;
		_pendingConfig = null;
		_triggerTimer?.Change(Timeout.Infinite, Timeout.Infinite);
		/* 短按触发键（没到长按阈值）时，BeginPendingTrigger 已经把鼠标钩子装上了 ——
		 * 这里必须把它卸掉，否则用户每按一次普通的 Enter，整条低级鼠标钩子就永久挂在链头：
		 * 之后每一次鼠标移动都要先进我们的回调，还会和手势那套抢链头顺序。
		 * altdrag 的 HookMouse()/UnhookMouse() 是成对的（hooks.c:1084-1086 松手就卸）。
		 *
		 * v1.7.1：判据只有这一处 —— `_alt` 还立着就说明「按住」还在（按下鼠标那一刻的兜底
		 * 刚转正、或者自动重复把计时又点着了），这时卸掉鼠标钩子，用户下一次点击就
		 * 根本进不到 BeginDrag，现象正是「按住触发键点鼠标没反应」。
		 * 以前这里底下还有一句无条件 `if (_action == None) WantMouseHook(false);`，
		 * 把上面这个闸绕过去了，等于刚装上就卸 —— 删掉。 */
		if (_action == Actions.CodeNone && !_alt)
		{
			WantMouseHook(false);
		}
		if (replay)
		{
			// 走带记账的版本：同一次按压在「长按定时器取消」和「抬起」两条路上都要求补发时，
			// 只补一次（用户按一下 Enter 不该得到两个回车）。
			ReplaySwallowedTap(_pendingVk);
		}
	}

	/// <summary>
	/// 补发一对按下/抬起（打上自己的 MagicExtraInfo，钩子会忽略，不会被当成真的又按了一次）。
	/// </summary>
	/// <summary>
	/// v1.7.0：吞键模式下把吃掉的那一下还给前台（一次按压只还一次）。
	/// </summary>
	private void ReplaySwallowedTap(int vk)
	{
		if (_triggerReplayed)
		{
			return;
		}
		_triggerReplayed = true;
		ReplayKey(vk);
	}

	private static void ReplayKey(int vk)
	{
		if (vk <= 0)
		{
			return;
		}
		Action<int>? probe = ReplayProbeForTest;
		if (probe != null)
		{
			probe(vk);
			return;
		}
		try
		{
			// 方向键、Home/End/PgUp/PgDn、Insert/Delete、小键盘除号、右 Ctrl/右 Alt、NumLock 要带扩展位。
			bool extended = vk == 0x21 || vk == 0x22 || vk == 0x23 || vk == 0x24 || vk == 0x25 ||
			    vk == 0x26 || vk == 0x27 || vk == 0x28 || vk == 0x2D || vk == 0x2E || vk == 0x90 ||
			    vk == 0x6F || vk == 0xA3 || vk == 0xA5 || vk == 0x5C;
			uint flags = extended ? Native.KEYEVENTF_EXTENDEDKEY : 0u;
			Native.KEYBDINPUT[] keys = new Native.KEYBDINPUT[2];
			keys[0].wVk = (ushort)vk;
			keys[0].dwFlags = flags;
			keys[0].dwExtraInfo = HookEngine.MagicExtraInfo;
			keys[1].wVk = (ushort)vk;
			keys[1].dwFlags = flags | Native.KEYEVENTF_KEYUP;
			keys[1].dwExtraInfo = HookEngine.MagicExtraInfo;
			Native.INPUT[] inputs = new Native.INPUT[2];
			for (int i = 0; i < 2; i++)
			{
				inputs[i].type = Native.INPUT_KEYBOARD;
				inputs[i].u.ki = keys[i];
			}
			Native.SendInput(2u, inputs, Marshal.SizeOf(typeof(Native.INPUT)));
		}
		catch (Exception ex)
		{
			Log.Error(ex);
		}
	}

	private static Native.POINT CursorOrZero()
	{
		if (TryCursor(out var pt))
		{
			return pt;
		}
		return default(Native.POINT);
	}

	/// <summary>
	/// Shift 此刻按着没有（Lower 动作按住 Shift = 最小化，hooks.c:1650 一带）。
	/// 先看键盘钩子记下的物理状态；钩子是在这次按键之后才装的这种边角情况再退回异步键状态兜一次。
	/// </summary>
	private bool IsShiftDown()
	{
		if (_shiftPhys)
		{
			return true;
		}
		try
		{
			return (Native.GetAsyncKeyState(Native.VK_SHIFT) & 0x8000) != 0;
		}
		catch
		{
			return false;
		}
	}

	private static bool IsCtrlKey(string? id)
	{
		int num = KeysUtil.ToVirtualKey(id ?? "");
		return num == 17 || num == 162 || num == 163;
	}

	private static bool IsITunes(nint hwnd)
	{
		return AppRules.ClassNameOf(hwnd).IndexOf("iTunes", StringComparison.OrdinalIgnoreCase) >= 0;
	}

	private static MouseButton XButtonOf(Native.MSLLHOOKSTRUCT ms)
	{
		return ((ms.mouseData >> 16) & 0xFFFF) == 1 ? MouseButton.X1 : MouseButton.X2;
	}

	private static void CenterWindow(nint hwnd)
	{
		AltState altState = new AltState();
		if (!Native.GetWindowRect(hwnd, out var wnd))
		{
			return;
		}
		AltDragCore.RecordOrigin(altState, hwnd, wnd);
		Native.POINT pt = default(Native.POINT);
		Native.GetCursorPos(out pt);
		Native.RECT rcWork = Native.GetMonitorInfoAt(pt).rcWork;
		int num = rcWork.Left + (rcWork.Width - altState.OriginWidth) / 2;
		int num2 = rcWork.Top + (rcWork.Height - altState.OriginHeight) / 2;
		Native.MoveWindow(hwnd, num, num2, altState.OriginWidth, altState.OriginHeight, bRepaint: true);
	}

	private static void ToggleTopmost(nint hwnd)
	{
		long windowLong = Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE);
		bool flag = (windowLong & Native.WS_EX_TOPMOST) != 0;
		Native.SetWindowPos(hwnd, flag ? Native.HWND_NOTOPMOST : Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE);
	}

	public void Dispose()
	{
		lock (_gate)
		{
			if (!_disposed)
			{
				_disposed = true;
				StopTimers();
				_restoreTimer?.Dispose();
				_triggerTimer?.Dispose();
				_moveTimer?.Dispose();
				_restoreTimer = null;
				_triggerTimer = null;
				_moveTimer = null;
				ResetDragState();
			}
		}
	}
}