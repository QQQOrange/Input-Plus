#nullable disable
#pragma warning disable CS0649, CS8632, CS0414, CA1416
﻿// HoldDrag · Platform/Native.cs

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

internal static class Native
{
	internal struct POINT
	{
		public int X;

		public int Y;

		public POINT(int x, int y)
		{
			X = x;
			Y = y;
		}

		public override string ToString()
		{
			return X + "," + Y;
		}
	}

	internal struct RECT
	{
		public int Left;

		public int Top;

		public int Right;

		public int Bottom;

		public RECT(int l, int t, int r, int b)
		{
			Left = l;
			Top = t;
			Right = r;
			Bottom = b;
		}

		public int Width => Right - Left;

		public int Height => Bottom - Top;

		public bool IsEmpty
		{
			get
			{
				if (Width > 0)
				{
					return Height <= 0;
				}
				return true;
			}
		}

		public override string ToString()
		{
			return Left + "," + Top + " " + Width + "x" + Height;
		}
	}

	internal struct KBDLLHOOKSTRUCT
	{
		public uint vkCode;

		public uint scanCode;

		public uint flags;

		public uint time;

		public nint dwExtraInfo;
	}

	internal struct MSLLHOOKSTRUCT
	{
		public POINT pt;

		public uint mouseData;

		public uint flags;

		public uint time;

		public nint dwExtraInfo;
	}

	internal struct MONITORINFO
	{
		public int cbSize;

		public RECT rcMonitor;

		public RECT rcWork;

		public uint dwFlags;
	}

	internal struct WINDOWPLACEMENT
	{
		public int length;

		public int flags;

		public int showCmd;

		public POINT ptMinPosition;

		public POINT ptMaxPosition;

		public RECT rcNormalPosition;
	}

	/// <summary>WM_GETMINMAXINFO 的载荷：目标窗口自己声明的最小/最大跟踪尺寸（AltDrag 也读这个）。</summary>
	internal struct MINMAXINFO
	{
		public POINT ptReserved;

		public POINT ptMaxSize;

		public POINT ptMaxPosition;

		public POINT ptMinTrackSize;

		public POINT ptMaxTrackSize;
	}

	internal struct MSG
	{
		public nint hwnd;

		public uint message;

		public nint wParam;

		public nint lParam;

		public uint time;

		public int ptX;

		public int ptY;
	}

	internal struct INPUT
	{
		public uint type;

		public INPUTUNION u;
	}

	[StructLayout(LayoutKind.Explicit)]
	internal struct INPUTUNION
	{
		[FieldOffset(0)]
		public MOUSEINPUT mi;

		[FieldOffset(0)]
		public KEYBDINPUT ki;

		[FieldOffset(0)]
		public HARDWAREINPUT hi;
	}

	internal struct MOUSEINPUT
	{
		public int dx;

		public int dy;

		public uint mouseData;

		public uint dwFlags;

		public uint time;

		public nint dwExtraInfo;
	}

	internal struct KEYBDINPUT
	{
		public ushort wVk;

		public ushort wScan;

		public uint dwFlags;

		public uint time;

		public nint dwExtraInfo;
	}

	internal struct HARDWAREINPUT
	{
		public uint uMsg;

		public ushort wParamL;

		public ushort wParamH;
	}

	internal delegate nint HookProc(int nCode, nint wParam, nint lParam);

	internal delegate bool EnumWindowsProc(nint hWnd, nint lParam);

	internal struct SIZE
	{
		public int cx;

		public int cy;

		public SIZE(int w, int h)
		{
			cx = w;
			cy = h;
		}
	}

	internal struct ColorAccent
	{
		public int R;

		public int G;

		public int B;

		public ColorAccent(int r, int g, int b)
		{
			R = r;
			G = g;
			B = b;
		}
	}

	internal struct BLENDFUNCTION
	{
		public byte BlendOp;

		public byte BlendFlags;

		public byte SourceConstantAlpha;

		public byte AlphaFormat;
	}

	[StructLayout(LayoutKind.Sequential)]
	internal struct SECURITY_ATTRIBUTES
	{
		public int nLength;

		public nint lpSecurityDescriptor;

		[MarshalAs(UnmanagedType.Bool)]
		public bool bInheritHandle;
	}

	[StructLayout(LayoutKind.Sequential)]
	internal struct GUITHREADINFO
	{
		public int cbSize;

		public int flags;

		public nint hwndActive;

		public nint hwndFocus;

		public nint hwndCapture;

		public nint hwndMenuOwner;

		public nint hwndMoveSize;

		public nint hwndCaret;

		public RECT rcCaret;
	}

	internal delegate nint WndProc(nint hWnd, uint msg, nint wParam, nint lParam);

	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
	internal struct WNDCLASSEX
	{
		public uint cbSize;

		public uint style;

		public WndProc lpfnWndProc;

		public int cbClsExtra;

		public int cbWndExtra;

		public nint hInstance;

		public nint hIcon;

		public nint hCursor;

		public nint hbrBackground;

		[MarshalAs(UnmanagedType.LPWStr)]
		public string lpszMenuName;

		[MarshalAs(UnmanagedType.LPWStr)]
		public string lpszClassName;

		public nint hIconSm;
	}

	public const int WH_KEYBOARD_LL = 13;

