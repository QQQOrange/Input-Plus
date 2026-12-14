#nullable disable
#pragma warning disable CS0649, CS8632, CS0414, CA1416
﻿// HoldDrag · Input/HookEngine.cs

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace InputPlus.Modules.HoldDrag;

internal sealed class HookEngine : IDisposable
{
	public const uint WM_REHOOK_MOUSE = 32776u;

	/// <summary>让钩子线程按需装/卸鼠标钩子（对应 altdrag 的 HookMouse / UnhookMouse）。</summary>
	public const uint WM_MOUSE_WANT = 32777u;

	private readonly IInputSink _sink;

	private readonly Native.HookProc _kbProc;

	private readonly Native.HookProc _msProc;

	private nint _kbHook = IntPtr.Zero;

	private nint _msHook = IntPtr.Zero;

	private Thread _hookThread;

	private uint _hookThreadId;

	private readonly ManualResetEventSlim _hookReady = new ManualResetEventSlim(initialState: false);

	private volatile bool _hookQuit;

	/// <summary>1 = 现在需要鼠标事件（按着触发键 / 正在拖）。由 SetMouseHookWanted 改。</summary>
	private volatile int _mouseWanted;

	private volatile int _seenX;

	private volatile int _seenY;

	private volatile bool _seenValid;

	private long _callbackSinceTicks;

	private long _seenCount;

	public static readonly nint MagicExtraInfo = new IntPtr(1215261796);

	public int LastError { get; private set; }

	public bool KeyboardInstalled => _kbHook != IntPtr.Zero;

	/// <summary>钩子线程本身还活着吗。句柄非零但线程已退出 = 钩子收不到任何事件。</summary>
	public bool HookThreadAlive => _hookThread is { IsAlive: true };

	public bool MouseInstalled => _msHook != IntPtr.Zero;

	/// <summary>鼠标钩子此刻是不是「该装着」（按着触发键 / 正在拖）。看门狗据此判断掉事件是不是正常。</summary>
	public bool MouseWanted => _mouseWanted != 0;

	public int ReinstallCount { get; private set; }

	public double CallbackStalledMs
	{
		get
		{
			long num = Interlocked.Read(ref _callbackSinceTicks);
			if (num == 0L)
			{
				return 0.0;
			}
			double num2 = (double)(Stopwatch.GetTimestamp() - num) * 1000.0 / (double)Stopwatch.Frequency;
			if (!(num2 < 0.0))
			{
				return num2;
			}
			return 0.0;
		}
	}

	public long SeenCount => Interlocked.Read(ref _seenCount);

	public bool TryGetLastSeen(out int x, out int y)
	{
		x = _seenX;
		y = _seenY;
		return _seenValid;
	}

	public HookEngine(IInputSink sink)
	{
		_sink = sink;
		_kbProc = KeyboardCallback;
		_msProc = MouseCallback;
	}

	/// <summary>
	/// 只给自检用：把「装钩子」这一步换成桩（产品路径永不设置，用完必须还原成 null）。
	///
	/// 为什么要开这个口子：要钉住「重建路径一定会让 sink 复位」（看门狗曾经直接 Install()，
	/// 于是触发键状态黏住 —— 见 <c>AltDragSink.RearmCount</c> 的注释），必须真的走一遍
	/// Uninstall → Install → RaiseReinstalled，而 Install() 会装一条**全机生效**的
	/// 低级键盘钩子。为一条接线断言去动全机钩子链不划算：装不上还可能来自安全软件，
	/// 那条断言就会变成环境红（比缺口更糟）。桩只替掉"装"这一句，广播仍然走生产代码
	/// （RaiseReinstalled 在 Reinstall() 里，不在本方法里）。
	/// </summary>
	internal Func<bool>? InstallForTest;

