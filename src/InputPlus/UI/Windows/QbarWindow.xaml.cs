using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Media3D;
using System.Windows.Resources;
using System.Windows.Threading;
using InputPlus.Core;
using InputPlus.Core.Icons;
using InputPlus.Core.Input;
using InputPlus.Core.Interop;
using InputPlus.Core.Localization;
using InputPlus.Core.Qbar;
using InputPlus.Core.Qbar.Search;
using InputPlus.Core.Settings;
using InputPlus.Core.Suggestions;
using InputPlus.Core.Text;
using InputPlus.Core.Windows;
using InputPlus.UI.Theme;
using Microsoft.Win32;

namespace InputPlus.UI.Windows;

public partial class QbarWindow : Window, IComponentConnector
{
	private struct AccentPolicy
	{
		public int AccentState;

		public int AccentFlags;

		public int GradientColor;

		public int AnimationId;
	}

	private struct WindowCompositionAttributeData
	{
		public int Attribute;

		public nint Data;

		public int SizeOfData;
	}

	private sealed class QbarItem : INotifyPropertyChanged
	{
		private ImageSource? _iconSource;

		private bool _hasIcon;

		private const int IconDip = 28;

		public IReadOnlyList<QbarTitleSegment> TitleSegments { get; }

		public QbarResult Result { get; }

		public string IconGlyph { get; }

		public string Badge { get; }

		public ImageSource? IconSource => _iconSource;

		public bool HasIcon => _hasIcon;

		public bool HasLetter { get; }

		public string Letter { get; } = "";

		public Brush LetterBrush { get; } = Brushes.Transparent;

		public string Title => Result.Title;

		public string Subtitle => Result.Subtitle;

		public event PropertyChangedEventHandler? PropertyChanged;

		public QbarItem(QbarResult result, bool showIcons = true)
		{
			Result = result;
			QbarChip chip = result.Chip;
			if (showIcons)
			{
				if (chip != null && chip.HasIcon)
				{
					SetIcon(chip.Icon);
				}
				else if (chip != null)
				{
					Letter = chip.Initial;
					LetterBrush = new SolidColorBrush(chip.Accent);
					HasLetter = true;
					TryResolveIcon(result);
				}
				else
				{
					TryResolveIcon(result);
				}
			}
			string text = result.Glyph;
			if (text == null)
			{
				text = result.Kind switch
				{
					QbarKind.Search => "\ue721", 
					QbarKind.Web => "\ue774", 
					QbarKind.Run => "\ue756", 
					QbarKind.Window => "\ue737", 
					QbarKind.Math => "\ue8ef", 
					QbarKind.Dictionary => "\ue82d", 
					QbarKind.Clipboard => "\ue77f", 
					QbarKind.File => "\ue8b7", 
					_ => "\ue756", 
				};
			}
			IconGlyph = text;
			Badge = ((result.Suggestion.Length > 0 && result.Badge.Length > 0) ? result.Badge : ((result.Kind == QbarKind.Command) ? result.Payload : result.KindLabel));
			TitleSegments = BuildTitleSegments(result);
		}

		private static IReadOnlyList<QbarTitleSegment> BuildTitleSegments(QbarResult result)
		{
			return QbarTitleHighlight.Segments(result.Title, result.Highlights);
		}

		private void TryResolveIcon(QbarResult result)
		{
			double num = UiDpiScale();
			int num2 = ShellIcons.PickPixels(28, num);
			List<string> list = IconCandidates(result);
			foreach (string item in list)
			{
				ImageSource imageSource = ShellIcons.TryGetCached(item, num2, num);
				if (imageSource != null)
				{
					SetIcon(imageSource);
					return;
				}
			}
			if (list.Count == 0)
			{
				WebFaviconFallback(result);
			}
			else
			{
				ResolveIconAsync(list, 0, num2, num, result);
			}
		}

		private void ResolveIconAsync(List<string> candidates, int index, int px, double dpi, QbarResult result)
		{
			if (index >= candidates.Count)
			{
				WebFaviconFallback(result);
				return;
			}
			ShellIcons.Request(candidates[index], px, dpi, (ImageSource? image) =>
			{
				if (image != null)
				{
					Application current = Application.Current;
					if (current != null)
					{
						((DispatcherObject)current).Dispatcher.BeginInvoke((Delegate)(Action)(() =>
						{
							SetIcon(image);
						}), Array.Empty<object>());
					}
				}
				else
				{
					ResolveIconAsync(candidates, index + 1, px, dpi, result);
				}
			});
		}

		private void WebFaviconFallback(QbarResult result)
		{
			if (result.Kind != QbarKind.Web || string.IsNullOrWhiteSpace(result.Payload))
			{
				return;
			}
			IconCache.LoadWebIconAsync(result.Payload, (ImageSource? image) =>
			{
				if (image != null)
				{
					Application current = Application.Current;
					if (current != null)
					{
						((DispatcherObject)current).Dispatcher.BeginInvoke((Delegate)(Action)(() =>
						{
							SetIcon(image);
						}), Array.Empty<object>());
					}
				}
			});
		}

		private static List<string> IconCandidates(QbarResult result)
		{
			List<string> list = new List<string>();
			AddCandidate(list, result.IconPath);
			string text = ShellIcons.NormalizePath(result.Payload);
			if (text.Length > 0)
			{
				if (result.Kind == QbarKind.File)
				{
					AddCandidate(list, text);
				}
				else if (result.Kind == QbarKind.Run)
				{
					AddCandidate(list, ShellIcons.ResolveFilesystemPath(text) ?? text);
				}
			}
			return list;
		}

		private static void AddCandidate(List<string> list, string? path)
		{
			string text = ShellIcons.NormalizePath(path);
			if (text.Length == 0)
			{
				return;
			}
			foreach (string item in list)
			{
				if (string.Equals(item, text, StringComparison.OrdinalIgnoreCase))
				{
					return;
				}
			}
			list.Add(text);
		}

		private static double UiDpiScale()
		{
			try
			{
				WindowCollection windowCollection = Application.Current?.Windows;
				if (windowCollection != null)
				{
					foreach (Window item in windowCollection)
					{
						if (item is QbarWindow { IsVisible: not false } qbarWindow)
						{
							return VisualTreeHelper.GetDpi(qbarWindow).DpiScaleX;
						}
					}
				}
			}
			catch
			{
			}
			return ShellIcons.SystemDpiScale();
		}

