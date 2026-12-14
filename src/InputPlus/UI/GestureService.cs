using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using InputPlus.Core;
using InputPlus.Core.Actions;
using InputPlus.Core.Gestures;
using InputPlus.Core.Input;
using InputPlus.Core.Interop;
using InputPlus.Core.Memory;
using InputPlus.Core.Settings;
using InputPlus.Core.Windows;
using InputPlus.UI.Windows;

namespace InputPlus.UI;

/// <summary>
/// 鼠标手势服务：从钩子里拿"真实的"鼠标按键与滚轮，攒出一条轨迹，
/// 识别成动作后交给和键盘完全相同的动作管线执行。
///
/// 为什么这件事只能在我们自己的钩子里做：WGestures 那类工具靠低级钩子
/// 观察全局鼠标；而我们**就是**钩子的主人。手势起点是物理按键，
/// 不需要把合成事件再喂回系统（那正是以前"侧键→中键→手势"永远失灵的原因：
/// 合成鼠标事件带着 LLMHF_INJECTED，手势软件一律不理）。
///
/// 线程模型：钩子回调在钩子线程，绘制/执行在界面线程。
/// 共享状态用 <see cref="_gate"/> 保护，钩子回调里只做"记账 + BeginInvoke"。
/// </summary>
public sealed partial class GestureService : IDisposable
{
    private readonly AppHost _host;
    private readonly object _gate = new();

    /// <summary>
    /// 手势轨迹覆盖层：**每台显示器一个窗口**（TD-08）。见 <see cref="GestureOverlayHost"/>。
    ///
    /// 以前这里是单个 <c>GestureOverlayWindow</c>，一张窗口铺满整个虚拟屏幕、
    /// 全窗口只有一个缩放比 —— 混合 DPI（笔记本 150% + 外接 100%）下另一台屏的
    /// 轨迹粗细与落点必然错。改成 host 之后：点按它落在哪台屏分派给那个窗口，
    /// 跨屏那一笔在两台窗口里各画自己那半截（接缝处各补一个点）。
    /// </summary>
    private GestureOverlayHost? _overlayHost;
    private DispatcherTimer? _poll;

    /* ── 覆盖层的空闲关闭 ────────────────────────────────────────────
     *
     * 覆盖层是**全屏透明分层窗口**：4K@200% 下 WPF 要准备三块 3840×2160×4 的缓冲
     * （实测 3 × 31.64 MB），常驻预热一次就整场会话不再释放。
     *
     * 上游 WGestures 2（A/T.cs 的构造函数）在启动时就把轨迹窗建好并 Show 一次，
     * 本程序原先照抄了这个"常驻"策略。但上游是前台型程序，本程序是托盘常驻，
     * 用户可能一整天只划两三笔 —— 这笔常驻开销不划算。
     *
     * 现在的策略：**首次起手时建窗（懒建）+ 隐藏后 3 分钟没有新轨迹就关掉**。
     * 绘制路径、图层、几何全部沿用上游（A/U.cs 三层笔 + Chaikin 切角），
     * 只有"窗口活多久"这一件事和上游不同，且关掉之后再起手会按同一条路径重建。
     * 键位/手势识别逻辑完全不受影响。
     */
    private readonly IdleReclaimer _overlayIdle;
    private const string OverlayIdleKey = "gesture-overlay";
    private static readonly TimeSpan OverlayIdleTimeout = TimeSpan.FromMinutes(3);

    /// <summary>覆盖层看门狗（见 <see cref="OnOverlayGuard"/>）：100ms 兜一次底。</summary>
    private DispatcherTimer? _overlayGuard;
    private DispatcherTimer? _linger;
    /* 名称框淡出的第二段定时器：停留结束 → 开始淡出 → 淡完才清窗口。 */
    private DispatcherTimer? _fade;
    /* 名称框显示后 160ms 的"再顶一次"（见 ShowLabel）：复用同一个，别每次 new。 */
    private DispatcherTimer? _raise;
    /* 「立即执行后轨迹等抬起」的兜底看门狗（v1.7.123，见 ArmTrailWatchdog）。 */
    private DispatcherTimer? _trailWatch;

    /* ── 覆盖层的「这一笔」代号 ───────────────────────────────────
     * 每次起手 +1。上一笔排的延迟收起（停留 / 淡出）回来时号对不上就作废。
     * 少了这一层，连着划两下时上一笔的淡出定时器会在第二笔中途 Clear()+Hide()，
     * 表现是"手势滑了，屏幕上一个像素都没有"，但动作其实执行了。 */
    private int _hideEpoch;

    /* 两个延迟收起定时器各自记着"我是哪一代排的队"。 */
    private int _lingerEpoch;
    private int _fadeEpoch;

    /* 覆盖层这一屏"故意留在屏幕上给用户看"的截止时间（TickCount64，0 = 没有排期）。
     *
     * 看门狗（OnOverlayGuard）只看到"有可见内容 + 没在跟踪"，分不清
     *   「上一笔漏收的残留」和「热角/贴边/滚轮手势刚弹出来的名字、手势太频繁的提示、
     *     起始超时的红点」—— 后者本来就该按 HideOverlay 排的时间挂着。
     * 以前它每 100ms 一律清掉，于是那些名字/提示实际只闪了不到 0.1 秒。
     * 现在由这里记一个截止时间，到点之前看门狗不动手；起手/主动收起时清零。 */
    private long _overlayHoldUntil;

    /// <summary>看门狗的宽限：排期到点后再多等这么久，避免定时器与 100ms 节拍抢跑。</summary>
    private const int OverlayHoldGraceMs = 400;

    /* 手势进行中每隔一会儿把覆盖层重新顶到最前（有些程序会把自己置顶压上来）。 */
    private long _lastRaiseAt;
    private const int RaiseIntervalMs = 200;

    private readonly List<GestureMath.Pt> _points = new();
    private GestureMath.Pt _start;
    private GestureMath.Pt _last;
    private int _vk;
    private bool _active;
    private string _appPath = "";
    /// <summary>
    /// 按下那一刻指针是不是压在「特殊目标」上（桌面 / 任务栏）。
    ///
    /// 和 <see cref="_appPath"/> 一样是**按下一拍定死**的：识别在后台线程跑、
    /// 结算在抬起那一拍，两次都重新问一次"指针在哪"会和状态机赛跑
    /// （用户按下之后手一抬，指针已经挪走了）。
    ///
    /// WGestures 2 的目标树里这两项是独立一层（`a.s`，Level 10000）：
    /// 指针在桌面上时，`explorer.exe` 的应用程序手势和「桌面」的手势**同时在候选里**，
    /// 谁赢由 Level 决定 —— 所以这里不能像 <see cref="ResolveTarget"/> 那样
    /// "看到壳窗口就退回前台程序"，那会把桌面那一层整个抹掉。
    /// </summary>
    private bool _specialDesktop;
    private bool _specialTaskbar;
    private MouseGesture? _cornerCandidate;
    /// <summary>
    /// 这一笔是否已经因为「离开角落」结算过了（v1.7.120）。
    ///
    /// 结算之后这一笔就结束了（`_active = false`），松手既不该再判一次、
    /// 也不该补发一次点击 —— 用户已经拿到动作了。每次按下清一次。
    /// </summary>
    private bool _cornerFired;

    /* ── 刚离开的角（上游 A/K.cs:178 的 A_f13 = (leaveTime, ec)）───────────────
     *
     * 上游在**离开**边/角时把它记下来（`A/K.cs:494`），按下鼠标时再读（`:318`）：
     * 离这次离开不到 100ms 就直接拿那个角当起点开笔，不看此刻指针在哪。
     * 没有这一条，用户"从角上滑出去再按回来"就会另起一笔 —— 角落手势不响。
     *
     * 掩码与 `Wg2EdgeTrack.Current` 同一套（上1/右2/下4/左8，角 = 两位）。
     * 0 = 还没离开过任何角。 */
    private long _cornerLeftAt;
    private int _cornerLeftMask;

    /// <summary>
    /// 这一笔的起手边/角（掩码）由「借用刚落脚的角」决定，而不是第一个点的位置。
    /// 0 = 没有借用，照旧用 <see cref="StartZoneMask"/> 按按下点算。
    /// </summary>
    private int _startZoneOverride;

    /* ── 沿边再走一步（上游 A/K.cs:180 的 a_f + B/E.cs:115-134）──────────────
     *
     * 上游在**纯边**上每走 20px 就算"一步"：
     *   · 与上一步相隔 ≤250ms → 还是同一段，只往笔画里补点（`A/K.cs:531`）；
     *   · 相隔 >250ms 且路径已经不止"一个角步" → 把识别路径**退回只剩那个角**
     *     （`A/K.cs:521-525` → `A/l.cs:200-218` 先 `a(false)` 清空再加角步）。
     * 也就是说：贴着边**慢慢蹭**（20px 走超过 250ms）不算画笔画，角落手势仍然挂着。
     *
     * `_edgeSlideRef` 是进入这条边时的参考点（`B/E.cs` 的 `A_f3`），
     * 只存"沿边那一个方向"的坐标：上下边看 x，左右边看 y。 */
    private double _edgeSlideRef = double.NaN;
    private long _edgeStepAt;

    /// <summary>「借用刚落脚的角」的有效期（<c>A/K.cs:318</c> 的 100ms，一个字没改）。</summary>
    internal const int BorrowCornerMs = 100;

    /// <summary>沿边"再走一步"的位移（<c>B/E.cs:116</c> 的 <c>num2 = 20</c>）。</summary>
    internal const double EdgeStepPx = 20.0;

    /// <summary>两步之间隔多久就不算同一步（<c>A/K.cs:518</c> 的 250ms）。</summary>
    internal const int EdgeStepWindowMs = 250;
    private GesturePattern.Tracker? _tracker;
    private long _activeSince;
    private long _lastMoveAt;
    private bool _activeInjected;

    /* 起笔那一刻前台是不是开始菜单 / 搜索（见 ShellOverlay）。
     *
     * 为什么要有：Win11 的开始菜单是 XAML 岛窗口，跑在 Z 序带 6；我们的轨迹窗是普通
     * topmost WPF 窗口（带 0/1），于是"其实收到了指针、也在画"，但整条轨迹被开始菜单
     * 盖得一点看不见 —— 用户报的"在开始菜单里划不出手势"就是这个。
     * 指针一动就先收起浮层（_shellOverlayDismissed 保证只收一次），再重算作用目标，
     * 否则动作会发给 SearchHost.exe，而不是下面那个真正想操作的窗口。
     * 纯点击/按住不动不收：右键菜单还得在开始菜单里补发。 */
    private volatile bool _shellOverlayUp;
    private volatile bool _shellOverlayDismissed;
    private long _shellOverlayAt;

    /* 画的过程中实时显示“现在最像哪条手势”的名称，避免用户等到松手才知道。 */
    private string _previewTitle = "";

    /* 上一次跑判定时记到第几个点。形状比的是整笔轨迹，v5.13 起再没有“方向串变没变”
     * 这种便宜的判据了，于是按点数节流：每多记 3 个点（约 6px）才进一次引擎，
     * 跟手又不至于让 8ms 的轮询每一下都跑一遍 DP。
     *
     * 2026-12-03 起再加一道时间闸（见 _lastPreviewAt）：采点改由钩子驱动之后
     * 点密度跟着鼠标回报率走，光按点数节流会变成每拍都判。 */
    private int _previewCount;

    /// <summary>边画边判的最近一次时刻（TickCount64），配合 <see cref="PreviewIntervalMs"/> 限频。</summary>
    private long _lastPreviewAt;
    private const int PreviewIntervalMs = 20;

    /// <summary>这一笔是否已经越过"起手门限"（G6）。越线那一刻才判一次"是不是拖拽"。</summary>
    private bool _startGateCrossed;

    /* ── 多步手势（v1.5.0） ────────────────────────────────────────
     * 按住触发键不放，一步接一步地做：画一笔 → 停一下 → 再画一笔 →
     * 按一组键 → 滚一下 → 甩到屏幕角。停 300ms 就算上一笔收尾。
     * 记下来的序列在松手时与 MouseGesture.Steps 逐项比对（见 PickSteps）。 */
    private readonly List<GestureStep> _stepsDrawn = new();
    private int _segStart;
    private bool _multiExpected;
    private const int StepPauseMs = 300;

    /* 边缘双击转角落（WGestures 的 A/K.cs:505）：贴边连点两下也当一次角落手势，
     * 不必把指针精确压进角里。这里记上一次"补发过的单击"的时间与位置。 */
    private long _lastTapAt;
    private GestureMath.Pt _lastTapPt;

    /* 防止“按住鼠标乱划”：滑动窗口里最多允许 20 次新手势，
     * 超过后短暂停用手势并提示，避免误触/脚本刷动作。 */
    private readonly Queue<long> _gestureBurst = new();
    private long _gestureBurstBlockedUntil;
    private const int GestureBurstLimit = 20;
    private const int GestureSegmentLimit = 20;
    private const long GestureBurstWindowMs = 10_000;
    private const long GestureBurstCooldownMs = 3_000;

    /* 立即执行后，物理鼠标键还按着：它的抬起必须由我们吞掉，
     * 否则系统会收到一个"没有按下"的抬起。
     * 0 = 没有待收尾的立即执行；否则是那个鼠标键的 vk。 */
    private int _swallowUpVk;

    /* 「立即执行」之后轨迹要留在屏幕上，等抬起那一拍才清（上游 A/T.cs:492-496）。
     *
     * 上游清轨迹的地方**只有一个**：鼠标抬起回调 `A_f7` 里的 `A_f3.D()`。
     * 识别到意图时（`A/T.cs:497-527`）结算的只有**名称框** —— 它按 100ms/1ms
     * 那一档淡出，轨迹一动不动，用户按着键就一直看得见那条线。
     * 我们以前在结算那一拍连轨迹一起清（`keepTrail:false`），用户看到的是
     * "认出来的瞬间线就没了"，比上游早一整段。
     *
     * 1 = 有一笔"立即执行"的轨迹正等抬起；0 = 没有。
     * 抬起丢了（钩子重装/安全桌面）时的兜底见 <see cref="TrailUntilUpWatchdogMs"/>。 */
    private int _trailUntilUp;

    /// <summary>「等抬起清轨迹」的兜底时限：抬起丢了也不能让线永远挂在屏幕上。</summary>
    internal const int TrailUntilUpWatchdogMs = 8000;

    /* ── 「跟踪中，这一笔不许自己消失」───────────────────────────────────
     *
     * 现场（v1.7.101 用户反馈）：画着画着，手还按着，线自己没了。
     * 规则：**正在跟踪的这一笔**只要还有新轨迹点就一直留着；只有停手满 8 秒
     * （几乎肯定是抬起丢了）才收掉，而且要先变灰 + 提示再收。
     *
     * ⚠ v1.7.112：原来还有半条「立即执行之后按住也不许收」，整套
     * `_immediateHoldVk` / `CompleteImmediateHold` / `ExpireImmediateHold` 机制
     * 已经删掉 —— 上游 A/T.cs:497-527 在识别到的那一刻就结算画面，不等松手，
     * 用户 2026-12-08 明确要求一致。这个 8 秒现在只对**还在跟踪**的笔画生效。
     */
    internal const int GestureHoldLimitMs = 8000;

    /// <summary>
    /// 这一笔是不是"早就该结束了"——**从最后一个轨迹点**算，不是从按下算（v1.7.14 修）。
    ///
    /// 用户的原话："画出来之后只要没松手，它就不该自己消失，除非 8 秒都没画出（没有新轨迹）。"
    /// 以前这里（以及 OnPoll）都从**按下**开始计时：画 2 秒 + 按住想 6 秒，第 8 秒准时收掉 ——
    /// 用户看到的就是"手还按着，线自己没了"。改成"最后动过之后 8 秒"：
    ///   · 一直在画 → 每个点都刷新计时，画多久都不会被收；
    ///   · 停手不动 8 秒 → 认为抬手丢了（或用户真的走开了），收掉并补发点击。
    /// 纯函数：自检直接喂时间戳。
    /// </summary>
    internal static bool StrokeExpired(long now, long lastActivityAt) => now - lastActivityAt > GestureHoldLimitMs;

    /// <summary>
    /// 「判拖拽」的门限：越过起手门限时，按下已经过了这么久才算"其实想拖拽"。
    /// 0 = 关闭。纯函数，自检直接喂值。
    ///
    /// 侧键 X1/X2 有 **500ms 下限**（WG2 `B/d.cs:237-244`：`Math.Max(500, num)`）。
    /// 侧键在浏览器/资源管理器里本来就是"前进/后退"，判错一次就是跳一页，
    /// 上游给它们单独抬高了门槛，这里照抄。
    /// </summary>
    internal static int DragLimitFor(int vk, int configured)
        => configured <= 0 ? 0 : (vk is 0x05 or 0x06 ? Math.Max(500, configured) : configured);

    /// <summary>
    /// 这一笔是不是"按太久才动"——是的话判为拖拽：取消手势 + **当场**补发点击
    /// （v1.7.117 对齐 WG2，见 OnPoll 里的调用点）。纯函数，自检直接喂值。
    /// </summary>
    internal static bool IsDragTimeout(int vk, int configured, long pressElapsedMs)
    {
        int limit = DragLimitFor(vk, configured);
        return limit > 0 && pressElapsedMs > limit;
    }

    /// <summary>
    /// 这一下按下是不是证明"上一次的抬起丢了" —— 是的话必须把抬起配对标记
    /// （<c>_swallowUpVk</c>）当场作废。纯函数，自检直接喂值。
    ///
    /// 标记的语义只有一句：**这一次按下的抬起还没还回去**。所以它的寿命上限
    /// 就是"一次按压"。以前它没有到期条件，只在被抬起消费时清零 —— 一旦那次
    /// 抬起丢了（钩子重装 / 锁屏 / 回调抢不到状态锁而放行），标记会一直挂着，
    /// 去吞后面某一次**按下已放行**的普通点击的抬起：
    ///   系统只看到按下、看不到抬起 → 前台程序卡在"键还按着" →
    ///   右键菜单不弹、拖拽粘住、点什么都没反应。
    /// 用户的描述是"鼠标失灵一段时间"，本质是按键状态没配对，不是卡。
    ///
    /// 判据只用"同一颗键又按下了"：鼠标键没有自动重复，组合手势按的是另一颗键
    /// （那时这颗主键的抬起还该吞，不能作废 —— 见下面的 <c>pendingVk != downVk</c> 分支）。
    /// </summary>
    internal static bool DropStaleUpSwallow(int pendingVk, int downVk)
        => pendingVk != 0 && pendingVk == downVk;


    /* ── 「按下被吞、却什么都没补发」的那几条路（v1.4.4 修） ──────────────
     *
     * 起始超时（按住不动 ≥ StartTimeoutMs）、分段过多、看门狗判定抬起丢了 ——
     * 这三条以前都是「吞掉按下 + 吞掉抬起 + 什么都不补发」。用户看到的就是：
     * **按住右键稍微久一点（默认 500ms）就再也弹不出右键菜单**，
     * 按得越快越正常，看起来像"右键时灵时不灵"。
     *
     * WGestures 2 在同一批路径上照样补发一次点击（B/d.cs 的回放分支不看超时标志），
     * 所以它的右键从来不会因为"按得慢"而失效。
     *
     * 0 = 没有待补发；否则是那个鼠标键的 vk。抬起事件到达时吞掉它并补发一次点击。 */
    private int _replayClickOnUpVk;

    /* ── 边缘手势（屏幕四角悬停 + 贴边滚轮）的边/角判定 ───────────────────
     *
     * 这一整块现在是 **WGestures 2 <c>src/A/O.cs</c> 的逐行移植**（见
     * <see cref="Wg2EdgeTrack"/>）。以前那套"进角 8px 触发、离开 24px 的方块"
     * 是自己调出来的数字，来回改了四版（离角 60 → 220 → 24 → 方块）现场还是连响/不响，
     * 所以整段按 WG2 的模型重写：进 6px、离开边 16px、离开角 20px、
     * 角/边的分界是 100px 的方块。
     *
     * 谁来喂它：
     *   · 鼠标钩子的每一次移动（<see cref="KeyboardHook.MouseMoveEvent"/>）—— WG2 也是按事件判的，
     *     这解决了轮询漏掉 6px 窗口的老毛病（"有时候得滑两下才触发"）；
     *   · 60ms 的兜底采样（指针停着不动、钩子被挤掉、或者刚挂上钩子时）；
     *   · 滚轮到来之前再采一次，贴边滚轮用的是"此刻"的边角状态。
     *
     * 触发时机只有"**状态变了**"这一条：停在角上不动、或者沿边滑动都不会重复触发，
     * 要再触发一次必须真的离开那个区再回来 —— 这是 WG2 的原样行为。 */
    private readonly Wg2EdgeTrack _edgeTrack = new();
    private DispatcherTimer? _hotWatch;

    /// <summary>下一次采样只记录状态、不触发（启动 / 挂起恢复时置上）：
    /// 否则指针本来就停在角上，启动那一下会凭空执行一次动作。</summary>
    private bool _edgePrimed;

    /// <summary>
    /// 同一个角两次触发之间的最小间隔（毫秒）。
    ///
    /// ★ 2026-12-08：WG2 的迟滞是"离角 20px 才算离开"，而我们的触发是**悬停**（WG2 要求按着键）。
    /// 指针在角上"甩出去一点又回来"时，50ms 内就能凑出一次"离开 + 重新进入"，
    /// 于是同一个动作连做两遍。现场（明文轨迹）：
    ///   · 22:28:04.527 与 .567 角 3「开始菜单」连响两次（40ms）—— 菜单开了又立刻被关掉；
    ///   · 08:40:37.886 与 .937 角 1「上一个应用」连响两次（51ms）—— 切了**两个**应用。
    /// 400ms 之内同一个角只认一次；真要再来一次，正常人手也做不到这么快。
    /// </summary>
    private const int CornerFireMinGapMs = 400;

    /// <summary>
    /// 「离开角/边即结算」的位移上限（像素，v1.7.120）：指针离开那个角的那一拍，
    /// **离最近的边不超过这么远**才把角落手势执行掉。
    ///
    /// 上游 <c>A/K.cs:491-512</c> 的判据就是这个位移：`dist &lt; 阈值` 才
    /// `fire_async(true)`，否则只复位、什么都不做。`dist` 来自 `B/E.cs:74-92`，
    /// 是"离开那一刻指针到最近一条边的距离"，和我们 <see cref="Wg2EdgeTrack.LastDistance"/> 同源。
    ///
    /// 为什么必须留这个阈值（抄漏了就出事）：从角上**划出去**一大段的那一笔属于
    /// **笔画手势**（`↘`/`↓` 这类从角落起手的形状），不是角落手势。只看"离开就执行"
    /// 会把它们全吃掉 —— 而 v1.7.116 刚修好「角落 + 笔画」，两边正好打架。
    ///
    /// 取 60 的依据：
    ///   · 沿边滑（贴着上边往右走）时 `dist` 里有一条恒为 0，永远 ≤ 60 → 照常结算，这是对的；
    ///   · 一次 125Hz 的鼠标事件里，人手快速斜着甩出去通常已经越过 60px —— 交给笔画手势；
    ///   · 慢速离开（20~60px，恰好是 <see cref="Wg2EdgeTrack.LeaveCornerPx"/> = 20 触发状态变化
    ///     之后的一两帧）仍然算角落手势，和 WG2 的手感一致。
    /// 这个值必须大于 <see cref="Wg2EdgeTrack.LeaveCornerPx"/>（20），否则连"正常松手"都结算不了。
    /// </summary>
    internal const double CornerLeaveFirePx = 60.0;

    private long _lastCornerFireAt;
    private int _lastCornerFired;

    /// <summary>
    /// 这一次"进入同一个角"要不要被去抖掉。纯函数，自检直接喂时间戳。
    /// </summary>
    /// <param name="nowMs">现在（<c>Environment.TickCount64</c>）。</param>
    /// <param name="corner">这次要触发的角（1~4）。</param>
    /// <param name="lastCorner">上一次触发的角（0 = 还没触发过）。</param>
    /// <param name="lastAtMs">上一次触发的时刻（0 = 还没触发过）。</param>
    internal static bool CornerFireSuppressed(long nowMs, int corner, int lastCorner, long lastAtMs)
        => lastCorner != 0 && corner == lastCorner
           && lastAtMs != 0 && nowMs - lastAtMs < CornerFireMinGapMs;

    /// <summary>钩子线程记下的最新指针位置（后台线程写、界面线程读）。</summary>
    private int _edgeSampleX, _edgeSampleY;

    /// <summary>已经有一个"界面线程采样"排着队了（0/1，Interlocked）。</summary>
    private int _edgeSamplePending;

    /* 鼠标手势总开关的全局热键。用 RegisterHotKey 而不是键盘钩子：
     * 钩子已经被Input Plus主引擎占用，手势服务自己再装一颗会重复收键；
     * RegisterHotKey 不抢输入、也不需要管理员权限。 */
    private HwndSource? _hotkeySource;
    private const int ToggleHotkeyId = 0x4B47;
    private const int WM_HOTKEY = 0x0312;
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_WIN = 0x0008;
    private const uint MOD_NOREPEAT = 0x4000;

    private Action<MouseGesture>? _recordDone;
    /// <summary>录制这一笔时按下的组合键（0 = 没按）。见 TryRecordChord。</summary>
    private int _recordChordVk;

    /* ── 「画完再补一下第二颗键」的等待窗（v1.7.22）─────────────────────────
     *
     * 现场：用户已有「关闭」= 右键 ↓←，又想建「强制关闭」= 右键 ↓← **末尾再点一下左键**。
     * 两条笔画一模一样，唯一的区别是松手之后那一下左键 —— 而以前的引擎在
     * **右键抬起那一瞬间**就把「关闭」执行掉了，强制关闭永远轮不到；录制端也
     * 已经收笔，第二颗键再按只会被当成新手势（用户看到的就是"两条手势被算成同一条"）。
     *
     * 现在：松手结算时先看候选里有没有"同形状、带组合键"的另一条（<see cref="HasChordTwin"/>）。
     * 有，就先挂 ChordGraceMs 再执行普通那条；这段时间里第二颗键按下去，就执行组合那条、
     * 并把这一下点击吞掉（<see cref="TryPendingChord"/>）。没有同形状的组合手势时
     * 完全不受影响 —— 一秒都不多等。
     *
     * 为什么值得等：WG2 的引擎里根本没有"组合键"这个概念（A/T.cs 的收尾只有一笔），
     * 所以这条只能落在我们的接入层；而"松手才判"这个时机照抄 WG2，
     * 区别只是把"判完立刻执行"换成"判完先等一下子键"。 */
    internal const int ChordGraceMs = 300;

    private readonly object _chordGate = new();
    private MouseGesture? _pendingChordPlain;
    private List<GestureMath.Pt> _pendingChordPoints = new();
    private int _pendingChordVk;
    private string _pendingChordApp = "";
    private double _pendingChordX, _pendingChordY, _pendingChordScore;
    private long _pendingChordUntil;
    private DispatcherTimer? _chordWait;

    /* 手势专用鼠标钩子。
     *
     * 不能用 Engine.Hook：宿主模式（--hookhost）下真正的钩子在最小进程里，
     * 主进程这颗是没装过的空壳 —— 订阅它等于一条手势也收不到。
     * 这里自己装一颗**只装鼠标**的钩子，和宿主/引擎互不影响。 */
    private KeyboardHook? _gestureHook;

    /// <summary>这颗钩子是不是我们自己装的（G5：复用引擎钩子时为 false，不能 Dispose/Restart）。</summary>
    private bool _ownsHook = true;

    /* 手势动作执行后的抑制窗：动作里可能再发鼠标键（“点击中键”之类），
     * 那些注入不能被当成新手势的开头。 */
    private long _gestureSuppressUntil;

    /* 设置页弹「录一条新手势」时临时挂起：
     * 那个窗口要自己收鼠标按下/抬起，全局手势如果还在这儿拦一道，
     * 画出来的笔会被吞掉，窗口里什么都收不到。 */
    /// <summary>
    /// 设置页弹「录一条新手势」时临时挂起。
    ///
    /// 挂起时必须把正在画的那一笔收掉：录制窗口会自己截鼠标，抬起事件
    /// 不会再回到手势钩子；如果这里还留着 <c>_active=true</c>，下一次右键
    /// 会被当成"上一笔的抬起"吞掉 —— 用户看到的就是右键偶尔失灵。
    /// </summary>
    private volatile bool _suspended;
    public bool Suspended
    {
        get => _suspended;
        set
        {
            if (_suspended == value) return;
            _suspended = value;
            if (value)
            {
                /* 挂起时如果正画着一笔，抬起不会再回到钩子（录制窗自己截鼠标）——
                 * 这一下的按下已经吞了，必须补发，否则"打开录制窗那一下右键"就丢了。 */
                int tracking = 0;
                lock (_gate) if (_active) tracking = _vk;
                if (tracking != 0) AbortTrackingAndReplay(tracking);
                else ResetActive();
                RearmEdgeTrack();   // 关掉录制窗后先回到"什么都没进"的状态，避免立刻触发
            }
            else
            {
                RearmEdgeTrack();
            }

            /* 暂停期间连"开关鼠标手势"这颗热键也要停：全局暂停就该一根钩子都不留，
             * 否则按一下快捷键又把手势打开了，看起来像暂停没生效。 */
            ApplyHotkey();
        }
    }

    /* 手势开始时鼠标下的那个顶层窗口。
     *
     * 手势是"在某个窗口上画"的，但画的时候左键/右键被我们吞掉了，
     * 那个窗口根本没被激活。WGestures 的做法是把动作发给画手势时
     * 鼠标下的窗口；这里记下句柄，执行前先把它切到前台，
     * 这样「↓→ 关闭」的 Ctrl+W 才会落在用户以为的那个窗口上。 */
    private IntPtr _targetWindow;

    /* 补发单击之后的一小段静默期：这段里同一个键再来（包括被别的鼠标
     * 工具复制出来的无标记副本）都直接放行，不再开新手势。 */
    private readonly Dictionary<int, long> _replayUntil = new();

    /* ── 补发到底有没有生效（v1.4.4） ────────────────────────────────
     *
     * 补发用的是 SendInput。SendInput 返回成功**不等于**事件真的进了系统：
     * 安全软件 / 输入过滤驱动 / UIPI（前台窗口权限更高）都会让它静默消失，
     * 而 SendInput 照样返回条数。这时我们"吞掉按下 + 补发"就等于把点击吃了，
     * 表现正是"右键在任何地方都没反应"，而手势本身看起来还是好的。
     *
     * 唯一可靠的自证：我们自己的钩子也能看到注入事件。补发之后等一下，
     * 钩子一次都没看到 → 这台机器上补发不可信 → 直接 fail-open（不再接管鼠标）。 */
    private long _lastInjectedMouseSeenAt;
    private int _replayUnobserved;

    /// <summary>上一次"补发没回到钩子"的时刻（0 = 没记过）。用来判断两次失败算不算"连续"。</summary>
    private long _lastReplayMissAt;

    /// <summary>
    /// 这一段"补发连击"是不是已经过期 —— 过期就从这一次重新数。
    ///
    /// ★ 2026-12-08（v1.7.104）：<c>_replayUnobserved</c> 以前只有"补发成功"才清零，
    /// 于是"**连续** 3 次没回到钩子"实际上可以是"昨天 2 次 + 今天 1 次"：
    /// 两次孤立的事件被凑成一段故障，照样记一档打击（15 秒不接管鼠标按键）。
    /// 现在两次失败间隔超过 <see cref="InputSender.FaultEpisodeMs"/> 就不算同一段。
    /// </summary>
    internal static bool ReplayMissRunExpired(long nowMs, long lastMissAtMs)
        => lastMissAtMs == 0 || nowMs - lastMissAtMs >= InputSender.FaultEpisodeMs;

    /* ── 开机宽限（v1.5.1）──────────────────────────────────────────
     *
     * 开机后的头 20 秒里，前台/桌面还在抖动（UAC 安全桌面、启动静默期、
     * 各种开机自启程序抢前台），补发没回来不代表"这台机器注不了入"。
     * 以前这几秒的失败照样算连击，三次就把手势全局 fail-open 了 ——
     * 用户重启电脑后"手势全没了"，查到最后就是这里（2026-11-23 现场）。
     */
    private const int BootGraceMs = 20_000;
    private readonly long _hookStartedAt = Environment.TickCount64;

    /* 组合手势触发后，那颗"第二键"的抬起还要吞掉一次，
     * 否则系统会看到一次"无按下"的抬起。 */
    private int _chordSwallow;