	/// <summary>
	/// 起钩子线程并把键盘钩子装上。
	///
	/// **只有两种场景该调它**：① 首次启动（<c>HoldDragService.Start</c>）；
	/// ② 诊断台（<c>DragE2E</c>，自己造 sink、没有历史状态要复位）。
	/// 「以前的线程死掉了、现在要重建」**必须走 <see cref="Reinstall"/>** —— 它会在成功后
	/// 广播 <see cref="HooksReinstalled"/>，sink 靠那一次把 _alt / _triggerHeld / _triggerDown
	/// 清干净；本方法不广播（首次启动就广播会把用户刚按下的触发状态白清一遍）。
	/// </summary>
	public bool Install()
	{
		/* 自检桩：只回答"装上了没有"，不碰全机钩子链（见 InstallForTest 的注释）。 */
		Func<bool>? installForTest = InstallForTest;
		if (installForTest != null)
		{
			return installForTest();
		}
		// 鼠标钩子按需装（altdrag hooks.c:1914-1934）：这里只认键盘钩子有没有装上。
		/* 句柄非零**不等于**「钩子还活着」：钩子线程因为 GetMessageW 返回 ≤0 退出时，
		 * 句柄还留在字段里。这时直接 return true 会让调用方以为装好了，
		 * 而回调永远不会再来 —— 「按住拖拽按了没反应」，且没有任何重装路径。
		 * 所以这里同时要求线程还活着，并把上一轮的僵尸句柄丢掉。 */
		if (_kbHook != IntPtr.Zero && HookThreadAlive)
		{
			return true;
		}
		if (_kbHook != IntPtr.Zero)
		{
			HookProbe.W("Install(): 上一轮钩子线程已退出，丢弃僵尸句柄 kbHook=0x" + _kbHook.ToString("X"));
			/* 走到这里说明**调用方在复活一条已经死掉的钩子链**，而本条路径不广播
			 * HooksReinstalled —— sink 的 _alt / _triggerHeld 会停在被掐断那一刻
			 * （用户看到"不按触发键也能拖窗口"）。合法调用方只有 DragE2E（自己造 sink，
			 * 没有历史状态），所以这里留一行痕：真有人又写成 Install()，日志里立刻看得见。 */
			Log.Info("按住拖拽：钩子线程曾经退出，Install() 正在重建 —— 生产路径请改用 Reinstall()（需要复位 sink 状态）");
			_kbHook = IntPtr.Zero;
			_msHook = IntPtr.Zero;
		}
		LastError = 0;
		_hookQuit = false;
		_hookReady.Reset();
		_hookThread = new Thread(HookThreadMain);
		_hookThread.IsBackground = true;
		_hookThread.Priority = ThreadPriority.AboveNormal;
		_hookThread.Name = "HoldDrag.HookThread";
		_hookThread.Start();
		if (!_hookReady.Wait(3000))
		{
			Log.Error("钩子线程启动超时");
		}
		if (KeyboardInstalled)
		{
			// 键盘钩子是常驻的（altdrag 同样常驻）；鼠标钩子等 sink 按需要。
			LogHookOwnership();
			return true;
		}
		return false;
	}

	/// <summary>
	/// 主程序的钩子此刻是不是在宿主进程里。**只用于日志口径**（v1.9.5 A2），
	/// 由 AppHost 在构造完 HoldDrag 之后接上（`() => Engine.HookDelegatedToHost`）。
	///
	/// 为什么走 Func 而不是在构造时传一个 bool：钩子归属会**在运行中变**
	/// （宿主崩了 → 本进程接管 → 几秒后恢复宿主再交还），构造那一刻的值没有意义。
	/// 拿不到（自检里的裸 HookEngine、或者还没接上）按 null 处理，日志按"两套"记。
	/// </summary>
	internal static Func<bool> MainHookInHostProcess;

	/// <summary>
	/// 装好钩子之后记一条"这一刻全机装了几套低级钩子"。
	///
	/// 以前这件事完全不可见：拖拽这套自带 WH_KEYBOARD_LL(13) + WH_MOUSE_LL(14)，
	/// 而主程序的钩子（原生 iphook，或 Core/Input/KeyboardHook.cs 的回退路径）也在装。
	/// 低级钩子是**链式**的：同一个按键/鼠标事件要依次过每一个回调，全部返回后才交付
	/// 目标窗口。排"打字发飘""拖动卡一下"时，第一个要排除的就是这个。
	///
	/// 拿不到主钩子归属时按"两套"记：宁可把现场记成更可疑的那一种，
	/// 也不要凭猜写一条"一套"，把真的双钩子现场盖掉。
	/// </summary>
	private static void LogHookOwnership()
	{
		bool inHost = false;
		try { inHost = MainHookInHostProcess != null && MainHookInHostProcess(); }
		catch { inHost = false; }
		Log.Info(inHost
			? "按住拖拽钩子已安装：全机 1 套（主钩子在宿主进程里）"
			: "按住拖拽钩子已安装：全机 2 套（本进程主钩子 + 拖拽钩子，同一事件过两次回调）");
	}

