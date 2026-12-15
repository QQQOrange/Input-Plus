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

    /// <summary>F10：鼠标移动采样入队用的委托，构造时建一次。原来每次入队 new Action(闭包)。</summary>
    private readonly Action _edgeSampleAction;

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
        /* F10：鼠标移动采样入队的委托在构造时建一次（原来每个移动事件 new Action(闭包)）。 */
        _edgeSampleAction = OnEdgeSampleTick;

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
                StartPoll();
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

            dispatcher.BeginInvoke(DispatcherPriority.Input, _edgeSampleAction);
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "边角手势采样排队"); }
    }

    /// <summary>界面线程：被 OnMouseMoveSample 排队的那一拍 —— 读最新坐标跑一次边角判定。</summary>
    private void OnEdgeSampleTick()
    {
        Volatile.Write(ref _edgeSamplePending, 0);
        try
        {
            SampleEdgeZone(Volatile.Read(ref _edgeSampleX), Volatile.Read(ref _edgeSampleY), allowFire: true);
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "边角手势采样"); }
    }

    /// <summary>仅供自检：缓存的采样委托（构造时就绪）、采样入口、折流标志与写入序号。</summary>
    internal Action EdgeSampleActionForTest => _edgeSampleAction;
    internal void OnMouseMoveSampleForTest(int x, int y) => OnMouseMoveSample(x, y);
    internal int EdgeSamplePendingForTest => Volatile.Read(ref _edgeSamplePending);
    internal long MoveWriteForTest => Volatile.Read(ref _moveWrite);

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
    internal const int MoveRingCap = 2048;          // 必须是 2 的幂

    private readonly int[] _moveRing = new int[MoveRingCap * 2];
    /// <summary>
    /// 已写入的采样点数（只有钩子线程写，单调递增）。F10：改 long —— 序号永远不再回绕，
    /// 读写差不再依赖 unchecked 溢出语义。（64 位进程上 Volatile 读写 long 是原子的；
    /// 仓库只发布 win-x64，若将来有 x86 目标需改用 Interlocked.Read。）
    /// </summary>
    private long _moveWrite;
    /// <summary>已消费到的序号（只有界面线程写）。</summary>
    private long _moveRead;

    /// <summary>F10 判据：读写差是否超过一整圈（超过就必须只取最近一圈，否则读到半新半旧的槽）。</summary>
    internal static bool MoveRingOverrun(long write, long read) => write - read > MoveRingCap - 1;

    /// <summary>F10：序号到环形数组名的映射（必须是 2 的幂掩码）。</summary>
    internal static int MoveRingIndex(long seq) => (int)(seq & (MoveRingCap - 1));

    /// <summary>钩子线程：记一个移动点。单生产者，写完再发布序号。</summary>
    private void PushMoveSample(int x, int y)
    {
        long w = _moveWrite;
        int at = MoveRingIndex(w) * 2;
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
        long w = Volatile.Read(ref _moveWrite);
        long read = _moveRead;
        /* 落后超过一整圈就只取最近一圈。
         * 这里用 Cap-1 而不是 Cap：正好落后一整圈时，"最老那一格"和
         * "钩子下一次要写的那一格"是同一个槽位，读它就有机会读到半新半旧的
         * (x,y)（x 是新的、y 还是旧的）。少读一格就没有这个窗口，代价可以忽略。 */
        if (MoveRingOverrun(w, read)) read = w - (MoveRingCap - 1);

        int added = 0;
        for (; read < w; read++)
        {
            int at = MoveRingIndex(read) * 2;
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
        if (opts is not { Enabled: true } || Suspended || IsTracking) return zone;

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
                opts: opts, suspended: Suspended))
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
    internal static bool CornerLeaveVerdict(
        int before, int zone, bool active, bool fired, bool hasCandidate, bool hasSteps,
        bool mouseDown, double lastDistance, GestureOptions opts, bool suspended)
    {
        int wasCorner = Wg2EdgeTrack.MaskCorner(before);
        if (wasCorner == 0) return false;                             // 之前不在角里：没有可结算的
        if (Wg2EdgeTrack.MaskCorner(zone) == wasCorner) return false;  // 还在同一个角
        if (!active || fired || !hasCandidate) return false;
        if (opts is not { Enabled: true } || suspended) return false;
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
    ///
    /// ★ 2026-12-15：实现搬到 <see cref="MonitorGeometry.TryRectAt"/> —— 覆盖层建窗
    /// （`GestureOverlayHost.ProbeMonitors`）原来另有一份独立的枚举实现，
    /// 两条路各自都对但没有任何对账，TD-08 那个 P0 就是"两条路答案不同"的产物
    /// （角落判定走虚拟桌面外接矩形、热角走单屏）。现在"整屏不是工作区"
    /// "DPI 问的是这块屏"这两条口径只有一处真值。
    /// </summary>
    private static bool RectAt(double px, double py,
        out double left, out double top, out double right, out double bottom)
    {
        left = top = right = bottom = 0;
        if (!MonitorGeometry.TryRectAt(px, py, out var bounds)) return false;
        left = bounds.Left;
        top = bounds.Top;
        right = bounds.Right;
        bottom = bounds.Bottom;
        return true;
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



    private AppSettings Settings() => _host.Settings;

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