	public const int WH_MOUSE_LL = 14;

	public const int WM_KEYDOWN = 256;

	public const int WM_KEYUP = 257;

	public const int WM_SYSKEYDOWN = 260;

	public const int WM_SYSKEYUP = 261;

	public const int WM_MOUSEMOVE = 512;

	public const int WM_WINDOWPOSCHANGING = 70;

	public const int WM_WINDOWPOSCHANGED = 71;

	public const int WM_LBUTTONDOWN = 513;

	public const int WM_CANCELMODE = 31;

	public const int WM_LBUTTONUP = 514;

	public const int WM_RBUTTONDOWN = 516;

	public const int WM_RBUTTONUP = 517;

	public const int WM_MBUTTONDOWN = 519;

	public const int WM_MBUTTONUP = 520;

	public const int WM_MOUSEWHEEL = 522;

	public const int WM_XBUTTONDOWN = 523;

	public const int WM_XBUTTONUP = 524;

	public const int WM_MOUSEHWHEEL = 526;

	public const int MK_LBUTTON = 1;

	public const int MK_RBUTTON = 2;

	public const int MK_MBUTTON = 16;

	public const int WM_SYSCOMMAND = 274;

	public const int WM_CLOSE = 16;

	public const int SC_CLOSE = 61536;

	public const int SC_MAXIMIZE = 61488;

	public const int SC_MINIMIZE = 61472;

	public const int SC_RESTORE = 61728;

	public const uint LLKHF_EXTENDED = 1u;

	public const uint LLKHF_INJECTED = 16u;

	public const uint LLKHF_LOWER_IL_INJECTED = 2u;

	public const uint LLMHF_INJECTED = 1u;

	public const uint LLMHF_LOWER_IL_INJECTED = 2u;

	public const uint SWP_NOSIZE = 1u;

	public const uint SWP_NOMOVE = 2u;

	public const uint SWP_NOZORDER = 4u;

	public const uint SWP_NOACTIVATE = 16u;

	public const uint SWP_SHOWWINDOW = 64u;

	public const uint SWP_NOOWNERZORDER = 512u;

	public const uint SWP_NOSENDCHANGING = 1024u;

	public const uint SWP_NOCOPYBITS = 256u;

	public const uint SWP_ASYNCWINDOWPOS = 16384u;

	public const uint RESIZEFLAGS = 532u;

	public const uint MOVETHICKBORDERS = 533u;

	public const uint MOVEASYNC = 16917u;

	public const int WM_ENTERSIZEMOVE = 561;

	public const int WM_EXITSIZEMOVE = 562;

	/// <summary>AltDrag 起拖时用它问目标窗口要真实的最小/最大跟踪尺寸（hooks.c:1619）。</summary>
	public const int WM_GETMINMAXINFO = 36;

	public const int SM_CXMAXIMIZED = 36;

	public const int SM_CYMAXIMIZED = 37;

	public const int SM_CXMAXTRACK = 78;

	public const int SM_CYMAXTRACK = 79;

	public const int VK_SHIFT = 16;

	public const int VK_CONTROL = 17;

	// 低级键盘钩子送来的是左右分开的具体键码（altdrag hooks.c:589/951/958/984/1053/1088 用的正是这四个），
	// 只认 VK_SHIFT/VK_CONTROL 会让「Shift 拉满吸附档」「Ctrl 夹屏」两条分支永远进不去。
	public const int VK_LSHIFT = 160;

	public const int VK_RSHIFT = 161;

	public const int VK_LCONTROL = 162;

	public const int VK_RCONTROL = 163;

	public const int VK_MENU = 18;

	public const int VK_SPACE = 32;

	/// <summary>AltDrag 的 ESC：直接放弃这次拖动（hooks.c:976-980）。</summary>
	public const int VK_ESCAPE = 27;

	public const int WM_SIZING = 532;

	/// <summary>WM_SIZING 的 wParam：AltSnap hooks.c:1435-1445 的 map[3][3] 用的就是这八个值。</summary>
	public const int WMSZ_LEFT = 1;

	public const int WMSZ_RIGHT = 2;

	public const int WMSZ_TOP = 3;

	public const int WMSZ_TOPLEFT = 4;

	public const int WMSZ_TOPRIGHT = 5;

	public const int WMSZ_BOTTOM = 6;

	public const int WMSZ_BOTTOMLEFT = 7;

	public const int WMSZ_BOTTOMRIGHT = 8;

	public const int WM_SYNCPAINT = 136;

	public const uint SMTO_NORMAL = 0u;

	public const uint SMTO_ABORTIFHUNG = 2u;

	public const uint EVENT_SYSTEM_MOVESIZESTART = 10u;

	public const uint EVENT_SYSTEM_MOVESIZEEND = 11u;

	public const uint PM_NOREMOVE = 0u;

	public const uint PM_REMOVE = 1u;

	public const int WM_QUIT = 18;

	public static readonly nint HWND_TOP = IntPtr.Zero;

	public static readonly nint HWND_BOTTOM = new IntPtr(1);

	public static readonly nint HWND_TOPMOST = new IntPtr(-1);

	public static readonly nint HWND_NOTOPMOST = new IntPtr(-2);

	public const int SW_HIDE = 0;

	public const int SW_SHOWNORMAL = 1;

