#nullable disable
// HoldDrag · Core/DragOpacityLedger.cs
//
// 拖动半透明的**盘上账本**：`{数据目录}\drag-opacity.ledger`。
//
// 为什么需要它 —— 上游只有内存（hooks.c:634 的 `static BYTE oldtrans` + `static HWND oldhwnd`），
// 进程一崩（或用户 taskkill /f）"这个窗口被我们改过、原来是多少"就彻底没了，
// 那个窗口会一直半透明直到它自己关掉。这正是 v1.9.27 那次事故的形态。
// 账本把这件事从"进程内"挪到"盘上"：崩了也能在下次启动 `--reset-opacity` 时救回来。
//
// 为什么单独一个文件（而不是塞进 DragOpacity.cs）：
//   · DragOpacity.cs 里除 Apply/Restore 两层之外全是纯函数，自检要能不碰磁盘直接调；
//     IO 混进去，纯函数那几条断言就得连文件系统一起假设；
//   · 账本的格式 / 解析 / pid 校验本身要有独立的一组断言（坏行、死窗口、HWND 复用），
//     它们和"要不要变半透明"没有关系。
//
// 行格式：`0x{hwnd:X}:{pid}:{layered:0|1}:{alphaBefore}`
//   · hwnd 写成十六进制并带 0x —— 和日志、`--reset-opacity` 的报告同一种写法，人工比对不用换算；
//   · pid 是**写账那一刻**窗口所属进程，还原时必须校验（见 RestoreAll）：
//     一次崩溃之后 HWND 会被系统复用，没有这条就可能把无关窗口的 WS_EX_LAYERED 位摘掉；
//   · layered 是"我们动之前它自己就是分层窗口吗"，决定还原是"改回 alpha"还是"摘位"；
//   · alphaBefore 是原始 alpha，唯一权威之一（另一份在 DragOpacityState 里）。
//
// 三条硬约定：
//   1. Apply **先写盘再改窗口**（顺序在 DragOpacity.Apply 里，这里只负责写得可靠）；
//      写盘失败也照样改窗口（磁盘问题不该让功能静默失效），但一定留一条 Warn。
//   2. Restore 成功后**只删自己那一行**（DeleteRow，文件还有别人的账就原子重写、没了才删文件）；
//      RestoreAll 读完整份、逐行处理完才删整份（Delete）—— 那时整份账的使命才真正结束。
//      为什么不许 Restore 删整份：账本里可能还躺着"另一次拖动还原失败"的行（那种情况只 Warn、
//      不删文件），那笔账对应的窗口此刻还是半透明的。一次成功就删整份，等于把还没救成的
//      线索交给"这一次成功"销毁。
//   3. 读不到 / 格式坏的行**跳过并 Warn，绝不抛** —— RestoreAll 是崩溃后的救援路径，
//      它自己再抛异常就没人救了（这条是本次最容易写错的地方：救援代码里抛异常，
//      表现是程序启动到一半退出，用户完全不知道发生了什么）。
//
// 数据目录用 `InputPlus.Core.AppPaths.DataDir`（不是 Modules.HoldDrag 里那个旧版 AppPaths）：
// 前者认 INPUTPLUS_DATA / --selftest 的一次性目录，`--reset-opacity` 的报告里打印的也是它。
// 用后者的话，自检会写到用户真实的 %APPDATA%\HoldDrag 里去，而救援报告指的却是另一个目录。

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using InputPlus.Core.Windows;

namespace InputPlus.Modules.HoldDrag;

/// <summary>
/// `drag-opacity.ledger` 的读写（AltSnap 的 <c>static oldtrans</c> 的磁盘版）。
/// </summary>
internal static class DragOpacityLedger
{
	/// <summary>账本文件名。数据目录下的固定名字（不带进程号：账本要跨进程活到下一次启动）。</summary>
	internal const string FileName = "drag-opacity.ledger";

	/// <summary>账本的完整路径。</summary>
	internal static string LedgerPath => Path.Combine(InputPlus.Core.AppPaths.DataDir, FileName);

