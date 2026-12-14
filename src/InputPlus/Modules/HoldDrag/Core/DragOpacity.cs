#nullable disable
// HoldDrag · Core/DragOpacity.cs
//
// 拖动窗口时把它变半透明、松手还原（AltSnap 的 [General] MoveTrans）。
//
// 上游事实（AltSnap-main/hooks.c）：
//   · `UCHAR MoveTrans`（:214），出厂 255（:322）；
//   · `:636` `if (conf.MoveTrans == 0 || conf.MoveTrans == 255) return;` → **0 和 255 都是关**，
//     有效区间 1..254；
//   · 唯一实现是 `SetWindowTrans()`（:632-666）；
//   · 按下就设，不等任何拖动阈值（:5176，`init_movement_and_actions()` 里 ActionMove/ActionResize
//     返回之后无条件一行 `SetWindowTrans(state.hwnd)`），**只**在 MOUVEMENT 那一支里；
//   · 松手还原（:5648，BUTTON_UP 分支第一件事）、取消还原（:5730，UnhookMouse 里）、
//     另外 :3343 滚轮改透明度那条路会 `SetWindowTrans((HWND)-1)`。
//
// ---------------------------------------------------------------------------
// 上游有两处 bug，这里必须挡住 —— 挡不住就是把用户别的窗口永久搞坏
// ---------------------------------------------------------------------------
//
// ① 不许摘别人的 WS_EX_LAYERED 位。
//    `GetLayeredWindowAttributes` 对 `UpdateLayeredWindow` 类窗口（WPF `AllowsTransparency`、
//    我们自己的 OsdWindow / OsdBandSurface）**是失败的**。上游在失败时把 `oldtrans` 留成 0，
//    还原时走 `if (!oldtrans || oldtrans == 255)` 把它当初"本来不透明"，于是把
//    WS_EX_LAYERED **摘掉** —— 等于把一个画好的分层窗口打成普通窗口。
//    这里对应判据 3：`probeOk == false` → `Apply = false`。**宁可不做，不能做坏。**
//
// ② 不许丢原始 alpha。
//    `:3343` 的 `SetWindowTrans((HWND)-1)` 分支只做 `oldhwnd=NULL; oldtrans=0;`，**不还原**。
//    于是拖动中滚一下滚轮 → 拖动前那一档原始 alpha 被永久丢弃 → 松手时因为 oldhwnd==NULL
//    什么都不做 → 窗口停在滚轮最后调到的 alpha 上。这是"漏还原"的现成样本。
//    这里对应两件事：
//      · 原始 alpha 有内存（DragOpacityState.AlphaBefore）和磁盘（DragOpacityLedger）两份，
//        内存跟着这一次拖动走、磁盘跟着进程走（救崩溃）；
//      · `Restore` **幂等**（`Applied == false` 立刻返回），随时可调、可重复调，含 Dispose。
//    本轮明确不做 AC_TRANSPARENCY（拖动中滚轮调透明度），见 docs/holddrag-gaps-spec.md 379 行：
//    它和 winTransparent 抢同一个 alpha，语义没法对用户解释。
//
// ③ 颜色键窗口也不碰（判据 4）。
//    用 `LWA_COLORKEY` 抠背景的窗口，我们再给 `LWA_ALPHA` 会顺手把颜色键撤掉 ——
//    用户看到的是"毛边突然回来了"。所以 `(flags & LWA_COLORKEY) != 0` → `Apply = false`。
//
// 分层：本文件的 Decide / PlanRestore / 记录结构全部是**纯函数或纯数据**，
// 只有 Apply / Restore 两层碰 Win32；盘上账本在 DragOpacityLedger.cs（独立文件，可单独测）。
// 自检要能在不碰真窗口的前提下把 8 条判据全钉住 —— 这条链路上"少做"和"做坏"是两个
// 完全不同的现场，而它们的分界就在 Decide 的返回值上。

using System;