	public const int SW_SHOWMINIMIZED = 2;

	public const int SW_MAXIMIZE = 3;

	public const int SW_SHOWNOACTIVATE = 4;

	public const int SW_MINIMIZE = 6;

	public const int SW_RESTORE = 9;

	public const int GWL_STYLE = -16;

	public const int GWL_EXSTYLE = -20;

	/// <summary>GetWindow 的 uCmd：取 owner 窗口（对话框/弹窗有 owner，主窗口没有）。</summary>
	public const uint GW_OWNER = 4u;

	public const long WS_VISIBLE = 268435456L;

	public const long WS_CAPTION = 12582912L;

	public const long WS_THICKFRAME = 262144L;

	public const long WS_MINIMIZE = 536870912L;

	public const long WS_MAXIMIZE = 16777216L;

	public const long WS_SYSMENU = 524288L;

	public const long WS_EX_LAYERED = 524288L;

	public const long WS_EX_TRANSPARENT = 32L;

	public const long WS_EX_TOOLWINDOW = 128L;

	public const long WS_EX_NOACTIVATE = 134217728L;

	public const long WS_EX_TOPMOST = 8L;

	public const uint GA_PARENT = 1u;

	public const uint GA_ROOT = 2u;

	public const uint GA_ROOTOWNER = 3u;

	public const uint MONITOR_DEFAULTTONULL = 0u;

	public const uint MONITOR_DEFAULTTOPRIMARY = 1u;

	public const uint MONITOR_DEFAULTTONEAREST = 2u;

	public const uint LWA_COLORKEY = 1u;

	public const uint LWA_ALPHA = 2u;

	public const uint INPUT_MOUSE = 0u;

	public const uint INPUT_KEYBOARD = 1u;

	public const uint MOUSEEVENTF_MOVE = 1u;

	public const uint MOUSEEVENTF_LEFTDOWN = 2u;

	public const uint MOUSEEVENTF_LEFTUP = 4u;

	public const uint MOUSEEVENTF_RIGHTDOWN = 8u;

	public const uint MOUSEEVENTF_RIGHTUP = 16u;

	public const uint MOUSEEVENTF_MIDDLEDOWN = 32u;

	public const uint MOUSEEVENTF_MIDDLEUP = 64u;

	public const uint MOUSEEVENTF_ABSOLUTE = 32768u;

	public const uint MOUSEEVENTF_VIRTUALDESK = 16384u;

	public const uint INJECT_LEFTDOWN = 2u;

	public const uint INJECT_LEFTUP = 4u;

	public const uint INJECT_RIGHTDOWN = 8u;

	public const uint INJECT_RIGHTUP = 16u;

	public const uint KEYEVENTF_EXTENDEDKEY = 1u;

	public const uint KEYEVENTF_KEYUP = 2u;

	public const uint KEYEVENTF_SCANCODE = 8u;

	public const ushort XBUTTON1 = 1;

	public const ushort XBUTTON2 = 2;

	public const int SM_CXMINTRACK = 34;

	public const int SM_CYMINTRACK = 35;

	public const int SM_CXSCREEN = 0;

	public const int SM_CYSCREEN = 1;

	internal const int WM_SETREDRAW = 11;

	internal const uint PROCESS_QUERY_LIMITED_INFORMATION = 4096u;

	internal const int DPI_AWARENESS_INVALID = -1;

	internal const int DPI_AWARENESS_UNAWARE = 0;

	internal const int DPI_AWARENESS_SYSTEM_AWARE = 1;

	internal const int DPI_AWARENESS_PER_MONITOR_AWARE = 2;

	internal static readonly nint DPI_AWARENESS_CONTEXT_UNAWARE = new IntPtr(-1);

	internal static readonly nint DPI_AWARENESS_CONTEXT_SYSTEM_AWARE = new IntPtr(-2);

	internal static readonly nint DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE = new IntPtr(-3);

	internal static readonly nint DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new IntPtr(-4);

	internal const int DESKTOPHORZRES = 118;

	internal const int DESKTOPVERTRES = 117;

	internal const uint GW_HWNDNEXT = 2u;

	internal const uint GW_HWNDPREV = 3u;

	internal const uint CWP_SKIPINVISIBLE = 1u;

	internal const uint CWP_SKIPDISABLED = 2u;

	internal const uint CWP_SKIPTRANSPARENT = 4u;

	internal const int VK_LBUTTON = 1;

	internal const int VK_RBUTTON = 2;

	internal const int VK_MBUTTON = 4;

	internal const uint WM_NCHITTEST = 132u;

	internal const uint WM_ERASEBKGND = 20u;

	internal const uint WM_PAINT = 15u;

	internal const uint WM_DESTROY = 2u;

	internal const uint WM_MOUSEACTIVATE = 33u;

	internal const uint WM_APP = 32768u;

	internal const uint WM_DISPLAYCHANGE = 126u;

	internal const int HTTRANSPARENT = -1;

	internal const int MA_NOACTIVATE = 3;

	internal const uint WS_POPUP = 2147483648u;

	internal const uint WS_CLIPSIBLINGS = 67108864u;

	internal const uint ULW_ALPHA = 2u;

	internal const byte AC_SRC_OVER = 0;

	internal const byte AC_SRC_ALPHA = 1;