		private void SetIcon(ImageSource? icon)
		{
			if (icon != null)
			{
				_iconSource = icon;
				_hasIcon = true;
				PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("IconSource"));
				PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("HasIcon"));
			}
		}
	}

	private const string GlyphSample = "汉字Agqy";

	private readonly AppHost _host;

	private List<QbarItem> _items = new List<QbarItem>();

	private QbarChip? _chip;

	private bool _closing;

	private bool _suppressTextChanged;

	/// <summary>
	/// 本窗口是否已经打开过 <see cref="SnippetScope"/> 那道闸门（"片段展开由我负责"）。
	///
	/// 为什么要记一个 bool 而不是"打开就 Enter、关掉就 Exit"：
	/// `Open()` 会被重入（淡出动画还没播完用户又唤出一次，走 `ReopenFromFade`），
	/// 只靠 Enter 计数会多进一层、而 Hide 只退一层 —— 闸门永久卡在打开状态，
	/// 关掉面板之后**别处再也不会展开别名**，用户没有任何办法自己恢复。
	/// 有了这个 bool，进出永远成对（多调一次 Release 也不会把计数压负，见 SnippetScope.Exit）。
	/// </summary>
	private bool _snippetScopeHeld;

	/// <summary>
	/// 用户最近一次按下"分隔符空格"的时刻（<see cref="Environment.TickCount64"/> 毫秒，0 = 没有）。
	///
	/// 为什么记**时刻**而不是一个 bool 标志：现场实测（`CLP_QBTEXT=1`）这颗空格前后的事件顺序
	/// 完全不受我们控制 ——
	///   · 输入法组字时，`e.Key = ImeProcessed / e.ImeProcessedKey = Space`，
	///     而这时 `Input.Text` **已经**包含正在组字的字母；
	///   · 空格按下之后，控件里的文本会先回到"只有前缀"的样子再补全
	///     （日志：`…）。；ipdv`（空格按下）→ `…）。；` → `…）。；ipdv`），
	///     中间那一条不带触发词，判不出东西；
	///   · 提交那一下**不保证**产生一次 TextChanged。
	///
	/// ⚠ 别把"文本里偶尔多出来的那一个 `；`"当成输入法行为：那是**下一轮的 `;` 已经落进去了**
	/// （2026-12-03 复核：每轮之间的孤立空格 + 前缀字符都是下一轮打进来的，不是本轮空格变的）。
	/// 这条注释之前写错过一次，留着这句提醒免得下一个人再顺着错的前提去推。
	///
	/// 一个"读到就清掉"的 bool 在这种乱序里必然被某条早到的路径吃掉（实测就是这样：
	/// 明明置真了，5ms 后的 TextChanged 读到的却是 false）。换成"在最近 N 毫秒内按过分隔符"
	/// 之后，**任何一次**文本变化落在窗口里都能重新判一次，谁先谁后都无所谓。
	/// 时间窗过期自然失效，不需要谁负责清理。
	/// </summary>
	private long _snippetSeparatorAtMs;

	/// <summary>
	/// 这颗分隔符是不是"按下时输入法正在组字"（见 <see cref="_snippetSeparatorAtMs"/>）。
	///
	/// 为什么两种情形要分开定时间窗：组字时**主次会颠倒** —— 空格先到（`PreviewKeyDown`
	/// 立刻派发），输入法那边的组字串要等应用把界面线程腾出来才提交，实测能拖到 **2 秒**之后
	/// （日志：空格 41.473 时文本还只有 `；`，字母 43.484 才落进控件）。
	/// 不组字时空格是真落进 TextBox 的，几百毫秒足够，窗口开长了只会增加误触。
	/// </summary>
	private bool _snippetSeparatorViaIme;

	/// <summary>
	/// 最近一次"输入法**提交**组字"的时刻（0 = 本局还没提交过）。
	///
	/// ★ 2026-12-04 晚（T6）：这是全角触发符那条路的**唯一可靠信号**。
	///
	/// 病根：中文输入法下打 `；ipdv`，那颗空格被输入法拿去提交组字 —— 它从来不作为
	/// 字符落进控件。我们原本靠 <see cref="_snippetSeparatorAtMs"/>（`PreviewKeyDown`
	/// 里记的时间戳）来代表"用户刚按过分隔符"，但 TSF 输入法在组字状态下派发的
	/// <c>KeyEventArgs</c> 里 <c>Key</c> 常常已经是 <see cref="Key.ImeProcessed"/>、
	/// 而 <c>ImeProcessedKey</c> 拿不到真实键值 —— <see cref="IsSeparatorKey"/> 判不出来，
	/// 时间戳压根没记上，于是 `TextChanged` 里 `separatorPending` 恒为 false，
	/// 而文本尾部又没有空格（被输入法吃掉了），两条入口同时失效 → 别名不展开。
	///
	/// 现在换一个不依赖按键事件的信号：**组字结束 = 一次提交**。中文输入法里提交组字
	/// 的主动作就是空格（数字选词/回车提交的是汉字，尾巴上不会是一条 ASCII 触发词，
	/// 匹配器自然不会命中）。组字结束之后的那几次文本变化，一律按"有分隔符"再判一次。
	///
	/// 时间窗只开 600ms：正常提交到文本落进控件是个位数毫秒；开太长会让"刚打完一句
	/// 中文、紧接着用全角符号敲了一条触发词"在没有空格的情况下被展开。
	/// </summary>
	private long _snippetImeCommitAtMs;

	/// <summary>组字提交的宽限窗（毫秒），见 <see cref="_snippetImeCommitAtMs"/>。</summary>
	internal const int SnippetImeCommitWindowMs = 600;

	/// <summary>
	/// 这一次 TextInput 之前，输入法是不是**真的**在组字（`CompositionText` 非空）。
	///
	/// ★ 2026-12-11：`OnCompositionEnd` 挂的是 `TextCompositionManager` 的
	/// PreviewTextInput —— 而 WPF 对**普通键盘输入**也会派发这一串 Start/Update/TextInput
	/// 事件（只是 `CompositionText` 一直是空的）。于是"组字结束"这个语义根本不存在：
	/// 每敲一个字都会被当成一次"提交"，`_snippetImeCommitAtMs` 被刷新成"刚刚"，
	/// 后续 600ms 内所有 `TextChanged` 都按"有分隔符"判。
	///
	/// 现场（1.9.0，英文模式逐字输入 `;zzqd`）：
	/// <code>
	/// 13:49:09.025 文本=[;]     待分隔符=1     ← 第一个字就"有分隔符"了
	/// 13:49:09.245 文本=[;zzqd] 待分隔符=1 命中=;zzqd   → 立刻展开
	/// 13:49:09.602 [Qbar按键] 空格 … 文本=[SANDBOX-OK]  ← 用户按的空格多出来了
	/// </code>
	/// 后果三条，用户都能感知：**没按空格就展开**（违背 `ExpandOnSpace`）、
	/// 展开后**多一个空格**、以及再想接着打 `;zzqdx` 时触发词已经被替换掉了。
	/// </summary>
	private bool _imeHadComposition;

	/// <summary>
	/// 这一次组字**开始**的时刻（`Environment.TickCount64` 毫秒，0 = 当前没有在组字）。
	///
	/// ★ 2026-12-12 第二版：它**不参与判定**，只用于 `CLP_QBTEXT=1` 的日志（`跨时=Nms`）。
	/// 真机上"这个 IME 的 Start 到 End 到底隔多久"是判断"某类 TSF 输入法到底发了什么"
	/// 的直接证据，所以留着；但判据已经交给 <see cref="_imeKeySeenAtMs"/>（普通打字伪造不了），
	/// 别再把"跨了多久"当成提交证据 —— 那是拿时钟猜行为，换一台机器就可能翻。
	///
	/// `OnCompositionStart` 每次都重置，`OnCompositionEnd` 用完清 0，
	/// 免得下一次没有 Start 的 End 把上一次的旧时刻算成"差了十秒的组字"。
	/// </summary>
	private long _imeCompositionStartMs;

	/// <summary>
	/// "这一次提交还没在文本落定之后再判一次"的时刻（0 = 没有待办）。
	///
	/// 为什么光在 `OnCompositionEnd` 里判一次不够：那个回调挂的是
	/// `TextCompositionManager.AddPreviewTextInputHandler` —— **Preview，冒泡之前**，
	/// 这一刻 TextBox 可能还没把提交的字符写进 `Input.Text`（正常 IME 提交 `ipdv`
	/// 时，Preview 里看到的尾部只有那个 `；`）。所以那一次判定**天然会扑空**，
	/// 而扑空不能等于"这次机会丢了"：必须排一次"文本落定之后再判一次"。
	///
	/// 从头到尾**只有补判这一条路**会真的改 `Input.Text`：`OnCompositionEnd` 只记账 + 排队，
	/// 因为那个回调是 Preview 阶段、控件还在组字态，在那一刻整段改写文本有"提交把字母
	/// 再插一遍"的风险（真机上没法用 SendInput 复现 ⇒ 验不出来就等于没验）。
	///
	/// 补判的三重条件：组字已结束（`!_imeComposing`）+ 仍在
	/// <see cref="SnippetImeCommitWindowMs"/> 窗口内（复用 <see cref="TimestampFresh"/>）
	/// + 尾部严格命中一条完整触发词（判定仍交给
	/// <see cref="SnippetInlineExpand.TryApply"/>，这里不加新规则）。
	/// 展开**成功**时由 <see cref="TryExpandSnippetInPlace"/> 把这一位清 0 ——
	/// 同一次提交最多展开一次，绝不允许"补判展开一次、TextChanged 再展开一次"（正文贴两遍）。
	/// </summary>
	private long _snippetImePendingRecheckMs;

	/// <summary>
	/// 已经往 Dispatcher 队列里排了一次补判（同一次提交只排一次，见
	/// <see cref="ScheduleImeCommitRecheck"/>）。
	/// </summary>
	private bool _imeRecheckQueued;

	/// <summary>
	/// "最近一次按键是输入法接管的那一下"的时刻（`Environment.TickCount64` 毫秒，0 = 没有）。
	///
	/// 这是"这到底是不是一次真提交"的**第三条证据来源**（见 <see cref="IsRealImeCommit"/> 的 ③），
	/// 也是唯一一条**普通打字伪造不了**的：中文输入法接管时，所有键（含那颗被拿去提交组字的
	/// 空格）在 `PreviewKeyDown` 里都是 `e.Key == Key.ImeProcessed`
	/// （<see cref="IsSeparatorKey"/> 早就在处理这个分支了）；而英文逐字输入是普通的
	/// `Key.A` … `Key.OemSemicolon`，永远不带这个标记。
	///
	/// ⚠ 两个方向都必须记（<see cref="ImeKeyEvidenceAfter"/>）：
	///   · 是 ImeProcessed → 记"刚刚"；
	///   · **不是** ImeProcessed → 立刻清 0。
	/// 只记不清的后果很具体：用户刚提交完一段中文（证据还在 2 秒窗内），
	/// 紧接着切英文逐字敲 `;ipdv`，每个字符的 Start 都会看见那条**过期的**证据 ——
	/// 别名于是在触发词刚打完时就自己展开（v1.9.1 那条回归换个入口重放一遍）。
	/// </summary>
	private long _imeKeySeenAtMs;

	/// <summary>
	/// <see cref="_imeKeySeenAtMs"/> 的时间窗（毫秒）：
	/// 从"按下那颗被输入法接管的键"到 `OnCompositionEnd` 之间允许有多久。
	///
	/// 取 2000ms 的依据是现场实测：组字时空格先到（`PreviewKeyDown` 立刻派发），
	/// 输入法那边的组字串要等界面线程腾出来才提交，实测能拖到 **2 秒**之后
	/// （见 <see cref="_snippetSeparatorViaIme"/> 引的那份日志：空格 41.473 时文本还只有 `；`，
	/// 字母 43.484 才落进控件）。判据本身仍然严格（尾部必须是完整合法触发词），
	/// 窗口放宽带来的只是"晚一点才生效"，不是"更容易误触发"。
	/// </summary>
	internal const int SnippetImeKeyWindowMs = 2000;

	/// <summary>
	/// 一次按键之后 <see cref="_imeKeySeenAtMs"/> 该变成什么（纯函数，`--selftest` 钉住）。
	///
	/// 抽出来的唯一理由：**清 0 的那一半**是防回归的关键，而它最容易在下一次重构里被
	/// 顺手删掉（"这里只要记时间戳就行了吧"）。自检里"普通按键必须把证据清掉"那一格
	/// 会当场变红。
	/// </summary>
	internal static long ImeKeyEvidenceAfter(bool isImeProcessed, long nowMs)
		=> isImeProcessed ? nowMs : 0;

	/// <summary>
	/// 用户按下 Esc 的时刻（`Environment.TickCount64` 毫秒，0 = 这一局还没按过）。
	///
	/// 为什么要它：中文输入法里 **Esc 是"取消这次组字"**（候选框收掉、一个字符都不上屏）。
	/// 而有的 TSF 输入法取消时照样会走一遍 `CompositionEnd`，且 `TextComposition.Text`
	/// 是空的 —— 那形状和本次要修的 bug（"只发 Start/End、提交文本为空"）**一模一样**，
	/// 于是 <see cref="IsRealImeCommit"/> 会把它判成真提交：开出 600ms 提交窗、还排一次补判。
	/// 取消时文本一个字符都没变，补判面对的仍是**上一段**输入留下的尾巴；那条尾巴只要
	/// 刚好是一条合法触发词，"按 Esc 取消组字"就会变成"没按空格也展开"。
	///
	/// 记录点选 <see cref="OnWindowKeyDown"/>（窗口级 `PreviewKeyDown`：最早、最全，
	/// 而且不会像 <see cref="OnInputKeyDown"/> 那样被几十个早退分支吞掉；
	/// 组字中的 Esc 也常常被 TSF 直接吃掉、根本冒泡不到 TextBox）。
	/// 这一位**只做减法**：它只能把一次提交判成"不算提交"，永远造不出一次展开。
	/// </summary>
	private long _imeCancelAtMs;

	/// <summary>
	/// 这一次 `CompositionEnd` 是不是"用户刚按 Esc 取消了组字"（纯函数，`--selftest` 钉住）。
	///
	/// 复用 <see cref="TimestampFresh"/> + <see cref="SnippetImeCommitWindowMs"/> 的 600ms 窗：
	/// Esc 到 End 之间只隔一两次输入派发，600ms 已经宽到盖得住真机时序；再放大的唯一效果
	/// 是把"下一次真正紧跟着的提交"也误伤掉（那会让别名不展开，比 bug 本身更难查）。
	/// 时钟回拨（`age &lt; 0`）按"不算取消"处理 —— 与 `TimestampFresh` 的既有口径一致。
	/// </summary>
	internal static bool IsImeCommitCancelled(long cancelAtMs, long nowMs)
		=> TimestampFresh(cancelAtMs, nowMs, SnippetImeCommitWindowMs);

	/// <summary>
	/// 生产代码真正用的那一格判据：**没被 Esc 取消** 且 <see cref="IsRealImeCommit"/> 成立。
	///
	/// 为什么不把 `cancelled` 塞进 `IsRealImeCommit` 的参数表：
	/// 「这是不是一次真的组字提交」是**形状**判据（三条互相独立的证据），
	/// 「这次提交是不是被用户撤回了」是一次**外部事件**。混在一个签名里，以后谁都不敢
	/// 单独动其中一个。包在外层还有个直接好处：自检可以逐条钉住"取消时三条证据全部作废"。
	/// </summary>
	internal static bool ShouldTreatAsImeCommit(
		long cancelAtMs, long nowMs, bool hadComposition, int committedLength, bool imeKeyWhileComposing)
		=> !IsImeCommitCancelled(cancelAtMs, nowMs)
		   && IsRealImeCommit(hadComposition, committedLength, imeKeyWhileComposing);

	/// <summary>
	/// 这一次 TextInput 算不算"输入法真的提交了一次组字"（纯函数，自检逐格钉住）。
	///
	/// 判据由**三条互相独立**的证据组成，任一条成立就算提交，且每一条都不能被普通打字伪造：
	///   ① <paramref name="hadComposition"/>：`OnCompositionUpdate` 确实带来过非空
	///      CompositionText（中文输入法提交汉字/字母串就是这种，最硬）；
	///   ② <paramref name="committedLength"/> ≥ 2：一次按键送不出两个字；
	///   ③ <paramref name="imeKeyWhileComposing"/>：**组字态 + 最近按下的键带
	///      `Key.ImeProcessed` 标记**（见 <see cref="_imeKeySeenAtMs"/>）。普通打字的所有键
	///      都是普通键值，永远造不出这条证据。
	///
	/// ★ 2026-12-12（第六轮）：用户报的现场（Qbar 弹窗内、全角 `；` + 中文输入法打 `ipdv`
	/// 按空格不展开，而半角/英文模式是好的，日志里有 `[Qbar] 片段展开：;ipdv → 390 字`）
	/// 里，①②**同时落空**：有的 IME 只发 Start/End、不发 Update（组字内容从没报过），
	/// 提交事件的 `TextComposition.Text` 又是空的（字符早在组字期间就进了控件）。
	/// 于是 `realCommit=false` ⇒ 既不刷新 600ms 窗口、也不判展开；而提交前后 `Input.Text`
	/// 字符串没变，`TextChanged` 可能根本不触发 ⇒ 别名一次都不展开。③ 正是为这一格补的。
	///
	/// ⚠ 三条里**只有 ③ 允许依赖"最近发生过什么"**，不许把 ③ 换成"Start 过就算"
	/// （`OnCompositionStart` 对普通键盘输入也会派发；有些环境下连空 Update 都不来，
	/// 那样每一颗键都会被判成提交 —— 就是 v1.9.1 修掉的那条回归）。
	/// </summary>
	internal static bool IsRealImeCommit(
		bool hadComposition, int committedLength, bool imeKeyWhileComposing)
		=> hadComposition || committedLength >= 2 || imeKeyWhileComposing;

	/// <summary>
	/// 老的两参数形状（保留给既有用例，语义 = 1.9.1 的那两格，**不含** ③）。
	///
	/// 为什么留着而不是删掉：它是"去掉 ③ 之后判据会退化到什么样"的活标本 ——
	/// 自检里几条"这条输入无论如何都不算提交"的用例靠它表达得最清楚
	/// （等价于 `imeKeyWhileComposing: false`）。生产代码只用三参数那个。
	/// </summary>
	internal static bool IsRealImeCommit(bool hadComposition, int committedLength)
		=> IsRealImeCommit(hadComposition, committedLength, imeKeyWhileComposing: false);

	/// <summary>
	/// 一个"事件时刻戳"还在窗口内吗（纯函数，`--selftest` 逐条钉住）。
	///
	/// 抽出来是因为这条判据有三个容易写错的边界，而它们全都在**真实输入时序**里
	/// 出现过：时间戳为 0（本局还没发生过）、时钟回拨（`age &lt; 0`，此时宁可这次不展开）、
	/// 以及恰好等于窗口（算新鲜 —— 用户不会感觉到 1ms 的差别，但"边界到底算不算"
	/// 必须先定死，否则两个入口会给出不同答案）。
	/// </summary>
	internal static bool TimestampFresh(long atMs, long nowMs, int windowMs)
	{
		if (atMs == 0) return false;
		long age = nowMs - atMs;
		if (age < 0) return false;
		return age <= windowMs;
	}

	/// <summary>
	/// 刚刚有输入法提交过组字吗（见 <see cref="_snippetImeCommitAtMs"/>）。
	///
	/// 与 <see cref="SnippetSeparatorFresh"/> 是**互补**的两条路，任一条成立就按
	/// "分隔符还没落进控件"处理：前者管"按键事件抓得到空格"，后者管"抓不到"。
	/// </summary>
	private bool SnippetImeCommitFresh
	{
		get
		{
			return TimestampFresh(_snippetImeCommitAtMs, Environment.TickCount64, SnippetImeCommitWindowMs);
		}
	}

	/// <summary>
	/// 这颗分隔符还算"刚刚按下的"吗（见 <see cref="_snippetSeparatorAtMs"/>）。
	///
	/// 两个时间窗，理由见 <see cref="_snippetSeparatorViaIme"/>：
	///   · 不组字：800ms —— 用户打完触发词按空格，后面几十毫秒内就判完了；
	///   · 组字中：2500ms —— 必须能盖住"输入法把提交拖到两秒后"这种颠倒。
	///
	/// 无论哪个窗口，**判定本身仍然严格**（尾部必须是一条合法触发词 + 词边界），
	/// 所以窗口放宽带来的只是"晚一点才生效"，不是"更容易误触发"。
	/// </summary>
	private bool SnippetSeparatorFresh
	{
		get
		{
			return TimestampFresh(_snippetSeparatorAtMs, Environment.TickCount64,
				_snippetSeparatorViaIme ? 2500 : 800);
		}
	}

	private bool _imeApplied;

	private string _imeKey = "";

	private DateTime _imeAt = DateTime.MinValue;

	private int _imeRetry;

	/// <summary>这一局要的输入法目标态："en" / "zh" / ""（不干预）。</summary>
	private string _imeTarget = "";

	/// <summary>这一局已经按了几下 Shift（最多 3 下，之后停手）。</summary>
	private int _imeTaps;

	/// <summary>上一次写进日志的输入法说明（同一句只写一次）。</summary>
	private string _imeNote = "";

	private DispatcherTimer? _imeTimer;

	private DispatcherTimer? _imeVerify;

	private const int SuggestDebounceMs = 250;

	private readonly DispatcherTimer _suggestTimer;

	private CancellationTokenSource? _suggestCts;

	private int _suggestSeq;

	private bool _suggestVisible;

	private bool _dragging;

	private bool _dragMoved;

	private NativeMethods.POINT _dragCursor;

	private NativeMethods.RECT _dragWindowRect;

	private DispatcherTimer? _dragPoll;

	private const int VK_LBUTTON = 1;

	private const int VK_ESCAPE = 27;

	private QbarItem? _menuFile;

	private List<QbarItem> _menuReturnItems = new List<QbarItem>();

	private int _menuReturnIndex;

	private readonly Dictionary<string, Action> _menuActions = new Dictionary<string, Action>(StringComparer.Ordinal);

	private const int QueryDebounceMs = 45;

	private readonly DispatcherTimer _queryTimer;

	private int _querySeq;

	private bool _imeComposing;

	private bool _pendingQueryAfterComposition;

	private QbarFilter? _appliedFilter;

	private QbarSearchOutcome? _lastOutcome;

	private string _lastQueryText = "";

	private const string FooterDefaultText = "↑↓ 选择    Enter 执行    Tab 补全    Esc 关闭";

	/// <summary>
	/// 本窗口的句柄。**UI 线程写，鼠标钩子线程读**（OnGlobalMouseDown 判"点在面板外面"），
	/// 所以必须是 volatile —— 否则钩子线程可能一直读到 0，表现是"点外面关不掉面板"。
	/// 和 <see cref="_glassHwnd"/> 一个口径：后台线程只读缓存，不问 WPF 要句柄。
	/// </summary>
	private volatile nint _hwnd;

	private DispatcherTimer? _focusTimer;

	private int _focusTries;

	private DateTime _openedAt = DateTime.MinValue;

	private const int OpenGraceMs = 320;

	// ---- 点击面板外面就收起：自己养一颗钩子，不依赖 Engine ----
	/// <summary>
	/// Qbar 自己的鼠标钩子。
	///
	/// 为什么不只订阅 <c>_host.Engine.MouseDownEvent</c>：宿主模式（--hookhost）下
	/// 钩子在最小进程里，主进程的 Engine 根本没装钩子
	/// （AppHost: <c>Engine.Start(installHook: !hookHostReady)</c>）—— 订阅它等于订阅空气，
	/// 面板只剩 Deactivated 一条路，点到"不换前台"的地方或前台切换被权限挡住时就收不起来。
	/// 手势服务踩过同一个坑，见 KeyboardHook 的注释。
	/// </summary>
	private KeyboardHook? _outsideHook;

	/// <summary>前台兜底巡检：钩子被系统摘掉、前台切换没通知时靠它收面板。</summary>
	private DispatcherTimer? _outsideTimer;

	/// <summary>面板至少成为过一次前台；没成为过就不按"前台变了"收，免得抢前台失败时闪一下就没。</summary>
	private bool _wasForeground;

	private SolidColorBrush? _panelBrush;

	/// <summary>「液态磨砂」的原生玻璃层句柄（0 = 没启用/创建失败）。</summary>
	private IntPtr _glass;

	/// <summary>
	/// 玻璃层挂靠的那个窗口句柄。**只在 UI 线程写，渲染线程只读。**
	///
	/// 为什么要单独缓存一个 IntPtr：`new WindowInteropHelper(this).Handle` 的 getter
	/// 内部会 `VerifyAccess()` —— 它属于 DispatcherObject 的领地，从后台线程碰就抛
	/// `InvalidOperationException: 调用线程无法访问此对象`。
	/// 2026-11-30 现场（事件日志 1026 / CLR20r3）：
	/// `WindowInteropHelper.get_Handle() ← SyncGlassRectLocked() ← GlassLoop()`，
	/// 出图线程每 16ms 问一次窗口句柄，撞上窗口正在创建/重开的那一刻就抛，
	/// 裸 Thread 上没人接这个异常 → **整个进程当场消失**。
	/// 用户看到的是「调着参数软件自己重启了」；其实就是崩了。
	/// 缓存成 IntPtr 之后，渲染线程只碰 Win32，不碰任何 WPF 对象。
	/// </summary>
	private volatile IntPtr _glassHwnd;

	/// <summary>出图线程吞掉的异常次数（只用于限流写日志，不参与任何逻辑）。</summary>
	private int _glassLoopErrors;

	/* ---------- 界面线程 → 渲染线程的单向"意图"通道 ----------
	 *
	 * 原生层（Create/Attach/SetParams/SetVisible/SetRect/Render/Destroy）**不是线程安全的**，
	 * 所以历史上所有调用都塞在 _glassLock 里。问题是界面线程也在拿这把锁：
	 * 渲染线程一帧要抓屏 + 6+5 级 Kawase + 回读贴图（几毫秒到几十毫秒），
	 * 界面线程排队等它 —— 用户感受就是"唤起/收起/调磨砂参数时，啪一下卡住"。
	 *
	 * 现在的分工：
	 *   · 界面线程：只把**算好的数值**写进下面这些字段 + 置一个 volatile 标记，零锁、零原生调用；
	 *   · 渲染线程：每拍自己消费标记，所有原生调用都在它自己手里串行完成。
	 * 这样那把锁就退化成"渲染线程自己的互斥"，界面线程永远不会再等它。
	 */
	private volatile bool _glassParamsDirty;
	private volatile bool _glassWantVisible;
	private volatile bool _glassVisibleNow;

	/// <summary>
	/// 待应用的材质。界面线程**换引用**，渲染线程读 <c>[0]</c>。
	///
	/// 为什么包一层数组：<see cref="Core.Glass.LiquidGlass.MaterialDesc"/> 有 28 个 float，
	/// 直接赋值一个值类型字段不是原子的，渲染线程会读到"一半新一半旧"（抽半帧）。
	/// 换引用是原子的，旧数组在被 GC 回收前始终是完整一致的一份快照。
	/// </summary>
	private volatile Core.Glass.LiquidGlass.MaterialDesc[] _glassMat = new[]
	{
		new Core.Glass.LiquidGlass.MaterialDesc
		{
			Blur = 1f, RadiusPx = 12f, Saturation = 1f, Contrast = 1f,
			Brightness = 0.05f, Opacity = 1f, AdaptTh = 0.55f, AdaptW = 0.25f,
			LightX = -0.7826f, LightY = -0.6239f,
		},
	};

	/// <summary>
	/// 玻璃层的出图线程（**不是** DispatcherTimer）。
	///
	/// 为什么必须离开界面线程：一拍里要做"抓屏 → 6+5 级 Kawase → 合成 → 回读贴图"，
	/// 放 DispatcherTimer 上就等于占着 UI 线程干活，刷新率被界面拖到十几帧 ——
	/// 背后内容一动，玻璃要几十上百毫秒才跟上（2026-11-30 现场："有延迟"）。
	/// 现在独立线程跑到 60fps，界面线程完全不参与。
	/// </summary>
	private System.Threading.Thread? _glassThread;

	/// <summary>玻璃层是否该出图（收起时 false，线程继续挂着但不干活）。</summary>
	private volatile bool _glassRunning;

	// ---------------- T3：忙时只静音「液态波动」，不再整帧冻结 ----------------

	/// <summary>
	/// 鼠标停住多久算"不忙"（毫秒）。判据从「系统 idle」改成了「鼠标 idle」。
	///
	/// 改造前是 <c>InputSafety.SystemIdleMs &lt; 500</c> —— <c>GetLastInputInfo</c> 把**键盘**
	/// 也算进去，而"边打字边看面板"正是 Qbar 90% 的场景：那 500ms 里玻璃一帧都不出，
	/// 背后窗口一动（浏览器滚动、视频播放）面板就是一块过期背景。
	/// </summary>
	private const int GlassMouseIdleMs = 500;

	/// <summary>上一拍的光标位置（渲染线程独占）。</summary>
	private NativeMethods.POINT _glassLastCursor;

	/// <summary>光标最后一次移动的时刻（<see cref="System.Diagnostics.Stopwatch"/> 毫秒）。</summary>
	private long _glassMouseMovedAt;

	/// <summary>光标探针是否已经取过第一次（第一次只记位置，不判忙）。</summary>
	private bool _glassCursorPrimed;

	/// <summary>
	/// 液态波动当前是否被静音（T3）。**只在 <c>_glassLock</c> 内由渲染线程改**，
	/// <see cref="ApplyGlassParams"/> 的两个调用点（<see cref="EnsureGlass"/> 与出图循环）
	/// 都持着同一把锁，所以读它是安全的。
	///
	/// 为什么需要：原生侧 <c>lib.rs:1654</c> 的 <c>if gl.mat.mat4[1] &gt; 0.001</c>
	/// （<c>mat4[1]</c> 就是 LIQUID，托管侧恒喂 16.0）**每拍都把 <c>needs_compose</c> 置真**，
	/// 于是 <c>lib.rs:1628-1633</c> 那句"两样都没有就直接返回，CPU 接近 0"在默认配置下
	/// 根本不成立 —— 桌面静止时 compose+present 照样每拍跑。鼠标移动时真正贵的那半
	/// （整屏 CopyResource + 6+5 级 Kawase）已经被 <c>lib.rs:938</c> 的
	/// <c>LastPresentTime == 0</c> 挡掉了，剩下还在跑的就是这一份。
	///
	/// 忙时把它置 0：<c>needs_compose</c> 保持 false，<c>Render()</c> 直接 return 0，
	/// 一帧都不合成、不 UpdateLayeredWindow —— 而 <c>Render()</c> **仍然每拍调用**，
	/// 所以拖动面板时 <c>set_rect</c> 照样把玻璃跟着走（这是 2026-12-02 修过的回归）。
	/// </summary>
	private bool _glassLiquidMuted;

	/// <summary>
	/// 鼠标是否正在动（渲染线程调用）。
	///
	/// 为什么不用 <c>GetLastInputInfo</c>：它把键盘也算成"有人在操作"。
	/// 这里只比光标位置 —— 打字不改光标位置，所以打字不再冻结玻璃。
	/// 鼠标**按键**不移动时同样不算忙：玻璃不跟手，冻不冻没有区别。
	/// </summary>
	private bool GlassMouseBusy()
	{
		long now = System.Diagnostics.Stopwatch.GetTimestamp();
		if (!NativeMethods.GetCursorPos(out NativeMethods.POINT pt))
		{
			/* 取不到光标（锁屏 / 会话切换）就当不忙：宁可多出几帧，不能把玻璃冻死。 */
			_glassCursorPrimed = false;
			return false;
		}

		if (!_glassCursorPrimed)
		{
			_glassCursorPrimed = true;
			_glassLastCursor = pt;
			_glassMouseMovedAt = now;
			return false;
		}

		if (pt.X != _glassLastCursor.X || pt.Y != _glassLastCursor.Y)
		{
			_glassLastCursor = pt;
			_glassMouseMovedAt = now;
			return true;
		}

		long elapsedMs = (now - _glassMouseMovedAt) * 1000L / System.Diagnostics.Stopwatch.Frequency;
		return elapsedMs < GlassMouseIdleMs;
	}

	/// <summary>
	/// 出图线程的**退出条件**（架构 2.6）。
	///
	/// 为什么需要：改造前 `GlassLoop` 是 `while (true)`，线程一旦建起来就永远不结束，
	/// `_glassThread` 也从没有 Join / 置 null —— 整层撤掉（<see cref="StopGlass"/>）
	/// 之后那条线程仍然每秒醒 40 次直到进程退出。
	///
	/// 只在 <see cref="StopGlass"/> 里置真（整层撤掉 / 窗口真的被拆掉），
	/// **收起（<see cref="HideGlass"/>）不置** —— 收起只是"不出图"，线程留着按 1Hz 待命，
	/// 下次唤起不用重新建线程。
	/// </summary>
	private volatile bool _glassThreadExit;

	/// <summary>
	/// 唤醒出图线程的闸门（架构 2.6）。
	///
	/// 为什么不用裸 `Thread.Sleep`：收起分支要降到 1Hz，但 `StopGlass` 之后
	/// `Join` 不能白等满 1 秒（界面线程会在 `OnClosed` 里卡住）。
	/// 用事件等代替 Sleep，置退出位时顺手 Set 一下，线程立刻醒、立刻退出。
	/// </summary>
	private readonly System.Threading.ManualResetEventSlim _glassWake = new(false);

	/// <summary>
	/// 面板刚弹出时"必须画"的帧数（见 GlassLoop 里的冻结逻辑）。
	///
	/// 为什么需要：手一停才画的策略会在"刚唤起、用户正移动鼠标"的那一刻
	/// 一帧都不出 —— 玻璃窗口连第一帧都没有，面板就是空的。所以每次显示放行 3 帧。
	/// </summary>
	private int _glassWarmFrames;

	/// <summary>
	/// 这一次显示里，原生玻璃层**已经出过图**了吗（2026-12-04）。
	///
	/// 为什么需要它：唤起的那一刻是 `Show()` 先把 WPF 窗口呈现出去、原生玻璃层随后才出图，
	/// 两者之间有一个空窗（冷启动要建 D3D 设备 + 桌面复制会话，百来毫秒；热路径也要一帧）。
	/// 空窗里如果底板只有 1/255 的命中色，用户看到的就是"先一块**全透明**、只剩文字的样式，
	/// 随后才被玻璃盖住"。
	///
	/// 所以每次 <see cref="EnsureGlass"/> 把它清掉，底板先用和玻璃**同一个染色**顶住
	/// （见 <see cref="ApplyPanelTint"/>），玻璃真出图之后再换回 1/255 的命中色
	/// （见 <see cref="GlassLoop"/> 与 <see cref="OnGlassFirstFrame"/>）。
	/// 这样"首帧就是完整的"，而玻璃的观感逐字不变 —— 顶住的只是"染色 + 没有模糊"，
	/// 不是一块不透明白板。
	/// </summary>
	private volatile bool _glassFirstFrame;

	/// <summary>这一次显示里 <see cref="EnsureGlass"/> 被调用的时刻（TickCount64），只用来量首帧延迟。</summary>
	private long _glassShownAt;

	/// <summary>原生层不是线程安全的：设置矩形 / 参数 / 渲染 / 销毁 全走这把锁。</summary>
	private readonly object _glassLock = new();

	/// <summary>连续渲染失败次数：抓屏在锁屏/远程桌面下会失败，连续几次就整层退化成默认材质。</summary>
	private int _glassFailures;

	private string _styleStamp = "";

	private Color _panelColor;

	private const uint FrostTintAlpha = 64u;

	private const double FrostBaseAlpha = 0.7;

	private const int WcaAccentPolicy = 19;

	private const int AccentNormal = 0;

	private const int AccentAcrylicBlur = 4;

	private Func<int, bool>? _escInterceptor;

	private static Cursor? _grabOpenCursor;

	private static Cursor? _grabClosedCursor;

	private const string GlyphDictionary = "\ue82d";

	private static Cursor GrabOpenCursor => _grabOpenCursor ?? (_grabOpenCursor = LoadCursorAsset("Assets/cursors/grab-open.cur", Cursors.Hand));

	private static Cursor GrabClosedCursor => _grabClosedCursor ?? (_grabClosedCursor = LoadCursorAsset("Assets/cursors/grab-closed.cur", Cursors.SizeAll));

	private static bool IsDown(int vk)
	{
		return (NativeMethods.GetAsyncKeyState(vk) & 0x8000) != 0;
	}

	private void ApplyPanelClip(Size size)
	{
		//IL_002b: Unknown result type (might be due to invalid IL or missing references)
		//IL_002c: Unknown result type (might be due to invalid IL or missing references)
		if (!(size.Width <= 0.0) && !(size.Height <= 0.0))
		{
			Panel.Clip = new RectangleGeometry(new Rect(size), 8.0, 8.0);
		}
	}

	public QbarWindow(AppHost host) : this(host, false)
	{
	}

	/// <param name="layered">
	/// 「液态磨砂」主题必须走分层窗口（WPF 的 <c>AllowsTransparency</c>）：面板底板要真的透，
	/// 才能看见下面那层原生玻璃；而系统亚克力（默认主题）要求**非**分层窗口。
	/// 两者互斥，所以由创建方按当前主题决定 —— AppHost.EnsureQbar 里就是这么传的，
	/// 用户切主题时窗口会被重建一次（关闭 → 下次唤出按新参数新建）。
	/// </param>
	public QbarWindow(AppHost host, bool layered)
	{
		_host = host;
		InitializeComponent();
		if (layered)
		{
			/* 必须赶在窗口句柄创建之前设：WPF 在 Show() 时才建 HWND，
			 * 之后再改这个属性会抛 InvalidOperationException。 */
			AllowsTransparency = true;
			Background = System.Windows.Media.Brushes.Transparent;
		}
		//IL_013d: Unknown result type (might be due to invalid IL or missing references)
		//IL_0148: Unknown result type (might be due to invalid IL or missing references)
		//IL_014d: Unknown result type (might be due to invalid IL or missing references)
		//IL_0163: Expected Obj, but got Unknown
		//IL_017b: Unknown result type (might be due to invalid IL or missing references)
		//IL_0180: Unknown result type (might be due to invalid IL or missing references)
		//IL_0193: Expected Obj, but got Unknown
		Deactivated += OnDeactivated;
		Activated += (object? _, EventArgs _) =>
		{
			FocusInputNow();
			/* ★ 2026-12-03：闸门必须**跟着激活状态**走，不能只挂在 `Open()` 上。
			 *
			 * 现场（`artifacts/qbar-snippet/lead2.txt`）：面板打开 1.8 秒后失活一次
			 * （前台→ inputplus.exe，自己另一个窗口），`OnDeactivated` 走 `HideQbar`
			 * → `ReleaseSnippetScope()`；但那一刻正在播 90ms 淡出动画（`_closing == true`），
			 * `HideQbar` 在 `if (!IsVisible || _closing) return;` 处**提前返回、窗口没隐藏**。
			 * 随后用户把面板点回来（`SetForegroundWindow`），**不经过 `Open()`**，
			 * 于是闸门再也没重新打开 —— 引擎和就地展开两条路同时生效，
			 * 日志里就是多出来的那一跳 `片段展开：;ipdv → 390 字，删除 5/5 字`，
			 * 用户看到的是正文被展开两遍（390 → 780）。
			 *
			 * `HoldSnippetScope()` 自己带 `_snippetScopeHeld` 幂等保护，而 `Activated`
			 * 在面板每次回到前台都会触发（包括抢前台重试成功那一次），
			 * 多调一次没有代价 —— 这是"闸门挂在可见性/激活状态上"该有的兜底。 */
			HoldSnippetScope();
		};
		/* 与上面 `Activated → HoldSnippetScope()` **配对的那一半**：窗口真的不可见了就放手。
		 *
		 * 为什么必须补这一行（否则上面那行会造出一个新的"闸门卡住"）：`HideQbar` 的淡出是
		 * 90ms 的动画，`_closing == true` 期间窗口**仍然可见、仍然能被点回来**。
		 * 于是存在这条路径：
		 *   ① 失活 → `HideQbar` → `ReleaseSnippetScope()` + 开始淡出（窗口还看得见）；
		 *   ② 用户在淡出播完之前把面板点回来 → `Activated` → `HoldSnippetScope()`（闸门又开）；
		 *   ③ 淡出的 `Completed` 到点，仍然 `Hide()` —— 窗口隐藏了，可闸门刚从第 ② 步被打开。
		 * 结果：面板已经不在，闸门却开着，引擎在**所有程序**里都不再展开别名，
		 * 而用户没有任何办法自己恢复（重启才行）。这比"多展开一次"严重得多。
		 *
		 * 判据用 `IsVisible` 而不是"Hide 那几行代码"：谁把窗口弄没了都算（淡出完成、
		 * 主题重建、被系统隐藏），一处覆盖全部。`ReleaseSnippetScope` 幂等，
		 * 与 `HideQbar` 里那次重复调用没有代价。 */
		IsVisibleChanged += (object? _, DependencyPropertyChangedEventArgs e) =>
		{
			if (e.NewValue is false)
			{
				ReleaseSnippetScope();
			}
		};
		PreviewKeyDown += OnWindowKeyDown;
		Results.SelectionChanged += (object _, SelectionChangedEventArgs _) =>
		{
			UpdateHint();
			SyncSuggestionSelection();
		};
		if (_host.Suggestions != null)
		{
			_host.Suggestions.Changed += OnSuggestionsChanged;
		}
		Panel.PreviewMouseLeftButtonDown += OnPanelMouseDown;
		Panel.PreviewMouseMove += OnPanelMouseMove;
		Panel.SizeChanged += (object _, SizeChangedEventArgs e) =>
		{
			//IL_0002: Unknown result type (might be due to invalid IL or missing references)
			ApplyPanelClip(e.NewSize);
		};
		ApplyPanelClip(Panel.RenderSize);

		/* ★ 2026-12-03：容器生成完之后**再补一次行配色**。
		 *
		 * `ApplyRowPalette()` 是靠遍历 `Results` 里**已经实例化**的 TextBlock 来上色的
		 * （按字号挑三档前景色）。而 `Results` 开了虚拟化
		 * （`VirtualizationMode=Recycling` + `ScrollUnit=Pixel`）：`ApplyResults` 里
		 * 那次调用发生时容器常常一个都还没生成，等于什么都没染 —— 行就用回
		 * DataTemplate 上的默认前景色。这正好解释"刚弹出来 UI 不对、一打字就正常"：
		 * 打字会重新走一次 ApplyResults，那时容器已经在了。
		 *
		 * 挂 StatusChanged 之后，每次容器（重新）生成都会再染一遍，
		 * 滚动、换页、改窗口高度这些"回收再生成"的路径也一并覆盖。 */
		Results.ItemContainerGenerator.StatusChanged += (object? _, EventArgs __) =>
		{
			if (Results.ItemContainerGenerator.Status != GeneratorStatus.ContainersGenerated) return;
			try { ApplyRowPalette(); }
			catch (Exception ex) { CoreLog.Swallow(ex, "行配色（容器生成后）"); }
		};
		/* 液态磨砂那一层**故意不订阅** LocationChanged / SizeChanged。
		 *
		 * 原来这里是 `LocationChanged += (_, _) => SyncGlassRect();`，
		 * 而 SyncGlassRect 会 `lock (_glassLock)` 去推原生矩形 ——
		 * 那把锁正被渲染线程持着做抓屏+模糊，于是 UI 线程每次移动/改高度都排队等它：
		 * 现场感受就是"调一下参数，界面无端卡一下"。
		 *
		 * 渲染线程本来就每 16ms 自己重新 GetWindowRect（见 GlassLoop 里的注释），
		 * 事件这条线纯属重复，而且是最贵的那条。删掉它，玻璃照样跟手，界面不再等锁。 */
		_suggestTimer = new DispatcherTimer
		{
			Interval = TimeSpan.FromMilliseconds(250L)
		};
		_suggestTimer.Tick += OnSuggestTimerTick;
		_queryTimer = new DispatcherTimer
		{
			Interval = TimeSpan.FromMilliseconds(45L)
		};
		_queryTimer.Tick += OnQueryTimerTick;
		TextCompositionManager.AddPreviewTextInputStartHandler((DependencyObject)(object)Input, OnCompositionStart);
		TextCompositionManager.AddPreviewTextInputUpdateHandler((DependencyObject)(object)Input, OnCompositionUpdate);
		TextCompositionManager.AddPreviewTextInputHandler((DependencyObject)(object)Input, OnCompositionEnd);
		ApplyStyle();

		/* ★ T5：登记进弱引用表，主题变化时才找得到这个窗口（见 OnAppThemeChanged）。 */
		lock (_liveWindows)
		{
			_liveWindows.Add(new WeakReference<QbarWindow>(this));
		}
	}

	private void FocusInputNow()
	{
		try
		{
			if (!IsActive)
			{
				Activate();
			}
			Focus();
			Keyboard.Focus(Input);
			Input.CaretIndex = Input.Text.Length;
			if (!_imeApplied && IsActive)
			{
				_imeApplied = ApplyImePreference();
				if (!_imeApplied)
				{
					QueueImePreference(180);
				}
			}
		}
		catch
		{
		}
	}

	private bool ApplyImePreference()
	{
		try
		{
			/* ★ v1.7.63：这两个开关改成「先读状态 → 该按才按 → 按完回读」。
			 *
			 * v1.7.60~62 的写法是「开面板就无条件按一下 Shift，按过就记成已完成」。
			 * 2026-12-01 18:00 的现场日志里两个坑同时出现：
			 *   ① 面板刚 Show 出来那一刻还不是前台窗口，`[注入#3] shift↓ shift↑`
			 *      落到了用户上一个程序身上 —— 人家的输入法被切走，面板自己还是中文；
			 *   ② 按过就把 `_imeShiftedEnglish` 置真，之后再也不会重试，
			 *      于是「勾了等于没勾」，两个开关看上去全失效。
			 *
			 * 现在的规则：
			 *   · 面板不是前台窗口 → 一按都不按（等抢到焦点再来，见 FocusInputNow 的重试）；
			 *   · 先读回真实中/英态（ImeSwitch.Read），已经对上了就收工，**不重复按**；
			 *   · 对不上才按一下 Shift，然后排队回读；最多按 3 次，之后停手并写清日志。
			 */
			bool wantEnglish = _host.Settings.Qbar.SwitchToEnglishOnOpen && _chip == null;
			bool wantChinese = !wantEnglish && _chip != null && _host.Settings.Qbar.SwitchBackOnEngine;
			if (!wantEnglish && !wantChinese)
			{
				/* 两个开关都没管这条路径：不碰输入法。 */
				_imeTarget = "";
				_imeTaps = 0;
				_imeKey = "keep";
				_imeAt = DateTime.UtcNow;
				return true;
			}

			string target = wantEnglish ? "en" : "zh";
			if (!string.Equals(_imeTarget, target, StringComparison.Ordinal))
			{
				/* 换目标（开面板 / 认出引擎 / 去掉标签）＝一局新的，重按次数清零。 */
				_imeTarget = target;
				_imeTaps = 0;
			}

			IntPtr panel = ImePanelHandle();
			if (panel == IntPtr.Zero || !WindowService.ForegroundIs(panel))
			{
				/* 这一按只会按到别人身上 —— 宁可等，也不乱切用户的输入法。 */
				NoteIme("面板还不是前台窗口，先不按 Shift（拿到焦点再按）");
				return false;
			}

			Core.Input.ImeSwitch.State state = Core.Input.ImeSwitch.Read(panel);
			bool reached = wantEnglish
				? state == Core.Input.ImeSwitch.State.English
				: state == Core.Input.ImeSwitch.State.Chinese;
			if (reached)
			{
				_imeKey = target;
				_imeAt = DateTime.UtcNow;
				_imeTaps = 0;
				return true;
			}

			/* 刚按过就是一个「回读窗口」：输入法切态是异步的，这一瞬间读到的还是老值，
			 * 连着按会在中/英之间来回抖。定时器排队回读时也走这一道，
			 * 所以这里**没有**「强制跳过等待」的旁路。 */
			if (_imeKey == target && (DateTime.UtcNow - _imeAt).TotalMilliseconds < 220.0)
			{
				return false;
			}

			if (state == Core.Input.ImeSwitch.State.Unknown && _imeTaps >= 1)
			{
				/* 读不到（TSF 输入法没有 IMM 上下文）：按一次就收手 —— 回读不可靠就没法核对，
				 * 再按只会在中/英之间瞎抖。 */
				NoteIme("读不到输入法状态（TSF），已按过一次 Shift，不再重按");
				_imeKey = target;
				_imeAt = DateTime.UtcNow;
				return true;
			}

			if (_imeTaps >= 3)
			{
				NoteIme($"按了 3 次 Shift 还是没切到{(wantEnglish ? "英文" : "中文")}（回读={Core.Input.ImeSwitch.Describe(state)}），停手");
				_imeKey = target;
				_imeAt = DateTime.UtcNow;
				return true;
			}

			InputMethod.SetIsInputMethodEnabled((DependencyObject)(object)Input, value: true);
			if (!Core.Input.ImeSwitch.TapShift())
			{
				/* 一个事件都没发出去（启动静默期 / 注入被挡）：这次不算数 ——
				 * 不占「最多按 3 次」的额度，也不记「刚按过」的回读窗口，
				 * 让排队重试隔一会儿再来。否则开面板正好撞上程序刚启动那两秒，
				 * 这个开关就整局失效了（2026-12-01 现场：注入=False ×3 之后停手）。 */
				CoreLog.Info("[Qbar] 输入法：这一次没发出去（静默期 / 注入失败），稍后重试");
				return false;
			}
			_imeTaps++;
			_imeKey = target;
			_imeAt = DateTime.UtcNow;
			CoreLog.Info($"[Qbar] 按 Shift → {(wantEnglish ? "英文" : "中文")}（第 {_imeTaps} 次，按前={Core.Input.ImeSwitch.Describe(state)}）");
			return false;   /* 交给排队回读（120ms 后按真实状态判成败） */
		}
		catch (Exception ex)
		{
			CoreLog.Swallow(ex, "切换输入法");
			return false;
		}
	}

	/// <summary>面板窗口句柄 —— 输入法的 IMM 上下文挂在这个窗口上。</summary>
	private IntPtr ImePanelHandle()
	{
		try
		{
			if (_hwnd != IntPtr.Zero)
			{
				return _hwnd;
			}
			_hwnd = new WindowInteropHelper(this).Handle;
			return _hwnd;
		}
		catch
		{
			return IntPtr.Zero;
		}
	}

	/// <summary>同一句输入法说明只写一次日志（抢焦点期间会连着重试好几次）。</summary>
	private void NoteIme(string note)
	{
		if (string.Equals(_imeNote, note, StringComparison.Ordinal))
		{
			return;
		}
		_imeNote = note;
		CoreLog.Info("[Qbar] " + note);
	}

	private void QueueImePreference(int delayMs = 140)	{
		_imeRetry = 0;
		StartImeTimer(delayMs);
	}

	private void StartImeTimer(int delayMs)
	{
		//IL_0013: Unknown result type (might be due to invalid IL or missing references)
		//IL_0018: Unknown result type (might be due to invalid IL or missing references)
		//IL_0031: Expected Obj, but got Unknown
		DispatcherTimer? imeTimer = _imeTimer;
		if (imeTimer != null)
		{
			imeTimer.Stop();
		}
		_imeTimer = new DispatcherTimer((DispatcherPriority)5)
		{
			Interval = TimeSpan.FromMilliseconds(Math.Max(30, delayMs))
		};
		_imeTimer.Tick += (object? _, EventArgs _) =>
		{
			DispatcherTimer? imeTimer2 = _imeTimer;
			if (imeTimer2 != null)
			{
				imeTimer2.Stop();
			}
			if (IsVisible)
			{
				_imeApplied = ApplyImePreference();
				/* 重试 10 次（≈2.6s）：要能扛过 AppHost 那 2 秒注入静默期 ——
			 * 用户在开机后立刻按热键唤出面板时，第一次注入一定被静默期吃掉。 */
			if (!_imeApplied && _imeRetry++ < 10)
				{
					StartImeTimer(250);
				}
				else if (_imeApplied)
				{
					ScheduleImeVerify();
				}
			}
		};
		_imeTimer.Start();
	}

	private void ScheduleImeVerify()
	{
		//IL_0013: Unknown result type (might be due to invalid IL or missing references)
		//IL_0018: Unknown result type (might be due to invalid IL or missing references)
		//IL_002e: Expected Obj, but got Unknown
		DispatcherTimer? imeVerify = _imeVerify;
		if (imeVerify != null)
		{
			imeVerify.Stop();
		}
		_imeVerify = new DispatcherTimer((DispatcherPriority)4)
		{
			Interval = TimeSpan.FromMilliseconds(700L)
		};
		_imeVerify.Tick += (object? _, EventArgs _) =>
		{
			DispatcherTimer? imeVerify2 = _imeVerify;
			if (imeVerify2 != null)
			{
				imeVerify2.Stop();
			}
			if (IsVisible)
			{
				_imeApplied = ApplyImePreference();
			}
		};
		_imeVerify.Start();
	}

	/// <summary>
	/// 打开后再补一次"抢前台"（延迟到 <paramref name="delayMs"/> 之后）。
	///
	/// 现场：面板打开约半秒后前台被抢走（打字那一刻 `GetForegroundWindow()` 已经是
	/// explorer.exe），按键全进了桌面。主重试循环 20×20ms ≈ 400ms 就停，来不及。
	/// 只在"还开着但前台不是它"时动手，抢到就不再抢。
	/// </summary>
	private void ScheduleRefocus(int delayMs)
	{
		/* 必须在**后台线程**上跑：现场那次抢前台失败，正是因为 UI 线程被
		 * "启动同步（本地备份 + WebDAV 上传）"占着，DispatcherTimer 一次都没滴答。
		 * 后台线程只管 Win32 抢前台，不碰 UI。 */
		try
		{
			var th = new System.Threading.Thread(() =>
			{
				try
				{
					for (int i = 0; i < 20; i++)
					{
						System.Threading.Thread.Sleep(200);
						if (_closing) return;
						nint h = _hwnd;
						if (h == IntPtr.Zero) return;
						if (WindowService.ForegroundIs(h)) return;
						WindowService.ForceForeground(h, allowUnlockTimeout: true);
						if (WindowService.ForegroundIs(h))
						{
							CoreLog.Info($"Qbar：后台复抢前台成功（{(i + 1) * 200}ms）");
							return;
						}
					}
					CoreLog.Warn("Qbar：后台复抢前台 4 秒未成功（前台锁定 / 权限更高的窗口占着）");
				}
				catch (Exception ex) { CoreLog.Swallow(ex, "Qbar 后台复抢前台"); }
			});
			th.IsBackground = true;
			th.Name = "Qbar.Refocus";
			th.Start();
		}
		catch (Exception ex) { CoreLog.Swallow(ex, "Qbar 复抢调度"); }
	}

	private void BeginForceFocus()
	{		//IL_005b: Unknown result type (might be due to invalid IL or missing references)
		//IL_0060: Unknown result type (might be due to invalid IL or missing references)
		//IL_0073: Expected Obj, but got Unknown
		try
		{
			_hwnd = new WindowInteropHelper(this).Handle;
		}
		catch
		{
			_hwnd = IntPtr.Zero;
		}
		Topmost = true;
		FocusInputNow();
		if (_hwnd == IntPtr.Zero || !WindowService.ForegroundIs(_hwnd))
		{
			_focusTries = 0;
			if (_focusTimer == null)
			{
				_focusTimer = new DispatcherTimer((DispatcherPriority)10)
				{
					Interval = TimeSpan.FromMilliseconds(20L)
				};
			}
			_focusTimer.Tick -= OnFocusTick;
			_focusTimer.Tick += OnFocusTick;
			_focusTimer.Start();
		}
	}

	private void OnFocusTick(object? sender, EventArgs e)
	{
		if (!IsVisible || _closing)
		{
			StopFocusTimer();
			return;
		}
		if (_hwnd == IntPtr.Zero)
		{
			try
			{
				_hwnd = new WindowInteropHelper(this).Handle;
			}
			catch
			{
			}
		}
		if (_hwnd != IntPtr.Zero && WindowService.ForegroundIs(_hwnd))
		{
			FocusInputNow();
			StopFocusTimer();
			return;
		}
		/* ★ 2026-12-03 现场：20 次 × 20ms ≈ 400ms 的窗口太短。
		 *
		 * 用户在**启动同步**（本地备份 + WebDAV 上传，UI 线程被占）那一刻唤出 Qbar，
		 * 定时器整个 400ms 都挤不进去，前台被桌面拿走 —— 之后用户打的字全进桌面，
		 * 搜索框一个字都收不到，看着就是"别名完全不触发"。
		 * 拉到 200 次（≈4 秒）：同步一放开就补抢，抢到就停（`ForegroundIs` 那条早退）。 */
		if (++_focusTries > 200)
		{
			StopFocusTimer();
			CoreLog.Warn("Qbar 抢前台失败（前台锁定或被权限更高的程序占着），已放弃");
			return;
		}
		bool allowUnlockTimeout = _focusTries >= 6;
		if (_hwnd != IntPtr.Zero)
		{
			WindowService.ForceForeground(_hwnd, allowUnlockTimeout);
		}
		FocusInputNow();
	}

	private void StopFocusTimer()
	{
		try
		{
			DispatcherTimer? focusTimer = _focusTimer;
			if (focusTimer != null)
			{
				focusTimer.Stop();
			}
			if (_focusTimer != null)
			{
				_focusTimer.Tick -= OnFocusTick;
			}
		}
		catch
		{
		}
	}

	private void OnDeactivated(object? sender, EventArgs e)
	{
		/* ★ 2026-12-03 诊断：面板刚打开就被抢前台时，这里能直接说出"被谁抢的"。
		 * 现场 21:02 那一次，打字时前台已经是 explorer.exe，但日志里没有任何线索
		 * 指向是哪一步丢的 —— 加这一行，下次现场一看就知道。 */
		try
		{
			nint fg = NativeMethods.GetForegroundWindow();
			CoreLog.Info($"Qbar 失活：{(int)(DateTime.Now - _openedAt).TotalMilliseconds}ms，" +
						 $"前台→ {InputPlus.Core.Windows.ForegroundWatcher.ProcessNameOf(fg)}");
		}
		catch (Exception ex) { CoreLog.Swallow(ex, "Qbar 失活诊断"); }
		if (ShouldHideOnDeactivate((int)(DateTime.Now - _openedAt).TotalMilliseconds))
		{
			HideQbar();
		}
	}

	internal static bool ShouldHideOnDeactivate(int elapsedMs)
	{
		return elapsedMs >= 320;
	}

	private void StartOutsideWatch()
	{
		_wasForeground = false;

		/* 自己的钩子：只在**本进程没有引擎钩子**时才需要（宿主模式）。
		 *
		 * ★ 2026-12-03：钩子在引擎本进程（提权 / 宿主起不来）时不再另起一条。
		 * 引擎那条钩子本来就发 `MouseDownEvent`（下面那行订阅），再装一条
		 * mouse-only 低级钩子只是多一条回调线程 —— 现场排查时它和
		 * "键盘钩子静默失联"同一时刻出现（Qbar 一开，`installed=True` 但事件数
		 * 不再增长）；对照实验里关掉它之后 Qbar 的别名整条链路
		 * （缓冲→命中→回删→注入）跑通过。少一条全局钩子，就少一个可能把输入链
		 * 拽停的地方；真正的兜底是 Raw Input + 补喂（见 AppHost.CheckHookTraffic）。 */
		_outsideHook ??= new KeyboardHook();
		_outsideHook.MouseDownEvent -= OnGlobalMouseDown;
		_outsideHook.MouseDownEvent += OnGlobalMouseDown;
		if (_host.Engine.HookDelegatedToHost && !_outsideHook.IsRunning)
		{
			try
			{
				_outsideHook.Start(mouseOnly: true);
			}
			catch (Exception ex)
			{
				CoreLog.Swallow(ex, "Qbar 外部点击钩子");
			}
		}

		/* 拿不到宿主 READY 时主进程自己会装钩子，这条顺带留着；
		 * 两边都回调也没关系 —— HideQbar 自己是幂等的。 */
		_host.Engine.MouseDownEvent -= OnGlobalMouseDown;
		_host.Engine.MouseDownEvent += OnGlobalMouseDown;

		/* 兜底：前台一旦不是面板自己、又属于别的进程，直接收。
		 * 覆盖"钩子被系统摘掉"和"点击没换前台但前台确实丢了"这两种情况。 */
		_outsideTimer ??= new DispatcherTimer(DispatcherPriority.Background)
		{
			Interval = TimeSpan.FromMilliseconds(120L)
		};
		_outsideTimer.Tick -= OnOutsideTick;
		_outsideTimer.Tick += OnOutsideTick;
		_outsideTimer.Start();
	}

	private void StopOutsideWatch()
	{
		_host.Engine.MouseDownEvent -= OnGlobalMouseDown;
		if (_outsideHook != null)
		{
			_outsideHook.MouseDownEvent -= OnGlobalMouseDown;
		}
		DispatcherTimer? outsideTimer = _outsideTimer;
		if (outsideTimer != null)
		{
			outsideTimer.Stop();
			outsideTimer.Tick -= OnOutsideTick;
		}
	}

	/// <summary>前台兜底巡检：只在面板可见时跑，命中即收。</summary>
	private void OnOutsideTick(object? sender, EventArgs e)
	{
		if (!IsVisible || _closing)
		{
			return;
		}
		if (_hwnd == IntPtr.Zero)
		{
			try
			{
				_hwnd = new WindowInteropHelper(this).Handle;
			}
			catch
			{
				return;
			}
		}
		if (WindowService.ForegroundIs(_hwnd))
		{
			_wasForeground = true;
			return;
		}
		if (!_wasForeground)
		{
			return;
		}
		if ((DateTime.Now - _openedAt).TotalMilliseconds < (double)OpenGraceMs)
		{
			return;
		}
		IntPtr foregroundWindow = NativeMethods.GetForegroundWindow();
		if (foregroundWindow != IntPtr.Zero)
		{
			NativeMethods.GetWindowThreadProcessId(foregroundWindow, out uint lpdwProcessId);
			if (lpdwProcessId == NativeMethods.GetCurrentProcessId())
			{
				return;
			}
		}
		HideQbar();
	}

	private void OnGlobalMouseDown(int x, int y, int mouseMessage)
	{
		if (_hwnd == IntPtr.Zero)
		{
			return;
		}
		nint num = NativeMethods.WindowFromPoint(new NativeMethods.POINT
		{
			X = x,
			Y = y
		});
		if (num != IntPtr.Zero)
		{
			NativeMethods.GetWindowThreadProcessId(num, out var lpdwProcessId);
			if (lpdwProcessId == NativeMethods.GetCurrentProcessId())
			{
				return;
			}
		}
		if (NativeMethods.GetWindowRect(_hwnd, out var lpRect) && IsOutsidePanel(x, y, lpRect.Left, lpRect.Top, lpRect.Right, lpRect.Bottom) && !((DateTime.Now - _openedAt).TotalMilliseconds < 320.0))
		{
			((DispatcherObject)this).Dispatcher.BeginInvoke((Delegate)new Action(HideQbar), Array.Empty<object>());
		}
	}

	internal static bool IsOutsidePanel(int x, int y, int left, int top, int right, int bottom)
	{
		if (x >= left && x < right && y >= top)
		{
			return y >= bottom;
		}
		return true;
	}

	private static bool IsLightColor(Color c)
	{
		return (0.2126 * (double)(int)c.R + 0.7152 * (double)(int)c.G + 0.0722 * (double)(int)c.B) / 255.0 > 0.55;
	}

	private static Color Mix(Color a, Color b, double t)
	{
		return Color.FromRgb((byte)((double)(int)a.R + (double)(b.R - a.R) * t), (byte)((double)(int)a.G + (double)(b.G - a.G) * t), (byte)((double)(int)a.B + (double)(b.B - a.B) * t));
	}

	private static double RelativeLuminance(Color c)
	{
		return 0.2126 * Ch(c.R) + 0.7152 * Ch(c.G) + 0.0722 * Ch(c.B);
		static double Ch(byte v)
		{
			double num = (double)(int)v / 255.0;
			if (!(num <= 0.03928))
			{
				return Math.Pow((num + 0.055) / 1.055, 2.4);
			}
			return num / 12.92;
		}
	}

	internal static double Contrast(Color a, Color b)
	{
		double val = RelativeLuminance(a);
		double val2 = RelativeLuminance(b);
		return (Math.Max(val, val2) + 0.05) / (Math.Min(val, val2) + 0.05);
	}

	internal static Color BestTextOn(Color background)
	{
		Color white = Colors.White;
		Color black = Colors.Black;
		if (!(Contrast(white, background) >= Contrast(black, background)))
		{
			return black;
		}
		return white;
	}

	internal static Color Overlay(Color baseColor, Color veil, double alpha)
	{
		return Mix(baseColor, veil, alpha);
	}

	internal static Color PrimaryOn(Color panel)
	{
		if (!IsLightColor(panel))
		{
			return Colors.White;
		}
		return Color.FromRgb(22, 26, 35);
	}

	// ---------------- T1：前景色板与玻璃外观的**同源判据** ----------------

	/// <summary>
	/// 液态磨砂下强制走浅色外观时的玻璃亮度（`MaterialDesc.Brightness`）。
	///
	/// 为什么不是参考实现的 0.34：liquidDX11 是全屏 ImGui demo，玻璃后面永远是它自己画的
	/// 深色 UI，"浅色雾 + 深字"天然成立。Input-Plus 把同一套材质搬到一个**背后内容完全
	/// 不可控**的桌面浮层上 —— 背后是纯黑壁纸时，0.34 的亮度只能把玻璃抬到 `#7B7C7F`，
	/// 主文字 `#161A23` 只剩 4.17:1。
	///
	/// 0.55 是按 <c>shaders.rs:388-408</c> 的色彩段逐步手算出来的最小可行值（0.51 就够，
	/// 留 0.04 余量）：背后纯黑 + 面板最暗角 + 颗粒取负时玻璃为 `#9FA0A2`，
	/// 主文字 6.65:1；把玻璃模型整体压暗 15%（模型与真机的误差带）仍剩 4.91:1。
	/// 代价是背后亮于约 `#505050` 的内容会被推到纯白玻璃上，磨砂层次变浅 —— 这是
	/// "可读性优先"的取舍，深色主题的观感由侧栏/设置页承担，Qbar 面板不必跟着变深。
	/// </summary>
	private const float LiquidLightBrightness = 0.55f;

	/// <summary>
	/// 液态磨砂下强制浅色外观时的**染色不透明度下限**。
	///
	/// 用户把「染色浓度」拖到 0 时玻璃就是"纯模糊桌面 + 亮度下限"，背后纯黑时只有
	/// `#727272`（主文字 3.62:1）。0.30 把它抬回 `#9FA0A2`。出厂值是 31（`AppSettings.cs:1342`），
	/// 所以默认配置**不受影响**，只有把滑杆拖到 30 以下才会被钳住。
	///
	/// ⚠ 已知取舍：滑杆 0–30 这一段不再有视觉变化。理由是"浅色雾 + 深字"这套组合在
	/// 染色低于 30 时**不可能**在最坏的深色桌面上保住可读性，而可读性不能交给用户去赌。
	/// </summary>
	private const float LiquidLightMinTint = 0.30f;

	/// <summary>
	/// 液态磨砂下的前景三档色（强制浅色外观专用）。
	///
	/// **判据是 AA 正文 4.5:1，不是 UI 组件 3:1。** 这三档承载的是真实可读文字：
	/// `QbarWindow.xaml:114` Badge / `:147` FooterHint（「↑↓ 选择 Enter 执行 Tab 补全
	/// Esc 关闭」）/ `:148` FacetText，FontSize 都是 **10.5**。WPF 的 `FontSize` 单位是
	/// px(DIP) 不是 pt，10.5px = **7.875pt**，远低于 WCAG 大字门槛（18pt / 14pt bold）
	/// → 属正文小字。FooterHint 是操作提示文字，**不是 UI 组件**，别再套错档位。
	///
	/// 判据基准是**最坏玻璃 `#9FA0A2`**（`LiquidLightBrightness = 0.55f` 就是为了把
	/// 背后纯黑时的玻璃从 `#727272` 抬到它），不是白玻璃。玻璃底色在 `#9FA0A2`–`#FFFFFF`
	/// 之间随背后内容浮动，白玻璃那一档只是上限。
	///
	/// 三档在三个背景上的实测对比度（WCAG 公式 `(亮+0.05)/(暗+0.05)`，自算）：
	///
	/// | 档位 | 色值 | on 最坏 `#9FA0A2` | on 压暗15% `#87888A` | on 白 | L |
	/// |---|---|---|---|---|---|
	/// | 主 | `#161A23` | **6.6528** ✅ | 4.9072 | 17.4109 | 0.010307 |
	/// | 次 | `#262B36` | **5.4173** ✅ | 3.9959 | 14.1774 | 0.024062 |
	/// | 三 | `#313844` | **4.5087** ✅ | 3.3257 | 11.7995 | 0.038987 |
	///
	/// 「压暗 15%」的**口径**：sRGB **编码值**线性 ×0.85，得 `#87888A`。
	/// 不是线性光空间 ×0.85（那样得 `#949596`）。两个算法差很多 ——
	/// 对旧三级 `#474E5F` 分别是 2.3460 与 2.7740，不写清口径以后没人能复算。
	/// 它是"模型与真机的误差带"：玻璃模型整体偏暗 15% 时仍要站得住。
	///
	/// 旧值（v1.7.96）为什么不达标：次级 `#2E3442` / 三级 `#474E5F` 在最坏玻璃上是
	/// 4.7592 / **3.1805** —— 三级过不了 4.5:1，压暗 15% 那一档更是只有 **2.3460**，
	/// 连 3:1 都不过。出厂浅色面板的三级 `#A8B0BF` 更极端（白玻璃 2.18:1 / 暗玻璃 1.20:1），
	/// 两者都过不了，必须整体换深一档。
	///
	/// 三级 `#313844` 是过线所需的**最小改动**（R 通道减 1）：最坏玻璃上要 ≥4.5:1 时
	/// 前景 L 必须 ≤ **0.039158**，`#323844` 的 L = 0.039238 超 +0.000080（比值 4.4960，
	/// 四舍五入成 4.50 会造成达标假象），`#313844` 的 L = 0.038987 余 -0.000171。
	///
	/// 亮度台阶 0.0103 / 0.0241 / 0.0390（步长 0.0138 / 0.0149，均 > 0.0100 视觉分辨门槛），
	/// 在白玻璃上仍分得出层次。主色 `#161A23` **不动** —— 它 6.6528 已过 T1 的 5.5 验收线
	/// （5.5:1 只约束主文字；次/三级按 AA 正文 4.5:1 判）。
	/// </summary>
	private static readonly Color LiquidPrimary = Color.FromRgb(0x16, 0x1A, 0x23);
	private static readonly Color LiquidSecondary = Color.FromRgb(0x26, 0x2B, 0x36);
	private static readonly Color LiquidTertiary = Color.FromRgb(0x31, 0x38, 0x44);

	// ---------------- T5：深色主题下"深色雾 + 浅字"那一套 ----------------

	/// <summary>
	/// 液态磨砂 + **深色外观**时的前景三档色（<see cref="LiquidPrimary"/> 的镜像）。
	///
	/// 为什么不能沿用浅色那三档：那三档是**深字**（`#161A23` / `#262B36` / `#313844`），
	/// 压在深色玻璃 `#62666E` 上只有 3.02 / 2.46 / **2.05**:1 —— 正文 4.5:1 一条都过不了。
	/// 深色一侧必须整体翻成浅字。
	///
	/// 判据仍是 **AA 正文 4.5:1**（理由同浅色那三档：FontSize 10.5px = 7.875pt 属正文小字，
	/// 不是 UI 组件），基准是**最坏玻璃** —— 深色一侧的"最坏"是背后**纯白**桌面
	/// （浅色一侧的"最坏"是纯黑，方向相反，别搞混）。
	///
	/// 三档在最坏玻璃 `#62666E`（L = 0.132019，见 <see cref="LiquidDarkMinTint"/> 的手算）
	/// 上的实测对比度：
	///
	/// | 档位 | 色值 | L | on 最坏 `#62666E` |
	/// |---|---|---|---|
	/// | 主 | `#FFFFFF` | 1.000000 | **5.769** ✅（T1 主文字线 5.5） |
	/// | 次 | `#EEF1F6` | 0.877474 | **5.100** ✅ |
	/// | 三 | `#E0E4EA` | 0.792900 | **4.631** ✅ |
	///
	/// ⚠ 三档之间的亮度台阶只有 0.123 / 0.085（比浅色那三档的 0.014 大得多），
	/// 因为**白是天花板**：深色一侧没有"再亮一档"的空间，层次只能靠压暗拉开。
	/// 三级 `#E0E4EA` 是过 4.5:1 所能取的最暗值（再暗一档到 `#D8DDE5` 就只剩 4.41:1）。
	/// </summary>
	private static readonly Color LiquidDarkPrimary = Colors.White;
	private static readonly Color LiquidDarkSecondary = Color.FromRgb(0xEE, 0xF1, 0xF6);
	private static readonly Color LiquidDarkTertiary = Color.FromRgb(0xE0, 0xE4, 0xEA);

	/// <summary>
	/// 液态磨砂 + **深色外观**时的**染色不透明度下限**（<see cref="LiquidLightMinTint"/> 的镜像）。
	///
	/// 浅色一侧的最坏情况是"背后纯黑桌面把玻璃压到 `#727272`，深字看不见"；
	/// 深色一侧正好相反：**背后纯白桌面把玻璃抬亮，浅字看不见**。
	/// 所以这里必须给染色一个下限，把玻璃按回深色区。
	///
	/// 手算（染色取出厂深色面板 `#20252F`，与浅色一侧同样逐步照着色器走一遍）：
	///
	///   ① 色彩段（`shaders.rs:390-393`）纯白桌面：`B = (1-0.5)×1.04 + 0.5 + 0.05 = 1.07`。
	///      0.05 是 Regular/Thin 档的 `Brightness`（`LiquidPresets.cs:52/61`）；
	///      Thick 是 0.04 → 1.06，比它更暗，所以 1.07 就是上界。
	///   ② 染色合成（`:399`）：`glass = 1.07×(1-a) + tint×a`。
	///   ③ 面板朝光侧 `+0.025`（`:404` litfield 的 `(1-0.5)×0.05`）、
	///      颗粒 `+0.0072`（`:408`，`0.5×0.012×0.3×4.0`）→ **之后**再加 `+0.0325`
	///      （顺序必须写在染色之后：先加再染会被染色按比例吃掉，算出来的下限偏小）。
	///
	///   解 `a`：三级字 `#E0E4EA` 要 ≥4.5:1 → 复合色 L 必须 ≤ **0.13731**。
	///     a = 0.74 → 复合 `#676B72`，L = 0.145355，三级只有 **4.32:1** ❌
	///     a = 0.75 → 复合 `#656970`，L = 0.138428，三级 **4.47:1** ❌（差 0.03）
	///     a = 0.76 → 复合 `#62666E`，L = 0.132019，三级 **4.63:1** ✅
	///               同一块玻璃上主字白 5.77:1 ✅、次字 5.10:1 ✅
	///   所以 0.76 是**最小可行值**，两级验收线（主 ≥5.5 / 次三级 ≥4.5）同时满足。
	///
	/// 为什么不是"亮度也往下压"（像浅色一侧把亮度抬到 0.55 那样对称）：
	/// 往下压能让同一个上限用更小的染色达到，但 `Brightness < 0` 会把**深色桌面**上的
	/// `(0-0.5)×1.04+0.5 = -0.02` 直接钳到 0 —— 玻璃变成纯黑板，磨砂彻底看不见了。
	/// 染色的方向是对的（只压亮端、保留暗端的桌面透出），所以深色一侧只动染色、不动亮度。
	///
	/// ⚠ 已知取舍（与浅色一侧同性质，只是区间更大）：深色主题下「染色浓度」滑杆
	/// 0–76 这一段不再有视觉变化。理由是白字压白玻璃在数学上无解，
	/// 可读性不能交给用户去赌。出厂值 31 → 深色下会被钳到 76。
	/// </summary>
	private const float LiquidDarkMinTint = 0.76f;

	/// <summary>
	/// 「最坏玻璃」模型的两段常量，**只给 <see cref="MinDarkTintFor"/> 用**。
	///
	/// <see cref="DarkWorstUnveiled"/> = 纯白桌面过完色彩段、**还没染色**时的值（见手算第 ① 步）；
	/// <see cref="DarkWorstPostBump"/> = 染色之后再叠的 litfield + 颗粒（第 ③ 步）。
	/// 两个数都取"往亮处偏"的那一档，所以是**保守**上界：真机上玻璃只会更暗。
	/// </summary>
	private const double DarkWorstUnveiled = 1.07;
	private const double DarkWorstPostBump = 0.0325;

	/// <summary>
	/// 按**实际染色色**反解最小不透明度：让 <paramref name="textColor"/> 压在最坏玻璃上
	/// 仍有 <paramref name="target"/> 的对比度。
	///
	/// 为什么不能只用 <see cref="LiquidDarkMinTint"/> 一个常量：那个数是对**出厂**深色面板
	/// `#20252F` 算的。用户把面板底色改成更浅的深灰（比如设置页的 `#3A3F4B`）时，
	/// 同样 0.76 的染色合成出来的玻璃更亮，白字会掉到 4.3:1 —— 常量兜不住。
	/// 这里按真实染色重解一遍，只在**比常量更严**时才生效（`ResolveGlassLook` 取两者较大）。
	///
	/// 单调性：染色比"未染色的最坏玻璃"暗时，a 越大复合色越暗、白字对比度越高 →
	/// 可以二分。染色本身就比玻璃亮（用户把面板色设成近白）时直接返回 0，交给浅色那一支。
	/// </summary>
	internal static float MinDarkTintFor(Color textColor, Color tint, double target)
	{
		/* 与 shaders.rs:399 同式：glass = lerp(B, tint, a)，逐通道钳到 [0,1]。 */
		static Color Composite(double a, Color t)
		{
			static byte Ch(double v) => (byte)Math.Round(Math.Clamp(v, 0.0, 1.0) * 255.0);
			double unveil = DarkWorstUnveiled * (1.0 - a);
			return Color.FromRgb(
				Ch(unveil + t.R / 255.0 * a + DarkWorstPostBump),
				Ch(unveil + t.G / 255.0 * a + DarkWorstPostBump),
				Ch(unveil + t.B / 255.0 * a + DarkWorstPostBump));
		}

		if (Contrast(textColor, Composite(0.0, tint)) >= target) return 0f;   // 不染色就够
		if (Contrast(textColor, Composite(1.0, tint)) < target) return 1f;    // 染满也不够（染色太亮）

		double lo = 0.0;
		double hi = 1.0;
		for (int i = 0; i < 24; i++)
		{
			double mid = (lo + hi) / 2.0;
			if (Contrast(textColor, Composite(mid, tint)) >= target) hi = mid;
			else lo = mid;
		}
		return (float)hi;
	}

	/// <summary>
	/// 玻璃外观的**纯数值快照**（染色 RGB / 亮度 / 染色不透明度）。
	///
	/// 抽成 record 是为了让自检能直接验"深色该给什么、浅色该给什么"，
	/// 不用真开一个分层窗口去读 <c>MaterialDesc</c>（那要 D3D 设备）。
	/// </summary>
	internal readonly record struct GlassLook(float TintR, float TintG, float TintB, float Brightness, float TintOpacity);

	/// <summary>
	/// 把"浅色/深色 + 面板色 + 档位亮度 + 用户滑杆"算成一份玻璃外观。**纯函数，无副作用。**
	///
	/// 浅色一支与 T1 逐字一致（0.95/0.96/0.99 近白雾 + 0.55 亮度 + 0.30 下限），一个数都没动。
	/// 深色一支是 T5 新增：染色 = 面板主色（不再强写近白）、亮度 = 档位原值、
	/// 不透明度下限 = max(常量, 按真实染色反解) —— 见 <see cref="LiquidDarkMinTint"/>。
	/// </summary>
	internal static GlassLook ResolveGlassLook(bool lightAppearance, Color panel, float presetBrightness, int userTintPercent)
	{
		if (lightAppearance)
		{
			return new GlassLook(
				0.95f, 0.96f, 0.99f,
				LiquidLightBrightness,
				(float)Math.Clamp(userTintPercent / 100.0, LiquidLightMinTint, 1.0));
		}

		float floor = Math.Max(LiquidDarkMinTint, MinDarkTintFor(LiquidDarkTertiary, panel, 4.5));
		return new GlassLook(
			panel.R / 255f, panel.G / 255f, panel.B / 255f,
			Math.Clamp(presetBrightness, 0f, 1f),
			(float)Math.Clamp(userTintPercent / 100.0, floor, 1.0));
	}

	/// <summary>
	/// 前景色板走"浅底深字"还是"深底白字"—— **全工程唯一判据**（T1）。
	///
	/// 改造前这个判断散在三个地方各判一次：`ApplyForegroundPalette` 判 `IsLightColor(panelColor)`、
	/// `ApplyRowPalette` 自己又算一遍面板色再判、`RequestGlassParams` 判 `IsLightColor(tint)`。
	/// 前两处决定字色、第三处决定玻璃染色，**判据不同源**就会出现"字色按 A 判、玻璃按 B 判"
	/// —— T1 的 1.71:1 就是这么来的：字色按深色面板选了白字，玻璃却按 69% 的实时桌面合成了浅灰。
	///
	/// ★ T5（本轮）：液态磨砂**不再**一律返回 true。
	/// 原来那行 `if (LiquidMaterial) return true;` 把"浅色雾 + 深字"写死成唯一解，
	/// 后果是深色主题下面板永远近白玻璃 + 深字，和整个深色界面反着来 ——
	/// 用户报的"液态磨砂不跟随浅色/深色主题"就是它。
	///
	/// 现在**四种材质共用同一条判据**：只看面板主色。而面板主色在 `auto` 时就是主题的
	/// `Brush.SurfaceAlt`（深色 `#20252F` / 浅色 `#F5F8FC`，见 `Theme/Dark.xaml:8` 与
	/// `Theme/Light.xaml:8`；`Theme/Theme.*.xaml` 只是把这两份 merge 进来），
	/// 所以主题一变它自动跟着变，不需要在这里再读一次 `ThemeManager` ——
	/// 多一个判据就多一处能走岔的地方（T1 的教训）。
	///
	/// ★ T6（2026-12-04 晚）：液态一支的面板主色现在**无条件**取主题（见
	/// <see cref="PanelColorForTheme"/>）。老配置里残留的固定 <c>PanelColor</c>
	/// 不再影响液态外观 —— 否则浅色主题下仍会被那个深色字段判成"深色雾"。
	///
	/// 为什么这样不会回到 1.71:1：那次事故的根子是"字色与玻璃各判一次、判据不同源"。
	/// 现在深色一支由 <see cref="ResolveGlassLook"/> **同步**给出深色染色与不透明度下限，
	/// 玻璃的亮端被 <see cref="LiquidDarkMinTint"/> 按住，不再是"69% 实时桌面"。
	///
	/// ⚠ 谁要改这里，先看 `SelfTest.Qbar` 的「液态磨砂 · 深浅跟主题」那一节：
	/// 深/浅两侧的染色与前景色是**配对**的，单独改任一侧都会掉到 4.5:1 以下。
	/// </summary>
	private bool LightForeground => IsLightColor(_panelColor);

	/// <summary>自检用：把 <see cref="LightForeground"/> 的判据拿出来直接问一个面板色。</summary>
	internal static bool LightForegroundForTest(Color panelColor) => IsLightColor(panelColor);

	/// <summary>
	/// 面板底色的**纯计算**：液态磨砂只认主题，其余材质才看配置里的 <c>PanelColor</c>。
	///
	/// 为什么液态这一支必须无视 <c>PanelColor</c>（T6，2026-12-04）：
	/// 那个字段是"实心面板"时代的遗留项，设置页里早就没有它的入口（只有
	/// <c>QbarSettingsView</c> 的"恢复默认"会把它写回 <c>auto</c>）。老配置里凡是
	/// 存过一个固定深色（例如 <c>#1C1F27</c>）的，切到浅色主题后
	/// <c>IsLightColor(_panelColor)</c> 仍然判成"深色外观" —— 液态玻璃恒为深色雾，
	/// 这就是"液态磨砂不跟着系统日间/夜间变"剩下的那一半原因。
	///
	/// 液态的语义是"一层材质"，材质的明暗理应由主题决定；用户真要调色，
	/// 用的是「染色浓度 / 材质档位」这一组**还在界面上**的旋钮，不是这个死字段。
	/// 非液态继续尊重老配置（有些用户的浅色/深色面板就是靠它固定的）。
	///
	/// 抽成 static 纯函数是为了自检能直接喂两套主题色，不必真开一个分层窗口。
	/// </summary>
	internal static Color PanelColorForTheme(bool liquid, string? configured, Color themeSurface, Color fallback)
	{
		if (liquid) return themeSurface;
		if (string.IsNullOrWhiteSpace(configured)
			|| configured.Equals("auto", StringComparison.OrdinalIgnoreCase))
			return themeSurface;
		try
		{
			return (Color)ColorConverter.ConvertFromString(configured);
		}
		catch
		{
			/* 配置被改坏：退回主题色，而不是某个写死的深色 —— 后者在浅色主题下
			 * 会让整个面板反过来（正是这一条要修的病）。 */
			return themeSurface == Colors.Transparent ? fallback : themeSurface;
		}
	}

	/// <summary>
	/// 面板底色（`auto` 或液态时跟主题走）。三处调用点原先各写一遍同样的表达式，
	/// 现在收在这里，避免以后改一处漏两处。
	/// </summary>
	private Color ResolvePanelColor()
		=> PanelColorForTheme(LiquidMaterial, _host.Settings.Qbar.PanelColor,
			ThemePanelColor(), Color.FromRgb(0x1C, 0x1F, 0x27));

	/// <summary>
	/// 前景色板。液态磨砂走 <see cref="LiquidPrimary"/> 那一套，其余按面板色选。
	/// </summary>
	/// <param name="Primary">主文字（<c>Brush.OverlayText</c>）。</param>
	/// <param name="Secondary">次级文字（<c>Brush.OverlayTextSecondary</c>）。</param>
	/// <param name="Chip">标签关闭钮 / 输入框右侧提示，介于次级与三级之间。</param>
	/// <param name="Tertiary">三级文字（<c>Brush.OverlayTextTertiary</c>：底部操作提示、徽章）。</param>
	/// <param name="RowTertiary">
	/// 结果行里最小字号那一档。<b>非液态下它与 <see cref="Tertiary"/> 不同值</b>
	/// （浅底 <c>#8A93A6</c> / 深底 <c>#7F8DA8</c>，见 <c>ApplyRowPalette</c> 改造前），
	/// 液态下两者合并 —— 玻璃底色会浮动，再分一档最坏就掉到 3:1 以下。
	/// </param>
	/// <param name="Veil">半透明遮罩的基色（浅底用黑、深底用白）。</param>
	private readonly record struct ForegroundPalette(
		Color Primary, Color Secondary, Color Chip, Color Tertiary, Color RowTertiary, Color Veil);

	/// <summary>当前生效的前景色板。**T1 之后这是色板唯一的来源**。</summary>
	private ForegroundPalette CurrentForeground
	{
		get
		{
			bool light = LightForeground;

			if (LiquidMaterial)
			{
				/* ★ T5：液态磨砂也分深浅两套。
				 * 深色一支不能用浅色那三档深字（压在深玻璃上不到 1.3:1），
				 * 遮罩基色也跟着翻（深玻璃上用黑遮罩等于看不见）。 */
				return light
					? new ForegroundPalette(
						LiquidPrimary, LiquidSecondary, LiquidSecondary,
						LiquidTertiary, LiquidTertiary, Colors.Black)
					: new ForegroundPalette(
						LiquidDarkPrimary, LiquidDarkSecondary, LiquidDarkSecondary,
						LiquidDarkTertiary, LiquidDarkTertiary, Colors.White);
			}

			return new ForegroundPalette(
				PrimaryOn(_panelColor),
				light ? Color.FromRgb(91, 100, 120) : Color.FromRgb(201, 214, 236),
				light ? Color.FromRgb(138, 147, 166) : Color.FromRgb(159, 176, 204),
				light ? Color.FromRgb(168, 176, 191) : Color.FromRgb(127, 141, 168),
				light ? Color.FromRgb(138, 147, 166) : Color.FromRgb(127, 141, 168),
				light ? Colors.Black : Colors.White);
		}
	}

	private void ApplyForegroundPalette(Color panelColor)
	{
		/* ★ T1：判据统一走 LightForeground / CurrentForeground，不再自己判 IsLightColor(panelColor)。
		 * 参数 panelColor 保留是为了不改动调用点签名；真正生效的是 _panelColor + 液态开关。 */
		ForegroundPalette pal = CurrentForeground;
		SolidColorBrush solidColorBrush = Frozen(pal.Primary);
		SolidColorBrush solidColorBrush2 = Frozen(pal.Secondary);
		SolidColorBrush foreground = Frozen(pal.Chip);
		SolidColorBrush value = Frozen(pal.Tertiary);
		Color color = pal.Veil;
		SolidColorBrush background = Frozen(Color.FromArgb(15, color.R, color.G, color.B));
		SolidColorBrush background2 = Frozen(Color.FromArgb(26, color.R, color.G, color.B));
		SolidColorBrush background3 = Frozen(Color.FromArgb(34, color.R, color.G, color.B));
		SolidColorBrush borderBrush = Frozen(Color.FromArgb(51, color.R, color.G, color.B));
		ModeIcon.Foreground = solidColorBrush2;
		Input.Foreground = solidColorBrush;
		Input.CaretBrush = solidColorBrush;
		ChipLabel.Foreground = solidColorBrush;
		ChipClose.Foreground = foreground;
		ChipBox.Background = background3;
		ChipBox.BorderBrush = borderBrush;
		ChipInitialBox.Background = background3;
		ChipInitial.Foreground = Frozen(BestTextOn(_chip?.Accent ?? Colors.SteelBlue));
		HintText.Foreground = foreground;
		if (ModeIcon.Parent is Border border)
		{
			border.Background = background3;
		}
		Resources["Brush.OverlayText"] = solidColorBrush;
		Resources["Brush.OverlayTextSecondary"] = solidColorBrush2;
		Resources["Brush.OverlayTextTertiary"] = value;
		/* 1.7.110：行状态只用底色表达，左侧强调条已删（用户 2026-12-08：那根竖线
		 * "没有必要，不能加深美观，相反会让人不舒服"）。所以这里原来给两条竖线
		 * 按玻璃明暗挑颜色的那套覆盖也一并删掉 —— 底色本身是半透明的，跟玻璃走，
		 * 不需要窗口级换色。 */
		ModeIcon.Foreground = solidColorBrush2;
		Input.Foreground = solidColorBrush;
		ChipLabel.Foreground = solidColorBrush;
		ChipClose.Foreground = foreground;
		HintText.Foreground = foreground;
		foreach (Border item in FindAll<Border>((DependencyObject)(object)this))
		{
			double topLeft = item.CornerRadius.TopLeft;
			if (topLeft > 4.0 && topLeft < 10.0)
			{
				topLeft = item.Width;
				if (topLeft > 0.0 && topLeft < 30.0)
				{
					item.Background = background2;
				}
			}
		}
		foreach (Border item2 in FindAll<Border>((DependencyObject)(object)this))
		{
			if (Math.Abs(item2.Width - 30.0) < 1.0 && Math.Abs(item2.Height - 30.0) < 1.0)
			{
				item2.Background = background;
			}
		}
	}

	private static SolidColorBrush Frozen(Color c)
	{
		SolidColorBrush solidColorBrush = new SolidColorBrush(c);
		((Freezable)solidColorBrush).Freeze();
		return solidColorBrush;
	}

	private static Color ParseColor(string s)
	{
		try
		{
			return (Color)ColorConverter.ConvertFromString(s);
		}
		catch
		{
			return (Color)ColorConverter.ConvertFromString("#1C1F27");
		}
	}

	private Color ThemePanelColor()
	{
		try
		{
			if (Application.Current?.TryFindResource("Brush.SurfaceAlt") is SolidColorBrush solidColorBrush)
			{
				return solidColorBrush.Color;
			}
		}
		catch
		{
		}
		return (Color)ColorConverter.ConvertFromString("#1C1F27");
	}

	private static string ThemeStamp()
	{
		try
		{
			return (Application.Current?.TryFindResource("Brush.SurfaceAlt") is SolidColorBrush { Color: var color }) ? color.ToString() : "?";
		}
		catch
		{
			return "?";
		}
	}

	private static IEnumerable<T> FindAll<T>(DependencyObject root) where T : DependencyObject
	{
		int n = VisualTreeHelper.GetChildrenCount(root);
		for (int i = 0; i < n; i++)
		{
			DependencyObject child = VisualTreeHelper.GetChild(root, i);
			T val = (T)(object)((child is T) ? child : null);
			if (val != null)
			{
				yield return val;
			}
			foreach (T item in FindAll<T>(child))
			{
				yield return item;
			}
		}
	}

	private void ApplyStyle()
	{
		QbarOptions qbar = _host.Settings.Qbar;
		try
		{
			Color color = ResolvePanelColor();
			/* ★ T1：色板现在依赖 LiquidMaterial（强制浅色外观那一套），所以材质开关必须进 stamp。
			 * 以前 stamp 里没有它 —— 设置页从「默认」切到「液态磨砂」时 ApplyStyle 会早退，
			 * 玻璃换了一套底色而字色还停在旧色板上。 */
			string text = $"{qbar.AccentColor}|{color}|{InputPlus.Core.Settings.QbarOptions.FixedPanelOpacity}|{InputPlus.Core.Settings.QbarOptions.FixedBlurStrength}|{qbar.TextFontSize}|{qbar.LineHeight}|{qbar.ListCount}|{ThemeStamp()}|liquid={LiquidMaterial}";
			if (!(text == _styleStamp))
			{
				_styleStamp = text;
				Panel.BorderBrush = (Brush)FindResource("Brush.OverlayBorder");
				_panelColor = color;
				ApplyPanelTint();
				RefreshBackdrop();
				Color panelColor = color;
				ApplyForegroundPalette(panelColor);
				Input.FontSize = qbar.TextFontSize;
				Input.MinHeight = TextMetrics.MinBoxHeight(qbar.TextFontSize, "汉字Agqy");
				Results.MaxHeight = qbar.LineHeight * (double)qbar.ListCount + 12.0;
				SizeToContent = SizeToContent.Height;
			}
		}
		catch (Exception ex)
		{
			CoreLog.Warn("Qbar 样式应用失败：" + ex.Message);
		}
	}

	private void ApplyPanelTint()
	{
		if (LiquidMaterial)
		{
			/* 液态磨砂：底色交给下面那层原生玻璃，WPF 只画字和边框。
			 *
			 * ⚠ 底板**不能**用 Transparent：分层窗口（AllowsTransparency）的命中测试
			 * 是按像素 alpha 走的，alpha=0 的地方鼠标事件直接穿过去 —— 表现就是
			 * "面板拖不动、只能点到文字"（2026-11-30 现场）。留 1/255 的 alpha：
			 * 肉眼看不见，但这一片是可命中的。
			 *
			 * ★ 2026-12-04：玻璃层**还没出图**时不能留 1/255 —— 那一刻窗口已经
			 * Show() 出去了，原生玻璃一个像素都没有，屏幕上就是"一块全透明的样式、
			 * 只剩文字"，等玻璃出图才被盖住（用户报的正是这个）。
			 * 这一段用和玻璃**同一份染色**（<see cref="GlassTint"/> 的 0x38 面板色）先顶住：
			 * 观感等价于"玻璃少了一次模糊"，**不是**把底板改成不透明白 ——
			 * 玻璃首帧一到（<see cref="OnGlassFirstFrame"/>）立刻换回 1/255，
			 * 之后的每一帧都和改造前逐字一致。 */
			if (!_glassFirstFrame)
			{
				_panelBrush = new SolidColorBrush(PendingGlassTint(_panelColor));
				((Freezable)_panelBrush).Freeze();
				TintFill.Background = _panelBrush;
			}
			else
			{
				var hit = new SolidColorBrush(GlassHitTint());
				hit.Freeze();
				TintFill.Background = hit;
			}
			Panel.Background = Brushes.Transparent;
			ApplyAccent();
			return;
		}

		/* 浓度 / 模糊都是**固定值**（QbarOptions.Fixed*）。
		 * 界面上的两个滑杆 2026-11-30 删掉了：真机上怎么拖都看不出区别
		 * （观感由系统亚克力那层决定，而它在 Win11 26H1 上退化成了实心浅色）。 */
		bool flag = InputPlus.Core.Settings.QbarOptions.FixedBlurStrength > 0;
		double num = Math.Clamp(InputPlus.Core.Settings.QbarOptions.FixedPanelOpacity,
			InputPlus.Core.Settings.QbarOptions.MinPanelOpacity, 1.0);
		byte a = (flag ? ((byte)Math.Round(Math.Clamp(0.7 * num, 0.15, 1.0) * 255.0)) : byte.MaxValue);
		_panelBrush = new SolidColorBrush(Color.FromArgb(a, _panelColor.R, _panelColor.G, _panelColor.B));
		((Freezable)_panelBrush).Freeze();
		TintFill.Background = _panelBrush;
		Panel.Background = Brushes.Transparent;
		ApplyAccent();
	}

	/// <summary>
	/// 玻璃层**首帧到了**（界面线程）：把顶住用的染色换回 1/255 的命中底色。
	///
	/// 只做这一件事 —— 换色走 <see cref="ApplyPanelTint"/> 那一条，保证"顶住"和"让位"
	/// 两种状态的画法只有一处，不会各写一遍然后走偏。
	/// 玻璃整层被撤掉（<see cref="StopGlass"/>）时会反向调一次，把底板重新顶回来。
	/// </summary>
	private void OnGlassFirstFrame()
	{
		if (!LiquidMaterial) return;

		/* ★ 2026-12-04：首帧等了多久 —— 这段时间底板是"染色顶住"，不是玻璃。
		 *
		 * 记一行日志，因为"唤起先一块透明、随后才被玻璃盖住"这类回归**没有别的现场证据**：
		 * 用户只说"卡一下"，而正常热路径这里应该是 ≤1 帧（≤33ms）。
		 * 60ms 起步才记：冷启动建 D3D 设备 + 桌面复制会话本来就要百来毫秒，那不算回归；
		 * 而"没被叫醒、等了 1 秒"（v1.7.97 那条）会明确留痕。
		 * 阈值挑 60 是因为 30fps 的出图循环两帧 = 66ms，超过它就说明真的多等了一拍以上。 */
		long waited = Environment.TickCount64 - _glassShownAt;
		if (_glassShownAt != 0 && waited >= 60)
			CoreLog.Info($"液态磨砂：首帧 {waited}ms 才出图（这段时间底板用染色顶着）");

		ApplyPanelTint();
	}

	/// <summary>
	/// 玻璃层还没出图时，底板用来"顶住"的颜色：**和玻璃同一份染色**（alpha 0x38 = <see cref="GlassTint"/>）。
	///
	/// 两个边界都不许越：
	///   · 不能是 <c>Transparent</c>（alpha=0）—— 分层窗口的命中测试按像素 alpha 走，
	///     alpha=0 的地方鼠标直接穿过去，"面板拖不动"（2026-11-30 现场）；
	///   · 也不能是不透明白 —— 那就把液态磨砂的观感换成了"一块白板"，
	///     而且玻璃出图之后还会再多一层实心色。
	/// 所以它只承担"玻璃出图前的那几十毫秒里别是个洞"，首帧一到就换成 <see cref="GlassHitTint"/>。
	/// 提出来是为了让自检能钉住这两条边界（见 SelfTest.Qbar）。
	/// </summary>
	internal static Color PendingGlassTint(Color panelColor)
		=> Color.FromArgb(0x38, panelColor.R, panelColor.G, panelColor.B);

	/// <summary>
	/// 玻璃出图之后底板用的命中色：1/255 的黑。肉眼看不见，但这一片**可命中**。
	/// 绝对不能改成 <c>Transparent</c>（理由见 <see cref="PendingGlassTint"/>）。
	/// </summary>
	internal static Color GlassHitTint() => Color.FromArgb(1, 0, 0, 0);

	private uint AccentGradient()
	{
		return (uint)(0x40000000 | (_panelColor.B << 16) | (_panelColor.G << 8) | _panelColor.R);
	}

	private void ApplyAccent()
	{
		try
		{
			nint handle = new WindowInteropHelper(this).Handle;
			if (handle != IntPtr.Zero)
			{
				/* 液态磨砂下**必须**把系统亚克力关掉：它会往客户区填一块实心浅色，
				 * 正好盖住下面那层玻璃（本机 26H1 上就是这样，肉眼像"面板不透"）。 */
				bool flag = InputPlus.Core.Settings.QbarOptions.FixedBlurStrength > 0 && !LiquidMaterial;
				EnableAccent(handle, flag ? 4 : 0, flag ? AccentGradient() : 0u);
			}
		}
		catch (Exception ex)
		{
			CoreLog.Warn("Qbar 亚克力底设置失败：" + ex.Message);
		}
	}

	[DllImport("user32.dll")]
	private static extern int SetWindowCompositionAttribute(nint hwnd, ref WindowCompositionAttributeData data);

	private static void EnableAccent(nint hwnd, int state, uint gradient)
	{
		AccentPolicy structure = new AccentPolicy
		{
			AccentState = state,
			AccentFlags = 2,
			GradientColor = (int)gradient,
			AnimationId = 0
		};
		int num = Marshal.SizeOf(structure);
		nint num2 = Marshal.AllocHGlobal(num);
		try
		{
			Marshal.StructureToPtr(structure, num2, fDeleteOld: false);
			WindowCompositionAttributeData data = new WindowCompositionAttributeData
			{
				Attribute = 19,
				Data = num2,
				SizeOfData = num
			};
			SetWindowCompositionAttribute(hwnd, ref data);
		}
		finally
		{
			Marshal.FreeHGlobal(num2);
		}
	}

	private void RefreshBackdrop()
	{
		ApplyAccent();
	}

	// ---------------- 「液态磨砂」原生玻璃层 ----------------

	/// <summary>当前是否走液态磨砂（且窗口确实是分层窗口 —— 不是就说明建窗时选的是默认主题）。</summary>
	private bool LiquidMaterial => _host.Settings.Qbar.IsLiquid && AllowsTransparency;

	/// <summary>玻璃的染色（AARRGGBB）：alpha 决定"雾"的厚度，色相跟面板主色走。</summary>
	private uint GlassTint()
	{
		const byte alpha = 0x38;      // 22%：比"实心板"透，又不至于让字飘起来
		Color c = _panelColor;
		return ((uint)alpha << 24) | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;
	}

	/// <summary>建玻璃层并接到当前窗口下面。失败就什么都不做（面板退回默认材质，只是不透）。</summary>
	private void EnsureGlass()
	{
		if (!LiquidMaterial) return;

		/* 句柄只在这里（UI 线程）取一次并存下来。后面所有原生调用、尤其是渲染线程，
		 * 一律用缓存值 —— 绝不再在后台 new WindowInteropHelper(this)。 */
		IntPtr hwnd = new WindowInteropHelper(this).Handle;
		if (hwnd == IntPtr.Zero) return;
		_glassHwnd = hwnd;

		/* 参数一律由 UI 线程算成**纯数值**（读设置对象图是 UI 线程的活），
		 * 真正的 SetParams 由渲染线程在锁内执行。 */
		RequestGlassParams();

		/* ★ 2026-12-04：新的一次显示，玻璃还没出过图。
		 * 先把底板换成染色顶住（否则 Show() 出去的那几帧是一块全透明），
		 * 首帧回来再让位给玻璃 —— 见 ApplyPanelTint / OnGlassFirstFrame。 */
		_glassFirstFrame = false;
		_glassShownAt = Environment.TickCount64;
		ApplyPanelTint();

		if (_glass != IntPtr.Zero)
		{
			/* 复用上次那层（收起时只是隐藏）：界面线程不拿锁、不等原生 ——
			 * 显示与参数由渲染线程下一拍（≤25ms）消费。
			 *
			 * 这里只**非阻塞地**把矩形对一次：窗口刚被 Place 挪过、高度也变了，
			 * 早一拍对齐就能少一帧"文字在左、底板在右"。抢不到锁就交给渲染线程
			 * （它每帧都会同步矩形），界面线程一秒都不等。 */
			TrySyncGlassRectNow();
			_glassWantVisible = true;
			_glassWarmFrames = 3;
			StartGlassLoop();
			return;
		}
		if (!Core.Glass.LiquidGlass.Available)
		{
			CoreLog.Warn("液态磨砂：找不到 ipglass.dll，本次按默认材质显示");
			return;
		}

		IntPtr g = Core.Glass.LiquidGlass.Create();
		if (g == IntPtr.Zero)
		{
			CoreLog.Warn("液态磨砂：原生层创建失败：" + Core.Glass.LiquidGlass.LastError(IntPtr.Zero));
			return;
		}
		/* 首次创建仍要拿一次锁：挂接 / 设参数 / 首次显示必须和渲染线程串行，
		 * 否则渲染线程可能在 Attach 完成前就开始 Render 一个半成品。
		 * 这条路只在"第一次显示"走一次，不在交互热路径上。 */
		lock (_glassLock)
		{
			_glass = g;
			Core.Glass.LiquidGlass.AttachQbar(g, hwnd);
			ApplyGlassParams(g);
			_glassParamsDirty = false;
			SyncGlassRectLocked();
			Core.Glass.LiquidGlass.SetVisible(g, true);
			_glassVisibleNow = true;
		}
		_glassWantVisible = true;
		_glassWarmFrames = 3;
		StartGlassLoop();
		_glassFailures = 0;
	}

	/// <summary>起出图线程（幂等）。</summary>
	private void StartGlassLoop()
	{
		_glassRunning = true;

		/* ★★ 2026-12-04（v1.7.97 的回归）：**必须把闸门打开**。
		 *
		 * 架构 2.6 把收起后的等待从 `Sleep(25)` 换成了 `_glassWake.Wait(1000)`（见 GlassLoop），
		 * 但这里只置了 `_glassRunning` 就往下走 —— 线程还睡在那个最长 1000ms 的等待里，
		 * 完全不知道"该干活了"。而下面那句 `if (_glassThread is { IsAlive: true }) return;`
		 * 在"第二次及以后唤起"时**必然**命中：线程一直活着，于是谁也去不了 Set()。
		 *
		 * 结果就是每次唤起 Qbar，玻璃层最坏要等满 1 秒才出图。这段时间窗口已经
		 * Show() 出去、底板只有 1/255 的命中色 —— 用户看到的就是
		 * 「先出现完全透明的样式，随后才被玻璃覆盖」。
		 *
		 * 修法：置完 `_glassRunning` 立刻 Set 一次，把线程从 1Hz 的等待里叫醒；
		 * 玻璃首帧因此落在**一帧**（≤33ms）之内，而不是最坏 1 秒。
		 * 消费侧在 GlassLoop 里 `Wait` 之后 Reset（见那里的注释），不会退化成忙等。 */
		_glassWake.Set();

		/* ★ 架构 2.6：幂等判断必须认「线程是否还活着」，不能只看非空。
		 * `StopGlass` 之后 `_glassThread` 可能还指着一条已经退出的线程
		 * （渲染线程自己在失败分支里调 StopGlass 时**不能**自己 Join 自己，
		 * 那条路径下引用只能留给下一拍自然退出）。只看非空就会永远起不来。 */
		if (_glassThread is { IsAlive: true }) return;
		_glassThreadExit = false;
		_glassWake.Reset();
		_glassThread = new System.Threading.Thread(GlassLoop)
		{
			IsBackground = true,
			Name = "ipglass-render",
			/* **Normal，不是 AboveNormal。** 这个循环每 16ms 醒一次、干活几毫秒，
			 * 提到 AboveNormal 只会跟界面线程抢核：用户打字、拖窗口、改参数时
			 * 那些"无端卡一下"里，有一部分就是被它顶掉的。
			 * 60fps 的出图在 Normal 下照样跑满，墙钟由 Sleep(16) 决定，不由优先级决定。 */
			Priority = System.Threading.ThreadPriority.Normal,
		};
		_glassThread.Start();
	}

	/// <summary>
	/// 出图循环：约 60fps。
	///
	/// 每帧都抓一次；原生层自己会在"这一拍桌面没有新帧"时跳过模糊与合成
	/// （AcquireNextFrame 超时直接返回上一帧），所以空闲时几乎不花 GPU，
	/// 一旦背后有东西动，下一拍（16ms）就带上来了。
	///
	/// ★ 架构 2.6：循环条件从 `while (true)` 改成 `while (!_glassThreadExit)`。
	/// 这条线程以前一旦建起来就永不结束 —— 收起后每秒醒 40 次空转到进程退出，
	/// 而 `StopGlass` 从不 Join。改动之后整层撤掉时线程会真正退出并被回收。
	/// </summary>
	private void GlassLoop()
	{
		while (!_glassThreadExit)
		{
			/* ★★ 这个 try/catch 是**硬要求**，不要为了"干净"把它删掉。
			 *
			 * 本方法跑在一条裸 Thread 上（IsBackground，没有 SynchronizationContext，
			 * 也没有任何 Dispatcher 兜底）。异常一旦逃出这个循环，就是进程级的
			 * AppDomain.UnhandledException → 进程直接被 CLR 结束：
			 * 事件日志里就是 1026 + Application Error 0xe0434352 + WER CLR20r3。
			 * 用户完全看不到错误框，只看到"软件啪一下没了，然后又冒出来"。
			 *
			 * 一帧玻璃画不出来，代价应该是一帧不好看；不该是整个程序陪葬。 */
			try
			{
				if (!_glassRunning)
				{
					/* 收起状态下仍要消费"隐藏"这个意图：界面线程只写了
					 * _glassWantVisible = false 就返回了（见 HideGlass），
					 * 真正的 SetVisible 在这里做。 */
					ApplyGlassVisibility();
					/* ★ 架构 2.6：收起后从 40Hz 降到 **1Hz**。
					 * 以前这里是 `Thread.Sleep(25)` —— 面板收起之后这条线程仍然每秒醒 40 次，
					 * 一直空转到进程退出；对"装了但很少用 Qbar"的用户是纯浪费。
					 *
					 * 用事件等而不是裸 Sleep：`StopGlass` 置退出位时会 Set 一下，
					 * 线程立刻醒、立刻退出，`OnClosed` 里的 Join 不用白等满 1 秒。
					 * 隐藏意图最多晚 1s 落地，而 WPF 窗口本身已经隐藏了，玻璃层晚一点不可见
					 * —— `HideGlass` 的语义本来就是"下次唤起前看不见"。 */
					_glassWake.Wait(1000);
					/* ★ 2026-12-04：醒来（或被叫醒）之后必须把信号消费掉。
					 * `ManualResetEventSlim` 一旦 Set 就一直亮着 —— 不 Reset 的话，
					 * StartGlassLoop 那次 Set 会让这里从此"永不等待"，收起状态下
					 * 变成一条满速空转的线程（每秒几十万次循环）。
					 * 丢掉一次 Set 也不会漏事：真正决定"要不要干活"的是 _glassRunning，
					 * 退出与否看 _glassThreadExit，醒来这拍都会重新判一次。 */
					_glassWake.Reset();
					continue;
				}
				if (_glass == IntPtr.Zero) { _glassWake.Wait(25); _glassWake.Reset(); continue; }

				/* ★ T3：判据从「系统 idle」改成「鼠标 idle」。
				 *
				 * 改造前是 `InputSafety.SystemIdleMs < 500` —— GetLastInputInfo 把键盘也算进去，
				 * 于是"边打字边看面板"（Qbar 90% 的场景）那 500ms 里玻璃一帧都不出：
				 * 背后窗口一动（浏览器滚屏、视频播放）面板就是一块过期背景。
				 *
				 * 现在只认光标位置：打字不改光标，所以打字时玻璃照常跟。
				 *
				 * ★ 同时**不再整帧跳过 Render()**：忙时只把 LIQUID 置 0（见 _glassLiquidMuted），
				 * 让原生侧 `needs_compose` 保持 false、`Render()` 直接 return 0。
				 * 这一条是必须的 —— 整帧跳过会连 `set_rect` 一起跳过，拖动面板时
				 * 玻璃窗口停在拖动起点（2026-12-02 修过的回归）。 */
				bool busy = GlassMouseBusy();
				if (_glassWarmFrames > 0)
				{
					_glassWarmFrames--;
					busy = false;      // 刚唤起的那几帧必须真出图，否则面板里是空的
				}

				int rc = 0;
				lock (_glassLock)
				{
					if (_glass == IntPtr.Zero) continue;

					/* 消费界面线程留下的意图（参数 / 可见性）。界面线程从不在这里等锁。 */
					if (_glassParamsDirty)
					{
						_glassParamsDirty = false;
						ApplyGlassParams(_glass);
					}
					if (_glassWantVisible != _glassVisibleNow)
					{
						Core.Glass.LiquidGlass.SetVisible(_glass, _glassWantVisible);
						_glassVisibleNow = _glassWantVisible;
					}

					/* ★ T3：忙/闲切换时重推一次材质（Liquid 16 ↔ 0）。
					 * 只在**状态变化**那一拍推，不是每拍推 —— set_material 会置 needs_compose，
					 * 每拍推就等于把想省掉的 compose 又请回来了。 */
					if (busy != _glassLiquidMuted)
					{
						_glassLiquidMuted = busy;
						ApplyGlassParams(_glass);
					}

					/* **每拍都对一次矩形**，不靠 SizeChanged/LocationChanged 事件。
					 * Qbar 是 SizeToContent=Height：内容一变高度就变，事件与我们的绘制
					 * 谁先谁后不确定；等事件的那几十毫秒里，玻璃还是旧高度 ——
					 * 屏幕上就是"上半截有玻璃、下半截没有"（点一下才统一）。
					 * GetWindowRect 是微秒级调用，按 60fps 问完全无所谓。
					 *
					 * 注意这里只碰 Win32 + 原生层，用的是缓存的 _glassHwnd ——
					 * 绝不在这里 new WindowInteropHelper(this)（那是 DispatcherObject 的地盘）。 */
					SyncGlassRectLocked();
					/* 忙时也调 Render()：原生侧会因为 needs_compose==false 立刻 return 0，
					 * 但窗口挪动时 set_rect 置的 needs_compose 仍会让它重新合成 —— 玻璃必须跟着走。 */
					rc = Core.Glass.LiquidGlass.Render(_glass);
				}

				if (rc >= 0)
				{
					_glassFailures = 0;

					/* ★ 2026-12-04：玻璃真的出图了 → 通知界面线程把底板让出去
					 * （见 ApplyPanelTint）。判据用 `_glassWarmFrames == 0` 而不是
					 * "第一次 rc>=0"：唤起时头 3 帧是**强制真出图**（见上面那段），
					 * 3 帧走完才是"玻璃窗口里确实有内容"。
					 * 反过来说，若是拿不到桌面（锁屏/远程桌面），这个标记就一直不置，
					 * 底板会一直顶着一层染色 —— 正好是"没有玻璃时别留一个透明的洞"。 */
					if (!_glassFirstFrame && _glassWarmFrames == 0 && _glassVisibleNow)
					{
						_glassFirstFrame = true;
						try { Dispatcher.BeginInvoke(new Action(OnGlassFirstFrame)); } catch { }
					}
				}
				else if (++_glassFailures >= 30)
				{
					/* 抓屏失败（锁屏 / 远程桌面 / 驱动重置）连着来 30 帧就整层撤掉，
					 * 面板退回默认材质 —— 宁可不好看，也不能是一块黑底。 */
					CoreLog.Warn($"液态磨砂：连续 {_glassFailures} 帧抓不到桌面，退回默认材质");
					StopGlass();
					continue;
				}
				/* 30fps。★ T3：忙时不再单独降速 —— 那一拍 Render() 几乎是空转，
				 * 真正的开销（compose + UpdateLayeredWindow）已经被 Liquid=0 挡掉了。 */
				System.Threading.Thread.Sleep(33);
			}
			catch (Exception ex)
			{
				/* 限流记日志：第一次、前三次、之后每 200 次一条，别把日志刷爆。 */
				int n = System.Threading.Interlocked.Increment(ref _glassLoopErrors);
				if (n <= 3 || n % 200 == 0)
					CoreLog.Warn($"液态磨砂出图线程异常（已吞掉，继续出图，累计 {n} 次）：{ex.GetType().Name}: {ex.Message}");
				System.Threading.Thread.Sleep(200);
			}
		}
	}

	/// <summary>
	/// 把**界面线程算好的**材质一次性推给原生层。
	///
	/// 为什么不再在这里读设置：本方法只由渲染线程调用，而 `_host.Settings.Qbar`
	/// 是界面线程正在编辑的活对象图（拖滑杆时每一 tick 都在改）。
	/// 在这里读它会撞上"读到半更新状态"，甚至枚举正在变动的集合。
	/// 所以：界面线程用 <see cref="RequestGlassParams"/> 算好后放进 <see cref="_glassMat"/>，
	/// 这里只做一次 SetMaterial。调用方必须已持有 <see cref="_glassLock"/>。
	/// </summary>
	private void ApplyGlassParams(IntPtr g)
	{
		if (g == IntPtr.Zero) return;
		Core.Glass.LiquidGlass.MaterialDesc d = _glassMat[0];
		/* ★ T3：忙时把 LIQUID 置 0 —— 原生侧 `if gl.mat.mat4[1] > 0.001 { needs_compose = true }`
		 * 就不会再每拍置位，桌面静止时 `Render()` 直接 return 0。
		 * 这里改的是**副本**：`_glassMat[0]` 是界面线程算好的权威快照，不在这里就地改。 */
		if (_glassLiquidMuted) d.Liquid = 0f;
		Core.Glass.LiquidGlass.SetMaterial(g, d);
	}

	/// <summary>
	/// 设置页拖「液态磨砂」参数时调用：把最新设置重新算成一份材质推给原生层。
	///
	/// 为什么需要：参数只在 <see cref="EnsureGlass"/>（每次唤起）里读一次。
	/// 以前设置页拖滑杆只改设置对象，正开着的 Qbar 画面纹丝不动 ——
	/// 用户拖半天看不到变化，很自然会判定"参数是坏的"。
	/// 这里只是重算一份数值并置脏，真正的 SetMaterial 由渲染线程下一拍执行，
	/// 界面线程不拿锁、不等原生。
	/// </summary>
	public void RefreshGlassAppearance()
	{
		if (!IsVisible) return;
		if (!LiquidMaterial) return;
		RequestGlassParams();
	}

	/// <summary>
	/// 界面线程调用：把当前设置算成一整份材质，换掉 <see cref="_glassMat"/> 的引用就返回。
	/// **不拿锁、不碰原生层** —— 调参数、唤起面板都不再等渲染帧。
	///
	/// 用「数组换引用」而不是直接写一个值类型字段：MaterialDesc 有 40 个 float，
	/// 直接赋值不是原子的，渲染线程可能读到"一半新一半旧"。换引用是原子的，
	/// 旧数组被 GC 回收前一直是完整一致的一份快照。
	/// </summary>
	private void RequestGlassParams()
	{
		var q = _host.Settings.Qbar;
		double dpi = 1.0;
		/* DPI 只能在这里问（VisualTreeHelper 是 UI 线程的活），算成半径一起带走。 */
		try { dpi = VisualTreeHelper.GetDpi(this).DpiScaleX; } catch { }

		Color tint = _panelColor;
		/* 预设打底：Saturation / Contrast / Grain / InnerShadow / Border* / Sheen /
		 * 投影半径 / 投影偏移 —— 这 9 项参考运行期**不覆盖**，仍按三档各走各的；
		 * 其余 7 项（染色/饱和/折射/色散/高光/投影/磨砂）三档共用运行期那一套。 */
		var preset = Core.Glass.LiquidPresets.For(q.LiquidPreset);
		/* ★ T1：判据与字色**同源**（LightForeground），不再自己判 IsLightColor(tint)。
		 *
		 * 改造前这里是 `bool lightAppearance = IsLightColor(tint)` —— 与
		 * `ApplyForegroundPalette` 的 `IsLightColor(panelColor)` 各判一次。
		 * 深色主题下两边"看起来一致"（都是 false），但后果是：字色选了白字板，
		 * 玻璃却只有 31% 是面板色、69% 来自实时桌面 → 白字压在浅灰玻璃上 = 1.71:1。
		 *
		 * 液态材质下强制 true（浅色雾 + 深字），并且亮度从参考的 0.34 提到
		 * LiquidLightBrightness、染色不透明度不低于 LiquidLightMinTint ——
		 * 三个数一起才够，单独任何一个都到不了 5.5:1（见常量注释里的手算）。 */
		bool lightAppearance = LightForeground;
		/* ★ T5：三处"浅色/深色"的取值收进 ResolveGlassLook（纯函数，自检可直接调）。
		 * 浅色一支与 T1 逐字一致；深色一支是新增的"深色雾 + 浅字"，
		 * 亮度走档位原值、染色走面板主色、不透明度有下限（见 LiquidDarkMinTint 的手算）。 */
		GlassLook look = ResolveGlassLook(lightAppearance, tint, (float)(preset.Brightness / 100.0), q.LiquidTint);

		/* 单位换算：滑杆 0~100 → 着色器真正吃的量。
		 *   · 折射 100 → refr_strength 80      · 色散 100 → chroma 32（参考运行期 30）
		 *   · 边缘高光 100 → highlight 1.2     · 投影 100 → shadow_strength 0.6
		 * 每一条都对应 PS_COMPOSE 里一个真正参与运算的量。 */
		float refr = (float)Core.Glass.LiquidRuntime.FromPercent(q.LiquidRefraction, 80.0);

		/* 光方向按参考 (sinθ, -cosθ)，θ=308.6°。 */
		var (lx, ly) = Core.Glass.LiquidRuntime.LightDir();

		var m = new Core.Glass.LiquidGlass.MaterialDesc
		{
			TintR = look.TintR,
			TintG = look.TintG,
			TintB = look.TintB,
			TintOpacity = look.TintOpacity,

			Blur = (float)Math.Clamp(q.LiquidBlur, 0.3, 3.0),
			/* 磨砂 = 乘在 erUse 上的**增益**（1.0 = 整条边缘带都霜），不再是整块均匀的模糊量 */
			Frost = (float)Math.Clamp(q.LiquidFrost / 100.0, 0.0, 1.0),
			RadiusPx = (float)(8.0 * dpi),

			Saturation = (float)(preset.Saturation / 100.0),
			Brightness = look.Brightness,
			Contrast = (float)preset.Contrast,
			Grain = (float)preset.Grain,

			RefrStrength = refr,
			/* 带宽不能比强度小太多，否则折射只作用在最外面一两个像素上，肉眼看不见。 */
			RefrBand = Math.Max(8f, refr),
			Chroma = (float)Core.Glass.LiquidRuntime.FromPercent(q.LiquidChroma, Core.Glass.LiquidRuntime.ChromaMax),
			Highlight = (float)Core.Glass.LiquidRuntime.FromPercent(q.LiquidRim, 1.2),

			InnerShadow = (float)preset.InnerShadow,
			BorderIntensity = (float)preset.BorderIntensity,
			BorderWidth = (float)preset.BorderWidth,
			/* GlassEdgeConfig 运行期：bevel_scale 1.0、fresnel_exp 2.551 */
			Bevel = (float)Core.Glass.LiquidRuntime.BevelScale,
			FresnelExp = (float)Core.Glass.LiquidRuntime.FresnelExp,
			Sheen = (float)preset.Sheen,

			/* 光走向量按参考：light_x = sinθ、light_y = -cosθ（θ=308.6°，运行期 light_intensity 0.474） */
			LightX = lx,
			LightY = ly,
			/* 液态波动：参考运行期 mat_flow = 16，一开就把整块背景慢慢晃起来 */
			Liquid = (float)Core.Glass.LiquidRuntime.Flow,

			Opacity = (float)Math.Clamp(q.LiquidOpacity / 100.0, 0.2, 1.0),
			Adapt = (float)Math.Clamp(q.LiquidAdapt / 100.0, 0.0, 1.0),
			AdaptTh = 0.60f,
			AdaptW = 0.30f,

			/* 投影：玻璃窗口四周各留了 64px 边距专门画它。 */
			ShadowStrength = (float)Core.Glass.LiquidRuntime.FromPercent(q.LiquidShadow, 0.6),
			ShadowRadius = (float)preset.ShadowRadius,
			ShadowOffsetY = (float)preset.ShadowOffsetY,

			/* 透镜：参考运行期是开着的（lens_amount 1.0 / power 4 / a~d 1.505·2.020·2.143·3.214） */
			LensAmount = (float)Math.Clamp(q.LiquidLens / 100.0, 0.0, 1.0),

			ShadowOffsetX = 0f,
			BevelTilt = (float)Core.Glass.LiquidRuntime.BevelTilt,
			SatPop = (float)Core.Glass.LiquidRuntime.SatPop,

			/* 边缘光学：全部取运行期那一套（以前取的是结构体默认值，差得挺远） */
			SquirclePower = 2.0f,
			EdgeShadow = (float)Core.Glass.LiquidRuntime.EdgeShadow,
			FrontSpread = (float)Core.Glass.LiquidRuntime.FrontSpread,
			BackSpread = (float)Core.Glass.LiquidRuntime.BackSpread,
			FrontAmt = (float)Core.Glass.LiquidRuntime.FrontAmt,
			BackAmt = (float)Core.Glass.LiquidRuntime.BackAmt,
			SpecularExp = (float)Core.Glass.LiquidRuntime.SpecularExp,
			SpecularAmt = (float)Core.Glass.LiquidRuntime.SpecularAmt,
			Lip = (float)Core.Glass.LiquidRuntime.Lip,
			AmbientRim = (float)Core.Glass.LiquidRuntime.AmbientRim,
			Light2AngleDeg = (float)Core.Glass.LiquidRuntime.Light2AngleDeg,
			Light2Amt = (float)Core.Glass.LiquidRuntime.Light2Intensity,
			PanelRimAngle = (float)Core.Glass.LiquidRuntime.PanelRimAngle,
			PanelBrSpread = (float)Core.Glass.LiquidRuntime.PanelBrSpread,
			PanelBrSmooth = (float)Core.Glass.LiquidRuntime.PanelBrSmooth,
			CursorGlow = (float)Core.Glass.LiquidRuntime.CursorGlow,

			/* glow 谐波：运行期是开着的（weight .388 / anim .857），一圈会呼吸的轮廓光 */
			GlowWeight = (float)Core.Glass.LiquidRuntime.GlowWeight,
			GlowPhase = (float)Core.Glass.LiquidRuntime.GlowPhase,
			GlowEdge0 = (float)Core.Glass.LiquidRuntime.GlowEdge0,
			GlowEdge1 = (float)Core.Glass.LiquidRuntime.GlowEdge1,
			GlowBias = (float)Core.Glass.LiquidRuntime.GlowBias,
			GlowAnim = (float)Core.Glass.LiquidRuntime.GlowAnim,

			/* 第三轮补的 12 项：之前这些量在着色器里是写死的或干脆没有 */
			Light1Amt = (float)Core.Glass.LiquidRuntime.LightIntensity,
			LightHeight = (float)Core.Glass.LiquidRuntime.LightHeight,
			GrainAmt = (float)Core.Glass.LiquidRuntime.GrainAmt,
			SheenAmt = (float)Core.Glass.LiquidRuntime.SheenAmt,
			TblFill = (float)Core.Glass.LiquidRuntime.TblFill,
			LensPower = (float)Core.Glass.LiquidRuntime.LensPower,
			LensA = (float)Core.Glass.LiquidRuntime.LensA,
			LensB = (float)Core.Glass.LiquidRuntime.LensB,
			LensC = (float)Core.Glass.LiquidRuntime.LensC,
			LensD = (float)Core.Glass.LiquidRuntime.LensD,
			CursorSize = (float)Core.Glass.LiquidRuntime.CursorSize,
			SmoothRefr = 0f,
		};

		var box = new Core.Glass.LiquidGlass.MaterialDesc[1];
		box[0] = m;
		_glassMat = box;
		_glassParamsDirty = true;
	}

	/// <summary>渲染线程调用：把"期望可见"落地（收起状态下由 GlassLoop 负责调）。</summary>
	private void ApplyGlassVisibility()
	{
		if (_glassWantVisible == _glassVisibleNow) return;
		lock (_glassLock)
		{
			if (_glass == IntPtr.Zero) return;
			Core.Glass.LiquidGlass.SetVisible(_glass, _glassWantVisible);
			_glassVisibleNow = _glassWantVisible;
		}
	}

	/// <summary>
	/// 把窗口的物理像素矩形同步给玻璃层（DPI 150% 时 DIP × 1.5）。
	///
	/// **线程契约**：本方法只碰 Win32 + 原生层，**不碰任何 WPF 对象**，所以渲染线程可以安全直调。
	/// 窗口句柄来自 <see cref="_glassHwnd"/>（UI 线程写的缓存）——
	/// 这里绝不能出现 `new WindowInteropHelper(this).Handle`，那会在后台线程抛
	/// `InvalidOperationException`，把整个进程打死（2026-11-30 的崩溃现场就是这么来的）。
	/// 调用方必须已持有 <see cref="_glassLock"/>。
	/// </summary>
	private void SyncGlassRectLocked()
	{
		if (_glass == IntPtr.Zero) return;
		IntPtr hwnd = _glassHwnd;
		if (hwnd == IntPtr.Zero) return;
		if (!NativeMethods.GetWindowRect(hwnd, out NativeMethods.RECT r)) return;
		Core.Glass.LiquidGlass.SetRect(_glass, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
	}

	/// <summary>
	/// 收起：停出图 + 请求隐藏。**界面线程零锁、零原生调用。**
	///
	/// 真正的 SetVisible 由渲染线程在下一拍（≤25ms）执行，见 GlassLoop 的 !_glassRunning 分支。
	/// 以前这里是 `lock (_glassLock) SetVisible(false)` —— 渲染线程正在那一帧里抓屏时，
	/// 界面线程就得排队等它，收起面板那一下就是"啪"的一顿。
	/// </summary>
	private void HideGlass()
	{
		_glassRunning = false;
		_glassWantVisible = false;
	}

	/// <summary>
	/// 整层撤掉（渲染连续失败 / 换主题 / 窗口真的被拆掉）。低频路径，保留锁：
	/// Destroy 必须和渲染严格串行。
	///
	/// ★ 架构 2.6：以前这里只置 flag、**从不 Join 也从不置 null** ——
	/// 整层撤掉之后那条 `while(true)` 线程仍然每秒醒 40 次直到进程退出。
	/// 现在置退出位 + 唤醒 + Join + 置 null，线程真正结束、引用可被回收。
	/// </summary>
	private void StopGlass()
	{
		_glassRunning = false;
		_glassWantVisible = false;

		/* 先让线程退出，再拿锁销毁：顺序反过来的话，渲染线程可能正卡在
		 * `lock (_glassLock)` 里等锁，而我们在锁内等它退出 → 死锁。 */
		_glassThreadExit = true;
		_glassWake.Set();

		lock (_glassLock)
		{
			if (_glass != IntPtr.Zero)
			{
				Core.Glass.LiquidGlass.SetVisible(_glass, false);
				Core.Glass.LiquidGlass.Destroy(_glass);
				_glass = IntPtr.Zero;
			}
			_glassVisibleNow = false;
			_glassParamsDirty = false;
			/* ★ T3：整层撤掉时把液态静音状态一并复位 —— 下一层玻璃必须从"活的"开始，
			 * 否则 `busy != _glassLiquidMuted` 第一次比较不成立，Liquid 会一直是 0。 */
			_glassLiquidMuted = false;
		}
		_glassCursorPrimed = false;

		/* ★ 2026-12-04：玻璃整层没了 —— 底板必须重新顶回去。
		 * 不顶的话面板就是"1/255 的命中色 + 没有玻璃" = 一个全透明的洞
		 * （锁屏 / 远程桌面 / 驱动重置让抓屏连续失败 30 帧就会走到这里）。
		 * 本方法有两条调用路径：界面线程（OnClosed / 换主题）和渲染线程自己
		 * （连续失败 30 帧），所以用 BeginInvoke 统一投到界面线程再改 WPF 对象。 */
		_glassFirstFrame = false;
		try { Dispatcher.BeginInvoke(new Action(ApplyPanelTint)); }
		catch (Exception ex) { CoreLog.Swallow(ex, "玻璃撤掉后重铺底板"); }

		/* ★ 架构 2.6：Join + 置 null。
		 *
		 * ⚠ 自 Join 死锁：本方法有一条调用路径**来自渲染线程自己**
		 * （GlassLoop 里「连续 30 帧抓不到桌面 → StopGlass()」）。
		 * 那条路上绝不能 Join 自己 —— 只能置位，让循环在下一拍自然退出；
		 * 引用留给 `StartGlassLoop` 的 `IsAlive` 判断去认领。
		 *
		 * ⚠ 超时：`OnClosed` 在界面线程上跑，不能为了等一条后台线程白卡住。
		 * 正常情况下 `_glassWake.Set()` 已经把它叫醒，几毫秒就退出；
		 * 200ms 只是兜底 —— 真的超时也无所谓，它是 IsBackground 线程，
		 * 进程退出时由 CLR 回收。 */
		System.Threading.Thread? t = _glassThread;
		if (t != null && t != System.Threading.Thread.CurrentThread)
		{
			bool exited;
			try { exited = t.Join(200); }
			catch (Exception ex) { CoreLog.Swallow(ex, "等待玻璃出图线程退出"); exited = false; }

			/* ⚠ 只有**真的退出了**才置 null。Join 超时（线程还活着）时置 null 会让
			 * 下一次 `StartGlassLoop` 以为没有线程、再起一条 —— 两条渲染线程同时碰
			 * 同一块玻璃层。留着引用，`StartGlassLoop` 的 `IsAlive` 判断会正确地
			 * 拒绝重复起线程，直到它自己退出。 */
			if (exited) _glassThread = null;
		}
	}

	protected override void OnSourceInitialized(EventArgs e)
	{
		base.OnSourceInitialized(e);
		if (PresentationSource.FromVisual(this) is HwndSource hwndSource)
		{
			hwndSource.CompositionTarget.BackgroundColor = Colors.Transparent;
		}
		nint handle = new WindowInteropHelper(this).Handle;
		if (handle != IntPtr.Zero)
		{
			/* 窗口句柄一有就缓存：出图线程靠这个值调 GetWindowRect，
			 * 它自己**不能**去问 WPF 要句柄（会抛跨线程异常，见 _glassHwnd 的注释）。 */
			_glassHwnd = handle;
			int windowLong = NativeMethods.GetWindowLong(handle, -20);
			NativeMethods.SetWindowLong(handle, -20, windowLong | 0x80);
			WindowChrome.EnableRounded(this);
			ApplyPanelTint();
		}
	}

	public void InvalidateStyle()
	{
		_styleStamp = "";
	}

	// ---------------- T5：主题变化 → 重画 ----------------

	/// <summary>活着的 Qbar 窗口（弱引用）。窗口关掉就被回收，这里不会钉住它。</summary>
	private static readonly List<WeakReference<QbarWindow>> _liveWindows = new();

	private static int _themeRepaintCount;

	/// <summary>自检用：<c>ThemeManager.ThemeChanged</c> 一共打进来过多少次。</summary>
	internal static int ThemeRepaintCountForTest => Volatile.Read(ref _themeRepaintCount);

	/// <summary>
	/// 订阅一次全局主题事件（**类型级**，不是每个窗口各订一次）。
	///
	/// 为什么不用 `WindowChrome` 那套"窗口自己订阅 + window.Closed 里退订"：
	/// Qbar 窗口会随材质切换反复重建（`AppHost.EnsureQbar`），漏掉任意一条关闭路径
	/// 就是一个静态事件钉住整棵窗口树。这里用**弱引用表**，窗口死了下一拍自然出表，
	/// 没有"漏退订"这个失败模式；静态事件本身与类型同寿，不需要也不会被退订。
	///
	/// 为什么以前没这个问题：QbarWindow 从来没订阅过 `ThemeManager.ThemeChanged`
	/// （全工程只有 WindowChrome / TrayIcon / FavoriteCaptureWindow / TextPromptWindow 四家），
	/// 所以深浅色切换对**已经打开的**面板完全无效 —— 只有"重新打开"或者
	/// "重新加载配置"（`AppHost.ReloadAll` 里那句 `_qbar?.InvalidateStyle()`）才会重算。
	/// 而 `Mode.System` 下 1 秒轮询发现系统换色时，走的就是这条没人听的事件。
	/// </summary>
	static QbarWindow()
	{
		ThemeManager.ThemeChanged += OnAppThemeChanged;
	}

	private static void OnAppThemeChanged(bool dark)
	{
		Interlocked.Increment(ref _themeRepaintCount);

		/* 先快照再回调：MarkThemeStale 里可能重入（BeginInvoke 那条路），
		 * 不能在持锁/遍历中让窗口自己申请/注销。 */
		List<QbarWindow> alive = new();
		lock (_liveWindows)
		{
			_liveWindows.RemoveAll(w => !w.TryGetTarget(out _));
			foreach (WeakReference<QbarWindow> reference in _liveWindows)
			{
				if (reference.TryGetTarget(out QbarWindow? window)) alive.Add(window);
			}
		}
		foreach (QbarWindow window in alive)
		{
			try { window.MarkThemeStale(); }
			catch (Exception ex) { CoreLog.Swallow(ex, "主题变化后通知 Qbar"); }
		}
	}

	/// <summary>
	/// 主题变了：作废样式缓存，**可见时**立刻按新主题重算一遍。
	///
	/// 不可见就只作废、不重画 —— 下次 `Open()` 第一件事就是 `ApplyStyle()`，
	/// 那时主题、面板色、字体都已经换好了。为"立刻生效"去重画一个看不见的窗口
	/// 纯属浪费，还要在没有渲染目标的窗口上白跑一遍 WPF 资源查找。
	///
	/// 玻璃材质跟着重推（染色/亮度都是按主题算的），但**不强行出图**：
	/// `RefreshGlassAppearance` 自己会在不可见时早退，它才是"别为了立刻生效硬造一帧"的守门人。
	/// 底板那一层不用单独管 —— `ApplyStyle → ApplyPanelTint` 用的 `PendingGlassTint(_panelColor)`
	/// 与面板主色同源，面板主色刚在 `ApplyStyle` 里按新主题重算过。
	/// </summary>
	private void MarkThemeStale()
	{
		if (!Dispatcher.CheckAccess())
		{
			try { Dispatcher.BeginInvoke(new Action(MarkThemeStale)); }
			catch (Exception ex) { CoreLog.Swallow(ex, "主题变化后重画 Qbar（切回界面线程）"); }
			return;
		}

		_styleStamp = "";
		if (!IsVisible) return;
		ApplyStyle();
		RefreshGlassAppearance();
	}

	private void AttachEscInterceptor()
	{
		if (_host == null)
		{
			return;
		}
		if (_escInterceptor == null)
		{
			_escInterceptor = (int vk) =>
			{
				if (vk != 27)
				{
					return false;
				}
				((DispatcherObject)this).Dispatcher.BeginInvoke((Delegate)(Action)(() =>
				{
					HideQbar();
				}), Array.Empty<object>());
				return true;
			};
		}
		_host.Engine.KeyInterceptor = _escInterceptor;
	}

	private void DetachEscInterceptor()
	{
		if (_host != null && _escInterceptor != null && (object)_host.Engine.KeyInterceptor == _escInterceptor)
		{
			_host.Engine.KeyInterceptor = null;
		}
	}

	private void OnPanelMouseDown(object sender, MouseButtonEventArgs e)
	{
		if (e.ChangedButton != MouseButton.Left || _closing)
		{
			return;
		}
		object originalSource = e.OriginalSource;
		if (IsInteractiveDragSource((DependencyObject?)((originalSource is DependencyObject) ? originalSource : null)))
		{
			return;
		}
		nint handle = new WindowInteropHelper(this).Handle;
		if (handle != IntPtr.Zero && NativeMethods.GetCursorPos(out _dragCursor) && NativeMethods.GetWindowRect(handle, out _dragWindowRect))
		{
			_dragging = true;
			_dragMoved = false;
			Panel.Cursor = GrabClosedCursor;
			e.Handled = true;
			if (_dragPoll == null)
			{
				_dragPoll = CreateDragPoll();
			}
			_dragPoll.Start();
		}
	}

	private DispatcherTimer CreateDragPoll()
	{
		//IL_0001: Unknown result type (might be due to invalid IL or missing references)
		//IL_0006: Unknown result type (might be due to invalid IL or missing references)
		//IL_0014: Unknown result type (might be due to invalid IL or missing references)
		//IL_0027: Expected Obj, but got Unknown
		DispatcherTimer val = new DispatcherTimer((DispatcherPriority)5)
		{
			Interval = TimeSpan.FromMilliseconds(15L)
		};
		val.Tick += (object? _, EventArgs _) =>
		{
			PollDrag();
		};
		return val;
	}

	private void PollDrag()
	{
		if (!_dragging)
		{
			DispatcherTimer? dragPoll = _dragPoll;
			if (dragPoll != null)
			{
				dragPoll.Stop();
			}
		}
		else if (_closing || !IsVisible)
		{
			EndPanelDrag(cancel: true);
		}
		else if (IsDown(27))
		{
			EndPanelDrag(cancel: true);
		}
		else if (!IsDown(1))
		{
			EndPanelDrag(cancel: false);
		}
		else
		{
			if (!NativeMethods.GetCursorPos(out var lpPoint))
			{
				return;
			}
			int num = lpPoint.X - _dragCursor.X;
			int num2 = lpPoint.Y - _dragCursor.Y;
			if (_dragMoved || Math.Abs(num) >= 3 || Math.Abs(num2) >= 3)
			{
				nint handle = new WindowInteropHelper(this).Handle;
				if (handle != IntPtr.Zero)
				{
					_dragMoved = true;
					NativeMethods.SetWindowPos(handle, IntPtr.Zero, _dragWindowRect.Left + num, _dragWindowRect.Top + num2, 0, 0, 21u);
				}
			}
		}
	}

	private static Cursor LoadCursorAsset(string relative, Cursor fallback)
	{
		try
		{
			StreamResourceInfo resourceStream = Application.GetResourceStream(new Uri("pack://application:,,,/" + relative));
			if (resourceStream != null)
			{
				return new Cursor(resourceStream.Stream);
			}
			CoreLog.Warn("鼠标指针没打进程序：" + relative);
		}
		catch (Exception ex)
		{
			CoreLog.Warn("读鼠标指针失败（" + relative + "）：" + ex.Message);
		}
		return fallback;
	}

	private void EndPanelDrag(bool cancel)
	{
		if (!_dragging && !_dragMoved)
		{
			return;
		}
		_dragging = false;
		DispatcherTimer? dragPoll = _dragPoll;
		if (dragPoll != null)
		{
			dragPoll.Stop();
		}
		nint handle = new WindowInteropHelper(this).Handle;
		if (cancel)
		{
			if (_dragMoved && handle != IntPtr.Zero)
			{
				NativeMethods.SetWindowPos(handle, IntPtr.Zero, _dragWindowRect.Left, _dragWindowRect.Top, 0, 0, 21u);
			}
		}
		else if (_dragMoved)
		{
			RememberPosition();
			QbarOptions qbar = _host.Settings.Qbar;
			ScreenPlacement.PlaceAt(this, qbar.PositionX, qbar.PositionY);
		}
		_dragMoved = false;
		Panel.Cursor = GrabOpenCursor;
		if (!cancel && IsVisible)
		{
			Input.Focus();
			Keyboard.Focus(Input);
			RefreshBackdrop();
			/* 松手之后立刻出一帧：拖动期间为了不拖慢光标一直没出图（见 GlassLoop 的
			 * busy 分支），玻璃停在"最后一张旧背景"上。松手这一下正是用户盯着看的时候，
			 * 让它马上换成新位置的画面，别等 500ms 的空闲判定。 */
			_glassWarmFrames = 1;
		}
	}

	private void OnPanelMouseMove(object sender, MouseEventArgs e)
	{
		if (!_closing && !_dragging)
		{
			object originalSource = e.OriginalSource;
			bool flag = !IsInteractiveDragSource((DependencyObject?)((originalSource is DependencyObject) ? originalSource : null));
			Panel.Cursor = (flag ? GrabOpenCursor : null);
		}
	}

	private static bool IsInteractiveDragSource(DependencyObject? source)
	{
		for (DependencyObject val = source; val != null; val = ParentOf(val))
		{
			if (val is TextBoxBase)
			{
				return true;
			}
			if (val is ButtonBase)
			{
				return true;
			}
			if (val is ScrollBar)
			{
				return true;
			}
			if (val is Thumb)
			{
				return true;
			}
			if (val is ListBoxItem)
			{
				return true;
			}
			if (val is ListBox)
			{
				return true;
			}
			if (val is ScrollViewer)
			{
				return true;
			}
		}
		return false;
	}

	private static DependencyObject? ParentOf(DependencyObject d)
	{
		try
		{
			if (d is Visual || d is Visual3D)
			{
				return VisualTreeHelper.GetParent(d);
			}
		}
		catch (InvalidOperationException)
		{
		}
		if (d is FrameworkContentElement frameworkContentElement)
		{
			return frameworkContentElement.Parent;
		}
		if (d is FrameworkElement frameworkElement)
		{
			return frameworkElement.Parent;
		}
		return null;
	}

	private void RememberPosition()
	{
		if (_host != null && ScreenPlacement.TryGetFraction(this, out var fx, out var fy))
		{
			QbarOptions qbar = _host.Settings.Qbar;
			qbar.CustomPosition = true;
			qbar.PositionX = Math.Round(fx, 4);
			qbar.PositionY = Math.Round(fy, 4);
			_host.SaveSettings();
		}
	}

	public void ResetPosition()
	{
		if (_host != null)
		{
			QbarOptions qbar = _host.Settings.Qbar;
			qbar.CustomPosition = false;
			qbar.PositionX = 0.5;
			qbar.PositionY = 0.3;
			_host.SaveSettings();
		}
	}

	public void Open(string? prefill = null)
	{
		//IL_0052: Unknown result type (might be due to invalid IL or missing references)
		//IL_0057: Unknown result type (might be due to invalid IL or missing references)
		if (_closing)
		{
			ReopenFromFade();
		}

		/* ★ 2026-12-03：一打开就告诉引擎"片段展开归我"。
		 *
		 * 必须在 Show/抢焦点**之前**：面板一出现用户就开始打字，闸门要是晚一步，
		 * 那几颗键会先进引擎的片段缓冲（引擎此时还以为前台是上一个程序），
		 * 下一个空格就可能两边各展开一次。放在这里最早，也最省事。 */
		HoldSnippetScope();

		/* 新一局：上一局残留的"刚按过分隔符"作废（用户可能是在组字中途关掉了面板）。 */
		_snippetSeparatorAtMs = 0;
		_snippetSeparatorViaIme = false;

		/* ★ T6：组字状态必须一起清。
		 *
		 * 上一局如果是在**组字中途**被关掉的（Esc / 点到面板外面），`CompositionEnd`
		 * 就永远不会来，`_imeComposing` 会一直停在 true —— 之后每一次 TextChanged
		 * 都在 `if (_imeComposing) { …; return; }` 那一行被吃掉：别名不展开、查询不刷新，
		 * 整个面板看起来"功能没了"，而原因只是上一次关窗时正好在打字。
		 * `_pendingQueryAfterComposition` 同理（留着会让下次组字多排一次查询）。 */
		_imeComposing = false;
		_pendingQueryAfterComposition = false;
		_snippetImeCommitAtMs = 0;
		/* ★ 2026-12-12：组字起始时刻 + "待补判"也必须一起清 ——
		 * 上一局若在提交那一刻被关掉，排队的那次补判会落到**新一局**上：
		 * 新局里用户刚打了半截触发词，就会拿上一局的窗口把它展开掉。 */
		_imeCompositionStartMs = 0;
		_imeKeySeenAtMs = 0;
		_snippetImePendingRecheckMs = 0;
		_imeRecheckQueued = false;
		/* 上一局按过的 Esc 也一起清：否则关窗那一刻按的 Esc 会把新局第一次
		 * 组字提交判成"取消"（600ms 内开新局是完全可能的：Esc 收起 → 立刻再唤出）。 */
		_imeCancelAtMs = 0;
		/* 同理：上一局留下"还在组字"的记账（见 _imeHadComposition）会让下一局
		 * 第一个字符就被当成"输入法提交"，于是刚打完触发词就自己展开。 */
		_imeHadComposition = false;

		_imeApplied = false;
		_imeKey = "";
		_imeAt = DateTime.MinValue;
		/* 新一局：目标与重按次数清空。否则「上一局已经按过一次」的记账会让这一次
		 * 一次都不按（v1.7.60~62 的 `_imeShiftedEnglish` 就是这个毛病）。 */
		_imeTarget = "";
		_imeTaps = 0;
		_imeNote = "";
		_imeRetry = 0;
		ApplyStyle();
		ClearChip();
		ResetFilterChip();
		/* 只是打开面板：**不要**在这里唤醒文件索引（v1.7.75）。
		 * 绝大多数时候用户是来查别名/剪贴板/词条的，为了这个把 300MB 索引打开
		 * 等于把"按需"又变回常驻。真正搜文件时（StartFileQuery）才 Start()。 */
		QbarIndex.Arm();
		WindowService.InvalidateWindowSearchCache();
		if (!IsVisible)
		{
			Rect workArea = SystemParameters.WorkArea;
			Left = workArea.Left + (workArea.Width - Width) / 2.0;
			Top = workArea.Top + workArea.Height * 0.22;
			Show();
			try
			{
				UpdateLayout();
			}
			catch
			{
			}
			nint foregroundWindow = NativeMethods.GetForegroundWindow();
			QbarOptions qbar = _host.Settings.Qbar;
			if (qbar.CustomPosition)
			{
				ScreenPlacement.PlaceAt(this, qbar.PositionX, qbar.PositionY, foregroundWindow);
			}
			else
				ScreenPlacement.Place(this, ScreenPlacement.Anchor.UpperCenter, 12.0, 12.0, foregroundWindow);
		}
		_openedAt = DateTime.Now;
		AttachEscInterceptor();
		StartOutsideWatch();
		/* 位置在 Show + Place 之后才定下来，玻璃层要在这一刻才拿得到正确矩形。 */
		EnsureGlass();
		string text = prefill ?? "";
		SetInputText(text);
		if (text.Length > 0 && TryMakeChip() && _chip != null)
		{
			SetInputText("");
			RunQuery();
		}
		else
		{
			RunQuery();
		}
		BeginForceFocus();
		Input.Focus();
		Keyboard.Focus(Input);
		Input.CaretIndex = Input.Text.Length;
		/* ★ 2026-12-03 现场：面板打开后约半秒，前台会被别的东西抢回去
		 * （日志实证：打字那一刻 `GetForegroundWindow()` 是 explorer.exe，
		 * 按键全进了桌面，搜索框一个字都没收到，用户以为"别名不触发"）。
		 * `BeginForceFocus` 的重试 20×20ms ≈ 400ms 就停了，正好差这一点。
		 * 这里再补两次延迟复抢，只在"窗口还开着、但前台已经不是它"时动手。 */
		ScheduleRefocus(0);
		/* `_imeKey` / `_imeAt` 故意**不清**：那是「刚才按过一下、正等回读」的账。
		 * 清掉会让紧接着的这次判定再按一下 —— 中/英各按一次等于什么都没做。 */
		if (IsActive)
		{
			_imeApplied = ApplyImePreference();
		}
		QueueImePreference(120);
		RefreshBackdrop();

		/* ★ 2026-12-03：**先把这一帧的布局结算掉，再开始动画**。
		 *
		 * `SizeToContent=Height` 的高度是"内容量出来的"，而内容是在
		 * `Show()` 之后才填进去的（`RunQuery` → `ApplyResults`）。以前这里直接
		 * `PlayShowAnimation()` 收尾：窗口先用上一局的旧高度出图，等到下一个布局
		 * 周期才把高度改过来 —— 用户看到的就是"弹出来只有上半截，打字之后才齐"。
		 * 打字的每一次 TextChanged 都会重排一次，所以"一打字就正常"。
		 *
		 * `UpdateLayout()` 是同步的：它会在本函数返回前把窗口按新内容重新量一遍，
		 * 于是**第一个真正呈现出去的帧**就是最终形状，不再有那一下跳。
		 * 顺带把行配色补上（见 ApplyRowPalette：它只染已经实例化出来的 TextBlock，
		 * 首次弹出时虚拟化容器还没生成，早一步调用等于什么都没染）。 */
		SettleFirstFrame();

		PlayShowAnimation();
	}

	/// <summary>
	/// 弹出前把首帧结算到位：窗口高度、面板裁剪、行配色、容器实例化。
	///
	/// 只在 <see cref="Open"/> 里调用一次（界面线程）。任何一步失败都不该影响弹出，
	/// 所以逐段 try —— 它只是"让第一帧更正确"，不是功能本身。
	/// </summary>
	private void SettleFirstFrame()
	{
		try
		{
			/* 窗口级重排：SizeToContent=Height 在这里结算成最终高度。
			 * 调两次是故意的：第一次让 ItemsControl 的虚拟化容器生成，
			 * 第二次让"容器生成后列表自己量出来的高度"再传回窗口。 */
			double before = ActualHeight;
			UpdateLayout();
			Results.UpdateLayout();
			UpdateLayout();

			/* 这一行是给"弹出时高度不对"留的证据：差值就是以前那一帧用旧高度出图的
			 * 高度差。正常应该很小（同一局反复唤起）；如果经常几十像素，说明又有人
			 * 在 Show 之后才往列表里塞东西 —— 直接顺着这条日志查。 */
			double after = ActualHeight;
			if (Math.Abs(after - before) > 1.0)
			{
				CoreLog.Info($"[Qbar] 首帧高度 {before:0} → {after:0}（这一段以前是用旧高度出图的）");
			}
		}
		catch (Exception ex) { CoreLog.Swallow(ex, "Qbar 首帧：窗口重排"); }

		try { ApplyPanelClip(Panel.RenderSize); }
		catch (Exception ex) { CoreLog.Swallow(ex, "Qbar 首帧：面板裁剪"); }

		try { ApplyRowPalette(); }
		catch (Exception ex) { CoreLog.Swallow(ex, "Qbar 首帧：行配色"); }

		/* 高度刚刚才定下来 —— 玻璃层要按**最终**矩形再对一次。
		 * EnsureGlass() 在 RunQuery 之前就调过了，那时窗口还是旧高度：
		 * 液态磨砂主题下"底板比面板短一截"就是这么来的（下一拍才被渲染线程纠回来）。 */
		try { TrySyncGlassRectNow(); }
		catch (Exception ex) { CoreLog.Swallow(ex, "Qbar 首帧：玻璃矩形"); }

		try { Panel.InvalidateVisual(); }
		catch (Exception ex) { CoreLog.Swallow(ex, "Qbar 首帧：重绘"); }
	}

	/// <summary>
	/// 尽力**立刻**把玻璃层矩形对齐到当前窗口（界面线程）。
	///
	/// `TryEnter(…, 0)`：渲染线程正在抓屏+模糊时抢不到锁就放弃 ——
	/// 它自己下一拍会 `GetWindowRect`，最多晚 25ms；界面线程绝不在这里等锁。
	/// </summary>
	private void TrySyncGlassRectNow()
	{
		if (_glass == IntPtr.Zero) return;
		if (!Monitor.TryEnter(_glassLock)) return;
		try { SyncGlassRectLocked(); }
		catch (Exception ex) { CoreLog.Swallow(ex, "同步玻璃矩形"); }
		finally { Monitor.Exit(_glassLock); }
	}

	public void OpenForRender(string keyword, string? tail = null)
	{
		Open("");
		SetInputText(keyword);
		if (!TryMakeChip())
		{
			RunQuery();
		}
		if (!string.IsNullOrEmpty(tail))
		{
			SetInputText(tail);
		}
		RunQuery();
	}

	public void OpenForRenderFilter(string keyword, string? tail = null)
	{
		Open("");
		SetInputText(keyword);
		if (!TryMakeFilterChip())
		{
			RunQuery();
		}
		if (!string.IsNullOrEmpty(tail))
		{
			SetInputText(tail);
		}
		RunQuery();
	}

	public void OpenFileSearch(string? filterId, string? query = null)
	{
		Open("");
		if (!string.IsNullOrEmpty(filterId))
		{
			QbarFilter qbarFilter = QbarFilterCatalog.Create(_host.Settings.Qbar.Filters).All.FirstOrDefault((QbarFilter f) => string.Equals(f.Id, filterId, StringComparison.Ordinal));
			if (qbarFilter != null)
			{
				SetInputText(qbarFilter.Keyword + ":");
				ApplyFilter(qbarFilter.Id);
			}
		}
		if (!string.IsNullOrEmpty(query))
		{
			SetInputText(query);
			RunQuery();
		}
	}

	public void OpenDictionary(string? word = null)
	{
		Open("");
		QbarCommand qbarCommand = DictionaryLauncher.EffectiveCommand(_host.Settings.Qbar.Commands);
		string inputText = (string.IsNullOrWhiteSpace(qbarCommand?.Keyword) ? "ol" : qbarCommand.Keyword.Trim());
		SetInputText(inputText);
		if (!TryMakeChip())
		{
			RunQuery();
		}
		if (!string.IsNullOrEmpty(word))
		{
			SetInputText(word);
			RunQuery();
		}
	}

	public void OpenForRenderQuery(string text)
	{
		Open("");
		SetInputText(text);
		RunQuery();
	}

	public void ParkOffScreenForRender()
	{
		Left = -32000.0;
		Top = -32000.0;
		nint handle = new WindowInteropHelper(this).Handle;
		if (handle != IntPtr.Zero)
		{
			NativeMethods.SetWindowPos(handle, IntPtr.Zero, -20000, -20000, 0, 0, 21u);
		}
	}

	private void PlayShowAnimation()
	{
		Panel.BeginAnimation(UIElement.OpacityProperty, null);
		Panel.Opacity = 1.0;
		DoubleAnimation animation = new DoubleAnimation(12.0, 0.0, TimeSpan.FromMilliseconds(150L))
		{
			EasingFunction = new CubicEase
			{
				EasingMode = EasingMode.EaseOut
			}
		};
		Slide.BeginAnimation(TranslateTransform.YProperty, animation);
	}

	private void ReopenFromFade()
	{
		Panel.BeginAnimation(UIElement.OpacityProperty, null);
		Panel.Opacity = 1.0;
		_closing = false;
	}

	protected override void OnClosed(EventArgs e)
	{
		/* ★ T5：从主题通知的弱引用表里摘掉自己。
		 * 表本身会清理死引用（OnAppThemeChanged 开头那次 RemoveAll），
		 * 这里主动摘是为了"窗口关了就别再被遍历到"立刻成立，不依赖下一次主题变化。 */
		lock (_liveWindows)
		{
			_liveWindows.RemoveAll(w => w.TryGetTarget(out QbarWindow? t) && ReferenceEquals(t, this));
		}

		/* 窗口真的被拆掉（换主题重建、程序退出）：闸门无论如何都要还回去。
		 * HideQbar 已经还过一次也没关系 —— ReleaseSnippetScope 是幂等的。 */
		ReleaseSnippetScope();
		StopGlass();
		_closing = true;
		DetachEscInterceptor();
		StopFocusTimer();
		StopOutsideWatch();
		_suggestTimer.Stop();
		_queryTimer.Stop();
		DispatcherTimer? imeTimer = _imeTimer;
		if (imeTimer != null)
		{
			imeTimer.Stop();
		}
		DispatcherTimer? imeVerify = _imeVerify;
		if (imeVerify != null)
		{
			imeVerify.Stop();
		}
		DispatcherTimer? dragPoll = _dragPoll;
		if (dragPoll != null)
		{
			dragPoll.Stop();
		}
		base.OnClosed(e);
	}

	public void HideQbar()
	{
		/* ★ 2026-12-03：面板一收起就把片段展开**还回引擎**。
		 *
		 * 必须放在下面那条 `!IsVisible || _closing` 早退**之前**：
		 * 淡出动画期间 `_closing == true`，那时再调一次 HideQbar（失活、点外面、
		 * Esc 三条路都可能连着重入）会直接返回 —— 闸门就卡在打开状态，
		 * 用户回到记事本打 `;ipdv ` 也再不会展开，而这看起来完全像"别名坏了"。 */
		ReleaseSnippetScope();

		/* 收起只隐藏玻璃层，不销毁：下次唤起省掉"建 D3D 设备 + 建桌面复制会话"的百来毫秒。 */
		HideGlass();
		if (!IsVisible || _closing)
		{
			return;
		}
		DispatcherTimer? imeTimer = _imeTimer;
		if (imeTimer != null)
		{
			imeTimer.Stop();
		}
		DispatcherTimer? imeVerify = _imeVerify;
		if (imeVerify != null)
		{
			imeVerify.Stop();
		}
		DetachEscInterceptor();
		StopFocusTimer();
		StopOutsideWatch();
		_closing = true;
		DoubleAnimation doubleAnimation = new DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(90L));
		doubleAnimation.Completed += (object? _, EventArgs _) =>
		{
			if (_closing)
			{
				Hide();
				Panel.BeginAnimation(UIElement.OpacityProperty, null);
				Panel.Opacity = 1.0;
				_closing = false;
			}
		};
		Panel.BeginAnimation(UIElement.OpacityProperty, doubleAnimation);
	}

	private bool TryRunQuickCommand()
	{
		QbarService.QuickCommand quickCommand = QbarService.FindQuickCommand(Input.Text);
		if (quickCommand == null)
		{
			return false;
		}
		ExecuteResult(QbarService.ToResult(quickCommand));
		return true;
	}

	private bool TryMakeChip()
	{
		if (_chip != null)
		{
			return false;
		}
		string text = Input.Text.Trim();
		if (text.Length == 0)
		{
			return false;
		}
		QbarChip qbarChip = _host.Qbar.ResolveChip(text);
		if (qbarChip == null)
		{
			return false;
		}
		if (qbarChip.Kind == ChipKind.Web && !string.IsNullOrWhiteSpace(qbarChip.Value))
		{
			ClearChip();
			SetInputText(qbarChip.Value);
			Input.Focus();
			Input.CaretIndex = Input.Text.Length;
			RunQuery();
			return true;
		}
		SetChip(qbarChip);
		SetInputText("");
		RunQuery();
		return true;
	}

	private void SetChip(QbarChip chip)
	{
		_chip = chip;
		string text;
		if (chip.Note.Length > 0)
		{
			text = chip.Note;
		}
		else
		{
			text = (chip.HasIcon ? "" : chip.Label);
		}
		ChipLabel.Text = text;
		ChipLabel.Visibility = ((text.Length == 0) ? Visibility.Collapsed : Visibility.Visible);
		Input.IsReadOnly = chip.Kind == ChipKind.Web;
		Input.IsReadOnlyCaretVisible = chip.Kind != ChipKind.Web;
		if (chip.HasIcon)
		{
			ChipIcon.Source = chip.Icon;
			ChipIconBox.Visibility = Visibility.Visible;
			ChipInitialBox.Visibility = Visibility.Collapsed;
		}
		else
		{
			ChipIcon.Source = null;
			ChipIconBox.Visibility = Visibility.Collapsed;
			ChipInitialBox.Visibility = Visibility.Visible;
			ChipInitial.Text = chip.Initial;
			ChipInitialBox.Background = new SolidColorBrush(chip.Accent);
			ChipInitial.Foreground = Frozen(BestTextOn(chip.Accent));
			ChipKind kind = chip.Kind;
			if ((kind == ChipKind.Run || kind == ChipKind.Command) ? true : false)
			{
				ImageSource imageSource = IconCache.FromExecutable(chip.Value);
				if (imageSource != null)
				{
					SetChipIcon(imageSource);
				}
			}
			else if (chip.Kind == ChipKind.Web)
			{
				IconCache.LoadWebIconAsync(chip.Value, (ImageSource? image) =>
				{
					if (image != null)
					{
						((DispatcherObject)this).Dispatcher.BeginInvoke((Delegate)(Action)(() =>
						{
							if (_chip == chip)
							{
								SetChipIcon(image);
							}
						}), Array.Empty<object>());
					}
				});
			}
		}
		ChipBox.Visibility = Visibility.Visible;
		TextBlock modeIcon = ModeIcon;
		modeIcon.Text = chip.Kind switch
		{
			ChipKind.Search => "\ue721", 
			ChipKind.Web => "\ue774", 
			_ => "\ue756", 
		};
		UpdateMode();
		if (IsActive)
		{
			_imeApplied = ApplyImePreference();
		}
		QueueImePreference(100);
	}

	private void SetChipIcon(ImageSource image)
	{
		ChipIcon.Source = image;
		ChipIconBox.Visibility = Visibility.Visible;
		ChipInitialBox.Visibility = Visibility.Collapsed;
	}

	private void ClearChip()
	{
		HideSuggestions();
		_chip = null;
		Input.IsReadOnly = false;
		Input.IsReadOnlyCaretVisible = true;
		ChipBox.Visibility = Visibility.Collapsed;
		ChipIcon.Source = null;
		ModeIcon.Text = "\ue721";
	}

	private void RemoveChip()
	{
		if (_chip != null)
		{
			ClearChip();
			SetInputText("");
			RunQuery();
			Input.Focus();
			Input.CaretIndex = 0;
			if (IsActive)
			{
				_imeApplied = ApplyImePreference();
				QueueImePreference(100);
			}
		}
	}

	private void OnChipClose(object sender, RoutedEventArgs e)
	{
		RemoveChip();
	}

	private void OnExpandClick(object sender, RoutedEventArgs e)
	{
		try
		{
			QbarExpandWindow qbarExpandWindow = new QbarExpandWindow(_host, Input.Text);
			HideQbar();
			qbarExpandWindow.Show();
			qbarExpandWindow.Activate();
		}
		catch (Exception ex)
		{
			CoreLog.Swallow(ex, "展开文件搜索窗口");
		}
	}

	private void SetInputText(string text)
	{
		_suppressTextChanged = true;
		Input.Text = text;
		Input.CaretIndex = text.Length;
		_suppressTextChanged = false;
	}

	private void OnWindowKeyDown(object sender, KeyEventArgs e)
	{
		//IL_0001: Unknown result type (might be due to invalid IL or missing references)
		//IL_0008: Invalid comparison between Unknown and I4
		//IL_00bb: Unknown result type (might be due to invalid IL or missing references)
		//IL_00c1: Invalid comparison between Unknown and I4
		//IL_00ec: Unknown result type (might be due to invalid IL or missing references)
		//IL_00f2: Invalid comparison between Unknown and I4
		//IL_0059: Unknown result type (might be due to invalid IL or missing references)
		//IL_005e: Unknown result type (might be due to invalid IL or missing references)
		//IL_005f: Unknown result type (might be due to invalid IL or missing references)
		//IL_0062: Invalid comparison between Unknown and I4
		//IL_0064: Unknown result type (might be due to invalid IL or missing references)
		//IL_0067: Invalid comparison between Unknown and I4
		//IL_008f: Unknown result type (might be due to invalid IL or missing references)
		//IL_0095: Invalid comparison between Unknown and I4
		//IL_0074: Unknown result type (might be due to invalid IL or missing references)
		//IL_007b: Invalid comparison between Unknown and I4
		/* DEBUG-QBTEXT 第二档（`CLP_QBTEXT=2`）：窗口级每一个键都记一条。
		 *
		 * 位置在**最前面**（比 Esc 记账还早，也不设 `e.Handled`、不 return）：
		 * 后面那几十个分支每一个 `return` 都可能把键吃掉，而在排查"这个键到底有没有到我们手上、
		 * 带的是什么形状"时，**被吃掉的那些键恰恰是最需要看见的**。
		 * 关掉时只花一次静态字段读（拼字符串全在 if 里面）。 */
		if (QbarTextTraceOn)
		{
			CoreLog.Info($"[Qbar流] 窗口键 key={e.Key}({(int)e.Key}) " +
						 $"输入法键={e.ImeProcessedKey}({(int)e.ImeProcessedKey}) " +
						 $"修饰={Keyboard.Modifiers} 组字={_imeComposing}");
		}

		/* ★ 2026-12-12：Esc = "用户取消了这次组字"的证据，**只记账、不拦、不改任何既有行为**。
		 *
		 * 位置：窗口级 `PreviewKeyDown` 的最前面（比下面 Enter / 方向键 / 退格那几个分支都早），
		 * 而且刻意**不设 `e.Handled`、不 return** —— Esc 在 Qbar 里的既有行为（收起面板、
		 * 退出拖拽、退出文件菜单）一个字都不动，这里只是抄一份时间戳。
		 * 消费点只有两个：`OnCompositionEnd`（判这次 End 算不算提交）和
		 * `RecheckImeCommitExpansion`（Esc 落在 End 之后、补判之前那种时序）。
		 *
		 * 两个形状都要认：中文输入法接管时 `e.Key` 是 `Key.ImeProcessed`，真实键在
		 * `ImeProcessedKey` 里 —— "取消组字"真正走的就是那一条。
		 */
		if (e.Key == Key.Escape || (e.Key == Key.ImeProcessed && e.ImeProcessedKey == Key.Escape))
		{
			_imeCancelAtMs = Environment.TickCount64;
		}

		if ((int)e.Key == 13)
		{
			if (_appliedFilter != null)
			{
				ClearFilter();
			}
			else if (_menuFile != null)
			{
				CloseFileMenu();
			}
			else if (_suggestVisible)
			{
				HideSuggestions();
			}
			else
			{
				HideQbar();
			}
			e.Handled = true;
			return;
		}
		if (_menuFile == null && _suggestVisible)
		{
			Key key = e.Key;
			if (((int)key == 24 || (int)key == 26) ? true : false)
			{
				MoveSuggestion(((int)e.Key == 26) ? 1 : (-1));
				e.Handled = true;
				return;
			}
			if ((int)e.Key == 6 && SuggestList.SelectedItem is string suggestion)
			{
				AcceptSuggestion(suggestion);
				e.Handled = true;
				return;
			}
		}
		if ((int)e.Key == 2 && _appliedFilter != null && Input.Text.Length == 0)
		{
			ClearFilter();
			e.Handled = true;
		}
		else if ((int)e.Key == 2 && _chip != null && Input.Text.Length == 0)
		{
			RemoveChip();
			e.Handled = true;
		}
	}

	private void OnInputKeyDown(object sender, KeyEventArgs e)
	{
		//IL_0001: Unknown result type (might be due to invalid IL or missing references)
		//IL_0008: Invalid comparison between Unknown and I4
		//IL_0021: Unknown result type (might be due to invalid IL or missing references)
		//IL_0028: Invalid comparison between Unknown and I4
		//IL_000a: Unknown result type (might be due to invalid IL or missing references)
		//IL_0010: Invalid comparison between Unknown and I4
		//IL_002a: Unknown result type (might be due to invalid IL or missing references)
		//IL_0030: Invalid comparison between Unknown and I4
		//IL_00a3: Unknown result type (might be due to invalid IL or missing references)
		//IL_00a8: Unknown result type (might be due to invalid IL or missing references)
		//IL_00a9: Unknown result type (might be due to invalid IL or missing references)
		//IL_00ab: Invalid comparison between Unknown and I4
		//IL_00d1: Unknown result type (might be due to invalid IL or missing references)
		//IL_00d6: Unknown result type (might be due to invalid IL or missing references)
		//IL_00d7: Unknown result type (might be due to invalid IL or missing references)
		//IL_00d9: Unknown result type (might be due to invalid IL or missing references)
		//IL_00f3: Expected I4, but got Unknown
		//IL_00ad: Unknown result type (might be due to invalid IL or missing references)
		//IL_00b0: Invalid comparison between Unknown and I4
		//IL_00f3: Unknown result type (might be due to invalid IL or missing references)
		//IL_00f6: Invalid comparison between Unknown and I4
		//IL_00b2: Unknown result type (might be due to invalid IL or missing references)
		//IL_00b5: Invalid comparison between Unknown and I4
		//IL_00f8: Unknown result type (might be due to invalid IL or missing references)
		//IL_00fb: Unknown result type (might be due to invalid IL or missing references)
		//IL_0125: Expected I4, but got Unknown

		/* ★ 2026-12-12：记下"这一下按键是不是输入法接管的那一下"。
		 *
		 * 位置刻意放在**所有早退之前**：后面几十个分支里任何一个 `e.Handled = true` 都会
		 * 把这条证据吞掉，而它正是"提交判定"的第三条来源（见 IsRealImeCommit 的 ③）。
		 *
		 * 两个方向都要处理（见 ImeKeyEvidenceAfter）：不是 ImeProcessed 的按键必须把证据
		 * **清 0** —— 否则"刚提交完中文、紧接着切英文逐字敲 ;ipdv"会捡到那条过期证据，
		 * 触发词刚打完就自动展开（v1.9.1 那条回归换个入口重放）。
		 */
		/* DEBUG-QBTEXT 第二档：输入框级的键 —— 与上一行窗口级那一条对照着看，
		 * 才能分清"键被窗口层吃掉了"和"键进了输入框但判据没认出来"。
		 * `是分隔键` 直接写 <see cref="IsSeparatorKey"/> 的结论（只记账，不改它）。 */
		if (QbarTextTraceOn)
		{
			CoreLog.Info($"[Qbar流] 输入键 key={e.Key}({(int)e.Key}) " +
						 $"输入法键={e.ImeProcessedKey}({(int)e.ImeProcessedKey}) " +
						 $"修饰={Keyboard.Modifiers} 组字={_imeComposing} " +
						 $"是分隔键={IsSeparatorKey(e)}");
		}

		_imeKeySeenAtMs = ImeKeyEvidenceAfter(e.Key == Key.ImeProcessed, Environment.TickCount64);

		/* 顺手把"刚提交过组字"的 600ms 窗口关掉：**普通按键出现 = 文本已经往前走了**。
		 *
		 * 不关的后果是一个真实的"没按空格就展开"：用户先用输入法打出一个全角 `；`（对输入法
		 * 来说那是一次提交，窗口开 600ms），紧接着切英文逐字敲 `ipdv` —— 4 次按键大约
		 * 300~500ms，最后一颗 `v` 落屏时窗口还没过期，`OnInputChanged` 会按
		 * `SnippetImeCommitFresh` 把 `；ipdv` 当成"提交时分隔符丢了"直接展开。
		 *
		 * 门闩取 "不是 ImeProcessed 且当前不在组字"：输入法自己派发的那些键（含被拿去提交
		 * 组字的那颗空格）一律不清，因为那一次的提交还没换算成文本。 */
		if (e.Key != Key.ImeProcessed && !_imeComposing)
		{
			_snippetImeCommitAtMs = 0;
		}

		/* ★ 2026-12-03：空格 = 别名的分隔符，必须在**输入法之后、文本框之前**处理。
		 *
		 * 为什么不能只靠 TextChanged（见 TryExpandSnippetInPlace 的 separatorPending）：
		 * 现场实测 `CLP_QBTEXT=1` 抓到的文本变化是
		 *   `；ipdv`  →  （下一轮开始）`；ipdv；`
		 * —— 中间那颗空格**一个字符都没落进控件**（中文输入法把它拿去提交组字了）。
		 * 也就是说"等文本里出现空格再展开"这条路在真机上永远等不到。
		 *
		 * ⚠ 但也**不能**在组字期间把它拦下来：那一下是输入法用来提交候选的，
		 * 拦掉等于把用户的拼音卡在半空（实测现场：面板里留下一串
		 * `i'p'dv';'i'pd'v` 的残骸，第二轮直接乱掉）。
		 * 所以分两种情况：
		 *   · 没在组字 → 当场展开并吞掉这一颗空格（干净，屏幕上连空格都不会闪一下）；
		 *   · 正在组字 → 只记一笔"用户按了分隔符"，让输入法照常提交；
		 *     等提交完成（TextChanged 里 _imeComposing 已经变 false）再按落屏的文本判一次。
		 *
		 * 三个前提：无修饰键（Ctrl+Space / Alt+Space 是别人的）、空格键、
		 * 命中才 Handled（没命中就把键原样交下去，用户打空格不受影响）。 */
		if (IsSeparatorKey(e) && Keyboard.Modifiers == ModifierKeys.None)
		{
			/* 不管后面走哪条路，先把"刚刚按过分隔符"记下来 ——
			 * 输入法提交/文本收敛那一刻可能不再有 TextChanged，
			 * 只有靠这个时间窗，后面任意一次文本变化都能重新判一次。
			 * 同时记下"按的那一刻是不是在组字"：那决定这个窗口要多长
			 * （组字时主次会颠倒，提交可能晚上两秒，见 SnippetSeparatorFresh）。 */
			_snippetSeparatorAtMs = Environment.TickCount64;
			_snippetSeparatorViaIme = _imeComposing;

			if (QbarTextDebugOn)
			{
				CoreLog.Info($"[Qbar按键] 空格 key={e.Key}({(int)e.Key}) ime={e.ImeProcessedKey}({(int)e.ImeProcessedKey}) " +
							 $"组字={_imeComposing} 文本=[{Escaped(Input.Text)}]");
			}

			/* 没在组字 → 当场展开并吞掉这一颗空格（屏幕上连空格都不会闪一下）。
			 * 正在组字 → **绝不拦**：那一下是输入法用来提交候选的，
			 * 拦掉等于把用户的拼音卡在半空（实测现场：面板里留下一串
			 * `i'p'dv';'i'pd'v` 的残骸，下一轮直接乱掉）。
			 * 让输入法照常提交，等文本落定后的那一次 TextChanged 再判。 */
			if (!_imeComposing && TryExpandSnippetInPlace(separatorPending: true))
			{
				e.Handled = true;
				return;
			}
		}

		if ((int)e.Key == 59 && (int)Keyboard.Modifiers == 2)
		{
			PinSelected();
			e.Handled = true;
			return;
		}
		if ((int)e.Key == 47 && (int)Keyboard.Modifiers == 2)
		{
			QbarSearchOptions qbarSearchOptions = _host.Settings.Qbar.Search ?? new QbarSearchOptions();
			qbarSearchOptions.DebugPanel = !qbarSearchOptions.DebugPanel;
			_host.Settings.Qbar.Search = qbarSearchOptions;
			_host.SaveSettings();
			UpdateDebugPanel(_lastOutcome);
			e.Handled = true;
			return;
		}
		bool flag = _menuFile != null;
		Key key;
		if (flag)
		{
			key = e.Key;
			bool flag2 = (((int)key == 2 || (int)key == 13 || (int)key == 23) ? true : false);
			flag = flag2;
		}
		if (flag)
		{
			CloseFileMenu();
			e.Handled = true;
			return;
		}
		key = e.Key;
		switch ((int)key - 2)
		{
		case 1:
			if (TryMakeChip())
			{
				e.Handled = true;
				return;
			}
			if (TryMakeFilterChip())
			{
				e.Handled = true;
				return;
			}
			CompleteSelected();
			e.Handled = true;
			return;
		case 0:
			if (_chip != null && Input.Text.Length == 0)
			{
				RemoveChip();
				e.Handled = true;
			}
			return;
		case 4:
			if (_suggestVisible && SuggestList.SelectedItem is string suggestion)
			{
				AcceptSuggestion(suggestion);
				e.Handled = true;
			}
			else if (Results.SelectedItem is QbarItem qbarItem && ShouldCompleteOnEnter(qbarItem.Result))
			{
				CompleteSelected();
				e.Handled = true;
			}
			else
			{
				ExecuteSelected();
				e.Handled = true;
			}
			return;
		case 2:
		case 3:
			return;
		}
		if ((int)key != 13)
		{
			switch ((int)key - 18)
			{
			case 0:
				if (TryRunQuickCommand())
				{
					e.Handled = true;
				}
				else if (TryMakeChip())
				{
					e.Handled = true;
				}
				else if (TryMakeFilterChip())
				{
					e.Handled = true;
				}
				break;
			case 8:
				if (_suggestVisible)
				{
					MoveSuggestion(1);
					e.Handled = true;
				}
				else
				{
					MoveSelection(1);
					e.Handled = true;
				}
				break;
			case 6:
				if (_suggestVisible)
				{
					MoveSuggestion(-1);
					e.Handled = true;
				}
				else
				{
					MoveSelection(-1);
					e.Handled = true;
				}
				break;
			case 2:
				MoveSelection(5);
				e.Handled = true;
				break;
			case 1:
				MoveSelection(-5);
				e.Handled = true;
				break;
			case 3:
			case 4:
			case 5:
			case 7:
				break;
			}
		}
		else if (_suggestVisible)
		{
			HideSuggestions();
			e.Handled = true;
		}
		else
		{
			HideQbar();
			e.Handled = true;
		}
	}

	private static bool ShouldCompleteOnEnter(QbarResult r)
	{
		QbarKind kind = r.Kind;
		bool flag = (uint)(kind - 1) <= 2u;
		if (flag && r.Badge.Length > 0)
		{
			return r.Payload.Contains("{q}", StringComparison.Ordinal);
		}
		return false;
	}

	private void MoveSelection(int delta)
	{
		if (_items.Count != 0)
		{
			int selectedIndex = Math.Clamp(Results.SelectedIndex + delta, 0, _items.Count - 1);
			Results.SelectedIndex = selectedIndex;
			Results.ScrollIntoView(Results.SelectedItem);
		}
	}

	private void CompleteSelected()
	{
		HideSuggestions();
		if (Results.SelectedItem is QbarItem qbarItem)
		{
			QbarKind kind = qbarItem.Result.Kind;
			string text = (((uint)(kind - 1) > 2u || qbarItem.Result.Badge.Length <= 0) ? qbarItem.Result.Title : (qbarItem.Result.Badge + " "));
			string inputText = text;
			SetInputText(inputText);
			TryMakeChip();
			RunQuery();
		}
	}

	private bool TryGetSuggestionContext(out string keyword, out string engine)
	{
		keyword = "";
		engine = "auto";
		if (!IsVisible || _closing)
		{
			return false;
		}
		QbarOptions qbar = _host.Settings.Qbar;
		if (!qbar.SuggestEnabled)
		{
			return false;
		}
		QbarChip chip = _chip;
		if (chip == null || chip.Kind != ChipKind.Search)
		{
			return false;
		}
		if (QbarService.LooksLikeProgram(_chip.Value))
		{
			return false;
		}
		string text = (Input.Text ?? "").Trim();
		if (text.Length == 0)
		{
			return false;
		}
		keyword = text;
		engine = SuggestionEngines.Resolve(qbar.SuggestEngine, _chip.Value);
		return true;
	}

	private void CancelSuggestionRequest()
	{
		_suggestTimer.Stop();
		CancellationTokenSource suggestCts = _suggestCts;
		_suggestCts = null;
		if (suggestCts != null)
		{
			try
			{
				suggestCts.Cancel();
			}
			catch
			{
			}
			suggestCts.Dispose();
		}
		_suggestSeq++;
	}

	private void HideSuggestions()
	{
		CancelSuggestionRequest();
		_suggestVisible = false;
		SuggestList.ItemsSource = null;
		SuggestList.SelectedIndex = -1;
		SuggestBox.Visibility = Visibility.Collapsed;
	}

	private void ScheduleSuggestions()
	{
		CancelSuggestionRequest();
		if (!TryGetSuggestionContext(out string _, out string _))
		{
			HideSuggestions();
			return;
		}
		if (_suggestVisible)
		{
			HideSuggestions();
		}
		_suggestTimer.Start();
	}

	private async void OnSuggestTimerTick(object? sender, EventArgs e)
	{
		_suggestTimer.Stop();
		try
		{
			if (!TryGetSuggestionContext(out string keyword, out string engine))
			{
				HideSuggestions();
				return;
			}
			QbarOptions qbar = _host.Settings.Qbar;
			int max = Math.Clamp(qbar.SuggestMax, 1, 10);
			int ttl = Math.Clamp(qbar.SuggestCacheMinutes, 0, 1440);
			int millisecondsDelay = Math.Clamp(qbar.SuggestTimeoutMs, 200, 5000);
			if (SuggestionCache.TryGet(engine, keyword, ttl, max, out IReadOnlyList<string> items))
			{
				QbarWindow qbarWindow = this;
				IReadOnlyList<string> items2;
				if (items.Count <= max)
				{
					items2 = items;
				}
				else
				{
					IReadOnlyList<string> readOnlyList = items.Take(max).ToList();
					items2 = readOnlyList;
				}
				qbarWindow.ShowSuggestions(items2, engine, keyword);
				return;
			}
			int seq = ++_suggestSeq;
			CancellationTokenSource cts = (_suggestCts = new CancellationTokenSource());
			try
			{
				cts.CancelAfter(millisecondsDelay);
			}
			catch (ObjectDisposedException)
			{
				return;
			}
			IReadOnlyList<string> readOnlyList2;
			try
			{
				/* v1.7.86：把自定义联想的模板/Referer/Cookie 一起带进去。
				 * 每次查询都从设置现取，用户改完设置不用重启。 */
				SuggestEngineConfig cfg = SuggestEngineConfig.From(_host.Settings);
				cfg.Engine = engine;
				cfg.Max = max;
				readOnlyList2 = await SuggestionEngines.Create(cfg).QueryAsync(keyword, cts.Token);
			}
			catch
			{
				readOnlyList2 = Array.Empty<string>();
			}
			finally
			{
				if (_suggestCts == cts)
				{
					_suggestCts = null;
				}
				cts.Dispose();
			}
			if (seq == _suggestSeq)
			{
				if (readOnlyList2.Count == 0)
				{
					HideSuggestions();
					return;
				}
				SuggestionCache.Put(engine, keyword, ttl, max, readOnlyList2);
				ShowSuggestions(readOnlyList2, engine, keyword);
			}
		}
		catch (Exception ex2)
		{
			CoreLog.Swallow(ex2, "搜索联想");
			HideSuggestions();
		}
	}

	private void ShowSuggestions(IReadOnlyList<string> items, string engine, string keyword)
	{
		if (items.Count == 0 || !TryGetSuggestionContext(out string keyword2, out string engine2) || engine2 != engine || !string.Equals(keyword2, keyword, StringComparison.Ordinal))
		{
			HideSuggestions();
			return;
		}
		SuggestList.ItemsSource = items;
		SuggestList.SelectedIndex = -1;
		_suggestVisible = true;
		SuggestBox.Visibility = Visibility.Visible;
	}

	private void MoveSuggestion(int delta)
	{
		int count = SuggestList.Items.Count;
		if (count != 0)
		{
			int selectedIndex = SuggestList.SelectedIndex;
			int selectedIndex2 = ((selectedIndex >= 0) ? Math.Clamp(selectedIndex + delta, 0, count - 1) : ((delta <= 0) ? (count - 1) : 0));
			SuggestList.SelectedIndex = selectedIndex2;
			if (SuggestList.SelectedItem != null)
			{
				SuggestList.ScrollIntoView(SuggestList.SelectedItem);
			}
		}
	}

	private void AcceptSuggestion(string suggestion)
	{
		QbarChip chip = _chip;
		if (chip != null && chip.Kind == ChipKind.Search && !string.IsNullOrWhiteSpace(suggestion))
		{
			HideSuggestions();
			SetInputText(suggestion);
			RunQuery();
			if (Results.SelectedItem is QbarItem qbarItem)
			{
				ExecuteResult(qbarItem.Result);
			}
		}
	}

	private void OnSuggestionClick(object sender, MouseButtonEventArgs e)
	{
		if (_suggestVisible)
		{
			ListBox suggestList = SuggestList;
			object originalSource = e.OriginalSource;
			if ((ItemsControl.ContainerFromElement(suggestList, (DependencyObject)((originalSource is DependencyObject) ? originalSource : null)) as ListBoxItem)?.DataContext is string suggestion)
			{
				e.Handled = true;
				AcceptSuggestion(suggestion);
			}
		}
	}

	private void OnInputChanged(object sender, TextChangedEventArgs e)
	{
		/* DEBUG-QBTEXT 第二档：每一次文本变化都记一条，**包括被我们自己的闸门挡住的那些**
		 * （`抑制=`，所以这一行要写在 `if (!_suppressTextChanged)` 外面）。
		 *
		 * `尾部=` 是这一档最重要的那一栏：`；`(U+FF1B) 和 `;`(U+003B) 在日志里长得几乎一样，
		 * 而"输入法交进来的到底是哪个码位"正是前面几轮猜错的根源（见 <see cref="CodePoints"/>）。 */
		if (QbarTextTraceOn)
		{
			CoreLog.Info($"[Qbar流] 文本变化 文本长度={(Input.Text?.Length ?? 0)} " +
						 $"组字={_imeComposing} 抑制={_suppressTextChanged} " +
						 $"尾部={CodePoints(Input.Text, 8)}");
		}

		if (!_suppressTextChanged)
		{
			if (_menuFile != null)
			{
				CloseFileMenu();
			}
			if (_imeComposing)
			{
				_pendingQueryAfterComposition = true;
				return;
			}
			/* ★ 2026-12-03：就地展开别名。
			 *
			 * 为什么挂在 TextChanged 上、而不是只在 OnInputKeyDown 里拦空格：
			 * TextChanged 是"文字已经落进控件之后"的时点 —— 中文输入法组字期间
			 * TextBox 里根本没有那几个字母，组字提交之后才有，所以这里天然绕开了
			 * "组字串算不算屏幕上的字"这个问题（引擎那条链为了处理它写了上百行）。
			 * 而且天然幂等：每次文本变化都重新判一次，展开完就再也匹配不上。
			 *
			 * 三条路都走同一个判定（见 TryExpandSnippetInPlace）：
			 *   · 尾部真的带着空格（粘贴 / 输入法把空格一起提交上来）；
			 *   · 或者刚才那颗空格被输入法拿去提交了组字（见 `_snippetSeparatorAtMs`）；
			 *   · 或者**输入法刚刚提交完一次组字**（见 `_snippetImeCommitAtMs`，T6）。
			 *
			 * 第三条是 2026-12-04 晚补的：中文输入法在组字状态下派发的 KeyEventArgs 里
			 * `Key` 已是 `ImeProcessed`、`ImeProcessedKey` 又拿不到真实键值，前两条会
			 * **同时**落空 —— 那正是"全角触发符 + 输入法打 ipdv 不展开"的根因。
			 *
			 * 展开成功时方法内部已经排好了查询，这里直接 return —— 再排一遍
			 * 等于把文件索引问两次（Qbar 的查询是要走磁盘的）。 */
			if (TryExpandSnippetInPlace(SnippetSeparatorFresh || SnippetImeCommitFresh))
			{
				return;
			}
			ScheduleQuery();
			ScheduleSuggestions();
		}
	}

	// ---------------- 就地展开别名（2026-12-03） ----------------

	/// <summary>
	/// `CLP_QBTEXT` 打开了没有（档位 ≥ 1）：每次判定写一行 `[Qbar文本]`（见 <see cref="TryExpandSnippetInPlace"/>）。
	///
	/// 只在排查"面板里别名为什么不展开"时打开；默认关，钩子上/每次按键都不花时间
	/// （一次静态字段读，和 `CLP_SNIPDBG` 同一套做法）。
	/// </summary>
	private static bool QbarTextDebugOn => _qbarTextDebug >= 1;

	/// <summary>
	/// `CLP_QBTEXT=2`：在上面那一行的基础上，把**每个**按键 / 组字 / 文本变化也逐条写进日志（`[Qbar流]`）。
	///
	/// 为什么要有第二档：第一档只回答"判定那一刻看到了什么"。
	/// 而"输入法到底把哪些字符、以什么顺序、什么时候交进控件"这件事发生在**判定之前**，
	/// 前四轮修复每次都在这一层猜（`；`(U+FF1B) 与 `;`(U+003B) 在日志里长得几乎一样，
	/// 而它俩走的判据完全不同）。第二档就是补这一段：每个事件的键/码位/证据都摊开写。
	///
	/// 关掉时必须**零开销**：所有写日志的地方都先过这一位（一次静态字段读），
	/// 拼字符串的那些 `$"…"` 一律在 `if` 里面 —— 热路径上多一次字符串拼装是能摸出来的。
	/// </summary>
	private static bool QbarTextTraceOn => _qbarTextDebug >= 2;

	/// <summary>
	/// <c>CLP_QBTEXT</c> 的档位，0 = 关。
	///
	/// 抽成纯函数是因为"2 被当成 0/1"这种错法**完全看不出来**：日志照样有，
	/// 只是少了整条事件流 —— 而那正是这一轮要补的那份证据（和"全是绿的假数据"同一类事故）。
	/// `0/1/2` 以外的值一律按关处理：一个手写错的开关不该把日志量放大十倍。
	/// </summary>
	internal static int ParseQbarTextDebug(string? raw)
		=> raw == "1" ? 1 : raw == "2" ? 2 : 0;

	private static readonly int _qbarTextDebug =
		ParseQbarTextDebug(Environment.GetEnvironmentVariable("CLP_QBTEXT"));

	/// <summary>日志里把换行/制表符折成可见的转义，免得一行日志被正文切断。</summary>
	private static string Escaped(string? s)
		=> (s ?? "").Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t");

	/// <summary>
	/// 把文本**尾部**若干字符写成 `U+FF1B U+0069 …` 的形状（日志用；`tail ≤ 0` = 空串）。
	///
	/// 为什么要这个东西：`；`（U+FF1B）和 `;`（U+003B）在日志里几乎看不出区别，
	/// 而它们走的是完全不同的判据（全角折叠 / 半角原样）—— 前几轮"看到全角却当成半角"
	/// 的误判就是这么产生的。码位是唯一不会看错的那份证据。
	///
	/// 只取尾部就够：判定本身只看尾部窗口（见 `SnippetMatcher.Trim` 的 64 字上限），
	/// 而搜索框里可能有上万字，整段摊开写进日志既没用又毁可读性。
	/// 代理对按两个 code unit 写（本用途全是 ASCII / 全角标点，碰不到代理对）。
	/// </summary>
	internal static string CodePoints(string? s, int tail)
	{
		if (string.IsNullOrEmpty(s) || tail <= 0)
		{
			return "";
		}
		int from = Math.Max(0, s!.Length - tail);
		var sb = new StringBuilder((s.Length - from) * 7);
		for (int i = from; i < s.Length; i++)
		{
			if (sb.Length > 0)
			{
				sb.Append(' ');
			}
			sb.Append("U+").Append(((int)s[i]).ToString("X4"));
		}
		return sb.ToString();
	}

	/// <summary>
	/// 这一次按键是不是"空格"。
	///
	/// 为什么要看两个字段：输入法接管的时候 WPF 会把 <c>e.Key</c> 报成
	/// <see cref="Key.ImeProcessed"/>，真正的键在 <c>e.ImeProcessedKey</c> 里。
	/// 只看 `e.Key == Key.Space` 会漏掉整整一半场景 —— 而中文输入法下
	/// **默认就是**被接管的那一半（这也是这次现场踩到的坑）。
	/// </summary>
	private static bool IsSeparatorKey(KeyEventArgs e)
		=> e.Key == Key.Space
		   || (e.Key == Key.ImeProcessed && e.ImeProcessedKey == Key.Space);

	/// <summary>
	/// 打开"片段展开由我负责"的进程级闸门，并让引擎把现场收干净。
	/// 只在 <see cref="Open"/> 里调，进出由 <see cref="_snippetScopeHeld"/> 保证成对。
	/// </summary>
	private void HoldSnippetScope()
	{
		if (_snippetScopeHeld)
		{
			return;
		}
		try
		{
			SnippetScope.Enter();
			_snippetScopeHeld = true;

			/* 光开闸门不够：引擎那边可能已经攒了半截触发词、排着一次展开、
			 * 或者把空格预装进了原生吞键表（见 HotkeyEngine.YieldSnippetToPopup）。
			 * 尤其是最后一条 —— 不撤的话用户在搜索框里按的空格会被 iphook 吃掉，
			 * TextBox 根本收不到，就地展开永远等不到那个分隔符。 */
			_host.Engine.YieldSnippetToPopup();

			/* ★ 2026-12-11：上面两行只管**本进程**的引擎。钩子在 `--hookhost`
			 * 宿主里时（非管理员模式的默认形状），宿主那份引擎看不见这里的闸门，
			 * 会照常回删+注入一遍 —— 用户在搜索框里看到的正文被贴两遍。
			 * 这条通路把同一个意思递给宿主（见 AppHost.NotifyHostPopupSnippetScope）。 */
			_host.NotifyHostPopupSnippetScope(true);
			CoreLog.Info("[片段] Qbar 接管就地展开（本进程闸门开" +
			             (_host.Engine.HookDelegatedToHost ? "，已通知宿主" : "，钩子在本进程") + "）");
		}
		catch (Exception ex) { CoreLog.Swallow(ex, "Qbar 接管片段展开"); }
	}

	/// <summary>
	/// 关闭闸门（幂等）。<see cref="HideQbar"/> / <see cref="OnClosed"/> 两条路都调 ——
	/// 它们在同一次关闭里都会跑，重复调用必须无害。
	/// </summary>
	private void ReleaseSnippetScope()
	{
		if (!_snippetScopeHeld)
		{
			return;
		}
		_snippetScopeHeld = false;
		try
		{
			SnippetScope.Exit();
			/* 与 Hold 那一半配对：让宿主引擎重新接管片段（它在自己的进程里
			 * 也有一个 SnippetScope，靠这条命令进/出）。漏发的兜底在宿主那侧
			 * （前台连续 3 秒不是本程序就自动收回），见 Core.HookHost。 */
			_host.NotifyHostPopupSnippetScope(false);
			CoreLog.Info("[片段] Qbar 交回片段展开（闸门关）");
		}
		catch (Exception ex) { CoreLog.Swallow(ex, "Qbar 交回片段展开"); }
	}

	/// <summary>
	/// 写一行 `[Qbar文本]`：这一次判定"看到了什么、为什么没成"（只在 `CLP_QBTEXT≥1` 时被调用）。
	///
	/// 两种原因写进同一个 `原因=` 槽：进纯函数之前就被窗口挡下的（`Window*`：胶囊 / 只读 / 空文本），
	/// 和纯函数自己给出的（<see cref="InlineExpandReason"/>）。**同一个 grep 就能把
	/// "根本没到判定"和"判定了但没命中"分开** —— 前几轮就是因为这两层混在一起才一直在猜。
	/// 字段顺序沿用第一版的排法（`文本` 在最前、`命中` 在最后），只在末尾追加 `原因=`，
	/// 这样之前按 `命中=` 做的 grep 一行都不用改。
	/// </summary>
	private void LogInlineExpand(bool separatorPending, InlineSnippetResult? result, string reason)
	{
		CoreLog.Info($"[Qbar文本] 文本=[{Escaped(Input.Text)}] 文本长度={(Input.Text?.Length ?? 0)} " +
					 $"待分隔符={(separatorPending ? 1 : 0)} " +
					 $"组字={_imeComposing} 提交窗={(SnippetImeCommitFresh ? 1 : 0)} " +
					 $"输入法键={TimestampFresh(_imeKeySeenAtMs, Environment.TickCount64, SnippetImeKeyWindowMs)} " +
					 $"待补判={(_snippetImePendingRecheckMs == 0 ? 0 : 1)} " +
					 $"胶囊={(_chip != null ? 1 : 0)} 只读={(Input.IsReadOnly ? 1 : 0)} " +
					 $"条目={_host.Settings.Global.Snippets?.Count ?? -1} " +
					 $"命中={(result == null ? "否" : result.Value.Trigger)} " +
					 $"原因={reason}");
	}

	/// <summary>
	/// 在搜索框里**就地**展开别名：把「触发词 + 分隔符」整段换成片段正文。
	///
	/// 为什么这件事必须在 Qbar 里做，而不是继续靠引擎那条链
	/// （钩子 → 物理键缓冲 → 回删 → 剪贴板/Unicode 注入）：
	/// 用户报的那次现场里，**这条链在 Qbar 前台时整条是断的**——
	/// 系统不给我们投递低级键盘钩子的回调（`installed=True eventCount=0`，
	/// 而同一时刻 Raw Input 把 `;ipdv` 全收到了），引擎只能靠 Raw Input 兜底，
	/// 而兜底要等 1 秒静默期、还要"事后补喂"，于是那串键会晚两三秒才倒进缓冲，
	/// 展开发生在用户已经接着打别的东西之后。用户看到的就是"没反应 + 之后乱掉"。
	///
	/// 而 Qbar 的输入框是**本进程的 WPF TextBox** —— 文本就在手上。
	/// 就地做一次字符串手术：不装钩子、不 SendInput、不问输入法、不猜删几个字符。
	///
	/// 匹配规则**复用** <see cref="SnippetMatcher.MatchSpan"/>，不另写一套：
	/// 全角折叠、大小写不敏感、最长优先、词边界这几条必须和引擎逐字一致，
	/// 否则同一个触发词在 Qbar 里能触发、在记事本里不能（或者反过来），
	/// 用户没法理解，也没法自己排查。
	///
	/// @return true = 这次文本变化已经被展开消费（调用方不要再排查询）
	/// </summary>
	/// <param name="separatorPending">
	/// true = 分隔符还**没有**落进控件（走 <see cref="OnInputKeyDown"/> 那条路：
	/// 用户刚按下空格，我们抢先处理并把这一下挡掉）。false = 文本尾部已经带着分隔符。
	///
	/// 两个入口并存是现场逼出来的：`CLP_QBTEXT=1` 抓到的证据是
	/// `；；ipdv` → `；；ipdv；`（下一轮开始），**中间那颗空格一个字符都没落进控件** ——
	/// 输入法把它吃掉了。只在 TextChanged 里判定的话，这条路永远等不到分隔符。
	/// </param>
	private bool TryExpandSnippetInPlace(bool separatorPending = false)
	{
		try
		{
			if (_chip != null)
			{
				/* 胶囊模式：输入框里不是正文，别名不该在这儿展开。
				 * 这一格以前是**完全静默**的 —— 用户看到的"没展开"里有一整类就死在这儿，
				 * 而日志上一个字都没有。现在给它一个原因码（`Window*` 前缀 = 没进纯函数就被挡下）。 */
				if (QbarTextDebugOn)
				{
					LogInlineExpand(separatorPending, null, "WindowChip");
				}
				return false;
			}
			if (Input.IsReadOnly)
			{
				if (QbarTextDebugOn)
				{
					LogInlineExpand(separatorPending, null, "WindowReadOnly");
				}
				return false;
			}

			string text = Input.Text ?? "";
			if (text.Length == 0)
			{
				/* 空搜索框：连"尾巴"都没有，别去问匹配器。
				 * 注意这里**不**用 `text.Length < 2` 之类的经验值 —— 触发词最短可以只有一个
				 * 符号（`;`），长度判据只能有一个来源，就是 SnippetMatcher。 */
				if (QbarTextDebugOn)
				{
					LogInlineExpand(separatorPending, null, "WindowEmptyText");
				}
				return false;
			}

			/* 判定完全交给纯函数（<see cref="SnippetInlineExpand"/>）：
			 * 它复用 SnippetMatcher 的那一套规则，并被 `--selftest` 逐条钉住。
			 * 这里只负责"把结果写回控件"这几件只有界面才能做的事。 */
			InlineExpandAttempt attempt = SnippetInlineExpand.TryApplyDetailed(
				text, _host.Settings.Global.Snippets, _host.Settings.Hotstring, separatorPending);
			InlineSnippetResult? result = attempt.Result;

			/* DEBUG-QBTEXT：`CLP_QBTEXT=1` 时把"这一次判定的输入是什么、为什么没中"写出来。
			 * 平时零开销（一次静态读）。现场只靠用户描述分不清三种情况：
			 * 文字压根没进控件（钩子/输入法）、进了但尾部不是分隔符（输入法把空格拿去提交组字）、
			 * 还是进了也匹配不上（前缀/词边界/正文为空）。这一行能把它们分开。
			 *
			 * ★ 2026-12-13：`命中=否` 太粗 —— 它把六种失败原因混成一个字。现在多一个 `原因=`，
			 * 取值就是 <see cref="InlineExpandReason"/> 的成员名（或窗口自己的 `Window*`），
			 * 于是"没有分隔符"和"匹配不上"在日志里第一次能分开。 */
			if (QbarTextDebugOn)
			{
				LogInlineExpand(separatorPending, result, attempt.Reason.ToString());
			}

			if (result == null)
			{
				return false;
			}

			/* 替换时必须用 _suppressTextChanged 包住：那一道闸的语义是
			 * "这是程序自己改的文本，别当成用户输入"。不包的话会重入 OnInputChanged，
			 * 拿我们刚写进去的正文再判一次 —— 正文里完全可能又以待触发的形式结尾。
			 *
			 * 写法上直接整段写 `Text`（而不是"选中触发词再替换"）。两种写法都试过，
			 * 在同一个 e2e 脚本下的表现没有可分辨的差别 —— 不要拿"哪种更稳"来选，
			 * 那个差异测不出来（真正决定成败的是输入法的提交时机，见 _snippetSeparatorAtMs）。
			 * 选整段写的理由只有一条：写进去的就是纯函数算出来的那一份，
			 * 不需要再让调用方去复核"控件里现在到底是什么"，少一处可能漂移的中间状态。 */
			_suppressTextChanged = true;
			try
			{
				Input.Text = result.Value.Text;

				/* 光标必须落到末尾 —— 用户的下一个动作就是接着看/接着改这段正文。
				 * 不额外调 `Focus()`：面板自己有一套"谁该有焦点"的调度
				 * （BeginForceFocus / ScheduleRefocus / ApplyImePreference），
				 * 从这里再插一手只会和它们打架，而实测也证明不了它更稳。 */
				Input.CaretIndex = result.Value.Text.Length;
			}
			finally
			{
				_suppressTextChanged = false;
			}

			/* 记账走引擎那一份（使用次数 + 防抖保存），不在这里另写一套。 */
			_host.Engine.NoteSnippetUsed(result.Value.Snippet);

			/* ★ 2026-12-12：展开成功 ⇒ 这次提交已经被消费掉了，排队中的"补判"必须作废。
			 *
			 * 三个入口（PreviewKeyDown 的空格 / TextChanged / 组字提交的补判）共用这一处：
			 * 谁先命中谁清账，后到的那个就什么都不做 —— 同一次提交展开两遍
			 * 意味着**正文被贴两遍**，是这个 bug 最严重的回归，必须由单点保证。 */
			_snippetImePendingRecheckMs = 0;

			CoreLog.Info($"[Qbar] 片段展开：{result.Value.Trigger} → " +
						 $"{result.Value.Snippet.Text?.Length ?? 0} 字（就地替换，不走注入）");

			/* 文本已经落定，查询要按新内容重跑一次（TextChanged 被上面那道闸挡住了）。 */
			ScheduleQuery();
			ScheduleSuggestions();
			return true;
		}
		catch (Exception ex)
		{
			/* 展开失败绝不能影响打字：文本原样留着，用户最多看到"这条别名没展开"。
			 * 抛出去的话 TextChanged 的调用方是 WPF 的输入管线，异常会直接冒到
			 * Dispatcher 的未处理异常上 —— 那是整个进程消失。 */
			CoreLog.Swallow(ex, "Qbar 就地展开别名");
			return false;
		}
	}

	private void OnCompositionStart(object sender, TextCompositionEventArgs e)
	{
		_imeComposing = true;
		/* 记下起始时刻：`IsRealImeCommit` 的 ④ 要靠"Start → End 跨了多久"把
		 * "只发 Start/End 的真组字"和"普通打字的那一次按键"分开。 */
		_imeCompositionStartMs = Environment.TickCount64;
		if (QbarTextDebugOn)
		{
			CoreLog.Info($"[Qbar提交] 组字开始 组字串长度={CompositionLength(e)} " +
						 $"文本长度={(Input.Text?.Length ?? 0)} 文本=[{Escaped(Input.Text)}]");
		}
		if (QbarTextTraceOn)
		{
			/* 第三证据（输入法键）也要摊在这里：有些 IME 只发 Start/End，
			 * 那一刻"最近按下的键带不带 ImeProcessed 标记"就是唯一能判提交的东西。 */
			CoreLog.Info($"[Qbar流] 组字开始 组字串长度={CompositionLength(e)} " +
						 $"文本长度={(Input.Text?.Length ?? 0)} 在组字={_imeComposing} " +
						 $"尾部={CodePoints(Input.Text, 8)} " +
						 $"证据3输入法键={TimestampFresh(_imeKeySeenAtMs, Environment.TickCount64, SnippetImeKeyWindowMs)}");
		}
	}

	private void OnCompositionUpdate(object sender, TextCompositionEventArgs e)
	{
		_imeComposing = e.TextComposition.CompositionText.Length > 0;
		if (_imeComposing)
		{
			/* 只有**真的有组字内容**才记这一笔：普通键盘输入也会走这条事件，
			 * 但它的 CompositionText 一直是空的（见 _imeHadComposition 的说明）。 */
			_imeHadComposition = true;
			_pendingQueryAfterComposition = true;
		}
		if (QbarTextDebugOn)
		{
			CoreLog.Info($"[Qbar提交] 组字更新 组字串长度={CompositionLength(e)} " +
						 $"在组字={_imeComposing} 有内容过={_imeHadComposition} " +
						 $"文本长度={(Input.Text?.Length ?? 0)} 文本=[{Escaped(Input.Text)}]");
		}
		if (QbarTextTraceOn)
		{
			CoreLog.Info($"[Qbar流] 组字更新 组字串长度={CompositionLength(e)} " +
						 $"文本长度={(Input.Text?.Length ?? 0)} 在组字={_imeComposing} " +
						 $"尾部={CodePoints(Input.Text, 8)} " +
						 $"证据1有内容过={_imeHadComposition} " +
						 $"证据3输入法键={TimestampFresh(_imeKeySeenAtMs, Environment.TickCount64, SnippetImeKeyWindowMs)}");
		}
	}

	/// <summary>
	/// 组字的一个长度（没有组字就是 0）——日志用，`null` 一律当 0。
	///
	/// 单独抽出来只是为了让上面几行 `CLP_QBTEXT=1` 的日志不会因为
	/// `TextComposition` 可能为 null 而写成两层括号（可读性）。
	/// </summary>
	private static int CompositionLength(TextCompositionEventArgs e)
		=> e.TextComposition?.CompositionText?.Length ?? 0;

	private void OnCompositionEnd(object sender, TextCompositionEventArgs e)
	{
		/* ★ 2026-12-12：`wasComposing` / `imeKeyRecent` 都必须在清账**之前**读。
		 *
		 * 它们现在是"这到底是不是一次真提交"的证据（见 IsRealImeCommit）：
		 * `imeKeyRecent` = 最近一次按键（2 秒内）带 `Key.ImeProcessed` 标记。
		 * 中文输入法下**所有**键都是这个形状（含那颗被拿去提交组字的空格），
		 * 而英文逐字输入是普通键值 —— 这条证据普通打字伪造不了。
		 * 旧判据（`hadComposition || 长度 ≥ 2`）在"只发 Start/End、提交文本为空"的
		 * IME 上会**两格全落空**，那正是用户这次报的场景。 */
		bool wasComposing = _imeComposing;
		bool imeKeyRecent = TimestampFresh(_imeKeySeenAtMs, Environment.TickCount64, SnippetImeKeyWindowMs);
		long startedAtMs = _imeCompositionStartMs;
		long compositionSpanMs = startedAtMs == 0 ? 0 : Environment.TickCount64 - startedAtMs;
		_imeComposing = false;
		_imeCompositionStartMs = 0;

		/* ★ 2026-12-04 晚（T6）：组字结束 = 用户**提交**了这次输入，这是全角触发符那条路
		 * 唯一不依赖按键事件的信号（见 `_snippetImeCommitAtMs`）。
		 * 记下来之后，紧跟着的那一次 TextChanged 无论落在哪个优先级上，都能按
		 * "有分隔符"再判一次 —— 而以前这里要靠 `PreviewKeyDown` 抓到空格，抓不到就全哑。
		 *
		 * ★ 2026-12-11：但**不能无条件记**。这个回调对普通键盘输入也会触发
		 * （WPF 的 PreviewTextInput），无条件记就等于"每敲一个字都算提交"，
		 * 别名于是刚打完触发词就自己展开、用户按的那颗空格还会多出来。
		 * 现在只认真提交：见 <see cref="IsRealImeCommit"/> 的①②③。
		 *
		 * ★ 2026-12-12：真提交时只记两笔 —— "提交窗"（给 TextChanged 那条路用）
		 * 和"待补判"（见 `_snippetImePendingRecheckMs`）。**这里绝不改 `Input.Text`**：
		 * 这个回调挂在 `AddPreviewTextInputHandler` 上，是 Preview 阶段、控件**还在组字态**，
		 * 在这一刻整段改写文本，紧接着的那次组字提交很可能把 `ipdv` 再插一遍 ——
		 * 结果是「正文 + ipdv」，比"不展开"更难解释，而且在真机上没法用 SendInput 复现。
		 * 真正的替换交给补判（`DispatcherPriority.Input`，那时组字已定稿、文本是最终值）。 */
		bool hadComposition = _imeHadComposition;
		_imeHadComposition = false;
		int committedLength = e.TextComposition.Text?.Length ?? 0;
		bool imeKeyWhileComposing = wasComposing && imeKeyRecent;
		/* ★ 2026-12-12（第七轮）：**Esc 取消组字不算提交**。
		 *
		 * 取消时三条证据全是伪证：输入法照样 Start 过（甚至发过 Update）、Esc 本身也带
		 * `Key.ImeProcessed` 标记 —— 于是 `IsRealImeCommit` 会答"是提交"，补齐窗口、
		 * 排补判。可取消时文本一个字符都没动，补判面对的是**上一段**输入的尾巴，
		 * 只要那尾巴刚好是合法触发词，就变成"按 Esc 反而展开了"。
		 *
		 * 判据取"刚刚按过 Esc"这条**外部事件**，包在纯函数外面一层
		 * （<see cref="ShouldTreatAsImeCommit"/>）：`IsRealImeCommit` 的签名和三条证据
		 * 一个字都不动。用掉就清 0 —— 一次 Esc 只作废它当次的那一次提交。 */
		long nowMs = Environment.TickCount64;
		long cancelledAtMs = _imeCancelAtMs;
		bool cancelled = IsImeCommitCancelled(cancelledAtMs, nowMs);
		if (cancelled) _imeCancelAtMs = 0;
		bool realCommit = ShouldTreatAsImeCommit(
			cancelledAtMs, nowMs, hadComposition, committedLength, imeKeyWhileComposing);
		if (realCommit) _snippetImeCommitAtMs = nowMs;

		if (QbarTextDebugOn)
		{
			/* 一行把三条证据 + 控件现状摊开：用户跑一次 `CLP_QBTEXT=1` 就能把
			 * "组字串长度 / 有内容过 / 在组字 / 输入法按键证据 / 跨时 / 送出的长度 /
			 * 取消 / 算不算提交" 一次给全（这正是本次 bug 缺少的那份证据）。 */
			CoreLog.Info($"[Qbar提交] 组字结束 组字串长度={CompositionLength(e)} " +
						 $"送出长度={committedLength} 在组字={wasComposing} " +
						 $"有内容过={hadComposition} 输入法键={imeKeyRecent} " +
						 $"取消={(cancelled ? 1 : 0)} " +
						 $"跨时={compositionSpanMs}ms 算提交={(realCommit ? 1 : 0)} " +
						 $"文本长度={(Input.Text?.Length ?? 0)} 文本=[{Escaped(Input.Text)}]");
		}
		if (QbarTextTraceOn)
		{
			/* 第二档把三条证据**逐个**摊开（第一档只给合并后的 `算提交`）。
			 * 用户报的那种 IME 上"①②同时假、只有③真"是最关键的形状，
			 * 合成一个 bool 之后在日志里看不出来 —— 这一行就是为它写的。 */
			CoreLog.Info($"[Qbar流] 组字结束 组字串长度={CompositionLength(e)} " +
						 $"送出长度={committedLength} 文本长度={(Input.Text?.Length ?? 0)} " +
						 $"尾部={CodePoints(Input.Text, 8)} " +
						 $"在组字={wasComposing} " +
						 $"证据1有内容过={hadComposition} " +
						 $"证据2送出≥2={committedLength >= 2} " +
						 $"证据3组字中按了输入法键={imeKeyWhileComposing} " +
						 $"取消={cancelled} 算提交={realCommit}");
		}

		/* ★ 不再拿 `_pendingQueryAfterComposition` 当闸门。
		 *
		 * 那个 bool 只由 `OnCompositionUpdate`（和组字期间的 TextChanged）置真，
		 * 而**有的输入法只发 Start / End、不发 Update** —— 那次置真就永远不会发生，
		 * 于是组字一提交，这里整段跳过：不判展开、不排查询，屏幕上什么都不会变。
		 * 现在：提交判定无条件做（判定本身严格，没命中就是没命中）；
		 * 查询/联想仍按 pending 走（TextChanged 会各自排一次，不必重复问磁盘）。 */
		bool pending = _pendingQueryAfterComposition;
		_pendingQueryAfterComposition = false;

		/* ★ 2026-12-12：真提交只**记账 + 排队**，当场什么都不判、更不改文本（理由见上）。
		 *
		 * 补判跑在 `DispatcherPriority.Input` —— 本轮输入处理的末尾，那时组字已定稿、
		 * `Input.Text` 是最终文本、控件不在组字态。它覆盖**所有**时序
		 * （Preview 里文本已落定 / 还没落定 / TextChanged 根本不发），
		 * 所以在 Preview 里多判一次没有任何补不回来的场景，只多一份
		 * "在组字态改文本 ⇒ 提交把字母再插一遍"的风险。
		 *
		 * 另一条出口 `OnInputChanged`（`SnippetSeparatorFresh || SnippetImeCommitFresh`）
		 * 保持原样：它管的是"提交确实产生了 TextChanged"的那种 IME，两条路互补。 */
		if (realCommit)
		{
			_snippetImePendingRecheckMs = Environment.TickCount64;
			ScheduleImeCommitRecheck();
		}

		if (pending)
		{
			ScheduleQuery();
			ScheduleSuggestions();
		}
	}

	/// <summary>
	/// 排一次"文本落定之后再判一次"（见 <see cref="_snippetImePendingRecheckMs"/>）。
	///
	/// 为什么是 `DispatcherPriority.Input`：它和输入管线同一个优先级，从**处理输入的过程中**
	/// 排进来的活会落到本轮输入处理的**末尾** —— 也就是 TextBox 已经把提交的字符写进
	/// `Input.Text`、并且该发的 `TextChanged` 都发完之后。比它低的优先级（Background）
	/// 也能用，但会让"提交 → 展开"之间白插进几次渲染，用户会看到正文跳一下。
	///
	/// 幂等：`_imeRecheckQueued` 保证同一次提交只排一次；
	/// 展开成功时 `_snippetImePendingRecheckMs` 被清 0，队列里那一次自然什么都不做。
	/// </summary>
	private void ScheduleImeCommitRecheck()
	{
		if (_snippetImePendingRecheckMs == 0 || _imeRecheckQueued)
		{
			return;
		}
		_imeRecheckQueued = true;
		Dispatcher.BeginInvoke(new Action(RecheckImeCommitExpansion), DispatcherPriority.Input);
	}

	/// <summary>
	/// 补判一次（见 <see cref="ScheduleImeCommitRecheck"/>）。
	///
	/// 三重条件缺一不可：**组字已结束** + **仍在提交窗口内** + **尾部严格命中**。
	/// 第三条由 <see cref="SnippetInlineExpand.TryApply"/> 负责，这里不另立规则。
	/// </summary>
	private void RecheckImeCommitExpansion()
	{
		_imeRecheckQueued = false;
		try
		{
			if (_snippetImePendingRecheckMs == 0)
			{
				return;      // 已经被别处展开掉了（幂等）
			}
			if (_imeComposing)
			{
				/* 用户已经在打下一段组字了：这一次补判不再合适（尾部大概率已经不是
				 * 那条触发词）。保持"待办"不变，让下一次 End 重新排 —— 这里不清 0，
				 * 清 0 等于把一次可能还没落定的提交彻底丢掉。 */
				return;
			}
			/* ★ 2026-12-12：Esc 可能落在"`OnCompositionEnd` 之后、这次补判之前"
			 * （Esc 的 KeyDown 与 TSF 的 CompositionEnd 谁先到没有保证）。
			 * 所以这一格也复查一次：见到"刚刚按过 Esc"就整场作废 ——
			 * 那是一次被取消的组字，尾巴上什么都没新增，绝不能展开。 */
			if (IsImeCommitCancelled(_imeCancelAtMs, Environment.TickCount64))
			{
				_snippetImePendingRecheckMs = 0;
				_imeCancelAtMs = 0;
				return;
			}
			if (!TimestampFresh(_snippetImePendingRecheckMs, Environment.TickCount64, SnippetImeCommitWindowMs))
			{
				_snippetImePendingRecheckMs = 0;     // 过期自然作废，不需要谁负责清理
				return;
			}

			if (QbarTextDebugOn)
			{
				CoreLog.Info($"[Qbar提交] 补判（文本已落定）文本长度={(Input.Text?.Length ?? 0)} " +
							 $"输入法键={TimestampFresh(_imeKeySeenAtMs, Environment.TickCount64, SnippetImeKeyWindowMs)} " +
							 $"文本=[{Escaped(Input.Text)}]");
			}

			/* 命中就展开；展开成功时 TryExpandSnippetInPlace 会把"待办"清 0。 */
			TryExpandSnippetInPlace(separatorPending: true);
		}
		catch (Exception ex)
		{
			CoreLog.Swallow(ex, "Qbar 组字提交补判");
		}
	}

	private void ScheduleQuery()
	{
		int num = Math.Clamp(_host.Settings.Qbar.Search.DebounceMs, 0, 200);
		if (num == 0)
		{
			_queryTimer.Stop();
			RunQuery();
		}
		else
		{
			_queryTimer.Interval = TimeSpan.FromMilliseconds(num);
			_queryTimer.Stop();
			_queryTimer.Start();
		}
	}

	private void OnQueryTimerTick(object? sender, EventArgs e)
	{
		_queryTimer.Stop();
		RunQuery();
	}

	private string EffectiveInput(string text)
	{
		QbarFilter appliedFilter = _appliedFilter;
		if (appliedFilter == null)
		{
			return text;
		}
		if (!string.IsNullOrEmpty(text))
		{
			return appliedFilter.Keyword + ": " + text;
		}
		return appliedFilter.Keyword + ":";
	}

	private void RunQuery()
	{
		_queryTimer.Stop();
		string text = EffectiveInput(Input.Text);
		int limit = Math.Max(6, _host.Settings.Qbar.ListCount + 2);
		if (!TryStartDictionary(text))
		{
			bool flag = !string.Equals(text, _lastQueryText, StringComparison.Ordinal);
			_lastQueryText = text;
			int keep = ((!flag) ? Math.Max(0, Results.SelectedIndex) : 0);
			List<QbarResult> results = _host.Qbar.QueryPrepared(text, _chip, limit, null, skipFiles: true);
			ApplyResults(results, keep);
			UpdateDebugPanel(null);
			StartFileQuery(text, limit, keep);
		}
	}

	private bool TryStartDictionary(string text)
	{
		if (!TryResolveDictionary(text, out QbarCommand command, out string word))
		{
			return false;
		}
		if (command != null && !string.IsNullOrWhiteSpace(command.Path))
		{
			return false;
		}
		int seq = ++_querySeq;
		_lastOutcome = null;
		if (word.Length == 0)
		{
			ApplyResults(new List<QbarResult>
			{
				new QbarResult(QbarKind.Dictionary, Loc.T("查词"), Loc.T("在 ol 后面打一个词：ol hello / ol 银行"), Loc.T("词典"), "")
				{
					Glyph = "\ue82d"
				}
			}, 0);
			return true;
		}
		ApplyResults(new List<QbarResult>
		{
			new QbarResult(QbarKind.Dictionary, word, Loc.T("正在查…"), Loc.T("词典"), "")
			{
				Glyph = "\ue82d"
			}
		}, 0);
		Task.Run(async () =>
		{
			QbarDictionaryEntry entry;
			try
			{
				entry = await QbarDictionary.LookupAsync(word, CancellationToken.None).ConfigureAwait(continueOnCapturedContext: false);
			}
			catch (Exception ex)
			{
				entry = new QbarDictionaryEntry(word, "", Array.Empty<QbarDictionarySense>(), "", ex.Message);
			}
			((DispatcherObject)this).Dispatcher.BeginInvoke((Delegate)(Action)(() =>
			{
				if (seq == _querySeq)
				{
					ApplyResults(BuildDictionaryResults(entry), 0);
					UpdateDebugPanel(null);
				}
			}), (DispatcherPriority)4, Array.Empty<object>());
		});
		return true;
	}

	private bool TryResolveDictionary(string? text, out QbarCommand? command, out string word)
	{
		word = "";
		command = QbarCommandStore.Effective(_host.Settings.Qbar.Commands).FirstOrDefault((QbarCommand c) => string.Equals(c.Id, "builtin.dict", StringComparison.OrdinalIgnoreCase));
		if (command == null)
		{
			return false;
		}
		QbarChip chip = _chip;
		bool num = chip != null && chip.Kind == ChipKind.Command && string.Equals(chip.CommandId, "builtin.dict", StringComparison.OrdinalIgnoreCase);
		string text2 = (text ?? "").Trim();
		if (!num)
		{
			string text3 = (command.Keyword ?? "").Trim();
			if (text3.Length == 0)
			{
				return false;
			}
			if (!text2.StartsWith(text3, StringComparison.OrdinalIgnoreCase))
			{
				return false;
			}
			if (text2.Length > text3.Length && !char.IsWhiteSpace(text2[text3.Length]))
			{
				return false;
			}
			text2 = text2.Substring(text3.Length).Trim();
		}
		word = text2;
		return true;
	}

	internal static List<QbarResult> BuildDictionaryResults(QbarDictionaryEntry entry)
	{
		List<QbarResult> list = new List<QbarResult>();
		if (entry == null)
		{
			return list;
		}
		if (!entry.Ok)
		{
			list.Add(new QbarResult(QbarKind.Dictionary, entry.Word, entry.Error ?? Loc.T("没查到这个词，换个拼写试试"), Loc.T("词典"), entry.Word)
			{
				Glyph = "\ue82d"
			});
			return list;
		}
		string subtitle = ((entry.Phonetic.Length > 0) ? entry.Phonetic : entry.Source);
		list.Add(new QbarResult(QbarKind.Dictionary, entry.Word, subtitle, Loc.T("词典"), entry.Word)
		{
			Glyph = "\ue82d",
			Score = -100
		});
		foreach (QbarDictionarySense sense in entry.Senses)
		{
			string title = (string.IsNullOrWhiteSpace(sense.PartOfSpeech) ? Loc.T("释义") : sense.PartOfSpeech);
			list.Add(new QbarResult(QbarKind.Dictionary, title, sense.Text, entry.Word, sense.Text)
			{
				Glyph = "\ue82d"
			});
		}
		return list;
	}

	private void StartFileQuery(string effective, int limit, int keep)
	{
		int seq = ++_querySeq;
		_lastOutcome = null;
		if (_chip != null || effective.Length < 2)
		{
			return;
		}
		QbarIndex.Start();
		QbarQueryContext context = QbarSearchEngine.FromSettings(_host.Settings);
		int fileLimit = Math.Min(6, limit);
		string expected = effective;
		Task.Run(() =>
		{
			QbarSearchOutcome outcome = null;
			try
			{
				outcome = QbarSearchEngine.Run(context, expected, fileLimit);
			}
			catch (Exception ex)
			{
				CoreLog.Swallow(ex, "Qbar 文件检索");
			}
			((DispatcherObject)this).Dispatcher.BeginInvoke((Delegate)(Action)(() =>
			{
				if (seq == _querySeq && _menuFile == null && string.Equals(EffectiveInput(Input.Text), expected, StringComparison.Ordinal))
				{
					_lastOutcome = outcome;
					List<QbarResult> results = _host.Qbar.QueryPrepared(expected, _chip, limit, outcome, skipFiles: false);
					ApplyResults(results, keep);
					UpdateDebugPanel(outcome);
				}
			}), (DispatcherPriority)4, Array.Empty<object>());
		});
	}

	private void ApplyResults(List<QbarResult> results, int keep)
	{
		QbarFilter appliedFilter = _appliedFilter;
		if (appliedFilter != null)
		{
			string action = "qfilter:" + appliedFilter.Id;
			results = results.Where((QbarResult r) => !string.Equals(r.Action, action, StringComparison.Ordinal)).ToList();
		}
		_items = results.Select((QbarResult r) => new QbarItem(r, _host.Settings.Qbar.ShowIcons)).ToList();
		Results.ItemsSource = _items;
		if (_items.Count > 0)
		{
			Results.SelectedIndex = Math.Min(Math.Max(0, keep), _items.Count - 1);
		}
		UpdateMode();
		UpdateHint();
		UpdateFacets();
		UpdateGroupHeader();
		SyncSuggestionSelection();
		((DispatcherObject)this).Dispatcher.BeginInvoke((Delegate)(Action)(() =>
		{
			ApplyRowPalette();
		}), (DispatcherPriority)6, Array.Empty<object>());
	}

	private void UpdateGroupHeader()
	{
		string emptyStateGroup = _host.Qbar.EmptyStateGroup;
		bool flag = emptyStateGroup.Length > 0 && _items.Count > 0;
		if (flag)
		{
			GroupHeaderText.Text = emptyStateGroup;
		}
		GroupHeaderBox.Visibility = ((!flag) ? Visibility.Collapsed : Visibility.Visible);
	}

	private void SyncSuggestionSelection()
	{
		int selectedIndex = Results.SelectedIndex;
		if (selectedIndex < 0 || selectedIndex >= _items.Count)
		{
			SuggestionsSelection.Clear();
			return;
		}
		QbarResult result = _items[selectedIndex].Result;
		if (result.Suggestion.Length == 0)
		{
			SuggestionsSelection.Clear();
			return;
		}
		bool isFolder = Directory.Exists(result.Payload);
		SuggestionsSelection.Set(result.Payload, isFolder, result.Suggestion);
	}

	private void OnSuggestionsChanged(RecSnapshot snapshot)
	{
		((DispatcherObject)this).Dispatcher.BeginInvoke((Delegate)(Action)(() =>
		{
			if (IsVisible && Input.Text.Length == 0 && _chip == null && _menuFile == null)
			{
				RunQuery();
			}
		}), (DispatcherPriority)4, Array.Empty<object>());
	}

	private bool TryMakeFilterChip()
	{
		if (_appliedFilter != null)
		{
			return false;
		}
		QbarFilter qbarFilter = QbarService.ResolveFilterTrigger(Input.Text, _host.Settings.Qbar);
		if (qbarFilter == null)
		{
			return false;
		}
		ApplyFilter(qbarFilter.Id);
		return true;
	}

	private void ApplyFilter(string id)
	{
		QbarFilter qbarFilter = QbarFilterCatalog.Create(_host.Settings.Qbar.Filters).All.FirstOrDefault((QbarFilter f) => string.Equals(f.Id, id, StringComparison.Ordinal));
		if (qbarFilter != null)
		{
			string text = Input.Text.TrimStart();
			int num = text.IndexOf(' ');
			string text2 = ((num < 0) ? text : text.Substring(0, num));
			if (text2.EndsWith(":", StringComparison.Ordinal) || text2.Equals(qbarFilter.Keyword, StringComparison.OrdinalIgnoreCase))
			{
				text = ((num < 0) ? "" : text.Substring(num + 1).TrimStart());
			}
			_appliedFilter = qbarFilter;
			FilterChipLabel.Text = (string.IsNullOrEmpty(qbarFilter.Name) ? qbarFilter.Keyword : qbarFilter.Name);
			FilterChipBox.Visibility = Visibility.Visible;
			SetInputText(text);
			Input.Focus();
			Input.CaretIndex = Input.Text.Length;
			RunQuery();
		}
	}

	private void ClearFilter()
	{
		if (_appliedFilter != null)
		{
			ResetFilterChip();
			RunQuery();
		}
	}

	private void ResetFilterChip()
	{
		_appliedFilter = null;
		FilterChipBox.Visibility = Visibility.Collapsed;
	}

	private void OnFilterChipClose(object sender, RoutedEventArgs e)
	{
		ClearFilter();
	}

	private void UpdateFacets()
	{
		QbarSearchOutcome lastOutcome = _lastOutcome;
		QbarSearchOptions search = _host.Settings.Qbar.Search;
		string text = (((search == null || search.FacetsEnabled) && lastOutcome != null && lastOutcome.Hits.Count > 0) ? lastOutcome.FacetSummary() : "");
		FacetText.Text = text;
		FacetText.Visibility = ((text.Length == 0) ? Visibility.Collapsed : Visibility.Visible);
	}

	private void UpdateDebugPanel(QbarSearchOutcome? outcome)
	{
		QbarSearchOptions search = _host.Settings.Qbar.Search;
		if (search == null || !search.DebugPanel || _chip != null)
		{
			DebugBox.Visibility = Visibility.Collapsed;
			return;
		}
		string input = EffectiveInput(Input.Text);
		QbarTranslateResult qbarTranslateResult = outcome?.Translation ?? QbarQueryTranslator.Translate(input, QbarFilterCatalog.Create(_host.Settings.Qbar.Filters), DateTime.Now);
		StringBuilder stringBuilder = new StringBuilder();
		stringBuilder.AppendLine("输入: " + ((qbarTranslateResult.Input.Length == 0) ? "(空)" : qbarTranslateResult.Input));
		stringBuilder.AppendLine("归一化: " + qbarTranslateResult.Normalized);
		stringBuilder.AppendLine("索引查询: " + qbarTranslateResult.IndexText);
		stringBuilder.AppendLine("后端: " + ((outcome == null) ? "（尚未查询）" : outcome.BackendText));
		stringBuilder.AppendLine("请求: " + qbarTranslateResult.RequestDetail);
		foreach (QbarDiagEntry stage in qbarTranslateResult.Stages)
		{
			stringBuilder.AppendLine("  [" + stage.Stage + "] " + stage.Detail + (stage.Warn ? "   <-- 需要留意" : ""));
		}
		if (outcome != null)
		{
			stringBuilder.AppendLine("候选: " + outcome.RawCount + " 条 → 展示 " + outcome.Hits.Count + " 条");
			if (outcome.HiddenCount > 0)
			{
				stringBuilder.AppendLine("被规则隐藏: Ignored " + outcome.HiddenIgnored + " / DoNotIndex " + outcome.HiddenDoNotIndex);
			}
			stringBuilder.AppendLine(outcome.TimingText);
			if (outcome.FuzzyUsed)
			{
				stringBuilder.AppendLine("模糊匹配: 已启用");
			}
			if (outcome.PinyinUsed)
			{
				stringBuilder.AppendLine("拼音索引: 命中");
			}
			if (outcome.PinyinPending)
			{
				stringBuilder.AppendLine("拼音索引: 正在后台构建");
			}
			if (outcome.TimedOut)
			{
				stringBuilder.AppendLine("检索超时: 已按当前候选返回");
			}
			string text = outcome.FacetSummary();
			if (text.Length > 0)
			{
				stringBuilder.AppendLine(text);
			}
		}
		DebugText.Text = stringBuilder.ToString().TrimEnd();
		DebugBox.Visibility = Visibility.Visible;
	}

	private void ShowHiddenReasons()
	{
		QbarSearchOutcome lastOutcome = _lastOutcome;
		if (lastOutcome == null || lastOutcome.HiddenCount == 0)
		{
			_host.Notify(Loc.T("这次查询没有被优先级规则隐藏的结果"));
			return;
		}
		StringBuilder stringBuilder = new StringBuilder();
		stringBuilder.AppendLine(Loc.F("被优先级规则隐藏 {0} 条（Ignored {1} / DoNotIndex {2}）", lastOutcome.HiddenCount, lastOutcome.HiddenIgnored, lastOutcome.HiddenDoNotIndex));
		foreach (string hiddenSample in lastOutcome.HiddenSamples)
		{
			stringBuilder.AppendLine("  " + hiddenSample);
		}
		_host.Notify(stringBuilder.ToString().TrimEnd());
	}

	private bool TryRunAction(QbarResult result)
	{
		string action = result.Action;
		if (action.StartsWith("qcmd:", StringComparison.Ordinal))
		{
			ExecuteQbarCommand(result);
			return true;
		}
		if (action.StartsWith("qfilter:", StringComparison.Ordinal))
		{
			ApplyFilter(action.Substring("qfilter:".Length));
			return true;
		}
		if (string.Equals(action, "qbar:hidden", StringComparison.Ordinal))
		{
			ShowHiddenReasons();
			return true;
		}
		if (string.Equals(action, "qbar:rebuild-index", StringComparison.Ordinal))
		{
			RebuildFileIndex();
			return true;
		}
		return false;
	}

	private void RebuildFileIndex()
	{
		if (QbarIndex.Building)
		{
			_host.Notify(Loc.T("文件索引正在建立：") + QbarIndex.Status);
			return;
		}
		_host.Notify(Loc.T("正在重建文件索引…"));
		Task.Run(() =>
		{
			QbarIndex.RequestRebuild();
			Stopwatch stopwatch = Stopwatch.StartNew();
			while (!QbarIndex.Ready && stopwatch.ElapsedMilliseconds < 8000)
			{
				Thread.Sleep(200);
			}
			((DispatcherObject)this).Dispatcher.BeginInvoke((Delegate)(Action)(() =>
			{
				if (QbarIndex.Ready)
				{
					_host.Notify(Loc.F("文件索引已就绪：{0} 个文件 / {1} 个目录", QbarIndex.FileCount, QbarIndex.DirCount));
					RunQuery();
				}
				else
				{
					_host.Notify((QbarIndex.Problem.Length > 0) ? QbarIndex.Problem : Loc.T("文件索引还在建立，稍后就能搜到"));
				}
			}), Array.Empty<object>());
		});
	}

	private void ExecuteQbarCommand(QbarResult result)
	{
		string id = result.Action.Substring("qcmd:".Length);
		QbarCommand qbarCommand = QbarCommandStore.Effective(_host.Settings.Qbar.Commands).FirstOrDefault((QbarCommand c) => string.Equals(c.Id, id, StringComparison.Ordinal));
		if (qbarCommand == null)
		{
			_host.Notify(Loc.T("这条命令已经不存在，请到设置里重新配置"));
			return;
		}
		string actionPath = SelectedPath();
		string currentFolder = CurrentFolder(actionPath);
		bool flag = QbarCommandStore.IsInternalAction(qbarCommand.Id) && !string.Equals(qbarCommand.Id, "builtin.dict", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(qbarCommand.Path);
		if (QbarCommandStore.IsInternalAction(qbarCommand.Id) && !flag)
		{
			RunInternalCommand(qbarCommand, actionPath, currentFolder, result.Arguments);
			return;
		}
		HideQbar();
		CoreLog.Info("[Qbar] 执行命令：" + qbarCommand.Title + " / " + qbarCommand.Path);
		QbarCommandResult qbarCommandResult = QbarCommandStore.Execute(qbarCommand, result.Arguments, currentFolder, actionPath);
		if (!qbarCommandResult.Ok)
		{
			_host.Notify(qbarCommandResult.Message);
			return;
		}
		RecordHistory("command", qbarCommand.Title, qbarCommand.Path, Results.SelectedIndex);
		if (qbarCommandResult.Message.Length > 0)
		{
			_host.Notify(qbarCommandResult.Message);
		}
	}

	private void RunInternalCommand(QbarCommand command, string? actionPath, string currentFolder, string tail)
	{
		try
		{
			switch (command.Id)
			{
			case "builtin.copypath":
				if (string.IsNullOrEmpty(actionPath))
				{
					_host.Notify(Loc.T("没有选中项，先选一个文件或文件夹"));
					break;
				}
				ClipboardAccess.SetText(actionPath);
				_host.Notify(Loc.T("路径已复制"));
				HideQbar();
				break;
			case "builtin.newfolder":
			{
				string text3 = UniquePath(currentFolder, Loc.T("新建文件夹"), "");
				Directory.CreateDirectory(text3);
				HideQbar();
				RecentTargets.Record(text3);
				RecordHistory("create", Path.GetFileName(text3), text3, Results.SelectedIndex);
				_host.Notify(Loc.T("已创建：") + text3);
				break;
			}
			case "builtin.newfile":
			{
				string text2 = UniquePath(currentFolder, Loc.T("新建文件"), ".txt");
				if (!File.Exists(text2))
				{
					File.WriteAllText(text2, "");
				}
				HideQbar();
				RecordHistory("create", Path.GetFileName(text2), text2, Results.SelectedIndex);
				_host.Notify(Loc.T("已创建：") + text2);
				break;
			}
			case "builtin.parent":
			{
				string text = "";
				if (!string.IsNullOrEmpty(actionPath))
				{
					text = (Directory.Exists(actionPath) ? (Path.GetDirectoryName(actionPath.TrimEnd('\\')) ?? "") : (Path.GetDirectoryName(actionPath) ?? ""));
				}
				if (text.Length == 0)
				{
					_host.Notify(Loc.T("没有可以返回的上一级目录"));
					break;
				}
				SetInputText(text);
				Input.CaretIndex = Input.Text.Length;
				RunQuery();
				break;
			}
			case "builtin.refresh":
				RefreshIndex();
				break;
			case "builtin.dict":
				RunDictionaryCommand(command, tail);
				break;
			}
		}
		catch (Exception ex)
		{
			CoreLog.Error("内置命令执行失败", ex);
			_host.Notify(Loc.T("执行失败：") + ex.Message);
		}
	}

	private void RunDictionaryCommand(QbarCommand command, string tail)
	{
		string text = (tail ?? "").Trim();
		string text2 = (string.IsNullOrWhiteSpace(command.Keyword) ? "ol" : command.Keyword.Trim());
		if (text.Length == 0)
		{
			_host.Notify(Loc.F("在 {0} 后面输入要查的词，例如 {0} hello", text2));
			return;
		}
		HideQbar();
		DictionaryLaunchResult dictionaryLaunchResult = DictionaryLauncher.Launch(text, command, CurrentFolder(SelectedPath()), SelectedPath());
		if (!dictionaryLaunchResult.Ok)
		{
			_host.Notify(dictionaryLaunchResult.Message);
			return;
		}
		RecordHistory("command", dictionaryLaunchResult.External ? command.Title : Loc.T("网页词典"), dictionaryLaunchResult.Target, Results.SelectedIndex);
		if (dictionaryLaunchResult.Message.Length > 0)
		{
			_host.Notify(dictionaryLaunchResult.Message);
		}
	}

	private void RefreshIndex()
	{
		QbarPinyinIndex.Invalidate();
		if (!QbarIndex.Ready && !QbarIndex.Building)
		{
			QbarIndex.Start();
		}
		string message;
		if (QbarIndex.Ready)
		{
			message = Loc.F("文件索引已就绪：{0} 个文件 / {1} 个目录", QbarIndex.FileCount, QbarIndex.DirCount);
		}
		else
		{
			message = (QbarIndex.Building ? Loc.T("文件索引正在建立，稍后可用") : Loc.T("文件索引不可用，请检查索引目录权限"));
		}
		_host.Notify(message);
		QbarPinyinIndex.Start();
		RunQuery();
	}

	private string? SelectedPath()
	{
		QbarItem qbarItem = Results.SelectedItem as QbarItem;
		bool flag = qbarItem != null;
		if (flag)
		{
			QbarKind kind = qbarItem.Result.Kind;
			bool flag2 = ((kind == QbarKind.Run || kind == QbarKind.File) ? true : false);
			flag = flag2;
		}
		if (flag && qbarItem.Result.Payload.Length > 0)
		{
			return qbarItem.Result.Payload;
		}
		for (int i = 0; i < _items.Count; i++)
		{
			QbarResult result = _items[i].Result;
			QbarKind kind = result.Kind;
			flag = ((kind == QbarKind.Run || kind == QbarKind.File) ? true : false);
			if (flag && result.Payload.Length > 0)
			{
				return result.Payload;
			}
		}
		return null;
	}

	private static string CurrentFolder(string? actionPath)
	{
		if (!string.IsNullOrEmpty(actionPath))
		{
			try
			{
				if (Directory.Exists(actionPath))
				{
					return actionPath;
				}
				string directoryName = Path.GetDirectoryName(actionPath);
				if (!string.IsNullOrEmpty(directoryName))
				{
					return directoryName;
				}
			}
			catch (Exception ex)
			{
				CoreLog.Swallow(ex, "推断命令工作目录");
			}
		}
		return Environment.CurrentDirectory;
	}

	private static string UniquePath(string folder, string baseName, string extension)
	{
		string text = Path.Combine(folder, baseName + extension);
		int num = 2;
		while (File.Exists(text) || Directory.Exists(text))
		{
			text = Path.Combine(folder, baseName + " (" + num++ + ")" + extension);
		}
		return text;
	}

	private void RecordHistory(string kind, string name, string path, int rank)
	{
		QbarSearchOptions search = _host.Settings.Qbar.Search;
		if ((search == null || search.HistoryEnabled) && !string.IsNullOrEmpty(path))
		{
			QbarHistory.Record(kind, name, path, Input.Text, rank);
		}
	}

	private void ApplyRowPalette()
	{
		/* ★ T1：这一处原本**自己又算了一遍面板色再判一次 IsLightColor**，
		 * 是三处判据里最容易和玻璃外观走岔的一处（它甚至不经过 _panelColor）。
		 * 现在统一走 CurrentForeground。 */
		ForegroundPalette pal = CurrentForeground;
		SolidColorBrush solidColorBrush = Frozen(pal.Primary);
		SolidColorBrush solidColorBrush2 = Frozen(pal.Secondary);
		SolidColorBrush solidColorBrush3 = Frozen(pal.RowTertiary);
		foreach (TextBlock item in FindAll<TextBlock>((DependencyObject)(object)Results))
		{
			TextBlock current;
			double fontSize = (current = item).FontSize;
			SolidColorBrush foreground;
			if (fontSize >= 13.5)
			{
				foreground = solidColorBrush;
			}
			else
			{
				foreground = ((!(fontSize >= 11.0)) ? solidColorBrush3 : solidColorBrush2);
			}
			current.Foreground = foreground;
		}
	}

	private void UpdateMode()
	{
		if (_menuFile != null)
		{
			return;
		}
		if (_chip != null)
		{
			TextBlock hintText = HintText;
			hintText.Text = _chip.Kind switch
			{
				ChipKind.Search => Loc.T("Enter 搜索"), 
				ChipKind.Web => Loc.T("Enter 打开"), 
				_ => Loc.T("Enter 启动"), 
			};
			return;
		}
		string text = Input.Text;
		string text2 = Loc.T("Enter 执行");
		if (text.StartsWith('='))
		{
			text2 = "Enter 复制结果";
		}
		else if (text.StartsWith('/'))
		{
			text2 = "内置命令";
		}
		else if (text.Contains(' ') && _host.Settings.Search.Any((QEntry s) => s.Key.Equals(text.Split(' ')[0], StringComparison.OrdinalIgnoreCase)))
		{
			text2 = Loc.T("搜索");
		}
		else if (text.Length > 0 && QbarService.LooksLikeMath(text))
		{
			text2 = Loc.T("计算");
		}
		HintText.Text = text2;
	}

	private void UpdateHint()
	{
		if (_menuFile == null && Results.SelectedItem is QbarItem qbarItem)
		{
			TextBlock hintText = HintText;
			string text;
			switch (qbarItem.Result.Kind)
			{
			case QbarKind.Math:
			case QbarKind.Dictionary:
				text = Loc.T("Enter 复制结果");
				break;
			case QbarKind.Clipboard:
				text = Loc.T("Enter 粘贴");
				break;
			case QbarKind.Window:
				text = Loc.T("Enter 切换窗口");
				break;
			case QbarKind.Command:
				text = Loc.T("Enter 执行");
				break;
			case QbarKind.Search:
				text = ((_chip != null) ? Loc.T("Enter 搜索") : Loc.T("Enter 打开搜索"));
				break;
			case QbarKind.Web:
				text = Loc.T("Enter 打开网址");
				break;
			case QbarKind.Run:
				text = Loc.T("Enter 启动");
				break;
			default:
				text = Loc.T("Enter 执行");
				break;
			}
			hintText.Text = text;
		}
	}

	private void PinSelected()
	{
		if (!(Results.SelectedItem is QbarItem qbarItem))
		{
			return;
		}
		QbarResult r = qbarItem.Result;
		QbarKind kind = r.Kind;
		if (((uint)(kind - 2) > 1u && kind != QbarKind.File) || 1 == 0)
		{
			_host.Notify(Loc.T("这条结果不能固定：请选择文件、文件夹、网址或程序"));
		}
		else
		{
			if (string.IsNullOrWhiteSpace(r.Payload))
			{
				return;
			}
			List<QEntry> pinned = _host.Settings.Qbar.Pinned;
			if (pinned.Any((QEntry x) => x.Value.Equals(r.Payload, StringComparison.OrdinalIgnoreCase)))
			{
				_host.Notify(Loc.T("这个目标已经固定过了"));
				return;
			}
			object obj;
			if (!string.IsNullOrWhiteSpace(r.Title))
			{
				obj = r.Title;
			}
			else
			{
				string fileName = Path.GetFileName(r.Payload.TrimEnd(new char[2] { '\\', '/' }));
				obj = ((fileName != null && fileName.Length > 0) ? fileName : r.Payload);
			}
			string key;
			string text = (key = (string)obj);
			int num = 2;
			while (pinned.Any((QEntry x) => x.Key.Equals(key, StringComparison.OrdinalIgnoreCase)))
			{
				key = $"{text} {num++}";
			}
			pinned.Add(new QEntry
			{
				Key = key,
				Value = r.Payload,
				Comment = text,
				IconPath = (r.IconPath ?? ""),
				Arguments = r.Arguments,
				RunAsAdmin = r.RunAsAdmin
			});
			_host.SaveSettings();
			_host.FlushSettings();
			_host.Notify(Loc.F("已固定到 Qbar：{0}", text));
		}
	}

	private void ExecuteSelected()
	{
		if (_closing || !(Results.SelectedItem is QbarItem qbarItem))
		{
			return;
		}
		if (_menuFile != null)
		{
			if (_menuActions.TryGetValue(qbarItem.Result.Arguments, out Action value))
			{
				value?.Invoke();
			}
		}
		else
		{
			ExecuteResult(qbarItem.Result);
		}
	}

	private void ExecuteResult(QbarResult result)
	{
		if (_closing || (result.Action.Length > 0 && TryRunAction(result)))
		{
			return;
		}
		if (result.Kind == QbarKind.File && result.Payload.Length > 0)
		{
			RecordHistory("select", result.Title, result.Payload, Results.SelectedIndex);
		}
		CoreLog.Info("[Qbar] 执行结果：" + result.Title);
		HideQbar();
		((DispatcherObject)this).Dispatcher.BeginInvoke((Delegate)(Action)(() =>
		{
			try
			{
				_host.Qbar.Execute(result, BuildCallbacks());
			}
			catch (Exception ex)
			{
				CoreLog.Error("Qbar 执行失败", ex);
				_host.Notify(Loc.T("执行失败：") + ex.Message);
			}
		}), (DispatcherPriority)4, Array.Empty<object>());
	}

	private void OnResultsRightClick(object sender, MouseButtonEventArgs e)
	{
		e.Handled = true;
		if (_menuFile != null)
		{
			CloseFileMenu();
			return;
		}
		ListBox results = Results;
		object originalSource = e.OriginalSource;
		if (results.ContainerFromElement((DependencyObject)((originalSource is DependencyObject) ? originalSource : null)) is ListBoxItem { DataContext: QbarItem dataContext })
		{
			QbarResult result = dataContext.Result;
			if (result.Kind == QbarKind.File && result.Payload.Length != 0)
			{
				OpenFileMenu(dataContext);
			}
		}
	}

	private void OpenFileMenu(QbarItem owner)
	{
		string path = owner.Result.Payload;
		bool flag = Directory.Exists(path);
		bool num = flag || File.Exists(path);
		bool num2 = !flag && IsRunnableFile(path);
		_menuFile = owner;
		_menuReturnItems = _items;
		_menuReturnIndex = Results.SelectedIndex;
		_menuActions.Clear();
		List<QbarItem> rows = new List<QbarItem>();
		int seq = 0;
		Add("打开", path, "\ue8e5", () =>
		{
			QbarItem qbarItem = owner;
			CloseFileMenu();
			ExecuteResult(qbarItem.Result);
		});
		if (num2)
		{
			Add("以管理员身份运行", path, "\ue7ef", () =>
			{
				CloseFileMenu();
				HideQbar();
				((DispatcherObject)this).Dispatcher.BeginInvoke((Delegate)(Action)(() =>
				{
					RunAsAdmin(path);
				}), Array.Empty<object>());
			});
		}
		if (num)
		{
			AddLocal("打开所在文件夹", flag ? Loc.T("上一级") : Loc.T("在资源管理器中选中"), "\ue8b7", () =>
			{
				OpenContainingFolder(path);
			});
			AddLocal("复制", path, "\ue8c8", () =>
			{
				SetFileClipboard(path, cut: false);
			});
			AddLocal("剪切", path, "\ue8c6", () =>
			{
				SetFileClipboard(path, cut: true);
			});
		}
		AddLocal("复制路径", path, "\ue71b", () =>
		{
			CopyText(path);
		});
		if (num)
		{
			AddLocal("属性", path, "\ue946", () =>
			{
				ShowProperties(path);
			});
		}
		if (owner.Result.Suggestion.Length > 0)
		{
			bool hideFolder = flag;
			AddLocal(hideFolder ? Loc.T("不建议此文件夹") : Loc.T("不建议此文件"), path, "\ue7ba", () =>
			{
				SuggestionsService suggestions = _host.Suggestions;
				if (suggestions != null)
				{
					if (suggestions.Hide(path, hideFolder, out string error))
					{
						ToastWindow.Show(Loc.T("已隐藏，可在设置里还原"), "info");
						if (Input.Text.Length == 0)
						{
							RunQuery();
						}
					}
					else
					{
						ToastWindow.Show(Loc.T("隐藏失败：") + error, "error");
					}
				}
			});
		}
		AddLocal("返回搜索结果", Loc.T("Esc"), "\ue72b", () =>
		{
		});
		MenuHeaderText.Text = path;
		MenuHeaderBox.Visibility = Visibility.Visible;
		ModeIconBox.Visibility = Visibility.Visible;
		ModeIcon.Text = "\ue712";
		HintText.Text = Loc.T("Enter 执行");
		FooterHint.Text = Loc.T("↑↓ 选择    Enter 执行    Esc 或右键返回搜索结果");
		_items = rows;
		Results.ItemsSource = _items;
		if (_items.Count > 0)
		{
			Results.SelectedIndex = 0;
		}
		Results.ScrollIntoView(Results.SelectedItem);
		void Add(string title, string detail, string glyph, Action run)
		{
			int num3 = ++seq;
			string text = num3.ToString(CultureInfo.InvariantCulture);
			_menuActions[text] = run;
			QbarResult result = new QbarResult(QbarKind.Command, title, detail, "", "", null, RunAsAdmin: false, text)
			{
				Glyph = glyph
			};
			rows.Add(new QbarItem(result, _host.Settings.Qbar.ShowIcons));
		}
		void AddLocal(string title, string detail, string glyph, Action run)
		{
			Add(title, detail, glyph, () =>
			{
				CloseFileMenu();
				run();
			});
		}
	}

	private void CloseFileMenu()
	{
		if (_menuFile != null)
		{
			_menuFile = null;
			_menuActions.Clear();
			MenuHeaderBox.Visibility = Visibility.Collapsed;
			ModeIconBox.Visibility = Visibility.Collapsed;
			FooterHint.Text = Loc.T("↑↓ 选择    Enter 执行    Tab 补全    Esc 关闭");
			_items = _menuReturnItems;
			Results.ItemsSource = _items;
			if (_items.Count > 0)
			{
				Results.SelectedIndex = Math.Clamp(_menuReturnIndex, 0, _items.Count - 1);
			}
			UpdateMode();
			UpdateHint();
		}
	}

	private static bool IsRunnableFile(string path)
	{
		string extension = Path.GetExtension(path);
		if (!extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".bat", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase))
		{
			return extension.Equals(".msi", StringComparison.OrdinalIgnoreCase);
		}
		return true;
	}

	private void RunAsAdmin(string path)
	{
		try
		{
			// 提权启动也要带工作目录：UAC 只换令牌，不换"子进程的家"
			Process.Start(ExternalLaunch.ForTarget(path, runAs: true));
			RecentTargets.Record(path);
		}
		catch (Exception ex)
		{
			_host.Notify(Loc.T("以管理员身份运行失败：") + ex.Message);
		}
	}

	private void OpenContainingFolder(string path)
	{
		Task.Run(() =>
		{
			WindowService.RevealOutcome revealOutcome = WindowService.RevealInForeground(path, openFolderOnly: false);
			if (revealOutcome.Launched)
			{
				if (revealOutcome.WentUp)
				{
					_host.Notify(Loc.T("文件已不在了，已打开上级目录"));
				}
			}
			else
			{
				_host.Notify(Loc.T(revealOutcome.Reachable ? "打开文件夹失败：" : "所在位置无法访问") + ((revealOutcome.Why.Length > 0) ? revealOutcome.Why : ""));
			}
		});
	}

	private void SetFileClipboard(string path, bool cut)
	{
		try
		{
			DataObject dataObject = new DataObject();
			dataObject.SetFileDropList(new StringCollection { path });
			dataObject.SetData("Preferred DropEffect", new MemoryStream((!cut) ? new byte[4] { 1, 0, 0, 0 } : new byte[4] { 2, 0, 0, 0 }));
			ClipboardAccess.SetDataObject(dataObject, copy: true);
			_host.Notify(cut ? Loc.T("已剪切到剪贴板") : Loc.T("已复制到剪贴板"));
		}
		catch (Exception ex)
		{
			_host.Notify(Loc.T("写入剪贴板失败：") + ex.Message);
		}
	}

	private void CopyText(string text)
	{
		try
		{
			ClipboardAccess.SetText(text);
			_host.Notify(Loc.T("路径已复制"));
		}
		catch (Exception ex)
		{
			_host.Notify(Loc.T("复制失败：") + ex.Message);
		}
	}

	private void ShowProperties(string path)
	{
		Thread thread = new Thread(() =>
		{
			try
			{
				NativeMethods.SHELLEXECUTEINFO info = new NativeMethods.SHELLEXECUTEINFO
				{
					cbSize = Marshal.SizeOf<NativeMethods.SHELLEXECUTEINFO>(),
					fMask = 12u,
					hwnd = IntPtr.Zero,
					lpVerb = "properties",
					lpFile = path,
					nShow = 1
				};
				if (!NativeMethods.ShellExecuteExW(ref info))
				{
					throw new Win32Exception(Marshal.GetLastWin32Error());
				}
			}
			catch (Exception ex)
			{
				string msg = ex.Message;
				((DispatcherObject)this).Dispatcher.BeginInvoke((Delegate)(Action)(() =>
				{
					_host.Notify(Loc.T("打开属性失败：") + msg);
				}), Array.Empty<object>());
			}
		});
		thread.IsBackground = true;
		thread.Name = "InputPlus.Properties";
		thread.SetApartmentState(ApartmentState.STA);
		thread.Start();
	}

	private QbarService.QbarCallbacks BuildCallbacks()
	{
		return new QbarService.QbarCallbacks(_host.Notify, (string text) =>
		{
			try
			{
				ClipboardAccess.SetText(text);
			}
			catch
			{
			}
		}, (string text) =>
		{
			_host.Clipboard.PasteText(text);
		}, OpenTarget, RunTarget, RunCommand, (string action) =>
		{
			_host.InvokeAction(action, "");
		});
	}

	private void OpenTarget(string target)
	{
		if (target.StartsWith("http", StringComparison.OrdinalIgnoreCase) || target.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
		{
			_host.Context.OpenUrl(target);
			return;
		}
		try
		{
			// 打开文件/文件夹都走统一入口：本机路径自动带上它自己的目录
			Process.Start(ExternalLaunch.ForTarget(target));
			RecentTargets.Record(target);
		}
		catch (Exception ex)
		{
			_host.Notify(Loc.T("打开失败：") + ex.Message);
		}
	}

	private void RunTarget(string target, bool asAdmin, string args)
	{
		try
		{
			/* 目标是自己目录里的程序时，"工作目录"决定它读哪份配置 ——
			 * 交给统一入口算，别在这里另写一份判断。 */
			Process.Start(ExternalLaunch.ForTarget(target, args, asAdmin));
			RecentTargets.Record(target);
		}
		catch (Exception ex)
		{
			_host.Notify(Loc.T("启动失败：") + ex.Message);
		}
	}

	private void RunCommand(string command)
	{
		if (command == null)
		{
			return;
		}
		switch (command.Length)
		{
		case 8:
			switch (command[4])
			{
			case 'H':
				if (command == "openHelp")
				{
					_host.ShowMainWindow("help");
				}
				break;
			case 'M':
				if (command == "openMath")
				{
					_host.ShowMathBoard();
				}
				break;
			}
			break;
		case 13:
			switch (command[0])
			{
			case 'o':
				if (command == "openClipboard")
				{
					_host.ShowClipboardHistory();
				}
				break;
			case 't':
				if (command == "toggleEnabled")
				{
					_host.ToggleEnabled();
				}
				break;
			}
			break;
		case 12:
			if (command == "openSettings")
			{
				_host.ShowMainWindow("settings");
			}
			break;
		case 5:
			if (command == "touch")
			{
				CreateDesktopFile();
			}
			break;
		case 6:
			if (command == "reload")
			{
				_host.ReloadAll();
			}
			break;
		case 4:
			if (command == "exit")
			{
				_host.ExitApp();
			}
			break;
		case 7:
		case 9:
		case 10:
		case 11:
			break;
		}
	}

	private void CreateDesktopFile()
	{
		string text = TextPromptWindow.Ask(this, Loc.T("创建文件"), Loc.T("文件名"), "新建文件.txt");
		if (string.IsNullOrWhiteSpace(text))
		{
			return;
		}
		text = Path.GetFileName(text.Trim());
		if (text.Length == 0)
		{
			return;
		}
		string path = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
		try
		{
			if (Registry.GetValue("HKEY_CURRENT_USER\\Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\User Shell Folders", "Desktop", null) is string { Length: >0 } text2)
			{
				string text3 = Environment.ExpandEnvironmentVariables(text2);
				if (Directory.Exists(text3))
				{
					path = text3;
				}
			}
		}
		catch
		{
		}
		string text4 = Path.Combine(path, text);
		if (File.Exists(text4))
		{
			string fileNameWithoutExtension = Path.GetFileNameWithoutExtension(text);
			string extension = Path.GetExtension(text);
			for (int i = 1; i < 1000; i++)
			{
				if (!File.Exists(text4))
				{
					break;
				}
				text4 = Path.Combine(path, $"{fileNameWithoutExtension} ({i}){extension}");
			}
		}
		try
		{
			File.WriteAllText(text4, "");
			_host.Notify(Loc.T("已创建：") + text4);
		}
		catch (Exception ex)
		{
			_host.Notify(Loc.T("创建失败：") + ex.Message);
		}
	}

	private void OnResultClick(object sender, MouseButtonEventArgs e)
	{
		object originalSource = e.OriginalSource;
		DependencyObject val = (DependencyObject)((originalSource is DependencyObject) ? originalSource : null);
		if (val != null && FindAncestor<ListBoxItem>(val) != null)
		{
			ExecuteSelected();
		}
	}

	private static T? FindAncestor<T>(DependencyObject? d) where T : DependencyObject
	{
		while (d != null)
		{
			T val = (T)(object)((d is T) ? d : null);
			if (val != null)
			{
				return val;
			}
			d = VisualTreeHelper.GetParent(d);
		}
		return default;
	}
}