namespace InputPlus.Modules.HoldDrag;

/// <summary>
/// 一次"要不要变半透明、变完怎么还"的判定结果。
///
/// <para>整个类里唯一在纯函数与执行层之间流动的结构体：<see cref="DragOpacity.Decide"/> 产出它，
/// <see cref="DragOpacity.PlanRestore"/> 消费它，<see cref="DragOpacity.Apply"/> 把它记进
/// <see cref="DragOpacityState"/>、并在还原时再造一份出来喂 <see cref="DragOpacity.PlanRestore"/>。
/// 所以"设的时候怎么记账"和"还的时候按什么还"走的是同一份数据、同一套判据 —— 这是不会丢账的结构保证。</para>
/// </summary>
/// <param name="Apply">这次到底动不动这个窗口。false 时其余字段基本没有意义（<paramref name="Target"/> 除外，它是配置值）。</param>
/// <param name="WasLayered">
/// 动之前它自己就是分层窗口吗。false 意味着 <see cref="DragOpacity.Apply"/> 亲手加了
/// WS_EX_LAYERED，还原时必须摘掉 —— 这个位是我们加的，摘它是还账，不是破坏。
/// </param>
/// <param name="AlphaBefore">动之前那一档 alpha（255 = 本来完全不透明）。</param>
/// <param name="Target">要压到多少（= MoveTrans，1..254）。</param>
internal readonly record struct OpacityDecision(bool Apply, bool WasLayered, byte AlphaBefore, byte Target);

/// <summary>
/// 还原动作。<see cref="StripLayered"/> 不是"把 alpha 调回 255"，而是连 WS_EX_LAYERED 一起摘 ——
/// 对"我们加的位"和"本来就是 255 的 layered 窗口"是同一个正确结果（都回到完全不透明）。
/// </summary>
internal enum RestoreAction
{
	/// <summary>这次没动过窗口，什么都不用做。</summary>
	None,

	/// <summary>把 alpha 拉回 255，然后摘掉 WS_EX_LAYERED。</summary>
	StripLayered,

	/// <summary>只把 alpha 改回原值，**不动** WS_EX_LAYERED（那本来就是人家的）。</summary>
	SetAlpha
}

/// <summary>
/// 这一次拖动的透明账（跟着 <see cref="AltState"/> 走）。
///
/// <para>为什么不是 bool + 几个字段散在 AltState 里：这三样必须一起被写、一起被清，
/// 而且 <see cref="Applied"/> 是"<see cref="DragOpacity.Restore"/> 只能生效一次"的唯一依据。
/// 散着放，早晚会出现"改了一个忘了另一个"—— 那种 bug 的表现是窗口永久半透明，
/// 而且要等用户重启程序才发现。</para>
///
/// <para>字段用 internal 而不是属性：它会被 `ref` 传进 Apply / Restore（<c>ref _state.Opacity</c>），
/// 属性做不到，而 copy-in/copy-out 会让"记账"落在一个副本上 —— 那就是丢账。</para>
/// </summary>
internal struct DragOpacityState
{
	/// <summary>已经在这个窗口上设过半透明、且还没还原。</summary>
	internal bool Applied;

	/// <summary>设之前它就是分层窗口（还原时要决定"摘位"还是"改回 alpha"）。</summary>
	internal bool WasLayered;

	/// <summary>设之前那一档 alpha（原始值，唯一权威之一；另一份在盘上账本里）。</summary>
	internal byte AlphaBefore;
}

/// <summary>
/// 拖动期间半透明的判据与执行层（AltSnap <c>SetWindowTrans</c> 的正确版本）。
///
/// <para>调用点是 AltDragSink 的四处（见 docs/holddrag-gaps-spec.md 312-323 行），
/// 本文件不关心它们在哪，只保证：设一次、还原一次、还原可重复调。</para>
/// </summary>
internal static class DragOpacity
{
	/// <summary>完全不透明的 alpha（Win32 的 LWA_ALPHA 上限）。</summary>
	internal const byte Opaque = 255;

