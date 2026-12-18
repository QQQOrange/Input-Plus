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
			QbarChip? chip = result.Chip;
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
			string? text = result.Glyph;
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
				ImageSource? imageSource = ShellIcons.TryGetCached(item, num2, num);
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
				WindowCollection? windowCollection = Application.Current?.Windows;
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

	// ---------------- 按键流判据（2026-12-13，第八轮） ----------------
	//
	// 判据源从**文本**换成**物理键**：中文输入法会把 `；ipdv` 改写成 `；IP地址`，
	// 屏幕上的字符串与触发词在折叠意义上也永远不可能相等 —— 文本判据在真机上必然不命中，
	// 无论加多少时间窗都救不回来（前三轮修的就是这个假设）。引擎那边一直按**键**判，所以它是对的。
	//
	// 这里要记全三样东西，判据才成立（见 QbarKeyTrace 的类注释）：
	//   · 键字符（折叠后，一个键一个字符）；
	//   · 每颗键按下那一刻 `Input.Text.Length` 是多少（"删几个字"的**唯一**来源，测出来的）；
	//   · 那颗键按下时输入法在不在组字（第一个键就在组字 ⇒ 那一段不属于我们）。

	/// <summary>
	/// 键流痕迹：最近按下的会产字符的键 + 每颗键按下那一刻的 `Input.Text.Length` + 组字标记。
	///
	/// 为什么是这样一个类、不是三个散在这里的 List：三条记录"同长"是全部正确性的前提，
	/// 散着放的时候任何一处漏配对都**不会编译报错** —— 只会让快照与键错位一格，
	/// 然后静默地删错位置（那一类事故是不可逆的：删进用户正文）。
	/// 它本身是纯数据（无 UI / 无 IO），`--selftest` 逐格钉住（`TestQbarPhysicalTrace`）。
	///
	/// ⚠ 喂它的地方**只有** `FeedPhysicalKey`（挂在输入框级 `PreviewKeyDown` 上）。
	/// 别在 `OnWindowKeyDown` 里再喂一遍：窗口级隧道事件先于输入框级触发，两处都喂会把
	/// 每一颗键记两次，键流变成 `;;ipdv`，匹配器的 `ConsumedLength` 与快照一起错位。
	/// </summary>
	private readonly QbarKeyTrace _keyTrace = new();

	/// <summary>
	/// 待展开：按了空格、判出要展开、但文本还没落定（null = 没有待办）。
	///
	/// 这正是 `_snippetImePendingRecheckMs` 想干而没干成的事，区别在于**等的东西不一样**：
	/// 旧补判等的是"这一次 `CompositionEnd` 算不算真提交"（猜事件语义：三条证据 + 两个时间窗
	/// + 一层 Esc 取消，猜错就全错），这里等的是"文本变了没有"（必然发生的事实）。
	/// 三个落盘尝试点（空格那一刻 / 每次文本变化 / 组字结束）共用同一个**幂等**函数
	/// `TryCommitPendingKeyExpand`：谁先满足谁落盘，落盘即清 —— 正文贴两遍在结构上不可能。
	/// </summary>
	private PhysicalPlan? _pendingKeyExpand;

	/// <summary>待办立起来的时刻（`Environment.TickCount64` 毫秒，0 = 没有待办）。**仅泄漏兜底 + 日志**，不参与语义。</summary>
	private long _pendingKeyExpandAtMs;

	/// <summary>
	/// 待办的泄漏兜底（毫秒）：**只防止一次待办永远挂着**，不参与任何判定。
	///
	/// 真机上"输入法永远不提交"完全可能（用户中途取消、面板被别的窗口盖住），那时待办留着
	/// 本身没有害处（它不会改文本），但会一直占着那条计划、让日志里到处都是它。
	/// 5 秒足够覆盖任何输入法的提交延迟；**判据本身没有时间窗**，别把这一条读成"超时就不展开"。
	/// </summary>
	internal const int PendingKeyExpandMaxWaitMs = 5000;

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

	public QbarWindow(AppHost host)
	{
		_host = host;
		InitializeComponent();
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

	/// <summary>
	/// 前景色板走"浅底深字"还是"深底白字"—— **全工程唯一判据**：只看面板主色。
	/// 面板主色在 <c>auto</c> 时就是主题的 <c>Brush.SurfaceAlt</c>，所以主题一变它自动跟着变。
	/// </summary>
	private bool LightForeground => IsLightColor(_panelColor);

	/// <summary>自检用：把 <see cref="LightForeground"/> 的判据拿出来直接问一个面板色。</summary>
	internal static bool LightForegroundForTest(Color panelColor) => IsLightColor(panelColor);

	/// <summary>
	/// 面板底色的**纯计算**：配置是 <c>auto</c>/空白/无效时跟主题走，否则用配置的固定色。
	/// 抽成 static 纯函数是为了自检能直接喂两套主题色，不必真开一个窗口。
	/// </summary>
	internal static Color PanelColorForTheme(string? configured, Color themeSurface, Color fallback)
	{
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
			 * 会让整个面板反过来。 */
			return themeSurface == Colors.Transparent ? fallback : themeSurface;
		}
	}

	/// <summary>
	/// 面板底色（`auto` 时跟主题走）。三处调用点原先各写一遍同样的表达式，
	/// 现在收在这里，避免以后改一处漏两处。
	/// </summary>
	private Color ResolvePanelColor()
		=> PanelColorForTheme(_host.Settings.Qbar.PanelColor,
			ThemePanelColor(), Color.FromRgb(0x1C, 0x1F, 0x27));

	/// <summary>
	/// </summary>
	/// <param name="Primary">主文字（<c>Brush.OverlayText</c>）。</param>
	/// <param name="Secondary">次级文字（<c>Brush.OverlayTextSecondary</c>）。</param>
	/// <param name="Chip">标签关闭钮 / 输入框右侧提示，介于次级与三级之间。</param>
	/// <param name="Tertiary">三级文字（<c>Brush.OverlayTextTertiary</c>：底部操作提示、徽章）。</param>
	/// <param name="RowTertiary">
	/// 结果行里最小字号那一档，与 <see cref="Tertiary"/> 可以取不同值（浅底 <c>#8A93A6</c> / 深底 <c>#7F8DA8</c>）。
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
			/* 原来是 `(T)(object)((child is T) ? child : null)` 再判 null —— 两次 CS8600 都在这。
			 * 改成模式匹配，语义一模一样：是 T 就吐出来，不是就跳过。 */
			if (child is T match)
			{
				yield return match;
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
			string text = $"{qbar.AccentColor}|{color}|{InputPlus.Core.Settings.QbarOptions.FixedPanelOpacity}|{InputPlus.Core.Settings.QbarOptions.FixedBlurStrength}|{qbar.TextFontSize}|{qbar.LineHeight}|{qbar.ListCount}|{ThemeStamp()}";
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
				/* 背景模糊强度固定为 50（> 0）：尝试开系统亚克力。 */
				bool flag = InputPlus.Core.Settings.QbarOptions.FixedBlurStrength > 0;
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
		if (_host != null && _escInterceptor != null && (object?)_host.Engine.KeyInterceptor == _escInterceptor)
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
		for (DependencyObject? val = source; val != null; val = ParentOf(val))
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

		/* 新一局：键流痕迹、待展开、组字状态一起清。
		 *
		 * ★ 组字状态必须清（T6 的原话）：上一局如果是在**组字中途**被关掉的（Esc / 点到面板外面），
		 * `CompositionEnd` 就永远不会来，`_imeComposing` 会一直停在 true —— 之后每一次 TextChanged
		 * 都在 `if (_imeComposing) { …; return; }` 那一行被吃掉：别名不展开、查询不刷新，
		 * 整个面板看起来"功能没了"，而原因只是上一次关窗时正好在打字。
		 *
		 * ★ 待展开也必须清：上一局立下的计划描述的是**上一局**屏幕上的一段，
		 * 套在新一局上就是"删掉用户刚打的字"。痕迹同理（新一局的键流从零开始）。
		 * `_pendingQueryAfterComposition` 也一样（留着会让下次组字多排一次查询）。 */
		_keyTrace.Clear();
		DropPendingKeyExpand(null);
		_imeComposing = false;
		_pendingQueryAfterComposition = false;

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
			QbarOptions qbar = _host.Settings.Qbar;
			/* F08：目标屏 = 前台窗口所在屏（拿不到 → 降级到自身屏/主屏）。 */
			nint foregroundWindow = NativeMethods.GetForegroundWindow();
			Rect workDip;
			bool haveDip = ScreenPlacement.TryGetWorkAreaDipFor(this, foregroundWindow, out workDip);
			bool dipPlaced = false;
			if (haveDip)
			{
				double widthDip = double.IsNaN(Width) || Width <= 0 ? 760.0 : Width;   // XAML: Width=760
				var (left, top) = ScreenPlacement.ComputeDipPosition(workDip, widthDip, windowDipH: 0,
					custom: qbar.CustomPosition, fx: qbar.PositionX, fy: qbar.PositionY);
				Left = left;
				Top = top;
				dipPlaced = true;
			}
			else
			{
				/* 原降级：主屏工作区（系统 DPI 的 DIP）。只在"目标屏解析不出来"时走到。 */
				Rect workArea = SystemParameters.WorkArea;
				Left = workArea.Left + (workArea.Width - Width) / 2.0;
				Top = workArea.Top + workArea.Height * 0.22;
			}

			Show();
			try
			{
				UpdateLayout();
			}
			catch
			{
			}

			/* F08：Show() 前已经把位置算对 → 不再 PlaceAt/Place 二次瞬移。
			 * 只有在 DIP 定位不可用（拿不到工作区）时才回退旧的二段式（保留为 fallback，不删）。 */
			if (!dipPlaced)
			{
				if (qbar.CustomPosition)
				{
					ScreenPlacement.PlaceAt(this, qbar.PositionX, qbar.PositionY, foregroundWindow);
				}
				else
					ScreenPlacement.Place(this, ScreenPlacement.Anchor.UpperCenter, 12.0, 12.0, foregroundWindow);
			}
		}
		_openedAt = DateTime.Now;
		AttachEscInterceptor();
		StartOutsideWatch();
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
			/* F08：原来是 UpdateLayout(); Results.UpdateLayout(); UpdateLayout(); —— 三轮。
			 * UpdateLayout() 已同步走完整个可视树的 Measure/Arrange（含 Results），
			 * 中间那次 Results.UpdateLayout() 只是把它被父级 invalidate 的容器再排一次；
			 * 顺序调成"先让 Results 排、再整体收口一次"，保留高度观测日志。 */
			double before = ActualHeight;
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

		try { Panel.InvalidateVisual(); }
		catch (Exception ex) { CoreLog.Swallow(ex, "Qbar 首帧：重绘"); }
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
			QbarFilter? qbarFilter = QbarFilterCatalog.Create(_host.Settings.Qbar.Filters).All.FirstOrDefault((QbarFilter f) => string.Equals(f.Id, filterId, StringComparison.Ordinal));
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
		QbarCommand? qbarCommand = DictionaryLauncher.EffectiveCommand(_host.Settings.Qbar.Commands);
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

	/* 换局：键流痕迹与待展开一起作废（理由见 Open() 里同一段说明）。 */
	_keyTrace.Clear();
	DropPendingKeyExpand("窗口关闭");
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

	/* 同上：面板收起 = 换局。 */
	_keyTrace.Clear();
	DropPendingKeyExpand("面板收起");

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
		QbarService.QuickCommand? quickCommand = QbarService.FindQuickCommand(Input.Text);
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
		QbarChip? qbarChip = _host.Qbar.ResolveChip(text);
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
				ImageSource? imageSource = IconCache.FromExecutable(chip.Value);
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
		/* 程序自己往控件里写文本（预填 / 芯片 / 过滤串 / 选中联想词）：屏幕上的那一段
		 * 从此与键流对不上。留着痕迹，下一次按空格就会拿"上一份内容"的快照
		 * 去删"这一份内容"的字符 —— 那一删是不可逆的，直接进用户正文。 */
		_keyTrace.Clear();
		DropPendingKeyExpand("程序写文本");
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

	/// <summary>
	/// 把一颗按键记进键流痕迹。**只记账，不改文本、不判展开**（判定在空格那一刻）。
	///
	/// ## 为什么用 `KeyInterop.VirtualKeyFromKey` + `HotkeyEngine.AsciiCharOf`
	///
	/// `AsciiCharOf` 是"虚拟键 → 字符"的**唯一** US 布局表（引擎那条链也用它）。
	/// 在 qbar 里另写一份映射的下场很具体：同一个键在面板里和在记事本里产出不同字符，
	/// 于是"同一串键"在两条路上判出不同结论 —— 而这正是这一轮要消灭的那种不一致。
	/// 它认不出的键（方向键 / 功能键 / 各种控制键）返回 null，见下面那条早退。
	///
	/// ## 为什么"认不出的键"要整体作废，而不是跳过
	///
	/// 键流的意义是"屏幕上这一段是这几颗键吐出来的"。只要发生了一颗**不产字符**的键，
	/// 这个对应关系就断了：方向键把光标挪走、退格少一个字、Delete 删前面一个、
	/// Esc 取消组字（一个字符都不上屏）、Enter 换行……任何一颗都可能让"倒数第 k 颗键的快照"
	/// 描述的位置失效。这时唯一安全的动作是整体作废：用户再敲一遍触发词就好，
	/// 而"猜它删了哪个字"的代价是删进用户正文（不可逆）。
	///
	/// ## 待办为什么要在这里丢
	///
	/// 待办的前提是"用户刚按完分隔符、还没接着打字"。新键一按这个前提就破了 ——
	/// 但**只有真的会产字符的键**才能丢：输入法在提交组字时可能额外派发几颗不产字符的控制键
	/// （`Key.None` / `VK_PROCESSKEY`），无条件在方法第一行丢会把"空格之后等提交"的那一次待办
	/// 提前打掉 —— 症状是"中文输入法下时好时坏"，正是本轮 bug 最讨厌的那种形状。
	/// </summary>
	private void FeedPhysicalKey(KeyEventArgs e)
	{
		var mods = Keyboard.Modifiers;

		/* 粘贴：这是本次**有意删掉**的那条输入方式（面板里粘贴 `；ipdv ` 不再展开，见
		 * docs/opt-qbar-ime-2.md 5.2 与 CHANGELOG 的「行为变更」）。
		 * 显式判一次而不是靠下面的"Ctrl 组合一律跳过"：Ctrl+V 确实不产字符，
		 * 但它会把一整段文本塞进控件 —— 痕迹里的快照从此与屏幕对不上，
		 * 留着就会把**粘贴进来的字**当成"这几颗键吐出来的东西"删掉。 */
		if ((mods & ModifierKeys.Control) != ModifierKeys.None
			&& (e.Key == Key.V || (e.Key == Key.ImeProcessed && e.ImeProcessedKey == Key.V)))
		{
			DropPendingKeyExpand("粘贴");
			_keyTrace.Clear();
			return;
		}

		/* Ctrl+A / Alt+Tab 之类不产字符的组合：不记、也**不清** ——
		 * 它们不改文本，屏幕上那一段还是那几颗键吐出来的。 */
		if ((mods & (ModifierKeys.Control | ModifierKeys.Alt)) != ModifierKeys.None)
		{
			return;
		}

		Key raw = e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;
		char? ch = HotkeyEngine.AsciiCharOf(
			KeyInterop.VirtualKeyFromKey(raw), (mods & ModifierKeys.Shift) != 0);

		if (ch == null)
		{
			/* 认不出 / 不产字符的键：屏幕上的这一段从此与键流对不上（理由见方法头）。 */
			DropPendingKeyExpand("不产字符的键");
			_keyTrace.Clear();
			if (QbarTextTraceOn)
			{
				CoreLog.Info($"[Qbar流] 键流作废 键={raw}({(int)raw}) 修饰={mods} 原因=不产字符");
			}
			return;
		}

		/* 空格不在这里记：它由上面的空格分支处理，处理完会把痕迹整体清掉（token 边界）。
		 * 记进去反而会让尾巴变成 `;ipdv `，而匹配器要求尾巴**正好**是触发词。 */
		if (ch.Value == ' ')
		{
			return;
		}

		/* 走到这里 = 这颗键**真的会往屏幕上加字符**：待办的前提（"还没接着打字"）破了，丢掉。 */
		DropPendingKeyExpand("新按键");

		/* 键字符**折叠后**再入痕：一个键一个字符，"键数"才等于"字符数"，
		 * 匹配器的 `ConsumedLength` 才能同时解释成"用掉几颗键"。
		 * 快照取**按下之前**的长度（字符还没落屏），这才是"要从哪儿开始删"的答案。 */
		_keyTrace.Push(SnippetMatcher.Fold(ch.Value), Input.Text?.Length ?? 0, _imeComposing);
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

		/* DEBUG-QBTEXT 第二档：输入框级的键 —— 与窗口级那一条对照着看，
		 * 才能分清"键被窗口层吃掉了"和"键进了输入框但判据没认出来"。
		 * `是分隔键` 直接写 <see cref="IsSeparatorKey"/> 的结论（只记账，不改它）。 */
		if (QbarTextTraceOn)
		{
			CoreLog.Info($"[Qbar流] 输入键 key={e.Key}({(int)e.Key}) " +
						 $"输入法键={e.ImeProcessedKey}({(int)e.ImeProcessedKey}) " +
						 $"修饰={Keyboard.Modifiers} 组字={_imeComposing} " +
						 $"是分隔键={IsSeparatorKey(e)} 键数={_keyTrace.Count}");
		}

		/* ★ 2026-12-13：喂键流痕迹。位置**在所有早退分支之前** ——
		 * 后面几十个分支里任何一个 `e.Handled = true` 都会把这一颗键吞掉，
		 * 而它正是"用户到底敲了什么"的唯一记录（见 FeedPhysicalKey）。 */
		FeedPhysicalKey(e);

		/* ★ 2026-12-13：空格 = 别名的分隔符，必须在**输入法之后、文本框之前**处理。
		 *
		 * 判据源是**键**不是文本：中文输入法会把 `；ipdv` 改写成 `；IP地址`，
		 * 屏幕上永远比不上 `;ipdv`（2026-12-12 探针实测），所以"等文本里出现触发词"
		 * 这条路在真机上永远等不到 —— 改成在这颗**键**上判定。
		 *
		 * ⚠ 但也**不能**在组字期间把空格拦下来：那一下是输入法用来提交候选的，
		 * 拦掉等于把用户的拼音卡在半空（1.9.0 现场：面板里留下一串
		 * `i'p'dv';'i'pd'v` 的残骸）。所以分两种情况：
		 *   · 没在组字 → 当场落盘并吞掉这一颗空格（干净，屏幕上连空格都不会闪一下）；
		 *   · 正在组字 → 只立待办、**绝不** Handled，让输入法照常提交；
		 *     等提交落屏（`OnCompositionEnd` / `OnInputChanged`）再落盘。
		 *
		 * 三个前提：无修饰键（Ctrl+Space / Alt+Space 是别人的）、空格键、
		 * `e.Handled` 只看**这一轮有没有真的改文本**（见下面 `handled` 的说明）。 */
		if (IsSeparatorKey(e) && Keyboard.Modifiers == ModifierKeys.None)
		{
			PhysicalPlanAttempt attempt = QbarPhysicalExpand.Plan(
				_keyTrace, Input.Text, Input.CaretIndex,
				_host.Settings.Global.Snippets, _host.Settings.Hotstring);

			bool handled = false;
			if (attempt.Plan is { } plan)
			{
				_pendingKeyExpand = plan;
				_pendingKeyExpandAtMs = Environment.TickCount64;

				/* ★ `handled` 取的是**这一轮真的改了文本**（`TryCommitPendingKeyExpand` 的返回值），
				 * **不是** `attempt.Plan != null`。三格：
				 *   · 命中 + 正在组字    → 没改（Commit ⇒ Waiting(Composing)）⇒ false
				 *     —— 那颗空格是输入法的**提交键**，吞了它用户的拼音就卡在半空；
				 *   · 命中 + 非组字      → 改了（当场落盘）⇒ true
				 *     —— 触发词已经在屏幕上，我们用自己的替换吃掉它；不吞会多一个空格；
				 *   · 未命中 / Rejected / Waiting → 没改 ⇒ false
				 *     —— 空格照常输入，用户打空格不受影响。
				 * 一句话：`e.Handled` 跟着"本轮是否真的改了文本"走，不跟着"是否命中"走。 */
				if (!_imeComposing)
				{
					handled = TryCommitPendingKeyExpand();
				}
			}

			if (QbarTextDebugOn)
			{
				LogKeyPlan(attempt, handled);
			}

			/* 空格 = token 硬边界（与引擎 ⑤ 分支的 `Reset()` 等价）。
			 * 不管命中没命中都清：下一段触发词从这颗空格之后重新数键 ——
			 * 否则"连打两条别名"时第二条会带着第一条的尾巴一起匹配，词边界还会假阴性。
			 *
			 * ⚠ 这颗空格**不入痕**：它是 token 边界，不是触发词的一部分。
			 * 入痕会让键流尾巴变成 `;ipdv `，而匹配器要求尾巴**正好**是触发词，于是永远不命中。 */
			_keyTrace.Clear();

			if (handled)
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
		QbarChip? chip = _chip;
		if (chip == null || chip.Kind != ChipKind.Search)
		{
			return false;
		}
		if (QbarService.LooksLikeProgram(chip.Value))
		{
			return false;
		}
		string text = (Input.Text ?? "").Trim();
		if (text.Length == 0)
		{
			return false;
		}
		keyword = text;
		/* 用上面已经判过非空的 chip（它是 _chip 的快照），别再回头解引用字段。 */
		engine = SuggestionEngines.Resolve(qbar.SuggestEngine, chip.Value);
		return true;
	}

	private void CancelSuggestionRequest()
	{
		_suggestTimer.Stop();
		CancellationTokenSource? suggestCts = _suggestCts;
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
		QbarChip? chip = _chip;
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
			/* 原来把 OriginalSource 硬转成 DependencyObject，转不了就往 ContainerFromElement 塞
			 * null（CS8600）。先模式匹配：转不了就不进这一支 —— 和原来「收到 null 返回 null」等价。 */
			if (originalSource is DependencyObject sourceElement
				&& (ItemsControl.ContainerFromElement(suggestList, sourceElement) as ListBoxItem)?.DataContext is string suggestion)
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
			/* ★ 2026-12-13：**落盘尝试点 2/3**（另外两个：空格那一刻、`OnCompositionEnd`）。
			 *
			 * 必须在 `_imeComposing` 早退**之前**：组字中也可能有待办要判 ——
			 * 判完是 `Waiting(Composing)`，一样不改文本，但那个"等"字只能由这条链路说出来。
			 *
			 * 为什么挂在 TextChanged 上、而不是只在空格那一刻判：中文输入法把触发词**改写**成汉字
			 * 发生在提交时，那一刻文本才第一次变成最终值。空格那一刻屏幕上可能只有一个 `；`
			 * （`span == 0` ⇒ Waiting），真正能落盘的是后面这一次。
			 *
			 * 幂等由 `TryCommitPendingKeyExpand` 保证：落盘即清待办，展开完就再也匹配不上。 */
			if (TryCommitPendingKeyExpand())
			{
				return;
			}

			if (_imeComposing)
			{
				_pendingQueryAfterComposition = true;
				return;
			}
			ScheduleQuery();
			ScheduleSuggestions();
		}
	}

	// ---------------- 就地展开别名（2026-12-03） ----------------

	/// <summary>
	/// `CLP_QBTEXT` 打开了没有（档位 ≥ 1）：每次判定写一行 `[Qbar文本]`（见 <see cref="LogKeyPlan"/>）。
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
	/// 写一行 `[Qbar文本]`：空格那一刻"看到了什么、为什么没成"（只在 `CLP_QBTEXT≥1` 时被调用）。
	///
	/// 字段顺序沿用第一版（`文本` 在最前、`命中`/`原因` 在最后），**原因码名字与 2026-12-13
	/// 那一版完全一致**（`NoMatch` / `PrefixFilteredOut` / `ExpandOnSpaceOff` / `NoSnippets` /
	/// `SameText`），所以之前按 `命中=` / `原因=` 做的 grep 一行都不用改。
	///
	/// 两栏是新的：
	///   · `键数=` —— 一眼分开"用户没打够键"（`键数` 小）和"打了但匹配不上"（`NoMatch`）；
	///   · `吞空格=` —— `e.Handled` 到底拦没拦那颗空格（组字中必须是 0，否则用户的拼音会卡半空）。
	/// </summary>
	private void LogKeyPlan(PhysicalPlanAttempt attempt, bool handled)
	{
		CoreLog.Info($"[Qbar文本] 文本=[{Escaped(Input.Text)}] 文本长度={(Input.Text?.Length ?? 0)} " +
					 $"键数={_keyTrace.Count} " +
					 $"组字={_imeComposing} " +
					 $"胶囊={(_chip != null ? 1 : 0)} 只读={(Input.IsReadOnly ? 1 : 0)} " +
					 $"条目={_host.Settings.Global.Snippets?.Count ?? -1} " +
					 $"命中={(attempt.Plan is { } p ? p.Trigger : "否")} " +
					 $"原因={attempt.Reason} 吞空格={(handled ? 1 : 0)}");
	}

	/// <summary>
	/// 放弃待展开（`why == null` = 正常消费掉了，不写日志）。
	///
	/// 每个放弃点都必须说明**是哪条事实破了**（新按键 / 不产字符的键 / 粘贴 / 前缀被改 /
	/// 跨度离谱 / 关面板 / 超时兜底）：下一轮真机日志要能区分
	/// "用户接着打字了"（正常）和"判据把该展开的拒了"（bug）。这两件事在旧日志里长得一模一样。
	/// </summary>
	private void DropPendingKeyExpand(string? why)
	{
		if (_pendingKeyExpand is not { } plan)
		{
			_pendingKeyExpandAtMs = 0;
			return;
		}
		if (why != null && QbarTextDebugOn)
		{
			CoreLog.Info($"[Qbar键] 放弃待展开（{plan.Trigger}）：{why}");
		}
		_pendingKeyExpand = null;
		_pendingKeyExpandAtMs = 0;
	}

	/// <summary>
	/// 落盘：把「待展开」那份计划变成屏幕上的一段正文。**幂等**，三个调用点共用。
	///
	/// 幂等的两个层次：待办为 null ⇒ 立刻 false（同一个待办不可能落盘两次）；
	/// 落盘后清待办 + 清痕迹 ⇒ 后到的调用点连计划都拿不到。
	/// 这就是"正文贴两遍"（这个 bug 最严重的回归形状）在结构上不可能的原因 ——
	/// 不是靠谁记得先清账，而是靠只有一条落盘路径。
	///
	/// 判定全部交给 <see cref="QbarPhysicalExpand.Commit"/>（纯函数，`--selftest` 逐格钉住）：
	/// 组字中 ⇒ **等**（既不是成功也不是失败）；前缀被改 / 跨度离谱 / 光标跑了 ⇒ 弃；
	/// 只有"位置对得上、且真的会改文本"才落盘。这里只做只有界面才能做的事：
	/// 读控件、包 `_suppressTextChanged`、写文本、记账、重排查询。
	/// </summary>
	/// <returns>true = 这一轮**真的改了文本**（调用方据此决定要不要 `e.Handled`）。</returns>
	private bool TryCommitPendingKeyExpand()
	{
		if (_pendingKeyExpand is not { } plan)
		{
			return false;
		}

		/* 泄漏兜底（**不参与语义**，判据本身没有时间窗）：见 PendingKeyExpandMaxWaitMs。 */
		if (_pendingKeyExpandAtMs != 0
			&& Environment.TickCount64 - _pendingKeyExpandAtMs > PendingKeyExpandMaxWaitMs)
		{
			DropPendingKeyExpand("超时兜底");
			return false;
		}

		try
		{
			if (_chip != null)
			{
				/* 胶囊模式：输入框里不是正文，别名不该在这儿展开。
				 * 这一格以前是**完全静默**的 —— 用户看到的"没展开"里有一整类就死在这儿，
				 * 而日志上一个字都没有。 */
				DropPendingKeyExpand("WindowChip");
				return false;
			}
			if (Input.IsReadOnly)
			{
				DropPendingKeyExpand("WindowReadOnly");
				return false;
			}

			HotstringOptions hs = _host.Settings.Hotstring ?? new HotstringOptions();
			PhysicalCommit r = QbarPhysicalExpand.Commit(
				plan, Input.Text, Input.CaretIndex,
				composing: _imeComposing, swallowSpace: hs.SwallowSpace);

			if (r.Outcome == PhysicalCommitOutcome.Waiting)
			{
				/* 组字中 / 字还没吐到屏幕上：**不落盘、不清待办**，等下一次文本变化再问一次。
				 * 这里如果清掉待办，中文输入法那一次提交就彻底没人接了（= 今天的行为）。 */
				if (QbarTextDebugOn)
				{
					CoreLog.Info($"[Qbar键] 继续等待 原因={r.Reason} 键={plan.KeyCount} " +
								 $"起点={plan.StartLen} 文本长度={(Input.Text?.Length ?? 0)}");
				}
				return false;
			}
			if (r.Outcome == PhysicalCommitOutcome.Rejected)
			{
				DropPendingKeyExpand(r.Reason.ToString());
				return false;
			}

			string now = Input.Text ?? "";
			string target = r.Target ?? "";

			/* 落盘前再比一次"结果与现状是否逐字相同"：`Plan` 那一刻的文本可能比现在还短
			 * （空格那一刻屏幕上只有一个 `；`），所以那次判断不能当最终结论 ——
			 * `SameText` 这一格必须拿**现在的**文本判，否则会白写一次 Text（动 Undo 栈和光标）。 */
			if (string.Equals(target, now, StringComparison.Ordinal))
			{
				DropPendingKeyExpand("SameText");
				return false;
			}

			/* 替换时必须用 _suppressTextChanged 包住：那一道闸的语义是
			 * "这是程序自己改的文本，别当成用户输入"。不包的话会重入 OnInputChanged，
			 * 拿我们刚写进去的正文再判一次 —— 正文里完全可能又以待触发的形式结尾。 */
			_suppressTextChanged = true;
			try
			{
				Input.Text = target;

				/* 光标必须落到末尾 —— 用户的下一个动作就是接着看/接着改这段正文。
				 * 不额外调 `Focus()`：面板自己有一套"谁该有焦点"的调度
				 * （BeginForceFocus / ScheduleRefocus / ApplyImePreference），
				 * 从这里再插一手只会和它们打架。 */
				Input.CaretIndex = target.Length;
			}
			finally
			{
				_suppressTextChanged = false;
			}

			/* 记账走引擎那一份（使用次数 + 防抖保存），不在这里另写一套。 */
			_host.Engine.NoteSnippetUsed(plan.Snippet);

			/* 落盘即清：待办 + 键流痕迹。痕迹不清的后果很具体 ——
			 * 用户紧跟着再打第二条别名时，两轮的键会在一条流里连起来，
			 * 词边界判据会把第二条判成"在词中间"（假阴性，症状是"第二条不展开"）。 */
			DropPendingKeyExpand(null);
			_keyTrace.Clear();

			/* `跨度=` 是 ⑦ #8 那一格的**唯一现场证据**：分段提交的输入法会在 `；I` 上落盘，
			 * 随后 `P地址` 拖在正文后面。现场一旦出现 `跨度 < 键数` 且已落盘，先看这一行。 */
			CoreLog.Info($"[Qbar] 片段展开：{plan.Trigger} → {plan.Payload.Length} 字" +
						 $"（物理键判据 键={plan.KeyCount} 起点={plan.StartLen} " +
						 $"跨度={now.Length - plan.StartLen} 正文={plan.Payload.Length}）");

			/* 文本已经落定，查询要按新内容重跑一次（TextChanged 被上面那道闸挡住了）。 */
			ScheduleQuery();
			ScheduleSuggestions();
			return true;
		}
		catch (Exception ex)
		{
			/* 展开失败绝不能影响打字：文本原样留着，用户最多看到"这条别名没展开"。
			 * 抛出去的话调用方是 WPF 的输入管线，异常会冒到 Dispatcher 的未处理异常上
			 * —— 那是整个进程消失。 */
			CoreLog.Swallow(ex, "Qbar 就地展开别名");
			return false;
		}
	}

	private void OnCompositionStart(object sender, TextCompositionEventArgs e)
	{
		_imeComposing = true;
		if (QbarTextDebugOn)
		{
			CoreLog.Info($"[Qbar提交] 组字开始 组字串长度={CompositionLength(e)} " +
						 $"文本长度={(Input.Text?.Length ?? 0)} 文本=[{Escaped(Input.Text)}]");
		}
		if (QbarTextTraceOn)
		{
			CoreLog.Info($"[Qbar流] 组字开始 组字串长度={CompositionLength(e)} " +
						 $"文本长度={(Input.Text?.Length ?? 0)} 在组字={_imeComposing} " +
						 $"尾部={CodePoints(Input.Text, 8)} 键数={_keyTrace.Count}");
		}
	}

	/// <summary>
	/// 组字更新：**只维护 `_imeComposing` 这个状态**。
	///
	/// ★ 2026-12-13：这里原来还记着"这次组字有没有带来过非空 CompositionText"
	/// （`_imeHadComposition`）—— 那是"这次 `CompositionEnd` 算不算真提交"的第一条证据。
	/// 新判据不再问那个问题（它只问"文本变了没有"），那笔账整体作废。
	///
	/// 为什么这条事件还得留着：WPF 对**普通键盘输入**也会派发 Start/Update/TextInput
	/// （`CompositionText` 一直是空的），正因如此"组字结束"从来不等于"输入法提交" ——
	/// 而 `_imeComposing` 是 `Commit` 第 2 步唯一依赖的状态，必须由这里维护。
	/// </summary>
	private void OnCompositionUpdate(object sender, TextCompositionEventArgs e)
	{
		_imeComposing = e.TextComposition.CompositionText.Length > 0;
		if (_imeComposing)
		{
			_pendingQueryAfterComposition = true;
		}
		if (QbarTextDebugOn)
		{
			CoreLog.Info($"[Qbar提交] 组字更新 组字串长度={CompositionLength(e)} " +
						 $"在组字={_imeComposing} " +
						 $"文本长度={(Input.Text?.Length ?? 0)} 文本=[{Escaped(Input.Text)}]");
		}
		if (QbarTextTraceOn)
		{
			CoreLog.Info($"[Qbar流] 组字更新 组字串长度={CompositionLength(e)} " +
						 $"文本长度={(Input.Text?.Length ?? 0)} 在组字={_imeComposing} " +
						 $"尾部={CodePoints(Input.Text, 8)} 键数={_keyTrace.Count} " +
						 $"待展开={(_pendingKeyExpand == null ? 0 : 1)}");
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

	/// <summary>
	/// 组字结束：**落盘尝试点 3/3**（另外两个：空格那一刻、每次 `OnInputChanged`）。
	///
	/// ★ 为什么这里可以再试一次、且**不算把"补判"装回来**：
	/// `TryCommitPendingKeyExpand` 是**幂等**的，它只问"起点到现在的跨度多大、前置条件过不过"，
	/// **不问"这次 End 算不算真提交"**。旧补判的病根是它先花 100 行判"这是不是提交"，
	/// 判错就全错（本次 bug 里它每次都判错，于是它一次都没落盘）；
	/// 这里没有任何判断，只是把同一个纯函数在"组字状态刚变"的那一刻再调一次。
	/// 三个调用点共用同一个函数、同一个待办、同一份前置条件 ⇒ 正文贴两遍在结构上不可能。
	///
	/// ★ 顺序：先落 `_imeComposing = false`，再试落盘。反了的话 `Commit` 第 2 步每次都会给出
	/// `Waiting(Composing)`，等于第三个尝试点根本不存在。
	/// </summary>
	private void OnCompositionEnd(object sender, TextCompositionEventArgs e)
	{
		_imeComposing = false;
		bool committed = TryCommitPendingKeyExpand();
		if (QbarTextDebugOn)
		{
			CoreLog.Info($"[Qbar提交] 组字结束 组字串长度={CompositionLength(e)} " +
						 $"送出长度={(e.TextComposition.Text?.Length ?? 0)} " +
						 $"文本长度={(Input.Text?.Length ?? 0)} 落盘={(committed ? 1 : 0)} " +
						 $"待展开={(_pendingKeyExpand == null ? 0 : 1)} 文本=[{Escaped(Input.Text)}]");
		}
		if (committed)
		{
			/* 落盘那一路已经排过查询了，这里不能再排一遍（Qbar 的查询要走磁盘）。 */
			_pendingQueryAfterComposition = false;
			return;
		}
		if (_pendingQueryAfterComposition)
		{
			_pendingQueryAfterComposition = false;
			ScheduleQuery();
			ScheduleSuggestions();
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
		QbarFilter? appliedFilter = _appliedFilter;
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
		if (!TryResolveDictionary(text, out QbarCommand? command, out string word))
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
			// DispatcherOperation 本身是可等待类型，所以丢着不管会报 CS4014；这里
			// 确实是「排队就好、不等」：调用方是线程池线程，等它只会把后台线程
			// 占住，而回调里的异常是在 UI 线程上抛的，由 App 的
			// DispatcherUnhandledException 记录（App.xaml.cs:520），不会丢。
			_ = ((DispatcherObject)this).Dispatcher.BeginInvoke((Delegate)(Action)(() =>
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
		QbarChip? chip = _chip;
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
			QbarSearchOutcome? outcome = null;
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
		QbarFilter? appliedFilter = _appliedFilter;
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
		QbarFilter? qbarFilter = QbarService.ResolveFilterTrigger(Input.Text, _host.Settings.Qbar);
		if (qbarFilter == null)
		{
			return false;
		}
		ApplyFilter(qbarFilter.Id);
		return true;
	}

	private void ApplyFilter(string id)
	{
		QbarFilter? qbarFilter = QbarFilterCatalog.Create(_host.Settings.Qbar.Filters).All.FirstOrDefault((QbarFilter f) => string.Equals(f.Id, id, StringComparison.Ordinal));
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
		QbarSearchOutcome? lastOutcome = _lastOutcome;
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
		QbarSearchOutcome? lastOutcome = _lastOutcome;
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
			_host.Notify(Loc.T("文件索引正在建立：") + QbarIndex.StatusText);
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
		QbarCommand? qbarCommand = QbarCommandStore.Effective(_host.Settings.Qbar.Commands).FirstOrDefault((QbarCommand c) => string.Equals(c.Id, id, StringComparison.Ordinal));
		if (qbarCommand == null)
		{
			_host.Notify(Loc.T("这条命令已经不存在，请到设置里重新配置"));
			return;
		}
		string? actionPath = SelectedPath();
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
		/* 原来是 `as QbarItem` + 一个 bool 旗子，然后在旗子为真时解引用（CS8600/CS8602 各一处）；
		 * 改成模式匹配 + 嵌套判断，行为不变：只有选中项是 Run/File 且 Payload 非空才取它。 */
		if (Results.SelectedItem is QbarItem qbarItem)
		{
			QbarKind kind = qbarItem.Result.Kind;
			if ((kind == QbarKind.Run || kind == QbarKind.File) && qbarItem.Result.Payload.Length > 0)
			{
				return qbarItem.Result.Payload;
			}
		}
		for (int i = 0; i < _items.Count; i++)
		{
			QbarResult result = _items[i].Result;
			QbarKind kind = result.Kind;
			if ((kind == QbarKind.Run || kind == QbarKind.File) && result.Payload.Length > 0)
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
				string? directoryName = Path.GetDirectoryName(actionPath);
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
			if (_menuActions.TryGetValue(qbarItem.Result.Arguments, out Action? value))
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
		/* 同 OnSuggestionClick：先模式匹配，别再硬转一个可能不成立的 DependencyObject。 */
		if (originalSource is DependencyObject hitElement
			&& results.ContainerFromElement(hitElement) is ListBoxItem { DataContext: QbarItem dataContext })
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
				SuggestionsService? suggestions = _host.Suggestions;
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
				/* 重建索引期间先问一句（和托盘 → 退出同一条判据，见 ExitGuard）。 */
				if (!InputPlus.UI.ExitGuard.ConfirmExitWhileIndexing()) return;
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
		string? text = TextPromptWindow.Ask(this, Loc.T("创建文件"), Loc.T("文件名"), "新建文件.txt");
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
		/* `as` 比三元式硬转更直白：转不了就是 null，下面的判空照旧。 */
		DependencyObject? val = originalSource as DependencyObject;
		if (val != null && FindAncestor<ListBoxItem>(val) != null)
		{
			ExecuteSelected();
		}
	}

	private static T? FindAncestor<T>(DependencyObject? d) where T : DependencyObject
	{
		while (d != null)
		{
			/* 同 FindAll：模式匹配代替 `(T)(object)(… ? d : null)` + 判 null（CS8600×2）。 */
			if (d is T found)
			{
				return found;
			}
			d = VisualTreeHelper.GetParent(d);
		}
		return default;
	}
}