	/// <summary>
	/// 记一行"我动过这个窗口"。
	///
	/// <para>由 <see cref="DragOpacity.Apply"/> 在**改窗口之前**调用。追加写（不覆盖）：
	/// 覆盖会丢掉上一次崩溃留下的、还没被 <see cref="RestoreAll"/> 处理掉的行。
	/// 同一次拖动只会有一行（Apply 幂等），所以追加也不会无限长。</para>
	///
	/// <para>失败不抛：<see cref="DragOpacity.Apply"/> 会继续改窗口。代价是这一次崩了就救不回来，
	/// 但功能本身还能用 —— 比"因为磁盘满了就不做半透明"轻。</para>
	/// </summary>
	/// <param name="hwnd">目标窗口。</param>
	/// <param name="wasLayered">动之前它自己就是分层窗口吗。</param>
	/// <param name="alphaBefore">动之前那一档 alpha。</param>
	internal static void Write(nint hwnd, bool wasLayered, byte alphaBefore)
	{
		try
		{
			Native.GetWindowThreadProcessId(hwnd, out uint pid);
			string line = FormatLine(hwnd, pid, wasLayered, alphaBefore);
			string path = LedgerPath;
			string dir = Path.GetDirectoryName(path);
			if (!string.IsNullOrEmpty(dir))
			{
				Directory.CreateDirectory(dir);
			}
			File.AppendAllText(path, line + Environment.NewLine);
		}
		catch (Exception ex)
		{
			// 这里必须留痕：写盘失败意味着"这一次崩溃就救不回来了"，事后要能查出来是哪一步。
			InputPlus.Core.CoreLog.Warn("[拖动半透明] 账本写入失败（窗口仍然会被改成半透明，只是崩溃后救不回来）："
				+ ex.GetType().Name + "：" + ex.Message);
		}
	}

	/// <summary>
	/// 删掉整份账本（`RestoreAll` 读完整份、逐行处理完之后）。
	///
	/// <para>正常还原**不走这里**，走 <see cref="DeleteRow"/>：一次成功不该销毁别的窗口还没救成的账。
	/// 这里只用于"整份账已经没有第二次用处"的两个时机：<see cref="RestoreAll"/> 处理完、
	/// 以及调用方确定要清空（自检准备干净现场）。删不掉只记 Warn：
	/// 残留一份"其实已经不用管"的账本，最多让下次 `--reset-opacity` 对着死窗口空跑一遍。</para>
	/// </summary>
	internal static void Delete()
	{
		try
		{
			string path = LedgerPath;
			if (File.Exists(path))
			{
				File.Delete(path);
			}
		}
		catch (Exception ex)
		{
			InputPlus.Core.CoreLog.Warn("[拖动半透明] 账本删除失败：" + ex.GetType().Name + "：" + ex.Message);
		}
	}

	/// <summary>
	/// 只删掉属于 <paramref name="hwnd"/> 的账行（<see cref="DragOpacity.Restore"/> 成功后调）。
	///
	/// <para>为什么不删整份：整份里可能还有"另一次拖动还原失败、只 Warn 了没删"的行，
	/// 那个窗口此刻**还是半透明的** —— 那笔账正等着下次 `--reset-opacity` 去救。
	/// 用"这一次还原成功"把整份文件删掉，就是把那份还没用上的线索销毁掉；
	/// 而用户看到的现场是"程序说它成功了，窗口却还是半透明，而且下次启动也不修了"。</para>
	///
	/// <para>剩余行非空 → 原子重写（写法照抄仓库里既有的那套：
	/// `QbarIndex.State.cs:59-62` / `QbarIndex.Stamps.cs:108-112`：写 <c>路径 + ".tmp"</c>、
	/// 删原件、<c>File.Move</c>）；剩余为空 → 直接删文件（不留空壳给下次启动空跑一趟）。
	/// 解析不了的行**原样保留**：那是别人的线索，销毁它是 `RestoreAll` 的 Warn 该管的事，
	/// 不是这里。</para>
	///
	/// <para>读失败 / 重写失败都只 Warn、不抛：调用点的一半在 `--reset-opacity` 的冷启动
	/// 救援链上，这条路径自己炸掉就没人救了（这条约定见文件头第 3 条）。</para>
	/// </summary>
	/// <param name="hwnd">刚刚还原成功的窗口。</param>
	internal static void DeleteRow(nint hwnd)
	{
		string path = LedgerPath;
		string[] lines;
		try
		{
			if (!File.Exists(path))
			{
				return;
			}
			lines = File.ReadAllLines(path);
		}
		catch (Exception ex)
		{
			// 读不到就什么都不做：那行留着，下次启动 / 下次还原还会再试一遍。
			InputPlus.Core.CoreLog.Warn("[拖动半透明] 账本读取失败（这一行留着，下次再删）："
				+ ex.GetType().Name + "：" + ex.Message);
			return;
		}

		var kept = new List<string>(lines.Length);
		foreach (string raw in lines)
		{
			string line = (raw ?? string.Empty).Trim();
			if (line.Length == 0)
			{
				continue;   // 空行不是账，重写时顺手清掉
			}
			if (TryParseLine(line, out nint rowHwnd, out _, out _, out _) && rowHwnd == hwnd)
			{
				continue;   // 这一笔就是刚还原的那个窗口
			}
			kept.Add(raw);   // 别人的账 / 坏行：一个字节都不动
		}

		if (kept.Count == 0)
		{
			Delete();
			return;
		}
		try
		{
			string temp = path + ".tmp";
			File.WriteAllText(temp, string.Join(Environment.NewLine, kept) + Environment.NewLine);
			if (File.Exists(path))
			{
				File.Delete(path);
			}
			File.Move(temp, path);
		}
		catch (Exception ex)
		{
			// 重写失败：原件可能还在（也可能是 .tmp 残留）。不抛，Warn 留痕。
			InputPlus.Core.CoreLog.Warn("[拖动半透明] 账本重写失败（刚还完那一行可能还留着，"
				+ "下次启动会对着已经正常的窗口空跑一遍）：" + ex.GetType().Name + "：" + ex.Message);
		}
	}