    public GestureService(AppHost host)
    {
        _host = host;

        /* 两个"延迟收起"定时器必须建在**界面线程**上。
         *
         * 以前它们是懒建的（`_linger ??= new DispatcherTimer(...)`），而
         * HideOverlay / ShowLabel 有好几条路是从**钩子线程**进来的（滚轮/热角/
         * 贴边手势 → ShowLabelOnly → ShowLabel）。DispatcherTimer 绑的是
         * `Dispatcher.CurrentDispatcher`，在钩子线程上懒建就会绑到那个线程的
         * Dispatcher 上 —— 那里只有一个 Win32 GetMessage 循环，没人跑
         * Dispatcher 队列，定时器永远不响：名字/提示只能等看门狗兜底。
         * 现在在构造函数（界面线程）里一次建好，之后谁调都落在界面线程。 */
        var dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        _linger = new DispatcherTimer(DispatcherPriority.Background, dispatcher);
        _fade = new DispatcherTimer(DispatcherPriority.Background, dispatcher);

        /* 空闲关闭也必须在界面线程上建：关闭的是 WPF 窗口，
         * 从钩子线程的 Dispatcher 上触发会永远不响（同上面两个定时器的理由）。 */
        _overlayIdle = new IdleReclaimer(dispatcher);

        /* 附加菜单的键盘唤出：设置一变就重注册（用户改完组合键立刻生效），
         * 启动时先按当前设置注册一次。 */
        _host.SettingsChanged += ApplyMiddleHotkey;
        ApplyMiddleHotkey();

        /* 解锁 / 唤醒之后边角状态要重新"上膛"。
         *
         * ★ 2026-12-08：锁屏期间输入桌面不是我们的，指针读数不可信（`GetCursorPos` 会失败）；
         * 那一会儿留下的边角状态一律作废。`InputSafety` 在解锁时会同时解除注入熔断 ——
         * 两件事必须一起做，否则"解锁后功能还在哑"就只修了一半。 */
        InputPlus.Core.Input.InputSafety.SessionBecameActive += _ =>
        {
            try
            {
                if (dispatcher.CheckAccess()) RearmEdgeTrack();
                else dispatcher.BeginInvoke(new Action(RearmEdgeTrack), DispatcherPriority.Background);
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "会话恢复后重新武装边角判定"); }
        };
    }

    /// <summary>是否正在等用户画一笔（设置页的「录制」按钮）。</summary>
    public bool IsRecording { get; private set; }

    /// <summary>
    /// 手势被识别（命中）时触发，参数是命中的那一条。
    ///
    /// 只在真正命中时触发 —— 没成笔（那是一次点击）和画了但没认出来都不触发。
    /// 引导页用它给「试一试」打勾。**订阅方必须自己切回界面线程**：
    /// 这个事件是从钩子/轮询线程上来的。
    /// </summary>
    public event Action<MouseGesture>? GestureRecognized;

    /// <summary>
    /// 「练习模式」：照常识别、照常画轨迹和名称框，但**一个动作都不发**。
    ///
    /// 引导页开着它。理由是内置手势里右键 ↓← 同时绑着「退出」(alt+f4) 和
    /// 「强制退出」(killApp) —— 引导页让用户"按住右键画 ↓← 试试"，如果照常执行，
    /// 用户这一笔就把引导页自己关掉（或者把进程带走），等于当场演示了那个缺陷。
    /// 所以练习模式下只报「认出来了」。
    ///
    /// 钩子线程读、界面线程写，所以走 volatile 字段。
    /// </summary>
    private volatile bool _practiceMode;

    /// <summary>练习模式开关，见 <see cref="_practiceMode"/>。</summary>
    public bool PracticeMode
    {
        get => _practiceMode;
        set => _practiceMode = value;
    }

    /// <summary>把「认出来了」报给订阅方；订阅方抛异常不许影响手势主流程。</summary>
    private void RaiseGestureRecognized(MouseGesture g)
    {
        Action<MouseGesture>? handler = GestureRecognized;
        if (handler == null) return;
        try { handler(g); }
        catch (Exception ex) { CoreLog.Swallow(ex, "手势识别回调"); }
    }

    /// <summary>
    /// 练习模式那道闸：这一笔要不要真的发动作。
    ///
    /// 抽成静态纯函数是为了自检能直接断言它 —— <see cref="GestureService"/> 的
    /// 构造函数会装钩子，自检里不能真建一个；而 <see cref="Execute"/> 本身又会
    /// 真发 alt+f4。所以闸门单独放出来，<see cref="Execute"/> 和自检调的是**同一个**
    /// 函数，不是两份各写一遍的副本。
    /// </summary>
    internal static bool ShouldFireAction(bool practiceMode) => !practiceMode;

    /// <summary>正在绘制中（自检和界面用它判断状态，不参与逻辑）。</summary>
    public bool IsTracking
    {
        get { lock (_gate) return _active; }
    }

    /// <summary>
    /// 手势用的鼠标钩子：平滑滚动也挂在同一条上。
    /// WH_MOUSE_LL 是全局单点资源，装两条只会互相拖慢（每条都在同一条系统
    /// 钩子链上），所以后来的功能一律复用这一条。
    /// </summary>
    internal KeyboardHook? Hook => _gestureHook;

    /// <summary>
    /// G5（2026-12-03）：引擎的鼠标钩子装好之后，把自建的那条换掉。
    ///
    /// 为什么不在 <see cref="Attach"/> 里直接判定：启动顺序是
    /// `Gestures.Attach()`（AppHost.cs:165）**先于** `Engine.Start(installHook:)`（:497），
    /// 那一刻引擎钩子还没装，`MouseHookInstalled` 一定是 false。
    /// 所以由外部在钩子起来之后调一次（AppHost 的启动善后定时器里，幂等）。
    ///
    /// hook-host 模式下引擎钩子在**另一个进程**，本进程这条永远装不上 →
    /// 这里会直接返回，保留自建的那条（那正是它存在的理由）。
    /// </summary>
    public bool TryShareEngineMouseHook()
    {
        /* ★ 2026-12-03 关掉（回归）：这条"复用"会 Dispose 掉自建钩子，而 iphook 是
         * 进程级单例 —— 现场表现为 Qbar 打开约 0.5 秒后键盘钩子彻底收不到按键
         * （`[钩子看护] installed=True eventCount=0`，用户打的字全丢）。
         * 参照计数/所有权已经加上了，但这条路径一旦出错代价太大（整个键盘失灵），
         * 宁可多留一条 WH_MOUSE_LL，也不拿输入链冒险。要重开必须先在真机上
         * 证明"复用之后 eventCount 仍在增长"。 */
        return false;
#if false
        if (!_ownsHook || _gestureHook == null) return false;
        try
        {
            var shared = _host.Engine?.Hook;
            if (shared is not { MouseHookInstalled: true } || ReferenceEquals(shared, _gestureHook))
                return false;

            KeyboardHook old = _gestureHook;
            old.GestureButtonEvent -= OnButton;
            old.GestureWheelEvent -= OnWheel;
            old.KeySeen -= OnKeySeen;
            old.MouseMoveEvent -= OnMouseMoveSample;
            old.Dispose();

            _gestureHook = shared;
            _ownsHook = false;
            shared.GestureButtonEvent += OnButton;
            shared.GestureWheelEvent += OnWheel;
            shared.KeySeen += OnKeySeen;
            shared.MouseMoveEvent += OnMouseMoveSample;

            CoreLog.Info("[手势] 已复用引擎的鼠标钩子（少一条 WH_MOUSE_LL，键盘旁观也接上了）");
            return true;
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "切换到共享鼠标钩子");
            return false;
        }