	/// <summary>
	/// 要不要在这次拖动里把这个窗口变半透明（hooks.c:636 的判据 + 四条我们自己加的护栏）。
	///
	/// <para>五条，**顺序不能换**（第 4 条要读 <paramref name="flags"/>，而 flags 只在
	/// <paramref name="probeOk"/> 为真时才有意义）：</para>
	/// <list type="number">
	/// <item><c>moveTrans</c> 不在 1..254 → <c>Apply=false</c>。**0 与 255 都是"关"**（上游 :636），
	/// 出厂值是 255，所以"没配过"必须等于"没这个功能"。负数 / 超 255 同理当关处理
	/// （配置层已经钳过，这里只防绕过配置的直接调用）。</item>
	/// <item>本来不是分层窗口 → <c>Apply=true, WasLayered=false, AlphaBefore=255</c>。
	/// 还原时摘掉我们自己加的 WS_EX_LAYERED 位即可。</item>
	/// <item>是分层窗口但<b>探不出来</b>（<c>GetLayeredWindowAttributes</c> 失败）→ <c>Apply=false</c>。
	/// 这就是 <c>UpdateLayeredWindow</c> 类窗口（WPF <c>AllowsTransparency</c>、我们自己的
	/// OsdWindow / OsdBandSurface）：碰它就是在不知道原始 alpha 的情况下改它，还原时还会摘掉人家的位。
	/// **宁可不做，不能做坏**（上游 bug ① 的反例）。</item>
	/// <item>是分层窗口且带 <c>LWA_COLORKEY</c> → <c>Apply=false</c>。
	/// 给这类窗口 <c>SetLayeredWindowAttributes(..., LWA_ALPHA)</c> 会**替换**掉它原来的 flags，
	/// 颜色键当场失效 —— 用户看到"毛边突然回来了"。</item>
	/// <item>其余（分层 + 探得到 + 有 <c>LWA_ALPHA</c> + 无颜色键）→
	/// <c>Apply=true, WasLayered=true, AlphaBefore=alpha</c>。</item>
	/// </list>
	///
	/// <para>判据 4 之后还有一条**在这台机器上实测撞到过**的护栏：分层窗口探得出属性、
	/// 但 <c>flags</c> 里既没有 <c>LWA_ALPHA</c> 也没有 <c>LWA_COLORKEY</c>（alpha 读数
	/// 是 0、语义未定义）→ 也不碰。实测：只打了 <c>WS_EX_LAYERED</c>、一次属性都没设的窗口，
	/// <c>GetLayeredWindowAttributes</c> 会**成功**并回填 <c>flags=0</c>、<c>alpha=0</c>。
	/// 这种窗口我们既不知道原 alpha、也不知道它打算怎么用分层，给它设 <c>LWA_ALPHA</c>
	/// 再"还原"时必然要摘掉那个位 —— 那正是上游 bug ① 的形态，只是入口换了。
	/// 按 255 记也是一样的错（还原 = 摘位），所以只能整条不做。</para>
	///
	/// <para>纯函数：不碰窗口、不碰磁盘、不读配置，自检直接喂 9 组数就能钉死。</para>
	/// </summary>
	/// <param name="moveTrans"><see cref="AppConfig.MoveTrans"/>（0..255，1..254 才有效）。</param>
	/// <param name="exStyle">窗口的 GWL_EXSTYLE。</param>
	/// <param name="probeOk"><c>GetLayeredWindowAttributes</c> 是否成功（未分层时无意义，传 false）。</param>
	/// <param name="flags"><c>GetLayeredWindowAttributes</c> 回填的 flags（LWA_ALPHA / LWA_COLORKEY）。</param>
	/// <param name="alpha"><c>GetLayeredWindowAttributes</c> 回填的 alpha。</param>
	internal static OpacityDecision Decide(int moveTrans, long exStyle, bool probeOk, uint flags, byte alpha)
	{
		// 目标值：只在 1..254 时有意义，其余一律算"关"（此时 Target 只是个占位，不会被用来写窗口）。
		byte target = (byte)Math.Clamp(moveTrans, 0, 255);
		if (moveTrans < 1 || moveTrans > 254)
		{
			// 判据 1：0 与 255 都是关（hooks.c:636）。出厂 255，所以这条是"默认零行为变化"的守门人。
			return new OpacityDecision(false, false, Opaque, target);
		}
		if ((exStyle & Native.WS_EX_LAYERED) == 0)
		{
			// 判据 2：本来不透明。我们自己加位，还原时摘掉。
			return new OpacityDecision(true, false, Opaque, target);
		}
		if (!probeOk)
		{
			// 判据 3：ULW 类窗口探不出来 —— 不许碰（上游 bug ①）。
			return new OpacityDecision(false, true, Opaque, target);
		}
		if ((flags & Native.LWA_COLORKEY) != 0)
		{
			// 判据 4：颜色键窗口 —— 给 LWA_ALPHA 会把颜色键撤掉。
			return new OpacityDecision(false, true, Opaque, target);
		}
		if ((flags & Native.LWA_ALPHA) == 0)
		{
			// 判据 5：探得出、但压根没设过 alpha（flags=0，alpha 读数不作数）——
			// 不知道原值就没法"原样还回去"，而唯一的还法（摘位）会破坏人家的分层窗口。
			return new OpacityDecision(false, true, Opaque, target);
		}
		// 判据 6：分层 + 探得到 + 有 LWA_ALPHA + 无颜色键 → 原始 alpha 原样记下来。
		return new OpacityDecision(true, true, alpha, target);
	}

