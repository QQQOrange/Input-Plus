using System.Windows;
using System.Windows.Threading;
using InputPlus.Core;
using InputPlus.Core.Actions;
using InputPlus.Core.Input;
using InputPlus.Core.Localization;
using InputPlus.Core.Qbar;
using InputPlus.Core.Settings;
using InputPlus.Core.Update;
using InputPlus.Core.Windows;
using InputPlus.UI.Theme;
using InputPlus.UI.Windows;

namespace InputPlus.UI;

/// <summary>
/// 钩子宿主与自愈：起停宿主进程、读它回传的按键计数、流量看护与探针重装。拆分自 AppHost.cs（同属一个 partial 类，行为不变）。
/// </summary>
public sealed partial class AppHost
{
    private ForegroundWatcher? _foreground;
    private KeyboardDeviceTracker? _deviceTracker;

    /// <summary>降级提示只弹一次。</summary>
    private bool _degradedNotified;


    /// <summary>钩子自检连续失败次数。</summary>
    private int _probeFailures;

    /// <summary>本次运行是否已经尝试过"重启自己救钩子"。</summary>
    private bool _selfRestartTried;

    /// <summary>发给宿主的管理命令（CAPTURE 1/0 之类）。</summary>
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _hookHostCommands = new();

    /// <summary>
    /// 片段闸门的**最新状态**（-1 = 没有待发；0/1 = 待发出的状态）。
    ///
    /// 为什么不和上面那条队列共用：那一条会拒收（上限 32）。而闸门命令是状态不是事件，
    /// 丢一条就是"面板收起后别名再也不展开"或者"正文被贴两遍"。
    /// 详情见 <see cref="NotifyHostPopupSnippetScope"/>。
    /// </summary>
    private int _snippetScopePending = -1;

    /// <summary>
    /// 整份宿主状态的最新值槽（null = 没有待发；否则是一条完整的 <c>STATE a b c d e</c> 行）。
    ///
    /// 和片段闸门同理：状态不是事件，不能走"满了就拒收"的 <see cref="_hookHostCommands"/>。
    /// 但它比事件优先级更高 —— 控制管道每轮先推状态、再推普通命令，
    /// 所以断线期间攒下的那一份一定先落到宿主，恢复的是"可观察事实"而不是补发旧事件。
    /// </summary>
    private string? _hostStatePending;

    /// <summary>钩子宿主进程（最小进程，只装钩子跑热键）。</summary>
    private System.Diagnostics.Process? _hookHost;

    /// <summary>
    /// 宿主只当"注入中继"（管理员模式）：钩子不交给它，仍由本进程安装。
    ///
    /// 为什么管理员模式下要反着来：钩子能看见的是**同级或更低**完整性进程的
    /// 输入 —— 提升的钩子看得最全，所以钩子必须留在提升的主进程；而注入
    /// （SendInput）要发给普通程序时，让普通权限的宿主代发最"干净"。
    /// </summary>
    private volatile bool _hookHostRelay;

    /// <summary>宿主自己报上来的 PID（经 explorer 拉起时拿不到 Process 句柄）。</summary>
    private int _hookHostPid;

    /// <summary>宿主自报的权限：true=提升，false=普通权限，null=还没说。</summary>
    private bool? _hookHostElevated;

    /// <summary>宿主是否已就绪（就绪后本进程不再装钩子）。</summary>
    private volatile bool _hookHostReady;

    /// <summary>宿主控制管道那条循环的取消源（重启宿主时要把旧循环停掉）。</summary>
    private System.Threading.CancellationTokenSource? _hostPipeCts;

    /// <summary>录键事件只订阅一次（重启宿主时不能重复挂）。</summary>
    private bool _captureSinkHooked;

    /// <summary>本场会话里"宿主意外退出 → 尝试重启"的次数（上限 2）。</summary>
    private int _hostRecoveries;

    /// <summary>上一次恢复尝试的时刻（TickCount64）。</summary>
    private long _lastHostRecoveryAtMs;

    /// <summary>恢复流程是否正在跑（0/1）。</summary>
    private int _hostRecovering;

    /// <summary>
    /// 钩子正在本进程与宿主之间交接。
    /// 交接期间"本进程钩子计数为 0"是预期状态：流量看护与探针都必须让路，
    /// 否则它们会抢先重装本进程钩子，与刚起来的宿主形成**两个钩子**。
    /// </summary>
    private volatile bool _hookHandover;


    /// <summary>钩子自检的计时器（首轮失败时要临时提前复查）。</summary>
    private System.Windows.Threading.DispatcherTimer? _probeTimer;

    /// <summary>钩子自检单飞闸：一轮没跑完，下一拍直接跳过（不要让两轮探针叠在一起）。</summary>
    private int _probeBusy;

    /// <summary>"录制中跳过自检"只记一次日志（录制期间每 15 秒一轮，刷屏没意义）。</summary>
    private bool _probeSkipLogged;

    /// <summary>
    /// 录制期间被挂起的钩子重装（由 <see cref="CheckHookTraffic"/> 置位，录制结束后补做）。
    ///
    /// 为什么要有这个标志：录制期间"不重装"不能只是"忘掉这次判定"—— 那样钩子真的被摘掉时，
    /// 录制结束后的第一轮巡检已经是 3 秒之后，而 `_hookHeals` 也白攒了一次。
    /// 写线程是流量巡检（后台），读线程是 `SetMacroRecorder`（界面线程），所以用 volatile。
    /// </summary>
    private volatile bool _reinstallPending;

    /// <summary>"录制中挂起重装"只记一次日志（钩子被摘掉时每 3 秒一轮，刷屏没意义）。</summary>
    private volatile bool _reinstallDeferredLogged;

    /// <summary>
    /// 改探活间隔。
    ///
    /// 探活现在跑在后台线程上，而 DispatcherTimer 的 Interval 属于界面线程那一侧 ——
    /// 这里统一 marshal 回去，不依赖 DispatcherTimer 内部自己怎么处理跨线程。
    /// </summary>
    private void SetProbeInterval(TimeSpan interval)
    {
        _ = _dispatcher.BeginInvoke(new Action(() =>
        {
            if (_probeTimer != null) _probeTimer.Interval = interval;
        }));
    }

    /// <summary>
    /// 连续失败之后**退避**，别在已经坏掉的机器上反复制造钩子空窗。
    ///
    /// 现场（13:51:08 ~ 13:52:08）：每 10 秒判一次、每次判失败就重装一次，连刷 9 轮 ——
    /// 而救不回来的真实原因（泵线程死了）根本没被修，等于每 10 秒白折腾一次，
    /// 每折腾一次钩子链就空一下。3 次以上退到 60 秒：这类机器上的正确动作是**少折腾**。
    /// </summary>
    private void BackOffProbeInterval()
        => SetProbeInterval(TimeSpan.FromSeconds(_probeFailures >= 3 ? 60 : 30));

    /// <summary>Raw Input 收到的按键总数（和钩子的事件数对比，用来发现"钩子被摘"）。</summary>
    private long _rawKeyCount;

    /// <summary>其中能识别出物理设备的那些（日志用）。</summary>
    private long _rawPhysicalCount;

    /// <summary>
    /// 其中「前台是**自家窗口**」时收到的那些（归因用，见 <see cref="InputPlus.Core.Input.HookTrafficAttribution"/>）。
    ///
    /// 为什么必须单独记：提权运行时低级键盘钩子按设计落在 medium IL 的 `--hookhost`
    /// 子进程里，而 UIPI 不会把投递给高完整性级别窗口（就是本进程自己的 Qbar / 设置页 /
    /// 吐司）的输入送进低 IL 进程的钩子。所以"用户在自家窗口里打字"时
    /// `hookΔ = 0` / `rawΔ = 25` 是**结构决定的正常状态**，而现场
    /// （2026-12-14 11:13:32~11:13:59，`rearms` 128 → 364）流量看护和探针
    /// 都把这批键算成了"钩子被系统摘掉"的证据，反复重装钩子链。
    ///
    /// 记账点在 `AppHost.cs` 的 Raw Input `KeyObserved` 回调里，紧挨 `_rawKeyCount`。
    /// </summary>
    private long _rawOwnWindowCount;

    private System.Windows.Threading.DispatcherTimer? _hookWatch;
    private long _lastHookCount, _lastRawCount;

    /// <summary>
    /// 上一轮看到的 <see cref="_rawOwnWindowCount"/>（和 <see cref="_lastRawCount"/> **成对维护**）。
    ///
    /// 为什么必须成对：归因是 `Attributable(rawΔ, ownΔ)` 一减一，两个基线若在不同位置刷新，
    /// 差值就会落在不同的时间区间上 —— 前台切换的那一拍 ownΔ 可能大于 rawΔ，
    /// 扣完是负数（归因那边钳到 0，但等于白丢一批真实证据）。所以凡是刷新
    /// `_lastRawCount` 的地方（`hookDelta > 0` 的收尾与函数尾部）都必须同时刷新它。
    /// </summary>
    private long _lastRawOwnCount;

    /// <summary>「这段时间的键都打在自家窗口上、不计入静默账」只说明一次（否则每 3 秒一条）。</summary>
    private bool _ownWindowTrafficLogged;

    /// <summary>「前台是自家窗口，本轮判不了」的探针说明也只记一次（探针 15~60 秒一轮）。</summary>
    private bool _probeOwnWindowLogged;
    /// <summary>钩子没收到、但 Raw Input 收到了的按键数（累计到一定量就判定摘钩）。</summary>
    private long _rawSinceHook;

    /// <summary>从什么时候开始"钩子一个都没收到"。</summary>
    private long _hookSilentSince;

    /// <summary>已经重装过几次（**每 10 分钟最多两次**，见 <see cref="HookHealPolicy"/>）。</summary>
    private int _hookHeals;

    /// <summary>
    /// 当前重装额度的时间窗起点（TickCount64；0 = 还没记过）。
    ///
    /// 为什么需要：`_hookHeals >= 2` 以前是**永久**放弃 —— 一整天用下来两轮判定用完，
    /// 后面真的漏键也再也不重装了。现在额度是**每 10 分钟两次**，到点自动复位
    /// （复位逻辑在 <see cref="HookHealPolicy.TryResetBudget"/>，自检逐格钉住）。
    /// </summary>
    private long _healWindowStartMs;

    /// <summary>
    /// "额度用完、已停在 Raw Input"只记一次。
    ///
    /// 为什么以前没有它：非管理员那条分支是**静默 return** —— 用户永远看不到
    /// "钩子反复漏键"这件事，只看到热键有时候不灵。现在管理员和普通权限都会说一次，
    /// 只是话不一样（管理员那侧多一条「以普通权限重启」的出口）。
    /// </summary>
    private bool _healGiveUpNotified;

    /// <summary>
    /// "句柄还在链上、系统停止投递"首次出现时提示一次。
    ///
    /// 为什么单独一个标志：这条判定每 3 秒会再做一次，弹提示要收敛到一次；
    /// 而它和 <see cref="_degradedNotified"/>（钩子彻底失效）是两件不同的事 ——
    /// 这一格的真相是"钩子是好的，只是没人往里投递"，不能混成"钩子坏了"。
    /// </summary>
    private bool _silentWhileInstalledNotified;

    /// <summary>流量对比的单飞闸：同一时刻只允许一轮，且那一轮在后台线程。</summary>
    private int _hookTrafficBusy;

    /// <summary>
    /// 钩子是否**由宿主进程**持有（true = 本进程没有键盘钩子）。
    ///
    /// 为什么不能只看 <see cref="_hookHostReady"/>：提权模式下宿主是**中继**进程
    /// （只代发注入、不装钩子），钩子留在本进程，而 `_hookHostReady` 仍然是 true。
    /// 旧代码把这个旗子当成"本进程没有钩子"的判据，于是提权模式里：
    ///   · Raw Input 兜底被整条关掉（`FeedFromRaw` 不调用）；
    ///   · 钩子健康检查永远拿宿主的计数（恒 0）比对，每场会话误报两次"钩子被摘"；
    ///   · 判定"死了"之后又把 REHOOK 发给一个不装钩子的中继宿主 —— 什么都不会发生。
    /// 用户看到的就是「Qbar 里打 `;ipdv` + 空格完全没反应，别的程序都正常」。
    /// </summary>
    private bool HostOwnsHook => HostOwnsHookFor(_hookHostReady, Engine.HookDelegatedToHost);

    /// <summary>
    /// 纯判据：钩子是不是**由宿主进程**持有（自检逐格钉住，见 TestHookHostGate）。
    ///
    /// 两格合成，缺一不可：
    ///   · 宿主就绪（管道 READY 到了）；
    ///   · 引擎真的把钩子交出去了（`DetachHookForHost`）。
    /// 提权模式是"宿主就绪 + 中继（不装钩子）"—— 第二格为 false，钩子还在本进程。
    /// </summary>
    internal static bool HostOwnsHookFor(bool hostReady, bool hookDelegatedToHost)
        => hostReady && hookDelegatedToHost;

    /// <summary>等宿主 READY 的预算。成功路径不会用完它，只有"宿主慢但还活着"才用到。</summary>
    private const int HostWaitBudgetMs = 2500;

    /// <summary>等宿主 READY 的结局。逐格钉在 SelfTest.HookHostGate.cs 的 TestHookHostWait。</summary>
    internal enum HostWaitOutcome
    {
        /// <summary>READY 到了：交接开始。</summary>
        Ready,
        /// <summary>宿主自报"钩子装不上"（HOOKFAIL）：立刻回退本进程。</summary>
        HookFailed,
        /// <summary>宿主进程已经没了：不必再等满预算。</summary>
        HostExited,
        /// <summary>预算用完且宿主还活着：按老规矩回退本进程。</summary>
        Timeout,
    }