	/// <summary>
	/// 按需装卸鼠标钩子。sink 在「按下触发键（含长按计时）」时 call(true)，
	/// 在松手 / 拖完 / Esc / 钩子重装后 call(false) —— 和 altdrag 的 HookMouse()/UnhookMouse() 同一套时序。
	///
	/// 为什么要按需而不是常驻：低级鼠标钩子排在整条钩子链里，常驻就等于每次鼠标移动、
	/// 每次点击都要先进我们的回调（还要先走一次坐标换算），任何一次卡顿都会让整机鼠标发涩；
	/// 而且和别的鼠标钩子工具抢链头，谁最后装谁先拿到，容易互相打架。
	/// </summary>
	public void SetMouseHookWanted(bool wanted)
	{
		Interlocked.Exchange(ref _mouseWanted, wanted ? 1 : 0);
		if (_hookQuit)
		{
			return;
		}
		uint hookThreadId = _hookThreadId;
		if (hookThreadId != 0 && Native.GetCurrentThreadId() == hookThreadId)
		{
			/* v1.6.4：**不在钩子回调里当场装**，一律走消息，回到消息循环再装。
			 *
			 * 实测（18:14–18:16 三轮）：在 WH_KEYBOARD_LL 回调里直接 SetWindowsHookEx(WH_MOUSE_LL)，
			 * 句柄非零、也不报错，但那条钩子**一个事件都收不到**（滚轮、左右键全无），
			 * 表现就是「按了触发键，点鼠标没反应」；同一份代码在 --drag-e2e 里却正常。
			 * 而在消息循环里装（PostThreadMessage → ApplyMouseWanted）就能收到事件。
			 *
			 * 之前之所以改成当场装，是因为 PostThreadMessage 实测要等 700~900ms 才被取出 ——
			 * 那个延迟的真正原因是键盘回调里 DeviceAllows 同步解析设备卡了 928ms（v1.6.4 已改为
			 * 线程池异步解析）。现在回调里只花几十微秒，消息循环马上就能轮到。 */
			HookProbe.W("SetMouseHookWanted(" + wanted + ") 在钩子线程上，改走消息（回调里不装钩子）");
		}
		if (hookThreadId != 0)
		{
			// v1.6.4：投递失败要留痕。这条消息就是「去装/去卸鼠标钩子」的唯一命令，
			// 丢了不会有人再发一次（看门狗 3 秒后才会补），日志里必须看得出来。
			if (!Native.PostThreadMessageW(hookThreadId, WM_MOUSE_WANT, new IntPtr(wanted ? 1 : 0), IntPtr.Zero))
			{
				HookProbe.W("SetMouseHookWanted(" + wanted + ") 投递 WM_MOUSE_WANT 失败，err=" + Marshal.GetLastWin32Error());
			}
			return;
		}
		// 钩子线程还没起来：Install() 会按 _mouseWanted 决定启动时要不要装。
	}