	/// <summary>
	/// 还原时到底做什么（纯函数）。
	///
	/// <list type="bullet">
	/// <item><c>WasLayered == false</c> → <see cref="RestoreAction.StripLayered"/>：
	/// WS_EX_LAYERED 是我们加的，必须摘掉，否则那个窗口从此走分层渲染路径
	/// （远程桌面 / 录屏会变慢，WindowService.SetOpacity 的注释里有同样的结论）。</item>
	/// <item><c>WasLayered == true</c> 且 <c>AlphaBefore == 255</c> → <see cref="RestoreAction.StripLayered"/>：
	/// 本来就是"分层但完全不透明"，摘掉位之后视觉完全一致，还省掉那条分层渲染路径。
	/// （这是上游 `if (!oldtrans || oldtrans == 255)` 的**意图**，只是它把"探不出来"也算进了这一支 ——
	/// 那一半由判据 3 堵在 Apply 之前，这里剩下的都是已知原始值的窗口，摘位是安全的。）</item>
	/// <item>其余 → <see cref="RestoreAction.SetAlpha"/>：把原始 alpha 原样写回去，
	/// **不动** WS_EX_LAYERED（那个位是人家的）。</item>
	/// </list>
	///
	/// <para><c>Apply == false</c> 时返回 <see cref="RestoreAction.None"/>：那种情况下我们
	/// 一个字节都没写过，去"还原"就是主动破坏。执行层自己造 decision 时 Apply 恒为 true，
	/// 这一条只保护误用。</para>
	/// </summary>
	internal static RestoreAction PlanRestore(OpacityDecision d)
	{
		if (!d.Apply)
		{
			return RestoreAction.None;
		}
		if (!d.WasLayered)
		{
			return RestoreAction.StripLayered;
		}
		if (d.AlphaBefore == Opaque)
		{
			return RestoreAction.StripLayered;
		}
		return RestoreAction.SetAlpha;
	}