    /// <summary>
    /// 纯判据：这一格该按什么结局收场。
    ///
    /// READY 优先级**最高**：READY 已到、进程紧接着退出时，钩子其实已经装上了，
    /// 按"宿主没了"处理会让本进程再装一次 —— 那正是历史上"按一下打开两个程序"的形状。
    /// </summary>
    internal static HostWaitOutcome DecideHostWait(bool ready, bool hookFailed, bool hostExited)
    {
        if (ready) return HostWaitOutcome.Ready;
        if (hookFailed) return HostWaitOutcome.HookFailed;
        if (hostExited) return HostWaitOutcome.HostExited;
        return HostWaitOutcome.Timeout;
    }

    /// <summary>
    /// 等宿主 READY。分片只是为了"看清还有没有等下去的意义"：
    /// 每片最多 100ms，两个信号谁先置位都立刻返回，成功路径与原来的 WaitAny 等价。
    /// </summary>
    private HostWaitOutcome WaitHostReady(
        ManualResetEventSlim ready, ManualResetEventSlim hookFailed, int budgetMs)
    {
        const int SliceMs = 100;
        long begin = Environment.TickCount64;
        var handles = new WaitHandle[] { ready.WaitHandle, hookFailed.WaitHandle };
        HostWaitOutcome outcome;
        while (true)
        {
            WaitHandle.WaitAny(handles, SliceMs);
            outcome = DecideHostWait(ready.IsSet, hookFailed.IsSet, HostProcessGone());
            if (outcome != HostWaitOutcome.Timeout) break;
            if (Environment.TickCount64 - begin >= budgetMs) break;
        }
        CoreLog.Info($"钩子宿主等待结束：{outcome}，耗时 {(int)(Environment.TickCount64 - begin)}ms");
        return outcome;
    }

    /// <summary>
    /// 宿主进程是不是已经不在了。拿不到句柄（explorer 借权拉起时 `_hookHost` 是 null、
    /// `_hookHostPid` 还没从 HELLO 里补上）一律按"还在"处理 —— 宁可等满预算，
    /// 也不能把一个活着的宿主误判成死了。
    /// </summary>
    private bool HostProcessGone()
    {
        try
        {
            if (_hookHost != null) return _hookHost.HasExited;
            if (_hookHostPid > 0)
            {
                using var p = System.Diagnostics.Process.GetProcessById(_hookHostPid);
                return p.HasExited;
            }
        }
        catch (ArgumentException) { return true; }   // GetProcessById 抛这个 = 进程已经没了
        catch { }
        return false;
    }

    /// <summary>
    /// 钩子计数没动期间，Raw Input 看到的按键（按发生顺序，带单调序号）。
    ///
    /// 用途：流量看护判定钩子真的死了之后，把这串键按原顺序补喂给引擎
    /// （见 <see cref="HotkeyEngine.FeedMissedRawKeys"/>）。**有界且幂等**由
    /// <see cref="RawReplayPolicy"/> 保证：每颗键最多补一次、一次最多
    /// <see cref="RawReplayPolicy.MaxKeysPerReplay"/> 颗、只补最近
    /// <see cref="RawReplayPolicy.ReplayWindowMs"/> 内的、一场最多补
    /// <see cref="RawReplayPolicy.MaxReplaysPerSession"/> 次。
    /// 钩子计数一旦动了就立刻清空：那些键已经进过引擎，补喂会变成重复触发。
    /// </summary>
    private readonly List<RawReplayPolicy.PendingKey> _rawSilentKeys = new();

    /// <summary>保护 <see cref="_rawSilentKeys"/>（Raw Input 线程写、看护线程取）。</summary>
    private readonly object _rawSilentGate = new();

    /// <summary>
    /// Raw Input 按键的全链路**物理事件编号**（v1.9.20 起从"补喂序号"升格）。
    ///
    /// 语义：每收到一颗真的物理键（探针过滤之后）自增一次，永不回退、永不复用。
    /// 它现在同时承担三件事：
    ///   ① 「同一颗键只补喂一次」的记账（`_rawReplayedThroughSeq` 与它比大小）；
    ///   ② 宏录制去重的**精确身份**（同一颗物理键的三条投喂路径共享同一个号）；
    ///   ③ 日志里的可对齐标记（`宏录制（Raw Input 补录）… [pkt=N]`）。
    /// 以前这里叫 `_rawSilentSeq`、只给补喂用，录制器那边只好靠 80ms 时间窗猜 ——
    /// 猜错的两个方向（多记一颗 / 长按被折叠）都是现场反馈过的。
    /// </summary>
    private long _rawPacketSeq;

    /// <summary>补喂已经记账到哪个序号；小于等于它的键永不再补。</summary>
    private long _rawReplayedThroughSeq;

    /// <summary>本场已经补过几次（上限见 <see cref="RawReplayPolicy.MaxReplaysPerSession"/>）。</summary>
    private int _rawReplays;

    /// <summary>上一次看到的钩子计数（用来判断"这些 Raw 按键钩子到底收没收到"）。</summary>
    private long _rawSilentHookCount = -1;

    /// <summary>上一次重装钩子的时刻（限频见 <see cref="RawReplayPolicy.RestartIntervalMs"/>）。</summary>
    private long _lastHookRestartMs;

    /// <summary>"重装被限频、退回纯 Raw 兜底"这条 Warn 每场只记一次。</summary>
    private bool _rawOnlyWarned;