	private void HookThreadMain()
	{
		/* 自己这条线程的 id。收尾时要用它判断「字段里那份状态现在还是不是我的」——
		 * 看门狗重装会起一条**新**钩子线程并立刻接管 _hookThreadId/_kbHook/_msHook，
		 * 而旧线程这时往往还卡在 GetMessageW 里（见下面收尾段的注释）。 */
		uint myTid = 0;
		try
		{
			myTid = Native.GetCurrentThreadId();
			_hookThreadId = myTid;
			Native.PeekMessageW(out var _, IntPtr.Zero, 0u, 0u, 0u);
			nint moduleHandleW = Native.GetModuleHandleW(null);
			if (_kbHook == IntPtr.Zero)
			{
				_kbHook = Native.SetWindowsHookExW(13, _kbProc, moduleHandleW, 0u);
				if (_kbHook == IntPtr.Zero)
				{
					LastError = Marshal.GetLastWin32Error();
					Log.Error("键盘钩子安装失败，Win32 错误码 " + LastError);
				}
			}
			// 鼠标钩子按需装（altdrag hooks.c:956 也只在按下热键那一刻才 HookMouse）：
			// 启动时只在「已经有人要求」的情况下装，否则等 WM_MOUSE_WANT。
			if (_msHook == IntPtr.Zero && _mouseWanted != 0)
			{
				InstallMouseOnThisThread("启动");
			}
			_hookReady.Set();
			HookProbe.W("钩子线程就绪 tid=" + _hookThreadId + " kbHook=0x" + _kbHook.ToString("X") + " msHook=0x" + _msHook.ToString("X") + " lastError=" + LastError);
			Native.MSG lpMsg2;
			while (!_hookQuit)
			{
				int num = Native.GetMessageW(out lpMsg2, IntPtr.Zero, 0u, 0u);
				if (num <= 0)
				{
					// 句柄还在、线程却已经退出了 —— 这时 Install() 仍然报"装上了"，但回调永远不来。
					HookProbe.W("钩子线程退出：GetMessageW 返回 " + num + " 错误码 " + Marshal.GetLastWin32Error() + " kbHook=0x" + _kbHook.ToString("X") + " msHook=0x" + _msHook.ToString("X"));
					break;
				}
				if (lpMsg2.message == 32776)
				{
					ReinstallMouseOnThisThread();
				}
				else if (lpMsg2.message == WM_MOUSE_WANT)
				{
					ApplyMouseWanted();
				}
			}
			HookProbe.W("钩子线程结束（_hookQuit=" + _hookQuit + " myTid=" + myTid + " curTid=" + _hookThreadId + "）");
			/* 收尾：只清「仍然属于自己」的那一份状态。
			 *
			 * 2026-12-03 定位（看门狗救过一次之后钩子全死、只能再等下一轮）：
			 * Reinstall() 的顺序是 Uninstall()（发 WM_QUIT）→ Install()（起新线程，
			 * 把 _hookQuit 置回 false、装上新的 _kbHook）。旧线程这时才从 GetMessageW
			 * 返回，走到这段收尾就会
			 *   ① 把 _hookQuit 写成 true —— 新线程 `while (!_hookQuit)` 当场为假，
			 *      收到第一条消息就退出（连事件都没来得及收）；
			 *   ② 把 _hookThreadId / _kbHook / _msHook 清零 —— 那是**新线程**的句柄与 id。
			 * Install() 返回时 KeyboardInstalled 已经是 false，看门狗判定"仍然失败"，
			 * 用户看到的就是「按住拖拽用着用着彻底没反应，只有重启才好」。
			 *
			 * 判据用线程 id：字段里的 id 一旦不是自己，说明接替者已经上线，一个字节都别碰。
			 * 线程 id 在旧线程还活着时不会被系统复用，所以这个比较是可靠的。 */
			if (_hookThreadId == myTid)
			{
				_hookQuit = true;
				_hookThreadId = 0;
				_kbHook = IntPtr.Zero;
				_msHook = IntPtr.Zero;
				Log.Error("按住拖拽：钩子线程已退出（GetMessageW 返回 ≤0），钩子全部失效，等待看门狗重建");
			}
			else if (_hookThreadId != 0)
			{
				/* 接替线程已上线：旗子和句柄都归它管。留一行痕迹，
				 * 下次从 holddrag.log 里能分清"这次退出是重装导致的"和"钩子真掉了"。 */
				HookProbe.W("钩子线程退出时已有接替线程（curTid=" + _hookThreadId + "），保留新线程的句柄与旗子");
				Log.Info("按住拖拽：旧钩子线程退出（已有接替线程 " + _hookThreadId + "），保留新线程状态");
			}
			else
			{
				/* 正常的卸载/退出：Uninstall() 已经把句柄与 id 清干净，没有接替者，
				 * 也没有需要保护的状态。这里只留一行痕迹，不重复报"钩子全部失效"。 */
				HookProbe.W("钩子线程退出（已被 Uninstall 清理，无接替线程）");
			}
		}
		catch (Exception ex)
		{
			Log.Error(ex);
			_hookReady.Set();
		}
	}