	internal const int RGN_AND = 1;

	internal const int RGN_OR = 2;

	internal const int RGN_DIFF = 4;

	internal const int VREFRESH = 116;

	internal const uint GR_GDIOBJECTS = 0u;

	internal const uint GR_USEROBJECTS = 1u;

	internal const int COLOR_HIGHLIGHT = 13;

	internal const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;

	internal const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;

	internal const int DWMWCP_ROUND = 2;

	[DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	internal static extern nint SetWindowsHookExW(int idHook, HookProc lpfn, nint hMod, uint dwThreadId);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern bool UnhookWindowsHookEx(nint hhk);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	internal static extern nint GetModuleHandleW(string lpModuleName);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern bool GetCursorPos(out POINT lpPoint);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern bool SetCursorPos(int x, int y);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern nint WindowFromPoint(POINT Point);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern nint GetAncestor(nint hwnd, uint gaFlags);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

	// 拖动写窗口用的就是它（hooks.c:843/927/1676/1710/1778/1823 全是 MoveWindow(..., TRUE)）
	[DllImport("user32.dll", SetLastError = true)]
	internal static extern bool MoveWindow(nint hWnd, int x, int y, int nWidth, int nHeight, bool bRepaint);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern bool GetWindowPlacement(nint hWnd, ref WINDOWPLACEMENT lpwndpl);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern bool SetWindowPlacement(nint hWnd, [In] ref WINDOWPLACEMENT lpwndpl);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern bool IsWindow(nint hWnd);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern bool IsWindowVisible(nint hWnd);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern bool IsZoomed(nint hWnd);

	/// <summary>
	/// 窗口是否被**系统贴边**（Win10/11 的 AeroSnap / 半屏 / 四分之一屏）。
	///
	/// H4（2026-12-03），对应 AltSnap `unfuck.h:1620-1635` 的 `IsWindowSnapped`：
	/// Win32 没有这个 API，只能自己判 —— 贴边之后 `GetWindowPlacement().showCmd`
	/// 仍然是 `SW_SHOWNORMAL`（不是 MAXIMIZE），但实际矩形与 `rcNormalPosition` 不同。
	/// 少了这一条，拖一个"贴边到左半屏"的窗口时不会按"还原尺寸"处理，
	/// 抓点位置和拖出来的大小都会跳一下。
	///
	/// 留 4px 容差：DWM 不可见边框在各版本上差 1~2px，严格不等会误判普通窗口。
	/// </summary>
	internal static bool IsWindowSnapped(nint hwnd)
	{
		if (!GetWindowRect(hwnd, out RECT rect)) return false;
		WINDOWPLACEMENT pl = new WINDOWPLACEMENT
		{
			length = Marshal.SizeOf(typeof(WINDOWPLACEMENT))
		};
		if (!GetWindowPlacement(hwnd, ref pl)) return false;
		if (pl.showCmd == SW_MAXIMIZE) return false;
		if (pl.rcNormalPosition.Width <= 0 || pl.rcNormalPosition.Height <= 0) return false;
		int dw = Math.Abs(rect.Width - pl.rcNormalPosition.Width);
		int dh = Math.Abs(rect.Height - pl.rcNormalPosition.Height);
		return dw > 4 || dh > 4;
	}

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern bool IsIconic(nint hWnd);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);

	/// <summary>
	/// 当前前台窗口的焦点控件是不是文本输入框。
	/// 用来避免把用户正在编辑的 Ctrl+Z 抢去撤销窗口位置。
	/// </summary>
	internal static bool IsTextInputFocused()
	{
		try
		{
			nint foregroundWindow = GetForegroundWindow();
			if (foregroundWindow == IntPtr.Zero)
			{
				return false;
			}
			uint windowThreadProcessId = GetWindowThreadProcessId(foregroundWindow, out var _);
			if (windowThreadProcessId == 0)
			{
				return false;
			}
			GUITHREADINFO gUITHREADINFO = default(GUITHREADINFO);
			gUITHREADINFO.cbSize = Marshal.SizeOf(typeof(GUITHREADINFO));
			if (!GetGUIThreadInfo(windowThreadProcessId, ref gUITHREADINFO) || gUITHREADINFO.hwndFocus == IntPtr.Zero)
			{
				return false;
			}
			System.Text.StringBuilder stringBuilder = new System.Text.StringBuilder(64);
			GetClassNameW(gUITHREADINFO.hwndFocus, stringBuilder, stringBuilder.Capacity);
			string text = stringBuilder.ToString();
			return text.IndexOf("Edit", StringComparison.OrdinalIgnoreCase) >= 0
				|| text.IndexOf("Scintilla", StringComparison.OrdinalIgnoreCase) >= 0
				|| text.IndexOf("TextBox", StringComparison.OrdinalIgnoreCase) >= 0;
		}
		catch
		{
			return false;
		}
	}

	// 反编译出来的源码这里丢了 [DllImport]，编译只报 CS0626、运行时一调就崩（没有实现的方法）。
	[DllImport("user32.dll")]
	internal static extern nint GetForegroundWindow();

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern bool SetForegroundWindow(nint hWnd);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern bool BringWindowToTop(nint hWnd);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern bool ShowWindow(nint hWnd, int nCmdShow);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern bool ShowWindowAsync(nint hWnd, int nCmdShow);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern nint SendMessageW(nint hWnd, int Msg, nint wParam, nint lParam);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern bool PostMessageW(nint hWnd, int Msg, nint wParam, nint lParam);