    /// <summary>
    /// 按流量比对，发现"钩子已经被系统摘掉"就重装。
    ///
    /// 低级钩子的老坑：回调一旦超时（默认 300ms），系统会**静默**把它摘掉 ——
    /// 句柄还在、`IsHookAlive` 还是 true、钩子线程还活着（探活也正常），
    /// 但从这一刻起一个按键都收不到。表现就是"宏录制没反应""组合键全失灵"，
    /// 而界面上一切正常。
    ///
    /// Raw Input 不受影响，所以拿两边的增量对比就能判定：
    /// 连续两轮（约 6 秒）Raw Input 收到了键、钩子却零，就重装钩子。
    /// </summary>
    private void StartHookTrafficWatch()
    {
        _hookWatch = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(3),
        };
        _hookWatch.Tick += (_, _) => PumpHookTraffic();
        _hookWatch.Start();
    }

    /// <summary>
    /// 把「流量对比」这一轮丢到后台线程去跑 —— **界面线程只负责踢一脚**。
    ///
    /// ★ 这是另一个"无端卡一下"的现场来源，2026-11-30 修。
    /// 原来 Tick 里直接调 <see cref="CheckHookTraffic"/>，而它这条路往下会走到：
    ///   · <c>Engine.RestartHook()</c> —— 卸载 + 重装低级钩子，内部还要 Join 等钩子线程，最坏 3 秒；
    ///   · <c>_hookHost.Kill()</c> + <c>Engine.Start(installHook: true)</c> —— 杀进程再装钩子；
    ///   · <c>SendHookHostCommand("REHOOK")</c> —— 管道写。
    /// 这些全跑在 DispatcherTimer（也就是界面线程）上，于是"判定钩子被摘"的那一刻，
    /// 整个界面冻住几秒 —— 用户看到的是"软件无端卡一下"，而且越是在打字/调参数时越明显。
    ///
    /// 现在：Tick 只做一次 CAS 就返回（纳秒级），重活在后台跑，同一时刻只允许一轮。
    /// <see cref="Notify"/> 内部会把 Toast 调度回界面线程，从后台调用是安全的。
    /// </summary>
    private void PumpHookTraffic()
    {
        /* 顺手把"闸门最新状态"补发一次：它可能因为队列满没推出去。
         * 放在 CAS 之前 —— 这几个字节比下面那一整轮探活便宜得多，
         * 不该因为"上一轮还没跑完"就跟着被跳过。 */
        FlushSnippetScopeCommand();
        /* 五项状态同样按"可观察事实"补发（3s 一次）：断线期间丢的那条状态，
         * 下一次巡检就会重新送一遍，最后写入者赢，不怕重复。 */
        SendHostState();

        if (Interlocked.CompareExchange(ref _hookTrafficBusy, 1, 0) != 0) return;
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            try { CheckHookTraffic(); }
            catch (Exception ex) { CoreLog.Swallow(ex, "钩子流量检查"); }
            finally { Interlocked.Exchange(ref _hookTrafficBusy, 0); }
        });
    }

    /// <summary>
    /// 钩子自检的定时器：启动 3 秒后探一次，之后每 60 秒一次。
    ///
    /// 探针 = 自己敲一个不带标记的 F24，再数钩子有没有收到。
    /// 这是唯一不依赖"用户按键"的判据：钩子被系统摘掉时，
    /// 句柄在、线程活、探活 ping 也正常，只看状态永远发现不了。
    /// 探不到就重装 —— 装回来后热键才真正"能吞键"。
    /// </summary>
    private void StartHookProbe()
    {
        /* 排查用：CLP_PROBE_LOG=1 时每 2 秒探一次，并且**通过也记**。 */
        bool verbose = Environment.GetEnvironmentVariable("CLP_PROBE_LOG") == "1";

        var timer = new System.Windows.Threading.DispatcherTimer
        {
            /* 首次延迟 10 秒：启动那几秒窗口/页面在构建，注入按键不一定能立刻落地，
             * 早探会把"还没准备好"误判成"钩子坏了"—— 以前就是这么误触发重装的。 */
            Interval = TimeSpan.FromSeconds(verbose ? 2 : 10),
        };
        _probeTimer = timer;
        int round = 0;
        timer.Tick += (_, _) =>
        {
            round++;
            if (round == 1 && !verbose)
            {
                timer.Interval = TimeSpan.FromSeconds(60);
            }
            /* 探活一轮最坏要 3×900ms + 2×150ms ≈ 3 秒，里面还有一次 RestartHook 的 Join(3s)，
             * 以前它就跑在这个 DispatcherTimer 上 —— 也就是**界面线程**：
             * 钩子坏掉的那些机器上每 5 秒冻一次界面，用户以为"程序卡死了"。
             * 现在挪到后台跑，同一时刻只允许一轮（_probeBusy 单飞闸）。
             * 界面亲和的两处（定时器间隔、Toast）都各自 marshal 回去了。 */
            string why = round == 1 ? "启动自检" : "定期自检";
            if (Interlocked.CompareExchange(ref _probeBusy, 1, 0) != 0) return;
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                try { ProbeHookOnce(why, verbose); }
                catch (Exception ex) { CoreLog.Swallow(ex, "钩子自检"); }
                finally { Interlocked.Exchange(ref _probeBusy, 0); }
            });
        };
        timer.Start();
    }

    /// <summary>
    /// 【已永久停用】历史入口：钩子救不回来时"重启自己"。
    ///
    /// ★ 2026-11-30 硬闸：方法体只剩一条日志，**永远不启动新进程、不退出本进程**。
    ///
    /// 为什么整个拔掉而不是调参：用户的原话是"经常在我调整参数的时候自动重启，
    /// 一定要彻底断绝"。而这类"自愈式重启"的判据（钩子一段时间收不到键）本身就会误报 ——
    /// 管理员权限、安全软件、远程桌面、一次系统卡顿、甚至用户切走一会儿，
    /// 都能让"钩子失效"成立。判错的代价是**用户正在编辑的设置/手势/脚本直接消失**，
    /// 这个代价换不回"热键马上能用"，所以判断权一律交回用户。
    ///
    /// 钩子真坏了有兜底：探针分支会把热键切给 Raw Input；
    /// 真要换权限/重启，设置页有明确的「以普通权限重启」按钮 —— 由用户按，不由程序猜。
    /// </summary>
    private void RestartSelfForHookRecovery(bool force = false)
    {
        CoreLog.Warn("拒绝了「自动重启以恢复钩子」的请求：本版本不会自行重启进程"
            + (force ? "（force 也不例外）" : ""));
    }

    /// <summary>
    /// 等新进程真正接手（拿到单实例互斥体）。
    ///
    /// 为什么不"拉起就退"：本程序的退出链（网盘同步 / Rust 索引 / UIA·COM 收尾）
    /// 实测要 4~7 秒，而新进程启动后立刻抢互斥体、默认只等 1.2 秒 ——
    /// 判成"已有实例"就自己退掉，紧接着旧进程退完，**两个都没了**。
    /// 2026-11-30 14:05 的现场：新进程 14:05:17 退出，旧进程 14:05:21 才退完，
    /// 用户看到的就是"软件莫名其妙自己关了、托盘也没了"。
    /// </summary>
    private static bool WaitHandover(TimeSpan budget)
    {
        long deadline = Environment.TickCount64 + (long)budget.TotalMilliseconds;
        while (Environment.TickCount64 < deadline)
        {
            if (SingleInstance.IsHeldByAnotherProcess()) return true;
            Thread.Sleep(200);
        }
        return SingleInstance.IsHeldByAnotherProcess();
    }

    /// <summary>
    /// 当前有没有"用户正开着、可能带着没保存内容"的自有窗口。
    ///
    /// 只看**有 owner 的窗口**：录手势、确认框、设置子窗都是 `Owner = 主窗口` 弹的；
    /// Qbar / OSD / 手势覆盖层没有 owner，不算（它们本来就随叫随到）。
    /// 主窗口里的那一页（手势设置页）不是独立窗口，也不算。
    /// </summary>
    private static bool AnyOwnedDialogOpen()
    {
        try
        {
            var app = System.Windows.Application.Current;
            if (app == null) return false;
            foreach (Window w in app.Windows)
            {
                if (!w.IsVisible) continue;
                if (w.Owner != null) return true;
                if (w is Windows.GestureRecordWindow) return true;   // 保险：录制窗万一没 Owner
            }
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "检查自有对话框"); }
        return false;
    }

    /// <summary>
    /// 启动钩子宿主进程并等它 READY（最多 2.5 秒）。
    /// 详见 <see cref="Core.HookHost"/>：宿主是最小进程，不受本进程 GC 停顿影响。
    /// </summary>
    /// <summary>发给宿主的管理命令（CAPTURE 1/0 之类）队列里最多留这么多条。</summary>
    /// <remarks>
    /// 为什么要有上限：注入是**每按一次键**都要下沉的，一旦宿主那边没在收
    /// （连接抖动、控制线程卡住），无界队列会把命令一直吞下去，而
    /// <c>TryForward</c> 照样返回"成功" —— 表现就是手势动作、别名回删、
    /// 平滑滚动全部静默失效（2026-11-30 现场）。超过上限直接返回 false，
    /// 让调用方立刻改走本进程 SendInput。
    /// </remarks>
    private const int HookHostCommandLimit = 32;

    /// <summary>给宿主发一条管理命令（宿主连上来后按序写入）。false = 队列已堵，别再往里塞。</summary>
    private bool SendHookHostCommand(string command)
    {
        if (_hookHostCommands.Count >= HookHostCommandLimit) return false;
        _hookHostCommands.Enqueue(command);
        return true;
    }

    /// <summary>闸门命令的字面量（纯函数：主程序与宿主两头的协议只在两处拼，别各写一份）。</summary>
    internal static string SnippetScopeCommand(bool taken)
        => Core.HookHost.ScopeCommandPrefix + (taken ? " 1" : " 0");

    /// <summary>
    /// 告诉**持有钩子的那个进程**："Qbar 在自己展开片段，你的引擎让开"（或收回）。
    ///
    /// ## 为什么必须有这一条（2026-12-11）
    ///
    /// <see cref="Core.Input.SnippetScope"/> 是**进程内**静态量，而钩子在非管理员模式下
    /// 跑在 `--hookhost` 宿主进程里（见 <see cref="StartHookHost(bool)"/> 的
    /// `wantRelay = elevated`：普通权限 → 宿主装钩子）。于是主进程 Qbar 的 `Enter()`
    /// 宿主根本看不见，宿主的 <c>HotkeyEngine.ObserveSnippet</c> 照常跑完一整条链：
    /// 回删 5 个字符 + 注入正文 —— 而 Qbar 那边同时也在就地替换。
    ///
    /// 实测（1.9.0 真实二进制，沙箱 + `--qbar --text=`）就是这么坏掉的：
    ///   · 宿主：`[片段] 预装吞空格` `backspace↓ ×5` `U+0000 ×18`；
    ///   · Qbar：`[Qbar文本] 文本=[SANDBOX-OK] … 命中=否`（文本已被宿主换掉，当然不命中）；
    ///   · 两轮之后搜索框里是 `SANDBOX-OKSANDBOX-OK` —— 正文被贴了两遍。
    ///
    /// 只在"钩子真的交给宿主了"时发：否则钩子在本进程，本地 `SnippetScope` 已经够用，
    /// 多发一条只会让日志变吵（中继模式的宿主也会直接忽略非 INJECT 命令）。
    /// </summary>
    internal void NotifyHostPopupSnippetScope(bool taken)
    {
        if (!Engine.HookDelegatedToHost) return;

        /* ★ 2026-12-11（第二个坑）：闸门命令是**状态**，不是事件，不能走"会丢"的路。
         *
         * `SendHookHostCommand` 在上限 32 条时直接拒收。丢一条 `SNIPSCOPE 1` 的后果是
         * 两条路同时展开、正文被贴两遍；丢一条 `SNIPSCOPE 0` 的后果更隐蔽 ——
         * 宿主的闸门永远开着，**关掉面板之后任何地方都不再展开别名**，用户只能重启。
         *
         * 而当时唯一的兜底 `Core.HookHost.OrphanScopeExpired` 判的是"前台不是本程序"，
         * 用户收起面板后回到自己的设置窗口时这条判据不成立，兜底不会触发。
         *
         * 所以状态走单独的"最新值"槽：只保留最后一次，推不出去就留在槽里，
         * 由 3 秒一次的钩子流量巡检（PumpHookTraffic）和管道重连后各重发一次。
         * 最后写入者赢，与"事件"的排队语义正好相反 —— 这里要的就是最后写入者赢。 */
        Interlocked.Exchange(ref _snippetScopePending, taken ? 1 : 0);
        FlushSnippetScopeCommand();
    }

    /// <summary>
    /// 把"闸门最新状态"推给宿主。推不出去（队列满）就留在槽里等下一轮重发。
    ///
    /// 只在**确认推出去之后**才清槽，而且清的是"我推出去的那个值"：
    /// 期间状态又翻了（用户快速开合面板），新值必须留着，不能被当成已发送。
    /// </summary>
    private void FlushSnippetScopeCommand()
    {
        if (TryFlushScopeState(ref _snippetScopePending, SendHookHostCommand)) return;

        int pending = Volatile.Read(ref _snippetScopePending);
        CoreLog.WarnOnce("钩子宿主命令队列已满（片段闸门）",
            $"钩子宿主命令队列已满：片段闸门{(pending == 1 ? "接管" : "交回")}这条留给下一轮重发"
            + $"（{SnippetScopeCommand(pending == 1)}）");
    }

    /// <summary>
    /// 把待发的闸门状态推一次（逻辑在这里，发送通道由调用方传入，自检时换成假的）。
    ///
    /// 三条语义，缺一条就回到"丢状态"的老路上：
    ///   · 没有待发 → 什么都不做；
    ///   · 推成功 → 清槽，但只清"我推出去的那一个值"（CompareExchange）；
    ///   · 推失败 → **槽里的值原样留着**，下一轮再来。
    /// </summary>
    /// <returns>true = 已经没有待发状态（推成功或本来就没有）；false = 还堵着。</returns>
    internal static bool TryFlushScopeState(ref int pending, Func<string, bool> send)
    {
        int value = Volatile.Read(ref pending);
        if (value < 0) return true;

        if (!send(SnippetScopeCommand(value == 1))) return false;

        Interlocked.CompareExchange(ref pending, -1, value);
        return true;
    }

    /// <summary>
    /// 采集主进程眼里的五项宿主状态（纯读，不发送）。
    ///
    /// 只从"可观察事实"取值：引擎自己的开关 + 闸门静态量，不看"上次命令发没发成功"。
    /// 这样断线/队列满之后，下一轮补发的一定是**当前真值**而不是旧命令。
    /// </summary>
    internal Core.HookHost.HostStateSnapshot BuildHostState()
        => new(Engine.CaptureMode, Engine.Enabled, Engine.Suspended,
               Engine.SwallowUnavailable, Core.Input.SnippetScope.ExpandedByPopup);

    /// <summary>把当前状态写进"最新值槽"并推一次。推不出去就留槽里，由重连/3s 巡检补发。</summary>
    internal void SendHostState()
    {
        if (!Engine.HookDelegatedToHost) return;   // 钩子在本进程时没有宿主可发
        string wire = Core.HookHost.ToHostStateWire(BuildHostState());
        Interlocked.Exchange(ref _hostStatePending, wire);
        FlushHostState();
    }

    /// <summary>把"状态最新值"推一次；推不出去（队列满）就原样留槽。</summary>
    private void FlushHostState()
    {
        if (TryFlushLatestState(ref _hostStatePending, SendHookHostCommand)) return;
        CoreLog.WarnOnce("钩子宿主命令队列已满（状态快照）",
            "钩子宿主命令队列已满：状态快照留给下一轮重发（重连点/3s 巡检）");
    }

    /// <summary>
    /// 最新值槽的通用语义（逻辑在这里，发送通道由调用方传入，自检换成假的）：
    /// 没有待发 → 什么都不做；成功 → 只清"我推出去的那个值"；失败 → 槽里原样留着。
    /// </summary>
    /// <returns>true = 已无待发；false = 还堵着。</returns>
    internal static bool TryFlushLatestState(ref string? pending, Func<string, bool> send)
    {
        string? wire = Volatile.Read(ref pending);
        if (wire == null) return true;
        if (!send(wire)) return false;
        Interlocked.CompareExchange(ref pending, null, wire);
        return true;
    }

    /// <summary>
    /// 状态快照的两个补发点（自检 D26 接线断言用）。
    /// 常量集中在代码里，自检断言这两个点都登记了 —— 删掉任何一处调用点就红。
    /// </summary>
    internal static readonly string[] HostStateCheckpoints =
    {
        "PumpHookTraffic(3s)",
        "StartHookHostControlPipe(重连)",
    };

    /// <summary>
    /// 宿主的控制通道（本进程是服务端，宿主是客户端）。
    /// 目前只用来通知"开始/结束录键"：录键期间宿主不能吞键，否则触发键录不到。
    /// </summary>
    private void StartHookHostControlPipe(string pipeName, System.Threading.CancellationToken ct)
    {
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using var server = new System.IO.Pipes.NamedPipeServerStream(
                        pipeName + "-cmd", System.IO.Pipes.PipeDirection.Out, 1,
                        System.IO.Pipes.PipeTransmissionMode.Byte,
                        System.IO.Pipes.PipeOptions.None);
                    server.WaitForConnection();
                    CoreLog.Info("钩子宿主控制通道已连上（CAPTURE/SWALLOW/REHOOK/SNIPSCOPE/STATE 走这条）");
                    /* 重连的第一件事：把可能积在"最新值槽"里的状态补发出去。
                     * 断线期间攒下的那一条如果还留着，宿主会一直按旧状态跑 ——
                     * 那正是"关掉面板之后别名再也不展开"的样子。
                     * 状态在同一循环里比普通命令优先：每轮先推状态，再推一条事件。 */
                    FlushSnippetScopeCommand();
                    FlushHostState();
                    using var w = new System.IO.StreamWriter(server, System.Text.Encoding.UTF8) { AutoFlush = true };
                    while (server.IsConnected && !ct.IsCancellationRequested)
                    {
                        if (_hostStatePending != null) FlushHostState();
                        if (_hookHostCommands.TryDequeue(out string? cmd)) w.WriteLine(cmd);
                        else Thread.Sleep(30);
                    }
                    CoreLog.Warn("钩子宿主控制通道断开：命令会排队等它重连");
                }
                catch { Thread.Sleep(500); }
            }
        });
    }

    /// <summary>
    /// 录键 Changed 订阅的"只挂一次"判据（纯函数，自检钉住）。
    /// 提权早退分支和正常启动分支都会调用 EnsureCaptureSinkHooked —— 
    /// 少了这一格，两个入口各挂一次，录一次键会切两次状态。
    /// </summary>
    internal static bool ClaimCaptureSinkSubscription(ref bool hooked)
    {
        if (hooked) return false;
        hooked = true;
        return true;
    }

    /// <summary>
    /// 录键捕获窗 ↔ 引擎/宿主的联动，**只订阅一次**。
    ///
    /// 为什么提成一个方法（2026-12-13）：提权模式下 <see cref="StartHookHost(bool)"/>
    /// 现在会在最前面就返回（不再拉同级中继宿主），而这段订阅以前排在那之后 ——
    /// 一旦提前返回，提权用户的 `Engine.CaptureMode` 就永远不会被打开：
    /// 在「按下要发送的键」的捕获窗里按什么键都会**同时触发热键**（录键录成别的动作）。
    /// 所以两边都要调用它，且只订阅一次。
    /// </summary>
    private void EnsureCaptureSinkHooked()
    {
        if (!ClaimCaptureSinkSubscription(ref _captureSinkHooked)) return;
        KeyCaptureSink.Changed += open =>
        {
            Engine.CaptureMode = open;
            /* 没有宿主时这条命令只是入队（有上限 32），由控制管道那条循环消费；
             * 提权模式下压根没有宿主，入队几次后自然停在上限，不会无界增长。 */
            SendHookHostCommand(open ? "CAPTURE 1" : "CAPTURE 0");
            CoreLog.Info(open ? "开始录键：已通知宿主暂停吞键" : "结束录键：宿主恢复吞键");
        };
    }

    /// <summary>
    /// 启动钩子宿主（界面线程入口）：只负责把"设备专属改键"这个需要读设置的判断做完。
    /// </summary>
    private bool StartHookHost()
    {
        bool deviceScoped = false;
        try
        {
            deviceScoped = Settings.Global.BaseRemaps.Any(r => !string.IsNullOrWhiteSpace(r.Device))
                           || Core.Settings.DeviceProfiles.NeedsDeviceTracking(Settings);
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "读取设备专属改键设置"); }

        return StartHookHost(deviceScoped);
    }

    /// <param name="deviceScopedRemaps">
    /// 设置里是否存在"只在某只键盘上生效"的基础改键。为 true 时不能用宿主
    /// （宿主没有 Raw Input，拿不到设备信息），由主进程自己装钩子。
    /// 由调用方在界面线程算好再传进来 —— 宿主重启会在后台线程调用本方法，
    /// 那里不能去枚举可能正被界面修改的集合。
    /// </param>
    private bool StartHookHost(bool deviceScopedRemaps)
    {
        /* 自检 / 渲染 / 诊断模式不拉宿主：这些模式跑完就退，
         * 多一个常驻子进程只会在日志里制造噪音，也没有热键需求。 */
        if (Core.CliFlags.IsDiagnostic(Environment.GetCommandLineArgs().Skip(1)))
        {
            CoreLog.Info("诊断模式：不启动钩子宿主");
            return false;
        }

        if (deviceScopedRemaps)
        {
            CoreLog.Info("检测到设备专属改键：本次由主进程安装钩子，避免宿主丢失设备信息");
            return false;
        }

        /* ★ 2026-12-13：**提权模式下不再拉"同级中继宿主"**。
         *
         * 现场日志（16:06:58.576 / .577）是这样的：
         * ```
         * 钩子宿主自报：提升权限
         * ⚠ 宿主也是提升的：注入改由本进程直接发送（不走下沉）
         * ```
         * 也就是说那个常驻进程**既不管钩子也不管注入**，纯空转 —— 代价却很实在：
         * 多一个常驻进程、一条命名管道、一整类"管道堵住就静默全丢"的故障
         * （见 `ElevationState.ResolveRoute` 第 3 条例外的注释：现场就是这么整片失效的）。
         *
         * 为什么以前要拉：想在提权时借 explorer 起一个**普通权限**的宿主管注入。
         * 但经 ShellExecute 拉起来的子进程通常**同样是提升的**（UAC 不会替我们降权），
         * 于是那套设计在大多数机器上根本不成立，只剩副作用。
         *
         * 现在：提权时不拉宿主，钩子与注入都留在本进程 ——
         * `Engine.Start(installHook: !HookHostReady)` 里 `HookHostReady` 保持 false，
         * 所以钩子一定装在本进程（这本就是提权时唯一正确的形态：提升的钩子才看得见
         * 提升窗口的输入），`HookDelegatedToHost` 不会被置真，热键不会整体失灵。
         * 自证：`--tray` 提权启动时日志里那条 `[权限] …；注入路线：InProcess（钩子在本进程）`。 */
        /* 调试逃生开关（默认 false）：打开才回到"提权拉中继宿主"的老路径，
         * 协议一个字不改（INJECT/RELAY 都在）。默认 false 时下面这段早退照旧。 */
        bool forceLegacyRelay = Settings.Advanced.ForceLegacyRelayHost;

        if (Core.App.ElevationState.Elevated && !forceLegacyRelay)
        {
            /* 结构化日志：IL / 钩子归属 / 注入路线各占一个字段，排障时一眼分清三件事。 */
            CoreLog.Info("[权限] IL=Elevated, Hook=InProcess, Route=InProcess；"
                         + "提权模式下不再拉同级中继宿主（宿主也是提升的，中继无意义；钩子留在本进程）；"
                         + "注入路线：InProcess（本进程直接 SendInput）");

            /* 以前这段订阅排在"拉宿主"之后，提前返回就漏了 ——
             * 提权用户在捕获窗里按什么键都会同时触发热键。补齐（只订阅一次）。 */
            EnsureCaptureSinkHooked();
            return false;
        }

        string pipeName = $"clp-hook-{Environment.ProcessId}";
        try
        {
            string? exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return false;

            /* 普通权限下宿主就是"钩子进程"（不是中继）：由它装钩子、跑热键。
             * --relay 只留给历史路径与诊断（提权 + ForceLegacyRelayHost=true 时走老路），
             * 正常启动不再使用。 */
            bool wantRelay = Core.App.ElevationState.Elevated;

            var hostArgs = new List<string> { "--hookhost", pipeName, Environment.ProcessId.ToString() };
            if (wantRelay) hostArgs.Add("--relay");

            if (!Core.App.HookHostLauncher.TryStart(exe, hostArgs.ToArray(), wantRelay, out var startedHost))
            {
                CoreLog.Warn("启动钩子宿主失败，改由本进程自己装钩子："
                             + Core.App.HookHostLauncher.LastDetail);
                return false;
            }

            _hookHost = startedHost;
            _hookHostRelay = wantRelay;
            CoreLog.Info($"钩子宿主启动：{Core.App.HookHostLauncher.LastMode}"
                         + (Core.App.HookHostLauncher.LastDetail.Length > 0
                            ? "（" + Core.App.HookHostLauncher.LastDetail + "）" : "")
                         + (wantRelay ? "；中继模式" : "；钩子模式"));

            var ready = new ManualResetEventSlim(false);
            var hookFailed = new ManualResetEventSlim(false);
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    using var server = new System.IO.Pipes.NamedPipeServerStream(
                        pipeName, System.IO.Pipes.PipeDirection.In, 1,
                        System.IO.Pipes.PipeTransmissionMode.Byte,
                        System.IO.Pipes.PipeOptions.None);
                    server.WaitForConnection();
                    using var reader = new System.IO.StreamReader(server, System.Text.Encoding.UTF8);
                    string? line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (line.StartsWith("HELLO	", StringComparison.Ordinal))
                        {
                            /* HELLO <是否提升> <pid>：宿主的自我介绍。
                             * 经 explorer 拉起时我们拿不到 Process 句柄，按 PID 补一个，
                             * 否则退出时 Kill 不掉、会留下孤儿占着管道。 */
                            var hello = line.Split('	');
                            _hookHostElevated = hello.Length > 1 && hello[1] == "1";
                            /* 同步给注入路由：宿主同级 ⇒ 下沉没有意义（见 ElevationState.ResolveRoute）。
                             * HELLO 正常在接上 SendLine 之前到达，这里补一次是为了宿主重启后的新身份。 */
                            Core.App.InjectionBridge.HostElevated = _hookHostElevated == true;
                            if (hello.Length > 2 && int.TryParse(hello[2], out int hostPid) && hostPid > 0)
                            {
                                _hookHostPid = hostPid;
                                if (_hookHost == null)
                                {
                                    try { _hookHost = System.Diagnostics.Process.GetProcessById(hostPid); } catch { }
                                }
                            }
                            CoreLog.Info($"钩子宿主自报：{(_hookHostElevated == true ? "提升权限" : "普通权限")}，PID={_hookHostPid}");
                            continue;
                        }
                        if (line == "READY") { ready.Set(); continue; }
                        if (line == "BYE") break;
                        if (Environment.GetEnvironmentVariable("CLP_MIRROR_LOG") == "1")
                            CoreLog.Info($"[镜像] {line}");

                        if (line.StartsWith("KEY\t", StringComparison.Ordinal))
                        {
                            var p3 = line.Split('\t');
                            if (p3.Length >= 3 && int.TryParse(p3[1], out int k) && p3[2] == "1")
                            {
                                KeyCaptureSink.Push(k, true);
                                _dispatcher.BeginInvoke(() => Engine.ApplyRemoteKey(k, true));
                            }
                            else if (p3.Length >= 3 && int.TryParse(p3[1], out int k2))
                            {
                                KeyCaptureSink.Push(k2, false);
                                _dispatcher.BeginInvoke(() => Engine.ApplyRemoteKey(k2, false));
                            }
                            continue;
                        }
                        if (line.StartsWith("TRIG\t", StringComparison.Ordinal))
                        {
                            var p4 = line.Split('\t');
                            bool held = p4.Length > 1 && p4[1] == "1";
                            int layer = p4.Length > 2 && int.TryParse(p4[2], out int l0) ? l0 : -1;
                            string key = p4.Length > 3 ? p4[3] : "";
                            _dispatcher.BeginInvoke(() => Engine.ApplyRemoteTrigger(held, key, layer));
                            continue;
                        }
                        if (line.StartsWith("LAYER\t", StringComparison.Ordinal))
                        {
                            if (int.TryParse(line[6..], out int l1))
                                _dispatcher.BeginInvoke(() => Engine.ApplyRemoteLayer(l1));
                            continue;
                        }

                        if (line == "HOOKFAIL")
                        {
                            CoreLog.Warn("钩子宿主报告：钩子没有生效，改由主进程安装");
                            hookFailed.Set();

                            /* 2026-11-30：**不再自动重启**。
                             * 用户正在用电脑（比如拖设置页的滑杆）时窗口突然消失再出来，
                             * 代价远大于收益；钩子没生效照样有 Raw Input 接管热键。
                             * 要降权重启，设置里已有「以普通权限重启」这个明确入口。 */
                            if (_hookHostReady && Core.ElevationHelper.IsElevated && !_selfRestartTried)
                            {
                                _selfRestartTried = true;
                                CoreLog.Warn("钩子宿主报告钩子没生效：热键改由 Raw Input 兜底，不自动重启");
                                Notify(Loc.T("键盘钩子没生效：热键暂时走 Raw Input 兜底，需要时可在设置里「以普通权限重启」。"));
                            }
                            continue;
                        }
                        if (!line.StartsWith("ACT\t", StringComparison.Ordinal)) continue;

                        var parts = line.Split('\t');
                        if (parts.Length < 2) continue;
                        string action = parts[1];
                        string arg = parts.Length > 2 ? parts[2] : "";

                        /* 新版宿主把参数 Base64 了；旧版是原文。先按新协议解，
                         * 解不开再按旧协议用，避免升级瞬间管道两端版本不一致。 */
                        if (arg.Length > 0)
                        {
                            try
                            {
                                arg = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(arg));
                            }
                            catch (FormatException)
                            {
                                /* 旧协议原文，保持原样 */
                            }
                        }

                        _dispatcher.BeginInvoke(() =>
                        {
                            try { InvokeAction(action, arg); }
                            catch (Exception ex) { CoreLog.Swallow(ex, "宿主动作"); }
                        });
                    }
                }
                catch (Exception ex) { CoreLog.Warn("钩子宿主管道异常：" + ex.Message); }

                /* 中继没了：注入自动退回本进程（TryForwardToRelay 发现通道断开
                 * 就会返回 false）。提升的主进程直接发，高 → 低本来就允许。 */
                if (_hookHostRelay)
                {
                    _hookHostRelay = false;
                    Core.App.InjectionBridge.Detach();
                    CoreLog.Warn("注入中继已退出：改回本进程直接发送输入");
                }

                if (_hookHostReady)
                {
                    _hookHostReady = false;
                    Engine.HookDelegatedToHost = false;
                    CoreLog.Warn("钩子宿主已退出，改由本进程自己装钩子");

                    /* 宿主没了 = 抬起的按键再也收不到：先把改键目标键松开，
                     * 否则用户按着 Ctrl 的那一刻宿主崩掉，Alt 会一直按着。 */
                    try { Engine.ReleaseRemapTargets(); } catch (Exception ex) { CoreLog.Swallow(ex, "宿主退出时松开改键"); }
                    _dispatcher.BeginInvoke(() =>
                    {
                        try
                        {
                            /* 交接前把系统里可能悬空的键清一遍：宿主死掉的瞬间，
                             * 用户正按着的那几个键不会再有抬起事件。 */
                            Core.Input.InputSafety.ReleaseAll();
                            Engine.RestartHook();
                        }
                        catch (Exception ex) { CoreLog.Swallow(ex, "接管钩子"); }
                    });

                    /* 已经由本进程接管（热键不能有空窗），几秒后再试着把宿主拉起来；
                     * 成功则把钩子交还宿主，失败就永久留在本进程。 */
                    ScheduleHookHostRecovery();
                }
            });

            /* 重启宿主时先停掉上一轮的控制管道循环（否则它会带着旧管道名空转重试）。 */
            try { _hostPipeCts?.Cancel(); } catch { }
            _hostPipeCts?.Dispose();
            _hostPipeCts = new System.Threading.CancellationTokenSource();
            StartHookHostControlPipe(pipeName, _hostPipeCts.Token);

            /* 录键期间：本进程引擎与宿主都停止吞键，并把宿主的按键喂进捕获窗。 */
            EnsureCaptureSinkHooked();

            /* v1.9.5：等 READY 从"盲等 2.5 秒"改成"可早退"。
             *
             * 成功路径本来就不等满 —— READY 一到 WaitAny 立刻返回，耗时 = 宿主启动到装完钩子。
             * 真正白等的是**失败路径**：宿主被拦/启动即崩/缺 iphook.dll，进程早就没了，
             * 而 WaitAny 只认 ready 和 hookFailed 两个信号，于是固定坐满 2500ms 才回退。
             * 那一段里既没有窗口也没有热键（窗口在 AppHost.Start 的 CreateTray/ShowMainWindow
             * 之后才建），用户看到的就是"双击后两三秒没反应，然后才出托盘"。
             *
             * 为什么不改成异步：下面 `Engine.Start(installHook: !hookHostReady)` 必须在这一句
             * 之后立刻知道钩子归谁。异步化就得改成"先装自己的钩子、READY 到了再交接"，
             * 而那套交接（DetachHookForHost + dispatcher 往返 + 回滚）正是
             * ScheduleHookHostRecovery 在做的事 —— 为省几百毫秒把它搬进启动路径，
             * 换来的是"钩子归属判错"的风险，而 _hookHostReady 同时是 SNIPSCOPE 闸门和
             * 注入下沉的前提（v1.9.1 刚因为这个出过事）。所以：不动控制流，只让它能早退。
             */
            HostWaitOutcome outcome = WaitHostReady(ready, hookFailed, HostWaitBudgetMs);

            if (outcome == HostWaitOutcome.Ready)
            {
                string hostPidText = (_hookHost?.Id ?? _hookHostPid).ToString();

                if (_hookHostRelay)
                {
                    /* 中继模式：钩子**不**交给宿主（它看不见提升窗口的输入），
                     * 只把"发送输入"这条腿接到宿主的控制管道上。
                     * 返回值 false 是有意的：调用方据此让本进程继续装钩子。 */
                    Core.App.InjectionBridge.HostElevated = _hookHostElevated == true;
                    Core.App.InjectionBridge.SendLine = cmd =>
                    {
                        /* 队列满了 = 宿主没在收，这条命令根本没交出去。
                         * 必须如实返回 false，让 InputSender 立刻自己 SendInput ——
                         * 返回 true 却没人执行，就是"手势触发了、功能没生效"。 */
                        return SendHookHostCommand(cmd);
                    };
                    CoreLog.Info($"注入中继已就绪（PID={hostPidText}）："
                                 + (_hookHostElevated == false
                                     ? "宿主为普通权限，注入由它代发"
                                     : "⚠ 宿主也是提升的：与主进程同一完整性级别，"
                                       + "注入改由本进程直接发送（不走下沉）"));
                    return false;
                }

                _hookHostReady = true;
                Engine.HookDelegatedToHost = true;
                CoreLog.Info($"钩子宿主已就绪（PID={hostPidText}）：钩子由它负责");

                /* ★ 交接补发：Qbar 可能**赶在宿主就绪之前**就打开了（`--qbar` 启动、
                 * 或者用户在启动那一秒按了唤出键）。那一刻 `HookDelegatedToHost` 还是
                 * false，闸门命令自然没发出去；而 HoldSnippetScope 不会再来一次 ——
                 * 结果就是这次面板里两条路同时展开（正文贴两遍）。
                 * 现在把**当前状态**补投一次：闸门开着就补一条 SNIPSCOPE 1。 */
                if (Core.Input.SnippetScope.ExpandedByPopup)
                {
                    CoreLog.Info("钩子宿主就绪时 Qbar 已接管片段：补发闸门命令");
                    NotifyHostPopupSnippetScope(true);
                }
                /* 交接点也补一份完整状态：主进程此刻的状态可能和宿主"上次那条命令"
                 * 已经不一致（启动那一秒用户切了层/开了捕获窗），以可观察事实为准。 */
                SendHostState();
                return true;
            }

            if (outcome == HostWaitOutcome.HookFailed)
                CoreLog.Warn("钩子宿主未能安装钩子，改由本进程自己装钩子");
            else if (outcome == HostWaitOutcome.HostExited)
                CoreLog.Warn("钩子宿主进程已退出，改由本进程自己装钩子");
            else
                CoreLog.Warn($"钩子宿主 {HostWaitBudgetMs} 毫秒内没有就绪，改由本进程自己装钩子");

            Core.App.InjectionBridge.Detach();
            _hookHostRelay = false;
            try { _hookHost?.Kill(); } catch { }
            _hookHost = null;
            return false;
        }
        catch (Exception ex)
        {
            CoreLog.Warn("启动钩子宿主失败，改由本进程自己装钩子：" + ex.Message);
            Core.App.InjectionBridge.Detach();
            _hookHostRelay = false;
            try { _hookHost?.Kill(); } catch { }
            _hookHost = null;
            return false;
        }
    }

    /// <summary>
    /// 宿主意外退出后的恢复：立刻由本进程接管（已在调用点做过），几秒后再尝试
    /// 把宿主拉起来；成功则把钩子交还宿主，失败就永久留在本进程。
    ///
    /// 为什么要设上限：宿主如果一启动就崩（环境问题、被杀软拦），无限重启只会
    /// 变成"每 4 秒起一个进程"。每场会话最多 2 次、且两次之间至少隔 5 分钟。
    /// 为什么先停本进程钩子再起宿主：两者同时装钩子时，同一个按键会被两个引擎
    /// 各执行一次（历史上"按一下打开两个程序"的事故）。
    /// </summary>
    private void ScheduleHookHostRecovery()
    {
        if (Exiting) return;
        long now = Environment.TickCount64;
        if (_hostRecoveries >= 2) return;
        if (_lastHostRecoveryAtMs != 0 && now - _lastHostRecoveryAtMs < 5 * 60_000) return;
        if (Interlocked.Exchange(ref _hostRecovering, 1) != 0) return;

        _hostRecoveries++;
        _lastHostRecoveryAtMs = now;
        CoreLog.Warn($"钩子宿主恢复：4 秒后尝试重启（第 {_hostRecoveries} 次，上限 2 次）");

        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            bool detached = false;
            try
            {
                await System.Threading.Tasks.Task.Delay(4000).ConfigureAwait(false);
                if (Exiting || _hookHostReady) return;

                /* 需要读设置里的"设备专属改键"：只能回界面线程读（集合可能正被编辑）。 */
                bool deviceScoped = false;
                try
                {
                    _dispatcher.Invoke(() => deviceScoped =
                        Settings.Global.BaseRemaps.Any(r => !string.IsNullOrWhiteSpace(r.Device))
                        || Core.Settings.DeviceProfiles.NeedsDeviceTracking(Settings));
                }
                catch (Exception ex)
                {
                    CoreLog.Swallow(ex, "恢复宿主前读取设备改键设置");
                    return;
                }

                if (deviceScoped)
                {
                    CoreLog.Warn("有设备专属改键：不再尝试宿主，继续由本进程装钩子");
                    return;
                }

                /* 先停本进程钩子，避免宿主就绪后短暂出现"双钩子"。
                 * 这一步会带来最多 2.5 秒的热键空窗 —— 只发生在恢复路径上，
                 * 比"一个按键执行两次动作"安全得多。 */
                _hookHandover = true;
                _dispatcher.Invoke(() =>
                {
                    try { Engine.DetachHookForHost(); detached = true; }
                    catch (Exception ex) { CoreLog.Swallow(ex, "恢复宿主前停用本进程钩子"); }
                });

                if (!detached || Exiting) return;

                /* StartHookHost 最多等 2.5 秒 READY，所以放后台线程，不卡界面。 */
                if (!StartHookHost(deviceScopedRemaps: false))
                {
                    CoreLog.Warn("钩子宿主重启失败，已恢复本进程钩子");
                    _ = _dispatcher.BeginInvoke(() =>
                    {
                        try
                        {
                            Engine.HookDelegatedToHost = false;
                            Engine.RestartHook();
                        }
                        catch (Exception ex) { CoreLog.Swallow(ex, "恢复本进程钩子"); }
                    });
                    return;
                }

                CoreLog.Info("钩子宿主已重启并接管（本进程钩子已停用）" +
                             (Engine.HookInstalled ? "——警告：本进程钩子仍在，请用 --diag 反馈" : ""));
            }
            catch (Exception ex)
            {
                CoreLog.Warn("钩子宿主恢复异常：" + ex.Message);
                if (detached && !Exiting)
                {
                    try
                    {
                        _ = _dispatcher.BeginInvoke(() =>
                        {
                            Engine.HookDelegatedToHost = false;
                            Engine.RestartHook();
                        });
                    }
                    catch { /* 退出过程中忽略 */ }
                }
            }
            finally
            {
                _hookHandover = false;   // 交接结束，自愈逻辑恢复工作
                Interlocked.Exchange(ref _hostRecovering, 0);
            }
        });
    }

    /// <summary>
    /// "钩子改走 Raw Input" 的提示 —— **延迟 5 秒再决定要不要说**。
    ///
    /// 2026-12-02 现场两次（17:24:30 / 18:57:18）都是同一个剧本：判据触发 →
    /// 立刻重装 → 16~18ms 后钩子就恢复了。这种抖动用户根本感觉不到，
    /// 弹一条"键盘钩子收不到按键"只会让人以为软件坏了。真持续坏了才值得说。
    /// </summary>
    private void NotifyRawFallbackDeferred()
    {
        if (_degradedNotified) return;
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            await System.Threading.Tasks.Task.Delay(5000).ConfigureAwait(false);
            if (!Engine.RawFallbackActive) return;      // 已经自己恢复了，别说
            _ = _dispatcher.BeginInvoke(new Action(() =>
            {
                if (_degradedNotified) return;
                _degradedNotified = true;
                Notify(Loc.T("键盘钩子收不到按键，已改用 Raw Input 触发热键：热键能用，但被吞的键仍会传给当前程序"));
            }));
        });
    }

    /// <summary>
    /// 「句柄还在链上，但系统不再把按键投递进来」—— **首次**出现时告诉用户一次。
    ///
    /// 为什么值得单独一条提示：这一格的真相是"钩子是好的，只是没人往里投递"，
    /// 而所有旧文案都写成"钩子被摘掉/钩子失效"，用户会以为软件坏了、去重启、
    /// 甚至去重装系统级输入组件。必须让他知道**降级范围**：
    /// 热键与宏录制正常（Raw Input 兜底），吞键与长按抑制暂时用不了。
    ///
    /// 为什么只提示一次：这条判定每 3 秒会再判一次（`_rawSinceHook` 攒够 6 个键就判），
    /// 每次都弹就是骚扰。
    /// 文案走 <see cref="AppHost.Notify"/> 的统一翻译出口，所以这里给中文原文；
    /// 英文词条在 `src/InputPlus.Localization/Assets/Lang/en-US.json`。
    /// </summary>
    private void NotifySilentWhileInstalledOnce()
    {
        if (_silentWhileInstalledNotified) return;
        _silentWhileInstalledNotified = true;
        Notify(Loc.T("键盘钩子还在，但系统不再把按键投递给它（多半是安全软件或链上更前面的钩子拦了投递）：已改用 Raw Input —— 热键与工作流录制正常，吞键和长按抑制暂时用不了"));
    }

    /// <summary>
    /// 泵故障状态机的生产适配器（自检用 fake 替身，不碰真实钩子）。
    /// 只在 ForcePumpRebuild 打开、且判据是 PumpStalled 时才会被 new 出来。
    /// </summary>
    private sealed class EnginePumpControl : IHookPumpControl
    {
        private readonly AppHost _host;

        internal EnginePumpControl(AppHost host) { _host = host; }

        public bool RebuildWithNewEpoch()
            => _host.Engine.ForceRebuildHookPump("探针判定泵卡死（强制重建，已绑新消费代次）");

        public bool Reverify()
        {
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                Thread.Sleep(150);
                if (_host.Engine.ProbeHook(900) == true) return true;
            }
            return false;
        }

        public void NotifyDegraded()
        {
            if (_host._degradedNotified) return;
            _host._degradedNotified = true;
            _host.Notify(Loc.T("键盘钩子失效了，热键暂时用不了：可以继续用，也可以稍后重启程序恢复"));
        }

        public void BackOff()
        {
            _host._probeFailures++;
            _host.BackOffProbeInterval();
        }
    }

    private void ProbeHookOnce(string why, bool verbose = false)
    {
        /* 只有"钩子真的在宿主进程里"才该跳过：提权/中继模式下钩子在本进程，
         * 探针必须照跑 —— 不然钩子静默摘掉后没有任何一条路径会发现并修它。 */
        if (HostOwnsHook || _hookHandover) return;

        /* ★ 1.9.18：录制期间 **不探针、不重装**。
         *
         * 三个理由，全都有现场：
         *   1. 探针要注入一颗 F24。钩子这条路认得出它（`InputSender.LevelSelfTest`
         *      在 `HotkeyEngine.OnKeyEvent` 里直接放行），但 Raw Input 认不出（拿不到
         *      dwExtraInfo）—— 钩子恰好被摘时，这颗 F24 会以"用户按键"的身份录进宏。
         *      用户 2026-12-14 的原话就是"录制宏的时候没有按 F24，录制里却出现了 F24"。
         *   2. 重装 = `ResetTriggerState("钩子重装")` + 钩子链上一次空窗，录制期间
         *      会把键序与吞键状态打断（录出来的宏多一步/少一步，且查不出原因）。
         *   3. 这段窗口本来就不需要探针：用户正在敲键，钩子没收到而 Raw Input 收到了，
         *      `CheckHookTraffic` 照样会发现。
         * 录制结束后由 `AppHost.SetMacroRecorder(null)` 把间隔复位到 60 秒。 */
        if (Engine.MacroRecorder is { IsRecording: true })
        {
            if (!_probeSkipLogged)
            {
                _probeSkipLogged = true;
                CoreLog.Info("宏录制进行中：跳过钩子自检（不注入探针、不重装钩子），录制结束后恢复常规节奏");
            }
            /* verbose（CLP_PROBE_LOG=1）是排查用，保持 2 秒节奏不动。 */
            if (!verbose) SetProbeInterval(TimeSpan.FromSeconds(_probeFailures >= 3 ? 30 : 15));
            return;
        }
        _probeSkipLogged = false;

        /* 探针窗口的两条基线：Raw Input 和钩子各记一份（下面 !ok 那段要用）。
         * 刻意用局部变量而不是 _lastRawCount —— 那是 CheckHookTraffic 的账，
         * 在这里改它会打乱那边的增量计算，把"钩子摘掉"误判成"没按键"。 */
        long rawBase = Interlocked.Read(ref _rawKeyCount);
        long hookBase = Engine.KeyEventCount;
        /* 归因基线：和 `rawBase` 同一时刻取（原因同 `_lastRawOwnCount` 的说明）。 */
        long ownBase = Interlocked.Read(ref _rawOwnWindowCount);

        /* ★ 1.9.18：再加两条基线 —— 原生侧事件数与泵心跳。
         * 有了这三个增量（原生收到多少 / C# 交付多少 / 泵转了几圈），
         * 探针失败才有办法分清"钩子死了"和"泵死了"（见 HookPumpPolicy）。 */
        long nativeBase = Engine.HookNativeEventCount;
        long pumpBase = Engine.HookPumpBeats;

        try
        {
            /* 单次失败不算数：启动期注入可能只是慢了一拍。
             * 连续三次都收不到才认为钩子真的坏了 —— 误判一次就要重装一次，
             * 而重装是有代价的（旧线程卸新钩子的竞态就是这么触发的）。 */
            bool ok = false;
            bool inconclusive = false;
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                var r = Engine.ProbeHook(attempt == 1 ? 600 : 900);
                if (r == true) { ok = true; break; }
                if (r == null) { inconclusive = true; break; }
                Thread.Sleep(150);
            }

            /* 注入本身失败（前台是提权窗口时 UIPI 会拒绝 SendInput）：
             * 这跟钩子坏没坏无关，什么都不能下结论。 */
            if (!ok && inconclusive)
            {
                CoreLog.Warn($"钩子自检无法进行（{why}）：注入按键被系统拒绝，错误码 {Core.Input.InputSender.LastInjectError}" +
                             "（前台是管理员窗口时是正常的），本次不重装");
                return;
            }

            /* ★ 注入没回声 ≠ 钩子坏了 —— 先问 Raw Input 这条独立通路（2026-12-01）。
             *
             * 现场：SendInput 在内核层被丢掉（火绒的输入防护），Engine.ProbeHook
             * 于是恒返回 false。旧逻辑据此判"钩子坏了"→ 重装 → 复验还是 false →
             * 一路走到注入熔断 + 反复重装；而钩子其实一直在正常工作，
             * 手工按键和 Raw Input 都看得见。这是典型的"拿被掐断的信号做体检"。
             *
             * Raw Input 和低级钩子是完全独立的两条通路，拿它做对照才有意义：
             *   · 钩子这两秒也收到过键   → 钩子好的，注入被挡而已，不重装
             *   · Raw 也没收到键         → 这段时间根本没人打字，注入失败证明不了任何事
             *   · Raw 有、钩子零         → 钩子真被摘了，才轮到下面重装
             */
            if (!ok)
            {
                long rawDelta = Interlocked.Read(ref _rawKeyCount) - rawBase;
                long hookDelta = Engine.KeyEventCount - hookBase;

                /* ★ 2026-12-14：先把"打在自家窗口上的那些"扣掉，再谈钩子的事。
                 *
                 * 现场（11:13:42.595）：「钩子自检失败，且 Raw Input 收到 9 个按键而钩子 0 个：
                 * 钩子确实被摘掉了（定期自检）」—— 而同一分钟前台一直是 `inputplus.exe`。
                 * 提权运行时钩子在 medium IL 的 `--hookhost` 里，UIPI 明文规定投递给
                 * 高完整性级别窗口的输入**不会**送到低 IL 进程的低级钩子：
                 * 这 9 颗键进不了钩子是结构决定的，`osStripped=0` 也说明句柄从没被摘。
                 * `Engine.ProbeHook` 注入的 F24 正好打在自家窗口上，于是连"注入被挡"
                 * 都算不上证据 —— 这一轮**什么都证明不了**。
                 * 归因只是把它算成 0 颗；真正"不下结论"的护栏在下面泵的三格判定之后
                 * （`SilenceIsConclusive`），因为泵的死活与"前台是谁"无关，那一格照判。 */
                long ownDelta = Interlocked.Read(ref _rawOwnWindowCount) - ownBase;
                long attributable = HookTrafficAttribution.Attributable(rawDelta, ownDelta);

                /* 明文留痕：这条判定是"用户看到'钩子没收到按键'提示"的唯一来源，
                 * 而它的日志原来是加密的 —— 用户问"为什么老提示"时什么都看不到。
                 * 有 --trace 时这里会写进 logs\keys-trace.log：
                 *   ok=False inconclusive=… hookΔ=0 rawΔ=7 → 就是真没收到
                 *   hookΔ=0 rawΔ=0 → 只是这段时间没人按键（不该提示） */
                Core.Input.KeyboardHook.TraceNote(
                    $"probe-fail: {why} ok={ok} inconclusive={inconclusive} " +
                    $"hookΔ={hookDelta} rawΔ={rawDelta} ownΔ={ownDelta} attributable={attributable} " +
                    $"failures={_probeFailures + 1} " +
                    $"native={(Engine.HookNativeMode ? "yes" : "no")} installed={Engine.HookInstalled}");

                if (hookDelta > 0)
                {
                    CoreLog.Info($"钩子自检没有回声，但探针期间钩子收到了 {hookDelta} 个按键：" +
                                 $"钩子是好的，注入被挡而已，本次不重装（{why}）");
                    _probeFailures = 0;
                    if (!verbose && _probeTimer?.Interval != TimeSpan.FromSeconds(60))
                        SetProbeInterval(TimeSpan.FromSeconds(60));
                    return;
                }

                /* ★ 1.9.18：钩子 0 个事件 —— 但这还分四种情况，处置完全不同。
                 *
                 * 以前这里只有一条路：`Engine.RestartHook()`。而它（以及内置看门狗）
                 * 在原生模式下只调 `NativeHook.Rearm()`，**从不重建 C# 的泵线程** ——
                 * 泵一死，探针永远失败、每轮重装都白做，只能重启进程。
                 * 现场：13:51:08 ~ 13:52:08 每 10 秒"自检失败 → 正在重装 → 仍然失败"连刷 9 轮。 */
                long nativeDelta = Engine.HookNativeEventCount - nativeBase;
                long pumpDelta = Engine.HookPumpBeats - pumpBase;
                var verdict = HookPumpPolicy.Judge(
                    Engine.HookNativeMode, nativeDelta, hookDelta, pumpDelta, Engine.HookPumpAlive);

                KeyboardHook.TraceNote($"probe-verdict: {verdict} nativeΔ={nativeDelta} pumpΔ={pumpDelta} " +
                                       $"pumpAlive={Engine.HookPumpAlive} pumpStalledMs={Engine.HookPumpStalledMs}");

                if (verdict == HookPumpPolicy.Verdict.PumpExited)
                {
                    CoreLog.Warn($"[钩子] 泵线程已退出（累计心跳 {Engine.HookPumpBeats}，最后一次心跳在 " +
                                 $"{Engine.HookPumpStalledText}）" +
                                 $"而原生钩子在收键（探针期间原生收到 {nativeDelta} 个、C# 交付 0 个）：" +
                                 $"只重建泵线程，不重装钩子（{why}）");
                    bool rebuilt = Engine.EnsureHookPump("探针判定泵线程已退出");
                    bool pumpRecovered = false;
                    for (int attempt = 1; rebuilt && attempt <= 3; attempt++)
                    {
                        Thread.Sleep(150);
                        if (Engine.ProbeHook(900) == true) { pumpRecovered = true; break; }
                    }
                    if (pumpRecovered)
                    {
                        _probeFailures = 0;
                        if (!verbose) SetProbeInterval(TimeSpan.FromSeconds(60));
                        CoreLog.Info("重建泵线程后自检通过：钩子已恢复（没有重装钩子，没有空窗）");
                        return;
                    }
                    /* ★ 1.9.18（R2）：`rebuilt` 的语义改成了"有界等待之后泵线程真的活了"，
                     * 不再是"CAS 抢没抢到"。以前另一条线程正在 `Start()` 的窗口里会被判成
                     * "没能重建"，白等一轮（30 秒后才复验）。现在只在**等待后仍未起活**时
                     * 才说"没能重建"，其余情况如实说明"重建了但这一轮没回声"。 */
                    CoreLog.Warn("重建泵线程之后自检仍然失败" +
                                 (rebuilt ? "（泵已重建，但这一轮探针还没回声，下一轮复验）"
                                          : "（有界等待 50ms 后泵线程仍未起活：本次没能重建，等下一轮）"));
                    /* ★ 1.9.18（R3）：这条分支以前直接 return，绕过了下面的降级提示
                     * （`_degradedNotified` 那段）—— 而此时用户的真实感受就是"热键全没了"，
                     * 却一句话都看不到。补在同一条 Notify 出口上（`ToastWindow.Show` 内部
                     * 自己会 marshal 到界面线程，不需要我们另写调度）。 */
                    if (!_degradedNotified)
                    {
                        _degradedNotified = true;
                        Notify(Loc.T("键盘钩子失效了，热键暂时用不了：可以继续用，也可以稍后重启程序恢复"));
                    }
                    _probeFailures++;
                    BackOffProbeInterval();
                    return;
                }

                if (verdict == HookPumpPolicy.Verdict.PumpStalled)
                {
                    /* 线程还活着、心跳却不动：多半卡在某次回调里（KeyEvent 里的层/改键判定、
                     * 某个锁、某次 COM）。**不能重建** —— 两条泵会抢同一个环形队列，
                     * 丢事件、down/up 乱序，比不修更糟。只能把线索报出来。 */
                    CoreLog.Warn($"[钩子] 泵线程还在（IsAlive=True）但心跳已经停了 " +
                                 $"{Engine.HookPumpStalledText}：疑似卡在某次回调" +
                                 $"（当前 vk=0x{Engine.HookStuckVk:X2}，已卡 {Engine.HookCallbackStuckMs}ms，" +
                                 $"探针期间原生收到 {nativeDelta} 个、C# 交付 0 个）。" +
                                 $"重建泵没用，本次不重装钩子（{why}）");

                    /* ★ P0-3：受控强制重建（默认关）。开关没开时下面这段完全不执行，
                     * 行为与现网逐字一致（只报不修）。打开后才走"绑新消费代次 → 起新泵 → 复验"；
                     * 失败仍落到同一条提示出口 + 退避，不让用户面对"热键全没了还没人说话"。 */
                    bool forcePumpRebuild = Settings.Advanced.ForcePumpRebuild;
                    if (HookPumpPolicy.ShouldForceRebuild(verdict, forcePumpRebuild))
                    {
                        PumpFaultOutcome outcome = HookPumpRecovery.RecoverPump(
                            new EnginePumpControl(this), verdict, forcePumpRebuild);
                        if (outcome == PumpFaultOutcome.RebuiltAndRecovered)
                        {
                            _probeFailures = 0;
                            if (!verbose) SetProbeInterval(TimeSpan.FromSeconds(60));
                            CoreLog.Info("强制重建泵线程后自检通过：钩子已恢复（ring 已绑新消费代次）");
                        }
                        else
                        {
                            CoreLog.Warn("强制重建泵线程没能救回来：已按降级节奏提示并退避");
                        }
                        return;
                    }

                    /* ★ 1.9.18（R3）：同 PumpExited 那条 —— 以前这里直接 return，
                     * 用户面对的是"热键全没了"却没有任何提示。走同一条 Notify 出口。
                     *
                     * ★ 1.9.18（R-new-2）：文案与 PumpExited 那条**逐字同一句**（同一个
                     * `Loc.T` key）。之前这里多带一句"（消费线程疑似卡住，重启程序可恢复）"，
                     * 结果是：① `en-US.json` 里没有这个 key，英文界面整句回落中文；
                     * ② 句子自身重复（"重启程序恢复…重启程序可恢复"）。而这条线索
                     * （心跳停了多久、卡在哪个 vk、卡了多久）上面那条 `CoreLog.Warn` 里
                     * 本来就有，用户侧不需要。所以直接复用，不为它新增译文条目。 */
                    if (!_degradedNotified)
                    {
                        _degradedNotified = true;
                        Notify(Loc.T("键盘钩子失效了，热键暂时用不了：可以继续用，也可以稍后重启程序恢复"));
                    }
                    _probeFailures++;
                    BackOffProbeInterval();
                    return;
                }

                if (verdict == HookPumpPolicy.Verdict.PumpBusy)
                {
                    /* 原生收到了、心跳也在动，只是这一轮还没交付上来：消费滞后（泵在忙一次长动作）。 */
                    CoreLog.Info($"[钩子] 泵线程在跑（本轮心跳 +{pumpDelta}），原生收到 {nativeDelta} 个" +
                                 $"但还没交付给引擎：属消费滞后，本次不重装（{why}）");
                    return;
                }

                /* ★ 2026-12-14：从这里往下都是"钩子一颗都没收到"的控告 —— 先把自家窗口那批扣掉，
                 * 再判这控告成不成立。
                 *
                 * 探针的护栏（`SilenceIsConclusive` 是纯函数，自检逐格钉住）：
                 * 前台是自家窗口时，钩子 0 颗**证明不了任何事**。提权运行时钩子在
                 * medium IL 的 `--hookhost` 里，UIPI 明文规定投递给高完整性级别窗口的输入
                 * **不会**送到低 IL 进程的低级钩子 —— 而 `Engine.ProbeHook` 注入的 F24
                 * 正好也打在这个自家窗口上，连"注入被挡"都算不上证据。
                 *
                 * 所以这一格一律不下结论：不累加 `_probeFailures`、不重装、不弹提示。
                 * 只说明一次（探针 15~60 秒一轮，反复念同一句就是新的刷屏）。
                 * ⚠ 位置在泵的三格判定**之后**：那三格看的是泵心跳与原生事件数，
                 * 与"前台是谁"无关（泵死了照样能认出来），不能让这条护栏把它们挡住。 */
                if (!HookTrafficAttribution.SilenceIsConclusive(Engine.OwnWindowInputMode))
                {
                    if (!_probeOwnWindowLogged)
                    {
                        _probeOwnWindowLogged = true;
                        CoreLog.Info($"[钩子] 前台是自家窗口（{Engine.ForegroundProcess}）：" +
                                     $"探针期间 Raw 收到 {rawDelta} 个按键而钩子 {hookDelta} 个 —— " +
                                     "提权时 UIPI 不把投递给本进程窗口的输入送进低完整性级别的钩子，" +
                                     $"是正常状态，本轮判不了钩子好坏（不重装、不计失败次数）（{why}）");
                    }
                    Core.Input.KeyboardHook.TraceNote(
                        $"probe-skip: own-window {why} hookΔ={hookDelta} rawΔ={rawDelta} " +
                        $"ownΔ={ownDelta} attributable={attributable} failures={_probeFailures} " +
                        $"installed={Engine.HookInstalled}");
                    /* ★ 2026-12-14（QA 复核）：护栏这一格**不算失败**，但也没有理由继续按失败节奏探。
                     *
                     * 可达序列（QA 挖出来的）：某次真失败把 `_probeFailures` 置成 1、间隔被拉到 5 秒 →
                     * 用户随后一直待在自家窗口打字 → 每轮都走上面这条护栏、
                     * `_probeFailures` 冻结在 1（这一格不累加也不清零）→ 间隔再没人复位，
                     * 于是每 5 秒白注入一颗 F24，永不停。探针本身有代价（注入 + UIPI 窗口里
                     * 那颗 F24 还可能被别的程序看见），而这一格已经明确"判不了"，
                     * 按健康态的 60 秒一轮就够 —— 真被摘掉时用户切回别的程序打字，
                     * 下一轮 ownΔ=0 立刻按原判据抓得住，不会因为间隔变长而漏。
                     *
                     * 和下面"attributable == 0"那条分支写法一致：`verbose`（启动自检那轮
                     * 要按原节奏观察）不许改间隔，其余情况只在间隔不是 60 秒时才派一次调度。 */
                    if (!verbose && _probeTimer?.Interval != TimeSpan.FromSeconds(60))
                        SetProbeInterval(TimeSpan.FromSeconds(60));
                    return;
                }

                /* ★ 2026-12-14：这一格判的是**可归因**的 Raw 按键（已扣掉自家窗口那部分）。
                 * 用未扣除的 `rawDelta` 时，"前台是自家窗口、键全进了 Raw"会直接落到
                 * 下面那条"钩子确实被摘掉了" → 消耗额度重装（现场 11:13:42 那条就是）。 */
                if (attributable == 0)
                {
                    CoreLog.Info($"钩子自检没有回声，探针期间也没有可归因的 Raw Input 按键" +
                                 $"（Raw {rawDelta} 个、其中自家窗口前台 {ownDelta} 个）：" +
                                 $"这段时间没人按键，无法判定钩子状态，本轮不重装（{why}）");
                    if (!verbose && _probeTimer?.Interval != TimeSpan.FromSeconds(60))
                        SetProbeInterval(TimeSpan.FromSeconds(60));
                    return;
                }

                CoreLog.Warn($"钩子自检失败，且 Raw Input 收到 {attributable} 个按键而钩子 0 个" +
                             $"（已扣掉自家窗口前台的 {ownDelta} 个）：钩子确实被摘掉了（{why}）");
            }

            if (ok)
            {
                _probeFailures = 0;
                if (!verbose && _probeTimer?.Interval != TimeSpan.FromSeconds(60))
                    SetProbeInterval(TimeSpan.FromSeconds(60));
            }
            if (ok && verbose)
            {
                CoreLog.Info($"钩子自检通过（{why}）, 累计事件={Engine.KeyEventCount}");
            }
            if (ok)
            {
                /* 通过时不写日志（每 60 秒一条太吵），失败才记。 */
                _probeFailures = 0;
                return;
            }

            _probeFailures++;

            /* 第一次失败只记一笔、不动手：启动期注入慢一拍很常见，
             * 而重装本身是有风险的（旧线程卸新钩子的竞态）。 */
            if (_probeFailures < 2)
            {
                CoreLog.Info($"钩子自检第一轮没过（{why}）：可能是启动期注入还没落地，5 秒后复查");
                SetProbeInterval(TimeSpan.FromSeconds(5));
                return;
            }

            /* ★ 2026-11-30：这里**不再自动重启**。
             *
             * 原来的逻辑是"管理员权限下钩子收不到键 → 降权重启一次"。问题是探针本身会误判
             * （SetWindowsHookEx 返回 0、注入键被前台窗口过滤、用户正在拖设置页的滑杆……），
             * 一天里连着把程序重启了好几次 —— 用户正在调参数，窗口啪一下没了又出来。
             *
             * 而且重启并不"必要"：上面那条 Raw Input 兜底已经把热键接过去了
             * （日志里的"改由 Raw Input 触发热键"），重装钩子也会继续按 60 秒一轮重试。
             * 所以改成：**记录 + 提示一次**，把重启权还给用户（设置里已有「以普通权限重启」）。 */
            if (Core.ElevationHelper.IsElevated && !_selfRestartTried)
            {
                _selfRestartTried = true;
                CoreLog.Warn("管理员权限下钩子收不到按键：热键已由 Raw Input 兜底，不再自动重启（需要时请在设置里手动重启为普通权限）");
                Notify(Loc.T("键盘钩子被系统摘掉了：热键暂时走 Raw Input 兜底。若长期不恢复，可在设置里「以普通权限重启」。"));
            }

            CoreLog.Warn($"钩子自检失败（{why}，连续第 {_probeFailures} 次）：收不到自己注入的按键" +
                         $"（句柄非零={Engine.HookInstalled}，线程={Engine.HookThreadState}，" +
                         $"探活={(Engine.PingHook(200) ? "有响应" : "无响应")}，" +
                         $"最长回调={Engine.HookMaxCallbackMs:F0}ms，" +
                         $"回调卡住={Engine.HookCallbackStuckMs}ms(vk=0x{Engine.HookStuckVk:X2})），正在重装");
            Engine.RestartHook();

            /* 重装后立刻复验一次：成功就当场恢复（用户不用等下一个 60 秒），
             * 仍然失败就说明不是"偶发摘钩"，继续计数。 */
            bool recovered = false;
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                Thread.Sleep(200);
                if (Engine.ProbeHook(900) == true) { recovered = true; break; }
            }
            if (recovered)
            {
                CoreLog.Info("重装后自检通过，钩子已恢复");
                return;
            }
            CoreLog.Warn("重装后自检仍然失败（这次重装没救回来）");

            /* ★ 1.9.18：重装救不回来就退避 —— 现场每 10 秒一轮、连刷 9 轮，
             * 每轮都白造一次钩子空窗（原因往往是"泵死了"，重装根本治不了）。 */
            BackOffProbeInterval();

            /* 连续多次救不回来：这个进程里的钩子已经废了（实测同一时刻新进程的钩子完全正常）。
             * 与其让用户面对"热键时灵时不灵、触发键还漏键"，不如自己重启一次 ——
             * 新进程的钩子是好的，这是唯一被证据支持的恢复手段。 */
            /* ⚠ 以前这里会自动重启程序。用户明确反对："没事就重启，影响正常使用"。
             *
             * 现在改成**只提示、不重启**：钩子救不回来时，热键确实用不了，
             * 但重启与否应该由用户决定 —— 托盘给出提示，用户自己在空闲时重启，
             * 而不是打字打到一半窗口突然没了。
             */
            if (_probeFailures >= 4 && !_degradedNotified)
            {
                _degradedNotified = true;
                CoreLog.Warn("钩子多次重装仍失效：不再自动重启（改为提示用户手动处理）");
                Notify(Loc.T("键盘钩子失效了，热键暂时用不了：可以继续用，也可以稍后重启程序恢复"));
                return;
            }

            /* 连续三次都装不回来：这不是"偶发摘钩"，是环境不允许（安全软件拦截提权进程的钩子
             * 之类）。热键此时靠 Raw Input 还能触发，但**吞不掉**按键，必须让用户知道。 */
            if (_probeFailures >= 3 && !_degradedNotified)
            {
                _degradedNotified = true;
                Notify(Loc.T("键盘钩子一直装不上（可能被安全软件拦截）：热键仍能用，但按下的键也会传给当前程序。建议重启程序或把本程序加入白名单"));
            }
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "钩子自检"); }
    }

    private void CheckHookTraffic()
    {
        /* 正在把钩子在本进程与宿主之间交接：这期间"本进程钩子计数为 0"是正常的，
         * 不能据此判定钩子被摘掉，更不能顺手重装（那会和宿主形成双钩子）。 */
        if (_hookHandover) return;

        long raw = Interlocked.Read(ref _rawKeyCount);
        long own = Interlocked.Read(ref _rawOwnWindowCount);
        /* 只有**钩子真的在宿主进程里**时，本进程的 KeyEventCount 才恒为 0。
         * 提权模式（中继宿主 + 钩子在本进程）必须用本进程的计数，否则每轮都会
         * 判成"钩子一个键都没收到"，既误报又把 REHOOK 发给不装钩子的中继宿主。 */
        long hook = HostOwnsHook ? Engine.RemoteKeyCount : Engine.KeyEventCount;
        long rawDelta = raw - _lastRawCount;
        long ownDelta = own - _lastRawOwnCount;
        long hookDelta = hook - _lastHookCount;
        _lastRawCount = raw;
        _lastRawOwnCount = own;
        _lastHookCount = hook;

        /* ★ 2026-12-14：先把"打在自家窗口上的那些"扣掉，再谈钩子的事。
         *
         * 现场（11:13:32.670 / 11:13:49.437）：用户在 InputPlus 自己的窗口里打字，
         * 钩子在 medium IL 的 `--hookhost` 里而本进程是管理员 —— 按 UIPI 规则，
         * 投递给高完整性级别窗口的输入**不会**送到低 IL 进程的低级钩子，
         * 于是 `hookΔ = 0`、`rawΔ = 25~21`。这是结构决定的正常状态，
         * 旧代码却把这 6 颗以上的键累进 `_rawSinceHook`，3 秒静默一拍就判
         * "句柄在链上但不投递"→ 写 WARN、弹提示、消耗重装额度、补喂 ——
         * `rearms` 因此从 128 一路涨到 364，钩子链被反复空窗重装。
         *
         * 归因是纯函数（`HookTrafficAttribution`，自检 `TestHookHygiene` 逐格钉住），
         * 这里只负责喂数：`attributable` 只留"别处（非自家窗口前台）打的那几颗"。
         * 判据顺序（`HookSilenceVerdict`）、额度语义（`HookHealPolicy`）、
         * 吞键（`SWALLOW`）一律不动 —— 它们看到的仍是同一个 `_rawSinceHook`。 */
        long attributable = HookTrafficAttribution.Attributable(rawDelta, ownDelta);

        if (hookDelta > 0)
        {
            /* 钩子在工作，全部清零。 */
            /* 钩子确实在工作：清掉一切"怀疑"状态。
             * 也顺手让宿主恢复吞键 —— 老版本可能给它发过 SWALLOW 0。 */
            if (Engine.SwallowUnavailable) Engine.SwallowUnavailable = false;
            if (HostOwnsHook) SendHookHostCommand("SWALLOW 1");
            _rawSinceHook = 0;
            _hookSilentSince = 0;
            _hookHeals = 0;
            /* 钩子真的在收键了：额度用完"这件事重新有机会说一遍 —— 否则一次提示会被永久压制
             * （用户可能一整天开着，额度在 10 分钟窗口里会反复复位）。
             * `_silentWhileInstalledNotified` **不**在这里复位：那条提示按"每场会话一次"收敛，
             * 钩子时好时坏时反复弹只会变成骚扰。 */
            _healGiveUpNotified = false;
            /* 钩子又动了：这段时间攒的 Raw 按键已经进过引擎，绝不能补喂（会重复触发）。 */
            lock (_rawSilentGate) _rawSilentKeys.Clear();
            return;
        }


        /* 钩子一个都没收到：把 Raw Input 期间收到的键累加起来。
         *
         * 不能"本轮没有按键就清零" —— 摘钩之后人往往是断续打字的，
         * 每轮之间空一拍就永远凑不够阈值。 */
        if (attributable > 0)
        {
            _rawSinceHook += attributable;
        }
        else if (rawDelta > 0 && !_ownWindowTrafficLogged)
        {
            /* 这一拍的键**全在自家窗口**上：它们证明不了钩子的任何事，一颗都不进静默账。
             * 只说明一次 —— 这一格每 3 秒会再来一次，用户在自己窗口里打字时刷屏没意义。 */
            _ownWindowTrafficLogged = true;
            CoreLog.Info($"[钩子] 前台是自家窗口（{Engine.ForegroundProcess}）期间 Raw 收到 {rawDelta} 个按键、" +
                         $"钩子 0 个：提权时 UIPI 本来就不把投递给本进程窗口的输入送进低完整性级别的钩子，" +
                         $"这些键不计入钩子静默账（不计额度、不重装）");
        }
        if (_rawSinceHook == 0) return;

        long now = Environment.TickCount64;
        if (_hookSilentSince == 0) _hookSilentSince = now;
        if (_rawSinceHook < 6) return;
        if (now - _hookSilentSince < 3000) return;

        /* 明文留痕（同 ProbeHookOnce 那段）：这条是"钩子被拦了"提示的前置判定。 */
        Core.Input.KeyboardHook.TraceNote(
            $"traffic-mismatch: rawSinceHook={_rawSinceHook} heals={_hookHeals} " +
            $"rawΔ={rawDelta} ownΔ={ownDelta} attributable={attributable} hookΔ={hookDelta} " +
            $"native={(Engine.HookNativeMode ? "yes" : "no")} " +
            $"installed={Engine.HookInstalled}");

        /* ★ 2026-12-13：把「被摘」和「系统不投递」分开说，并且先判"录制中"再判额度。
         *
         * 这一段原来有两个毛病，都由现场日志钉住：
         *   ① **顺序**：`_hookHeals >= 2` 的早退排在"录制中 → 置 pending"**之前**。
         *      额度一用完，录制期间连挂起都不置，`AppHost.cs` 里"录制结束补做"
         *      （`if (_reinstallPending)`）就永远不触发 —— "边录边坏"的用户彻底失去自愈；
         *   ② **文案**：一律写成"判定钩子被系统摘掉"，而 16:06:58~16:08:18 的真相是
         *      **句柄一直在链上、系统停止投递**（卸载 1404 全库 0 条、键盘"回调耗时"WARN 零条）。
         *      用户拿着"被摘"去查卸载记录，一条都查不到；我们照着"被摘"去 `Rearm()`，
         *      修一万次也没用 —— 钩子链上本来就是好的。
         *
         * 判据与路由现在全是纯函数（`HookHealPolicy` / `HookSilenceVerdict`，
         * 自检 `TestHookHygiene` 逐格钉住），这里只负责"喂数 + 按结论说话"。
         * 远程桌面 / 注入工具的按键进不了钩子，但它们不算进 `_rawSinceHook`（不是物理设备），
         * 所以这一段只在"真实硬件按键被漏"时才会走到。 */

        /* 先把额度的时间窗结清：额度是「每 10 分钟两次」，**不是一辈子两次**。
         * 一整天用下来两轮判定用完就永久躺平，是这次要修掉的第一个毛病。 */
        if (HookHealPolicy.TryResetBudget(ref _hookHeals, ref _healWindowStartMs, now))
        {
            _healGiveUpNotified = false;      // 有新额度了，"放弃"这件事可以重新说一次
            _rawOnlyWarned = false;           // 30 秒限频那条一次性日志也重新可用
            CoreLog.Info($"[钩子] 重装额度已到期重置（窗口 {HookHealPolicy.BudgetWindowMs / 60_000} 分钟、" +
                         $"上限 {HookHealPolicy.MaxHeals} 次/窗）");
        }

        /* 这一格到底是**哪一种**静默（句柄没了 / 泵没了 / 泵卡住 / 在链上但不投递 / 没人按键）。
         * 不先分出这一格，日志和用户提示就只能是新一轮假绿。 */
        bool silenceInstalled;
        bool silenceActive;
        if (HostOwnsHook)
        {
            /* 钩子在宿主进程里，本进程看不到它的句柄 —— 按"仍在链上"处理。
             * 否则每轮都会误报 `HandleGone`，措辞直接把排查方向指错。 */
            silenceInstalled = true;
            silenceActive = true;
        }
        else if (Engine.HookNativeMode)
        {
            silenceInstalled = NativeHook.HookInstalled;   // 句柄在不在
            silenceActive = NativeHook.IsActive;           // 句柄 + 原生库 running
        }
        else
        {
            /* C# 钩子模式：没有泵，也没有原生计数，句柄非零就是"在链上"。 */
            silenceInstalled = Engine.HookInstalled;
            silenceActive = silenceInstalled;
        }

        var silence = HookSilenceVerdict.Judge(
            silenceInstalled, silenceActive, Engine.HookPumpAlive,
            Engine.HookPumpStalledMs, _rawSinceHook);

        /* 判定要用的那四个数 —— 用户贴日志时，这四个数就是能不能定位的分水岭：
         *   osStripped      系统真摘掉过几次（对应"卸载返回 1404"的记录条数）
         *   rearms          我们自己重装了几次（`NativeHook.Rearm`）
         *   installed       句柄此刻在不在
         *   pumpStalledMs   泵心跳停了多少（-1 = 泵还没跑过第一轮） */
        string facts = $"（osStripped={NativeHook.OsStripped()} rearms={NativeHook.Rearms()} " +
                       $"installed={silenceInstalled} pumpStalledMs={Engine.HookPumpStalledMs}）";

        /* 无论后面怎么处置，先把"这一格是什么"如实写下来。 */
        CoreLog.Warn(HookSilenceVerdict.Describe(silence, _rawSinceHook, Engine.HookPumpStalledMs) + facts);

        /* "句柄在链上、系统停止投递"是**新**的一格，用户从没见过这种说法 —— 首次出现时
         * 明确告诉他降级范围（热键与宏录制正常，吞键/长按抑制不可用），别让他以为软件坏了。 */
        if (silence == HookSilenceKind.SilentWhileInstalled) NotifySilentWhileInstalledOnce();

        bool recording = Engine.MacroRecorder is { IsRecording: true };
        HealDecision decision = HookHealPolicy.Decide(recording, _hookHeals);
        bool deferReinstall = decision == HealDecision.DeferUntilRecordingEnds;

        if (decision == HealDecision.GiveUpNotify)
        {
            /* 额度用完（本窗口已经重装 `MaxHeals` 次）：不再重装，但**必须说一次**。
             *
             * 以前的两种情况分别是：
             *   · 管理员：说一句 + 提示，但要等 `_selfRestartTried` 没被用过；
             *   · 普通权限：**静默 return** —— 用户只看到"热键有时候不灵"，
             *     既不知道原因，也不知道哪些功能已经不可用。
             * 现在两种身份都说，只是话不一样（管理员那侧多一条「以普通权限重启」的出口，
             * 因为那确实是一条真实可用的出路）。 */
            if (HookHealPolicy.GiveUpTipMentionsSelfRestart(Core.ElevationHelper.IsElevated, _selfRestartTried))
            {
                _selfRestartTried = true;
                CoreLog.Warn("管理员模式下键盘钩子连续漏掉物理按键（本窗口重装额度已用完）：" +
                             "已切 Raw Input 兜底，不自动重启");
                Notify(Loc.T("键盘钩子被拦了：热键暂时走 Raw Input 兜底，需要时可在设置里「以普通权限重启」。"));
            }
            else if (!_healGiveUpNotified)
            {
                _healGiveUpNotified = true;
                CoreLog.Warn($"钩子反复漏键，重装额度已用完（每 {HookHealPolicy.BudgetWindowMs / 60_000} 分钟" +
                             $"最多 {HookHealPolicy.MaxHeals} 次）：已停在 Raw Input 模式；" +
                             "热键与宏录制正常，吞键/长按抑制不可用");
            }

            /* 和旧行为一致：这里直接收手，不再走下面的"补喂"。
             * Raw Input 的**实时**通路（`FeedFromRaw`）本来就在喂引擎，所以热键仍然能用。 */
            _rawSinceHook = 0;
            _hookSilentSince = 0;
            return;
        }

        /* ★ 1.9.18（R1）：录制期间**不重装钩子** —— 这是 CHANGELOG 里"录制期间不探针、
         * 不重装"的兑现点。`ProbeHookOnce` 早就有这道守卫（`MacroRecorder.IsRecording`），
         * 而这条路径没有。而用户遇到的组合恰恰就是"钩子 0 事件 + Raw Input 收到 30 个键"：
         * 录制到一半被 `RestartHook()` 拉去重装 —— 钩子链空一次，`ResetTriggerState("钩子重装")`
         * 还把正在录的键序打断（录出来的宏多一步/少一步，事后查不出原因）。
         *
         * 只挂起、**不消耗 `_hookHeals`**：挂起这一段不算一次自愈机会，否则录制结束
         * 后就少了一次重装额度。补做点在 `SetMacroRecorder(null)`（AppHost.cs）。
         *
         * ⚠ 这一段的**位置**本身就是修复：它必须排在额度判定之前（现在由
         * `HookHealPolicy.Decide` 的顺序不变量保证 —— 录制中永远返回挂起，哪怕是第 3 次判定）。 */
        if (deferReinstall)
        {
            _reinstallPending = true;
            if (!_reinstallDeferredLogged)
            {
                _reinstallDeferredLogged = true;
                CoreLog.Warn($"录制中先不重装钩子（已挂起，录制结束后补做）：" +
                             $"钩子漏掉 {_rawSinceHook} 个**物理**按键而 Raw Input 收到了");
            }
        }
        else
        {
            _hookHeals++;
            CoreLog.Warn($"键盘钩子漏掉了 {_rawSinceHook} 个**物理**按键（Raw Input 收到了）—— " +
                         $"本窗口第 {_hookHeals}/{HookHealPolicy.MaxHeals} 次判定，重装一次");
        }
        _rawSinceHook = 0;
        _hookSilentSince = 0;

        /* ⚠ 这里**绝不能**把吞键关掉。
         *
         * 4.5.92 曾在这里发 SWALLOW 0 + SwallowUnavailable=true。而宿主模式的
         * 计数以前恒为 0，健康检查必然误判 → 一打字就"钩子死了" → 主动关掉吞键：
         * Tab 立刻恢复成原生 Tab、层永远进不去。用户感受到的就是
         * "怎么改都还是 Tab 一直跳"，而且日志里连原因都看不到。
         *
         * 现在：只让持有钩子的一侧重装（REHOOK），吞键始终保持开启。
         * 真的救不回来时，下面的探测/回退会把钩子搬到本进程，而不是"自废武功"。 */
        if (deferReinstall)
        {
            /* 录制中：上面已经挂起（`_reinstallPending = true`），这里一律不重装。
             * 连宿主那条 `REHOOK` 也不发 —— 宿主重装与本进程重装一样会空窗 + 断键序，
             * 而录制结束后那条补做路径会按当时的真实状态重新判定。 */
        }
        else if (HostOwnsHook)
        {
            /* 钩子在宿主进程里 —— 让宿主自己重装。 */
            SendHookHostCommand("REHOOK");
        }
        else if (RawReplayPolicy.ShouldRestartHook(_lastHookRestartMs, now))
        {
            /* 限频：两次重装至少隔 30 秒。重装会让钩子在 Alt+Tab 期间漏键，
             * 连着重装等于把"偶发没反应"变成"每分钟固定漏几次"。 */
            _lastHookRestartMs = now;
            Engine.RestartHook();
        }
        else if (!_rawOnlyWarned)
        {
            _rawOnlyWarned = true;
            CoreLog.Warn("[钩子] 30 秒内已经重装过一次，本次不再重装：先只用 Raw Input 兜底" +
                         "（按键仍然可用，只是暂时吞不掉）");
        }

        /* ★ 2026-12-03：钩子静默期间 Raw Input 看到的按键**补喂**给引擎。
         *
         * 现场：用户在 Qbar 里打 `;ipdv` + 空格，钩子已被摘掉而 Raw Input 全收到了；
         * 引擎却没看见任何一个键 —— 没命中、没展开、也没留日志。
         * 用户不可能知道"再等 10 秒兜底才生效"，所以这段必须补回去。
         *
         * **有界 + 幂等**全部交给 RawReplayPolicy（纯函数，自检逐格钉住）：
         *   · 每颗键按单调序号只补一次（补过就记账，绝不重放）；
         *   · 一次最多 32 颗、只补最近 3 秒的；
         *   · 一场最多补 2 次；超了只保留"实时 Raw 兜底"，不再翻历史。
         * 钩子正常工作时这份列表每轮都被清空，一次都不会走到这里。 */
        RawReplayPolicy.ReplayPlan plan;
        lock (_rawSilentGate)
        {
            plan = RawReplayPolicy.Plan(_rawSilentKeys, _rawReplayedThroughSeq, now, _rawReplays);
            /* 只要这批候选有了结论（补了、或有意丢弃），就把它清掉并把记账推到最后：
             * 不清的话每 3 秒都会重新算一遍同样的"丢弃 N 颗"，日志会被刷爆。 */
            if (plan.Keys.Count > 0 || plan.Dropped > 0) _rawSilentKeys.Clear();
        }
        if (plan.Keys.Count > 0)
        {
            _rawReplays++;
            _rawReplayedThroughSeq = Math.Max(_rawReplayedThroughSeq, plan.ThroughSeq);
            int fed = 0;
            try { fed = Engine.FeedMissedRawKeys(plan.Keys, $"钩子静默（本场第 {_rawReplays} 次）"); }
            catch (Exception ex) { CoreLog.Swallow(ex, "补喂静默期间的按键"); }
            CoreLog.Info($"[钩子] 补喂汇总：补了 {fed} 颗、丢弃 {plan.Dropped} 颗" +
                         $"（本场第 {_rawReplays}/{RawReplayPolicy.MaxReplaysPerSession} 次，窗口 {RawReplayPolicy.ReplayWindowMs}ms）");
        }
        else if (plan.Dropped > 0)
        {
            _rawReplayedThroughSeq = Math.Max(_rawReplayedThroughSeq, plan.ThroughSeq);
            CoreLog.Info($"[钩子] 补喂汇总：本次不补，丢弃 {plan.Dropped} 颗" +
                         $"（本场已补 {_rawReplays}/{RawReplayPolicy.MaxReplaysPerSession} 次）");
        }

        /* 连着两次都救不回来：干脆放弃宿主，由本进程接管（能吞一个是一个）。 */
        if (_hookHeals >= 2 && HostOwnsHook)
        {
            /* ⚠ 必须先杀掉宿主再自己装钩子。
             *
             * 否则同一时刻会有**两个**低层钩子、两套引擎在跑：
             * 同一个按键被两边各执行一次（打开两个 QQ、两个 WorkBuddy），
             * 吞键也各吞一半 —— 用户看到的就是"按一下触发一堆、然后键盘全废"。
             * 这是 4.5.9x 一个真实事故的直接原因。 */
            CoreLog.Warn("宿主重装两次仍漏键，改由本进程装钩子（先停掉宿主，避免两个钩子）");
            try { _hookHost?.Kill(); } catch { }
            _hookHost = null;
            _hookHostReady = false;
            Engine.HookDelegatedToHost = false;
            Engine.Start(installHook: true);
            Engine.SwallowUnavailable = false;
        }

        _lastHookCount = Engine.KeyEventCount;
        _lastRawCount = Interlocked.Read(ref _rawKeyCount);
        /* 和 `_lastRawCount` **成对刷新**：归因是一减一，两个基线落在不同时刻
         * 会让前台切换的那一拍扣出负数（见 `_lastRawOwnCount` 的说明）。 */
        _lastRawOwnCount = Interlocked.Read(ref _rawOwnWindowCount);
    }

}