	/// <summary>
	/// 把窗口压到 <paramref name="moveTrans"/> 那一档（上游 <c>SetWindowTrans(state.hwnd)</c>）。
	///
	/// <para>顺序是**先写盘、再改窗口**，这是本条链路上唯一不可调换的一步：
	/// 反过来就是"窗口已经变了，但盘上没记" —— 那一刻进程被杀，用户那个窗口就永久半透明了，
	/// 而且下次启动 `--reset-opacity` 也不知道该救谁。写盘失败也继续改窗口
	/// （磁盘问题不该让功能静默失效），但 <see cref="DragOpacityLedger.Write"/> 会留一条 Warn。</para>
	///
	/// <para>幂等：<paramref name="state"/>.Applied 已经是 true 就直接返回。同一次拖动里
	/// BeginDrag 只会调一次，但这条护栏让"以后有人在 MOUVEMENT 里每帧调一次"也不会把
	/// 半透明档位叠起来（上游 :5176 是每次 init 都调，靠 oldhwnd 短路才没出事）。</para>
	/// </summary>
	/// <param name="hwnd">目标窗口（BeginDrag 已经归一到 GA_ROOT）。</param>
	/// <param name="moveTrans"><see cref="AppConfig.MoveTrans"/>。</param>
	/// <param name="state">这一次拖动的透明账，就地改写。</param>
	internal static void Apply(nint hwnd, int moveTrans, ref DragOpacityState state)
	{
		if (state.Applied)
		{
			return;
		}
		if (hwnd == nint.Zero || !Native.IsWindow(hwnd))
		{
			return;
		}
		long exStyle = Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE);
		bool probeOk = false;
		uint flags = 0;
		byte alpha = 0;
		if ((exStyle & Native.WS_EX_LAYERED) != 0)
		{
			// 探不出来（ULW 类窗口）时 probeOk 保持 false，Decide 会据此判 Apply=false。
			probeOk = Native.GetLayeredWindowAttributes(hwnd, out uint colorKey, out alpha, out flags);
			_ = colorKey;   // 颜色键的值用不上，但签名要求一个 out
		}
		OpacityDecision d = Decide(moveTrans, exStyle, probeOk, flags, alpha);
		if (!d.Apply)
		{
			return;
		}

		// ① 先记账（盘）：崩在这之后也有据可查。
		DragOpacityLedger.Write(hwnd, d.WasLayered, d.AlphaBefore);

		// ② 再记账（内存）：写在改窗口之前 —— 万一 SetLayeredWindowAttributes 出错，
		//    调用方仍然知道"这个窗口被动过"，还能还原（而不是以为没事发生）。
		state.WasLayered = d.WasLayered;
		state.AlphaBefore = d.AlphaBefore;
		state.Applied = true;