	/// <summary>
	/// 按盘上账本把所有"被拖动半透明改过"的窗口归位（`--reset-opacity` 的第一遍）。
	///
	/// <para>为什么必须单独有这一遍：<c>WindowService.RestoreAllOpacity</c> 里那趟
	/// <c>EnumWindows</c> 的判据是 <see cref="WindowService.IsOurOpacityStep"/>（只认
	/// 215/175/135/90 四档）。拖动透明的 alpha 是 1..254 任意值，**永远不会命中那四档** ——
	/// 不加这一遍，用户根本没按过 winTransparent 也会遇到"窗口永久半透明"，而且更难查。</para>
	///
	/// <para><c>MoveTrans</c> 绝对不能进 <see cref="WindowService.IsOurOpacityStep"/> 那张表：
	/// 那会让 EnumWindows 那一遍也去动这些窗口，两遍互相打（第一遍按账本改回 140，
	/// 第二遍看到"不是我们那四档"就跳过 —— 看似没事，但只要有人把 180 加进表里就会变成
	/// "救回来又被压回去"）。账本是唯一权威。</para>
	///
	/// <para>两条校验缺一不可，尤其是 pid：<c>IsWindow(hwnd)</c> 只说明"这个句柄现在有窗口"，
	/// 崩溃后句柄可能已经被**另一个进程**拿到 —— 那时按账本摘人家的 WS_EX_LAYERED 位，
	/// 就是用一个已经失效的结论去改一个无关窗口。</para>
	///
	/// <para>永远不抛：这是救援路径。单行坏、单窗口失败都只 Warn + 继续，
	/// 最后无论救成几个都把文件删掉（读完整份之后这份账就没有第二次用处了）。</para>
	/// </summary>
	/// <returns>
/// 已归位的窗口，类型与 <see cref="WindowService.RestoreAllOpacity"/> 的 <c>done</c> 一致 ——
/// 直接 <c>done.AddRange(...)</c> 进去，`--reset-opacity` 的报告与日志格式自动对齐
/// （<c>0x{hwnd:X}  {From,3} → {To,3}  {Proc}  | {Title}</c>；这一遍的 <c>To</c> 是账本里
/// 的原始 alpha，可能是 140 —— 所以那个记录类型才需要 <c>To</c>，不能写死 255）。
	/// </returns>
	internal static List<WindowService.OpacityRestore> RestoreAll()
	{
		var done = new List<WindowService.OpacityRestore>();
		string path = LedgerPath;
		string[] lines;
		try
		{
			if (!File.Exists(path))
			{
				return done;
			}
			lines = File.ReadAllLines(path);
		}
		catch (Exception ex)
		{
			// 读不到就不删：文件还在，修好权限 / 关掉占用它的程序之后下次还能救。
			InputPlus.Core.CoreLog.Warn("[拖动半透明] 账本读取失败（文件保留，下次启动再试）："
				+ ex.GetType().Name + "：" + ex.Message);
			return done;
		}

		try
		{
			foreach (string raw in lines)
			{
				string line = (raw ?? string.Empty).Trim();
				if (line.Length == 0)
				{
					continue;   // 末尾空行 / 手工编辑留下的空行：不是错误，静默跳过
				}
				if (!TryParseLine(line, out nint hwnd, out uint pid, out bool wasLayered, out byte alphaBefore))
				{
					InputPlus.Core.CoreLog.Warn("[拖动半透明] 账本行格式不对，跳过：" + line);
					continue;
				}
				if (hwnd == nint.Zero || !Native.IsWindow(hwnd))
				{
					// 窗口已经关掉了：账本这一行的使命结束。正常情形，不记 Warn（不然每次启动都刷一条）。
					continue;
				}
				Native.GetWindowThreadProcessId(hwnd, out uint currentPid);
				if (currentPid != pid)
				{
					// HWND 被系统复用给了别的进程 —— 这条账已经不属于现在这个窗口了。
					InputPlus.Core.CoreLog.Warn("[拖动半透明] 跳过 0x" + hwnd.ToInt64().ToString("X")
						+ "：句柄已被进程 " + currentPid.ToString(CultureInfo.InvariantCulture)
						+ " 复用（账本记的是 " + pid.ToString(CultureInfo.InvariantCulture) + "）");
					continue;
				}
				try
				{
					// 与 DragOpacity.Restore 走同一个 RestoreWindow，只是 decision 从盘上重建。
					RestoreAction action = DragOpacity.PlanRestore(
						new OpacityDecision(true, wasLayered, alphaBefore, alphaBefore));
					// 报告里的"恢复前是多少"：读**还原之前**的真实 alpha（拖动中被压成 MoveTrans 那一档）。
					// 读不到就用账本里的原始值兜底 —— 报告宁可比实际模糊，不能瞎报。
					byte from = Native.GetLayeredWindowAttributes(hwnd, out _, out byte currentAlpha, out _)
						? currentAlpha : alphaBefore;
					DragOpacity.RestoreWindow(hwnd, action, alphaBefore);
					// To 就是账本里的 alphaBefore：StripLayered 那一支落到 255，
					// 而"本来 255"和"本不分层"两种情形的 alphaBefore 恰好也是 255，两边自洽。
					done.Add(new WindowService.OpacityRestore(hwnd, from, alphaBefore,
						AppRules.ProcessNameOf(hwnd), AppRules.TitleOf(hwnd)));
				}
				catch (Exception ex)
				{
					// 单个窗口失败不能中断整轮：剩下的还得救（WindowService 那边同一套约定）。
					InputPlus.Core.CoreLog.Warn("[拖动半透明] 恢复 0x" + hwnd.ToInt64().ToString("X")
						+ " 失败：" + ex.GetType().Name + "：" + ex.Message);
				}
			}
		}
		finally
		{
			// 读完整份就删 —— 包括"有的窗口已经关掉 / 句柄被复用"的情形：
			// 那几行再读一遍结论也一样，留着只会让报告每次都提它们。
			Delete();
		}
		return done;
	}