	/// <summary>在钩子线程上装鼠标钩子（调用方必须就是这条线程：低级钩子只能装在有消息循环、且会一直泵消息的线程上）。</summary>
	private bool InstallMouseOnThisThread(string why)
	{
		try
		{
			_msHook = Native.SetWindowsHookExW(14, _msProc, Native.GetModuleHandleW(null), 0u);
			if (_msHook == IntPtr.Zero)
			{
				LastError = Marshal.GetLastWin32Error();
				Log.Error("鼠标钩子安装失败（" + why + "），Win32 错误码 " + LastError);
				HookProbe.W("鼠标钩子安装失败（" + why + "）错误码 " + LastError);
				return false;
			}
			if (Native.GetCursorPos(out var lpPoint))
			{
				_seenX = lpPoint.X;
				_seenY = lpPoint.Y;
				_seenValid = true;
			}
			HookProbe.W("鼠标钩子已装（" + why + "）");
			return true;
		}
		catch (Exception ex)
		{
			Log.Error(ex);
			return false;
		}
	}

	/// <summary>钩子线程上响应 WM_MOUSE_WANT：该装就装、该卸就卸。</summary>
	private void ApplyMouseWanted()
	{
		if (_hookQuit)
		{
			return;
		}
		bool want = _mouseWanted != 0;
		HookProbe.W("ApplyMouseWanted want=" + want + " installed=" + (_msHook != IntPtr.Zero));
		if (want)
		{
			if (_msHook == IntPtr.Zero)
			{
				InstallMouseOnThisThread("按需");
			}
			return;
		}
		if (_msHook != IntPtr.Zero)
		{
			/* 句柄一律清 0，和 Uninstall() 同一套语义（那边从来不看返回值）。
			 *
			 * 以前是 `if (_msHook != IntPtr.Zero && UnhookWindowsHookEx(_msHook))` ——
			 * 卸载失败就把非零句柄留在字段里，于是 MouseInstalled 恒为 true：
			 *   · 钩子其实已经被系统摘掉（回调超时被静默摘钩是最常见的一种）时，
			 *     看门狗 `if (!_hooks.MouseInstalled)` 那条"该装没装"的补装分支被整个绕过，
			 *     只剩 3 次 strike + 5 秒冷却那条慢路；
			 *   · 钩子还活着时，"按需装卸"的前提被破坏 —— 松手之后每次鼠标移动、每次点击
			 *     仍先进我们的回调，就是 SetMouseHookWanted 上面那段注释说的"整机鼠标发涩"。
			 * 而失败那一刻**没有任何日志**（探针只在成功分支里），排查时现场是空的。
			 *
			 * 清掉之后"钩子其实还在"这种情况不用管：真要再装，InstallMouseOnThisThread
			 * 会先看 _msHook == 0 再 SetWindowsHookEx，比留一个假句柄安全。
			 * 失败必须留痕，否则下次还是查不到。 */
			if (!Native.UnhookWindowsHookEx(_msHook))
			{
				Log.Error("按住拖拽：鼠标钩子卸载失败（Win32 错误码 " + Marshal.GetLastWin32Error() + "），句柄已按失效处理并清零");
			}
			_msHook = IntPtr.Zero;
			HookProbe.W("鼠标钩子已卸（松手/拖完）");
		}
	}

