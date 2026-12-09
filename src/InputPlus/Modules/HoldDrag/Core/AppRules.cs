using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace InputPlus.Modules.HoldDrag;

/// <summary>
/// 原版 [Blacklist] 那套：按进程映像名 / 进程+类名决定"这扇窗完全不接管"。
///
/// 原来的 AppRules 是 Input-Plus 自己的"按程序规则"（Ignore / MoveOnly / ResizeOnly / NoFrame），
/// 那是旧引擎的功能面，AltDrag 只有"接管 / 不接管"两档，所以整份换掉。
/// </summary>
internal static class AppRules
{
	/// <summary>
	/// Describe 的缓存：**句柄 → (进程名, 类名, 标题)**。
	///
	/// 为什么标题和类名也要一起存（v1.7.126 的根因之一）：Windows 会**回收窗口句柄**。
	/// 原版这里只按 hwnd 缓存 (进程名, 类名)，于是同一数值的句柄换了主人之后，
	/// 查到的还是上一个窗口的值 —— 自检里就撞出过这一幕：
	/// 先前的 `#32770` 对话框销毁，句柄被新造的自检靶窗（`STATIC`）复用，
	/// `Describe` 仍答 "#32770"，出厂黑名单里那条 `|#32770`（左边为空 = 任何进程）
	/// 当场命中 —— 报告上写成「抓点明明归我们，却是黑名单拒绝」。
	/// 真实用户那边的形态是「这扇窗明明该能拖，却怎么都拖不动」，一直到缓存攒满 256 条自己好。
	///
	/// 现在拿"类名 + 标题"当指纹：两者都是**便宜**的句柄内查询（GetClassNameW /
	/// GetWindowTextW 都不跨进程发消息），指纹不一致就重查一次进程名（那一步要 OpenProcess，贵）。
	/// 也就是说：贵的那半仍然缓存，但**不会再有跨句柄的旧值**。
	/// </summary>
	private static readonly Dictionary<nint, (string Process, string ClassName, string Title)> Cache =
		new Dictionary<nint, (string, string, string)>();

	private static readonly object Gate = new object();

	internal static (string Process, string ClassName) Describe(nint hwnd)
	{
		if (hwnd == IntPtr.Zero)
		{
			return (string.Empty, string.Empty);
		}
		string classNameW = ClassNameOf(hwnd);
		string title = TitleOf(hwnd);
		lock (Gate)
		{
			if (Cache.TryGetValue(hwnd, out var value)
				&& string.Equals(value.ClassName, classNameW, StringComparison.Ordinal)
				&& string.Equals(value.Title, title, StringComparison.Ordinal))
			{
				return (value.Process, classNameW);
			}
		}
		string pure = ProcessNameOf(hwnd);
		lock (Gate)
		{
			if (Cache.Count > 256)
			{
				Cache.Clear();
			}
			Cache[hwnd] = (pure, classNameW, title);
		}
		return (pure, classNameW);
	}

	internal static string ClassNameOf(nint hwnd)
	{
		StringBuilder stringBuilder = new StringBuilder(256);
		if (Native.GetClassNameW(hwnd, stringBuilder, stringBuilder.Capacity) <= 0)
		{
			return string.Empty;
		}
		return stringBuilder.ToString();
	}

	/// <summary>进程映像名，带 .exe（原版 ini 里就是这么写的，例如 "chrome.exe"）。</summary>
	internal static string ProcessNameOf(nint hwnd)
	{
		try
		{
			uint pid;
			Native.GetWindowThreadProcessId(hwnd, out pid);
			if (pid == 0u)
			{
				return string.Empty;
			}
			using Process process = Process.GetProcessById((int)pid);
			string text = process.ProcessName;
			return text.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? text : (text + ".exe");
		}
		catch (Exception)
		{
			return string.Empty;
		}
	}

	internal static bool IsOwnWindow(nint hwnd)
	{
		uint pid;
		Native.GetWindowThreadProcessId(hwnd, out pid);
		return pid == (uint)Environment.ProcessId;
	}

	/// <summary>窗口标题（hooks.c:213 GetWindowText）。原版 Blacklist 的左边写的就是标题。</summary>
	internal static string TitleOf(nint hwnd)
	{
		try
		{
			StringBuilder stringBuilder = new StringBuilder(256);
			if (Native.GetWindowTextW(hwnd, stringBuilder, stringBuilder.Capacity) <= 0)
			{
				return string.Empty;
			}
			return stringBuilder.ToString();
		}
		catch (Exception)
		{
			return string.Empty;
		}
	}

	/// <summary>命中任何一条黑名单就不接管。null/空配置 = 只走原版默认的那几条。</summary>
	internal static bool IsBlacklisted(AppConfig cfg, nint hwnd)
	{
		var (text, text2) = Describe(hwnd);
		if (MatchesProcesses(cfg.ProcessBlacklist, text))
		{
			return true;
		}
		return MatchesWindows(cfg.WindowBlacklist, text, TitleOf(hwnd), text2);
	}