	/// <summary>拼一行账（纯函数，自检可以直接比对格式）。</summary>
	/// <param name="hwnd">窗口句柄。</param>
	/// <param name="pid">写账这一刻窗口所属进程 id。</param>
	/// <param name="wasLayered">动之前它自己就是分层窗口吗。</param>
	/// <param name="alphaBefore">动之前那一档 alpha。</param>
	internal static string FormatLine(nint hwnd, uint pid, bool wasLayered, byte alphaBefore)
	{
		return "0x" + hwnd.ToInt64().ToString("X", CultureInfo.InvariantCulture)
			+ ":" + pid.ToString(CultureInfo.InvariantCulture)
			+ ":" + (wasLayered ? "1" : "0")
			+ ":" + alphaBefore.ToString(CultureInfo.InvariantCulture);
	}

	/// <summary>
	/// 解析一行账（纯函数）。任何一处对不上就返回 false —— **不抛**，
	/// 调用方负责 Warn 并跳过（救援路径不许因为一行坏数据整份失败）。
	/// </summary>
	/// <param name="line">已经 Trim 过的一行。</param>
	/// <param name="hwnd">解析出的窗口句柄。</param>
	/// <param name="pid">解析出的进程 id。</param>
	/// <param name="wasLayered">解析出的"本来是不是分层窗口"。</param>
	/// <param name="alphaBefore">解析出的原始 alpha。</param>
	internal static bool TryParseLine(string line, out nint hwnd, out uint pid, out bool wasLayered, out byte alphaBefore)
	{
		hwnd = nint.Zero;
		pid = 0;
		wasLayered = false;
		alphaBefore = DragOpacity.Opaque;
		if (string.IsNullOrEmpty(line))
		{
			return false;
		}
		string[] parts = line.Split(':');
		if (parts.Length != 4)
		{
			return false;
		}
		string handle = parts[0].Trim();
		if (handle.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
		{
			handle = handle.Substring(2);
		}
		if (handle.Length == 0
			|| !long.TryParse(handle, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long handleValue)
			|| handleValue <= 0)
		{
			return false;
		}
		if (!uint.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out uint parsedPid))
		{
			return false;
		}
		string layered = parts[2].Trim();
		if (layered != "0" && layered != "1")
		{
			return false;
		}
		if (!byte.TryParse(parts[3].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out byte parsedAlpha))
		{
			return false;
		}
		hwnd = (nint)handleValue;
		pid = parsedPid;
		wasLayered = layered == "1";
		alphaBefore = parsedAlpha;
		return true;
	}
}