	/// <summary>改窗口标题（自检用：证明"标题变了也不会让 Describe 重查进程名"）。</summary>
	[DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	internal static extern bool SetWindowTextW(nint hWnd, string lpString);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

	[DllImport("kernel32.dll", SetLastError = true)]
	internal static extern nint OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

	[DllImport("kernel32.dll", SetLastError = true)]
	internal static extern bool CloseHandle(nint hObject);

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	internal static extern bool QueryFullProcessImageNameW(nint hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

	[DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	internal static extern int GetClassNameW(nint hWnd, StringBuilder lpClassName, int nMaxCount);

	[DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	internal static extern int GetWindowTextW(nint hWnd, StringBuilder lpString, int nMaxCount);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern int GetWindowTextLengthW(nint hWnd);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern int GetSystemMetrics(int nIndex);

	[DllImport("user32.dll")]
	internal static extern nint GetThreadDpiAwarenessContext();

	[DllImport("user32.dll")]
	internal static extern int GetAwarenessFromDpiAwarenessContext(nint value);

	[DllImport("user32.dll")]
	internal static extern uint GetDpiForWindow(nint hwnd);

	internal static int DpiOfWindow(nint hwnd)
	{
		try
		{
			if (hwnd != IntPtr.Zero)
			{
				uint dpiForWindow = GetDpiForWindow(hwnd);
				if (dpiForWindow >= 48 && dpiForWindow <= 960)
				{
					return (int)dpiForWindow;
				}
			}
		}
		catch
		{
		}
		return 96;
	}

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern bool SetProcessDpiAwarenessContext(nint value);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern bool SetProcessDpiAware();

	[DllImport("user32.dll")]
	internal static extern bool PrintWindow(nint hwnd, nint hdcBlt, uint nFlags);

	/// <summary>
	/// 系统当前的**双击判定时间上限**（毫秒，控制面板可调 200~5000，出厂 500）。
	///
	/// 自检用：两次按下之间必须越过这个窗口，否则 AltDragSink 会按「双击」处理
	/// （不重新起拖、也不重算档位）。过去自检里写死 `Thread.Sleep(600)`，等于
	/// 假设用户没调过这个值 —— 把双击速度调慢的机器上整段用例都会滑进双击分支，
	/// 红的是产品其实没错的断言。读真值才不挑机器。
	/// </summary>
	[DllImport("user32.dll", SetLastError = true)]
	internal static extern uint GetDoubleClickTime();

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern nint GetParent(nint hWnd);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern bool GetLayeredWindowAttributes(nint hwnd, out uint pcrKey, out byte pbAlpha, out uint pdwFlags);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern bool SetLayeredWindowAttributes(nint hwnd, uint crKey, byte bAlpha, uint dwFlags);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern nint GetWindow(nint hWnd, uint uCmd);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern nint GetDesktopWindow();

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern nint ChildWindowFromPointEx(nint hWndParent, POINT pt, uint uFlags);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern nint MonitorFromPoint(POINT pt, uint dwFlags);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern nint MonitorFromWindow(nint hwnd, uint dwFlags);

	[DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	internal static extern bool GetMonitorInfoW(nint hMonitor, ref MONITORINFO lpmi);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

	[DllImport("user32.dll")]
	internal static extern nint GetMessageExtraInfo();

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern short GetAsyncKeyState(int vKey);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern nint LoadCursorW(nint hInstance, nint lpCursorName);

	[DllImport("user32.dll")]
	internal static extern nint SetCursor(nint hCursor);

	/// <summary>IDC_SIZENWSE 等标准光标（MAKEINTRESOURCE 形式）。</summary>
	public const int IDC_SIZENWSE = 32642;

	public const int IDC_SIZENESW = 32643;

	public const int IDC_SIZENS = 32644;

	public const int IDC_SIZEWE = 32645;

	public const int IDC_SIZEALL = 32646;

	/// <summary>
	/// 给控件关掉系统主题绘制。传「 」是官方支持的写法：
	/// ComboBox 自带的下拉按钮会画一块不跟随深色主题的白底方块（浅色下也突兀），
	/// 关掉之后完全由我们自绘，圆角和配色才能跟别的控件一致。
	/// </summary>
	[DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
	internal static extern int SetWindowTheme(nint hwnd, string pszSubAppName, string pszSubIdList);

	[DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	internal static extern nint FindWindowW(string lpClassName, string lpWindowName);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, nuint dwExtraInfo);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern uint MapVirtualKeyW(uint uCode, uint uMapType);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern nint SetCapture(nint hWnd);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern bool ReleaseCapture();

	[DllImport("user32.dll")]
	internal static extern nint GetCapture();

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

	[DllImport("kernel32.dll")]
	internal static extern uint GetCurrentThreadId();

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern bool PostThreadMessageW(uint idThread, uint msg, nint wParam, nint lParam);

	[DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	internal static extern int GetMessageW(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

	[DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	internal static extern bool PeekMessageW(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

	[DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	internal static extern nint DispatchMessageW(ref MSG lpMsg);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern bool TranslateMessage(ref MSG lpMsg);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern nint SendMessageTimeoutW(nint hWnd, int msg, nint wParam, nint lParam, uint fuFlags, uint uTimeout, out nint lpdwResult);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern void NotifyWinEvent(uint eventId, nint hWnd, int idObject, int idChild);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern bool GetClipCursor(out RECT lpRect);

	[DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
	private static extern int GetWindowLong32(nint hWnd, int nIndex);

	[DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
	private static extern nint GetWindowLong64(nint hWnd, int nIndex);

	[DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
	private static extern int SetWindowLong32(nint hWnd, int nIndex, int dwNewLong);

	[DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
	private static extern nint SetWindowLong64(nint hWnd, int nIndex, nint dwNewLong);

	internal static long GetWindowLong(nint hWnd, int nIndex)
	{
		if (IntPtr.Size == 8)
		{
			return ((IntPtr)GetWindowLong64(hWnd, nIndex)).ToInt64();
		}
		return GetWindowLong32(hWnd, nIndex);
	}

	internal static void SetWindowLong(nint hWnd, int nIndex, long value)
	{
		if (IntPtr.Size == 8)
		{
			SetWindowLong64(hWnd, nIndex, new IntPtr(value));
		}
		else
		{
			SetWindowLong32(hWnd, nIndex, (int)value);
		}
	}

	[DllImport("shell32.dll", SetLastError = true)]
	internal static extern bool IsUserAnAdmin();

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern bool DestroyIcon(nint hIcon);

	[DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	internal static extern ushort RegisterClassExW(ref WNDCLASSEX lpwcx);

	[DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	internal static extern nint CreateWindowExW(uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle, int x, int y, int nWidth, int nHeight, nint hWndParent, nint hMenu, nint hInstance, nint lpParam);

	[DllImport("user32.dll", CharSet = CharSet.Unicode)]
	internal static extern nint DefWindowProcW(nint hWnd, uint msg, nint wParam, nint lParam);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern bool DestroyWindow(nint hWnd);

	[DllImport("gdi32.dll", SetLastError = true)]
	internal static extern nint CreateRectRgn(int x1, int y1, int x2, int y2);

	[DllImport("gdi32.dll", SetLastError = true)]
	internal static extern nint CreateRoundRectRgn(int x1, int y1, int x2, int y2, int w, int h);

	[DllImport("gdi32.dll", SetLastError = true)]
	internal static extern int CombineRgn(nint hrgnDst, nint hrgnSrc1, nint hrgnSrc2, int iMode);

	[DllImport("gdi32.dll", SetLastError = true)]
	internal static extern bool DeleteObject(nint ho);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern int SetWindowRgn(nint hWnd, nint hRgn, bool bRedraw);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern bool ValidateRect(nint hWnd, nint lpRect);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern bool GetClientRect(nint hWnd, out RECT lpRect);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern bool ScreenToClient(nint hWnd, ref POINT lpPoint);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern bool ClientToScreen(nint hWnd, ref POINT lpPoint);

	[DllImport("user32.dll")]
	internal static extern int FillRect(nint hDC, ref RECT lprc, nint hbr);

	[DllImport("gdi32.dll")]
	internal static extern nint CreateSolidBrush(uint crColor);

	[DllImport("user32.dll")]
	internal static extern bool InvalidateRect(nint hWnd, nint lpRect, bool bErase);

	internal static uint ColorRef(int r, int g, int b)
	{
		return (uint)(r | (g << 8) | (b << 16));
	}

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern bool UpdateLayeredWindow(nint hwnd, nint hdcDst, ref POINT pptDst, ref SIZE psize, nint hdcSrc, ref POINT pptSrc, uint crKey, ref BLENDFUNCTION pblend, uint dwFlags);

	[DllImport("gdi32.dll", SetLastError = true)]
	internal static extern nint CreateCompatibleDC(nint hdc);

	[DllImport("gdi32.dll", SetLastError = true)]
	internal static extern nint SelectObject(nint hdc, nint h);

	[DllImport("gdi32.dll", SetLastError = true)]
	internal static extern bool DeleteDC(nint hdc);

	[DllImport("user32.dll")]
	internal static extern nint GetDC(nint hWnd);

	[DllImport("user32.dll")]
	internal static extern int ReleaseDC(nint hWnd, nint hDC);

	[DllImport("gdi32.dll")]
	internal static extern uint GetPixel(nint hdc, int x, int y);

	[DllImport("gdi32.dll")]
	internal static extern int GetDeviceCaps(nint hdc, int nIndex);

	/// <summary>上游 <c>unfuck.h</c> 的 <c>TIMECAPS</c>：winmm 能提供的最小 / 最大时钟粒度（毫秒）。</summary>
	[StructLayout(LayoutKind.Sequential)]
	internal struct TIMECAPS
	{
		public uint wPeriodMin;
		public uint wPeriodMax;
	}

	/// <summary>上游 <c>unfuck.h</c> 里 <c>mtimeGetDevCaps</c> 的等价物。成功返回 0（TIMERR_NOERROR）。</summary>
	[DllImport("winmm.dll", EntryPoint = "timeGetDevCaps")]
	internal static extern uint TimeGetDevCaps(out TIMECAPS ptc, uint cbtc);

	/// <summary>winmm 可用性：0 = 还没探测，1 = 可用，2 = 不可用（回落裸 Sleep）。</summary>
	private static int _winmmState;

	/// <summary>winmm 报告的最小时钟粒度（毫秒），上游就是拿它去 <c>timeBeginPeriod</c> 的。</summary>
	private static uint _winmmPeriodMin = 1;

	/// <summary>
	/// 上游 <c>unfuck.h:490</c> 的 <c>ASleep</c>，**逐条照搬**：
	///
	///   1. <c>duration_ms &gt; 15</c> → 直接 <c>Sleep</c>（上游注释：No need for accurate sleep）；
	///   2. 否则用 WINMM 把时钟粒度临时压到设备最小值（<c>timeGetDevCaps</c> → <c>timeBeginPeriod</c>），
	///      睡完立刻 <c>timeEndPeriod</c> 还原；
	///   3. WINMM 加载失败（<c>timeGetDevCaps</c> / <c>timeBeginPeriod</c> / <c>timeEndPeriod</c>
	///      任一取不到）→ 回落裸 <c>Sleep</c>。
	///
	/// 为什么不能简化成 <c>Thread.Sleep</c>：上游 changelog（AltSnap.txt:925）专门记了一条
	/// 「Now the <c>RefreshRate</c> delay is almost millisecond accurate, it used to be 16 ms
	/// accurate, rendering it useless on high-spec computers.」——
	/// Windows 默认粒度 15.6ms，睡 7ms 会被拉成 16ms，节流直接失效。±10ms → ±1.5ms 就是这一段。
	///
	/// 与上游唯一的实现差别：上游用 <c>LoadLibraryA("WINMM.DLL")</c> + <c>GetProcAddress</c> 手动取三个
	/// 函数指针；这里用 <c>DllImport</c>，取不到时抛 <see cref="DllNotFoundException"/> /
	/// <see cref="EntryPointNotFoundException"/>，捕获后同样置"不可用"并回落。语义等价。
	/// </summary>
	/// <param name="durationMs">要睡的毫秒数；&lt;= 0 直接返回。</param>
	internal static void AccurateSleep(int durationMs)
	{
		if (durationMs <= 0)
		{
			return;
		}
		if (durationMs > 15)
		{
			// 上游：超过 15ms 就不需要高精度了（默认粒度下本来就睡得够准）。
			Thread.Sleep(durationMs);
			return;
		}

		if (_winmmState == 0)
		{
			try
			{
				if (TimeGetDevCaps(out TIMECAPS tc, (uint)Marshal.SizeOf<TIMECAPS>()) == 0 && tc.wPeriodMin > 0)
				{
					_winmmPeriodMin = tc.wPeriodMin;
					_winmmState = 1;
				}
				else
				{
					_winmmState = 2;
				}
			}
			catch (Exception)
			{
				// WINMM.DLL 缺失 / 入口点取不到：上游把函数指针置 NULL 后回落裸 Sleep，这里一样。
				_winmmState = 2;
			}
		}

		if (_winmmState == 1)
		{
			try
			{
				if (TimeBeginPeriod(_winmmPeriodMin) == 0)
				{
					try
					{
						Thread.Sleep(durationMs);
					}
					finally
					{
						TimeEndPeriod(_winmmPeriodMin);
					}
					return;
				}
			}
			catch (Exception)
			{
				_winmmState = 2;
			}
		}
		Thread.Sleep(durationMs);
	}

	[DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
	internal static extern uint TimeBeginPeriod(uint uMilliseconds);

	[DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
	internal static extern uint TimeEndPeriod(uint uMilliseconds);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern uint GetGuiResources(nint hProcess, uint uiFlags);

	[DllImport("kernel32.dll", SetLastError = true)]
	internal static extern nint GetCurrentProcess();

	[DllImport("kernel32.dll", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	internal static extern bool TerminateProcess(nint hProcess, uint uExitCode);

	[DllImport("kernel32.dll", SetLastError = true)]
	internal static extern bool GetProcessHandleCount(nint hProcess, out uint pdwHandleCount);

	[DllImport("dwmapi.dll")]
	internal static extern int DwmGetColorizationColor(out uint pcrColorization, out bool pfOpaqueBlend);

	[DllImport("user32.dll")]
	internal static extern uint GetSysColor(int nIndex);

	[DllImport("dwmapi.dll")]
	internal static extern int DwmGetWindowAttribute(nint hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

	[DllImport("dwmapi.dll")]
	internal static extern int DwmSetWindowAttribute(nint hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);


	// 标题栏颜色和页面底色对齐：否则内容换成深色、最上面那条还白着，整扇窗就"断层"了。
	// Win11 22000+ 支持 DWMWA_CAPTION_COLOR(35) / TEXT_COLOR(36) / BORDER_COLOR(34)，能刷成任意色；
	// 老系统上这三个属性会失败，退回"深色标题栏"(20，再退 19)——至少不再白得刺眼。
	// 返回是否成功刷上了自定义颜色。
	internal static bool SetTitleBarTheme(nint hwnd, bool dark, Color caption, Color text, Color border)
	{
		try
		{
			int pvAttribute = ToColorRef(caption);
			bool flag = DwmSetWindowAttribute(hwnd, 35, ref pvAttribute, 4) == 0;
			int pvAttribute2 = ToColorRef(text);
			DwmSetWindowAttribute(hwnd, 36, ref pvAttribute2, 4);
			int pvAttribute3 = ToColorRef(border);
			DwmSetWindowAttribute(hwnd, 34, ref pvAttribute3, 4);
			if (!flag)
			{
				int pvAttribute4 = (dark ? 1 : 0);
				if (DwmSetWindowAttribute(hwnd, 20, ref pvAttribute4, 4) != 0)
				{
					DwmSetWindowAttribute(hwnd, 19, ref pvAttribute4, 4);
				}
			}
			return flag;
		}
		catch
		{
			return false;
		}
	}

	internal static int ToColorRef(Color color)
	{
		return color.R | (color.G << 8) | (color.B << 16);
	}

	[DllImport("dwmapi.dll")]
	internal static extern int DwmGetWindowAttribute(nint hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

	internal static int GetWindowIntAttribute(nint hwnd, int attribute)
	{
		try
		{
			int pvAttribute;
			if (DwmGetWindowAttribute(hwnd, attribute, out pvAttribute, 4) == 0)
			{
				return pvAttribute;
			}
		}
		catch
		{
		}
		return -1;
	}

	/// <summary>
	/// 让系统标题栏跟着深色主题走（Win10 20H1+ 是 19 号属性，Win11 改成 20 号）。
	/// 不设的话，深色弹窗顶上会挂一条刺眼的白标题栏 —— 这正是「两个世界」的来源。
	/// </summary>
	internal static bool SetDarkTitleBar(nint hwnd, bool dark)
	{
		try
		{
			int pvAttribute = (dark ? 1 : 0);
			if (DwmSetWindowAttribute(hwnd, 20, ref pvAttribute, 4) == 0)
			{
				return true;
			}
			return DwmSetWindowAttribute(hwnd, 19, ref pvAttribute, 4) == 0;
		}
		catch
		{
			return false;
		}
	}

	internal static bool SetWindowRoundedCorners(nint hwnd)
	{
		try
		{
			int pvAttribute = 2;
			return DwmSetWindowAttribute(hwnd, 33, ref pvAttribute, 4) == 0;
		}
		catch
		{
			return false;
		}
	}

	internal static ColorAccent GetAccent()
	{
		try
		{
			if (DwmGetColorizationColor(out var pcrColorization, out var _) == 0)
			{
				int num = (int)((pcrColorization >> 16) & 0xFF);
				int num2 = (int)((pcrColorization >> 8) & 0xFF);
				int num3 = (int)(pcrColorization & 0xFF);
				if (num + num2 + num3 > 60)
				{
					return new ColorAccent(num, num2, num3);
				}
			}
		}
		catch (Exception ex)
		{
			Log.Error(ex);
		}
		try
		{
			uint sysColor = GetSysColor(13);
			int num4 = (int)(sysColor & 0xFF);
			int num5 = (int)((sysColor >> 8) & 0xFF);
			int num6 = (int)((sysColor >> 16) & 0xFF);
			if (num4 + num5 + num6 > 60)
			{
				return new ColorAccent(num4, num5, num6);
			}
		}
		catch (Exception ex2)
		{
			Log.Error(ex2);
		}
		return new ColorAccent(0, 120, 212);
	}

	internal static bool TryGetVisibleRect(nint hwnd, out RECT r)
	{
		r = default;
		try
		{
			RECT pvAttribute = default;
			if (DwmGetWindowAttribute(hwnd, 9, out pvAttribute, Marshal.SizeOf(typeof(RECT))) == 0 && pvAttribute.Width > 0 && pvAttribute.Height > 0)
			{
				r = pvAttribute;
				return true;
			}
		}
		catch (Exception ex)
		{
			Log.Error(ex);
		}
		return false;
	}

	internal static MONITORINFO GetMonitorInfoAt(POINT pt)
	{
		MONITORINFO lpmi = new MONITORINFO
		{
			cbSize = Marshal.SizeOf(typeof(MONITORINFO))
		};
		nint num = MonitorFromPoint(pt, 2u);
		if (num != IntPtr.Zero)
		{
			GetMonitorInfoW(num, ref lpmi);
		}
		return lpmi;
	}

	internal static bool IsEqualRect(RECT a, RECT b)
	{
		if (a.Left == b.Left && a.Top == b.Top && a.Right == b.Right)
		{
			return a.Bottom == b.Bottom;
		}
		return false;
	}

	internal static string GetClassName(nint hWnd)
	{
		StringBuilder stringBuilder = new StringBuilder(256);
		GetClassNameW(hWnd, stringBuilder, stringBuilder.Capacity);
		return stringBuilder.ToString();
	}

	internal static string GetWindowTitle(nint hWnd)
	{
		int windowTextLengthW = GetWindowTextLengthW(hWnd);
		if (windowTextLengthW <= 0)
		{
			return string.Empty;
		}
		StringBuilder stringBuilder = new StringBuilder(windowTextLengthW + 2);
		GetWindowTextW(hWnd, stringBuilder, stringBuilder.Capacity);
		return stringBuilder.ToString();
	}
}