	/// <summary>
	/// 命中的是**哪一条**规则（诊断用；没命中返回空串）。
	///
	/// 为什么要它：命中黑名单时过去只打一句「窗口在黑名单里」。2026-12-09 的自检现场里
	/// 出现过「抓点明明归我们自己，报告却写黑名单」，一行字里看不出命中的是哪条，
	/// 排查白跑一轮（真凶是 <see cref="Describe"/> 那个按句柄缓存的旧类名）。
	/// 现在把命中的那条原文一起打出来 —— 规则一摆，是不是"本来就不该命中"一眼就能判。
	/// 判据与 <see cref="IsBlacklisted"/> 逐字一致（同一套 Rows / Wildcard / StripExe）。
	/// </summary>
	internal static string BlacklistHit(AppConfig cfg, nint hwnd)
	{
		var (process, className) = Describe(hwnd);
		foreach (string item in Rows(cfg.ProcessBlacklist))
		{
			if (Wildcard(item, process) || Wildcard(item, StripExe(process)))
			{
				return "进程:" + item;
			}
		}
		string title = TitleOf(hwnd);
		foreach (string item in Rows(cfg.WindowBlacklist))
		{
			int bar = item.IndexOf('|');
			string left = (bar < 0) ? item : item.Substring(0, bar).Trim();
			string right = (bar < 0) ? string.Empty : item.Substring(bar + 1).Trim();
			if ((Wildcard(left, process) || Wildcard(left, StripExe(process)) || Wildcard(left, title))
				&& Wildcard(right, className))
			{
				return "窗口:" + item;
			}
		}
		return string.Empty;
	}

	/// <summary>[Blacklist] ProcessBlacklist：一行（或逗号）一条进程映像名，支持 * 与 ?。</summary>
	internal static bool MatchesProcesses(string? list, string process)
	{
		foreach (string item in Rows(list))
		{
			if (Wildcard(item, process) || Wildcard(item, StripExe(process)))
			{
				return true;
			}
		}
		return false;
	}

	internal static bool MatchesWindows(string? list, string process, string className)
	{
		return MatchesWindows(list, process, string.Empty, className);
	}

	/// <summary>
	/// [Blacklist] Blacklist：一条 "左边|类名"，两边都可以是空或 *。
	///
	/// 左边在原版里是**窗口标题**（hooks.c:213-221：GetWindowText + GetClassName 逐条整串比较），
	/// 我们额外也认进程映像名 —— 是超集，所以原版 ini 里 "Volume Control|Windows.UI.Core.CoreWindow"
	/// 这种不写进程名的条目照样命中，界面上按"进程名|窗口类名"填的也照样管用。
	/// </summary>
	internal static bool MatchesWindows(string? list, string process, string title, string className)
	{
		foreach (string item in Rows(list))
		{
			int num = item.IndexOf('|');
			string text = item;
			string text2 = (num < 0) ? string.Empty : item.Substring(num + 1).Trim();
			if (num >= 0)
			{
				text = item.Substring(0, num).Trim();
			}
			if (Wildcard(text, process) || Wildcard(text, StripExe(process)) || Wildcard(text, title))
			{
				if (Wildcard(text2, className))
				{
					return true;
				}
			}
		}
		return false;
	}

	/// <summary>一行一条文本 → 干净的条目列表（去空行、去首尾空白）。界面和匹配共用。</summary>
	internal static List<string> Rows(string? text)
	{
		List<string> list = new List<string>();
		if (string.IsNullOrWhiteSpace(text))
		{
			return list;
		}
		string[] array = text.Split(new char[4] { '\n', '\r', ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
		foreach (string text2 in array)
		{
			string text3 = text2.Trim();
			if (text3.Length != 0)
			{
				list.Add(text3);
			}
		}
		return list;
	}

	private static string StripExe(string process)
	{
		return process.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? process.Substring(0, process.Length - 4) : process;
	}

	/// <summary>空/通配符都是"任何值"；带 * ? 的走正则，其余按忽略大小写的整串比较。</summary>
	private static bool Wildcard(string pattern, string value)
	{
		string text = pattern.Trim();
		if (text.Length == 0 || text == "*")
		{
			return true;
		}
		if (text.IndexOf('*') < 0 && text.IndexOf('?') < 0)
		{
			return string.Equals(text, value, StringComparison.OrdinalIgnoreCase);
		}
		try
		{
			string text2 = "^" + Regex.Escape(text).Replace("\\*", ".*").Replace("\\?", ".") + "$";
			return Regex.IsMatch(value, text2, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
		}
		catch (Exception)
		{
			return false;
		}
	}
}
