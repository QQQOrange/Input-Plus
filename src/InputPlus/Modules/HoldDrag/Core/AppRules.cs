using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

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
	/// Describe 的缓存：**句柄 → (进程名, 类名, 进程号)**。
	///
	/// 为什么不能只按 hwnd 缓存进程名（v1.7.126 的根因之一）：Windows 会**回收窗口句柄**。
	/// 早先这里按 hwnd 缓存 (进程名, 类名)，于是同一数值的句柄换了主人之后，
	/// 查到的还是上一个窗口的值 —— 自检里就撞出过这一幕：
	/// 先前的 `#32770` 对话框销毁，句柄被新造的自检靶窗（`STATIC`）复用，
	/// `Describe` 仍答 "#32770"，出厂黑名单里那条 `|#32770`（左边为空 = 任何进程）
	/// 当场命中 —— 报告上写成「抓点明明归我们，却是黑名单拒绝」。
	/// 真实用户那边的形态是「这扇窗明明该能拖，却怎么都拖不动」，一直到缓存攒满 256 条自己好。
	///
	/// 中间试过拿"类名 + 标题"当指纹，能用但留了两条尾巴：
	/// ①同 class + 同标题的两个窗口仍可能串味（尤其空标题的窗口）；
	/// ②标题常变的窗口（浏览器）每次换标题都让指纹失配，每次 mousedown 多一次
	///   `ProcessNameOf`（要 OpenProcess，贵）。
	///
	/// 现在换成 **pid + 类名**，两条尾巴一起消失，理由是可证明的：
	/// 缓存里存的唯一东西就是"进程名"，而**进程名是 pid 的函数**。
	///   · pid 相同 + 类名相同 ⇒ 缓存值必然仍然对（进程名没变）；
	///   · pid 不同 ⇒ 必重查 —— 跨进程的串味从机制上消失（句柄被复用几乎必然换进程）。
	/// 残余只剩"pid 被复用 + 同进程同 class"，比原来的"标题也相同"低得多，
	/// 且真命中时代价也只是一次 OpenProcess。
	/// 标题不再参与指纹 → 标题怎么变都不触发重查（原来每次一次，现在 0 次）。
	/// 类名仍在比：同进程里 A 窗口的句柄被 B 窗口复用，pid 相同但类名不同。
	/// </summary>
	private static readonly Dictionary<nint, (string Process, string ClassName, uint Pid)> Cache =
		new Dictionary<nint, (string, string, uint)>();

	private static readonly object Gate = new object();

	/// <summary>
	/// 只给自检用：往缓存里手工塞一条记录（产品路径永不调用）。
	///
	/// 为什么需要它：要验证「pid 不同必重查」必须让同一条缓存记录的 pid 与现查 pid 不等，
	/// 而唯一的活 hwnd 的 pid 是固定的 —— 只能靠塞。替代方案是自检反射写 <see cref="Cache"/>，
	/// 但字段一改名整个用例会抛异常（报告变成"没跑完"，比"一条红"更糟），所以开这个口子。
	/// 口子只此一个，不扩散。
	/// </summary>
	internal static void SeedCacheForTest(nint hwnd, string process, string className, uint pid)
	{
		lock (Gate)
		{
			Cache[hwnd] = (process, className, pid);
		}
	}

	/// <summary>
	/// 进程名查询次数（自检用）。
	///
	/// 为什么要有它：`ProcessNameOf` 要 OpenProcess，是这条链上最贵的一步。
	/// "只改标题不重查"这件事没有别的可观测形态 —— 只能数次数。
	/// 计数器不参与产品判断，只给自检读。
	/// </summary>
	internal static int ProcessNameQueries;

	internal static (string Process, string ClassName) Describe(nint hwnd)
	{
		if (hwnd == IntPtr.Zero)
		{
			return (string.Empty, string.Empty);
		}
		string classNameW = ClassNameOf(hwnd);
		// 句柄内查询，不跨进程、不发消息 —— 便宜的那一半。
		uint pid = PidOf(hwnd);
		lock (Gate)
		{
			if (Cache.TryGetValue(hwnd, out var value)
				&& CacheHit(value.ClassName, value.Pid, classNameW, pid))
			{
				return (value.Process, classNameW);
			}
		}
		string pure = ProcessNameOf(pid);
		lock (Gate)
		{
			if (Cache.Count > 256)
			{
				Cache.Clear();
			}
			Cache[hwnd] = (pure, classNameW, pid);
		}
		return (pure, classNameW);
	}

	/// <summary>
	/// 缓存命中判据（纯函数，自检直接调）。
	///
	/// 为什么单独抽出来：这是本类唯一"错了不崩、只悄悄串味"的地方。
	/// 留在 Describe 里用 && 连写，自检只能靠"造两扇同句柄的窗"去覆盖，
	/// 而句柄回收不可控（造不稳就是偶发红，比缺口更糟）。
	/// 抽成纯函数后四个格子可以直接断言，且**删掉 `cachedPid == nowPid` 会当场变红**。
	/// </summary>
	internal static bool CacheHit(string cachedClass, uint cachedPid, string nowClass, uint nowPid)
	{
		return cachedPid == nowPid && string.Equals(cachedClass, nowClass, StringComparison.Ordinal);
	}

	/// <summary>窗口所属进程号（句柄内查询；取不到返回 0）。</summary>
	internal static uint PidOf(nint hwnd)
	{
		try
		{
			Native.GetWindowThreadProcessId(hwnd, out uint pid);
			return pid;
		}
		catch (Exception)
		{
			return 0u;
		}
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
		return ProcessNameOf(PidOf(hwnd));
	}

	/// <summary>同上，但 pid 已知时不要再查一遍句柄 —— Describe 刚刚取过。</summary>
	private static string ProcessNameOf(uint pid)
	{
		Interlocked.Increment(ref ProcessNameQueries);
		try
		{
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