	private void ReinstallMouseOnThisThread()
	{
		if (_hookQuit)
		{
			return;
		}
		try
		{
			if (_msHook != IntPtr.Zero)
			{
				Native.UnhookWindowsHookEx(_msHook);
				_msHook = IntPtr.Zero;
			}
			nint moduleHandleW = Native.GetModuleHandleW(null);
			_msHook = Native.SetWindowsHookExW(14, _msProc, moduleHandleW, 0u);
			if (_msHook == IntPtr.Zero)
			{
				LastError = Marshal.GetLastWin32Error();
				Log.Error("抢占链头：鼠标钩子重装失败，Win32 错误码 " + LastError);
				return;
			}
			if (Native.GetCursorPos(out var lpPoint))
			{
				_seenX = lpPoint.X;
				_seenY = lpPoint.Y;
				_seenValid = true;
			}
			ReinstallCount++;
			Log.Info("鼠标钩子已就地重装并顶到钩子链头部（激活时抢占，第三方手势工具不再先拿到鼠标键）");
			// 这里刻意【不】触发 HooksReinstalled：这是激活瞬间「抢占链头」的计划内重装，
			// 一瞬间完成、不丢事件。若当成钩子出事，Coordinator 会在刚激活的同一刻把触发状态复位，
			// 用户看到的就是「按了触发键，外框闪一下就没了、鼠标完全拖不动」。
			// 只有 Reinstall()（看门狗救援，真的会丢事件）才广播。
		}
		catch (Exception ex)
		{
			Log.Error(ex);
		}
	}

	public bool ReinstallMouseForChainPriority()
	{
		uint hookThreadId = _hookThreadId;
		if (hookThreadId != 0 && _msHook != IntPtr.Zero)
		{
			return Native.PostThreadMessageW(hookThreadId, WM_REHOOK_MOUSE, IntPtr.Zero, IntPtr.Zero);
		}
		if (hookThreadId != 0 && _mouseWanted != 0)
		{
			// 按需模式下钩子没装着，重装整条链没有意义，直接让它装就行。
			return Native.PostThreadMessageW(hookThreadId, WM_MOUSE_WANT, new IntPtr(1), IntPtr.Zero);
		}
		return Reinstall();
	}

	public bool Reinstall()
	{
		Log.Info("看门狗判定键鼠钩子已失效，正在重新安装");
		Uninstall();
		_seenValid = false;
		bool flag = Install();
		ReinstallCount++;
		Log.Info("钩子重装" + (flag ? "成功" : ("仍然失败，错误码 " + LastError)));
		if (flag)
		{
			RaiseReinstalled();
		}
		return flag;
	}

	/// <summary>
	/// 钩子重装完成后触发。重装期间的按键/鼠标事件全部丢失，
	/// 依赖"按下与抬起成对到达"的状态（触发键按住态、拖动会话）必须借此复位。
	/// </summary>
	internal event Action HooksReinstalled;

	private void RaiseReinstalled()
	{
		try
		{
			HooksReinstalled?.Invoke();
		}
		catch (Exception ex)
		{
			Log.Error(ex);
		}
	}

	private void EnterCallback()
	{
		Interlocked.Exchange(ref _callbackSinceTicks, Stopwatch.GetTimestamp());
	}

	private void LeaveCallback()
	{
		Interlocked.Exchange(ref _callbackSinceTicks, 0L);
	}

	private void MarkSeen(Native.MSLLHOOKSTRUCT ms)
	{
		_seenX = ms.pt.X;
		_seenY = ms.pt.Y;
		_seenValid = true;
		Interlocked.Increment(ref _seenCount);
	}

	public void Uninstall()
	{
		// 先立"正在退出"的旗子，队列里已经排着的 WM_REHOOK_MOUSE 才会被丢掉。
		// 不立的话，那个消息会被即将结束的钩子线程处理，把鼠标钩子重新装在一条马上要消失的线程上：
		// 句柄非零、钩子实际已死，下一次 Install() 看到 _msHook != 0 就跳过安装，于是拖动彻底失灵。
		_hookQuit = true;
		if (_kbHook != IntPtr.Zero)
		{
			Native.UnhookWindowsHookEx(_kbHook);
			_kbHook = IntPtr.Zero;
		}
		if (_msHook != IntPtr.Zero)
		{
			Native.UnhookWindowsHookEx(_msHook);
			_msHook = IntPtr.Zero;
		}
		if (_hookThreadId != 0)
		{
			Native.PostThreadMessageW(_hookThreadId, 18u, IntPtr.Zero, IntPtr.Zero);
			_hookThreadId = 0u;
		}
	}