		// ③ 最后才真的改窗口。
		if (!d.WasLayered)
		{
			Native.SetWindowLong(hwnd, Native.GWL_EXSTYLE, exStyle | Native.WS_EX_LAYERED);
		}
		Native.SetLayeredWindowAttributes(hwnd, 0u, d.Target, Native.LWA_ALPHA);
	}

	/// <summary>
	/// 还原（上游 <c>SetWindowTrans(NULL)</c> 的正确版本）。**幂等**，随时可调、可重复调。
	///
	/// <para>为什么必须幂等：调用它有四条路（EndDrag / ResetDragState / CancelDrag /
	/// AbortLostMouseUp / Dispose 里的 ResetDragState），其中几条会连着走
	/// （EndDrag 的还原之后 `if (!_alt)` 还会再进一次 ResetDragState）。
	/// 不幂等的版本会在第二遍上把"已经改回 255 的窗口"当成"原始 alpha 是 255 的 layered 窗口"
	/// 再摘一次位 —— 而这时被摘的很可能是别人刚设上的。</para>
	///
	/// <para>失败时**保留** Applied 与盘上账本：下一次 EndDrag/ResetDragState 还能再试一次；
	/// 试不成也没关系 —— 下次启动 `--reset-opacity` 会先按账本救（唯一能在进程被杀之后兜住的路径）。</para>
	/// </summary>
	/// <param name="hwnd">目标窗口。</param>
	/// <param name="state">这一次拖动的透明账，就地改写。</param>
	internal static void Restore(nint hwnd, ref DragOpacityState state)
	{
		if (!state.Applied)
		{
			return;
		}
		byte alphaBefore = state.AlphaBefore;
		// 执行层自己造一份 decision：Apply 恒为 true（我们确实动过），其余字段就是账上的原值。
		OpacityDecision d = new OpacityDecision(true, state.WasLayered, alphaBefore, alphaBefore);
		RestoreAction action = PlanRestore(d);
		if (!RestoreWindow(hwnd, action, alphaBefore))
		{
			// 还原不成：旗子和账本都留着（见上面文档），只记一行。
			// 走 CoreLog 而不是模块里的 Log：这条路径可能在 --reset-opacity 冷启动里跑，
			// 那时 HoldDrag 的 Log 还没 Init（写进去就是静默丢弃）。
			InputPlus.Core.CoreLog.Warn("[拖动半透明] 还原失败 hwnd=0x" + hwnd.ToInt64().ToString("X")
				+ " 动作=" + action + "（账本保留，下次 --reset-opacity 会再救一次）");
			return;
		}
		state.Applied = false;
		state.WasLayered = false;
		state.AlphaBefore = Opaque;
		// 还原成功才删**自己那一行**：删早了等于"没救成也不留线索"；删整份则会把
		// 盘上别的、还没救成的账（那些窗口此刻仍是半透明的）一起销毁 —— 见 DragOpacityLedger.DeleteRow。
		DragOpacityLedger.DeleteRow(hwnd);
	}

	/// <summary>
	/// 还原的 Win32 部分（Apply 的逆操作）。
	///
	/// <para><see cref="RestoreAction.StripLayered"/> 的顺序照 <c>WindowService.RestoreAllOpacity</c>：
	/// **先**把 alpha 拉回 255，**再**摘 WS_EX_LAYERED。反过来的话
	/// <c>SetLayeredWindowAttributes</c> 作用在一个已经不带该位的窗口上会直接失败，
	/// 留下的窗口虽然不透明，但重绘路径跟"从没被改过"的窗口不一样（同一个结论那边也写了）。</para>
	///
	/// <para>窗口已经不存在时返回 true（任务达成）：这一次拖动没什么可还的了，
	/// 盘上那行也该跟着消失 —— 否则会留一个永远处理不掉、看起来像"漏还原"的残留。</para>
	///
	/// <para>internal 而不仅是 private：<see cref="DragOpacityLedger.RestoreAll"/> 按盘上账本
	/// 归位时走的是**同一个**函数。这条链路上最怕的就是"内存那条还原路"和"崩溃救援那条路"
	/// 各写一遍 Win32 顺序 —— 两份迟早会不一样，而 discovery 的时机是用户窗口已经坏了之后。</para>
	/// </summary>
	/// <returns>true = 已经归位（或无需归位）；false = 窗口还在但操作失败，调用方要保留账。</returns>
	internal static bool RestoreWindow(nint hwnd, RestoreAction action, byte alphaBefore)
	{
		if (action == RestoreAction.None)
		{
			return true;
		}
		if (hwnd == nint.Zero || !Native.IsWindow(hwnd))
		{
			return true;
		}
		if (action == RestoreAction.SetAlpha)
		{
			// 人家本来就是分层窗口：只把 alpha 改回原值，WS_EX_LAYERED 一个字都不碰。
			return Native.SetLayeredWindowAttributes(hwnd, 0u, alphaBefore, Native.LWA_ALPHA);
		}
		// StripLayered：先把 alpha 拉满，再摘位（顺序见上面文档）。
		Native.SetLayeredWindowAttributes(hwnd, 0u, Opaque, Native.LWA_ALPHA);
		long exStyle = Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE);
		Native.SetWindowLong(hwnd, Native.GWL_EXSTYLE, exStyle & ~Native.WS_EX_LAYERED);
		return true;
	}
}