#endif
    }

    /// <summary>
    /// 钩子自愈：鼠标钩子没装成功（被别的钩子挤掉、桌面临时不可用）时重装。
    /// 平滑滚动复用这条钩子，钩子没了它也就静默失效 —— 表现正是"开了没效果"。
    /// </summary>
    public void EnsureMouseHook()
    {
        try
        {
            /* G5：只有自己装的钩子才允许 Restart —— 复用引擎那颗时它有自己的看门狗，
             * 从这里再 Restart 一次会把引擎的键盘钩子一起拆掉重装。 */
            if (_ownsHook && _gestureHook is { MouseHookInstalled: false }) _gestureHook.Restart();
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "重装手势鼠标钩子"); }
    }

    public void Attach()
    {
        try
        {
            /* ★ G5（2026-12-03）：**本机模式下复用引擎那颗鼠标钩子**。
             *
             * `WH_MOUSE_LL` 是全局单点资源：以前手势服务自己又装了一颗，于是每次
             * 鼠标移动要走两遍托管回调、每次点击要被两条链各判一次 ——
             * 而两条链的优先级顺序（手势在前、改键在后）恰好等于单条链里的既有顺序，
             * 合起来不改变任何判定结果，只是少一次往返。
             *
             * 什么时候必须自建：hook-host 模式下真正的钩子在**另一个进程**里，
             * 本进程这颗是没装过的空壳（`MouseHookInstalled == false`）——
             * 订阅它等于一条手势也收不到。所以先问一句"引擎的钩子在本进程装上了吗"。
             *
             * 顺带把多步手势的按键步修好了：自建的那颗是 `mouseOnly`，
             * 连键盘句柄都没有，`KeySeen` 永远不触发（详见 KeyboardHook 原生泵那段）。
             * 复用引擎钩子之后键盘事件也一并接上。 */
            _ownsHook = false;
            try
            {
                var shared = _host.Engine?.Hook;
                if (shared is { MouseHookInstalled: true })
                {
                    _gestureHook = shared;
                }
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "复用引擎鼠标钩子"); }

            if (_gestureHook == null)
            {
                _gestureHook = new KeyboardHook();
                _ownsHook = true;
                _gestureHook.Start(mouseOnly: true);
            }

            _gestureHook.GestureButtonEvent += OnButton;
            _gestureHook.GestureWheelEvent += OnWheel;
            _gestureHook.KeySeen += OnKeySeen;
            /* 边/角判定要跟着**每一次**指针移动走（WG2 就是这么判的）。
             * 只挂 60ms 轮询的话，手快一点就整个跳过 6px 的进入窗口 ——
             * 用户看到的是"有时候得慢慢再滑一下才触发"。 */
            _gestureHook.MouseMoveEvent += OnMouseMoveSample;
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "安装手势鼠标钩子"); }

        // 第一次启动时把 WGestures 的手势搬过来：用户升级上来就能直接用，
        // 不用先学会"导入"在哪。放到空闲优先级，等主窗口建好再改设置。
        try
        {
            Application.Current?.Dispatcher.BeginInvoke(
                new Action(InitializeDefaults),
                DispatcherPriority.ApplicationIdle);
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "安排手势自动导入"); }

        ApplyHotkey();
        StartHotWatch();
    }

    /// <summary>
    /// 先导入 WGestures 配置，再补内置边角手势，最后把老动作换成正式动作（顺序不能反）。
    /// </summary>
    private void InitializeDefaults()
    {
        AutoImportOnce();
        try
        {
            if (GestureDefaults.Ensure(_host.Settings)) _host.SaveSettings();
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "补齐内置边角手势"); }

        /* 老配置里的兼容动作（openUrl 这类）在这里一次性换成正式动作。
         * 不做的话，界面上打开那一条只能显示成"旧功能"，用户一保存就丢功能。
         * 换完参数不变、执行路径也不变，只是 id 变成界面上选得出来的那个。 */
        try
        {
            if (InputPlus.Core.Actions.LegacyActionMigration.Apply(_host.Settings) > 0) _host.SaveSettings();
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "老动作换成正式动作"); }

        /* ★ 2026-12-03：**不再开机预热覆盖层**（v1.7.82）。
         *
         * 以前这里会 `EnsureOverlay().WarmUp()`：建一个全屏透明窗、显示一次、再藏起来，
         * 换来"第一笔手势省 30ms"。代价是整场会话常驻三块 4K 位图 —— 实测
         * 提交 +64 MB、专用工作集 +45 MB，而用户可能一整天只划两三笔。
         *
         * 现在改为：第一次真的起手时由 EnsureOverlayHost() 懒建（30–60 ms，只付一次），
         * 隐藏 3 分钟后由 IdleReclaimer 关闭并回收（见字段注释）。
         * 绘制与识别路径与上游 WGestures 2 完全一致，改的只是窗口生命周期。
         *
         * ★ TD-08：现在是"每台显示器一个窗口"，所以第一次起手建的是**一组**窗口
         * （每块屏各一块整屏位图）。总量与修复前"一张铺满整个虚拟屏的窗口"相当，
         * 但每块屏都能拿到自己的 DPI（这正是那次修复要的）。 */


        /* 看门狗从起手那一刻就该在跑：它要能兜住"抬起丢了"和"收尾漏了一次"这两种情况。 */
        try { Ui(() => StartOverlayGuard()); }
        catch (Exception ex) { CoreLog.Swallow(ex, "启动覆盖层看门狗"); }
    }

    /// <summary>只在"没导过 + 自己还没手势 + 找得到 WGestures 配置"时导入一次。</summary>
    private void AutoImportOnce()
    {
        try
        {
            var settings = _host.Settings;
            var options = settings.GestureOptions;
            if (options == null || !string.IsNullOrEmpty(options.AutoImportSource)) return;
            if (settings.Gestures.Count > 0) return;

            string root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "WGestures2");
            if (!Directory.Exists(root)) return;

            string? dir = Directory.GetDirectories(root)
                .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
            if (dir == null) return;

            string file = Path.Combine(dir, "gestures.json");
            if (!File.Exists(file)) return;

            var (imported, skipped) = WGesturesImporter.ImportFile(file, settings);
            options.AutoImportSource = file;

            /* ★ v1.7.115：首次自动导入时，外观/时序偏好也一并搬过来。
             *
             * 只搬 gestures.json 的话，手势是同一套、用起来却不像：WG2 那边是
             * 1.73 的细线、0.17 的标签位置、半透明青、执行后 250ms 淡出，
             * 我们这边是 2.0、0.25、不透明橙红、执行后瞬消。
             * 只在真正发生了"迁入"（上面手势为空才会走到这里）时做一次。 */
            var wgPrefs = WGesturesPrefs.ReadFile(Path.Combine(dir, "prefs.json"));
            if (wgPrefs != null)
            {
                var skippedPrefs = new List<string>();
                var changed = WGesturesPrefs.Apply(wgPrefs, settings, skippedPrefs);
                if (changed.Count > 0)
                    CoreLog.Info($"[手势] 随手势一起导入了 {changed.Count} 项 WG2 外观/时序偏好：{string.Join("；", changed)}");
                foreach (string note in skippedPrefs)
                    CoreLog.Info($"[手势] WG2 偏好跳过：{note}");
            }

            _host.SaveSettings();

            if (imported > 0)
                _host.Notify(Loc.F("已从 WGestures 导入 {0} 条手势（{1} 条需手动处理）", imported, skipped));
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "自动导入手势"); }
    }

    public void Dispose()
    {
        try { _host.SettingsChanged -= ApplyMiddleHotkey; } catch { }
        ReleaseMiddleHotkey();
        try
        {
            if (_gestureHook != null)
            {
                _gestureHook.GestureButtonEvent -= OnButton;
                _gestureHook.GestureWheelEvent -= OnWheel;
                _gestureHook.KeySeen -= OnKeySeen;
                _gestureHook.MouseMoveEvent -= OnMouseMoveSample;
                /* G5：复用引擎钩子时**绝不能 Dispose** —— 那是引擎的键盘+鼠标钩子，
                 * 拆掉等于把整个改键/层/宏一起废掉（还要等下次 Restart 才回来）。 */
                if (_ownsHook) _gestureHook.Dispose();
                _gestureHook = null;
            }
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "卸载手势钩子"); }

        _poll?.Stop();
        _linger?.Stop();
        _fade?.Stop();
        _raise?.Stop();
        _hotWatch?.Stop();
        /* 看门狗也要停：它是界面线程上的 100ms 定时器，不停就等于把整个
         * GestureService（连同钩子、设置引用）一直钉在内存里；服务重建时
         * 还会出现两个看门狗互相抢着 Clear/Hide。 */
        try
        {
            if (_overlayGuard != null)
            {
                _overlayGuard.Stop();
                _overlayGuard.Tick -= OnOverlayGuard;
                _overlayGuard = null;
            }
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "停手势覆盖层看门狗"); }
        try
        {
            if (_hotkeySource != null)
            {
                UnregisterHotKey(_hotkeySource.Handle, ToggleHotkeyId);
                _hotkeySource.RemoveHook(HotkeyWndProc);
                _hotkeySource.Dispose();
                _hotkeySource = null;
            }
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "注销手势热键"); }
        /* 先撤倒计时再关窗：否则定时器可能已经排在队列里，
         * 服务都 Dispose 了还回来摸一次 _overlayHost（会把整个服务钉在内存里）。 */
        try { _overlayIdle.CancelAll(); } catch (Exception ex) { CoreLog.Swallow(ex, "停覆盖层空闲倒计时"); }
        var host = _overlayHost;
        _overlayHost = null;
        try { host?.Close(); } catch (Exception ex) { CoreLog.Swallow(ex, "关闭手势覆盖层"); }
    }

    // ───────────────────────── 录制 ─────────────────────────

    /// <summary>
    /// 进入录制：下一笔（任意按键）不执行动作，而是把轨迹回传给界面。
    /// 设置页用它实现「按住画一个」。
    /// </summary>
    public void BeginRecord(Action<MouseGesture> done)
    {
        lock (_gate)
        {
            _recordDone = done;
            IsRecording = true;
            _active = false;
            _points.Clear();
            _tracker = null;
        }
    }

    public void CancelRecord()
    {
        lock (_gate)
        {
            _recordDone = null;
            IsRecording = false;
            _tracker = null;
        }
        HideOverlay(0);
    }

    // ───────────────────────── 钩子入口 ─────────────────────────

    /// <summary>
    /// 「按住拖拽」的触发键是不是正按着。按着就把鼠标让给它 —— 一个键一件事，
    /// 不能让两套功能抢同一颗鼠标键（AppHost 里 HoldDrag 比手势晚建，所以要判空）。
    /// </summary>
    private bool HoldDragHoldsTrigger()
    {
        try { return _host.HoldDrag?.IsTriggerHeld == true; }
        catch { return false; }
    }

    /// <summary>
    /// 开了「全屏程序里不接管」时，前台是不是全屏程序。挂在钩子热路径上，
    /// 所以只做几次很轻的 User32 查询，任何异常都当成"不是全屏"。
    /// </summary>
    private bool FullscreenBlocksGestures()
    {
        GestureOptions? o;
        try { o = _host.Settings.GestureOptions; }
        catch { return false; }
        if (o == null || !o.DisableInFullscreen) return false;
        try { return ForegroundIsFullscreen(); }
        catch { return false; }
    }

    /// <summary>判"真全屏"要用的窗口事实。拆成纯数据是为了自检能直接喂，不用真开个游戏。</summary>
    internal readonly record struct FullscreenFacts(string ClassName, bool Zoomed, bool Iconic, int Style);

    /// <summary>
    /// 这个前台窗口算不算"真全屏"（独占全屏 / 无边框全屏）。三条同时成立才算：
    ///
    /// 1) 矩形盖住**整块显示器** —— 只盖住工作区（被任务栏截掉一条）的不算；
    /// 2) **不是最大化** —— 用户要的就是"最大化的窗口里照常能画手势"，
    ///    最大化只铺满工作区，本来就该归普通窗口；
    /// 3) **没有标题栏、也不能拖边框** —— 真全屏和无边框全屏都把这俩去掉了；
    ///    一个带边框的普通窗口就算被手动拉到整屏，也还是普通窗口。
    ///
    /// 桌面（Progman/WorkerW）和任务栏不算 —— 它们铺满，但不是"程序"。
    /// </summary>
    internal static bool IsTrueFullscreen(FullscreenFacts facts, NativeMethods.RECT wr, NativeMethods.RECT monitor)
    {
        if (facts.ClassName is "Progman" or "WorkerW" or "Shell_TrayWnd" or "SHELLDLL_DefView") return false;
        if (facts.Iconic || facts.Zoomed) return false;
        if ((facts.Style & (NativeMethods.WS_CAPTION | NativeMethods.WS_THICKFRAME)) != 0) return false;

        // 允许 2px 误差：无边框全屏常常比屏幕小一两个像素
        return wr.Left <= monitor.Left + 2 && wr.Top <= monitor.Top + 2
            && wr.Right >= monitor.Right - 2 && wr.Bottom >= monitor.Bottom - 2;
    }

    private static bool ForegroundIsFullscreen()
    {
        IntPtr fg = NativeMethods.GetForegroundWindow();
        if (fg == IntPtr.Zero) return false;

        var cls = new StringBuilder(64);
        string className = NativeMethods.GetClassName(fg, cls, cls.Capacity) > 0 ? cls.ToString() : "";

        if (!NativeMethods.GetWindowRect(fg, out NativeMethods.RECT wr)) return false;
        IntPtr mon = NativeMethods.MonitorFromWindow(fg, NativeMethods.MONITOR_DEFAULTTONEAREST);
        if (mon == IntPtr.Zero) return false;
        var mi = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (!NativeMethods.GetMonitorInfo(mon, ref mi)) return false;

        var facts = new FullscreenFacts(className,
            NativeMethods.IsZoomed(fg),
            NativeMethods.IsIconic(fg),
            NativeMethods.GetWindowLong(fg, NativeMethods.GWL_STYLE));
        return IsTrueFullscreen(facts, wr, mi.rcMonitor);
    }

    /// <summary>
    /// 10 秒窗口内的"真起笔"次数（窗口外的旧记录顺手扔掉）。
    /// 口径见 <see cref="OnButton"/>：只有 extent ≥ MinMove 的笔画才会被 <see cref="Finish"/> 记进来。
    /// </summary>
    private int BurstCount(long now)
    {
        lock (_gate)
        {
            while (_gestureBurst.Count > 0 && now - _gestureBurst.Peek() > GestureBurstWindowMs)
                _gestureBurst.Dequeue();
            return _gestureBurst.Count;
        }
    }

    /// <summary>
    /// 指针此刻是不是压在**本程序的浮层**上（菜单弹窗 / Qbar / Toast / OSD / 手势覆盖层）。
    ///
    /// 这类窗口仍然不参与手势：它们本身就是弹出物，用户在上面按右键几乎永远是
    /// "关掉它"或者用它自己的菜单，不是画手势。
    ///
    /// 但**主窗口 / 设置窗这些"本程序的页面"必须能用**。2026-11-24 用户报
    /// "鼠标手势在 Input Plus 里面仍然不能用"，根子就是这条判定——
    /// v1.4.3 起它把所有自家窗口**一刀切放行**了（当时的顾虑是"界面自己要右键菜单、
    /// 文本选择、拖动选区，被吞再补发会显得右键没反应"）。
    /// 实际上放行不是必需的：不画手势时那一下会走 <see cref="QueueReplayTap"/>
    /// 补发完整点击，右键菜单照常弹 —— 这正是全局手势在别家程序上的行为，
    /// 没理由在自己身上就变成"完全不接管"。
    ///
    /// 判据和「按住拖拽」那边保持一致（wEx 位）：带 TOOLWINDOW 的是菜单/HUD/提示，
    /// 带 NOACTIVATE 的是覆盖层/OSD/Toast，剩下的就是用户眼里的"页面"。
    /// </summary>
    private static bool CursorOverOwnWindow()
    {
        try
        {
            var (px, py) = CursorPos();
            IntPtr hwnd = NativeMethods.WindowFromPoint(
                new NativeMethods.POINT((int)Math.Round(px), (int)Math.Round(py)));
            if (hwnd == IntPtr.Zero || !WindowSummonAnimator.IsOwnProcess(hwnd)) return false;

            IntPtr root = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT);
            if (root == IntPtr.Zero) return false;

            /* ★ 附加菜单要先认（v1.7.40，回退后又加回来）：它是**普通窗口**（要键盘焦点），
             * 既没有 WS_EX_TOOLWINDOW 也没有 WS_EX_NOACTIVATE —— 只看样式永远不算"自家窗口"，
             * 于是菜单上的左键会被当成手势起笔吞掉，用户点菜单**完全没反应**。 */
            if (Windows.GestureMenuWindow.IsOurMenuWindow(root)) return true;

            int ex = NativeMethods.GetWindowLong(root, NativeMethods.GWL_EXSTYLE);
            return (ex & NativeMethods.WS_EX_TOOLWINDOW) != 0
                || (ex & NativeMethods.WS_EX_NOACTIVATE) != 0;
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "手势：判断指针是否在本程序窗口上");
            return false;
        }
    }

    /// <summary>
    /// 这一笔已经在跟踪中（按下被我们吞了），但抬起时不能再算手势了 ——
    /// 收干净，并**补发一次完整点击**。
    ///
    /// 为什么必须补发：按下被吞掉之后，如果抬起原样漏给系统，前台程序收到的就是一个
    /// "没有按下的 MouseUp" —— 右键菜单永远不会弹，浏览器也不会有任何反应。
    /// 用户看到的就是"鼠标右键失效"。补发一次点击，等效于"这一下从来没被接管过"。
    ///
    /// 返回 true 表示这一下（抬起）由我们处理，调用方直接 return。
    /// </summary>
    private bool AbortTrackingAndReplay(int vk)
    {
        bool mine;
        lock (_gate) mine = _active && _vk == vk;
        if (!mine) return false;

        ResetActive();
        AttachDiag($"  -> 中止手势并补发点击：vk=0x{vk:X2}");
        QueueReplayTap(vk, countAsTap: false);
        return true;
    }

    /// <summary>
    /// 补发一次被我们吞掉的点击 —— **唯一入口**（v1.4.4）。
    ///
    /// 所有"按下已经吞掉、最后没成手势"的分支都必须走这里：起始超时、分段过多、
    /// 抬手丢了、全屏/按住拖拽中止、认不出形状。少一条，那个条件下右键菜单就
    /// 永远打不开 —— 用户报的"任何地方点右键都没反应"正是这么来的。
    /// </summary>
    private void QueueReplayTap(int vk, bool countAsTap = true)
    {
        if (vk == 0) return;
        var (px, py) = CursorPos();
        lock (_gate)
        {
            /* 静默期里同一个键再来（包括被别的鼠标工具复制出来的无标记副本）都放行，
             * 不再当成新手势开头 —— 否则菜单刚弹出来又被第二下关掉。 */
            _replayUntil[vk] = Environment.TickCount64 + 300;
            if (countAsTap)
            {
                /* 记下"这一下其实只是点了一下"：贴边连点两下要能认出角落手势。
                 * 中止掉的真笔画（按住了很久 / 画了一半）不算点击，别去喂这条判定。 */
                _lastTapAt = Environment.TickCount64;
                _lastTapPt = new GestureMath.Pt(px, py);
            }
        }

        /* 补发不能在钩子回调里做：SendInput 会同步把事件送回同一个钩子线程，
         * 回调里再发就自锁（实测要等系统超时 1 秒），表现是"按一下鼠标整台电脑卡一下"。
         * 丢到线程池发。 */
        System.Threading.ThreadPool.QueueUserWorkItem(_ =>
        {
            long issuedAt = Environment.TickCount64;
            try { InputSender.TapMouseWithHold(vk); }
            catch (Exception ex) { CoreLog.Swallow(ex, "手势补发单击"); }
            VerifyReplayLanded(vk, issuedAt);
        });
    }

    /// <summary>
    /// 补发自检：等一小会儿，看我们自己的钩子有没有看到这对注入事件。
    ///
    /// 连续几次都看不到 → 这台机器上 SendInput 被环境吞掉了（安全软件 / 输入过滤 /
    /// UIPI）。继续"吞掉再补发"只会让鼠标键彻底失效，所以 fail-open：
    /// 置 <see cref="InputSender.InjectionBlocked"/>，之后 OnButton 整下都不接管。
    /// 宁可少一个手势，也不能让右键点不动。
    ///
    /// v1.5.1 起补了两条（2026-11-23 开机后手势全灭的根因）：
    ///   ① **看到就解除熔断** —— 只要有一次补发真的回到了钩子，说明这台机器能注入，
    ///      没理由继续 fail-open；以前只置不清，一次开机瞬间的失败能把整个会话废掉。
    ///   ② **开机 20 秒内不计失败** —— 那时候桌面/前台还没稳定（UAC、安全桌面、
    ///      启动静默期都在这一小段里），把这几秒的失败算进连击只会误判。
    /// </summary>
    private void VerifyReplayLanded(int vk, long issuedAt)
    {
        try
        {
            Thread.Sleep(160);
            if (Interlocked.Read(ref _lastInjectedMouseSeenAt) >= issuedAt)
            {
                Interlocked.Exchange(ref _replayUnobserved, 0);
                /* 这一段故障到此为止：下一次失败重新数，不该接着上一次的 2/3 往下走。 */
                Interlocked.Exchange(ref _lastReplayMissAt, 0);
                bool wasBlocked = InputSender.InjectionBlocked;
                InputSender.ClearInjectionBlocked("补发回到了钩子");
                if (wasBlocked) AttachDiag("  ok 补发回到钩子：解除熔断，手势恢复接管");
                return;
            }

            if (Environment.TickCount64 - _hookStartedAt < BootGraceMs)
            {
                AttachDiag($"  ~~ 开机 {BootGraceMs / 1000}s 内补发没回来（vk=0x{vk:X2}）：不计失败");
                return;
            }

            /* "连续"必须真的是连续：跟上一次失败隔了十分钟以上，就从这一次重新数
             * （见 ReplayMissRunExpired —— 以前两次孤立的失败能被凑成一段故障）。 */
            long now = Environment.TickCount64;
            if (ReplayMissRunExpired(now, Interlocked.Read(ref _lastReplayMissAt)))
                Interlocked.Exchange(ref _replayUnobserved, 0);
            Interlocked.Exchange(ref _lastReplayMissAt, now);

            int misses = Interlocked.Increment(ref _replayUnobserved);
            AttachDiag($"  !! 补发没有回到钩子：vk=0x{vk:X2} 第 {misses}/3 次");
            CoreLog.Warn($"[手势] 补发没有回到钩子（vk=0x{vk:X2}，第 {misses} 次）—— 本次点击可能被系统吞掉");
            if (misses >= 3) InputSender.MarkInjectionBlocked("补发连续 3 次没有回到钩子");
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "手势补发自检"); }
    }

    private bool OnButton(int vk, bool down, bool injected)
    {
        /* ★ 钩子回调里**绝不允许无限等锁**（v1.7.47）。
         *
         * 现场（用户原话，出现两次）：「点『打开文件位置』之后鼠标左右键失效，最后只能重启电脑」。
         * 低级鼠标钩子的回调一旦不返回，**整台机器的鼠标输入都会停住** ——
         * 不是"我们这个软件点不动"，是系统输入队列在等我们。
         *
         * 所以状态锁换成**有上限的尝试**：20ms 抢不到就当这一下不归我们接管
         * （返回 false = 原样放行）。宁可少一次手势，也绝不堵住输入队列。
         * 里面那些 `lock (_gate)` 是同线程重入，不会二次等待。 */
        if (!Monitor.TryEnter(_gate, 20))
        {
            long now = Environment.TickCount64;
            if (now - Interlocked.Read(ref _hookLockMissLogAt) > 2000)
            {
                Interlocked.Exchange(ref _hookLockMissLogAt, now);
                CoreLog.Warn("[手势] 钩子回调抢不到状态锁（别的线程占着）→ 这一下放行，绝不阻塞输入队列");
            }
            return false;
        }
        try { return OnButtonCore(vk, down, injected); }
        finally { Monitor.Exit(_gate); }
    }

    private long _hookLockMissLogAt;

    private bool OnButtonCore(int vk, bool down, bool injected)
    {
        /* 自证：我们自己注入的鼠标事件回到钩子了 —— SendInput 在这台机器上是通的。
         * 补发之后靠这个时间戳判断"补发到底有没有生效"（见 VerifyReplayLanded）。 */
        if (injected) Interlocked.Exchange(ref _lastInjectedMouseSeenAt, Environment.TickCount64);

        /* 新的按下 = 上一次那笔无论如何都结束了：残留的"抬起要补发"必须作废。
         * 否则某次抬起丢了之后，下一次由**别的**分支吞掉的抬起会凭空多补一次点击
         * （用户看到的是动作被执行两遍）。 */
        if (down && !injected) Interlocked.Exchange(ref _replayClickOnUpVk, 0);

        /* ★ v1.7.114：「按下被吞、抬起要配对吞」这条标记只能活在**一次按压**里（见 DropStaleUpSwallow）。
         *
         * 现场（用户 2026-12-08）：「划完手势之后有一段时间鼠标会失灵，这是不是你导致的 bug」。
         * 这是本模块唯一能产生那种手感的路径：某次"立即执行"的**抬起丢了**
         * （钩子被重装、锁屏/安全桌面、回调抢不到状态锁而放行……），标记留在
         * `_swallowUpVk` 上没人收，之后它会去吞**后来某一次普通点击的抬起** ——
         * 而那一次点击的**按下是放行的**。前台程序于是只收到按下、收不到抬起：
         * 右键菜单不弹、拖拽粘在光标上、点什么都没反应，直到下一次按下把它顶回来。
         * 用户嘴里的"鼠标失灵一段时间"，在系统看来就是"某个键一直按着"。
         *
         * 判据与上面 `_active` 那条（"同一颗键还没收笔又按下 = 抬起丢了"）完全一致：
         * 鼠标键没有自动重复，同一颗键在抬起还没配对时又按下，只能是上一拍丢了。 */
        if (down && !injected
            && DropStaleUpSwallow(Interlocked.CompareExchange(ref _swallowUpVk, 0, vk), vk))
            AttachDiag($"  ~~ 上一拍的抬起丢了：抬起配对标记当场作废 vk=0x{vk:X2}");

        /* 立即执行发生在鼠标键还按着的时候。那一下抬起不能放给系统，
         * 否则前台窗口会收到一个没有配对的 MouseUp。 */
        if (!down && !injected && Interlocked.CompareExchange(ref _swallowUpVk, 0, vk) == vk)
        {
            /* 立即执行那一笔：名称框在命中那一刻就开始淡出了，**轨迹留到这一拍**
             * （上游 A/T.cs:492-496 —— 抬起回调唯一的两句就是清轨迹 + 停停留）。
             * v1.7.123 之前轨迹在命中那一拍就被清掉，用户看到"线比名字先没"。
             *
             * 这里还有两件事：这次抬起必须吞掉（配对上面的按下），以及中键菜单判定。 */
            ClearTrailAtUp("抬起");

            /* 中键菜单：路径 A 的收尾（按下被吞、抬起必须配对吞）。
             * 顺手判"用户其实在划还是只点了一下" —— 这里是唯一收得到这次抬起的地方，
             * 下面 689 行那段要求 _active，路径 A 压根没开过 _active。 */
            MiddleMenuOnSwallowedUp(vk);

            /* 这一下是「按下被吞了、抬起也被吞了」的配对收尾。
             * 如果它是被起始超时 / 分段过多 / 抬手丢了收掉的那一笔，必须补发一次点击 ——
             * 否则用户按得慢一点（≥ StartTimeoutMs，默认 500ms）右键菜单就永远弹不出来。 */
            if (Interlocked.CompareExchange(ref _replayClickOnUpVk, 0, vk) == vk)
            {
                AttachDiag($"  -> 超时/中止的那一笔：抬起配对补发 vk=0x{vk:X2}");
                QueueReplayTap(vk);
            }
            return true;
        }

        if (Suspended) return false;

        /* 上一笔松手后正在等"补一下第二颗键"（见 ChordGraceMs）：
         * 这一下先交给它 —— 对上了就是组合手势（吞掉），对不上它会先把普通
         * 那条执行掉再放行这一次点击，用户的点击不会丢。 */
        if (down && !injected && TryPendingChord(vk)) return true;

        /* ★ 附加菜单会话（v1.7.49）：点卡片外就收菜单，这一下原样放行；
         * 点卡片上放行给 WPF，由窗口自己判定命中了哪一行。
         *
         * 位置必须在手势判断之前：菜单开着时左右键既不该被当成手势起笔，
         * 也不该被"吞下再补发"——补发丢一次，用户就丢一次点击，
         * 而且底下窗口没被激活，菜单也就永远不会自己收。
         * 返回 false = 放行（这里返回 true 表示"别往下走"，由调用方把事件交给系统）。 */
        if (MiddleMenuSessionPass(vk, down, injected)) return false;

        /* ★ 菜单开着的时候，引擎**绝不吞**鼠标键（v1.7.55，fail-open）。
         *
         * 闸门一旦因为"会话没开 / 几何还没发布"而放行，后面的手势逻辑就会把这一下按下
         * 当成起笔吞掉、松手再合成一次点击；补发丢一次，用户丢的就是一次点击
         * ——而且底下窗口没被激活，菜单也不会自己收。所以这里兜一条：
         * 只要菜单还开着，除了菜单键（中键/侧键，那条要"再按一次关掉"），一律原样放行。 */
        if (!injected && !IsMenuButton(vk) && MenuSession.IsOpen) return false;

        /* 中键菜单正开着：这一下中键（按下或抬起）只用来关菜单，绝不漏给底下程序。
         * 放在 HoldDrag / 全屏 / 任务栏之前 —— 菜单是我们自己的窗口，那几个判断对它没意义，
         * 早退会让"再按一下中键关掉"时灵时不灵。 */
        if (MiddleMenuSwallowWhileOpen(vk, down, injected)) return true;

        /* 按住拖拽的触发键正按着：鼠标该归它。用户用那个键已经声明了"这一下是
         * 拖窗口 / 改大小"，右键再被当成手势起笔就成了两套功能抢同一颗键 ——
         * 表现出来就是"按住 Enter 点右键，窗口没改大小，反而画出一道手势"。
         * 这里完全不接管：不吞、不画、不改系统事件，右键菜单照常。 */
        if (HoldDragHoldsTrigger())
        {
            if (!down && AbortTrackingAndReplay(vk)) return true;
            if (IsTracking) ResetActive();
            return false;
        }

        /* 全屏程序里不接管（出厂关）：看视频 / 玩游戏 / 浏览器 F11 时，
         * 画一笔就把桌面动作甩出来太容易误触。 */
        if (FullscreenBlocksGestures())
        {
            /* 按下已经被吞了：这一下的抬起不能只是"放行" —— 前台程序收到一个
             * 没有按下的 MouseUp 什么都不会做。补发整次点击，全屏里右键照常。 */
            if (!down && AbortTrackingAndReplay(vk)) return true;
            if (IsTracking) ResetActive();
            return false;
        }

        /* 任务栏/托盘是 Explorer 自己吃右键的地方：我们一旦把 down 吞掉，
         * 再注入一次右键，Explorer 往往不认（尤其是托盘图标的弹出菜单），
         * 表现为“任务栏闪一下、菜单没出来”。这里干脆不接管任务栏上的右键。 */
        if (down && !injected && IsShellTaskbarAtCursor()) { AttachDiag("  -> 任务栏"); return false; }

        /* 指针压在本程序自己的窗口上：绝不接管（v1.4.3）。
         * 我们的界面（设置页、Qbar、各种对话框）自己要用右键菜单、文本选择、拖动选区；
         * 一旦被当成"可能是手势"吞掉再补发，用户看到的就是"软件里右键没反应"。 */
        if (down && !injected && CursorOverOwnWindow())
        {
            AttachDiag("  -> 指针在本程序窗口上：放行");
            return false;
        }

        lock (_gate)
        {
            if (!down && _chordSwallow == vk) { _chordSwallow = 0; return true; }
        }

        if (injected)
        {
            /* 注入的鼠标键默认不算手势开头 —— 否则“点击中键”这类动作会自己
             * 触发一轮新手势，越点越深。唯一的例外：改键把侧键换成中键时，
             * 那颗中键是我们自己发的，但用户的手指确实按了侧键。这种“改键
             * 回声”由 InputSender 发一张一次性通行证，允许它当手势起点。 */
            if (Environment.TickCount64 < Interlocked.Read(ref _gestureSuppressUntil)) return false;

            /* 通行证只在"按下"时用一次；抬起要去收尾已经开始的这一笔，
             * 不能再要一张新票 —— 否则侧键→中键这种一次按压只发一张票的
             * 场景，按下开始了、抬起却进不来，手势永远收不了尾。 */
            if (down)
            {
                if (!InputSender.TakeGesturePass(vk)) return false;
            }
            else
            {
                bool tracking;
                lock (_gate) tracking = _active && _vk == vk;
                if (!tracking) return false;
            }
        }

        var settings = _host.Settings;
        var opts = settings.GestureOptions;

        bool recording;
        lock (_gate) recording = IsRecording;
        if (recording) return HandleRecordButton(vk, down);
        /* -- 中键（以及被配成菜单键的侧键）在哪儿归我们管（v1.5 修） ----------
         *
         * 「附加菜单的作用范围」只决定**菜单能在哪儿弹**（桌面空白 / 资源管理器 /
         * 文件对话框），不决定这颗键归不归我们。这里以前有一句
         *   `if (down && IsMenuButton(vk) && !MiddleMenuInScope()) return false;`
         * 把两者当成一回事：于是 WPS / Edge / Electron 程序里，**配了中键手势**的按下
         * 在进手势引擎之前就被原样放行了 —— 用户看到的就是"中键手势在这些软件里全没了"。
         *
         * 现在把判断交给下面两条既有出口，分工明确：
         *   · 这颗键在这里配了手势 → 走手势（Candidates 非空那条路，吞下按下开始跟踪）；
         *   · 没配手势 → MiddleMenuTryPlainDown 里问一次"这儿能弹菜单吗"，
         *     不能弹就原样放行（浏览器自动滚动、编辑器/终端的中键粘贴照旧）。
         * 两条路的"单击 vs 滑动"都由 MinMove 分开：
         *   滑动 = 成笔 → 执行手势；单击 = 没成笔 → 范围内弹菜单，范围外补发原生中键。 */

        if (opts is not { Enabled: true })
        {
            /* 中键菜单是**独立功能**，不看这个总开关（见 DECISIONS）。
             * 所以"手势关掉"这条 return 之前要先问一句：这一下是不是空白处的中键点击。
             * 是就吞下按下，抬起时再按"有没有划动"决定弹不弹（路径 A 的入口之一）。 */
            if (MiddleMenuTryPlainDown(vk, settings, hasMiddleGesture: false)) return true;
            if (IsTracking) ResetActive();
            return false;
        }
        if (GestureButtons.FromVk(vk).Length == 0) return false;   // 只处理 5 个鼠标键

        if (down)
        {
            bool active;
            int current;
            bool injectedStart;
            lock (_gate)
            {
                active = _active;
                current = _vk;
                injectedStart = _activeInjected;
            }

            /* 抬起事件丢了（UAC 安全桌面、锁屏、钩子被摘掉）会留下 _active。
             * 这时如果再来一次同一颗键的按下，抬起会被当成"上一笔的收尾"
             * 吞掉，系统只看到按下、看不到抬起 —— 右键菜单就不弹了。
             * 同一颗鼠标键在还没收笔时又按下，只可能是上一笔的抬起丢了：
             * 鼠标键没有自动重复，组合手势按的也是另一颗键。直接收干净重来。 */
            if (active && current == vk && !injectedStart)
            {
                ResetActive();
                lock (_gate)
                {
                    active = _active;
                    current = _vk;
                }
            }

            lock (_gate)
            {
                /* 刚补发出去的那一下会带着别人的标记回来（鼠标增强工具会把
                 * 事件复制一份重发），别再当成新手势的开头，原样交给系统。 */
                if (_replayUntil.TryGetValue(vk, out long until))
                {
                    /* 静默期里再来的一颗，多半是鼠标增强工具复制我们补发的那一下
                     * （标记被抹掉）。放过去的话系统会看到两次右键，
                     * 菜单刚弹出来又被第二下关掉。 */
                    if (Environment.TickCount64 <= until) return false;
                    _replayUntil.Remove(vk);
                }
            }

            if (active)
            {
                /* 画到一半又按了第二颗鼠标键：先当"组合手势"试一次
                 * （WGestures 的「按住右键再点左键」就是这种）。
                 * 对不上就把这颗键原样交给系统，别把右键菜单之类的弄丢。 */
                if (TryChord(settings, current, vk, opts)) return true;
                return false;
            }

            /* 「手势作用目标」决定这一笔算在哪个程序头上、执行前要不要切窗口：
             * 指针下方 = 画在哪就用哪；活动窗口 = 只看当前焦点，不切窗口。 */
            var (app, targetWindow) = ResolveTarget(opts);
            /* 用户在「作用目标」里给某个程序点了“禁用手势”：
             * 这个程序里连全局手势也不触发，右键/侧键原样交给系统。 */
            if (IsTargetDisabled(app)) { AttachDiag("  -> IsTargetDisabled " + app); return false; }

            var (px, py) = CursorPos();
            int cornerAt = CornerAt(px, py, opts.CornerSize);

            /* ★ v1.7.123：落下时借用刚落脚的角（上游 `A/K.cs:314-321`）。
             *
             * 用户"从角上滑出去 → 松手 → 100ms 内又按回来"时，上游直接拿**刚离开的那个角**
             * 当起点开笔，不看此刻指针在哪。没有这一条，第二次按下会被当成一笔新笔画，
             * 那个角落手势就永远不响 —— 而人手的节奏恰恰就是这样（滑出去点一下再回来）。
             *
             * ⚠ `cornerAt`（此刻位置）与 `cornerForStart`（借用后）是两个东西：
             * 下面"这颗键在这个目标上允不允许触发"那道闸仍按**此刻位置**判，
             * 不能因为借用就把一次普通笔画按下按"角落键"挡掉。 */
            int borrowedCorner = BorrowCorner(px, py, opts);
            int cornerForStart = cornerAt != 0 ? cornerAt : borrowedCorner;

            /* 「{作用目标} 允许的触发方式」—— 这就是 WGestures 2 目标页那一栏。
             * 某个按键在"当前这个作用目标"上被关掉，就等同于这个键不参与手势：
             * 完全不吞、原样交给系统。判定顺序见 GestureTriggerMap.Allows：
             * 特殊目标（任务栏→桌面）→ 应用程序 → 所属分组 → 全局。 */
            var specials = SpecialTargetsAt();
            _specialDesktop = specials.Desktop;
            _specialTaskbar = specials.Taskbar;
            var triggers = new GestureTriggerMap(opts);
            if (triggers.IsBlocked(app, specials.Desktop, specials.Taskbar)) { AttachDiag("  -> triggers.IsBlocked"); return false; }
            string triggerKey = TriggerKeyOf(vk, cornerAt);
            if (triggerKey.Length > 0 &&
                !triggers.Allows(app, specials.Desktop, specials.Taskbar, triggerKey))
                return false;

            /* 这里**不能**带 includeWheel：一条"右键 + 滚轮"的手势不应该让
             * 每次右键按下都被吞掉。那种手势在 OnWheel 里靠"物理键是否按下"
             * 识别，不需要开一笔轨迹；否则普通右键也要靠补发合成点击，
             * 在提权窗口/安全软件下就表现为"右键偶尔没反应"。
             *
             * 同理，只有"这一次按下去真有可能触发"的手势才值得吞：
             *   · 单击手势必须开了「单击也触发」；
             *   · 角落手势必须指针真的在对应角落；
             *   · 笔画手势任何位置都可能画，保留。
             * 否则一条用不到的单击/角落手势会让每次右键都走"吞掉 → 注入补发"，
             * 在管理员窗口里补发被 UIPI 丢掉，右键菜单就再也弹不出来。 */
            /* 边缘双击转角落：贴边连点两下也认那条角落手势。
             * 这时指针在边附近、不一定落在角里，所以先把角落手势放进候选。 */
            bool edgeDoubleTap = IsEdgeDoubleTap(px, py, opts);
            /* 「按键触发」的候选要**此刻真能触发**那几条，理由见 CanStart 里 tap 那段。
             * 位置用无状态的判定（不动状态机）。 */
            int zoneNow = ZoneAt(px, py);
            string buttonNow = GestureButtons.FromVk(vk);
            var candidates = Candidates(settings, vk, app, includeWheel: false, specials.Desktop, specials.Taskbar)
                .Where(g => g.Kind == "tap"
                    ? TapCandidate(g, buttonNow, zoneNow, app, opts, specials.Desktop, specials.Taskbar)
                    : CanStart(g, opts, cornerForStart) || (edgeDoubleTap && g.Kind == "corner"))
                .ToList();
            if (candidates.Count == 0)
            {
                /* 路径 A 的第二个入口：手势总开关开着，但用户**没给这颗键配任何手势**。
                 * 以前这里直接把中键放行（浏览器自动滚动就靠这条）。现在先问一句
                 * "空白处的中键要不要弹菜单"，不要才照旧放行。 */
                if (MiddleMenuTryPlainDown(vk, settings, hasMiddleGesture: false)) return true;
                return false;
            }

            /* ★ v1.7.120：零笔画的「贴边/角落 + 按键」在这里就结算（Kind="tap"）。
             *
             * 为什么在按下这一刻：这类手势的全部条件（哪颗键 + 指针贴哪条边/哪个角）
             * 在按下的那一拍就齐了，没有"画"这件事要等 —— 上游 WG2 的
             * `MoveToEdgeCorner + KeyDown` 就是按下即触发。
             * 用户 WG2 里的「静音（贴边 + 中键）」就是这一族，以前导进来是死条目。
             *
             * 放在 candidates 判空之后：一颗键什么都没配时仍然走上面那条放行，
             * 不会因为这里多一次查找就把中键吞掉。 */
            if (TryTap(vk, settings, opts, app, px, py, targetWindow)) return true;

            /* 补发这条路根本走不通（SendInput 被环境吞掉 / 受限）：整下都不接管（fail-open）。
             * 绝不能吞了用户又还不出一次点击 —— 那正是"右键在任何地方都没反应"。
             * v1.4.4：判定提前到**开笔之前**，不再先画一次覆盖层再退回（省一次闪窗）。
             * v1.5.1：这是**限时**熔断（15s 起、逐次加长、成功即解除），不是永久失效 ——
             * 以前一次开机瞬间的失败会把整个会话的手势废掉，日志里全是这一句。 */
            if (InputSender.InjectionBlocked)
            {
                AttachDiag("  -> 补发熔断中：按下原样放行（到点会自己恢复）");
                return false;
            }

            /* 防止乱画：同一时间窗里连续**真起笔**太多次，就暂停识别一会儿。
             *
             * ⚠ 这里只「暂停识别手势」，**绝不吞这一下**（v1.4.3 修）。以前两个分支都是
             * `_swallowUpVk = vk; return true` —— 按下和抬起一起吞掉、还不补发，
             * 用户看到的就是"鼠标右键（左键也一样）整个没反应、菜单也不弹"，
             * 而且越点越没反应：每次点击都进这个分支，3 秒冷却里全被吃掉。
             *
             * 统计口径也一起改了：只有**真画了一笔**（extent ≥ MinMove，见 Finish）
             * 才计数。普通点击不再往窗口里堆 —— 否则连点二十下右键就把自己送进冷却。
             */
            long burstNow = Environment.TickCount64;
            if (burstNow < _gestureBurstBlockedUntil)
            {
                ShowToast("手势太频繁，已达到限制", px, py);
                return false;   // 放行：这一下交给系统，右键菜单照常弹
            }
            if (BurstCount(burstNow) >= GestureBurstLimit)
            {
                lock (_gate) _gestureBurst.Clear();
                _gestureBurstBlockedUntil = burstNow + GestureBurstCooldownMs;
                ShowToast("手势太频繁，已达到限制", px, py);
                return false;   // 同样放行
            }

            /* 路径 B：中键真要开始一笔手势了。趁按下这一刻把"空白命中"算好记下来 ——
             * 松手时才知道这一笔算不算"没成笔"，而那时不能再等跨进程查询（用户要求点了就出来）。
             * 放在 lock 外面：命中判定最长可能等 UIA 90ms，不能抱着 _gate 等。 */
            MiddleMenuArm(vk, settings, hasMiddleGesture: true);

            lock (_gate)
            {
                _active = true;
                _activeSince = Environment.TickCount64;
                _lastMoveAt = _activeSince;
                _activeInjected = injected;
                _previewTitle = "";
                _previewCount = 0;
                _lastPreviewAt = 0;   // 起手立刻允许跑第一次判定
                _vk = vk;
                _points.Clear();
                _start = new GestureMath.Pt(px, py);
                _last = _start;
                _points.Add(_start);
                /* 采样环从"此刻"开始算：按下之前攒的点不属于这一笔（见 _moveRing）。 */
                _moveRead = Volatile.Read(ref _moveWrite);
                _startGateCrossed = false;
                _lastPushX = (int)px;
                _lastPushY = (int)py;   // G4：补点的起点基准
                _appPath = app;
                _targetWindow = targetWindow;
                /* 起笔在开始菜单/搜索上：先记下来，等指针真动起来再收（见 MaybeDismissShell）。
                 * 这里同时问一次前台 —— 有些版本上光标命中的是桌面 Progman，ResolveTarget
                 * 会退回前台窗口，而前台窗口正是 SearchHost。 */
                _shellOverlayUp = ShellOverlay.IsUp(targetWindow) || ShellOverlay.IsUp();
                _shellOverlayDismissed = false;
                _shellOverlayAt = 0;
                _cornerCandidate = CornerCandidate(candidates, px, py, opts.CornerSize)
                    ?? (borrowedCorner != 0 ? CornerCandidateFor(candidates, borrowedCorner) : null)
                    ?? (edgeDoubleTap ? CornerCandidateFor(candidates, NearestCorner(px, py)) : null);
                /* 借用来的角还要当**起手约束**用：这一步是上游 `A_f11.A(A_f13.ec, pos)`
                 * 给路径加的那个角步。不加的话，带起手约束的笔画在借用这一拍会比不起来。 */
                _startZoneOverride = borrowedCorner != 0 ? Wg2Triggers.MaskOfCorner(borrowedCorner) : 0;
                /* 新的一笔：上一笔"已按离开角结算"的印记必须清掉，否则按过一次之后
                 * 这个角永久失效（_active 那次已经被结算收掉，抬手路径不会走到 ResetActive）。 */
                _cornerFired = false;
                /* 这一次按下有可能做成多步手势：OnPoll 就会按"停顿"切步骤。 */
                _stepsDrawn.Clear();
                _segStart = 0;
                _multiExpected = candidates.Any(g => g.HasSteps);
                _tracker = new GesturePattern.Tracker(opts.ActivationDistance, opts.TurnTolerance, opts.MaxTurnDistance);
                _tracker.Start(px, py);
            }

            var o = opts;
            /* 上一笔排的「停留后收起 / 淡出后收起」到这里一律作废。
             * 不停的话：连着划两下时，上一笔 100~350ms 的淡出定时器正好在
             * 第二笔中途到点，把第二笔的覆盖层 Clear()+Hide() —— 轨迹和名字
             * 一个像素都不剩，动作却照常执行，就是用户说的「滑了但没显示出来」。 */
            BeginStrokeVisual();
            Ui(() =>
            {
                var host = EnsureOverlayHost();
                host.Begin(o, GestureButtons.FromVk(vk));
                host.ShowPassive();
                host.AddPoint(px, py);
                StartPoll(o);
            });

            /* 按下必须**吞掉**（WGestures 也是这么做的：按下先接管，松手再决定这一下算什么）。
             *
             * 关键在于两头必须**配对**：按下吞了，抬起也吞；确认只是点了一下，就补发一次
             * 完整的点击（down + up，见 Finish 里的 TapMouseWithHold）。这样系统的按键状态
             * 始终自洽 —— 而"只吞一头"是致命的：放进按下、吞掉抬起，
             *   · 系统一直以为右键还按着（`GetAsyncKeyState` 永远是 down）；
             *   · 目标程序卡在拖拽态；
             *   · 我们自己的轮询也以为这一笔没结束，于是每 8ms 往轨迹里加点、
             *     每 200ms 把覆盖层重新顶到最前 —— 用户看到的就是
             *     "滑完之后轨迹留在屏幕上，还一直跟着鼠标动，非再按一下右键不可"。
             * 这一版现场抓到的正是这种"吞了一头"的残局。
             *
             * 例外：补发如果根本发不出去（受限环境 / 安全软件拦 SendInput，
             * 见 InputSender.InjectionBlocked），那就整下都不接管 —— 绝不能吞了用户又还不出一次点击。 */
            /* 例外：补发如果根本发不出去（受限环境 / 安全软件拦 SendInput，
             * 见 InputSender.InjectionBlocked），那就整下都不接管 —— 绝不能吞了用户又还不出一次点击。
             * 那个判断已经提前到开笔之前（v1.4.4），这里只管吞。 */
            return true;
        }

        lock (_gate)
        {
            if (!_active || vk != _vk) return false;
        }

        Finish(execute: true);
        return true;
    }

    /// <summary>
    /// 零笔画的「贴边/角落 + 按键」（<c>Kind="tap"</c>，v1.7.120）：**按下即触发**。
    ///
    /// 这是 WG2 里 <c>MoveToEdgeCorner + KeyDown</c> 这种配法的落点 ——
    /// 典型例子是「静音」：指针贴在屏幕边上按一下中键，一笔都不划。
    /// 以前导入器把这种条目直接丢掉（说"按钮式触发已移除"），用户那边就是"静音没了"。
    ///
    /// 触发的三个条件都必须在按下这一拍核对：
    ///   · 键对得上（`Button`）；
    ///   · 指针真在配的那条边/那个角里（`Edge` / `Corner`，0 = 不限）；
    ///   · 没有第二颗键（带 Chord 的走 <see cref="TryChord"/>，那条要等第二颗键）。
    ///
    /// 不做的事：不记"手势太频繁"、不开笔、不补发点击 —— 这一下从此到松手都吞掉。
    /// </summary>
    private bool TryTap(int vk, AppSettings settings, GestureOptions opts, string app,
        double px, double py, IntPtr targetWindow)
    {
        string button = GestureButtons.FromVk(vk);
        if (button.Length == 0) return false;

        /* 用**无状态**的判定，不喂 `_edgeTrack`：这里是"我该不该接管这一下"的提问，
         * 不该顺手改掉边角状态机 —— 改了以后采样线程看不到"状态变了"，
         * 同一个位置上真正该响的热角反而不会响。 */
        int zone = ZoneAt(px, py);

        var hit = settings.Gestures.FirstOrDefault(
            g => TapMatches(g, button, zone, app, opts, _specialDesktop, _specialTaskbar));

        if (hit == null) return false;

        lock (_gate)
        {
            /* 按下与抬起都要吞：动作已经做完了，再让系统收到一次中键点击
             * 就会变成"静音 + 浏览器自动滚动"两件事。 */
            _swallowUpVk = vk;
            _active = false;
            _tracker = null;
            _cornerCandidate = null;
            _cornerFired = false;
            /* 动作的收件人必须换成"这一次按下时算出来的那个窗口"：
             * 走 `_active = true` 那条路时是开笔时写的，我们这里在它之前就结算了，
             * 留着上一笔的目标窗口会让「按键触发」把动作发给上一次的程序。 */
            _targetWindow = targetWindow;
        }
        Execute(hit, px, py);
        SettleOverlay(hit, px, py, immediate: true);
        CoreLog.Info($"按键触发：{hit.Title(ActionCatalogTitle(hit))}"
                     + $"（{button} @ 边角掩码 {zone}）");
        GestureTrace.Write($"按键触发：{hit.Title(ActionCatalogTitle(hit))} 掩码={zone}");
        return true;
    }

    /// <summary>
    /// 一个点落在哪个边/角上（**无状态**，只看距离）。
    /// 与 <see cref="UpdateEdgeZone"/> 的区别：不改 <see cref="Wg2EdgeTrack"/> 的状态，
    /// 也不做 16/20px 迟滞 —— 回答的是"此刻指针贴着什么"，不是"状态机走到哪了"。
    /// </summary>
    private static int ZoneAt(double px, double py)
        => RectAt(px, py, out double left, out double top, out double right, out double bottom)
            ? Wg2EdgeTrack.ZoneOf(left, top, right, bottom, px, py)
            : 0;

    /// <summary>
    /// 这条手势算不算「贴边/角落 + 按键」（<c>Kind="tap"</c> + 位置，v1.7.120）。
    /// 纯函数 —— 真跑起来要输入钩子，自检里只能靠它验矩阵。
    /// </summary>
    /// <param name="zone">此刻指针的边角掩码（<see cref="ZoneAt"/> 或 <see cref="Wg2EdgeTrack.ZoneOf"/>）。</param>
    internal static bool TapMatches(MouseGesture g, string button, int zone, string app, GestureOptions opts,
        bool desktop = false, bool taskbar = false)
    {
        if (g is not { Enabled: true } || g.Kind != "tap") return false;
        if (!string.Equals(g.Button, button, StringComparison.OrdinalIgnoreCase)) return false;
        /* 带第二颗键的另走一条（TryTapChord）—— 那条要等第二颗键按下来。 */
        if (g.Chord.Length != 0) return false;
        if (g.HasSteps) return false;
        /* 一定要有位置约束：没有位置的"纯单击"是「单击也触发」那套的事，
         * 不归这里管 —— 否则一次普通点击就会被当成手势吞掉。 */
        if (g.Edge == 0 && g.Corner == 0) return false;
        /* 贴边按**掩码位**比，不要求"纯边"：指针在角上时两条边都算贴着，
         * 于是「贴左边缘」在左上角附近也会触发（WG2 就是这么判的，见 MaskOfEdge）。 */
        if (g.Edge != 0 && (zone & Wg2EdgeTrack.MaskOfEdge(g.Edge)) == 0) return false;
        if (g.Corner != 0 && Wg2EdgeTrack.MaskCorner(zone) != g.Corner) return false;
        return AppMatches(g, app, opts, desktop, taskbar);
    }

    /// <summary>
    /// 这条「按键触发」要不要进这一次按下的候选 —— 也就是"这一下吞不吞"（v1.7.120）。
    ///
    /// 两种进候选的情形，缺一不可：
    ///   ① **此刻就能触发**（贴边/角落 + 按键）：进候选 → 按下即结算（<see cref="TryTap"/>）；
    ///   ② **在等第二颗键**（右键 + 左键）：必须先进候选开一笔，否则第二颗键按下来时
    ///      根本没有"正在进行的一笔"可组合，<see cref="TryTapChord"/> 永远轮不到。
    ///
    /// 其余一律不进候选 —— 位置不对的贴边按键放进候选，会让每一次普通中键都走
    /// "吞掉 → 注入补发"，而在提权窗口里补发会被 UIPI 丢掉，用户看到的就是"中键没反应"。
    /// </summary>
    internal static bool TapCandidate(MouseGesture g, string button, int zone, string app, GestureOptions opts,
        bool desktop = false, bool taskbar = false)
    {
        if (g is not { Enabled: true } || g.Kind != "tap") return false;
        if (!string.Equals(g.Button, button, StringComparison.OrdinalIgnoreCase)) return false;
        if (TapMatches(g, button, zone, app, opts, desktop, taskbar)) return true;
        return g.Chord.Length != 0 && TapChordMatches(g, button, g.Chord, zone, app, opts, desktop, taskbar);
    }

    /// <summary>
    /// 这条手势算不算「零笔画按键组合」（<c>Kind="tap"</c> + 第二颗键，v1.7.120）。
    /// 位置约束可以是 0（「新建 = 右键 + 左键」就没有位置）。纯函数。
    /// </summary>
    internal static bool TapChordMatches(
        MouseGesture g, string button, string chord, int zone, string app, GestureOptions opts,
        bool desktop = false, bool taskbar = false)
    {
        if (g is not { Enabled: true } || g.Kind != "tap") return false;
        if (!string.Equals(g.Button, button, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.Equals(g.Chord, chord, StringComparison.OrdinalIgnoreCase)) return false;
        if (g.HasSteps) return false;
        if (g.Edge != 0 && (zone & Wg2EdgeTrack.MaskOfEdge(g.Edge)) == 0) return false;
        if (g.Corner != 0 && Wg2EdgeTrack.MaskCorner(zone) != g.Corner) return false;
        return AppMatches(g, app, opts, desktop, taskbar);
    }

    /// <summary>
    /// 零笔画的组合手势（<c>Kind="tap"</c> + <c>Chord</c>，v1.7.120）：
    /// 按住起始键、**一笔都不划**、点一下第二颗键就触发。
    ///
    /// 典型例子是「新建」：按住右键点左键。以前这种条目在导入时被丢掉，
    /// 因为 <see cref="TryChord"/> 有一条"还没起手就按第二颗键不算组合"的护栏
    /// （那是防手抖的，见那里的注释）—— 而零笔画手势恰恰要求"没起手"。
    /// 两者用 <c>Kind</c> 分开，不是放宽那条护栏：手抖防的是"形状手势"，
    /// 不是"用户明确配了一个不划的按键组合"。
    /// </summary>
    private bool TryTapChord(AppSettings settings, int primaryVk, int chordVk, GestureOptions opts)
    {
        string button = GestureButtons.FromVk(primaryVk);
        string chordName = GestureButtons.FromVk(chordVk);
        if (button.Length == 0 || chordName.Length == 0) return false;

        string app;
        lock (_gate) app = _appPath;
        var (cx, cy) = CursorPos();
        /* 同样是"此刻指针贴着什么"，不动状态机（见 TryTap 里的说明）。 */
        int zone = ZoneAt(cx, cy);

        var hit = settings.Gestures.FirstOrDefault(
            g => TapChordMatches(g, button, chordName, zone, app, opts, _specialDesktop, _specialTaskbar));

        if (hit == null) return false;

        lock (_gate)
        {
            _active = false;
            _tracker = null;
            _cornerCandidate = null;
            _cornerFired = false;
            /* 第二颗键自己也要吞（否则前台会收到一次没有按下的 MouseUp），
             * 起始键的抬起同样吞 —— 与带笔画的组合手势同一套。 */
            _chordSwallow = chordVk;
            _swallowUpVk = primaryVk;
        }
        Execute(hit, cx, cy);
        SettleOverlay(hit, cx, cy, immediate: true);
        CoreLog.Info($"按键组合触发：{hit.Title(ActionCatalogTitle(hit))}（{button} + {chordName}）");
        GestureTrace.Write($"按键组合触发：{hit.Title(ActionCatalogTitle(hit))} {button}+{chordName}");
        return true;
    }

    /// <summary>按住 <paramref name="primaryVk"/> 时又点了 <paramref name="chordVk"/>：按组合手势处理。</summary>
    private bool TryChord(AppSettings settings, int primaryVk, int chordVk, GestureOptions opts)
    {
        string chordName = GestureButtons.FromVk(chordVk);
        if (chordName.Length == 0) return false;

        string app;
        var drawn = new List<GestureMath.Pt>();
        lock (_gate)
        {
            app = _appPath;
            drawn.AddRange(_points);
        }

        /* 还没起手就按第二颗键，不能当成组合手势：那只是用户起手时手抖带了一下别的键。
         * "起手"看指针走了多远（起手距离），不再看方向串 —— v5.13 起没有方向串判定。
         *
         * ★ v1.7.120：但有一族手势**就是**"一笔都不划"的（Kind="tap" + Chord，
         * 例如「新建 = 右键 + 左键」）。它们和"手抖"长得很像，区别只在配置里
         * 明确写了这么一条 —— 所以先问它们，问不到才按老规矩当作手抖放行。 */
        if (GestureMath.Extent(drawn) < opts.ActivationDistance)
            return TryTapChord(settings, primaryVk, chordVk, opts);

        var sameKey = Candidates(settings, primaryVk, app, includeWheel: false, _specialDesktop, _specialTaskbar, includeChords: true)
            .Where(g => string.Equals(g.Chord, chordName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (sameKey.Count == 0) return false;

        /* 识别还是那一套：这一笔的形状和"同一颗第二键"的候选比，最像的那条就是它。
         * 通配（"*"）没有形状，跟 PickStroke 一样只当最后兜底。 */
        foreach (var g in sameKey) g.EnsurePattern();
        var shaped = sameKey.Where(g => !g.IsWildcard).ToList();
        MouseGesture? hit = shaped.Count > 0 ? GestureEngine.Match(shaped, drawn, opts).Hit : null;
        hit ??= sameKey.FirstOrDefault(g => g.IsWildcard);

        if (hit == null) return false;

        lock (_gate)
        {
            _active = false;
            _tracker = null;
            _chordSwallow = chordVk;
            /* 组合手势在第二颗键按下时就执行，此时起始键还按着。
             * 它的抬起也必须吞掉，否则系统会收到一个没有按下的 MouseUp。 */
            _swallowUpVk = primaryVk;
        }
        var (cx, cy) = CursorPos();
        Execute(hit, cx, cy);
        SettleOverlay(hit, cx, cy);
        CoreLog.Info($"组合手势命中：{hit.Title(ActionCatalogTitle(hit))}");
        return true;
    }

    /// <summary>
    /// 录制时按下**第二颗键** = 组合手势（右键画 ↓←，末尾再点一下左键）。v1.7.19
    ///
    /// 以前录制端根本不认第二颗键：它会把这颗键当成"新手势的起点"重置整笔，
    /// 于是录出来的东西和普通手势一模一样 —— 保存时被判"同样的手势已经存在"。
    /// 门槛与运行时 <see cref="TryChord"/> 一致：起手距离以内按的不算组合（那是手抖）。
    /// </summary>
    private bool TryRecordChord(int vk)
    {
        bool started;
        int primary;
        lock (_gate) { started = _active; primary = _vk; }
        if (!started || vk == primary) return false;

        string chordName = GestureButtons.FromVk(vk);
        if (chordName.Length == 0) return false;

        double extent;
        lock (_gate) extent = GestureMath.Extent(_points);
        if (extent < _host.Settings.GestureOptions.ActivationDistance) return false;

        lock (_gate) _recordChordVk = vk;
        GestureTrace.Write($"录制：记下组合键 {chordName}（主键 {GestureButtons.FromVk(primary)}，起笔距离 {extent:0}）");
        return true;
    }

    // ───────────────────── 松手后的组合键等待窗（v1.7.22） ─────────────────────

    /// <summary>
    /// 松手这一刻要不要挂组合键等待窗。纯函数，自检直接喂值 —— 规则只有三条：
    /// ① 候选里真有同形状的组合手势；② 命中的是一条笔画（角落/滚轮没有"第二颗键"的语义）；
    /// ③ 这一笔真的画开了（没成笔的点击不可能是组合手势）。
    /// </summary>
    internal static bool AwaitChordPlanned(bool hasChordTwin, MouseGesture? hit, double extent, double minMove)
        => hasChordTwin && hit is { Kind: "stroke" } && extent >= minMove;

    /// <summary>
    /// 这一笔有没有"同形状、带组合键"的另一条候选。
    ///
    /// 判据和 <see cref="TryChord"/> 一样走 <see cref="GestureEngine.Match"/>：
    /// 只要这一笔**认得出**某条组合手势（同一颗起手键 + 同一个作用目标 + 形状在阈值内），
    /// 就说明"用户可能还想补一下第二颗键"，值得等 ChordGraceMs。
    /// 通配（"*"）没有形状可比，但它的语义是"任何笔画 + 这颗键"，照样要等。
    /// </summary>
    private bool HasChordTwin(AppSettings settings, int vk, string app, List<GestureMath.Pt> points, GestureOptions opts)
    {
        var twins = Candidates(settings, vk, app, includeWheel: false, _specialDesktop, _specialTaskbar, includeChords: true)
            .Where(WaitChordFor)
            .ToList();
        if (twins.Count == 0) return false;
        if (twins.Any(g => g.IsWildcard)) return true;

        foreach (var g in twins) g.EnsurePattern();
        return GestureEngine.Match(twins, points, opts).Hit != null;
    }

    /// <summary>
    /// 这条组合手势值不值得让"普通那条"多等 300ms —— **只认用户明确勾过的**。
    ///
    /// 松手那一刻没人知道用户还会不会补第二颗键，等就必然多 0.3 秒延迟；
    /// 一条普通手势只要形状和某条组合手势像（比如「最大化 ↗」和「全屏 ↗+左键」），
    /// 就会平白变慢。所以默认不等，勾了 <see cref="MouseGesture.WaitChordAfterRelease"/> 才等。
    /// </summary>
    internal static bool WaitChordFor(MouseGesture g)
        => g != null && g.Chord.Length > 0 && g.WaitChordAfterRelease;

    /// <summary>挂上等待窗：普通那条先记着不执行，<see cref="ChordGraceMs"/> 内没下文就执行它。</summary>
    private void ArmChordWindow(MouseGesture plain, List<GestureMath.Pt> points, int vk,
        string app, double px, double py, double score)
    {
        lock (_chordGate)
        {
            _pendingChordPlain = plain;
            _pendingChordPoints = new List<GestureMath.Pt>(points);
            _pendingChordVk = vk;
            _pendingChordApp = app;
            _pendingChordX = px;
            _pendingChordY = py;
            _pendingChordScore = score;
            _pendingChordUntil = Environment.TickCount64 + ChordGraceMs;
        }

        /* 这一屏先留着：轨迹还在，用户看得见自己刚画的那一笔，也知道
         * "这一下点完才会执行"。不加这句，看门狗会按"没在跟踪"把它提前收掉。 */
        HoldOverlay(ChordGraceMs + OverlayHoldGraceMs);
        GestureTrace.Write($"组合等待：{plain.Title(ActionCatalogTitle(plain))} 松手后等 {ChordGraceMs}ms 看有没有第二颗键");
        StartChordWait();
    }

    private void StartChordWait()
    {
        Ui(() =>
        {
            _chordWait ??= new DispatcherTimer(DispatcherPriority.Background);
            _chordWait.Stop();
            _chordWait.Interval = TimeSpan.FromMilliseconds(30);
            _chordWait.Tick -= OnChordWaitTick;
            _chordWait.Tick += OnChordWaitTick;
            _chordWait.Start();
        });
    }

    private void OnChordWaitTick(object? sender, EventArgs e)
    {
        MouseGesture? plain;
        long until;
        lock (_chordGate) { plain = _pendingChordPlain; until = _pendingChordUntil; }
        if (plain == null) { try { _chordWait?.Stop(); } catch { } return; }
        if (Environment.TickCount64 < until) return;
        FirePendingPlain("等待窗到点");
    }

    /// <summary>等待窗里的第二颗键：对上了就执行组合手势并吞掉这一下；对不上就放行。</summary>
    private bool TryPendingChord(int vk)
    {
        MouseGesture? plain;
        List<GestureMath.Pt> points;
        int primary;
        string app;
        long until;
        lock (_chordGate)
        {
            plain = _pendingChordPlain;
            points = _pendingChordPoints ?? new List<GestureMath.Pt>();
            primary = _pendingChordVk;
            app = _pendingChordApp;
            until = _pendingChordUntil;
        }
        if (plain == null) return false;

        if (Environment.TickCount64 > until)
        {
            FirePendingPlain("等待窗已过");
            return false;
        }

        string chordName = GestureButtons.FromVk(vk);
        /* 同键再按一下（新手势起手）或者根本不是鼠标键：这一下和组合无关。 */
        if (chordName.Length == 0 || vk == primary)
        {
            FirePendingPlain("按的不是第二颗键");
            return false;
        }

        var settings = Settings();
        var opts = settings.GestureOptions;
        var chordCandidates = Candidates(settings, primary, app, includeWheel: false, _specialDesktop, _specialTaskbar, includeChords: true)
            .Where(g => string.Equals(g.Chord, chordName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        MouseGesture? hit = null;
        if (chordCandidates.Count > 0)
        {
            foreach (var g in chordCandidates) g.EnsurePattern();
            var shaped = chordCandidates.Where(g => !g.IsWildcard).ToList();
            hit = shaped.Count > 0 ? GestureEngine.Match(shaped, points, opts).Hit : null;
            hit ??= chordCandidates.FirstOrDefault(g => g.IsWildcard);
        }

        if (hit == null)
        {
            /* 这一下不是组合手势的第二键：把普通那条照常执行掉，点击原样交给系统。 */
            FirePendingPlain("第二颗键没有对应的组合手势");
            return false;
        }

        lock (_chordGate)
        {
            _pendingChordPlain = null;
            _pendingChordPoints = new List<GestureMath.Pt>();
            _pendingChordUntil = 0;
        }
        try { _chordWait?.Stop(); } catch { }
        /* 这颗"第二键"的按下吞了，抬起也必须吞 —— 否则前台会收到一个没有按下的 MouseUp。 */
        lock (_gate) _chordSwallow = vk;

        var (cx, cy) = CursorPos();
        Execute(hit, cx, cy);
        SettleOverlay(hit, cx, cy);
        CoreLog.Info($"组合手势命中（松手后补键）：{hit.Title(ActionCatalogTitle(hit))}");
        GestureTrace.Write($"组合等待：接住第二颗键 {chordName} → {hit.Title(ActionCatalogTitle(hit))}");
        return true;
    }

    /// <summary>把等待窗里挂着的那条普通手势执行掉（等待窗到点、或被下一颗键打断）。</summary>
    private void FirePendingPlain(string reason)
    {
        MouseGesture? plain;
        double px, py, score;
        lock (_chordGate)
        {
            plain = _pendingChordPlain;
            px = _pendingChordX;
            py = _pendingChordY;
            score = _pendingChordScore;
            _pendingChordPlain = null;
            _pendingChordPoints = new List<GestureMath.Pt>();
            _pendingChordUntil = 0;
        }
        try { _chordWait?.Stop(); } catch { }
        if (plain == null) return;

        GestureTrace.Write($"组合等待：{reason} → 执行 {plain.Title(ActionCatalogTitle(plain))}");
        FinishHit(plain, px, py, score);
    }

    /// <summary>丢掉等待窗（挂起/禁用/新手势接手）：不执行、不补发。</summary>
    private void DropPendingChord()
    {
        lock (_chordGate)
        {
            _pendingChordPlain = null;
            _pendingChordPoints = new List<GestureMath.Pt>();
            _pendingChordUntil = 0;
        }
        try { _chordWait?.Stop(); } catch { }
    }

    private bool HandleRecordButton(int vk, bool down)
    {
        if (down)
        {
            /* 第二颗键 = 组合键：吞掉它，绝不重置这一笔（见 TryRecordChord）。 */
            if (TryRecordChord(vk)) return true;

            var (px, py) = CursorPos();
            lock (_gate)
            {
                _active = true;
                _vk = vk;
                _recordChordVk = 0;
                _points.Clear();
                _start = new GestureMath.Pt(px, py);
                _last = _start;
                _points.Add(_start);
                /* 采样环从"此刻"开始算：按下之前攒的点不属于这一笔（见 _moveRing）。 */
                _moveRead = Volatile.Read(ref _moveWrite);
                _startGateCrossed = false;
                _lastPushX = (int)px;
                _lastPushY = (int)py;   // G4：补点的起点基准
                var recordOpts = _host.Settings.GestureOptions;
                _tracker = new GesturePattern.Tracker(recordOpts.ActivationDistance, recordOpts.TurnTolerance, recordOpts.MaxTurnDistance);
                _tracker.Start(px, py);
            }
            var opts = _host.Settings.GestureOptions;
            BeginStrokeVisual();
            Ui(() =>
            {
                var host = EnsureOverlayHost();
                host.Begin(opts, GestureButtons.FromVk(vk));
                host.ShowPassive();
                host.AddPoint(px, py);
                StartPoll(opts);
            });
            return true;
        }

        lock (_gate)
        {
            /* 组合键自己的抬起也吞掉：只吞按下会让前台收到一个没有按下的 MouseUp。 */
            if (vk == _recordChordVk) return true;   // 只吞；清空要等 Finish 把 Chord 写进手势之后
            if (!_active || vk != _vk) return false;
        }
        Finish(execute: false);
        return true;
    }

    private bool OnWheel(int direction, bool injected, bool horizontal)
    {
        if (Suspended) return false;
        if (injected) return false;

        /* 触发键按着的时候滚轮也归按住拖拽（它拿滚轮调透明度之类），
         * 不在这里起"滚轮手势"。 */
        if (HoldDragHoldsTrigger())
        {
            if (IsTracking) ResetActive();
            return false;
        }

        /* 全屏程序里不接管（出厂关）：看视频 / 玩游戏 / 浏览器 F11 时，
         * 画一笔就把桌面动作甩出来太容易误触。 */
        if (FullscreenBlocksGestures())
        {
            if (IsTracking) ResetActive();
            return false;
        }

        var settings = _host.Settings;
        if (settings.GestureOptions is not { Enabled: true })
        {
            if (IsTracking) ResetActive();
            return false;
        }

        int wheel = horizontal ? (direction > 0 ? 2 : -2) : (direction > 0 ? -1 : 1);
        var (cx, cy) = CursorPos();
        var (app, wheelTarget) = ResolveTarget(settings.GestureOptions);
        if (IsTargetDisabled(app))
        {
            if (IsTracking) ResetActive();
            return false;
        }

        bool active;
        int vk;
        string activeApp;
        lock (_gate)
        {
            active = _active;
            vk = _vk;
            activeApp = _appPath;
        }

        if (active)
        {
            /* 多步手势里的「滚一下」：记一步就够，这一下滚轮不当作动作执行。 */
            if (_multiExpected)
            {
                lock (_gate)
                {
                    if (_stepsDrawn.Count < GestureStep.MaxSteps)
                        _stepsDrawn.Add(new GestureStep { Kind = "scroll", Wheel = wheel });
                    _segStart = _points.Count;
                }
                return true;
            }

            var hit = settings.Gestures.FirstOrDefault(g =>
                g.Enabled && g.Kind == "wheel" && g.Wheel == wheel &&
                GestureButtons.ToVk(g.Button) == vk && AppMatches(g, activeApp, settings.GestureOptions, _specialDesktop, _specialTaskbar));

            if (hit == null) return false;

            Execute(hit, cx, cy);
            Finish(execute: false, keepOverlayFor: hit.HideLabel ? null : hit.Title(ActionCatalogTitle(hit)));
            return true;
        }

        /* "角落 + 滚轮"本来就不用按任何键：把手贴到屏幕角上拨一下滚轮。
           WGestures 里音量/亮度那几条就是这个形状，导入后 Button 留空，
           所以这里单独给"没按住键"的情况开一条路。

           边角用**同一套** WG2 判定（<see cref="Wg2EdgeTrack"/>）：
           在角上就是角（不按"先看边"的顺序抢），在纯边上才算边 ——
           以前这里用固定的 CornerSize/EdgeSize 两个同心带，角上永远是"边"先命中。 */
        int zone = SampleEdgeZone(cx, cy, allowFire: false);
        int corner = Wg2EdgeTrack.MaskCorner(zone);
        if (corner != 0)
        {
            var cornerHit = settings.Gestures.FirstOrDefault(g =>
                g.Enabled && g.Kind == "wheel" && g.Wheel == wheel &&
                string.IsNullOrWhiteSpace(g.Button) &&
                (g.Corner == 0 || g.Corner == corner) &&
                AppMatches(g, app, settings.GestureOptions, _specialDesktop, _specialTaskbar));

            if (cornerHit != null)
            {
                SetActionTarget(wheelTarget);
                Execute(cornerHit, cx, cy);
                ShowLabelOnly(cornerHit, cx, cy);
                return true;
            }
        }

        /* 贴边滚轮（WGestures 的 ScreenEdge 玩法）：指针在屏幕最上沿时
         * 滚轮调音量、最下沿调亮度。
         *
         * 贴着哪条边同样由 WG2 的判定给（6px 进、16px 离开、离角 100px 以里不算边）——
         * 以前这里是 3px 的死带子，稍微往里一点点就"不贴边"了。 */
        int edge = Wg2EdgeTrack.MaskEdge(zone);
        if (edge != 0)
        {
            var edgeHit = settings.Gestures.FirstOrDefault(g =>
                g.Enabled && g.Kind == "edgewheel" && g.Edge == edge && g.Wheel == wheel &&
                AppMatches(g, app, settings.GestureOptions, _specialDesktop, _specialTaskbar));

            if (edgeHit != null)
            {
                SetActionTarget(wheelTarget);
                Execute(edgeHit, cx, cy);
                ShowLabelOnly(edgeHit, cx, cy);
                return true;
            }
        }

        /* 按住某颗鼠标键再滚：按下没有被吞（上面 OnButton 不再为纯滚轮手势
         * 开轨迹），所以这里直接看物理键状态，不依赖 _active。 */
        foreach (int buttonVk in MouseButtonVks)
        {
            if (!InputSender.IsPhysicallyDown(buttonVk)) continue;

            var held = settings.Gestures.FirstOrDefault(g =>
                g.Enabled && g.Kind == "wheel" && g.Wheel == wheel &&
                GestureButtons.ToVk(g.Button) == buttonVk && AppMatches(g, app, settings.GestureOptions, _specialDesktop, _specialTaskbar));

            if (held == null) continue;

            SetActionTarget(wheelTarget);
            Execute(held, cx, cy);
            ShowLabelOnly(held, cx, cy);
            return true;
        }

        return false;
    }

    private static readonly int[] MouseButtonVks =
    {
        0x01, 0x02, 0x04, 0x05, 0x06
    };

    /// <summary>把这一笔的目标窗口记下来；<see cref="IntPtr.Zero"/> = 就用当前焦点窗口。</summary>
    private void SetActionTarget(IntPtr target)
    {
        lock (_gate) _targetWindow = target;
    }

    /// <summary>这一笔不切窗口，动作发给当前前台窗口。</summary>
    private void ClearActionTarget() => SetActionTarget(IntPtr.Zero);

    private void StartHotWatch()
    {
        try
        {
            /* 主力是钩子的移动事件，这条 60ms 只是兜底（见 OnHotWatch）。
             * 保留它是因为指"指针停着不动"和"钩子没挂上"这两种情况仍然要判。 */
            _hotWatch ??= new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(60)
            };
            _hotWatch.Tick -= OnHotWatch;
            _hotWatch.Tick += OnHotWatch;
            _hotWatch.Start();
            RearmEdgeTrack();
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "启动热角检测"); }
    }

    /// <summary>
    /// 重新注册「鼠标手势总开关」热键。设置为空就只注销，不报错。
    /// 由设置页在录制完快捷键后调用，也在 Attach 时调用一次。
    /// </summary>
    public void ApplyHotkey()
    {
        try
        {
            if (!Application.Current.Dispatcher.CheckAccess())
            {
                Application.Current.Dispatcher.BeginInvoke(new Action(ApplyHotkey));
                return;
            }

            _hotkeySource ??= CreateHotkeySource();
            if (_hotkeySource == null) return;

            UnregisterHotKey(_hotkeySource.Handle, ToggleHotkeyId);

            /* 全局暂停时不占热键；恢复到 Enabled 时 ApplyHotkey 会再注册回来。 */
            if (_suspended) return;

            string combo = Settings().GestureOptions.ToggleHotkey ?? "";
            var parsed = ParseHotkey(combo);
            if (parsed == null) return;

            if (!RegisterHotKey(_hotkeySource.Handle, ToggleHotkeyId,
                    parsed.Value.Mods | MOD_NOREPEAT, (uint)parsed.Value.Vk))
                CoreLog.Warn($"注册鼠标手势开关热键失败：{combo}");
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "注册鼠标手势开关热键"); }
    }

    private HwndSource? CreateHotkeySource()
    {
        try
        {
            var parameters = new HwndSourceParameters("InputPlusGestureHotkey")
            {
                Width = 0,
                Height = 0,
                WindowStyle = 0,
            };
            var source = new HwndSource(parameters);
            source.AddHook(HotkeyWndProc);
            return source;
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "创建手势热键窗口");
            return null;
        }
    }

    private IntPtr HotkeyWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == ToggleHotkeyId)
        {
            ToggleGestures();
            handled = true;
        }
        return IntPtr.Zero;
    }

    private void ToggleGestures()
    {
        var options = Settings().GestureOptions;
        options.Enabled = !options.Enabled;
        if (!options.Enabled) ResetActive();
        _host.SaveSettings();
        _host.Notify(options.Enabled ? Loc.T("鼠标手势已开启") : Loc.T("鼠标手势已关闭"));
        CoreLog.Info($"鼠标手势总开关：{(options.Enabled ? "开" : "关")}");
    }

    private static (uint Mods, int Vk)? ParseHotkey(string? combo)
    {
        if (string.IsNullOrWhiteSpace(combo)) return null;
        uint mods = 0;
        int vk = 0;
        foreach (string raw in combo.Split('+', StringSplitOptions.RemoveEmptyEntries))
        {
            string part = raw.Trim();
            switch (part.ToLowerInvariant())
            {
                case "ctrl":
                case "control":
                    mods |= MOD_CONTROL;
                    continue;
                case "shift":
                    mods |= MOD_SHIFT;
                    continue;
                case "alt":
                case "menu":
                    mods |= MOD_ALT;
                    continue;
                case "win":
                case "windows":
                case "lwin":
                    mods |= MOD_WIN;
                    continue;
            }
            int? parsed = KeyName.VkOf(part);
            if (parsed == null || parsed.Value == 0) return null;
            vk = parsed.Value;
        }
        return vk == 0 ? null : (mods, vk);
    }

    /// <summary>
    /// 60ms 兜底采样。
    ///
    /// 主力是鼠标钩子的移动事件（<see cref="OnMouseMoveSample"/>），这一条只管：
    ///   · 指针停着不动时的继续判定（WG2 也只在有事件时判，这里只是保险）；
    ///   · 钩子还没挂上、或被别的程序挤掉时退化到轮询；
    ///   · 挂起恢复后重新"上膛"。
    ///
    /// 因为触发判据是"边/角状态发生变化"，和移动事件重复采样**不会**重复触发。
    /// </summary>
    private void OnHotWatch(object? sender, EventArgs e)
    {
        try
        {
            /* ★ 2026-12-08（开机自启现场）：锁屏 / 登录界面 / UAC 安全桌面期间**不判边角**。
             *
             * 这一段以前无条件跑：开机自启比解锁早一分钟，`GetCursorPos` 读不到输入桌面上的
             * 光标（回落 (0,0) = 左上角），于是 08:34:55 凭空触发「上一个应用」；
             * 动作在安全桌面上注入必然失败（错误 5），熔断按批次连升 5 档到 300 秒，
             * 解锁（08:35:49）之后一直哑到 08:40:48 —— 用户的原话就是
             * "开机自启之后功能失效，退出重开才好"。平滑滚动 08:40:49 才第一次接管，一秒不差。
             *
             * 这里还要顺手复位边角状态：解锁后从"什么都没进"重新上膛，
             * 免得指针真的停在角上时解锁那一刻直接执行一次动作。 */
            if (!InputPlus.Core.Input.InputDesktop.IsAvailable)
            {
                if (_edgePrimed) RearmEdgeTrack();
                return;
            }

            if (!TryCursorPos(out double px, out double py)) return;
            SampleEdgeZone(px, py, allowFire: true);
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "边角手势采样"); }

        try { WatchInputHealth(); }
        catch (Exception ex) { CoreLog.Swallow(ex, "输入体检"); }
    }

    /* ── 输入体检（v1.7.46）───────────────────────────────────────────
     *
     * 现场（用户原话）：「点『打开文件位置』之后就直接卡住，主要体现在**鼠标左右键失效**，
     * 过一会儿自己又好」。两个机器层原因，都只能靠自愈，不能靠"别触发"：
     *
     *   ① 低级钩子回调一旦被拖过 LowLevelHooksTimeout（默认 300ms），系统**静默摘掉**钩子 ——
     *      此后鼠标事件根本不会到我们手里。键盘钩子早就有这道体检（"10 秒没收到任何按键"），
     *      鼠标钩子一直没有：被摘了只能等用户重启。这里补上：**光标在动、钩子却 0 个事件**
     *      就重装。
     *   ② 曾经的"键卡住"自愈（`HealStuckButton`，每 800ms 查一次 `GetAsyncKeyState`）
     *      **已经在 v1.7.101 整段删掉** —— 它的判据根本不成立，见下面那段说明。
     */
    private long _mouseHealthAt;
    private long _mouseHealthEvents;
    private int _mouseHealthX;
    private int _mouseHealthY;

    private void WatchInputHealth()
    {
        long now = Environment.TickCount64;

        if (now - _mouseHealthAt < 1000) return;
        _mouseHealthAt = now;

        KeyboardHook? hook = _gestureHook;
        if (hook == null || !hook.MouseHookInstalled) return;

        long events = hook.MouseEventCount;
        if (!NativeMethods.GetCursorPos(out NativeMethods.POINT p)) return;

        if (_mouseHealthEvents == 0)
        {
            _mouseHealthEvents = events;
            _mouseHealthX = p.X;
            _mouseHealthY = p.Y;
            return;
        }

        int moved = Math.Abs(p.X - _mouseHealthX) + Math.Abs(p.Y - _mouseHealthY);
        long delta = events - _mouseHealthEvents;
        _mouseHealthEvents = events;
        _mouseHealthX = p.X;
        _mouseHealthY = p.Y;

        if (moved >= 12 && delta == 0)
        {
            CoreLog.Warn($"[手势] 鼠标钩子 1 秒 0 个事件、光标动了 {moved}px → 判定被系统摘掉，正在重装");
            try { hook.Restart(); }
            catch (Exception ex) { CoreLog.Swallow(ex, "鼠标钩子重装"); }
            _mouseHealthEvents = hook.MouseEventCount;
        }
    }

    /* ── 为什么这里**不再**有「系统已经松开、引擎还记着按着」的 800ms 自愈（v1.7.101）──
     *
     * 原来那段是 `HealStuckButton`：每 800ms 查一次 `GetAsyncKeyState(vk)`，
     * 只要查到"没按下"就 `ResetActive()` + 补发一次点击。它的前提是
     * "系统能看见这颗键的按下"，而**起手那一下的按下正是被我们吞掉的**
     * （`OnButton` 末尾"按下必须吞掉"）—— 系统队列里从来没有这次按下，
     * `GetAsyncKeyState` 对这一整笔永远返回 0。
     *
     * 于是它变成了"每一笔手势画到第 800ms 就被收掉"。用户 2026-12-04 的现场
     * （<c>%TEMP%\inputplus-gesture.log</c>，连着两笔，都是 Begin 之后 831ms / 941ms）：
     *
     *   20:50:49.602  ClearTrail caller=Begin
     *   20:50:50.433  ResetActive tracking=True activeSince=49635734 lastMove=49636218 points=286
     *   20:50:50.434  hide delay=0 tracking=False epoch=51 immediateHold=0
     *
     * 同一份日志里这种 `ResetActive tracking=True` 有 15 次，从 Begin 到它恒为
     * 830~1040ms（= `_stuckSince` 的 800ms 加一拍轮询抖动），与笔画长短、画法无关
     * —— 用户看到的就是"手还按着，轨迹自己没了"。同一个缺陷还有两处连带伤害：
     *   · `_swallowUpVk` 那一支同样被它清掉 → "立即执行后等松手"的保护被拆
     *     （日志里 `ResetActive tracking=False ... immediateHold=2` 那一行）；
     *   · 每次误判都 `QueueReplayTap` 注入一次点击 —— 按住不放反而会凭空点一下。
     *
     * 现在"抬起丢了"只由两条既有机制兜底，口径统一：
     *   · 停手满 8 秒 → <see cref="ExpireStrokeOnHold"/>（变灰 + 提示 + 再收，用户要求的时序）；
     *   · 同一颗键再次按下（鼠标键没有自动重复）→ `OnButton` 里直接复位重来；
     *   · 钩子真的被摘掉 → 上面 ① 的 `MouseEventCount` 体检重装。
     *
     * ⚠ 以后要判"这颗键还按着吗"，**不许**再用 `GetAsyncKeyState`：
     * 对任何被我们吞掉按下的键它都只会说"没按下"（同一条教训见 `OnPoll` 里那段长注释）。
     */

    /// <summary>
    /// 鼠标钩子线程：记下最新位置，把"判定"折成一次界面线程上的采样。
    ///
    /// 为什么不在钩子里直接判：要读设置、要执行动作（UI 覆盖层），全是界面线程的事；
    /// 而钩子回调里多做一百微秒都会让鼠标发飘。这里只做两次写入 + 一次 BeginInvoke，
    /// 并且用 <see cref="_edgeSamplePending"/> 把连发的高频移动**折成一次** ——
    /// 一帧之内的十几次移动结果都一样（判定看的是"现在在哪"）。
    ///
    /// ★ 2026-12-03：**正在画手势时，这里还会把每一个移动点写进环形缓冲**
    /// （见 <see cref="_moveRing"/>）。边缘判定可以"只看现在在哪"，笔画采样不行 ——
    /// 采样点丢一个，形状就变一点，而那正是"手快一点就认不出来"的来源。
    /// </summary>
    private void OnMouseMoveSample(int x, int y)
    {
        try
        {
            /* 笔画采样：钩子每来一个移动点就记一个（O(1)，无锁，见 _moveRing）。
             * 不加这个判断的话，空闲时也在空转着写 —— 移动事件是整机最高频的事件之一。
             * G4：跳得远的时候先问一次系统缓冲，把被合并掉的中间点补回来。 */
            if (Volatile.Read(ref _active)) BackfillAndPush(x, y);

            Volatile.Write(ref _edgeSampleX, x);
            Volatile.Write(ref _edgeSampleY, y);
            if (Interlocked.Exchange(ref _edgeSamplePending, 1) != 0) return;

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.HasShutdownStarted)
            {
                Volatile.Write(ref _edgeSamplePending, 0);
                return;
            }

            dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                Volatile.Write(ref _edgeSamplePending, 0);
                try
                {
                    SampleEdgeZone(Volatile.Read(ref _edgeSampleX), Volatile.Read(ref _edgeSampleY), allowFire: true);
                }
                catch (Exception ex) { CoreLog.Swallow(ex, "边角手势采样"); }
            }));
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "边角手势采样排队"); }
    }

    /* ── 笔画采样环（2026-12-03）────────────────────────────────────────
     *
     * 现场症状：**画得快一点，同一笔手势时灵时不灵**；慢慢画反而稳。
     *
     * 根因是采点方式：轨迹点一直由 8ms 的 `DispatcherTimer`（<see cref="OnPoll"/>）
     * 主动去问 `GetCursorPos`。三条损失叠在一起：
     *   ① 定时器在**界面线程**上，而且优先级是 Render —— 设置页重排、Qbar 出图、
     *      覆盖层重绘都会把它挤后；实测卡一下就是 40~120ms，手快时这一段里
     *      指针已经走过 200~500px，整段形状直接被跳过；
     *   ② 定时器只会晚不会早，系统一忙，8ms 变成 30ms 是常态，采样点密度掉到 1/4；
     *   ③ 一旦掉点，一笔里剩下的点数变少，`(s, θ)` 曲线被拉直 ——
     *      引擎那边按弧长积分算出来的距离就对不上模板，判未识别。
     *
     * 对照 WGestures 2：它的点**全部来自鼠标钩子的移动事件**（A/D.cs:207 入队、
     * 引擎线程消费），并且用 `GetMouseMovePointsEx` 把驱动攒下的历史点补回来
     * （A/D.cs:169-186，一次最多 64 点）。钩子事件是"每动一下就来一次"，
     * 不依赖任何定时器，所以它没有这个问题。
     *
     * 这里做同一件事，但更省：钩子回调里只把 (x, y) 写进一个定长环，
     * 界面线程每拍把"上一次消费之后新来的"全部按顺序取走。定长环 + 单生产者，
     * 不需要锁（钩子回调里加锁就是自找 LowLevelHooksTimeout）。
     */
    private const int MoveRingCap = 2048;          // 必须是 2 的幂

    private readonly int[] _moveRing = new int[MoveRingCap * 2];
    /// <summary>已写入的采样点数（只有钩子线程写，单调递增）。</summary>
    private int _moveWrite;
    /// <summary>已消费到的序号（只有界面线程写）。</summary>
    private int _moveRead;

    /// <summary>钩子线程：记一个移动点。单生产者，写完再发布序号。</summary>
    private void PushMoveSample(int x, int y)
    {
        int w = _moveWrite;
        int at = (w & (MoveRingCap - 1)) * 2;
        _moveRing[at] = x;
        _moveRing[at + 1] = y;
        /* 发布。Release 写 + 读侧的 Acquire 读，保证对面看到序号时数据已经写好。
         * 用 Volatile 而不是 Interlocked：生产者只有一个（钩子线程），
         * Interlocked 在这条每毫秒都要跑好几次的路径上是白花。 */
        Volatile.Write(ref _moveWrite, w + 1);
    }

    /* ── G4：把系统攒下的、被驱动合并掉的轨迹点补回来（2026-12-03）─────────
     *
     * 对照 WGestures 2：`A/D.cs:169-186` 在钩子回调里调 `GetMouseMovePointsEx`，
     * 一次取最多 64 点（`A_f8` 缓冲、`F.A(..., 64)` 是请求条数）。它解决的是：
     * 1000Hz 鼠标在系统里被合并成一次 `WM_MOUSEMOVE` 时，钩子只能看到
     * "起点→终点"一跳，中间那些点从来没出现过。
     *
     * **v1.7.124 照上游补了三条判据**（其余两处差异是有意的，见下）：
     *   ① `dwExtraInfo == IntPtr.Zero`（上游 `:176` 的 `mOUSEMOVEPOINT.dwExtraInfo == IntPtr.Zero`）
     *      —— 只收真实硬件动出来的点，`SendInput` 注入的移动不算用户画的；
     *   ② 请求条数 64（上游同值）；
     *   ③ **锚点匹配**（上游 `:181-185`）：先在缓冲里找到"当前这一跳"在哪个位置，
     *      只收比它**更老**的点。以前我们默认"缓冲第 0 个就是当前点"直接跳过，
     *      系统一旦多推了一两个点进来，就会把"未来"的点当成"这一跳之间"的点塞进轨迹，
     *      形状被拧一下 —— 这正是"偶尔一笔认不出"的来源之一。
     *
     * 有意不跟上游的两处：
     *   · 触发条件：上游在**一笔的第一次移动**时问一次；我们在一跳 > 80px 且
     *     距上次 > 50ms 时问。因为我们的采样环（`_moveRing`）已经把起笔那段全覆盖了，
     *     照上游只在起笔问，等于对"一笔中间的合并跳"完全不补；
     *   · 32px 栅格：上游要求相邻补点至少隔 32px 才收。我们的引擎按弧长积分算 `(s, θ)`，
     *     32px 的栅格会把快甩的弧度拉直。所以这里只保留"落在这一跳直线上"这条判据
     *     （`|prev→p| + |p→cur| <= |prev→cur| * 1.15 + 8`），它挡的是**别的**东西：
     *     系统缓冲里属于上一段轨迹的点。 */
    private const int BackfillCap = 64;
    private int _lastPushX, _lastPushY;
    private long _lastBackfillAt;
    private readonly NativeMethods.MOUSEMOVEPOINT[] _backfillBuf = new NativeMethods.MOUSEMOVEPOINT[BackfillCap];

    private void BackfillAndPush(int x, int y)
    {
        int px = _lastPushX, py = _lastPushY;
        int dx = x - px, dy = y - py;
        long jump2 = (long)dx * dx + (long)dy * dy;

        /* 只在"跳得远 + 距上次补点过了 50ms"时才问系统。 */
        if (jump2 > 80L * 80L && Environment.TickCount64 - _lastBackfillAt > 50)
        {
            _lastBackfillAt = Environment.TickCount64;
            TryBackfill(px, py, x, y);
        }

        PushMoveSample(x, y);
        _lastPushX = x;
        _lastPushY = y;
    }

    private void TryBackfill(int px, int py, int x, int y)
    {
        try
        {
            var seed = new NativeMethods.MOUSEMOVEPOINT { X = x, Y = y, Time = 0, ExtraInfo = IntPtr.Zero };
            int n = NativeMethods.GetMouseMovePointsEx(
                (uint)Marshal.SizeOf<NativeMethods.MOUSEMOVEPOINT>(),
                ref seed, _backfillBuf, _backfillBuf.Length,
                NativeMethods.GMMP_USE_DISPLAY_POINTS);
            if (n <= 1) return;

            foreach (var p in SelectBackfill(_backfillBuf, n, px, py, x, y))
                PushMoveSample(p.X, p.Y);
        }
        catch { /* 补点是纯增益，取不到就当没这回事 */ }
    }

    /// <summary>
    /// 自检用：拿真 API 走一遍补点的取点路径（取不到就返回 0），不改任何运行状态。
    /// `GetMouseMovePointsEx` 在无输入时返回 1 或 0，两条都安全 —— 这里只验"不抛"。
    /// </summary>
    internal static int BackfillProbeForTest(int px, int py, int x, int y)
    {
        try
        {
            var seed = new NativeMethods.MOUSEMOVEPOINT { X = x, Y = y, Time = 0, ExtraInfo = IntPtr.Zero };
            var buf = new NativeMethods.MOUSEMOVEPOINT[BackfillCap];
            int n = NativeMethods.GetMouseMovePointsEx(
                (uint)Marshal.SizeOf<NativeMethods.MOUSEMOVEPOINT>(),
                ref seed, buf, buf.Length,
                NativeMethods.GMMP_USE_DISPLAY_POINTS);
            if (n <= 1) return 0;
            return SelectBackfill(buf, Math.Min(n, buf.Length), px, py, x, y).Count;
        }
        catch { return 0; }
    }

    /// <summary>
    /// 从 `GetMouseMovePointsEx` 的缓冲里挑出"这一跳之间"的点，**按时间从老到新**。
    ///
    /// 抽成纯函数是为了自检：这一段以前只有跑真鼠标才验得出来，改了三条判据
    /// 却一条断言都没有（"注入的点被收进来"和"未来点被收进来"两种错都是偶发的）。
    ///
    /// 缓冲是**倒序**：`[0]` 最新，`[n-1]` 最老。
    /// 步骤照上游 `A/D.cs:181-185`：
    /// <list type="number">
    /// <item>先找锚点 = 与当前这一跳坐标相同的那个（最新的一处）；找不到就一个都不收 ——
    ///       缓冲里没有当前点，说明这一跳和缓冲已经错位了，宁可不补；</item>
    /// <item>只收**比锚点更老**的点（下标更大），锚点自己已经在上一次 push 里进环了；</item>
    /// <item>只收 `ExtraInfo == 0` 的点（注入的移动不算用户画的）；</item>
    /// <item>只收落在 `prev→cur` 这条直线附近的点，且不和上一个点重合。</item>
    /// </list>
    /// </summary>
    internal static List<(int X, int Y)> SelectBackfill(
        NativeMethods.MOUSEMOVEPOINT[] buf, int n, int px, int py, int x, int y, int cap = BackfillCap)
    {
        var result = new List<(int X, int Y)>();
        if (buf == null || n <= 1) return result;

        int anchor = -1;
        for (int i = 0; i < n; i++)
        {
            if (buf[i].X == x && buf[i].Y == y) { anchor = i; break; }
        }
        if (anchor < 0) return result;

        double total = Math.Sqrt((double)((long)(x - px) * (x - px) + (long)(y - py) * (y - py)));
        if (total <= 0) return result;

        /* 从最老的往新的走（下标 n-1 → anchor+1），补进环里就是时间顺序。 */
        for (int i = n - 1; i > anchor && result.Count < Math.Max(0, cap); i--)
        {
            if (buf[i].ExtraInfo != IntPtr.Zero) continue;    // 注入的点：不收
            int bx = buf[i].X, by = buf[i].Y;
            double a = Math.Sqrt((double)((long)(bx - px) * (bx - px) + (long)(by - py) * (by - py)));
            double b = Math.Sqrt((double)((long)(x - bx) * (x - bx) + (long)(y - by) * (y - by)));
            if (a + b > total * 1.15 + 8) continue;           // 不在这一跳上：丢掉
            if (a < 3) continue;                              // 和上一个点重合：丢掉
            result.Add((bx, by));
        }
        return result;
    }

    /// <summary>
    /// 界面线程：把钩子记下的新采样点按顺序并进轨迹。
    ///
    /// <paramref name="last"/> 是"上一次接受的最后一个点"，2px 门槛和它比 ——
    /// 与轮询那条路的门限完全一致，所以有钩子时和没钩子时形状口径不会变。
    /// 落后超过一整圈就只取最近一圈：那时候旧点已经不在用户刚才那条线上了。
    /// </summary>
    private int DrainMoveSamples(List<GestureMath.Pt> into, ref GestureMath.Pt last)
    {
        int w = Volatile.Read(ref _moveWrite);
        int read = _moveRead;
        /* 落后超过一整圈就只取最近一圈。
         * 这里用 Cap-1 而不是 Cap：正好落后一整圈时，"最老那一格"和
         * "钩子下一次要写的那一格"是同一个槽位，读它就有机会读到半新半旧的
         * (x,y)（x 是新的、y 还是旧的）。少读一格就没有这个窗口，代价可以忽略。 */
        if (w - read > MoveRingCap - 1) read = w - (MoveRingCap - 1);

        int added = 0;
        for (; read < w; read++)
        {
            int at = (read & (MoveRingCap - 1)) * 2;
            int x = _moveRing[at];
            int y = _moveRing[at + 1];
            double dx = x - last.X, dy = y - last.Y;
            if (dx * dx + dy * dy < 4) continue;   // 2px 一处
            last = new GestureMath.Pt(x, y);
            into.Add(last);
            added++;
            _tracker?.Move(x, y);
        }

        _moveRead = w;
        return added;
    }

    /// <summary>
    /// 采一次指针位置，更新边/角状态；**只有状态变了**才可能触发。
    ///
    /// 行为对齐 WG2 的 <c>B/E.cs</c>（<c>A(object, ref C)</c> 那一段）：
    /// 每来一次指针事件就 <c>O.A(rect, pos, out dist)</c>，然后比"这次"和"上次"的边角，
    /// 变了才算一次进入/离开；没变就什么都不做。
    /// </summary>
    /// <param name="allowFire">false = 只更新状态（滚轮路径只是要知道"现在在哪个边角"）。</param>
    /// <returns>当前所在的边/角掩码（0 = 不在任何边角上）。</returns>
    private int SampleEdgeZone(double px, double py, bool allowFire)
    {
        var settings = _host.Settings;
        var opts = settings.GestureOptions;

        int before = _edgeTrack.Current;
        int zone = UpdateEdgeZone(px, py);

        /* ★ v1.7.123：离开一个角时记下"时刻 + 那个角"（上游 `A/K.cs:494` 的
         * `A_f13 = (leaveTime, ec)`）。下一次按下鼠标时要用它（`:318`，见 BorrowCorner）。
         *
         * 位置有两条讲究：
         *   1. 在 `!allowFire` 之前 —— 滚轮那条路只是"读一下现在在哪"，但它照样会让
         *      `UpdateEdgeZone` 把状态推过去；放在后面的话，滚一下正好盖住"离开角"那一拍，
         *      借用就再也记不到（用户表现为"偶尔不借"）。
         *   2. 在 `TryFireCornerOnLeave` 之前 —— 那条路径会把这一笔结算掉，但
         *      "从角上滑出去、松手、100ms 内又按回来"是**下一笔**的事，照样要记得。 */
        if (zone != before
            && Wg2EdgeTrack.MaskCorner(before) != 0
            && Wg2EdgeTrack.MaskCorner(zone) != Wg2EdgeTrack.MaskCorner(before))
        {
            _cornerLeftAt = Environment.TickCount64;
            _cornerLeftMask = before;
        }

        if (!allowFire) return zone;

        /* 上膛：启动 / 挂起恢复后的第一次采样只记录状态。
         * 不然"指针本来就停在左上角"会在启动那一下直接执行"上一个应用"。 */
        if (!_edgePrimed)
        {
            _edgePrimed = true;
            return zone;
        }

        if (zone == before)
        {
            /* ★ v1.7.123：状态没变也**可能**要再走一步 —— 在同一条纯边上滑了 20px
             * 就算一步（上游 `B/E.cs:115-134` 的 `num2 = 20`，回调到 `A/K.cs:514`）。 */
            TryEdgeSlideStep(px, py, zone);
            return zone;                                     // 状态没变 → 不重复触发
        }

        /* 状态迁移写一行明文（和"热角触发"同一份轨迹）：这一条是排查
         * "沿边蹭一下连响 / 有时候不触发"的唯一证据 —— 到底哪一次采样
         * 把边角判成了什么，光看触发记录永远推不出来。 */
        GestureTrace.Write($"边角 {before}→{zone} 于 ({px:0},{py:0}) 距离={_edgeTrack.LastDistance:0.0}");


        /* ★ v1.7.120：离开角落就结算，**不用抬手**（用户第二类差别的后半）。
         * 必须放在 `zone == 0 → return` 之前：离开角时新状态就是 0，
         * 放在后面这条路径永远走不到 —— v1.7.116 只做到"认得出"，就差在这里。 */
        if (TryFireCornerOnLeave(px, py, before, zone, opts)) return zone;

        if (zone == 0) return zone;                          // 离开了 → 什么都不做

        /* 不参与的时候状态照常跟着走，但不触发：这样"拖窗口贴到角上"不会误触，
         * 松手后也不会因为迟到的补发再触发一次（要再触发得真的离开再进来）。 */
        if (opts is not { Enabled: true } || Suspended || IsRecording || IsTracking) return zone;

        int corner = Wg2EdgeTrack.MaskCorner(zone);
        if (corner == 0) return zone;                        // 纯边：悬停不动不做任何事（边只配滚轮）

        /* 进角那一瞬间按着鼠标键 = 正在拖窗口/选择：这一次不算。
         * WG2 的角触发本来就要求"按住键"，我们这条是**悬停**触发，反过来了 ——
         * 按着键时把指针甩到角上（把窗口拖去贴角）绝不该执行动作。 */
        if (AnyMouseButtonDown()) return zone;

        var (app, hotTarget) = ResolveTarget(opts);
        if (IsTargetDisabled(app)) return zone;

        var hit = settings.Gestures.FirstOrDefault(g =>
            g.Enabled && g.Kind == "hotcorner" &&
            (g.Corner == 0 || g.Corner == corner) &&
            AppMatches(g, app, settings.GestureOptions, _specialDesktop, _specialTaskbar));

        if (hit == null) return zone;

        /* 同一个角 400ms 内只触发一次：指针在角上"甩出去又回来"时，
         * 50ms 就能凑出一次"离开 + 重新进入"，同一个动作会连做两遍（见字段上的注释）。 */
        long nowMs = Environment.TickCount64;
        if (CornerFireSuppressed(nowMs, corner, _lastCornerFired, _lastCornerFireAt))
        {
            GestureTrace.Write($"热角连响被去抖：角 {corner}（距上次 {nowMs - _lastCornerFireAt}ms）");
            return zone;
        }
        _lastCornerFired = corner;
        _lastCornerFireAt = nowMs;

        SetActionTarget(hotTarget);
        CoreLog.Info($"热角触发：角 {corner}「{hit.Name}」→ {hit.Action}");
        GestureTrace.Write($"热角触发：角 {corner}「{hit.Name}」→ {hit.Action}");
        Execute(hit, px, py);
        ShowLabelOnly(hit, px, py);
        return zone;
    }

    /// <summary>
    /// 指针离开角落区域时**当场结算**那一笔角落手势（v1.7.120）。
    ///
    /// 用户原话：「角落/边缘手势要抬手才生效」。WG2 里不是这样 ——
    /// 指针一离开角落就把动作执行掉，手指还按着也照做。上游两处：
    ///   · <c>B/E.cs:74-92</c>：边角状态一变，回调 `leave(ec, pos, dist)`，
    ///     `dist` 是**离开那一刻**指针到最近边的距离；
    ///   · <c>A/K.cs:491-512</c>：`dist` 小于阈值才 `fire(true)`，否则只复位。
    ///
    /// 为什么阈值不能省（这是最容易抄错的一条）：`dist` 大 = 用户是**划出去**的，
    /// 那一笔属于笔画手势。只看"离开就执行"会把从角落起手的 ↓、↘ 全吃掉 ——
    /// 而 v1.7.116 刚把「角落 + 笔画」这类手势修好，两边正好会打架。
    ///
    /// 触发后这一笔立刻结束（`_active = false`）：松手既不再判一次，也不补发点击。
    /// </summary>
    private bool TryFireCornerOnLeave(double px, double py, int before, int zone, GestureOptions opts)
    {
        MouseGesture? armed;
        int vk;
        bool active, fired;
        lock (_gate)
        {
            armed = _cornerCandidate;
            vk = _vk;
            active = _active;
            fired = _cornerFired;
        }

        if (!CornerLeaveVerdict(before, zone, active, fired,
                hasCandidate: armed != null,
                hasSteps: armed?.HasSteps ?? false,
                mouseDown: AnyMouseButtonDown(),
                lastDistance: _edgeTrack.LastDistance,
                opts: opts, suspended: Suspended, recording: IsRecording))
            return false;

        lock (_gate)
        {
            /* 复核：判决与落地之间状态可能被抬起 / 超时抢先改掉 —— 与 ApplyImmediate 同一套写法。 */
            if (!_active || _cornerFired || _cornerCandidate == null) return false;
            _cornerFired = true;
            _cornerCandidate = null;
            _active = false;
            _tracker = null;
            _points.Clear();
            /* 抬起要吞：动作已经做了，再让前台收到一次没有按下的 MouseUp
             * 会被某些程序当成"拖拽结束"，窗口跟着跳。 */
            _swallowUpVk = vk;
            /* 中键那一笔也要在这里认掉：动作已经执行完，抬起时若还按"只点了一下"
             * 去判中键菜单，用户会看到"角落动作 + 菜单"同时发生。 */
            _middleTap = default;
        }
        _poll?.Stop();

        /* armed 是上面那个锁窗口里的快照，判决用它的非空性当 hasCandidate；走到这里
         * 它本来必非空（否则 CornerLeaveVerdict 就返回 false 了），但编译器看不到这层
         * 关系。显式判空：null = 这一笔没有可执行的角落手势，没什么可结算的，直接返回
         * （不 Stop 也没漏 —— _poll 已经停了，下一笔会重新起）。 */
        if (armed == null) return false;

        int wasCorner = Wg2EdgeTrack.MaskCorner(before);
        Execute(armed, px, py);
        SettleOverlay(armed, px, py, immediate: true);
        CoreLog.Info($"离开角落即执行：角 {wasCorner}「{armed.Title(ActionCatalogTitle(armed))}」"
                     + $"（距边 {_edgeTrack.LastDistance:0.0}px，未抬手）");
        GestureTrace.Write($"离开角落即执行：角 {wasCorner} 距边={_edgeTrack.LastDistance:0.0}");
        return true;
    }

    /// <summary>
    /// 「离开角就结算」的**全部判据**，纯函数（v1.7.120）。
    ///
    /// 抽出来是为了能自检：上面 <see cref="TryFireCornerOnLeave"/> 里那串 if
    /// 每一条都连着用户能感知的行为，而真跑起来要靠输入钩子，没法在自检里点鼠标。
    /// 这里的参数就是那串 if 的全部输入，一条不多一条不少。
    /// </summary>
    /// <param name="before">离开前那一拍的边角掩码。</param>
    /// <param name="zone">此刻的边角掩码。</param>
    /// <param name="active">是否有一笔正在进行（按着键）。</param>
    /// <param name="fired">这一笔是不是已经结算过了（结算过就只等抬手，不再重复执行）。</param>
    /// <param name="hasCandidate">按下那一刻是否找到了这个角上的角落手势。</param>
    /// <param name="hasSteps">那条手势是不是多步（多步的要靠停顿/按键往下走，不能在此结算）。</param>
    /// <param name="mouseDown">此刻是否真有一个鼠标键按着。</param>
    /// <param name="lastDistance">离开那一拍"到最近一条边的距离"（<see cref="Wg2EdgeTrack.LastDistance"/>）。</param>
    /// <param name="opts">手势选项（要 <c>Enabled</c>）。</param>
    /// <param name="suspended">手势被挂起（锁屏/演示/用户暂停）。</param>
    /// <param name="recording">正在录制新手势。</param>
    internal static bool CornerLeaveVerdict(
        int before, int zone, bool active, bool fired, bool hasCandidate, bool hasSteps,
        bool mouseDown, double lastDistance, GestureOptions opts, bool suspended, bool recording)
    {
        int wasCorner = Wg2EdgeTrack.MaskCorner(before);
        if (wasCorner == 0) return false;                             // 之前不在角里：没有可结算的
        if (Wg2EdgeTrack.MaskCorner(zone) == wasCorner) return false;  // 还在同一个角
        if (!active || fired || !hasCandidate) return false;
        if (opts is not { Enabled: true } || suspended || recording) return false;
        /* 必须是"按着键"的那一笔 —— 光把指针从角上移开（悬停）不归这里管，
         * 那是热角（Kind=hotcorner）的地盘，由热角分支处理。 */
        if (!mouseDown) return false;
        /* 多步角落手势不能在这里结算：它的后续步骤还要靠停顿/按键往下走。 */
        if (hasSteps) return false;
        /* 离开那一刻离边太远 = 用户是划出去的，那是笔画手势，不能抢。 */
        return lastDistance <= CornerLeaveFirePx;
    }

    // ───────────────── 沿边再走一步 / 落下时借用角落（v1.7.123） ─────────────────

    /// <summary>
    /// 「沿边再走一步」：在同一条**纯边**上滑了 20px 就算一步（v1.7.123）。
    ///
    /// 上游两段拼起来：
    ///   · <c>B/E.cs:115-134</c> —— 边角状态**没变**时也判一次：贴着的是一条纯边、
    ///     且沿边方向的位移超过 <c>num2 = 20</c>，就回调 <c>A_f4(edge, pos)</c>；
    ///   · <c>A/K.cs:514-537</c> —— 收到回调后看"离上一步多久"：
    ///     ≤250ms 只是往当前笔画里**补点**（`:531` 的 `A(P_1, P_0, true)`），
    ///     >250ms 且路径已经不止"一个角步"就把路径**退回只剩那个角**（`:521-525`）。
    ///
    /// 落到我们这边的两处差别（都不动屏幕）：
    ///   1. "补点"我们本来就在做 —— v1.7.118 起**每个点**都喂识别，比上游密，
    ///      所以 ≤250ms 那支没有额外动作；
    ///   2. "退回只剩角步"照做：<see cref="ResetStrokeToCornerLocked"/> 把这一笔的
    ///      识别路径收回到按下点，**绝不清屏幕轨迹**（v1.7.17 的教训：手还按着线没了）。
    ///
    /// ⚠ 只在"按着键 + 这一笔起手在角落 + 还没结算"时生效，与上游 `A_f12 == j.A`
    /// 那道闸一一对应。单笔角落手势在 v1.7.120 里离开角就结算了（`_cornerFired`），
    /// 走不到这里；真正会用到它的是**多步角落手势**（离开角不结算，见 CornerLeaveVerdict
    /// 的 `hasSteps`）。
    /// </summary>
    private void TryEdgeSlideStep(double px, double py, int zone)
    {
        if (!Wg2EdgeTrack.IsEdge(zone))
        {
            _edgeSlideRef = double.NaN;      // 不在纯边上：下一次进边重新取参考点
            return;
        }

        int edge = Wg2EdgeTrack.MaskEdge(zone);          // 1 上 / 2 右 / 3 下 / 4 左
        double along = edge is 1 or 3 ? px : py;         // 上下边看 x，左右边看 y
        if (double.IsNaN(_edgeSlideRef))
        {
            _edgeSlideRef = along;                       // 刚进这条边：这是参考点
            return;
        }

        if (Math.Abs(along - _edgeSlideRef) < EdgeStepPx) return;   // 不足 20px：不算一步
        _edgeSlideRef = along;

        long nowMs = Environment.TickCount64;
        bool tooSlow = EdgeStepSlowVerdict(_edgeStepAt, nowMs);
        _edgeStepAt = nowMs;
        if (!tooSlow) return;                            // 250ms 内：同一段，补点那支（我们每点都喂）

        bool armed;
        lock (_gate) armed = _active && !_cornerFired && _cornerCandidate != null;
        if (!armed) return;

        if (ResetStrokeToCornerLocked())
            GestureTrace.Write($"沿边慢蹭：识别路径退回角步（上游 A/K.cs:521-525，于 ({px:0},{py:0})）");
    }

    /// <summary>
    /// 这一步是不是"太慢了、不算同一段"（上游 <c>A/K.cs:518</c> 的
    /// <c>utcNow - a_f &gt; 250ms</c>）。纯函数，自检直接喂时刻。
    /// </summary>
    internal static bool EdgeStepSlowVerdict(long lastAt, long nowMs)
        => lastAt != 0 && nowMs - lastAt > EdgeStepWindowMs;

    /// <summary>
    /// 把这一笔的**识别路径**退回"只剩那个角步"（上游 `A/l.cs:200-218`：
    /// `A(RectEdgeCorner, Vec2)` 先 `a(false)` 清空整条路径，再加一个角步）。
    ///
    /// ⚠ 只碰识别用的点，**绝不碰屏幕**：轨迹时间线归覆盖层，`Points` 归识别。
    /// v1.7.17 那次"手还按着线自己没了"就是这两件事被混在一起。
    /// </summary>
    /// <returns>真的退回去了才 true（本来就只有按下点 = 没事可做）。</returns>
    private bool ResetStrokeToCornerLocked()
    {
        lock (_gate)
        {
            if (!_active || _cornerFired || _cornerCandidate == null) return false;
            if (_points.Count <= 1 && _stepsDrawn.Count == 0) return false;   // 路径本来就只有角步

            _points.Clear();
            _points.Add(_start);          // 角步的"位置"就是按下点
            _segStart = 0;
            _stepsDrawn.Clear();
            _tracker = null;              // 形状跟踪器跟着从头来（否则它还接着上一段的拐弯统计）
            _lastMoveAt = Environment.TickCount64;
            Interlocked.Increment(ref _previewGen);   // 在路上的预判作废：路径已经不是那一条了
            _previewTitle = "";
            _previewCount = 0;
            _lastPreviewAt = 0;
        }
        return true;
    }

    /// <summary>
    /// 按下鼠标那一刻"要不要借用刚离开的角"（上游 <c>A/K.cs:314-321</c>，纯函数）。
    ///
    /// 上游只在**这次按下不在角上**时走这条（`if (!A_f12.HasValue)`），且不看距离 ——
    /// 只看"离开到现在多久"。我们照抄，只多算一步"借来的角编号"。
    /// </summary>
    /// <param name="cornerAtPointer">此刻指针在哪个角（0 = 不在角上）。在角上就以它为准。</param>
    /// <param name="cornerLeftMask">最近一次离开的那个角的掩码（0 = 没离开过）。</param>
    /// <param name="leftAt">离开那一刻（TickCount64，0 = 没离开过）。</param>
    /// <param name="nowMs">此刻。</param>
    internal static int BorrowedCornerVerdict(int cornerAtPointer, int cornerLeftMask, long leftAt, long nowMs)
    {
        if (cornerAtPointer != 0) return 0;                 // 指针就在角上：不用借
        if (cornerLeftMask == 0 || leftAt == 0) return 0;    // 没离开过任何角
        if (nowMs - leftAt > BorrowCornerMs) return 0;       // 超过 100ms：不借（上游同一个数）
        return Wg2EdgeTrack.MaskCorner(cornerLeftMask);      // 借它（1~4）
    }

    /// <summary>
    /// 「借用刚落脚的角」在按下那一刻求值：返回 1~4 或 0。
    /// 与 <see cref="BorrowedCornerVerdict"/> 的区别只在于它读字段、拿系统时钟。
    /// </summary>
    private int BorrowCorner(double px, double py, GestureOptions opts)
    {
        int cornerAt = CornerAt(px, py, opts.CornerSize);
        int borrowed = BorrowedCornerVerdict(cornerAt, _cornerLeftMask, _cornerLeftAt, Environment.TickCount64);
        if (borrowed != 0)
        {
            CoreLog.Info($"落下借用角落：借角 {borrowed}"
                         + $"（离开后 {Environment.TickCount64 - _cornerLeftAt}ms，上游 100ms 内）");
            GestureTrace.Write($"落下借用角落：角 {borrowed} 距离开 {Environment.TickCount64 - _cornerLeftAt}ms");
        }
        return borrowed;
    }

    /// <summary>
    /// 把指针位置喂给 <see cref="Wg2EdgeTrack"/>，返回更新后的边/角掩码。
    ///
    /// 矩形取**指针所在的那块显示器**（WG2 也是按显示器算的，见 <c>B/E.cs</c> 的
    /// <c>a.F.A(pos).C()</c>）：多屏时每块屏都有自己的四条边和四个角，
    /// 拿整个虚拟桌面当矩形的话，屏幕交界处会出现一条"假的边"。
    /// </summary>
    private int UpdateEdgeZone(double px, double py)
    {
        if (RectAt(px, py, out double left, out double top, out double right, out double bottom))
            _edgeTrack.Update(left, top, right, bottom, px, py);
        return _edgeTrack.Current;
    }

    /// <summary>
    /// 指针**所在那一台显示器**的矩形（物理像素，虚拟屏幕坐标）。
    ///
    /// ★ 2026-12-15：全文件只有这一个"屏幕矩形"入口。以前角落/贴边判定另有一条
    /// `GetSystemMetrics(SM_*VIRTUALSCREEN)` 的路（整个虚拟桌面的**外接矩形**），
    /// 于是双屏左右并排时副屏的左上角在一条路上"算角"、在另一条路上"不算角"：
    /// 角落手势在副屏上完全不触发，而热角（一直走这条单屏的路）正常工作 ——
    /// 用户看到的是"热角能弹、角落手势不弹"，无从理解。
    /// 上游 WG2 的 `RectEdgeCorner` 也是按"指针所在那块屏"算的。
    ///
    /// 注意：这个函数要问系统要显示器，自检里给不出"双屏"。
    /// 所以要自检的判定都拆成了纯函数（<see cref="CornerIn"/> / <see cref="EdgeIn"/>）。
    /// </summary>
    private static bool RectAt(double px, double py,
        out double left, out double top, out double right, out double bottom)
    {
        left = top = right = bottom = 0;
        try
        {
            var pt = new NativeMethods.POINT { X = (int)Math.Round(px), Y = (int)Math.Round(py) };
            IntPtr mon = NativeMethods.MonitorFromPoint(pt, NativeMethods.MONITOR_DEFAULTTONEAREST);
            if (mon == IntPtr.Zero) return false;

            var mi = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
            if (!NativeMethods.GetMonitorInfo(mon, ref mi)) return false;

            left = mi.rcMonitor.Left;
            top = mi.rcMonitor.Top;
            right = mi.rcMonitor.Right;
            bottom = mi.rcMonitor.Bottom;
            return right > left && bottom > top;
        }
        catch { return false; }
    }

    /// <summary>
    /// 回到"什么都没进"的状态，并让下一次采样只记录不触发。
    /// 挂起 / 恢复 / 换显示器 / 钩子重启时都要做一次 ——
    /// 否则恢复那一刻如果指针正好在角上，会凭空执行一次动作。
    /// </summary>
    private void RearmEdgeTrack()
    {
        _edgeTrack.Reset();
        _edgePrimed = false;
        /* 去抖窗口一起清掉：重新武装之后的第一下触发是用户真实的动作，不该被上一次挡住。 */
        _lastCornerFired = 0;
        _lastCornerFireAt = 0;
    }


    private static bool AnyMouseButtonDown()
    {
        foreach (int vk in MouseButtonVks)
            if (InputSender.IsPhysicallyDown(vk)) return true;
        return false;
    }

    // ───────────────────────── 采样与收尾 ─────────────────────────

    /// <summary>丢掉当前这一笔（抬起丢了、选项被关掉、进入录制模式）。</summary>
    /// <summary>
    /// 在开始菜单 / 搜索上起笔时，把浮层收起来再继续画。
    ///
    /// 触发条件只有两个：起笔时前台确实是 shell 浮层（_shellOverlayUp），
    /// 且指针已经划过激活距离 —— 不划过就收，等于"点一下开始菜单它自己关了"。
    /// 收的动作交给 <see cref="ShellOverlay.Dismiss"/>，这里只负责只收一次、
    /// 并安排一次「重算作用目标」：收起后光标下面已经是别的窗口了。
    /// </summary>
    private void MaybeDismissShell(double extent)
    {
        if (!_shellOverlayUp || _shellOverlayDismissed) return;

        var opts = Settings().GestureOptions;
        if (extent < Math.Max(8, opts.ActivationDistance)) return;

        _shellOverlayDismissed = true;
        _shellOverlayAt = Environment.TickCount64;

        if (!ShellOverlay.Dismiss())
        {
            /* 前台已经自己换掉了：什么都不用做，轨迹本来就是可见的。 */
            _shellOverlayUp = false;
            return;
        }

        CoreLog.Info("[手势] 在开始菜单/搜索上起笔：先收起浮层，轨迹才看得见");
        _ = RetargetAfterShellDismiss();
    }

    /// <summary>
    /// 收起 shell 浮层之后重新认一次"这一笔要作用在哪个窗口"。
    ///
    /// 为什么不能沿用起笔时那个：起笔时光标在开始菜单上，ResolveTarget 认到的是
    /// SearchHost.exe；收起之后同一个位置是桌面或某个应用窗口，那才是用户想操作的东西。
    /// 用 120ms 的延迟等切换落定（开始菜单的收起动画约 100ms），再在后台线程问一次 ——
    /// 不能阻塞 8ms 的轮询，否则轨迹会一顿一顿。
    /// </summary>
    private async Task RetargetAfterShellDismiss()
    {
        try
        {
            await Task.Delay(120).ConfigureAwait(false);

            string app;
            lock (_gate)
            {
                if (!_active) return;      // 用户已经松手/取消了，别再改
            }

            (app, IntPtr targetWindow) = ResolveTarget(Settings().GestureOptions);
            lock (_gate)
            {
                if (!_active) return;
                _appPath = app;
                _targetWindow = targetWindow;
            }

            /* 前台切换会让别的窗口重新置顶一次，刚抬起来的轨迹窗可能又沉下去。 */
            Ui(() => _overlayHost?.ShowPassive());

            CoreLog.Info($"[手势] 收起浮层后改认目标：{app}");
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "手势改认目标"); }
    }

    /// <summary>
    /// 丢掉当前这一笔，把状态机退回"什么都没在画"。
    /// </summary>
    /// <param name="hideOverlay">
    /// 收完状态之后要不要**立刻**擦屏。默认 true（挂起/禁用/取消这一笔，这一屏不要了）。
    /// 只有"按住满 8 秒"那条路传 false：它要先把轨迹换成灰色、写一句「手势超时」，
    /// 让人看清"是超时了"再收（用户 2026-12-04 的时序要求：变灰 → 再消失）。
    /// 传 false 时**调用方必须自己排一次 <see cref="HideOverlay"/>**，否则轨迹会赖在屏上
    /// （看门狗兜底那头由 <see cref="_overlayHoldUntil"/> 放行，不会替它收）。
    /// </param>
    private void ResetActive(bool hideOverlay = true)
    {
        GestureTrace.Write($"ResetActive tracking={IsTracking} activeSince={_activeSince} lastMove={_lastMoveAt} points={_points.Count} hide={hideOverlay}");
        /* G1：作废还在路上的预判结果 —— 否则它回投时会把标签重新贴到一笔已经收掉的轨迹上。 */
        Interlocked.Increment(ref _previewGen);
        Interlocked.Exchange(ref _swallowUpVk, 0);
        Interlocked.Exchange(ref _replayClickOnUpVk, 0);
        lock (_gate)
        {
            _active = false;
            _activeInjected = false;
            _tracker = null;
            _cornerCandidate = null;
            _cornerFired = false;
            _startZoneOverride = 0;
            _edgeSlideRef = double.NaN;
            _previewTitle = "";
            _previewCount = 0;
            _stepsDrawn.Clear();
            _keysDown.Clear();
            _segStart = 0;
            _multiExpected = false;
            _points.Clear();
            _chordSwallow = 0;
            /* 中键那半截"点击"状态跟着一起清：抬起丢了（安全桌面/锁屏）之后
             * 残留的 pending 会让下一次中键抬起读到上一笔的命中结论。 */
            _middleTap = default;
            _targetWindow = IntPtr.Zero;
            _shellOverlayUp = false;
            _shellOverlayDismissed = false;
            _shellOverlayAt = 0;
        }
        _poll?.Stop();
        /* 等待窗里挂着的那条普通手势：这一笔已经作废（挂起/禁用/丢掉），
         * 它也不该再补执行 —— 用户的意图是"这一下不要了"。 */
        DropPendingChord();
        if (hideOverlay) HideOverlay(0);
    }

    /// <summary>
    /// 覆盖层看门狗：**不在跟踪状态**却还有可见的轨迹/名称框 —— 直接收掉；
    /// 还在跟踪、但物理键早就松开了 —— 说明抬起丢了，把这一笔收干净。
    ///
    /// 为什么必须有它：收尾路径有四五条（命中淡出 / 未命中 / 起始超时 / 立即执行 / 抬起丢失），
    /// 每条都靠 `epoch + IsTracking` 那对条件判断该不该收。只要有一条漏了、或者某个
    /// 定时器被别处 Stop 掉，轨迹就会赖在屏幕上跟着鼠标走，直到下一次起手才被清掉
    /// （用户 2026-11-22 报的就是这个：滑完一直跟着鼠标，非再按一下右键不可）。
    /// 这条看门狗**不依赖任何状态机**，100ms 一次，代价可以忽略。
    ///
    /// 顺带：按下已经不再被我们吞掉（见 OnButton），所以这里可以直接问系统
    /// "这颗键还按着吗" —— 以前查不准正是因为它被吞了。
    /// </summary>
    private void OnOverlayGuard(object? sender, EventArgs e)
    {
        try
        {
            if (IsTracking)
            {
                /* 按下重新被吞掉之后，`GetAsyncKeyState` 查不出真实状态（系统队列里根本没有这次按下），
                 * 所以这里按"多久没有新轨迹点"兜底（v1.7.14：口径从"按下之后"改成"最后动过之后"，
                 * 见 <see cref="StrokeExpired"/>）—— 用户按住不动会一直留着，是画的过程中
                 * 它绝不能被收掉；只有停手满 8 秒才按"抬手丢了"处理。 */
                long lastMove;
                int vk;
                double lx, ly;
                lock (_gate)
                {
                    lastMove = _lastMoveAt;
                    vk = _vk;
                    lx = _last.X;
                    ly = _last.Y;
                }
                if (vk != 0 && StrokeExpired(Environment.TickCount64, lastMove))
                {
                    AttachDiag($"guard: 抬手丢了，收掉这一笔 vk=0x{vk:X2}");
                    /* 按下早被我们吞了，`IsPhysicallyDown` 对它一律报"没按下"，
                     * 所以不能拿它判"还按着吗"（v1.7.101 删掉的那个 800ms 自愈
                     * 就是栽在这上面）。这里和 OnPoll 共用同一条收尾。 */
                    ExpireStrokeOnHold(vk, lx, ly);
                }
                return;
            }

            var host = _overlayHost;
            if (host == null || !host.AnyVisible) return;

            /* 这一屏可能是"故意留给人看"的：热角/贴边/滚轮手势的名字、手势太频繁的
             * 提示、起始超时的红点都会在**没有跟踪**的状态下挂在屏幕上，各自由
             * HideOverlay 排了收起的点。以前这里只问"有没有可见内容"，100ms 一到
             * 就把它们清掉 —— 名字和提示根本来不及看清。现在按排期放行。 */
            long holdUntil = Volatile.Read(ref _overlayHoldUntil);
            if (OverlayHoldActive(Environment.TickCount64, holdUntil)) return;

            AttachDiag("guard: 收掉残留的轨迹/名称框");
            host.HideWhenBlank();
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "覆盖层看门狗"); }
    }

    private void StartOverlayGuard()
    {
        if (_overlayGuard != null) return;
        _overlayGuard = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(100),
        };
        _overlayGuard.Tick += OnOverlayGuard;
        _overlayGuard.Start();
    }

    private void StartPoll(GestureOptions opts)
    {
        _poll ??= new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(8) };
        _poll.Tick -= OnPoll;
        _poll.Tick += OnPoll;
        _poll.Start();
    }

    private void OnPoll(object? sender, EventArgs e)
    {
        bool stale;
        lock (_gate)
        {
            /* 不能用 GetAsyncKeyState 判断“键还按着没有”：手势起点键的
             * WM_*BUTTONDOWN 已经被我们吞掉，系统队列里根本没有这次按下，
             * 查询结果会是 0。以前这里一进 OnPoll 就把刚开的一笔当成
             * “抬起丢了”清掉，表现就是右键画不出任何手势。
             * 现在只保留 8 秒超时兜底，口径是**最后动过之后**（见 StrokeExpired，v1.7.14）；
             * 抬起丢失主要由下一次同键按下复位，以及 Suspended/禁用时的 ResetActive 处理。
             *
             * ⚠ 这 8 秒是"按住不放"的唯一例外（用户明确要求）：
             * 只要还在画、或者停手不到 8 秒，这一笔和它的覆盖层都不许自己消失。 */
            stale = _active && StrokeExpired(Environment.TickCount64, _lastMoveAt);
            if (stale) GestureTrace.Write($"stale: 停手 {Environment.TickCount64 - _lastMoveAt}ms → 收笔");
        }
        if (stale)
        {
            /* 8 秒还没收笔 = 抬起丢了，或者用户真的按着不放。
             *
             * 两种可能**分不出来**，因为按下是被我们吞掉的（见上面那段）：
             * `IsPhysicallyDown` 查的也是 `GetAsyncKeyState`，对这一整笔永远说"没按下"。
             * 以前这里据此判成"键已经松了"，于是按住 8 秒的代价是
             * ① 轨迹当场消失（用户要的是先变灰、再消失）、
             * ② 凭空补发一次点击（手指还按着，屏幕上却多出一下）。
             * 现在按"我们没收到抬起"处理：把这一下记成「抬起要吞掉并补发一次点击」，
             * 等它真的抬起来再配对 —— 和起始超时、分段过多那两条路同一套口径。 */
            int lostVk;
            lock (_gate) lostVk = _vk;
            /* 中键的命中结论要在 ResetActive 之前取走 —— 它会把 _middleTap 一起清掉。 */
            bool menuTook = lostVk != 0 && MiddleMenuOnSilentCancel(lostVk, 0, 0);
            var (hx, hy) = CursorPos();
            ExpireStrokeOnHold(lostVk, hx, hy, showHint: !menuTook);
            return;
        }

        var (px, py) = CursorPos();
        bool add;
        bool tooManySegments = false;
        bool startTimedOut = false;
        string pattern;
        int vk;
        string app;
        int minMove = Settings().GestureOptions.MinMove;
        int startGate = Settings().GestureOptions.EffectiveMinMove;
        int dragTimeout = Settings().GestureOptions.StartDragTimeoutMs;
        int timeoutMs = Math.Clamp(Settings().GestureOptions.StartTimeoutMs, 100, 3000);
        List<GestureMath.Pt>? snapshot = null;
        double extent = 0;
        int replayNowVk = 0;   // 判拖拽要**当场**补发的键（v1.7.117，出锁后再发）
        lock (_gate)
        {
            if (!_active) return;
            long now = Environment.TickCount64;

            /* ★ 先把钩子这一拍之间记下的所有移动点按顺序吃掉（2026-12-03）。
             *
             * 顺序很重要：钩子给的这些点**比 CursorPos() 更早**，先并进来再补
             * "此刻的位置"，轨迹的时间顺序才对。掉了这一步就等于还在用 8ms 轮询 ——
             * 界面一忙就丢一段形状（见 _moveRing 的注释）。 */
            int drained = DrainMoveSamples(_points, ref _last);
            add = drained > 0;
            if (add) _lastMoveAt = now;

            extent = GestureMath.Extent(_points);
            double dx = px - _last.X, dy = py - _last.Y;
            if (dx * dx + dy * dy >= 4)   // 2px 一处，够画圆也够省内存
            {
                add = true;
                _last = new GestureMath.Pt(px, py);
                _points.Add(_last);
                _lastMoveAt = now;
                _ = _tracker?.Move(px, py);
            }

            /* 多步手势：停 300ms 就算"这一步做完了"，把这一小段切出来存成一步。
             * 单笔手势不进来 —— 它的整条轨迹还要原样比形状。 */
            if (_multiExpected && !add && now - _lastMoveAt >= StepPauseMs)
                CloseStepLocked(px, py, minMove);

            /* ── G6（2026-12-03）：起手门限 + "判拖拽"闸 ────────────────────
             *
             * 门限：`max(20, MinMove)`。WG2 里 20px 是常量（`A/H.cs:97`），
             * 与可调的采样间隔是两件事；用户把最小识别距离调到 10 的时候，
             * 这 20px 就是挡住手抖误触的那道墙。
             *
             * 判拖拽（WG2 `A/H.cs:85` 的 StartDragTimeout，默认关闭见选项注释）：
             * 越过门限的那一刻，如果**按下已经过去很久**，说明用户是在拖东西、
             * 只是先按住停了一下 —— 取消手势并补发点击，别把拖拽变成手势。 */
            if (!_startGateCrossed && extent >= startGate)
            {
                _startGateCrossed = true;
                if (IsDragTimeout(_vk, dragTimeout, now - _activeSince))
                {
                    int dragLimit = DragLimitFor(_vk, dragTimeout);
                    AttachDiag($"  -> 起手越过门限用了 {now - _activeSince}ms > {dragLimit}ms：判为拖拽，不收笔");
                    GestureTrace.Write($"drag-timeout: 越过门限用了 {now - _activeSince}ms > {dragLimit}ms → 判为拖拽，收笔");
                    int dragVk = _vk;
                    ResetActive();
                    Interlocked.Exchange(ref _swallowUpVk, dragVk);
                    /* ★ v1.7.117：**当场**补发这一次点击，不再等抬起（对齐 WG2）。
                     *
                     * 上游在移动处理里判出超时后走的就是"抬起"那条路径
                     * （`B/d.cs:267-269` 调 `A()`，而 `A()` 是 B/d.cs:101 的抬起收尾），
                     * 于是右键菜单在**还按着**的时候就弹出来了。我们以前只挂
                     * `_replayClickOnUpVk`，补发要等到松手 —— 用户看到的是
                     * "按住右键停一下，菜单不出来"，这正是四类差别里的第三条。
                     *
                     * 补发走 QueueReplayTap（线程池 + 按下抬起之间留 40ms），
                     * 所以这一下是完整的 Down+Up；随后真实的抬起由 `_swallowUpVk`
                     * 配对吞掉，菜单不会被自己关掉。
                     *
                     * 注意**不在这里发**：SendInput 会同步把事件送回钩子线程，
                     * 而钩子那边要抢 `_gate`（OnButton 的 TryEnter 只等 20ms）。
                     * 在锁里发等于让它先卡一下，抢不到就被记成"补发没回来"，
                     * 连着三次就把整个手势接管熔断了。所以只记下来，出锁再发。 */
                    replayNowVk = dragVk;
                    return;
                }
            }

            pattern = _tracker?.Pattern ?? "";
            tooManySegments = pattern.Length >= GestureSegmentLimit;
            startTimedOut = !add
                && now - _lastMoveAt >= timeoutMs
                && GestureMath.Extent(_points) < minMove;
            vk = _vk;
            app = _appPath;
            /* 边画边判的节流：**至少 3 个新点、且距上一次判定满 20ms**。
             *
             * 以前只有"3 个新点"这一条 —— 那是因为点本来就稀（8ms 轮询 + 2px 门槛，
             * 快画时一拍才一两个点）。2026-12-03 起点改成钩子给的（见 _moveRing），
             * 密度跟着鼠标回报率走，一条快笔可以在 8ms 里进来十几个点；
             * 只按点数触发就等于每拍都跑一遍"整条轨迹重新 RDP + 18° 合并 + 几十条候选 DP"，
             * 界面线程被自己的预判吃满，反而丢掉手势 —— 加时间闸把它压回原来的频率。
             * 20ms ≈ 50fps，人眼看着仍是连续的。 */
            if (_points.Count - _previewCount >= 3 && now - _lastPreviewAt >= PreviewIntervalMs)
            {
                _previewCount = _points.Count;
                _lastPreviewAt = now;
                snapshot = new List<GestureMath.Pt>(_points);
            }
        }

        /* 判拖拽的补发在这里发（锁外）：见上面 replayNowVk 那段注释。 */
        if (replayNowVk != 0)
        {
            QueueReplayTap(replayNowVk, countAsTap: false);
            return;
        }

        if (tooManySegments)
        {
            /* 这一条会把屏上的轨迹直接收掉：写进明文追踪，下次再有人说"线自己没了"
             * 时能一眼分开是"划太多"还是别的路径（v1.7.101，见 GestureTrace 的用途）。 */
            GestureTrace.Write($"too-many-segments: 图案已 {pattern.Length} 段（上限 {GestureSegmentLimit}）→ 收笔 + 提示");
            ResetActive();
            Interlocked.Exchange(ref _swallowUpVk, vk);
            /* 按下吞了、抬起也吞了 —— 这一下必须补发，否则"划太多"的代价是这颗键彻底没反应。
             * 唯一的例外：中键（菜单键）手里还握着一份"可弹"的记录，那松手时由
             * MiddleMenuOnSwallowedUp 弹菜单，不能再补一次原生中键（否则菜单 + 自动滚动一起出现）。 */
            if (!(IsMenuButton(vk) && MiddleMenuTapPending()))
                Interlocked.Exchange(ref _replayClickOnUpVk, vk);
            ShowToast("手势划动太多，已达到限制", px, py);
            return;
        }

        if (startTimedOut)
        {
            GestureTrace.Write($"start-timeout: 停手 {Environment.TickCount64 - _lastMoveAt}ms 且位移不足 → 收笔 + 红点");
            /* 中键菜单：按下后半天不动，这一笔同样"没成笔"。慢按一次中键也要算一次点击 ——
             * 少了这一句，慢按的观感是"菜单不弹、原生中键还被吞了"，最难解释。
             * 必须在 ResetActive 之前问：它会把 _middleTap 一起清掉。 */
            bool menuTook = MiddleMenuOnSilentCancel(vk, px, py);
            ResetActive();
            Interlocked.Exchange(ref _swallowUpVk, vk);
            /* ★ 右键失效的主因就在这里（v1.4.4 修）：
             * 起始超时把这一笔收掉了，但按下已经被我们吞掉。以前抬起照样吞掉、
             * **什么都不补发** —— 于是「按住右键超过 500ms 再松开」等于右键从来没按过，
             * 任何程序都不会有反应。现在标记成"抬起时补发一次点击"。
             * v1.5：中键也要补 —— 只有菜单真的接手了（menuTook）才不补，
             * 否则"在浏览器/WPS 里按住中键稍久一点"就又变成什么都没发生。 */
            if (!menuTook) Interlocked.Exchange(ref _replayClickOnUpVk, vk);
            ShowTimeoutDot(px, py);
            CoreLog.Info("手势起始超时");
            return;
        }

        if (!add) return;

        /* 开始菜单/搜索上起笔：指针一过激活距离就先收浮层，见 MaybeDismissShell。 */
        MaybeDismissShell(extent);

        /* 覆盖层每 200ms 重新顶一次最前：画的过程中别的程序可能把自己置顶
         * （开始菜单那种高带窗口、刚被激活的置顶窗体），一压下去整条轨迹就看不见了。
         * SetWindowPos 只改 Z 序、不改窗口状态，8ms 轮询里按 200ms 节流。 */
        long raiseNow = Environment.TickCount64;
        if (raiseNow - _lastRaiseAt >= RaiseIntervalMs)
        {
            _lastRaiseAt = raiseNow;
            _overlayHost?.ShowPassive();
        }

        if (Settings().GestureOptions.ShowPath)
            _overlayHost?.AddPoint(px, py);

        /* G1（2026-12-03）：预判（"现在最像哪条" + "够不够立即执行"）搬到后台线程。
         * 见 QueuePreview —— 这里只投递，不在界面线程上跑 DP。
         * 真正命中/松手时再用最终名称覆盖（名字和轨迹一起留到点，见 ShowLabel）。 */
        if (snapshot is not null) QueuePreview(vk, app, snapshot, px, py);
    }

    /* ── G1/G2：后台预判（2026-12-03）────────────────────────────────────
     *
     * 改之前：OnPoll（界面线程，8ms 一拍）里直接 `PickStroke` + `TryImmediate`，
     * 每次都要
     *     DrawnPath（整条轨迹 RDP + 归一化 + 18° 合并）
     *   + 几十条候选的 DP
     * 各跑 2~4 遍。轨迹一长（几百个点），单次就是几十毫秒 —— 界面线程被自己的
     * 预判吃满，采样定时器掉拍，反过来又丢手势点。这就是"画得越长越卡、越卡越认不出"。
     *
     * 对照 WGestures 2：它的识别在**引擎线程**上（`A/m.cs:478` 起），
     * 钩子只负责入队（`A/D.cs:207`），界面（overlay）由另一条路径驱动。
     *
     * 现在：
     *   · 界面线程只在"有新点 + 距上次满 20ms"时复制一份快照（G2），投一个后台任务；
     *   · 后台线程跑完 PickStroke + MatchImmediate，把**结论**（标题/命中/分数）回投；
     *   · 回投时用代号（generation）比对：过期的结论直接丢，绝不会拿旧结论去执行。
     *   · 上一轮还在算的时候不再投新的（`_previewBusy`）—— 队列永远只有一个元素，
     *     天然就是"最新值优先"，不需要额外队列。
     *
     * 注意：**动作执行仍然在界面线程**（ApplyImmediate），这里只搬计算。
     */
    private int _previewBusy;
    private int _previewGen;

    private void QueuePreview(int vk, string app, List<GestureMath.Pt> points, double px, double py)
    {
        if (Interlocked.CompareExchange(ref _previewBusy, 1, 0) != 0) return;
        int gen = Interlocked.Increment(ref _previewGen);

        var settings = Settings();
        var opts = settings.GestureOptions;
        /* 起手掩码在**界面线程**上算好再投出去：`_startZoneOverride` 是可变字段，
         * 后台线程自己读会和"下一笔已经起手"赛跑。 */
        int startMask = _startZoneOverride != 0 ? _startZoneOverride : StartZoneMask(points);
        /* 特殊目标同理：按下那一拍定死，别让后台线程再问一次"指针在哪"。 */
        bool desktop = _specialDesktop, taskbar = _specialTaskbar;
        System.Threading.ThreadPool.UnsafeQueueUserWorkItem(_ =>
        {
            MouseGesture? preview = null;
            MouseGesture? immediate = null;
            double score = 1;
            try
            {
                if (GestureMath.Extent(points) >= opts.MinMove)
                {
                    preview = PickStroke(settings, vk, app, points, opts, startMask, desktop, taskbar).Hit;
                    var (ih, isc) = MatchImmediate(settings, vk, app, points, opts, desktop, taskbar);
                    if (ih != null) { immediate = ih; score = isc; }
                }
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "后台手势预判"); }
            finally
            {
                Interlocked.Exchange(ref _previewBusy, 0);
            }

            /* 回投。代号在界面线程侧比对，过期直接丢。 */
            Ui(() =>
            {
                try
                {
                    if (gen != Volatile.Read(ref _previewGen)) return;
                    /* 标题在**界面线程**上算：它要读动作目录与语言包，
                     * 不是纯计算 —— 不该在后台线程碰。 */
                    string? title = preview?.Title(ActionCatalogTitle(preview));
                    /* 「名字显不显示」和「认没认出来」是两件事，上游也是分开的：
                     * 换色（A/T.cs:506）在 if 外面，关掉名称照样换色；
                     * 名字才受 `A_f.D()`（= 显示手势名称）与 `intent.DontShowName` 两道闸。 */
                    bool showName = title != null && opts.ShowGestureName && !preview!.HideLabel;
                    ApplyPreviewTitle(title, showName, px, py);
                    if (immediate != null) ApplyImmediate(vk, immediate, score, px, py);
                }
                catch (Exception ex) { CoreLog.Swallow(ex, "应用后台预判结果"); }
            });
        }, null);
    }

    /// <summary>
    /// 把后台算好的"现在最像哪条"落到覆盖层上（G1）。**只在界面线程调用**。
    ///
    /// ★ v1.7.113：这里**要切色**，而且两个方向都切 —— 上游 `A/T.cs:506` 就是
    /// <c>A_f.A_f3.A(gestureIntent != null ? c() : C())</c>：意图一来换「已识别」色，
    /// 意图没了退回「未识别」色，每一次识别事件都重算，不是"一次性"。
    ///
    /// 2026-12-04 把这一行删掉过一次，注释里的前提是错的：它说
    /// "`PickStroke` 只要够 MinMove（30px）就一定给出最像的那一条"。实际不是 ——
    /// <see cref="GestureEngine.Match"/> 判两件事：距离必须 **≤ 阈值**（`bestDistance > threshold`
    /// 直接返回 null），且与次佳的差距要超过容差（"两条都像"也不给结论）。
    /// 所以"预览出名字" ⟺ "真的认出来了"，与上游的意图判定是同一套刻度。
    ///
    /// v1.7.112 只留了 <see cref="SettleOverlay"/> 里那一次切色，而那一拍 `keepTrail:false`
    /// 把轨迹同帧清空 —— 结果是**颜色一次都没变**（起手灰、收笔还是灰），
    /// 用户 2026-12-08 报的就是这个。现在切回预览阶段：
    ///   · 画出阈值之前 → 灰（`Begin`）；
    ///   · 认出来的那一刻 → 换配置色，整条线一起换（只有一个 Path，与上游一致）；
    ///   · 继续画到不像了 → 名字撤掉，颜色跟着退回灰；
    ///   · 松手结算 → 名称框换「已执行」配色，轨迹同帧清空。
    /// </summary>
    private void ApplyPreviewTitle(string? title, bool showName, double px, double py)
    {
        switch (ClassifyPreviewTitle(title, _previewTitle))
        {
            case PreviewTitleStep.Ignore:
                return;

            /* 认出来的结论又没了（继续画、形状跑偏）：名字撤掉，颜色退回「正在画」的灰。
             * 上游同样会退 —— 只有 intent 非空才用 c()。 */
            case PreviewTitleStep.RevertToPending:
                _previewTitle = "";
                if (_overlayHost != null) ApplyPreviewStep(_overlayHost, PreviewTitleStep.RevertToPending, null, showName, px, py);
                return;

            default:
                _previewTitle = title!;
                ApplyPreviewStep(EnsureOverlayHost(), PreviewTitleStep.Show, title, showName, px, py);
                return;
        }
    }

    /// <summary>「预览标题」这一步该做什么 —— 纯函数，自检直接盯这四个格子。</summary>
    internal enum PreviewTitleStep
    {
        /// <summary>标题没变（或本来就没标题）：不动。</summary>
        Ignore,
        /// <summary>刚认出来 / 换成另一条：换「已识别」色 + 摆名字。</summary>
        Show,
        /// <summary>认出来的结论又没了：撤名字 + 退回「正在画」的灰。</summary>
        RevertToPending
    }

    internal static PreviewTitleStep ClassifyPreviewTitle(string? title, string previous)
    {
        if (string.IsNullOrEmpty(title))
            return previous.Length == 0 ? PreviewTitleStep.Ignore : PreviewTitleStep.RevertToPending;
        return title == previous ? PreviewTitleStep.Ignore : PreviewTitleStep.Show;
    }

    /// <summary>
    /// 把「预览标题」这一步落到覆盖层上（**只在界面线程**）。
    ///
    /// 单独抽成静态方法，是为了让自检能直接喂一个真覆盖层实例、断言颜色真的变了 ——
    /// 这一行（<c>MarkRecognized</c>）2026-12-04 被当成"起手就红"的元凶删过一次，
    /// 结果 v1.7.112 变成"从头到尾都灰"，两次都是**没人能测到这条接线**。
    ///
    /// ★ TD-08：参数从"一个窗口"改成 <see cref="GestureOverlayHost"/>。为什么不是
    /// "对当前窗口操作"：这一步要做**两件互不相同的事** ——
    ///   · 换色必须落到**所有**窗口（轨迹横跨两台屏时，整条线要一起变色）；
    ///   · 摆名字必须只落到**点所在那台屏**的窗口（一块屏上不能出现两个名字）。
    /// 只传一个窗口的话，调用方就得先在外面算出"这是哪台屏"，那正是
    /// <see cref="GestureOverlayHost.PickMonitor"/> 的活；让 host 自己分派，
    /// 判据与落地在同一个地方，不会出现"算对了但传错了窗口"。
    /// 自检里用 <see cref="GestureOverlayHost.ForTest(IOverlaySurface)"/> 把单个真窗口
    /// 包成单屏 host，这条接线照样能被钉住。
    /// </summary>
    internal static void ApplyPreviewStep(
        GestureOverlayHost host, PreviewTitleStep step, string? title, bool showName, double px, double py)
    {
        switch (step)
        {
            case PreviewTitleStep.RevertToPending:
                host.HideLabelOnly();
                host.MarkUnrecognized();
                break;

            case PreviewTitleStep.Show:
                host.ShowPassive();
                /* 先换色再摆名字：ShowLabel 只重算名称框的尺寸与位置，不动轨迹笔刷。 */
                host.MarkRecognized();
                /* 名称可以被「显示手势名称」/ 手势自己的「不显示名称」关掉，但**颜色不受影响** ——
                 * 上游 A/T.cs:506 的换色在 if 外面。 */
                if (showName) host.ShowLabel(title!, px, py, keepTrail: true);
                else host.HideLabelOnly();
                break;
        }
    }

    /// <summary>
    /// 「立即执行」那一档的匹配（G1，纯计算、可在后台线程跑）。
    ///
    /// 从 <see cref="TryImmediate"/> 里原样抽出来的：候选分桶、只留 `Immediate`、
    /// 更严的阈值、通配只认形状。**不做任何状态判断、不执行动作** ——
    /// 那些留在 <see cref="ApplyImmediate"/>（界面线程）。
    /// </summary>
    private static (MouseGesture? Hit, double Score) MatchImmediate(
        AppSettings settings, int vk, string app, List<GestureMath.Pt> points, GestureOptions opts,
        bool desktop = false, bool taskbar = false)
    {
        if (GestureMath.Extent(points) < opts.MinMove) return (null, 1);

        var strokes = Candidates(settings, vk, app, includeWheel: false, desktop, taskbar)
            .Where(g => g.Kind == "stroke")
            .ToList();
        if (strokes.Count == 0) return (null, 1);
        foreach (var g in strokes) g.EnsurePattern();

        strokes = strokes.Where(g => g.Immediate).ToList();
        if (strokes.Count == 0) return (null, 1);

        var scoped = strokes.Where(g => !string.IsNullOrWhiteSpace(g.AppPath)).ToList();
        var global = strokes.Where(g => string.IsNullOrWhiteSpace(g.AppPath)).ToList();

        MouseGesture? hit = null;
        double score = 1;

        /* 立即执行要更保守：WGestures 引擎的阈值再收紧一档、对"两条都像"零容忍
         * —— 画到一半猜错就是误触发。 */
        var (immediateHit, immediateScore) = GestureEngine.Match(scoped, points, opts, immediate: true);
        if (immediateHit == null)
            (immediateHit, immediateScore) = GestureEngine.Match(global, points, opts, immediate: true);
        if (immediateHit != null) { hit = immediateHit; score = immediateScore; }

        /* 通配手势只认形状真正匹配的，不能像 PickStroke 那样兜底取第一条：
         * 画到一半就执行，猜错一次就是误触发。没存过轨迹的通配（纯 "*"）
         * 在这里不参与 —— 它没有形状可比，画到一半时无从判断"猜对没猜对"。 */
        if (hit == null)
        {
            foreach (var bucket in new[] { scoped, global })
            {
                var wild = bucket.Where(g => g.IsWildcard && GestureEngine.CanMatch(g)).ToList();
                if (wild.Count == 0) continue;
                var (candidate, matchScore) = GestureEngine.Match(wild, points, opts, immediate: true);
                if (candidate != null) { hit = candidate; score = matchScore; break; }
            }
        }

        return (hit, score);
    }

    /// <summary>
    /// 把后台算出来的"立即执行"落到状态上并执行动作（G1）。**只在界面线程调用**。
    /// 判定条件与抽取前一模一样：状态可能已经被抬起/超时抢先改掉。
    /// </summary>
    private bool ApplyImmediate(int vk, MouseGesture hit, double score, double px, double py)
    {
        if (hit == null) return false;

        lock (_gate)
        {
            if (!_active || _vk != vk) return false;
        }

        /* 先记下“这次抬起要吞”，再复核状态：抬起可能刚好抢先跑完 Finish。 */
        Interlocked.Exchange(ref _swallowUpVk, vk);
        lock (_gate)
        {
            if (!_active || _vk != vk)
            {
                Interlocked.Exchange(ref _swallowUpVk, 0);
                return false;
            }
            _active = false;
            _activeInjected = false;
            _tracker = null;
            _cornerCandidate = null;
            _points.Clear();
        }
        _poll?.Stop();

        /* 立即执行模式：命令当场下去，画面也**当场收** ——
         * 对齐上游 A/T.cs:497-527（识别到就结算，不等松手）。v1.7.112 之前
         * 这里是把"等松手再收"记进 _immediateHoldVk，那套机制已删除。
         * 抬起仍然要吞：那由上面的 `_swallowUpVk` 负责，跟画面留多久是两件事。 */
        ImmediateHit(hit, px, py, score);
        return true;
    }

    /// <summary>
    /// 收尾：先判定，再决定是执行动作、还是把这一下还原成普通单击。
    ///
    /// 「还原成单击」是右键手势能用的前提 —— 我们吞掉了按下与抬起，
    /// 如果没画出手势又不补发一次右键，用户的右键菜单就永远打不开了。
    /// </summary>
    private void Finish(bool execute, string? keepOverlayFor = null)
    {
        GestureTrace.Write($"Finish execute={execute} keep={keepOverlayFor} tracking={IsTracking}");
        /* G1：作废在路上的预判结果（见 ResetActive 的同一条）。 */
        Interlocked.Increment(ref _previewGen);
        bool recording;
        lock (_gate) recording = IsRecording;
        List<GestureMath.Pt> points;
        int vk;
        string app;
        MouseGesture? corner;
        string pattern;
        bool wasInjected;
        /* 中键那半截记录在这里一次性取走并清掉：这一笔无论成不成笔，结算之后都不该留尾巴。 */
        MiddleTap middleTap;
        lock (_gate)
        {
            _active = false;
            /* 这笔是不是从注入事件起手的（改键回声那张通行证）。
             * 中键菜单要用它：注入的中键一律不弹，不然"点中键"这条动作会一路套娃。 */
            wasInjected = _activeInjected;
            _activeInjected = false;
            middleTap = _middleTap;
            _middleTap = default;
            points = new List<GestureMath.Pt>(_points);
            _points.Clear();
            vk = _vk;
            app = _appPath;
            corner = _cornerCandidate;
            _previewTitle = "";
            _previewCount = 0;
            pattern = _tracker?.Pattern ?? "";
            _tracker = null;
        }
        _poll?.Stop();

        var opts = Settings().GestureOptions;
        double extent = GestureMath.Extent(points);
        var (px, py) = CursorPos();

        /* 只有真正画了一笔（不是点击）才计入"手势太频繁"的窗口 —— 口径见 OnButton 那段。 */
        if (extent >= opts.MinMove) lock (_gate) _gestureBurst.Enqueue(Environment.TickCount64);

        /* 笔画平滑（可在「鼠标手势 → 手势设置」关掉）：只改这一笔的「样子」，
         * 也就是接下来比对形状、存进手势、回放和缩略图用的那份点。
         * 放在 extent 之后是故意的 —— 最小识别距离、起始超时在记点时已经判过，
         * 平滑不能反过来影响「这算不算画了一笔」。关掉时这里整段跳过，逐点不变。 */


        /* 不是录制、也不是松手结算：这是滚轮在跟踪中途按到了动作，
         * 只停止这一笔并保留一下名称。以前这里会误走录制分支。 */
        if (!execute && !recording)
        {
            /* 这一笔到此结束。顺序照抄 WG2：先换"未识别"配色（A/T.cs:506），
             * 再让这一帧合成出去，最后才清空+隐藏（:511 的归零）。
             * 以前这里是 Ui(ClearTrail) 紧跟 HideOverlay(0)，两件事同一拍 ——
             * 用户看到的是"划完凭空消失"，而 WG2 会先灰一下。 */
            Ui(() =>
            {
                _overlayHost?.MarkUnrecognized();
                if (string.IsNullOrWhiteSpace(keepOverlayFor))
                {
                    /* 投到 Render 优先级：同一拍里改色 + 隐藏，WPF 只会提交最终状态。
                     *
                     * ★ TD-08：以前这里拿的是 `_overlay.Dispatcher` —— 每台屏一个窗口
                     * 之后"那一个 Dispatcher"不再存在（所有覆盖窗口都建在界面线程的
                     * 同一个 Dispatcher 上），直接投界面线程即可；分派到哪台屏由 host 决定。 */
                    if (Application.Current is { } app)
                    {
                        app.Dispatcher.BeginInvoke(
                            System.Windows.Threading.DispatcherPriority.Render,
                            new Action(() => HideOverlay(0)));
                    }
                }
                else
                {
                    ShowLabel(keepOverlayFor!, px, py);
                }
            });
            return;
        }

        /* 多步手势：把最后一段也收进来，再跟 Steps 逐项比。 */
        var steps = new List<GestureStep>();
        if (_multiExpected)
        {
            lock (_gate)
            {
                CloseStepLocked(px, py, opts.MinMove);
                steps.AddRange(_stepsDrawn);
                _stepsDrawn.Clear();
                _multiExpected = false;
            }
        }

        MouseGesture? hit = null;
        double score = 1;
        /* 借用了刚落脚的角时，路径第一步是那个角（上游 A/K.cs:318 的 A_f11.A(ec, pos)）。 */
        int startMask = _startZoneOverride != 0 ? _startZoneOverride : StartZoneMask(points);
        bool desktop = _specialDesktop, taskbar = _specialTaskbar;
        if (execute)
        {
            if (steps.Count >= 2)
                (hit, score) = PickSteps(Settings(), vk, app, steps, opts, desktop, taskbar);

            if (hit == null && extent >= opts.MinMove)
                (hit, score) = PickStroke(Settings(), vk, app, points, opts, startMask, desktop, taskbar);

            /* 沿边移动：整条都贴着同一条边 → 那是「贴边手势」。 */
            if (hit == null && extent >= opts.MinMove)
                (hit, score) = PickEdge(Settings(), vk, app, points, opts, desktop, taskbar);

            if (hit == null && extent < opts.MinMove && corner != null)
                hit = corner;

            if (hit == null && extent < opts.MinMove)
            {
                /* 中键菜单（路径 B）：中键手势没成笔 —— 先问菜单要不要接手。
                 * 接手了就**不要**补发原生中键：否则用户会同时得到一次自动滚动和一份菜单
                 * （这就是任务书里那句"不然用户会同时看到一次原生中键加一个菜单"）。 */
                if (MiddleMenuInterceptsTap(vk, px, py, wasInjected, middleTap)) return;

                AttachDiag($"  -> 没成笔：补发一次 vk=0x{vk:X2}（extent={extent:0.0}，MinMove={opts.MinMove}）");

                /* 没画出形状 → 用户只是想点一下。走统一入口补发（见 QueueReplayTap）：
                 * 静默期、贴边连点记账、线程池发送、补发自检都在那里面 ——
                 * 以前这里和各处各写一份，"少补发一条路"就是右键失效。 */
                QueueReplayTap(vk);
            }
            else if (hit == null)
            {
                /* 画了、但没认出任何手势，而且已经超过点击门槛 → 既不执行也不补发。
                 * 记一行：用户报"右键点了没反应"时，先看是不是走了这条（多半是手抖超过 MinMove）。 */
                AttachDiag($"  -> 笔画没认出来，未补发：vk=0x{vk:X2} extent={extent:0.0} MinMove={opts.MinMove}");
            }
        }
        else
        {
            // 录制模式：把轨迹交回界面，不执行
            Action<MouseGesture>? done;
            lock (_gate)
            {
                done = _recordDone;
                _recordDone = null;
                IsRecording = false;
            }
            /* 落库前过一遍轨迹校正：存下来的就是"校正后的那一笔"，以后回放、缩略图、
             * 以及识别都统一用它 —— 用户看到的就是校正后的样子。
             * 判定那一侧不在这里校正：GestureEngine.StrokeOf 里两侧已经统一过了一次，
             * 两个入口都做就成了双重校正。 */
            var canonical = StrokeCanonicalizer.Canonicalize(points);
            var recorded = new MouseGesture
            {
                Id = MouseGesture.NewId(),
                Button = GestureButtons.FromVk(vk),
                /* 录到的组合键（没有就是空串）：它参与手势身份，去重时必须能区分开。 */
                Chord = _recordChordVk != 0 ? GestureButtons.FromVk(_recordChordVk) : "",
                Kind = "stroke",
                Path = GestureMath.ToFlat(GestureMath.Normalize(canonical)),
                Pattern = GesturePattern.FromPoints(
                    canonical, opts.ActivationDistance, opts.TurnTolerance, opts.MaxTurnDistance)
            };
            GestureTrace.Write($"录制完成：{recorded.Button} {recorded.Pattern} 组合键=[{recorded.Chord}]");
            _recordChordVk = 0;
            HideOverlay(0);
            try { done?.Invoke(recorded); }
            catch (Exception ex) { CoreLog.Swallow(ex, "手势录制回调"); }
            return;
        }

        if (hit != null)
        {
            /* 有"同形状、带组合键"的另一条（右键 ↓← 与 右键 ↓←+左键 这种）：
             * 松手先别执行，挂 ChordGraceMs 等下一下子键 —— 否则组合那条永远轮不到。 */
            if (AwaitChordPlanned(HasChordTwin(Settings(), vk, app, points, opts), hit, extent, opts.MinMove))
            {
                ArmChordWindow(hit, points, vk, app, px, py, score);
                return;
            }

            /* 松手结算模式：画的过程中方框一直在（预览），用户松手 → 执行动作，
             * 名称换成「已执行」配色再淡出（见 FinishHit / SettleOverlay）。 */
            FinishHit(hit, px, py, score);
        }
        else
        {
            /* ★ v1.7.122：未识别也**同帧清空**，屏幕上什么都不留 —— 退回上游。
             *
             * 上游在抬起回调里**无条件** `A_f3.D()`（清轨迹）+ `e()`（停名称停留）：
             *   · `A/T.cs:492-496` —— 抬起事件 `A_f7` 的唯一处理就是这两句；
             *   · `A/T.cs:509-514` —— 未识别（intent == null）时名称框
             *     `a(!(intent==null | flag3) ? 1 : 0)` 直接归零，连字都不写；
             * 也就是说：**认出来**和**没认出来**，抬起那一拍屏幕上都只剩"已执行"的名称框
             * （未识别时连名称框都没有），轨迹一律不留。
             *
             * 我们此前在这里 `ShowUnrecognized` + `UnrecognizedHoldMs(250)`：
             * 轨迹变灰 + 「未识别」三个字一起挂 250ms。那是 v1.7.17 按用户要求
             * 加回来的**项目增量**（v1.7.8 曾照抄上游删干净），代价正是用户这次报的
             * "松手了线还赖在屏幕上"。250ms 是肉眼明显能看出的一档，和上游的 0 差得出来。
             *
             * 「灰色 + 一句话」这套笔**没有删**：按住超时（8 秒）那条还用它
             * （见 ShowHoldTimeout → ShowGrayFlash），那条属于上游没有的增量功能，
             * 用户 2026-12-04 明确要求过。 */
            HideOverlay(UnrecognizedHoldMs);
            if (extent >= opts.MinMove)
            {
                /* 未命中的原因必须写在明处（v1.7.105）：
                 * 原来只有一句「偏差 1.000」，读不出是"形状差 0.06"还是
                 * "折点数差 40 倍根本没比"——这两种的处置完全不同。
                 * 代价只在未命中这一笔上多跑一遍候选，命中路径不经过这里。 */
                string why = "";
                try
                {
                    var bucket = Candidates(Settings(), vk, app, includeWheel: false, _specialDesktop, _specialTaskbar)
                        .Where(g => g.Kind == "stroke").ToList();
                    why = "；" + GestureEngine.Explain(bucket, points, opts);
                }
                catch (Exception ex) { CoreLog.Swallow(ex, "手势未命中说明"); }
                CoreLog.Info($"手势未命中（偏差 {score:0.000}）{why}");
                GestureTrace.Write($"未命中明细：偏差={score:0.000} extent={extent:0.0} 点数={points.Count}{why}");
            }
        }
    }

    /// <summary>
    /// 松手命中：立刻执行动作，名称换「已执行」配色再收掉。
    /// </summary>
    private void FinishHit(MouseGesture hit, double px, double py, double score)
    {
        Execute(hit, px, py);
        SettleOverlay(hit, px, py);
        CoreLog.Info($"手势命中：{hit.Title(ActionCatalogTitle(hit))}（偏差 {score:0.000}）");
    }

    /// <summary>
    /// 立即执行（画到一半就命中）：动作当场下去，画面也**当场收**。
    /// 调用点在 UI 线程（轮询回调），这里直接碰覆盖层。
    ///
    /// ★ v1.7.112：退回上游行为。上游 <c>A/T.cs:497-527</c> 在识别到意图的那一刻
    /// 就把这一笔结算掉 —— 收轨迹、名称框按 FadeOutExecuted 淡出，没有"等松手"。
    /// 这里以前是 v1.7.11 那套「手指还按着就不许收」（`_immediateHoldVk` + 看门狗 +
    /// `HideOverlay` 的门），用户 2026-12-08 要求与上游一致，整套机制已删除。
    ///
    /// ⚠ 抬起仍然要吞（`_swallowUpVk`，在 ApplyImmediate 里设）—— 否则前台会收到
    /// 一个没有配对的 MouseUp。这跟"画面留多久"是两件事，别顺手一起删了。
    /// </summary>
    private void ImmediateHit(MouseGesture hit, double px, double py, double score)
    {
        Execute(hit, px, py);
        /* immediate: true —— 这一笔是「识别即执行」，走上游 A/T.cs:519 那一档淡出
         * （关掉「执行后淡出」时停 250ms；松手才执行的走 :540 的 50ms）。 */
        SettleOverlay(hit, px, py, immediate: true);
        CoreLog.Info($"手势立即执行：{hit.Title(ActionCatalogTitle(hit))}（偏差 {score:0.000}）");
    }

    private void Execute(MouseGesture g, double px, double py)
    {
        if (string.IsNullOrWhiteSpace(g.Action)) return;

        /* 练习模式（引导页「试一试」）：只报「认出来了」，**一个动作都不发**。
         *
         * 为什么挡在这里而不是别处：Execute 是所有执行路径的唯一出口 ——
         * 松手命中（FinishHit）、立即执行（ImmediateHit）、组合手势（TryChord）
         * 最后都走到这一行（见下面 UseCount 那段注释）。挡在出口就等于全挡，
         * 不会漏掉"画到一半就执行"那条立即执行的路径。
         *
         * 也不记 UseCount / LastUsed：练习的这一笔不该算进"用过几次"，
         * 否则用户刚装完软件，手势表里的排序就被一次试用污染了。 */
        if (!ShouldFireAction(_practiceMode))
        {
            RaiseGestureRecognized(g);
            return;
        }

        /* 使用次数：去重时"保留最有用的那一条"就靠它（见 GestureIdentity.RemoveDuplicates）。
         *
         * 记在这里，因为 Execute 是**所有执行路径的唯一出口**：松手命中（FinishHit）、
         * 立即执行（ImmediateHit）、组合手势（TryChord）最后都走到这一行；
         * 记在识别处会把"认出来但因为限流/暂停没执行"也算成用过。
         * 只在内存里 +1，落盘交给既有的保存时机（退出/改设置），不额外写盘。 */
        g.UseCount++;
        g.LastUsed = DateTime.Now;
        RaiseGestureRecognized(g);
        string action = g.Action;
        string arg = g.Arg;
        /* 老配置里可能残留上一个动作的参数（例如从 sendKeys 换成“直接搜索”）。
         * 不需要参数的动作必须把 Arg 清掉，否则 SearchSelection 会把残留串
         * 当成“显式关键词”，反而搜不到当前选中的文字。 */
        if (_host.Actions.Get(action) is { NeedsArg: false } actionInfo && actionInfo.Id != "customKey") arg = "";

        IntPtr target;
        lock (_gate)
        {
            target = _targetWindow;
            _targetWindow = IntPtr.Zero;
        }

        Interlocked.Exchange(ref _gestureSuppressUntil, Environment.TickCount64 + 700);

        Ui(() =>
        {
            void Run()
            {
                /* 现场：**真正发动作的那一瞬**前台是谁。
                 *
                 * 用户报「手势触发了、绑定的功能却没生效」（2026-11-30 12:53:56 的「退出」
                 * → Ctrl+W → 浏览器标签页没关）：判定和动作执行都有日志，唯独"键落到了
                 * 哪个程序上"没有 —— 而 customKey 的效果完全取决于前台是谁。
                 * 这一行必须在 InvokeAction **之前**取，因为动作自己会弹提示/抢前台，
                 * 事后取到的就不是收件人了。 */
                try
                {
                    GestureTrace.Write($"执行 {action} 前台={ForegroundExe()} " +
                                       $"目标窗口={(target != IntPtr.Zero ? WindowService.ClassNameOf(target) ?? "有" : "无")} " +
                                       $"参数={arg}");
                }
                catch (Exception ex) { CoreLog.Swallow(ex, "写手势执行轨迹"); }

                /* ★ 照抄 WGestures 2 的顺序（`SendKeysCommand.Execute` → `a.H.B(query.WinId)`）：
                 * 它在**发键之前**再把目标窗口切一次前台，而不是只在检查阶段切。
                 * 为什么这一下不能省：画手势那几百毫秒里焦点可能已经变了
                 * （浮层收起的动画、上一笔动作的提示条、系统弹出），
                 * 而快捷键型动作是发给"此刻的前台"的 —— 切晚了就等于发给别人。
                 * 上面那次 Activate 只决定"要不要投递到输入队列"，这一次才是"发给谁"。 */
                if (target != IntPtr.Zero)
                {
                    try { WindowService.Activate(target); }
                    catch (Exception ex) { CoreLog.Swallow(ex, "发键前再切一次目标窗口"); }
                }

                /* 手势名字松手时就浮在屏幕上了（「关闭」），动作再补一条
                 * 「已发送 Ctrl+W（未绑定应用，发给当前窗口）」等于同一件事说第二遍。
                 * 这一段里只放失败提示过去，成功的全部省掉。 */
                using (_host.QuietSuccess())
                {
                    try { _host.InvokeAction(action, arg); }
                    catch (Exception ex) { CoreLog.Swallow(ex, "执行手势动作"); }
                }

                /* 事后一眼：键到底进了哪个程序。和上面那行配对看，
                 * 就能分出"切不过去"（前后都是旧窗口）和"发了但程序不认"（前后都是目标）。 */
                try { GestureTrace.Write($"执行完 {action} 前台={ForegroundExe()}"); }
                catch (Exception ex) { CoreLog.Swallow(ex, "写手势执行轨迹"); }
            }

            /* 先切窗口再发键：快捷键型动作（Ctrl+W / Ctrl+C …）落在焦点窗口上，
             * 而画手势时那颗按键被我们吞了，焦点还停在上一个窗口。切过去
             * 等一帧，让目标窗口真的拿到焦点，再发键。 */
            if (target != IntPtr.Zero)
            {
                try
                {
                    if (WindowService.Activate(target))
                    {
                        /* 切完窗口不要睡 70ms：把动作排到输入优先级队列的下一拍，
                         * 既让焦点切换落地，又满足"松手立刻生效"。 */
                        var dispatcher = System.Windows.Application.Current?.Dispatcher;
                        if (dispatcher != null)
                            dispatcher.BeginInvoke(new Action(Run), DispatcherPriority.Input);
                        else
                            Run();
                        return;
                    }
                }
                catch (Exception ex) { CoreLog.Swallow(ex, "切到手势目标窗口"); }
            }

            Run();
        });
    }

    /// <summary>
    /// 指针是不是在任务栏/托盘上。Explorer 的托盘右键菜单不认注入的右键，
    /// 所以这里不接管；直接让 Explorer 自己处理。
    /// </summary>
    private static bool IsShellTaskbarAtCursor()
    {
        try
        {
            if (!NativeMethods.GetCursorPos(out var pt)) return false;
            var hwnd = NativeMethods.WindowFromPoint(pt);
            for (int i = 0; i < 2 && hwnd != IntPtr.Zero; i++)
            {
                var sb = new StringBuilder(64);
                if (NativeMethods.GetClassName(hwnd, sb, sb.Capacity) > 0)
                {
                    string cls = sb.ToString();
                    if (cls is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
                        or "NotifyIconOverflowWindow" or "TopLevelWindowForOverflowXamlIsland")
                        return true;
                }
                hwnd = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT);
            }

            /* 任务栏自动隐藏时，指针可能落在已经缩下去的空白处，
             * WindowFromPoint 拿不到 Shell_TrayWnd；底部这条带子直接让给 Explorer。
             *
             * ★ 2026-12-15：带子的底边取**指针所在显示器**的 bottom。
             * 以前用 `GetSystemMetrics(SM_CYSCREEN)` —— 那是**主屏高度**，
             * 于是：副屏摆在上方时它整块顶部 80px 被当成任务栏；
             * 副屏比主屏矮时贴近顶部的一大片被判成任务栏；
             * 副屏比主屏高时这条带子根本不可达（真实任务栏反而判不出来）。 */
            if (RectAt(pt.X, pt.Y, out _, out _, out _, out double monBottom)
                && monBottom > 0 && pt.Y >= monBottom - 80) return true;
        }
        catch { }
        return false;
    }

    /// <summary>
    /// 指针现在是不是压在「特殊目标」上（桌面 / 任务栏）。
    /// WGestures 2 的目标树里这两项不按 exe 匹配，而是按壳窗口匹配
    /// （类名 Progman / WorkerW / Shell_TrayWnd…），所以单独判一次。
    /// </summary>
    private static (bool Desktop, bool Taskbar) SpecialTargetsAt()
    {
        bool taskbar = IsShellTaskbarAtCursor();
        bool desktop = false;
        try
        {
            if (NativeMethods.GetCursorPos(out var pt))
            {
                IntPtr hwnd = NativeMethods.WindowFromPoint(pt);
                if (hwnd != IntPtr.Zero)
                {
                    string? cls = WindowService.ClassNameOf(hwnd);
                    if (cls == null || cls is "Progman" or "WorkerW" or "SHELLDLL_DefView")
                    {
                        IntPtr root = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT);
                        string? rootCls = root == IntPtr.Zero ? null : WindowService.ClassNameOf(root);
                        desktop = rootCls is "Progman" or "WorkerW";
                    }
                }
                else
                {
                    // 窗口底下什么都没有：就是桌面。
                    desktop = true;
                }
            }
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "判断特殊作用目标"); }
        return (desktop, taskbar);
    }

    /// <summary>
    /// 这一笔按下的「触发方式」键，格式和 WGestures 2 的 TriggerDef 一致：
    /// 普通按下是 <c>mouse:C</c>；在屏幕边角按下是 <c>edge:V:mouse:C</c>
    /// （V 是 RectEdge/RectCorner 的位掩码，见 <see cref="Wg2Triggers.MaskOfCorner"/>）。
    /// </summary>
    internal static string TriggerKeyOf(int vk, int cornerAt)
    {
        string mouse = Wg2Triggers.MouseKeyOfVk(vk);
        if (mouse.Length == 0) return "";
        return cornerAt == 0 ? mouse : "edge:" + Wg2Triggers.MaskOfCorner(cornerAt) + ":" + mouse;
    }

    /// <summary>鼠标位置下的顶层窗口；属于本进程（设置页/浮窗）时返回 0，不去切它。</summary>
    private static IntPtr RootWindowAtCursor()
    {
        try
        {
            if (!NativeMethods.GetCursorPos(out var pt)) return IntPtr.Zero;
            var hwnd = NativeMethods.WindowFromPoint(pt);
            if (hwnd == IntPtr.Zero) return IntPtr.Zero;

            hwnd = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT);
            if (hwnd == IntPtr.Zero) return IntPtr.Zero;

            NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == (uint)Environment.ProcessId) return IntPtr.Zero;
            return hwnd;
        }
        catch { return IntPtr.Zero; }
    }

    private static string ActionCatalogTitle(MouseGesture g)
        => ActionCatalog.TitleOf(g.Action) ?? "";

    // ───────────────────────── 查询 ─────────────────────────

    /// <summary>
    /// 这一次按下是否值得开一笔手势。只有真正可能触发的触发方式才拦：
    /// 角落手势看指针是否真在对应角落，笔画手势任何位置都可能画。
    /// 用不到的手势如果也拦，右键就会被迫走“吞掉 → 注入补发”，提权窗口里补发被
    /// UIPI 丢掉，表现就是右键菜单偶尔不弹。
    /// </summary>
    internal static bool CanStart(MouseGesture g, GestureOptions opts, int cornerAt) => g.Kind switch
    {
        "corner" => cornerAt != 0 && (g.Corner == 0 || g.Corner == cornerAt),
        "stroke" => true,
        /* 「沿边移动」（Kind=edge）也要开一笔才能识别：它和笔画一样是"按住键画一段"，
         * 区别只在最后按"整条是不是贴着同一条屏幕边"来判定（见 PickEdge）。
         * 以前这里把它漏掉了 —— 某颗键**只配了贴边手势**时，按下根本不开笔，
         * 那条手势永远轮不到 PickEdge，等于配了不生效。 */
        "edge" => true,
        /* 「按键触发」（Kind=tap，v1.7.120）：零笔画 —— 按下那一拍全齐（见 TryTap）。
         * 但它**不能**在这里无脑放行：这类手势大多带位置约束，
         * 位置不对时它一点机会都没有，放进候选只会让每一次中键都走
         * "吞掉 → 补发"（提权窗口里补发被 UIPI 丢掉 = 中键没反应）。
         * 所以它的判据放在调用点，由 TapCandidate 同时在"位置对不对"和
         * "是不是在等第二颗键"两件事上裁决。 */
        "tap" => false,
        _ => false
    };

    private static List<MouseGesture> Candidates(AppSettings settings, int vk, string app, bool includeWheel,
        bool desktop = false, bool taskbar = false, bool includeChords = false)
    {
        var list = new List<MouseGesture>();

        /* ★ 2026-12-03：遍历前先取快照（ToArray），别再直接 foreach 活集合。
         *
         * `settings.Gestures` 是界面线程随时会改的 List：用户在设置页里加一条手势、
         * 删一条、拖一下顺序，都会改它的版本号。而这个方法有 8 个调用点，
         * 其中 <see cref="PickStroke"/> 是**手势预判**这条路 —— 它在钩子回调里跑，
         * 和界面线程是两个线程。直接 foreach 一个正在被改的 List，会抛
         * <c>InvalidOperationException: Collection was modified</c>；
         * 预判里抛异常的表现不是"报错"，而是这一笔手势直接断掉（用户看到的是
         * "某个手势偶尔不生效"，而且只在打开设置页的时候复现）。
         *
         * 快照只多一次几十项的数组分配（手势是十几个到几十个的量级），
         * 换来的是"改配置期间手势照旧可用"。 */
        foreach (var g in settings.Gestures.ToArray())
        {
            /* `g == null` 不是防御性编程的摆设：`List<T>.ToArray()` **本身**也不是原子的
             * —— 它先读 `_size` 再拷数组，而界面线程的 `RemoveAt` 会先把 `_size` 减一、
             * 再把尾槽置成 `default(T)`（也就是 null）。两个线程正好卡在这两步之间时，
             * 拷出来的数组里就会有一个 null 槽位。
             * 引用读取是原子的，所以最坏只会读到 null，不会读到"半截对象"——
             * 容忍它一代而过，比让这一笔手势直接抛 NullReferenceException 强。
             * （自检 TestGestureCandidatesSnapshot 就是这么把这个形状压出来的：
             *   修之前 4000 次预判里 1400+ 次抛异常。） */
            if (g == null || !g.Enabled) continue;
            if (!includeChords && (g.Chord?.Length ?? 0) > 0) continue;   // 组合手势只在按住时点第二键触发
            if (GestureButtons.ToVk(g.Button) != vk) continue;
            if (!includeWheel && g.Kind == "wheel") continue;
            if (g.Kind == "stroke")
            {
                g.EnsurePattern();
                if (!g.HasPath && string.IsNullOrEmpty(g.Pattern)) continue;
            }
            if (!AppMatches(g, app, settings.GestureOptions, desktop, taskbar)) continue;
            list.Add(g);
        }
        return list;
    }

    /// <summary>
    /// 笔画匹配：应用手势优先。给某个程序单独配过的手势，先只在"这个程序的"里找；
    /// 找不到再退回全局的 —— 否则全局的"↑ 上滚"会抢在浏览器的"↑ 新标签页"前面。
    ///
    /// 识别只有一套：<see cref="GestureEngine"/>（WGestures 2 的笔画引擎）。
    /// 记过轨迹的手势直接比形状；只有方向串的存量手势由 <see cref="GesturePattern.Sketch"/>
    /// 把方向串画成等长折线，进同一个引擎、同一个阈值 —— v5.13 起没有
    /// "形状没中就退回方向串"的第二层判定，也不再出现两套刻度谁更像。
    ///
    /// 顺序是硬的：应用专属 → 全局 → 应用专属通配 → 全局通配。
    /// 这样"浏览器里 ↑ 是新标签、桌面 ↑ 是上滚"能同时成立，而通配只是兜底，
    /// 永远不会抢走一条真配了笔画的手势。
    /// </summary>
    internal static (MouseGesture? Hit, double Score) PickStroke(
        AppSettings settings, int vk, string app,
        IReadOnlyList<GestureMath.Pt> points, GestureOptions opts,
        bool desktop = false, bool taskbar = false)
        => PickStroke(settings, vk, app, points, opts, StartZoneMask(points), desktop, taskbar);

    /// <summary>
    /// 这一笔是从哪个边/角起手的（掩码，0 = 不在任何边角上）。
    ///
    /// 用**第一个点**判：它就是用户按下去的地方。没有用 <see cref="Wg2EdgeTrack"/>
    /// 那个有状态的对象 —— 识别是"事后"算的，再喂一次指针位置会把真实的边角状态搞乱。
    /// 判定规则看过 <see cref="Wg2EdgeTrack.ZoneOf"/>（和 O.cs 的进入分支逐条一致）。
    /// </summary>
    private static int StartZoneMask(IReadOnlyList<GestureMath.Pt> points)
    {
        if (points == null || points.Count == 0) return 0;
        var p = points[0];
        if (!RectAt(p.X, p.Y, out double left, out double top, out double right, out double bottom))
            return 0;
        return Wg2EdgeTrack.ZoneOf(left, top, right, bottom, p.X, p.Y);
    }

    /// <summary>
    /// <param name="startMask">这一笔的起手边/角掩码，见 <see cref="StartZoneMask"/>。</param>
    /// <param name="desktop">按下那一刻指针在桌面上（决定「桌面」特殊目标的手势是否进候选）。</param>
    /// <param name="taskbar">同上，任务栏。</param>
    internal static (MouseGesture? Hit, double Score) PickStroke(
        AppSettings settings, int vk, string app,
        IReadOnlyList<GestureMath.Pt> points, GestureOptions opts, int startMask,
        bool desktop = false, bool taskbar = false)
    {
        var strokes = Candidates(settings, vk, app, includeWheel: false, desktop, taskbar)
            .Where(g => g.Kind == "stroke")
            .ToList();
        foreach (var g in strokes) g.EnsurePattern();

        return MatchLayered(strokes, points, opts, startMask);
    }

    /// <summary>
    /// 在一批笔画候选里按**起手位置分层**挑最像的一条。
    ///
    /// 分成四轮（+ 通配兜底），顺序是硬的：
    /// <list type="number">
    /// <item>应用专属 + 起手约束对上了；</item>
    /// <item>全局 + 起手约束对上了；</item>
    /// <item>应用专属、无起手约束；</item>
    /// <item>全局、无起手约束；</item>
    /// </list>
    ///
    /// ★ v1.7.116 为什么要有前两轮：「休眠」（左边缘 + ↓→）和「关闭」（↓→）
    /// 形状完全相同（probe 实测距离 0.0000）。以前只有"应用专属 → 全局"两档，
    /// 两条只能靠列表顺序决胜负，各 1/3 的识别率、互相认成对方。
    /// WG2 那边它们不是同一条（第一步 MoveToEdgeCorner，位置不对就不可比），
    /// 所以让"约束真的对上了"的独占一轮：左边起手画 ↓→ 是休眠，
    /// 屏幕中间画 ↓→ 是关闭。
    ///
    /// 抽成独立方法是为了让 `--gesture-probe` 走**同一份**分层 ——
    /// 诊断自己再写一遍迟早会和运行期漂开，那比不诊断更糟。
    /// </summary>
    internal static (MouseGesture? Hit, double Score) MatchLayered(
        List<MouseGesture> strokes, IReadOnlyList<GestureMath.Pt> points,
        GestureOptions opts, int startMask)
        => MatchLayered(strokes, points, opts, GestureEngine.ZoneOfMask(startMask));

    /// <summary>
    /// <param name="zone">已经解好的起手边/角（`--gesture-probe` 用这条路，
    /// 它要模拟"从这条手势自己要求的那个位置起手"）。</param>
    /// </summary>
    internal static (MouseGesture? Hit, double Score) MatchLayered(
        List<MouseGesture> strokes, IReadOnlyList<GestureMath.Pt> points,
        GestureOptions opts, InputPlus.Core.Gestures.WG.WgCorner zone)
    {
        bool IsScoped(MouseGesture g) => !string.IsNullOrWhiteSpace(g.AppPath);

        var scopedStarted = strokes.Where(g => IsScoped(g) && g.HasStartConstraint).ToList();
        var globalStarted = strokes.Where(g => !IsScoped(g) && g.HasStartConstraint).ToList();
        var scopedPlain = strokes.Where(g => IsScoped(g) && !g.HasStartConstraint).ToList();
        var globalPlain = strokes.Where(g => !IsScoped(g) && !g.HasStartConstraint).ToList();

        foreach (var bucket in new[] { scopedStarted, globalStarted, scopedPlain, globalPlain })
        {
            if (bucket.Count == 0) continue;
            var (hit, score) = MatchWithScope(bucket, points, opts, zone);
            if (hit != null) return (hit, score);
        }

        /* ③④ 通配 * 永远最后，不会抢走一条真配了笔画的手势。
         * 通配按定义没有形状，也就不会有起手约束，只可能落在 plain 两个桶里。 */
        foreach (var bucket in new[] { scopedPlain, globalPlain })
        {
            var wild = bucket.Where(g => g.IsWildcard).ToList();
            if (wild.Count == 0) continue;
            /* 通配就是"随便什么形状都算"：不看形状、不打分，直接命中第一条。
             * 它会走到这里，本身就意味着前面没有任何一条真配了形状的手势接住这一笔。 */
            return (wild[0], 0);
        }

        return (null, 1);
    }


    // ───────────────────────── 多步 / 贴边 / 双击角落（v1.5.0） ─────────────────────────

    /* 多步手势里的「按一组键」：钩子把每个按键旁观着报过来，这里攒成一步。
     * 只记修饰键之外的键 —— 单按 ctrl 不算一步。 */
    private readonly List<int> _keysDown = new();

    private static bool IsModifierVk(int vk) => vk is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C
        or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5;

    /// <summary>把按住的键拼成 ctrl+shift+k 这种写法（认不出的键返回空串）。</summary>
    private static string ComboText(IEnumerable<int> down)
    {
        bool ctrl = false, shift = false, alt = false, win = false;
        int main = 0;

        foreach (int vk in down)
        {
            switch (vk)
            {
                case 0x11: case 0xA2: case 0xA3: ctrl = true; break;
                case 0x10: case 0xA0: case 0xA1: shift = true; break;
                case 0x12: case 0xA4: case 0xA5: alt = true; break;
                case 0x5B: case 0x5C: win = true; break;
                default: main = vk; break;
            }
        }

        if (main == 0) return "";
        string name = KeyName.NameOf(main) ?? "";
        if (name.Length == 0) return "";

        var parts = new List<string>(5);
        if (ctrl) parts.Add("ctrl");
        if (shift) parts.Add("shift");
        if (alt) parts.Add("alt");
        if (win) parts.Add("win");
        parts.Add(name);

        CustomKeyRunner.TryNormalize(string.Join("+", parts), out string canonical, out _);
        return canonical.Length > 0 ? canonical : string.Join("+", parts);
    }

    /// <summary>
    /// 按键旁观：多步手势正在等「按一组键」时，把松手的那一组记成一步。
    ///
    /// 不吞键 —— 多步手势是"看着你操作"，不是"接管你的键盘"：
    /// 被按的那组键该发到哪里还是发到哪里（WG2 的多步手势也是这个行为）。
    /// </summary>
    private void OnKeySeen(int vk, bool down, bool injected)
    {
        if (injected) return;

        lock (_gate)
        {
            if (down)
            {
                if (!_keysDown.Contains(vk)) _keysDown.Add(vk);
                return;
            }

            bool was = _keysDown.Remove(vk);
            if (!_active || !_multiExpected) return;
            if (!was || IsModifierVk(vk)) return;

            /* 松手才算"按完了这一组"：先按住 ctrl 再按 a，松 a 时才成步。 */
            string combo = ComboText(_keysDown.Concat(new[] { vk }));
            if (combo.Length == 0) return;

            if (_stepsDrawn.Count < GestureStep.MaxSteps)
                _stepsDrawn.Add(new GestureStep { Kind = "key", Key = combo });
            _segStart = _points.Count;
        }
    }

    /// <summary>把当前待识别的一小段切成一步（锁内调用，只碰字段不算界面）。</summary>
    private void CloseStepLocked(double px, double py, int minMove)
    {
        if (_points.Count - _segStart < 2) return;

        var seg = new List<GestureMath.Pt>(_points.Count - _segStart);
        for (int i = _segStart; i < _points.Count; i++) seg.Add(_points[i]);
        _segStart = _points.Count;

        double extent = GestureMath.Extent(seg);
        if (extent < 1) return;

        var opts = Settings().GestureOptions;
        int corner = CornerAt(px, py, opts.CornerSize);
        int edge = EdgeAt(px, py, opts.EdgeSize);

        GestureStep step;
        if (extent < minMove && corner != 0)
        {
            step = new GestureStep { Kind = "corner", Corner = corner };
        }
        else if (extent >= minMove && edge != 0 && HugsEdge(seg, edge, opts.EdgeSize))
        {
            step = new GestureStep { Kind = "edge", Edge = edge };
        }
        else if (extent >= minMove)
        {
            step = new GestureStep
            {
                Kind = "stroke",
                /* 多步手势的每一小段也存校正后的形状（同一条入口规则）。 */
                Path = GestureMath.ToFlat(GestureMath.Normalize(StrokeCanonicalizer.Canonicalize(seg)))
            };
        }
        else
        {
            return;   // 太短、也不在角上：当手抖丢掉
        }

        if (_stepsDrawn.Count < GestureStep.MaxSteps) _stepsDrawn.Add(step);
        /* ⚠ 这里**绝不能清覆盖层轨迹**（v1.7.17 修的现场，用户连报三次）。
         *
         * 以前这一行是 `Ui(() => _overlay?.ClearTrail())`，注释写着"这一步已经切走了，
         * 覆盖层从这儿重新画，免得看着像一笔"。问题是：
         *   · `_multiExpected` 是"这个键的候选里**有任意一条**多步手势" —— 不是
         *     "用户正在画多步手势"。所以只要候选表里有一条多步手势，**每一笔**都进多模式；
         *   · 于是用户画完一段、**手停 300ms**（很自然），轨迹就被整条擦掉，
         *     而名称框还挂着 —— 表现就是"没松手，手势自己消失了"。
         * 日志现场（%TEMP%\inputplus-gesture.log）：
         *     22:32:42.589  ClearTrail caller=<CloseStepLocked>b__143_0
         *
         * 切步只是**识别用的切分**（`_segStart` 往后挪），画面没有任何理由跟着清空：
         * 用户的心理模型是"我还没松手，这条线就该一直在"。 */
        GestureTrace.Write($"CloseStepLocked: 记下第 {_stepsDrawn.Count} 步（轨迹保留，不清屏）");
    }

    /// <summary>
    /// 作用域层级，顺序照抄 WGestures 2 的 `P.Level()`：
    /// 全局 0（`a.R`=10）、分组 1（`a.r`=100）、程序 2（`a.S`=1000）、
    /// 特殊目标（桌面/任务栏）3（`a.s`=10000，`B/F.cs:67-82`）。
    /// 数值不用照抄，**顺序**必须照抄：越大越具体、越优先。
    /// </summary>
    internal static int ScopeRank(MouseGesture g)
    {
        if (string.IsNullOrWhiteSpace(g.AppPath)) return 0;
        if (g.AppPath.StartsWith("special:", StringComparison.OrdinalIgnoreCase)) return 3;
        return g.AppPath.StartsWith("group:", StringComparison.OrdinalIgnoreCase) ? 1 : 2;
    }

    /// <summary>
    /// 同形手势按目标层级择优（对照 WG2 的 A/m.cs:478）：两条手势画得一样像时，
    /// 作用域更具体的那个赢 —— 特殊目标(桌面/任务栏) &gt; 具体程序 &gt; 分组 &gt; 全局。
    /// 分桶顺序（应用专属先于全局）不变，这里只处理"同一个桶里也有层级"的情况。
    ///
    /// **判据照抄上游 `A/m.cs:496-533`**（v1.7.124）：
    /// <list type="number">
    /// <item>每一档只留分数最好的那一条（`:501-505` 的 `A_f21`）；</item>
    /// <item>按档位升序走一遍（`:100` 的比较器 `A_f2`）；</item>
    /// <item>分数**严格**更好就换（`:523` 的 `num2 &lt; tuple.Item3`）；
    ///       否则看"近似"：`min(两条模板的形状距离, |Δ分数|) &lt; 0.01` 也换（`:521-525`）。</item>
    /// </list>
    ///
    /// 第三条是 WG2 的"近似即认更具体的目标"：程序里的「↑」和全局的「↑」形状一模一样时，
    /// 分数差多少都该算程序的 —— 以前这里是"不比最优差 0.02 就赢"，
    /// 那是一条拍脑袋的容差，不是上游的判据（0.01 与"形状距离"这半个维度都没有）。
    /// </summary>
    internal static (MouseGesture? Hit, double Score) MatchWithScope(
        List<MouseGesture> bucket, IReadOnlyList<GestureMath.Pt> points, GestureOptions opts,
        InputPlus.Core.Gestures.WG.WgCorner startZone = InputPlus.Core.Gestures.WG.WgCorner.None)
    {
        var (hit, score) = GestureEngine.Match(bucket, points, opts, false, startZone);
        if (hit == null) return (null, score);

        double threshold = Math.Max(GestureEngine.ThresholdOf(opts, false), 1e-6);

        /* ① 每一档留一条最优。d 顺手算一次就存下来 —— 下面还要拿它做 |Δ分数|，
         *    重复算一遍等于把每条候选的 DP 再跑一次（钱包手势 20 条就是 20 次）。 */
        var perRank = new Dictionary<int, (MouseGesture G, double D)>();
        foreach (var g in bucket)
        {
            if (g == null || g.IsWildcard) continue;
            if (!GestureEngine.CanMatch(g)) continue;

            double d = ReferenceEquals(g, hit)
                ? GestureEngine.Distance(hit, points, startZone)
                : GestureEngine.Distance(g, points, startZone);
            if (!(d <= threshold)) continue;      // 上游 `if (!(num > b()))` 的反面

            int rank = ScopeRank(g);
            /* 同分时后到的赢（上游 `num <= value.Item3` 也是 `<=`）。 */
            if (!perRank.TryGetValue(rank, out var cur) || d <= cur.D) perRank[rank] = (g, d);
        }

        /* 只有一档（绝大多数情况：一桶里全全局、或全程序）就照 Match 的结论，
         * 不要再走一遍"近似"—— 那会在同一档内部凭空改变平局的结果。 */
        if (perRank.Count <= 1) return (hit, score);

        var order = new List<KeyValuePair<int, (MouseGesture G, double D)>>(perRank);
        order.Sort((a, b) => a.Key.CompareTo(b.Key));

        MouseGesture best = order[0].Value.G;
        double bestDistance = order[0].Value.D;

        for (int i = 1; i < order.Count; i++)
        {
            var (g, d) = order[i].Value;
            if (PreferHigherScope(d, bestDistance, TemplateDistance(g, best)))
            {
                best = g;
                bestDistance = d;
            }
        }

        return (best, bestDistance / threshold);
    }

    /// <summary>
    /// 「更高档位要不要赢」这一拍，逐字照抄上游 `A/m.cs:521-525`：
    /// <c>if (num2 &lt; tuple.Item3 || val &lt; C())</c>，其中
    /// <c>val = min(模板距离, |Δ分数|)</c>、<c>C() = 0.01</c>。
    ///
    /// 抽成纯函数是为了自检能直接钉边界：`< 0.01` 与 `&lt;= 0.01` 差一条边界，
    /// 少一个等号就会让"刚好近似"变成"不近似"，而这种差别在真鼠标上要几百笔才撞一次。
    /// </summary>
    /// <param name="dNext">更高档位那条的原始距离。</param>
    /// <param name="dBest">当前最优的原始距离。</param>
    /// <param name="templateDistance">两条模板之间的形状距离；+∞ = 比不了（不参与近似）。</param>
    internal static bool PreferHigherScope(double dNext, double dBest, double templateDistance)
        => dNext < dBest || Math.Min(templateDistance, Math.Abs(dNext - dBest)) < ScopeTieEpsilon;

    /// <summary>
    /// 「近似」判据的门槛（上游 `A/m.cs:129` 的 `a_f = 0.01`，setter 在 `:328`）。
    /// 和 <see cref="GestureEngine"/> 的距离用同一把尺：上游的 `b()` 阈值也是 0.05
    /// （`A/m.cs:126`），我们的 `WgThreshold` 默认值就是 0.05，所以这个 0.01
    /// 可以原样搬过来，不需要换算。
    /// </summary>
    internal const double ScopeTieEpsilon = 0.01;

    /// <summary>
    /// 两条**模板**之间的形状距离（上游 `A/m.cs:521` 的 `GestureIntent2.Gesture.A(GestureIntent1.Gesture)`）。
    /// 任意一条带起手约束时返回 +∞ —— 比较两步路径要一个真实的起手边角，
    /// 拿"此刻的边角"凑上去，等于把两步路径和普通路径混着比，
    /// 那种"近似"是假的，宁可只按分数判。
    /// </summary>
    private static double TemplateDistance(MouseGesture a, MouseGesture b)
    {
        if (a.HasStartConstraint || b.HasStartConstraint) return double.PositiveInfinity;
        if (!a.HasPath || !b.HasPath) return double.PositiveInfinity;
        if (ReferenceEquals(a, b)) return 0;
        /* 方向照抄引擎：模板是 receiver、另一条的路径当 drawn（见 GestureEngine.Distance）。 */
        double d = GestureEngine.Distance(b, a.Points());
        return double.IsNaN(d) ? double.PositiveInfinity : d;
    }

    /// <summary>
    /// 一步与模板一步的距离：类型必须一样；笔画比形状（同一套 WG 引擎、同一个阈值），
    /// 按键比组合，滚轮比方向，角落/边比编号。任何一项对不上就是无穷远。
    /// </summary>
    internal static double StepDistance(MouseGesture g, IReadOnlyList<GestureStep> drawn, GestureOptions opts)
    {
        if (g?.Steps == null || drawn == null || g.Steps.Count != drawn.Count) return double.MaxValue;

        double threshold = Math.Max(GestureEngine.ThresholdOf(opts, false), 1e-6);
        double worst = 0;

        for (int i = 0; i < drawn.Count; i++)
        {
            var t = g.Steps[i];
            var d = drawn[i];
            string tk = (t.Kind ?? "").Trim().ToLowerInvariant();
            string dk = (d.Kind ?? "").Trim().ToLowerInvariant();
            if (tk != dk) return double.MaxValue;

            switch (tk)
            {
                case "stroke":
                {
                    if (!t.HasPath || !d.HasPath) return double.MaxValue;
                    var tpl = new MouseGesture { Kind = "stroke", Path = new List<int>(t.Path) };
                    if (!GestureEngine.CanMatch(tpl)) return double.MaxValue;
                    double dist = GestureEngine.Distance(tpl, d.Points());
                    if (double.IsNaN(dist) || dist > threshold) return double.MaxValue;
                    worst = Math.Max(worst, dist / threshold);
                    break;
                }
                case "corner":
                    if (t.Corner != 0 && d.Corner != 0 && t.Corner != d.Corner) return double.MaxValue;
                    break;
                case "edge":
                    if (t.Edge != 0 && d.Edge != 0 && t.Edge != d.Edge) return double.MaxValue;
                    break;
                case "key":
                    if (!string.Equals(
                            CustomKeyRunner.Canonical(t.Key),
                            CustomKeyRunner.Canonical(d.Key),
                            StringComparison.OrdinalIgnoreCase))
                        return double.MaxValue;
                    break;
                case "scroll":
                    if (t.Wheel != 0 && d.Wheel != 0 && Math.Sign(t.Wheel) != Math.Sign(d.Wheel))
                        return double.MaxValue;
                    break;
                default:
                    return double.MaxValue;
            }
        }

        return worst;
    }

    /// <summary>
    /// 多步手势识别：步数一样、每一步都对得上，取最像的那一条。
    /// 只比"序列"，不做单笔手势那套闭环变体 —— 多步手势本来就没有闭环容错的余地。
    /// </summary>
    internal static (MouseGesture? Hit, double Score) PickSteps(
        AppSettings settings, int vk, string app, IReadOnlyList<GestureStep> steps, GestureOptions opts,
        bool desktop = false, bool taskbar = false)
    {
        if (steps == null || steps.Count < 2) return (null, 1);

        MouseGesture? best = null;
        double bestScore = 1;
        foreach (var g in Candidates(settings, vk, app, includeWheel: false, desktop, taskbar, includeChords: true))
        {
            if (!g.HasSteps || g.Steps.Count != steps.Count) continue;
            double score = StepDistance(g, steps, opts);
            if (score >= 1) continue;
            if (best == null || score < bestScore)
            {
                best = g;
                bestScore = score;
            }
        }

        return best == null ? (null, 1) : (best, bestScore);
    }

    /// <summary>「沿边移动」：整条轨迹都贴着同一条屏幕边，长度也够。</summary>
    internal static (MouseGesture? Hit, double Score) PickEdge(
        AppSettings settings, int vk, string app, IReadOnlyList<GestureMath.Pt> points, GestureOptions opts,
        bool desktop = false, bool taskbar = false)
    {
        if (points == null || points.Count < 2) return (null, 1);

        /* 带宽：用户配的 EdgeSize（出厂 3）只该当"多敏感"，不该当"必须像素级贴边"。
         * 3px 的带子在真实鼠标下几乎不可能整笔待在里面，所以这里给一个 8px 的地板。 */
        int band = Math.Max(8, opts.EdgeSize);

        /* 从**终点**认边（用户最后停在哪条边就是哪条），认不到再看起点 —— 单向滑到边上的手势，
         * 起点还在屏幕中间，只看终点会漏；反过来只看起点会漏"从中间滑到边上"的那种。 */
        var first = points[0];
        var last = points[^1];
        int edge = EdgeAt(last.X, last.Y, band);
        if (edge == 0) edge = EdgeAt(first.X, first.Y, band);
        if (edge == 0 || !HugsEdge(points, edge, band)) return (null, 1);

        var hit = Candidates(settings, vk, app, includeWheel: false, desktop, taskbar)
            .FirstOrDefault(g => g.Kind == "edge" && (g.Edge == 0 || g.Edge == edge));
        return hit == null ? (null, 1) : (hit, 0);
    }

    /// <summary>
    /// 整条轨迹是不是都在这条边的带宽里。
    ///
    /// 允许少量采样点出带（手画的线不可能一帧都不抖）：出带比例超过 15% 才判不贴边。
    /// 以前要求**全部**点都在带内，等于只有拿尺子画才认得出贴边手势。
    /// </summary>
    internal static bool HugsEdge(IReadOnlyList<GestureMath.Pt> points, int edge, int size)
    {
        if (points == null || points.Count == 0 || edge == 0) return false;

        int inside = 0;
        foreach (var p in points)
            if (EdgeAt(p.X, p.Y, size) == edge) inside++;

        /* 太短的轨迹（少于 3 个采样点）没有统计意义，按"全部在带内"处理。 */
        if (points.Count < 3) return inside == points.Count;
        return inside >= 3 && inside >= (int)Math.Ceiling(points.Count * 0.85);
    }

    /// <summary>贴边连点两下：WG2 用它把"点在边附近"当成角落手势（A/K.cs:505）。</summary>
    private bool IsEdgeDoubleTap(double px, double py, GestureOptions opts)
    {
        long last;
        GestureMath.Pt pt;
        lock (_gate)
        {
            last = _lastTapAt;
            pt = _lastTapPt;
        }

        if (last == 0 || Environment.TickCount64 - last > 420) return false;
        double dx = px - pt.X, dy = py - pt.Y;
        if (dx * dx + dy * dy > 900) return false;      // 30px 以内算同一下
        return EdgeAt(px, py, Math.Max(opts.EdgeSize, 24)) != 0;
    }

    /// <summary>离指针最近的那个角：1 左上、2 右上、3 左下、4 右下、0 不知道在哪儿。</summary>
    internal static int NearestCorner(double px, double py)
    {
        /* 用**指针所在显示器**的矩形，不是整个虚拟桌面的外接矩形（见 RectAt 的注释）。
         * 拿不到显示器（锁屏/登录界面期间 GetCursorPos 也会失败，见 TryCursorPos）
         * 就返回 0 = "不知道"，不猜：猜错的代价是执行**别的角**上那条手势。 */
        if (!RectAt(px, py, out double left, out double top, out double right, out double bottom))
            return 0;

        bool leftHalf = px - left <= right - px;
        bool topHalf = py - top <= bottom - py;
        return topHalf ? (leftHalf ? 1 : 2) : (leftHalf ? 3 : 4);
    }

    private static MouseGesture? CornerCandidateFor(List<MouseGesture> candidates, int corner) =>
        candidates.FirstOrDefault(g => g.Kind == "corner" && (g.Corner == 0 || g.Corner == corner));

    /// <summary>
    /// 这条手势在这个程序里算不算数。作用域为空 = 全局，任何程序都算。
    /// 分组作用域（group:xxx）按组里的程序列表匹配 —— 这是 WGestures 分组的本意：
    /// 一组程序共用一套手势，不是给组另存一份。
    ///
    /// <paramref name="desktop"/> / <paramref name="taskbar"/>：指针此刻是不是压在
    /// 桌面上/任务栏上（同一拍算出来的，见 <see cref="SpecialTargetsAt"/>）。
    /// WGestures 2 里「桌面」「任务栏」是不看 exe 的独立目标
    /// （`B/F.cs:67-82` 按 `WinDesktopTarget` / `WinTaskbarTarget` 判壳窗口），
    /// 所以它们跟 `explorer.exe` 的应用程序手势**同时**在候选里，靠 Level 分胜负。
    /// </summary>
    internal static bool AppMatches(MouseGesture g, string foreground, GestureOptions options,
        bool desktop = false, bool taskbar = false)
    {
        if (string.IsNullOrWhiteSpace(g.AppPath)) return true;
        if (g.AppPath.StartsWith("special:", StringComparison.OrdinalIgnoreCase))
        {
            /* `special:desktop` / `special:taskbar`（见 `GestureTarget.DesktopId/TaskbarId`）。
             * 认不出的特殊作用域一律不匹配 —— 宁可这条手势不生效，
             * 也不要让它变成"在任何地方都生效"的第二个全局层。 */
            if (g.AppPath.Equals(GestureTarget.DesktopId, StringComparison.OrdinalIgnoreCase)) return desktop;
            if (g.AppPath.Equals(GestureTarget.TaskbarId, StringComparison.OrdinalIgnoreCase)) return taskbar;
            return false;
        }
        if (g.AppPath.StartsWith("group:", StringComparison.OrdinalIgnoreCase))
        {
            var group = options.TargetList?.FirstOrDefault(t =>
                string.Equals(t.Id, g.AppPath, StringComparison.OrdinalIgnoreCase));
            if (group?.Members == null || group.Members.Count == 0) return false;
            return group.Members.Any(m => SameApp(m, foreground));
        }
        return SameApp(g.AppPath, foreground);
    }

    /// <summary>这个程序是否被用户设成“所有手势都不触发”。</summary>
    private bool IsTargetDisabled(string? app)
    {
        if (string.IsNullOrWhiteSpace(app)) return false;
        var disabled = Settings().GestureOptions.DisabledTargets;
        if (disabled == null || disabled.Count == 0) return false;
        foreach (string target in disabled)
            if (SameApp(target, app)) return true;
        return false;
    }

    /// <summary>
    /// 两条"程序标识"算不算同一程序。判据只有一份 —— 见
    /// <see cref="GestureTriggerMap.SamePathOfRule"/>：**规则里带路径就按全路径比**，
    /// 只有规则本身只写了文件名时才退化成裸名比较。
    ///
    /// 以前这里无条件比文件名主干，于是"禁用手势"与应用程序作用域都会跨同名 exe 泄漏
    /// （见那条注释）。参数顺序必须保持 (规则, 目标)，反过来会让裸名那一支失效。
    /// </summary>
    private static bool SameApp(string? a, string? b) => GestureTriggerMap.SamePathOfRule(a, b);

    private static MouseGesture? CornerCandidate(List<MouseGesture> candidates, double px, double py, int size)
    {
        int corner = CornerAt(px, py, size);
        if (corner == 0) return null;
        return candidates.FirstOrDefault(g => g.Kind == "corner" && (g.Corner == 0 || g.Corner == corner));
    }

    /// <summary>指针在哪个角：1 左上、2 右上、3 左下、4 右下、0 不在角上。</summary>
    public static int CornerAt(double px, double py, int size)
        => RectAt(px, py, out double left, out double top, out double right, out double bottom)
            ? CornerIn(left, top, right, bottom, px, py, size)
            : 0;

    /// <summary>
    /// 角判定的**纯函数**（矩形由调用方给）：1 左上、2 右上、3 左下、4 右下、0 不在角上。
    ///
    /// 为什么从 <see cref="CornerAt"/> 里拆出来：`CornerAt` 要问系统要显示器，
    /// 而双屏下的行为恰恰是要盯的东西（见 <see cref="RectAt"/> 的注释）——
    /// 拆成纯函数才能在自检里喂一组假的显示器矩形，不用真的插两块屏。
    ///
    /// `size` 是用户的「角落大小」（`opts.CornerSize`），**不是** `Wg2EdgeTrack`
    /// 那套 6/16/20 的迟滞 —— 那是另一台状态机，两者不该混。
    /// </summary>
    internal static int CornerIn(double left, double top, double right, double bottom,
        double px, double py, int size)
    {
        bool nearLeft = px <= left + size;
        bool nearRight = px >= right - size;
        bool nearTop = py <= top + size;
        bool nearBottom = py >= bottom - size;

        if (nearLeft && nearTop) return 1;
        if (nearRight && nearTop) return 2;
        if (nearLeft && nearBottom) return 3;
        if (nearRight && nearBottom) return 4;
        return 0;
    }

    /// <summary>指针贴着哪条屏幕边：1 上、2 右、3 下、4 左、0 不在边上。</summary>
    public static int EdgeAt(double px, double py, int size)
        => RectAt(px, py, out double left, out double top, out double right, out double bottom)
            ? EdgeIn(left, top, right, bottom, px, py, size)
            : 0;

    /// <summary>边判定的纯函数（见 <see cref="CornerIn"/>；顺序就是优先级：上→右→下→左）。</summary>
    internal static int EdgeIn(double left, double top, double right, double bottom,
        double px, double py, int size)
    {
        bool nearLeft = px <= left + size;
        bool nearRight = px >= right - size;
        bool nearTop = py <= top + size;
        bool nearBottom = py >= bottom - size;

        if (nearTop) return 1;
        if (nearRight) return 2;
        if (nearBottom) return 3;
        if (nearLeft) return 4;
        return 0;
    }

    /// <summary>桌面、任务栏这类壳窗口不算"应用"，匹配手势时仍按活动窗口算。</summary>
    private static readonly HashSet<string> ShellClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
    };

    /// <summary>
    /// 这一次手势该作用在哪个窗口上 —— 由设置里的「手势作用目标」决定。
    /// 返回 (程序路径, 执行动作前要切过去的窗口)：
    ///   · pointer（默认）= 指针下方的应用，同时把那个窗口记成目标窗口，执行前切过去；
    ///   · active = 当前活动窗口，目标窗口留空 —— 不切窗口，动作直接发给焦点窗口。
    ///
    /// 指针底下是桌面/任务栏、或者拿不到进程路径时退回活动窗口：
    /// 否则用户一旦在「作用目标」里禁用了 explorer.exe，桌面上就再也画不出手势。
    /// </summary>
    internal static (string App, IntPtr Window) ResolveTarget(GestureOptions opts)
    {
        if (opts is not { UsesPointerTarget: true }) return (ForegroundExe(), IntPtr.Zero);

        IntPtr hwnd = RootWindowAtCursor();
        if (hwnd == IntPtr.Zero) return (ForegroundExe(), IntPtr.Zero);

        string? cls = WindowService.ClassNameOf(hwnd);
        if (cls != null && ShellClasses.Contains(cls)) return (ForegroundExe(), IntPtr.Zero);

        string exe = ExeOfWindow(hwnd);
        return exe.Length == 0 ? (ForegroundExe(), IntPtr.Zero) : (exe, hwnd);
    }

    /// <summary>自检用：按指定作用目标解析一次，只读、不改任何运行状态。</summary>
    internal static (string App, IntPtr Window) ResolveTargetForTest(string mode) =>
        ResolveTarget(new GestureOptions { TargetMode = mode });

    private static string ExeOfWindow(IntPtr hwnd)
    {
        try
        {
            if (hwnd == IntPtr.Zero) return "";
            NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
            return pid == 0 ? "" : WindowService.GetProcessPath(pid);
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "取窗口程序路径");
            return "";
        }
    }

    private static string ForegroundExe() => ExeOfWindow(WindowService.Foreground);

    private AppSettings Settings() => _host.Settings;

    // ───────────────────────── 覆盖层 ─────────────────────────

    private void Ui(Action action)
    {
        var app = Application.Current;
        if (app == null) return;
        try
        {
            if (app.Dispatcher.CheckAccess()) action();
            else app.Dispatcher.BeginInvoke(action);
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "手势界面调度"); }
    }

    /// <summary>
    /// 懒建覆盖层（**每台显示器一个窗口**，见 <see cref="GestureOverlayHost"/>）。
    ///
    /// 建窗时机仍然是"第一次真的起手"：4K 上每块整屏位图 31.64 MB，托盘常驻一整天
    /// 只划两三笔的用法不该为它常驻；空闲 3 分钟没有新轨迹会整批关掉（见
    /// <see cref="CloseIdleOverlay"/>）。
    /// </summary>
    private GestureOverlayHost EnsureOverlayHost()
    {
        if (_overlayHost != null) return _overlayHost;

        /* 只能在界面线程上建：WPF 对象绑定在创建它的 Dispatcher 上。从钩子线程
         * new 出来的窗口，之后每次 Show() 都会抛线程亲和性异常，而那条异常会被
         * Ui() 吞掉 —— 表现就是"从此以后每笔手势都画得出来、但一个像素都不显示"。
         * 现在所有调用点都在 Ui() 里；这里留一道闸，越界就记日志并放弃这一次
         * （host 内部也有一道同样的闸，见 GestureOverlayHost.AssertUiThread）。 */
        if (Application.Current is { } app && !app.Dispatcher.CheckAccess())
        {
            CoreLog.Warn("[手势] 覆盖层被非界面线程创建，已忽略（轨迹这一笔不会显示）");
            throw new InvalidOperationException("GestureOverlayHost 必须在界面线程创建");
        }

        var host = new GestureOverlayHost();

        /* Closed 一定要把字段置空：EnsureOverlayHost 靠它判断"要不要重建"。
         * 空闲关闭走的就是 Close()，不置空的话下一次起手会拿到一组已销毁的窗口
         * （Show 抛 ObjectDisposedException，而它会被 Ui() 吞掉 —— 表现是"手势从此不显示"）。
         * host 在**第一块**表面关闭时把整组一起收，所以这里只需要处理一次。 */
        host.Closed += (_, _) =>
        {
            _overlayIdle.Cancel(OverlayIdleKey);
            if (ReferenceEquals(_overlayHost, host)) _overlayHost = null;
        };

        /* 可见性就是"用没用"的信号：
         *   · 任意一台屏显示 → 取消倒计时（正在用，别关）；
         *   · 全部隐藏 → 重新开始 3 分钟倒计时（一笔画完，等下一笔）。
         * 覆盖层内部的"空一帧再藏"、淡出、看门狗补藏都会落到 Hide()，
         * 而每台窗口的 IsVisibleChanged 都由 host 汇总成这一次事件，
         * 所以在这里挂一次就能覆盖全部收起路径。 */
        host.VisibilityChanged += (_, _) =>
        {
            try
            {
                if (host.AnyVisible) _overlayIdle.Cancel(OverlayIdleKey);
                else ArmOverlayIdle();
            }
            catch (Exception ex) { CoreLog.Swallow(ex, "覆盖层空闲计时"); }
        };

        _overlayHost = host;
        return host;
    }

    /// <summary>开始/重置"覆盖层空闲倒计时"（隐藏后调用）。</summary>
    private void ArmOverlayIdle()
        => _overlayIdle.Arm(OverlayIdleKey, OverlayIdleTimeout, CloseIdleOverlay);

    /// <summary>
    /// 空闲到点：把覆盖层关掉，把整屏位图还给系统。
    ///
    /// 安全阀：正在画（<see cref="IsTracking"/>）就不关 —— 倒计时理论上不会在
    /// 显示期间跑到（显示时就 Cancel 了），但"抬起丢了"这类异常路径下
    /// 窗口可能一直留着可见，宁可不关也不能把用户正在画的一笔打断。
    /// 这种情况下不重新 Arm：等这一笔真正收起时 VisibilityChanged 会再 Arm 一次。
    /// </summary>
    private void CloseIdleOverlay()
    {
        if (IsTracking) return;

        GestureOverlayHost? host = _overlayHost;
        if (host == null) return;

        /* 先把字段置空再关窗：host.Close() 会触发 Closed，那条回调里还会再置一次空
         * （看到 ReferenceEquals 失败就跳过）。置空在前还有个好处 ——
         * 关闭过程中万一有新的起手路径进来，它建的是**新** host，而不是撞上这只正在关的。 */
        _overlayHost = null;
        try
        {
            host.Close();
            MemoryTrimmer.AfterHeavyWindowClosed("手势覆盖层");
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "空闲关闭手势覆盖层");
        }
    }

    /// <summary>没有轨迹的一次性触发（角落手势、角落 + 滚轮）：只闪一下名字。</summary>
    private void ShowLabelOnly(MouseGesture g, double px, double py)
    {
        if (g.HideLabel) { HideOverlay(0); return; }
        /* 建窗与显示都交给 ShowLabel 里的 Ui()：这里原来先 EnsureOverlayHost() 再 ShowLabel，
         * 而 OnWheel 跑在钩子线程上 —— 第一次走这条路会把覆盖层建在钩子线程上。 */
        ShowLabel(g.Title(ActionCatalogTitle(g)), px, py);
    }

    private void ShowTimeoutDot(double px, double py)
    {
        /* 「超时后显示此标志」关掉时，超时就只是安静地结束，屏幕什么都不画。 */
        if (!Settings().GestureOptions.ShowStartTimeoutIndicator)
        {
            HideOverlay(0);
            return;
        }
        Ui(() =>
        {
            var host = EnsureOverlayHost();
            host.ShowPassive();
            host.ShowTimeoutDot(px, py);
            /* 红点没有"下一拍收起"的定时器：它就是让人看清"起手超时了"。
             * 给它 1.5 秒的排期，到点由看门狗兜底收掉 —— 既不遮屏幕太久，
             * 也不会像以前那样 100ms 就被看门狗擦掉（等于没显示）。 */
            HoldOverlay(1500);
        });
    }

    private void ShowToast(string text, double px, double py)
    {
        Ui(() =>
        {
            var host = EnsureOverlayHost();
            host.ShowPassive();
            host.ShowLabel(text, px, py);
            HideOverlay(1600);
        });
        CoreLog.Info($"显示手势提示：{text}");
    }

    /// <param name="holdMs">
    /// 这次提示停留多久；null = 用配置里的 <see cref="LabelHoldMs"/>。
    /// 命中并执行了动作时**不走这里**（走 <see cref="SettleOverlay"/>，由覆盖层
    /// 自己的 <c>FadeOutLabel</c> 按 FadeOutExecuted 淡出），这里只剩预览 / 滚轮换层。
    /// </param>
    private void ShowLabel(string text, double px, double py, int? holdMs = null)
    {
        Ui(() =>
        {
            /* 兜底创建：立即执行/特殊路径可能还没建过覆盖层；
             * ShowLabel 以前只在覆盖层非空时显示，导致日志有名字但屏幕没有。 */
            var host = EnsureOverlayHost();
            /* 无条件重新置顶：手势动作经常紧接着激活/打开一个窗口
             * （比如 Win+E 打开资源管理器），如果只在“首次显示”时置顶，
             * 新窗口会把胶囊压到下面，用户就只看到轨迹、看不到名字。 */
            host.ShowPassive();
            /* 只留名称框，轨迹一律不留 —— WG2 的轨迹归轨迹、名称归名称：
             * 轨迹在手势结束那一刻就整条清掉（A/T.cs:115-119），
             * 名称框按 FadeOutExecuted / 停留时间自己收。 */
            host.ShowLabel(text, px, py, keepTrail: false);

            /* 动作打开的窗口可能在这一帧之后才完成激活，160ms 后再顶一次，
             * 防止资源管理器/浏览器把胶囊盖住。只顶一次，不改变窗口状态。
             *
             * 复用同一个定时器（以前每次 new 一个，频繁弹名字时会堆一串），
             * 而且回调里要再确认窗口还可见 —— 这 160ms 里名字可能已经被收掉了，
             * 这时 ShowPassive() 会把窗口重新 Show() 出来、贴上旧表面（闪第二下）。 */
            _raise ??= new DispatcherTimer(DispatcherPriority.Send)
            {
                Interval = TimeSpan.FromMilliseconds(160)
            };
            _raise.Stop();
            _raise.Tick -= OnRaiseTick;
            _raise.Tick += OnRaiseTick;
            _raise.Start();
        });
        CoreLog.Info($"显示手势名：{text}");
        /* 这段时长只决定名称框留多久：轨迹在收尾那一帧就已经清掉了
         * （见 host.ShowLabel 的 keepTrail:false），不会再出现
         * "手势画完了、线还在屏幕上挂着"的尾巴。 */
        HideOverlay(holdMs ?? LabelHoldMs(Settings().GestureOptions));
    }

    /// <summary>
    /// 没有执行动作的提示（预览、滚轮换层）名称框在屏幕上停留多久。
    ///
    /// **不包含轨迹**：轨迹在手势结束那一刻就已经清掉了（WG2 <c>A/T.cs:115-119</c>），
    /// 这条时长只决定名称框自己留多久。
    /// </summary>
    internal static int LabelHoldMs(GestureOptions opts)
        => Math.Max(1200, opts.LabelLingerMs);

    /// <summary>
    /// 按住超时（停手满 8 秒）：轨迹变灰 + 写一句「手势超时」，停
    /// <see cref="HoldTimeoutLingerMs"/> 之后再收。
    ///
    /// 用户 2026-12-04 的时序要求（原话）：「只要对应按键没有松开，该轨迹就应当持续显示；
    /// 只有当持续时间达到 8 秒后，才应提示超时并将轨迹变灰，随后再消失」。
    /// 以前 8 秒到点走的是裸 `ResetActive()` → `HideOverlay(0)`：轨迹**同一帧**消失，
    /// 屏幕上既没有"超时"两个字，也没有变灰那一帧 —— 用户只看到线自己没了。
    /// 现在先换灰色（<see cref="MarkUnrecognized"/> 那支笔），再写文字，最后按排期收
    /// （灰色这一帧必须真的合成出去，否则等于没变）。
    ///
    /// ⚠ 这是本项目**独有的增量**（上游没有超时提示），所以它不受
    /// v1.7.122 那次「未识别同帧清空」的影响 —— 别顺手一起改成 0。
    /// </summary>
    private void ShowHoldTimeout(double px, double py)
    {
        ShowGrayFlash(Loc.T("手势超时"), px, py, HoldTimeoutLingerMs);
        CoreLog.Info("手势按住超时：轨迹变灰 + 「手势超时」，稍后收起");
    }

    /// <summary>
    /// 「变灰 + 一句话」然后延迟收起 —— 现在**只有「按住超时」走这条**
    /// （v1.7.122 起「未识别」改成同帧清空，不再经过这里）。
    ///
    /// ⚠ <paramref name="holdMs"/> 必须 &gt; 0：`HideOverlay(0)` 是**同帧**硬清，
    /// 灰色与文字都来不及合成（WPF 只会提交最终状态），用户看到的还是"凭空消失"。
    /// </summary>
    private void ShowGrayFlash(string text, double px, double py, int holdMs)
    {
        Ui(() =>
        {
            var host = EnsureOverlayHost();
            host.ShowPassive();
            host.ShowUnrecognized(px, py, text);
            /* 文字与变灰的轨迹一起留、一起收（同一个定时器，见 HideOverlay）。 */
            HideOverlay(holdMs);
        });
    }

    /// <summary>
    /// 「这一笔撑满了 8 秒」的统一收尾（OnPoll 与覆盖层看门狗共用，v1.7.101）。
    ///
    /// 做三件事，顺序不能换：
    ///   1. <see cref="ResetActive"/> 但**先不擦屏**（`hideOverlay: false`）——
    ///      状态机退回空闲，屏幕上那条轨迹原样留着；
    ///   2. 把这一下按下记成「抬起要吞掉并补发一次点击」—— 按下是我们吞的，
    ///      `IsPhysicallyDown` 判不出来（同 <see cref="StrokeExpired"/> 上面那段），
    ///      按"还按着"处理才不会凭空多一次点击、也不会把这一次点击弄丢；
    ///   3. <see cref="ShowHoldTimeout"/>：变灰 + 「手势超时」→ 停一下 → 自己收。
    /// </summary>
    /// <param name="showHint">false = 这一屏有别的反馈（中键菜单接走了），按原来那样直接收。</param>
    private void ExpireStrokeOnHold(int vk, double px, double py, bool showHint = true)
    {
        GestureTrace.Write($"hold-expired: 停手满 {GestureHoldLimitMs}ms（vk=0x{vk:X2}）→ "
            + (showHint ? "变灰 + 提示，稍后收起" : "直接收起（有别的反馈接手）"));
        ResetActive(hideOverlay: false);
        if (vk != 0)
        {
            /* 抬起还没到：等它来时按"配对的那一下"吞掉并补发一次点击（见 OnButton 的 !down 分支）。 */
            Interlocked.Exchange(ref _swallowUpVk, vk);
            Interlocked.Exchange(ref _replayClickOnUpVk, vk);
        }

        if (showHint) ShowHoldTimeout(px, py);
        else HideOverlay(0);
    }

    /// <summary>
    /// 「未识别」在屏幕上停留多久：**0**（v1.7.122 起）。
    ///
    /// 上游抬起回调里只做两句（<c>A/T.cs:492-496</c>）：`A_f3.D()` 清轨迹 + `e()` 停名称停留；
    /// 未识别（intent == null）时名称框 `a(0)`（<c>:511</c>）**连字都不写**。
    /// 所以上游是"松手即空屏"，没有任何停留 —— 这里也跟着是 0。
    ///
    /// 历史（git 实证，行号见 <c>docs/analysis-gesture-2026-12-03.md</c> A.4）：
    ///   · v1.0.0（<c>8bc9380</c>）= 120ms —— 观感是"轨迹闪一下就没了"；
    ///   · v1.2.4（<c>04b6470</c>）= 整段删掉（"完全照抄 WG2"，未命中时屏幕上什么都不留）；
    ///   · v1.7.17（<c>9be3dbb</c>）= 500ms —— 恢复「变灰 + 未识别」；
    ///   · v1.7.x 某版 = 250ms —— 用户反馈"变灰后停留太久"；
    ///   · **v1.7.122 = 0** —— 用户反馈"松手了线还赖着"，要求与上游一致；
    ///     至此「未识别」不再有任何屏幕停留（同帧清空）。
    ///
    /// ⚠ 常量留在这里是**给自检钉的**：谁要是又把停留加回来，`TestGestureLabelLook`
    /// 旁边那条断言会红。产品上它只该是 0 —— `HideOverlay(0)` 就是同帧硬清。
    /// </summary>
    internal const int UnrecognizedHoldMs = 0;

    /// <summary>
    /// 「手势超时」在屏幕上停留多久（v1.7.101）。
    ///
    /// 它**不受** <see cref="UnrecognizedHoldMs"/> = 0 的影响：上游没有"按住超时"这回事，
    /// 这条提示是本项目独有的增量，用户 2026-12-04 明确要求过。留 600ms 的理由：
    ///   · 「超时」是"按住 8 秒没动"这种罕见状态，用户此刻已经等了 8 秒，
    ///     屏幕上突然变灰又立刻消失只会更困惑 —— 要留够读完三个字的时间；
    ///   · 600ms 与起始超时红点的 1.5 秒处在同一量级，不会让一条作废的轨迹赖在屏幕上。
    /// 自检会钉住「400~1000ms」这个区间。
    /// </summary>
    internal const int HoldTimeoutLingerMs = 600;

    /// <summary>
    /// 命中并执行之后覆盖层怎么收 —— WGestures 2 的「执行后淡出」：
    /// 勾了 FadeOutExecuted（默认）→ 名称换「已执行」配色，停 100ms 后消失；
    /// 没勾 → 停 250ms（立即执行那条路是 50ms，见覆盖层的 <c>FadeOutTiming</c>），
    /// 再用 250ms 缓入淡出。手势自己勾了「执行时不显示手势名称」
    /// 或者全局关了「显示手势名称」，就当场清掉，一个像素都不留。
    /// </summary>
    /// <param name="immediate">
    /// 这一笔是「识别即执行」（上游 <c>A/T.cs:519</c>）还是「松手才执行」（<c>:540</c>）。
    /// 两者只在关掉「执行后淡出」时差 200ms 的延迟 —— 上游就是不对称的，照抄。
    /// </param>
    private void SettleOverlay(MouseGesture g, double px, double py, bool immediate = false)
    {
        var opts = Settings().GestureOptions;
        if (g.HideLabel || !opts.ShowGestureName)
        {
            /* 这条手势不显示名称（或者全局关了名称）：屏幕上本来就没什么可看的，
             * 轨迹必须**松手这一拍就消失**（v1.7.25）。以前这里排了 250ms 的
             * 「停留给人看」，可那一刻屏幕上只有一条已经作废的轨迹 ——
             * 用户看到的就是"手都松了，线还赖着"。 */
            HideOverlay(0);
            return;
        }

        string title = g.Title(ActionCatalogTitle(g));
        /* ★ v1.7.123：轨迹要留到**抬起**那一拍，只有 immediate（= 还没松手）才留。
         *
         * 上游 `A/T.cs:492-496` 是清轨迹的**唯一**地方（抬起回调里的 `A_f3.D()`）；
         * 识别到意图时（`:497-527`）结算的只有名称框。我们在结算这一拍连轨迹一起清，
         * 用户看到的就是"认出来的瞬间线先没了"，比上游早一整段。
         * 松手才执行的（Finish 那条路）本来就在抬起这一拍，照旧同帧清 —— 不欠债。 */
        bool keepTrail = immediate;
        if (keepTrail) Volatile.Write(ref _trailUntilUp, 1);

        Ui(() =>
        {
            var host = EnsureOverlayHost();
            host.ShowPassive();
            host.MarkRecognized();
            host.ShowLabel(title, px, py, keepTrail: keepTrail, executed: true);
            /* 轨迹留着时**不能**走 HideOverlayFading：它淡完就 HideWhenBlank，
             * 而 HideWhenBlank 先 Clear() —— 会把轨迹一起擦掉（正是要修的那个现象）。
             * 这里只让名称框自己走完淡出（WPF 动画，与定时器无关）。 */
            if (keepTrail) host.FadeOutLabel(immediate);
        });

        if (keepTrail)
        {
            ArmTrailWatchdog();
            return;
        }

        HideOverlayFading(immediate);
    }

    /// <summary>
    /// 「立即执行后轨迹等抬起」的兜底看门狗（v1.7.123）。
    ///
    /// 正常路径是抬起那一刻自己清（<see cref="ClearTrailAtUp"/>）；这条只管
    /// **抬起丢了**的情况 —— 钩子被重装、切到安全桌面、回调抢不到状态锁，
    /// 没有它的话那条线会一直挂在屏幕上，用户只能重启。
    /// </summary>
    private void ArmTrailWatchdog()
    {
        Ui(() =>
        {
            _trailWatch ??= new DispatcherTimer(DispatcherPriority.Background);
            _trailWatch.Stop();
            _trailWatch.Interval = TimeSpan.FromMilliseconds(TrailUntilUpWatchdogMs);
            _trailWatch.Tick -= OnTrailWatchdog;
            _trailWatch.Tick += OnTrailWatchdog;
            _trailWatch.Start();
        });
    }

    private void OnTrailWatchdog(object? sender, EventArgs e)
    {
        _trailWatch?.Stop();
        if (Volatile.Read(ref _trailUntilUp) == 0) return;
        CoreLog.Info($"立即执行后 {TrailUntilUpWatchdogMs}ms 没等到抬起：兜底收起轨迹");
        ClearTrailAtUp("等抬起超时");
    }

    /// <summary>
    /// 抬起那一拍清轨迹（上游 <c>A/T.cs:492-496</c>：`A_f3.D()` + `e()`，
    /// 那句是上游**唯一**清轨迹的地方）。
    ///
    /// 名称框如果还在淡出，让它自己走完 —— 上游 `e()` 停的是"停留计时器"，
    /// 名称框的淡出动画照样跑到头。
    /// </summary>
    private void ClearTrailAtUp(string why)
    {
        if (Interlocked.Exchange(ref _trailUntilUp, 0) == 0) return;
        _trailWatch?.Stop();
        GestureTrace.Write($"抬起清轨迹（{why}）");
        Ui(() =>
        {
            if (IsTracking) return;            // 新手势已经接手这一屏：不许擦
            /* 每台屏各清自己那一截：跨屏的一笔在收尾时两台窗口都要清，
             * 否则没被清掉的那台会留着半条线赖在屏幕上。 */
            var host = _overlayHost;
            if (host == null) return;
            host.ClearTrail();
            if (!host.IsLabelVisible) host.HideWhenBlank();
        });
    }

    /// <summary>
    /// 新手势起手：先把上一笔排的「收起覆盖层」全部作废。
    ///
    /// 连着划两下时，上一笔的淡出定时器（默认 100~350ms）常常正好在第二笔
    /// 中途到点 —— 它会 Clear()+Hide()，第二笔的轨迹和名字就全没了，
    /// 而动作照常执行。所以起手这一下必须把两段定时器停掉并换一代号，
    /// 让已经排进消息队列的回调也一并失效（见 <see cref="_hideEpoch"/>）。
    ///
    /// 只在钩子线程/轮询线程上调，两个字段的 Stop 都是线程安全的：
    /// DispatcherTimer.Stop 可以从任意线程调用。
    /// </summary>
    private void BeginStrokeVisual()
    {
        Interlocked.Increment(ref _hideEpoch);
        /* 新手势接手这一屏：上一笔"等抬起清轨迹"的债当场作废 ——
         * 否则下一次抬起会把**这一笔**刚画出来的线擦掉（v1.7.123）。 */
        Volatile.Write(ref _trailUntilUp, 0);
        try { _trailWatch?.Stop(); } catch (Exception ex) { CoreLog.Swallow(ex, "停等抬起看门狗"); }
        /* 新手势接手这一屏：上一笔的"还留着给人看"的排期一律作废，
         * 否则看门狗会拿上一笔的截止时间放行，反而漏收新一笔的残留。 */
        /* 新手势接手这一屏：上一笔还挂在"组合键等待窗"里的普通手势先结算掉 ——
         * 那一笔已经画完了，用户不该因为手快而被吞掉一次动作。 */
        FirePendingPlain("新手势接手");
        Volatile.Write(ref _overlayHoldUntil, 0);
        try { _linger?.Stop(); } catch (Exception ex) { CoreLog.Swallow(ex, "停手势名称停留"); }
        try { _fade?.Stop(); } catch (Exception ex) { CoreLog.Swallow(ex, "停手势名称淡出"); }
        _lastRaiseAt = 0;
    }

    /// <summary>
    /// 立刻开始淡出名称框，淡完再清窗口（WG2 的 <c>T.cs:141-150</c>）。
    /// <paramref name="immediate"/> 透传给覆盖层，决定用 <c>A/T.cs:519</c>
    /// 还是 <c>:540</c> 那一档延迟（只在关掉「执行后淡出」时有差别）。
    /// </summary>
    private void HideOverlayFading(bool immediate = false)
    {
        _linger?.Stop();
        int epoch = Interlocked.Increment(ref _hideEpoch);
        /* 淡出最长 250+250ms：这段时间里看门狗不许插手，否则淡出会被截成 100ms
         * （FadeOutExecuted 那条 100ms 的也一样，统一按最长的算，代价只是兜底晚一点）。 */
        HoldOverlay(600);
        Ui(() =>
        {
            if (epoch != Volatile.Read(ref _hideEpoch)) return;      // 新手势已经起手，这一笔的回报作废
            /* 每台屏各排各的淡出，取最长的那一段（见 GestureOverlayHost.FadeOutLabel）：
             * 只有带着名称框的那台屏会返回 >0，其余是 0 —— 定时器按最长的设，
             * 早收会把还在淡出的那一台屏截断。 */
            int fade = _overlayHost?.FadeOutLabel(immediate) ?? 0;
            if (fade <= 0)
            {
                _overlayHost?.HideWhenBlank();
                return;
            }

            _fadeEpoch = epoch;
            _fade ??= new DispatcherTimer(DispatcherPriority.Background);
            _fade.Stop();
            _fade.Interval = TimeSpan.FromMilliseconds(fade);
            _fade.Tick -= OnFadeDone;
            _fade.Tick += OnFadeDone;
            _fade.Start();
        });
    }

    private void OnFadeDone(object? sender, EventArgs e)
    {
        _fade?.Stop();
        int epoch = _fadeEpoch;
        Ui(() =>
        {
            /* 号变了 = 新手势已经开始：这一下是上一笔的尾巴，不许碰现在的画面。 */
            if (epoch != Volatile.Read(ref _hideEpoch) || IsTracking) return;
            _overlayHost?.HideWhenBlank();
        });
    }

    private void HideOverlay(int delayMs)
    {
        GestureTrace.Write($"hide delay={delayMs} tracking={IsTracking} epoch={_hideEpoch}");

        _linger?.Stop();
        _fade?.Stop();
        int epoch = Interlocked.Increment(ref _hideEpoch);
        if (delayMs <= 0)
        {
            /* 立刻收：这一屏不再需要留给用户看，看门狗可以随时接手兜底。 */
            Volatile.Write(ref _overlayHoldUntil, 0);
            Ui(() =>
            {
                if (epoch != Volatile.Read(ref _hideEpoch) || IsTracking) return;
                _overlayHost?.HideWhenBlank();
            });
            return;
        }

        HoldOverlay(delayMs);
        /* 定时器的 Interval/Tick 都在界面线程上改：HideOverlay 有一半调用点来自
         * 钩子线程（ShowLabelOnly → ShowLabel），在那边改 Tick 事件与 UI 线程
         * 触发是并发的（Stop/Start 本身线程安全，但事件订阅不是）。 */
        Ui(() =>
        {
            _lingerEpoch = epoch;
            _linger ??= new DispatcherTimer(DispatcherPriority.Background);
            _linger.Stop();
            _linger.Interval = TimeSpan.FromMilliseconds(delayMs);
            _linger.Tick -= OnLinger;
            _linger.Tick += OnLinger;
            _linger.Start();
        });
    }

    private void OnLinger(object? sender, EventArgs e)
    {
        GestureTrace.Write($"linger fired epoch={_lingerEpoch} now={_hideEpoch} tracking={IsTracking}");
        _linger?.Stop();
        _fade?.Stop();
        int epoch = _lingerEpoch;
        Ui(() =>
        {
            if (epoch != Volatile.Read(ref _hideEpoch) || IsTracking) return;
            _overlayHost?.HideWhenBlank();
        });
    }

    /// <summary>名称框显示 160ms 后的"再顶一次"：只顶还看得见的窗口（见 ShowLabel）。</summary>
    private void OnRaiseTick(object? sender, EventArgs e)
    {
        _raise?.Stop();
        var host = _overlayHost;
        if (host is { AnyVisible: true }) host.ShowPassive();
    }

    /// <summary>
    /// 记下"这一屏还要留给用户看多久"。看门狗按这个时间放行（见 <see cref="_overlayHoldUntil"/>），
    /// 到点之后再兜底清理 —— 名字/提示的停留时长从此由各自排的 HideOverlay 说了算。
    /// </summary>
    private void HoldOverlay(int ms)
        => Volatile.Write(ref _overlayHoldUntil,
            Environment.TickCount64 + Math.Max(0, ms) + OverlayHoldGraceMs);

    /// <summary>看门狗这一刻该不该放行（纯函数，自检里钉规则用）。</summary>
    internal static bool OverlayHoldActive(long now, long holdUntil) => now < holdUntil;

    // ───────────────────────── Win32 ─────────────────────────

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private static (double X, double Y) CursorPos()
    {
        return TryCursorPos(out double x, out double y) ? (x, y) : (0, 0);
    }

    /// <summary>
    /// 读指针位置；读不到返回 false（**不要**拿 (0,0) 顶上）。
    ///
    /// ★ 2026-12-08（开机自启现场）：锁屏 / 登录界面期间 `GetCursorPos` 会失败，
    /// 而老代码回落到 (0,0) —— 那正好是**左上热角**。于是开机那 10 秒里凭空触发
    /// 「上一个应用」，动作在安全桌面上注入又必然失败（错误 5），
    /// 把注入熔断直接顶到 5 分钟，解锁后手势与平滑滚动全不响应。
    /// 边角判定这种"位置就是语义"的地方必须能分清"在(0,0)"与"不知道在哪儿"。
    /// </summary>
    private static bool TryCursorPos(out double x, out double y)
    {
        x = 0;
        y = 0;
        try
        {
            if (GetCursorPos(out var p))
            {
                x = p.X;
                y = p.Y;
                return true;
            }
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "读取指针位置"); }
        return false;
    }
}