	public void Dispose()
	{
		Uninstall();
	}

	private nint KeyboardCallback(int nCode, nint wParam, nint lParam)
	{
		EnterCallback();
		try
		{
			if (nCode >= 0 && _sink != null)
			{
				Native.KBDLLHOOKSTRUCT kb = Marshal.PtrToStructure<Native.KBDLLHOOKSTRUCT>(lParam);
				/* 探针默认关（HOLDRAG_PROBE!=1），但**实参字符串在调用前就拼好了** ——
				 * HookProbe.W 内部才判 _enabled，那时候 8 次 int→string 和 2 次 ToString("X")
				 * 已经白花了。这里是低级钩子回调，系统只给 300ms 预算（超时就把钩子静默摘掉），
				 * 不该为关着的探针付任何代价。
				 * 加一个短路：探针开着时输出**逐字节相同**，关着时一次分配都不做。 */
				if (HookProbe.Enabled)
				{
					HookProbe.W("KB-in nCode=" + nCode + " msg=" + ((IntPtr)wParam).ToInt64() + " vk=" + kb.vkCode + " scan=" + kb.scanCode + " flags=0x" + kb.flags.ToString("X") + " extra=0x" + kb.dwExtraInfo.ToInt64().ToString("X"));
				}
				if (kb.dwExtraInfo != MagicExtraInfo)
				{
					int num = (int)((IntPtr)wParam).ToInt64();
					bool flag = num == 256 || num == 260;
					bool flag2 = num == 257 || num == 261;
					if ((flag | flag2) && _sink.OnKeyboard(flag, ref kb))
					{
						return new IntPtr(1);
					}
				}
			}
		}
		catch (Exception ex)
		{
			Log.Error(ex);
		}
		finally
		{
			LeaveCallback();
		}
		return Native.CallNextHookEx(_kbHook, nCode, wParam, lParam);
	}

	private nint MouseCallback(int nCode, nint wParam, nint lParam)
	{
		EnterCallback();
		try
		{
			/* 无条件探针（连 nCode<0 也记）：用来区分"回调根本没进"和"进了但被过滤掉"。
			 * 排查"钩子装上了却收不到鼠标"时这是第一现场证据。
			 * 探针关着时**连实参都不拼**（理由见 KeyboardCallback 里的同款短路）。 */
			if (((IntPtr)wParam).ToInt64() != 512 && HookProbe.Enabled)
			{
				HookProbe.W("MS-cb nCode=" + nCode + " msg=" + ((IntPtr)wParam).ToInt64() + " sink=" + (_sink != null));
			}
			if (nCode >= 0 && _sink != null)
			{
				Native.MSLLHOOKSTRUCT ms = Marshal.PtrToStructure<Native.MSLLHOOKSTRUCT>(lParam);
				ms.pt = CoordSpace.ToProcess(ms.pt);
				MarkSeen(ms);
				int num = (int)((IntPtr)wParam).ToInt64();
				if (num != 512 && HookProbe.Enabled)
				{
					HookProbe.W("MS-in msg=" + num + " pt=" + ms.pt.X + "," + ms.pt.Y + " flags=0x" + ms.flags.ToString("X") + " extra=0x" + ms.dwExtraInfo.ToInt64().ToString("X"));
				}
				if (Log.Verbose && (num == 513 || num == 514 || num == 516 || num == 517 || num == 519 || num == 520))
				{
					Log.Trace("[探针] 钩子收到按键 msg=" + num + " flags=0x" + ms.flags.ToString("X") + " extra=" + ((IntPtr)ms.dwExtraInfo).ToInt64().ToString("X"));
				}
				if (ms.dwExtraInfo != MagicExtraInfo && _sink.OnMouse(num, ref ms))
				{
					return new IntPtr(1);
				}
			}
		}
		catch (Exception ex)
		{
			Log.Error(ex);
		}
		finally
		{
			LeaveCallback();
		}
		return Native.CallNextHookEx(_msHook, nCode, wParam, lParam);
	}
}
