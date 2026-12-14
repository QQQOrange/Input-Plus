using System.Runtime.InteropServices;
using InputPlus.Core.App;
using InputPlus.Core.Interop;
using InputPlus.Core.Macro;
using static InputPlus.Core.Interop.NativeMethods;

namespace InputPlus.Core.Input;

/// <summary>
/// 统一的输入注入器。所有“替用户按键”的动作都走这里，保证：
/// 1) 注入事件带标记，钩子会忽略自己注入的按键，避免自我触发；
/// 2) 修饰键状态被正确还原（按下后一定抬起）；
/// 3) 支持 Unicode 文本直接输入，中文/emoji 也能发。
/// </summary>
public static class InputSender
{
    /// <summary>
    /// 注入事件标记的低 32 位 —— 魔数 "CLP!"，用来认出"这条是我们发的"。
    ///
    /// ★ 2026-12-01 借 AutoHotkey 的 <c>KEY_IGNORE_LEVEL(level)</c> 升成值域：
    /// 高 32 位放 <see cref="SendLevel"/>，低 32 位保持这个魔数不变。
    ///
    /// 为什么值域比布尔强（AHK 的原话，keyboard_mouse.cpp:1103）：
    /// "use KEY_IGNORE except when SendLevel is non-zero (since that would
    ///  indicate that the script probably wants to trigger a hotkey)"。
    /// 一条布尔只能表达"是我发的/不是"，表达不了"是我发的，但这一条该被热键看见"。
    /// 现在自检探针（<see cref="LevelSelfTest"/>）既能带标记被认出来，
    /// 又不会被当成用户按键 —— 这正是旧版非得用"完全裸奔的 TapUntagged"绕过去的原因。
    /// </summary>
    public const uint InjectionTagBits = 0x434C5021; // "CLP!"

    /// <summary>裸标记（level 0）—— 保留旧名字，等价于 <c>TagOf(0)</c>。</summary>
    public static readonly IntPtr InjectionTag = new(InjectionTagBits);

    /// <summary>
    /// 自检 / 探针专用 level。钩子认得它：既不吞，也不当成用户按键。
    /// </summary>
    public const int LevelSelfTest = 0xFF;

    /// <summary>
    /// 当前注入层（0 = 普通动作）。仿 AHK v2 的 <c>SendLevel</c>。
    ///
    /// 调用方在发"应该被热键看见"的注入时把临时抬到 1，发完复原。
    /// 钩子那侧按 <see cref="LevelOf"/> 取回来比较。
    /// </summary>
    public static int SendLevel { get; set; }

    /// <summary>
    /// 注入事件参与热键判定的最低 level（K4，2026-12-03）。
    ///
    /// 0 = 关闭（默认，行为与以前完全一致：注入事件一律不触发热键）。
    /// 设成 N（≥1）之后，`SendLevel ≥ N` 的注入事件会被当成"物理按键"参与热键判定
    /// ——这就是 AutoHotkey `#InputLevel` 的语义，用来让宏内部再触发一条热键。
    /// 这类事件**永不吞**（见 HotkeyEngine.OnKeyEvent），否则会把 SendInput 那条路掐断。
    /// </summary>
    public static int AcceptInjectedLevel { get; set; }

    /// <summary>把 level 编进标记：高 32 位 level，低 32 位魔数。</summary>
    public static IntPtr TagOf(int level)
        => new((((long)(level & 0xFF)) << 32) | InjectionTagBits);

    /// <summary>
    /// 认出本程序的标记并取回 level；不是本程序的标记返回 -1。
    ///
    /// 只认低 32 位：高 32 位是 level，旧版本注入的事件 level=0 也能照旧认出来。
    /// </summary>
    public static int LevelOf(IntPtr extra)
    {
        long v = extra.ToInt64();
        return (uint)(v & 0xFFFFFFFFL) == InjectionTagBits ? (int)((v >> 32) & 0xFF) : -1;
    }

    private static readonly int InputSize = System.Runtime.InteropServices.Marshal.SizeOf<INPUT>();

    /// <summary>
    /// 干跑：只跑逻辑，不真的把按键发到系统里。
    ///
    /// 自检 / 离屏渲染时必须打开。这些流程会走「输入文本」「播放宏」
    /// 之类的真实动作 —— 一旦真发出去，就等于往用户当时的前台窗口里
    /// 打字（曾经在 `--selftest` 里打过两千个 a，还顺手打了一句 hi）。
    ///
    /// 放在这里而不是在每个调用点判断：注入只有这一个出口，
    /// 关掉出口就不可能漏，将来新增的测试也不会重犯。
    /// </summary>
    public static bool DryRun { get; set; }

    /// <summary>
    /// 最近一次注入失败的错误码（0 = 没失败过）。
    ///
    /// SendInput 在**前台窗口属于更高完整性级别**时会被 UIPI 拒绝（错误 5），
    /// 这跟"键盘钩子坏了"完全不是一回事。以前注入失败被静默吞掉，
    /// 于是自检判成"钩子收不到按键" → 重装 → 兜底接管，一路把正常状态搞坏。
    /// </summary>
    public static int LastInjectError { get; private set; }

    /// <summary>
    /// 最近一次真正注入按键的时间。
    ///
    /// 引擎的自愈逻辑要参考它：注入的按键会占用输入队列、也会让
    /// `GetAsyncKeyState` 在极短时间内读不准，此时绝不能判"触发键松开了"
    /// 去复位层 —— 那正是"第一次有效、第二次变回原生功能"的根因。
    /// </summary>
    public static DateTime LastInjectAt { get; private set; } = DateTime.MinValue;

    /// <summary>
    /// 启动静默期：这段时间里不往系统里注入任何按键（钩子探针除外）。
    ///
    /// 为什么要它：有用户反馈"程序一启动就莫名打出一个字母 C / 像按着 Ctrl"。
    /// 我们查不到是哪条路径发的（日志里没有痕迹）。与其继续猜，不如在启动的
    /// 头两秒**物理上不许注入**，并且把"试图注入"记进日志 ——
    /// 真有问题时日志会直接指出是哪一次调用，没有问题则用户也看不到副作用。
    /// </summary>
    public static DateTime QuietUntil { get; set; } = DateTime.MinValue;

    /// <summary>注入审计：本次会话注入了几次（只用于日志与自检）。</summary>
    public static int InjectCount { get; private set; }

    /// <summary>注入序号：日志里带 #n，两个进程的日志交错时也能排出先后。</summary>
    public static long InjectSeq => Interlocked.Read(ref _injectSeq);

    private static long _injectSeq;

    /// <summary>本次会话最近一次注入的简述（诊断用）。</summary>
    public static string LastInjectSummary { get; private set; } = "";

    /// <summary>前 N 次注入写进日志，之后不再刷屏。</summary>
    private const int InjectLogLimit = 40;

    private static int _injectLogged;
    private static bool _quietBlockLogged;

    /// <summary>
    /// 当前这批事件是不是"从钩子宿主回放进来"的。
    ///
    /// 宿主内部也走 Send：必须让它直接发，否则会提升进程下沉 → 宿主
    /// 再下沉一次（宿主没有别的宿主可下沉），注入就丢了。
    /// </summary>
    [ThreadStatic] private static bool _fromHost;

    /// <summary>
    /// 最近一次注入被完整性级别挡住的原因（None = 没被挡）。
    ///
    /// 界面拿它决定要不要提示"目标窗口是管理员权限"。以前这种情况
    /// 只剩一个错误码 5，用户看到的是"按了没反应"。
    /// </summary>
    internal static InjectionBarrier LastInjectBarrier { get; private set; }

    /// <summary>
    /// `SendInput` 是否被环境拦掉了（受限环境 / 安全软件 / 会话隔离）。
    ///
    /// 为什么必须暴露：手势的"保住原生右键菜单"靠的是"吞掉点击 → 没成笔就补发一次点击"。
    /// 补发发不出去时，吞掉就等于把用户的点击吃掉 —— 用户看到的是"鼠标右键失效"。
    /// 一旦这个标记为真，<c>GestureService.OnButton</c> 会整下都不接管（fail-open）。
    ///
    /// v1.5.1 起它是**限时熔断**，不再是"一置真就永久"：
    /// 2026-11-23 09:45 真机重启后，开机那阵子的一次注入失败把这个标记永久置真，
    /// 之后整个会话里手势一条都不触发（诊断日志成串 "-> 补发不可用：按下原样放行"），
    /// 用户只能重启软件。**一次瞬时失败不该判无期** —— 现在到点自动重试，
    /// 补发一旦成功回到钩子就立刻解除（见 <see cref="ClearInjectionBlocked"/>）。
    /// </summary>
    public static bool InjectionBlocked => Environment.TickCount64 < Interlocked.Read(ref _blockedUntilMs);

    /// <summary>
    /// 此刻 <see cref="Send"/> 会不会**假装成功**（启动静默期）。
    ///
    /// 静默期里 Send 直接 <c>return true</c>，可一个事件都没发出去。
    /// 平滑滚动要是照旧把物理滚轮吞掉，用户看到的就是"滚轮完全不动"，
    /// 而注入侧一次错都不报 —— 所以它必须先问这一句再决定吞不吞。
    ///
    /// **不含 <see cref="DryRun"/>**：干跑只出现在诊断/自检里，那几条路径本来就不该
    /// 真的滚动，而自检要验证"接不接管"这件事本身（干跑下也走 SendForTest 假注入）。
    /// </summary>
    internal static bool SendingMuted => DateTime.Now < QuietUntil;

    /* 熔断时长：15s → 30s → 60s → … 封顶 5 分钟。
     * 为什么逐次加长：真是"这台机器注不了入"的环境，重试太勤会每 15 秒吃掉一次点击；
     * 而开机的瞬时故障只需要一次 15 秒的等待。
     *
     * 加长只在**同一段故障**里生效，两条出口把它拉回一档：
     *   ① 补发真的回到了钩子（见 ClearInjectionBlocked）—— 这台机器能注入，没理由继续罚；
     *   ② 距上次故障超过 FaultEpisodeMs —— 用户可能几小时没用手势，档位不该冻在那儿。 */
    private static long _blockedUntilMs;
    private static int _blockStrikes;
    private static long _lastStrikeAtMs;

    /* ★ v1.9.43：滚轮自己的冷却窗（见 BlockWheel）。
     * 与手势熔断完全分开记账 —— 滚轮没有"吞了要补发"的语义，失败只是少滚一格；
     * 拿它去喂 _blockStrikes 会让一次卡顿把整套鼠标手势停 15 秒~5 分钟。 */
    private static long _wheelBlockedUntilMs;

    /// <summary>固定窗，不逐档递增。见 <see cref="BlockWheel"/>。</summary>
    private const int WheelBlockMs = 30_000;

    /// <summary>
    /// 滚轮注入是不是正在冷却（v1.9.43）。为真时 <c>WheelGate</c> 放行、不平滑：
    /// 注入端注不进去，继续吞滚轮就是"滚了没反应"，比不平滑严重。
    /// </summary>
    internal static bool WheelInjectionBlocked => Environment.TickCount64 < Interlocked.Read(ref _wheelBlockedUntilMs);

    /// <summary>自检专用：把滚轮冷却窗"人为到点"。</summary>
    internal static void ExpireWheelBlockForTest() => Interlocked.Exchange(ref _wheelBlockedUntilMs, 0);

    /// <summary>
    /// 「锁屏期间注不进去」这条 Info 的限频时间戳 —— 与打击窗口分开记，
    /// 否则这条日志会顺手把下一次**真**故障挤进防抖窗口里（自检 <c>熔断：解锁后第一次失败照常熔断</c> 盯的就是它）。
    /// </summary>
    private static long _lastLockedNoteAtMs;

    private const int BlockBaseMs = 15_000;
    private const int BlockMaxMs = 300_000;

    /// <summary>
    /// 「一段故障」的时间窗（毫秒）：超过它，所有跟"连续失败"有关的状态都重新起算。
    ///
    /// ★ 2026-12-08：档位以前**只增不减**，因为唯一的清零路径是
    /// <see cref="ClearInjectionBlocked"/>，而那里的清零写在"正在熔断"的分支后面 ——
    /// 熔断期间手势不接管、补发不会发生，等补发真的成功时熔断早已自然到期，
    /// 于是那段清零从来没执行过。结果：进程活多久，惩罚就攒多久，
    /// 一台"偶尔卡一下"的机器用半天之后，每次失败都直接判 5 分钟不接管。
    /// 十分钟是"人手一段连续操作"的量级：这段时间里一次都没再失败，
    /// 就不该把它算进同一段故障。
    ///
    /// v1.7.104：手势那边的"补发连续 3 次"也用这个窗口（见 GestureService.ReplayMissRunExpired）——
    /// 同一个概念只该有一个定义，否则两边迟早对不上。
    /// </summary>
    internal const int FaultEpisodeMs = 10 * 60_000;

    /// <summary>
    /// 下一次故障该从第几档起算（0 = 归零，重新从 15 秒开始）。纯函数，自检直接喂时间戳。
    /// </summary>
    /// <param name="nowMs">现在（<c>Environment.TickCount64</c>）。</param>
    /// <param name="lastStrikeAtMs">上一次记打击的时刻（0 = 没记过）。</param>
    /// <param name="strikes">当前档位。</param>
    internal static int StrikesForNextFault(long nowMs, long lastStrikeAtMs, int strikes)
        => lastStrikeAtMs != 0 && nowMs - lastStrikeAtMs >= FaultEpisodeMs ? 0 : strikes;

    /// <summary>
    /// 同一次故障里最多记一次打击的窗口（毫秒）。
    ///
    /// ★ 2026-12-08：一个动作往往要发好几批 `SendInput`（例如「上一个应用」是
    /// `alt↓ shift↓ tab↓ tab↑ shift↑ alt↑` 分三批），而每批失败都会走到 <see cref="Block"/>。
    /// 以前是按**批次**加长熔断：08:34:55.785 那一毫秒就吃了 3 档（15s→30s→60s），
    /// 08:35:48 又吃 5 档，直接顶到 300s —— 一次开机瞬间的失败换来**五分钟**没有手势与平滑滚动。
    /// 现在 1.5 秒内只算一次"事件"：熔断照样逐次加长，但粒度从"批次"回到"故障"。
    /// </summary>
    private const int StrikeDedupeMs = 1_500;

    /// <summary>自检专用：当前打击档位（0 = 没记过）。</summary>
    internal static int BlockStrikesForTest => Volatile.Read(ref _blockStrikes);

    /// <summary>自检专用：熔断到期时刻（<see cref="Environment.TickCount64"/> 口径）。</summary>
    internal static long BlockedUntilForTest => Interlocked.Read(ref _blockedUntilMs);

    /// <summary>
    /// 由手势服务报告：补发出去的事件连续几次都没回到钩子 —— 这台机器上 SendInput
    /// 的结果不可信（安全软件 / 输入过滤驱动 / UIPI 会静默丢掉，但返回条数照旧）。
    ///
    /// 置真后一段时间里手势那边整下都不接管（fail-open）：宁可少一个手势，
    /// 也不能让右键/左键点不动；到点自动重试，不会永久失效。
    /// </summary>
    internal static void MarkInjectionBlocked(string reason) => Block(reason);

    /// <summary>
    /// 补发**真的**回到了钩子：立刻解除熔断并把档位清零（v1.5.1 / v1.7.103）。
    ///
    /// 这是自愈的那一半：开机时的瞬时故障只该让手势停十几秒；
    /// 只要有一次补发成功，就没有理由继续 fail-open，也没有理由让下一次失败从更高的档位起算。
    /// </summary>
    internal static void ClearInjectionBlocked(string reason)
    {
        /* 档位与时间戳一起清零 —— **不管当时是不是正熔断**。
         *
         * ★ 2026-12-08：以前这两行在 `if (_blockedUntilMs == 0) return;` 后面，
         * 语义成了"只有正在熔断时解除才清零"。可熔断期间手势根本不接管、补发不会发生，
         * 等补发真的成功时熔断早已自然到期 —— 那段清零等于永远不执行，
         * 档位只增不减（第 6 次之后每次都是 5 分钟），而每次成功都在证明"这台机器能注入"。
         *
         * `_lastStrikeAtMs` 也必须清：否则"解除后 1.5 秒内的第一次真失败"会被
         * 防抖窗口吃掉，熔断不生效、手势继续 fail-open（该关的不关）。 */
        Interlocked.Exchange(ref _lastStrikeAtMs, 0);
        Interlocked.Exchange(ref _blockStrikes, 0);
        if (Interlocked.Exchange(ref _blockedUntilMs, 0) == 0) return;
        CoreLog.Info("[注入] 补发已恢复到钩子，解除熔断（" + reason + "）");
    }

    /// <summary>自检专用：把熔断窗"人为到点"（模拟自然到期 —— 档位保留，这正是老缺陷的现场）。</summary>
    internal static void ExpireBlockForTest() => Interlocked.Exchange(ref _blockedUntilMs, 0);

    /* ★ 2026-12-08（开机自启现场）：锁屏 / 登录界面 / UAC 安全桌面期间，
     * 我们这张桌面不是输入桌面，`SendInput` **必然**返回错误 5 —— 那不是
     * "这台机器注不了入"，只是"现在没人能操作这台机器"。
     * 拿它去加长熔断的后果：开机自启（计划任务在登录时拉起，比解锁早一分钟）
     * 一次误触就把熔断顶到 300 秒，用户解锁后手势、平滑滚动整整五分钟不接管，
     * 退出重开又好了 —— 正是本次要修的那个现场。
     * 这段时间里只留一行（限频）说明，不动任何状态。 */
    /// <summary>
    /// 锁屏 / 登录界面 / UAC 安全桌面期间注不进去是正常的 —— 记一行（限频）就当处理完了。
    ///
    /// ★ v1.9.43：从 <see cref="Block"/> 里整段搬出来，两条失败路径（手势熔断、滚轮冷却）
    /// 共用。两条都必须先过这里：否则开机自启（计划任务在登录时拉起，比解锁早一分钟）
    /// 一次误触会让解锁后的滚轮白等一段冷却 —— 与手势那边已有的现场同源。
    ///
    /// 日志文本、10 秒限频窗口、<see cref="_lastLockedNoteAtMs"/> 的用法一字未改：
    /// 自检 <c>熔断：解锁后第一次失败照常熔断</c> 盯着的就是"这条 Info 不占打击窗口"。
    /// </summary>
    /// <returns>true = 就是锁屏期间（调用方什么都不该改，直接返回）。</returns>
    /// <remarks>v1.9.44：去掉了一直没用到的 <c>reason</c> 形参 —— 空参只会让后来人以为这里记了原因。</remarks>
    private static bool OnLockedDesktop()
    {
        if (InputDesktop.IsAvailable) return false;

        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastLockedNoteAtMs) > 10_000)
        {
            Interlocked.Exchange(ref _lastLockedNoteAtMs, now);
            CoreLog.Info("[注入] 锁屏 / 登录界面期间注不进去是正常的（不在输入桌面），本次不计入熔断");
        }
        return true;
    }

    private static void Block(string reason)
    {
        long now = Environment.TickCount64;

        if (OnLockedDesktop()) return;
        /* 同一次故障的多批事件只算一次（见 StrikeDedupeMs）。
         * 注意**不能**顺手把熔断窗续长：第一下已经按当前档位设好了窗口，
         * 后面这几批是同一件事的余波。 */
        long last = Interlocked.Read(ref _lastStrikeAtMs);
        if (last != 0 && now - last < StrikeDedupeMs) return;

        /* 档位衰减：十分钟没有新故障就重新从一档起算（见 FaultEpisodeMs）。 */
        if (StrikesForNextFault(now, last, Volatile.Read(ref _blockStrikes)) == 0)
            Interlocked.Exchange(ref _blockStrikes, 0);

        Interlocked.Exchange(ref _lastStrikeAtMs, now);
        int strike = Interlocked.Increment(ref _blockStrikes);
        long ms = Math.Min(BlockMaxMs, (long)BlockBaseMs << Math.Min(strike - 1, 6));
        Interlocked.Exchange(ref _blockedUntilMs, now + ms);
        CoreLog.Warn($"[注入] 补发不生效（{reason}）—— {ms / 1000}s 内手势不接管鼠标按键，之后自动重试（第 {strike} 次）");
    }

    /// <summary>
    /// 滚轮注入失败：只把**滚轮**停一小段，不动手势熔断那本账（v1.9.43）。
    ///
    /// ## 为什么不能沿用 <see cref="Block"/>
    ///
    /// 平滑滚动一帧一条 <c>SendInput</c>，62 条/秒。宿主卡一下就能让这几十条全返回 0；
    /// 拿它去喂 <see cref="_blockStrikes"/>，一次卡顿就是"整套鼠标手势失灵 15 秒"，
    /// 反复几次顶到 5 分钟 —— 而滚轮根本没有"吞了要补发"的语义，失败只是少滚一格。
    ///
    /// ## 但也不能不熔断
    ///
    /// 滚轮被吞掉、注入又失败 = 用户滚什么都没反应。所以降级成**只作用于滚轮**的固定窗：
    /// 这段时间里 <c>WheelGate</c> 放行（原样交给前台整格滚），手势完全不受影响。
    /// 固定 30 秒、不进档 —— 高频事件上递增会把一次卡顿放大成几分钟。
    /// </summary>
    private static void BlockWheel(string reason)
    {
        if (OnLockedDesktop()) return;

        long now = Environment.TickCount64;
        long until = Interlocked.Exchange(ref _wheelBlockedUntilMs, now + WheelBlockMs);
        /* 只在"从无到有"时记一行：62 条/秒的失败如果每条都记，日志会被这一个故障刷爆。 */
        if (until <= now)
        {
            CoreLog.Warn($"[注入] 滚轮注入失败（{reason}）—— {WheelBlockMs / 1000}s 内不做平滑、原样放行；手势不受影响");
        }
    }

    /// <summary>
    /// 一次注入"一条都没落地"之后的记账分叉。
    ///
    /// ★ v1.9.43：键/手势路径失败要熔断（它还依赖"吞掉点击再补发"），滚轮失败只冷却滚轮
    /// （见 <see cref="BlockWheel"/>）。两条共用同一段调用点，判据由调用方用 <paramref name="blockOnFail"/> 说明。
    /// </summary>
    private static void NoteZeroLanding(string reason, bool blockOnFail)
    {
        if (blockOnFail) Block(reason);
        else BlockWheel(reason);
    }

    /// <summary>自检缝：真的走同一个分叉，只是绕过 SendInput。</summary>
    internal static void NoteZeroLandingForTest(string reason, bool blockOnFail)
        => NoteZeroLanding(reason, blockOnFail);


    /// <summary>
    /// 老 API：返回"这批事件是不是**全部**插进了输入队列"。
    ///
    /// ★ 2026-12-04（BUG-07）：静默期里 <see cref="SendCount"/> 现在报 0（一个都没发），
    /// 所以这里会变成 false —— 但**静默期在语义上不算失败**（"拦下一次注入"是故意的
    /// 物理保险，调用方不该因此弹错误提示）。于是这里保留老语义：
    /// 「没发出去，但原因是静默期」仍然按成功返回。
    /// 需要"真的落地了几条"的调用方必须走 <see cref="SendCount"/> / <see cref="TapAll"/>。
    /// </summary>
    private static bool Send(params INPUT[] inputs)
        => SendCount(inputs) == inputs.Length || (SendingMuted && inputs.Length > 0);

    /// <summary>
    /// 与 <see cref="Send"/> 同一条路，但**失败不熔断**（v1.9.43，滚轮专用）。
    ///
    /// 滚轮注入没有"吞了要补发"的语义：失败只是少滚一格，不该让手势那边整下不接管。
    /// 失败时改走滚轮自己的冷却窗（<see cref="BlockWheel"/>），其余记账照旧。
    /// </summary>
    private static bool SendNoBlock(params INPUT[] inputs)
        => SendCount(inputs, blockOnFail: false) == inputs.Length || (SendingMuted && inputs.Length > 0);

    /* ★ v1.9.44：部分落地会让键卡住（见 SendCount 里的补抬）。下面是它的自检缝与"只发一次"的原语。 */

    /// <summary>
    /// 自检缝：替代 <c>SendInput</c>，返回"真的落地几条"。做成属性（不是字段）以免精简构建报 CS0649。
    ///
    /// 为什么需要它：真机上"down 落地、up 被 UIPI 挡在半路"没法在自检里制造出来，
    /// 只能在这里固定返回值、复现同一条代码路径（<see cref="SelfTest"/> 的 `注入：部分落地必须补抬`）。
    /// 运行期恒为 null（一次都不会被读）。
    /// </summary>
    internal static Func<INPUT[], int>? SendInputForTest { get; set; }

    /// <summary>
    /// 一次原始发送 —— <see cref="SendCount"/> 与补发路径（<see cref="ResendOrphanUps"/>）共用，
    /// **不经过任何记账**（v1.9.44）。返回真正插入输入队列的条数。
    /// </summary>
    private static uint SendRaw(INPUT[] inputs)
    {
        if (inputs.Length == 0) return 0;
        if (SendInputForTest is { } fake) return (uint)Math.Clamp(fake(inputs), 0, inputs.Length);
        return SendInput((uint)inputs.Length, inputs, InputSize);
    }

    /// <summary>
    /// 与 <see cref="Send"/> 走**完全同一条路径**，只是带回"真的插进输入队列的事件条数"。
    ///
    /// 为什么需要（2026-12-03）：别名展开要连按 N 次退格，而老代码发了不看
    /// （`Send` 返回的 bool 从来没人接）。于是"屏幕上真的少了几个字"没有任何事实可依 ——
    /// %TEMP% 里那行「删除=5」记的是**计划值**，不是实际值；0 条或部分插入
    /// 也照样写成"删了 5 个"。这正是"别名展开了、触发符号还留在屏幕上"这类现场
    /// 无法定案的原因：日志说删了，屏幕说没删，而两边都没错。
    ///
    /// ★ 2026-12-04（BUG-07）：返回值是"**真的插进输入队列的条数**"，不是"请求了几条"。
    /// 静默期一个事件都没发就必须报 0 —— 否则 <see cref="TapAll"/> 的调用方
    /// （补发空格 / 回删记账）会把"没发"当成"发全了"：
    ///   · <c>ReinjectSnippetSpace</c> 报告"补发成功"并计数，而实际一颗空格都没发 →
    ///     用户按的空格彻底消失，且日志显示一切正常；
    ///   · <c>RemoveSnippetLeftover</c> 的 <c>inserted == deleteCount</c> → 「少删不能静默」
    ///     那条补救永远不触发，触发词永久残留在屏幕上。
    /// 静默期是活的（<c>AppHost.cs</c> 启动后 2 秒），不是自检专用。
    /// </summary>
    private static int SendCount(INPUT[] inputs) => SendCount(inputs, blockOnFail: true);

    /// <summary>
    /// <see cref="SendCount(INPUT[])"/> 的真身。
    ///
    /// ★ v1.9.43：<paramref name="blockOnFail"/> 决定"一条都没落地"时记哪本账 ——
    /// true = 手势熔断（<see cref="Block"/>，键补发那条危险路径：吞了却注不出去 = 吃掉用户的点击）；
    /// false = 只冷却滚轮（<see cref="BlockWheel"/>，滚轮没有"吞了要补发"的语义）。
    /// 其余记账（<see cref="_landedEvents"/> / <see cref="ReportInjectFailure"/>）两条路完全一样。
    /// </summary>
    private static int SendCount(INPUT[] inputs, bool blockOnFail)
    {
        if (BeforeSendForTest is { } probe) probe();

        if (inputs.Length == 0) return 0;

        /* 干跑只出现在自检/渲染：那里"假装成功"是既定语义（见 TapAllForTest 的说明），
         * 不改它 —— 改了会让自检里一整片断言翻红，而它们验的不是"发没发出去"。
         *
         * 例外只有自检自己打开的 DryRunLandingForTest：`TryTextAsKeys` 的
         * "部分落地仍报成功"必须在干跑里也复现得出来（见那边的注释）。
         * 这个缝不碰 _landedEvents / InjectCount 这些真实计数。 */
        if (DryRun)
        {
            if (DryRunLandingForTest is { } landing)
                return Math.Clamp(landing(inputs.Length), 0, inputs.Length);
            return inputs.Length;
        }

        if (DateTime.Now < QuietUntil)
        {
            if (!_quietBlockLogged)
            {
                _quietBlockLogged = true;
                CoreLog.Warn("[注入] 启动静默期内拦下一次注入（可能是这次启动的杂键来源）");
            }
            /* ★ 一个事件都没发 → 必须报 0（不是 inputs.Length）。 */
            return 0;
        }
        /* 管理员模式先把这批事件下沉给普通权限的钩子宿主（见
         * Core/App/ElevationState.cs 的 RouteFor）。为什么：钩子挂在哪个
         * 完整性级别，就只看得见那个级别以下的输入 —— 注入端必须和钩子端
         * 对齐，否则自己发的键会把自己再触发一次。 */
        bool forwarded = TryForwardToRelay(inputs);

        /* SendInput 会返回"真正插入队列的条数"。返回 0 通常就是 UIPI 拒绝
         * （前台窗口比我们完整性高，错误码 5），以前这里不看返回值，宏播放
         * 看起来"执行了"却什么都没发生。把错误留给 MacroPlayer 转成用户能
         * 看懂的提示，比静默失败强。 */
        /* v1.9.44：SendInput 不重置 last error —— 失败时下面那句 GetLastWin32Error 取到的
         * 常常是**上一次**遗留的码，日志里的错误号会指错方向。发送前先清零。 */
        Marshal.SetLastPInvokeError(0);
        uint sent = forwarded
            ? (uint)inputs.Length
            : SendRaw(inputs);
        if (!forwarded && sent != inputs.Length)
        {
            LastInjectError = Marshal.GetLastWin32Error();
            ReportInjectFailure(inputs.Length, sent, LastInjectError);

            /* SendInput 一个都没发出去 = 这个进程根本注不了入（受限环境 / 安全软件 / 会话隔离）。
             * 这个事实必须让手势那边知道：它还依赖"吞掉点击再补发"来保住原生右键菜单，
             * 而补发一旦发不出去，吞掉就等于把用户的点击吃掉了。
             * 标记之后 OnButton 会整下都不接管（fail-open），宁可少一个手势，也不能让键失效。
             *
             * ★ v1.9.43：滚轮（blockOnFail: false）不记这本账 —— 它没有"吞了要补发"的语义，
             * 只把自己的冷却窗拨到 30 秒（见 BlockWheel）。 */
            if (sent == 0)
            {
                NoteZeroLanding($"SendInput 发不出去（错误 {LastInjectError}）", blockOnFail);
            }
            else
            {
                /* ★ v1.9.44：部分落地 —— 只补抬起，不补按下。
                 *
                 * `SendInput` 是从第 0 条起**连续插入**的，所以 sent∈1..len-1 精确等于
                 * "前 sent 条进去了、后面没进去"。批里 down 永远排在 up 前面
                 * （Tap / Click / TapAll / TextUnicode 都是这个形状），于是这一格最常见的
                 * 现场就是"按下进去了、抬起没进去" —— 目标程序会一直当那颗键按着。
                 *
                 * 为什么必须补：**鼠标键没有任何兜底**。InputSafety.ReleaseMouseButtons
                 * 只在启动/退出/暂停/会话切换/宿主死亡时调；修饰键有 leakWatch 的 3 秒窗口；
                 * 粘键巡检 HealIfStuck（InputSafety.cs:282-306）的门是「30 秒没有输入」——
                 * 而左键粘住时用户正在拖着鼠标，整机输入一直有、idle 永远归零，巡检永远不触发。
                 * 用户只能退出或暂停才恢复。
                 *
                 * 为什么只补抬起：缺的是按下 = 那颗键压根没按下去，没有卡住状态；
                 * 缺的是抬起 = 有卡住状态，必须补。补按下还可能把一颗用户没按的键按下去。
                 *
                 * 性能：`new[] { inputs[i] }` 的分配只发生在**这个失败分支里**；
                 * 正常路径（sent == inputs.Length）一个字节都不多分 —— SendCount 是整机最高频路径。 */
                int resent = ResendOrphanUps(inputs, sent);
                CoreLog.Warn($"[注入] 部分落地 {sent}/{inputs.Length}（错误 {LastInjectError}）—— 补发 {resent} 条抬起，避免键卡住");
            }
            /* 部分落地也要记：鼠标分支靠这个数判断"这一下到底落没落地"。
             * ★ v1.9.44：这里只加 `sent`，**补发的那几条不算**。这个数被 SendMouseTapCounted
             * 当成"我这一批落地了没有"用，把补发算进去 = 把"部分落地"粉饰成"成功"。 */
            Interlocked.Add(ref _landedEvents, sent);
            return (int)sent;
        }

        Interlocked.Add(ref _landedEvents, sent);
        LastInjectError = 0;
        LastInjectBarrier = InjectionBarrier.None;
        LastInjectAt = DateTime.Now;
        Interlocked.Increment(ref _injectSeq);
        InjectCount++;

        if (_injectLogged < InjectLogLimit)
        {
            _injectLogged++;
            try
            {
                var parts = new List<string>();
                foreach (var input in inputs)
                {
                    if (input.type == INPUT_KEYBOARD)
                    {
                        int vk = (int)input.U.ki.wVk;
                        bool up = (input.U.ki.dwFlags & KEYEVENTF_KEYUP) != 0;
                        bool uni = (input.U.ki.dwFlags & KEYEVENTF_UNICODE) != 0;
                        parts.Add(uni ? $"U+{vk:X4}" : KeyName.NameOf(vk) + (up ? "↑" : "↓"));
                    }
                    else
                    {
                        parts.Add("mouse");
                    }
                }
                LastInjectSummary = string.Join(" ", parts);
                CoreLog.Info($"[注入#{Interlocked.Read(ref _injectSeq)}] {LastInjectSummary}");
            }
            catch { }
        }

        return (int)sent;
    }

    /// <summary>
    /// 把"前 <paramref name="sent"/> 条已落地"之后的**抬起**事件逐条补发（只补抬，见调用点的说明）。
    ///
    /// ★ v1.9.44：只在这个失败分支里被调用；正常发送路径不会走到这里，也不会为此多分配任何东西。
    /// 逐条发：补发本身就是"前一批被截断"的补救，再凑成一批去赌一次全成没有意义。
    /// </summary>
    private static int ResendOrphanUps(INPUT[] inputs, uint sent)
    {
        int n = 0;
        for (int i = (int)sent; i < inputs.Length; i++)
        {
            if (!IsReleaseEvent(inputs[i])) continue;
            if (SendRaw(new[] { inputs[i] }) > 0) n++;
        }
        return n;
    }

    /// <summary>这条事件是不是一次"抬起"（键盘 KEYUP / 鼠标 *UP）。滚轮没有抬起（v1.9.44）。</summary>
    private static bool IsReleaseEvent(in INPUT x)
    {
        if (x.type == INPUT_KEYBOARD) return (x.U.ki.dwFlags & KEYEVENTF_KEYUP) != 0;
        if (x.type == INPUT_MOUSE)
        {
            uint f = x.U.mi.dwFlags;
            return (f & (MOUSEEVENTF_LEFTUP | MOUSEEVENTF_RIGHTUP | MOUSEEVENTF_MIDDLEUP | MOUSEEVENTF_XUP)) != 0;
        }
        return false;
    }

    /// <summary>
    /// 管理员模式下把一批事件下沉给普通权限的钩子宿主。
    ///
    /// 返回 false 表示"不归它发"：未提升、下沉通道没接上、或者目标窗口本身
    /// 就是提升的（低 → 高，UIPI 必拦，只有提升的我们直接发才行）。
    /// </summary>
    private static bool TryForwardToRelay(INPUT[] inputs)
    {
        if (_fromHost) return false;
        if (!ElevationState.Elevated) return false;

        bool receiverElevated = ElevationState.ForegroundIsElevated();
        var route = ElevationState.ResolveRoute(true, receiverElevated, InjectionBridge.IsLive,
                                               InjectionBridge.HostElevated);
        if (route != InjectionRoute.HookHost) return false;

        bool ok = InjectionBridge.TryForward(inputs);
        if (ok)
        {
            LastInjectBarrier = InjectionBarrier.None;
            /* 每个键都是一次 SendInput，一次完整手势可能几十次 ——
             * 全量记日志会把 logs 撑爆，也拖慢热路径。头几次写清楚，之后每 200 次报一声。 */
            if (RelayLogDue(InjectionBridge.ForwardedCount))
            {
                CoreLog.Info($"[注入] 已下沉给钩子宿主（累计 {InjectionBridge.ForwardedCount} 次）");
            }
        }
        else if (RelayLogDue(InjectionBridge.ForwardFailedCount))
        {
            CoreLog.Warn("[注入] 下沉失败（钩子宿主不可用），退回本进程发送");
        }
        return ok;
    }

    /// <summary>日志节流：前 5 次每次记，之后每 200 次记一次（热路径不能狂写盘）。</summary>
    private static bool RelayLogDue(int count) => count <= 5 || count % 200 == 0;

    /// <summary>
    /// 宿主侧回放入口：这些事件来自提升进程的主程序，由宿主代替它 SendInput。
    ///
    /// 宿主自己也是"普通权限进程"，所以它发的键在普通程序（浏览器、编辑器）
    /// 眼里就是正常输入 —— 这正是下沉的意义。
    /// </summary>
    internal static bool SendFromHost(INPUT[] inputs)
    {
        bool previous = _fromHost;
        _fromHost = true;
        try { return Send(inputs); }
        finally { _fromHost = previous; }
    }

    /// <summary>注入失败的统一记账：错误码 + 是否被完整性级别挡住（界面要用）。</summary>
    private static void ReportInjectFailure(int total, uint sent, int error)
    {
        var barrier = ElevationState.BarrierFor(ElevationState.Elevated, ElevationState.ForegroundIsElevated());
        LastInjectBarrier = barrier;
        CoreLog.Warn($"[注入] SendInput 失败：写入 {sent}/{total}，错误 {error}");
        if (barrier != InjectionBarrier.None)
        {
            CoreLog.Warn("[注入] 原因：" + ElevationState.BarrierText(barrier));
        }
        else if (error == 5)
        {
            /* ★ 2026-12-08：错误 5 有两种完全不同的来源，日志以前一律写成"UIPI 拦截"，
             * 开机自启那次排查就是被这句话带偏的 —— 真实原因是当时在锁屏 / 登录界面，
             * 我们不在输入桌面上。两者排查方向完全不同，必须分开写。 */
            CoreLog.Warn(InputDesktop.IsAvailable
                ? "[注入] 原因：目标窗口拒绝输入（UIPI 拦截，错误 5）"
                : "[注入] 原因：当前不在输入桌面（锁屏 / 登录界面 / UAC 安全桌面），错误 5");
        }
    }

    /// <summary>宏播放前清掉上一次的注入错误，避免旧错误误伤本次。</summary>
    public static void ResetInjectError() => LastInjectError = 0;

    /// <summary>
    /// 当前前台窗口是否属于更高完整性级别（管理员进程）。
    /// UIPI 下 SendInput 可能直接返回成功但按键被丢弃，先发一个 WM_NULL 探路：
    /// 被 UIPI 拦下时 SendMessageTimeout 返回 0 且 LastError=5。
    /// </summary>
    public static bool IsForegroundHigherIntegrity()
    {
        var hwnd = NativeMethods.GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return false;
        var ok = NativeMethods.SendMessageTimeoutW(hwnd, 0, IntPtr.Zero, IntPtr.Zero,
            NativeMethods.SMTO_ABORTIFHUNG | NativeMethods.SMTO_BLOCK, 80, out _);
        return ok == IntPtr.Zero && Marshal.GetLastWin32Error() == 5;
    }

    private static INPUT KeyInput(int vk, bool up, bool unicode = false, ushort scan = 0)
    {
        uint flags = 0;
        if (up) flags |= KEYEVENTF_KEYUP;
        if (unicode) flags |= KEYEVENTF_UNICODE;

        /* ⚠ 这里**不能**加 KEYEVENTF_SCANCODE。
         *
         * 一旦指定 KEYEVENTF_SCANCODE，系统就只按 wScan 投递、忽略 wVk，
         * 目标程序拿到的按键信息不完整 —— Chromium / Qt 系程序
         * （Chrome、Edge、微信）会判定"这不是一次正常快捷键"而不复制。
         *
         * 正确做法：**同时**填 wVk 和 wScan，但**不带** SCANCODE 标志。
         * 系统按虚拟键走正常投递路径，wScan 作为附带信息一并送达，
         * 需要看扫描码的程序同样能认出来。
         *
         * 扩展键必须带 KEYEVENTF_EXTENDEDKEY，否则方向键、Home/End、
         * Ins/Del、小键盘会被"按扫描码识别按键"的程序当成小键盘变体。 */
        /* ⚠ Unicode 模式下 vk 参数其实是**字符码**，不是虚拟键码，
         * 绝不能按虚拟键的规则判断"是不是扩展键"。
         *
         * 否则会踩一串隐蔽的坑（IsExtendedKey 的判定值域和 ASCII 完全重叠）：
         *   '.' = 0x2E → 被当成 Delete
         *   'o' = 0x6F → 被当成小键盘 /
         *   ',' = 0x2C → 被当成 PrintScreen
         *   '!' = 0x21 → 被当成 PgUp ……
         * 加了 EXTENDEDKEY 之后目标程序收到的就不是这个字符，
         * 表现是**凭空少字**：输入邮箱 `@qq.com` 会变成 `@qqcm`。
         * 这正是"邮箱输不全"的根因。 */
        if (!unicode && IsExtendedKey(vk)) flags |= KEYEVENTF_EXTENDEDKEY;

        /* 扫描码：不传就自己查一个。
         *
         * 为什么不能留 0：靠**扫描码**认键的程序拿到 wScan=0 的合成按键会直接
         * 认不出来。RustDesk 这类远程桌面客户端就是典型 —— 它把本地按键的
         * 扫描码原样转给被控端，扫描码为 0 的按键只有一部分能落地：
         * 实测 14 个字符的密码，落进去的正好是**不需要 Shift 的那 7 个**，
         * 大写字母与符号（要 Shift 的）全丢 —— 用户看到的就是
         * "明明 14 位，只输了 11 位，密码框报大小写/长度不对"。
         *
         * 同一个坑在 Ctrl+C 上已经踩过一次（见 CopyChord 的注释），
         * 那次只修了复制；凡是"要目标程序认出这是一个正常按键"的场合，
         * 扫描码都不能缺。所以放在这里统一补，而不是每个调用点各写一遍。
         *
         * Unicode 模式例外：那时 vk 是字符码，不是虚拟键码，查不了也不该查。 */
        if (!unicode && scan == 0) scan = ScanOf(vk);

        return new INPUT
        {
            type = INPUT_KEYBOARD,
            U = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = (ushort)(unicode ? 0 : vk),
                    wScan = unicode ? (ushort)vk : scan,
                    dwFlags = flags,
                    time = 0,
                    dwExtraInfo = TagOf(SendLevel),
                },
            },
        };
    }

    /// <summary>
    /// 该虚拟键是否属于"扩展键"（需要 KEYEVENTF_EXTENDEDKEY 的那批）。
    ///
    /// 判定规则：VK &gt;= 0x21 且**不在**主键盘区的那些导航 / 编辑键，
    /// 加上小键盘（NumLock 关闭时它们是方向/编辑语义）、右边的修饰键、
    /// Break / PrintScreen。
    /// </summary>
    private static bool IsExtendedKey(int vk) => vk switch
    {
        0x21 or 0x22 or 0x23 or 0x24 => true,   // PgUp/PgDn/End/Home
        0x25 or 0x26 or 0x27 or 0x28 => true,   // ←↑→↓
        0x2D or 0x2E => true,                   // Insert/Delete
        0xAD or 0xAE or 0xAF => true,           // 静音/音量-/音量+（多媒体键，扫描码带 E0）
        0xB0 or 0xB1 or 0xB2 or 0xB3 => true,   // 下一曲/上一曲/停止/播放暂停
        0x5B or 0x5C => true,                   // LWin/RWin
        0x6F => true,                           // Numpad /（数字Enter/小键盘运算符在部分布局也是）
        0x90 or 0x91 => true,                   // NumLock/ScrollLock
        0xA0 or 0xA1 or 0xA3 or 0xA5 => true,   // RShift/LControl(极少数布局)/RControl/RAlt
        0x13 => true,                           // Pause
        0x2C => true,                           // PrintScreen
        _ => false,
    };

    /// <summary>
    /// 自检用：替换 <see cref="TapAll"/> 的"真实注入"，返回**真的插进去的按键对数**。
    ///
    /// 为什么需要它：`DryRun` 下 <see cref="SendCount"/> 直接返回 `inputs.Length`（装全成功），
    /// 于是"少发 → 补发一次"那条安全路径在自检里永远走不到、也永远测不到。
    /// 有了这个缝，用例可以让第一次只成功 `times-2`、第二次成功剩余，
    /// 断言"补发**只做一次**、总请求数对得上"。
    /// </summary>
    internal static Func<int, int, int>? TapAllForTest { get; set; }

    /// <summary>按下或抬起一个虚拟键。</summary>
    /// <summary>
    /// 自检用：替换"真实注入"。默认 null = 正常发键。
    /// 有了它才能验证改键的按下/抬起是否成对 —— 否则自检会真的往系统里打字。
    /// </summary>
    internal static Action<int, bool>? SenderForTest { get; set; }

    /// <summary>
    /// 自检用：真正调用 SendInput **之前**执行一次。
    /// 低级钩子是在 SendInput 内部同步回调的，自检要复现"注入的事件当场回到钩子"
    /// 这个时序，才能验证"记账早于发送"（见鼠标改键的串键回归）。
    /// </summary>
    internal static Action? BeforeSendForTest { get; set; }

    /// <summary>
    /// 自检用：干跑时"假装落地了几条"。null = 干跑按全成功算（既有语义，不改）。
    ///
    /// 为什么需要它：`TryTextAsKeys` 的"谎报成功"只在**部分落地**时暴露
    /// （前面几批进去了、后面几批被 UIPI 挡住），而自检进程里 `DryRun = true`，
    /// <see cref="SendCount"/> 直接返回 `inputs.Length` —— 那条分支永远走不到。
    /// 这个缝只影响 DryRun 那一条 return，运行期恒为 null（一次都不会被读）。
    /// </summary>
    internal static Func<int, int>? DryRunLandingForTest { get; set; }

    /// <summary>
    /// 这批事件是不是**全部**真的插进了输入队列。纯函数，自检逐格钉住。
    ///
    /// `total == 0` 一律算失败：调用方（`TryTextAsKeys`）拿它决定要不要退回
    /// Unicode 注入，而"什么都没发"退回过去最坏是多打一遍，反过来少打一遍
    /// 就是用户看到的"字被吃掉"。
    /// </summary>
    internal static bool LandingComplete(int landed, int total) => total > 0 && landed >= total;

    /* ---- 修饰键账本 ----
     *
     * 记录"我们发过按下、还没发抬起"的修饰键。用途只有一个：出现任何意外
     * （异常、动作被取消、进程即将退出）时能把这些键**主动松开**。
     * 只记修饰键：它们粘住的后果最严重（整机每个键都变成快捷键），
     * 而普通字符键粘住最多多一个字母。
     */
    private static readonly Dictionary<int, long> HeldModifiers = new();
    private static readonly object HeldGate = new();

    /// <summary>当前还欠着抬起的修饰键数量（诊断 / 自检用）。</summary>
    public static int TrackedModifierCount
    {
        get { lock (HeldGate) return HeldModifiers.Count; }
    }

    /* ---- 最近注入时刻（防回声） ----
     *
     * 有些输入工具（手势、宏、剪贴板增强）会把我们注入的事件**原样复制**再发一遍，
     * 复制时 dwExtraInfo 标记会丢 —— 我们自己再看就是"用户真的按下了这个键"。
     * 改键遇到这种情况会自我循环（Ctrl→Alt→Ctrl→…）。
     *
     * 这里记下"每个键最近一次由我们注入的时刻"，改键遇到 30ms 内的同一个键
     * 一律当成回声，直接放行不处理。
     */
    private static readonly Dictionary<int, long> InjectedAt = new();
    private static readonly object InjectedGate = new();

    /* 「还没回来的注入」账本。
     *
     * 30ms 的时间窗对键盘够用（注入是同步回调的），对鼠标却不一定：
     * 鼠标驱动常驻软件会把 SendInput 的事件截下来、抹掉 dwExtraInfo 再重新发一遍，
     * 这个来回可能几十毫秒；期间界面线程要是正忙（播放宏、画 OSD），钩子排队更久，
     * 30ms 就漏了 —— 表现正是"按侧键跑了中键的宏"。
     *
     * 所以改成配对记账：每注入一个键记一笔，等它回到钩子时销账；
     * 带标记回来（正常情况）销一笔，不带标记回来（驱动抹了标记）也销一笔并放行。
     * 只有账上确实有"还没回来的注入"时才拦，不会误伤正常的连按。 */
    private const int EchoWindowMs = 1500;
    private const int EchoPendingMax = 4;
    private static readonly Dictionary<int, Queue<long>> InjectedPending = new();

    /* 「最近一次看到这个键的注入回声」的时刻。
     *
     * 配对记账只管"账上还有没有没回来的注入"。但现场实测（CLP_MOUSE_LOG=1）会看到
     * 这样的序列：带标记的中键回来（销账）→ 4ms 后系统里又冒出一颗**没有标记**的中键。
     * 来源是第三方鼠标工具（WGestures、厂商驱动、滚轮增强那类常驻进程）：它们把
     * SendInput 的事件复制一份、抹掉 dwExtraInfo 再发出来。
     *
     * 账已经被带标记的那一份销掉了，副本就没人认，于是被当成"用户真按了中键"，
     * 中键上的宏再跑一遍 —— 用户看到的就是"按一次侧键，既点了中键又跑了宏"。
     * 所以再记一个"刚见过回声"的时间戳，短窗内同键的无标记事件按副本处理。 */
    private static readonly Dictionary<int, long> EchoSeenAt = new();

    /// <summary>这个键是不是刚刚由我们注入过（用来识别回声）。</summary>
    public static bool WasInjectedRecently(int vk, int withinMs = 30)
    {
        lock (InjectedGate)
        {
            if (!InjectedAt.TryGetValue(vk, out long at)) return false;
            return Environment.TickCount64 - at <= withinMs;
        }
    }

    /// <summary>
    /// 这个键最近一次"带标记的注入回声"是不是刚过去 <paramref name="withinMs"/> 毫秒。
    ///
    /// 专用在"副本"上：第三方鼠标工具会把我们注入的事件复制一份、抹掉标记再发一遍。
    /// 带标记的那一份已经把配对账销掉了，副本只能靠这个时间戳认。
    /// </summary>
    /* “改键回声”通行证：把侧键换成中键之后，那颗中键是我们注入的，
     * 但用户确实按了鼠标 —— 手势服务默认跳过注入事件，这里给它开一张
     * 一次性的票，让这次中键仍然能当手势起点。 */
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, long> GesturePass = new();

    public static void AllowGesturePass(int vk, int withinMs = 1200)
    {
        if (vk == 0) return;
        GesturePass[vk] = Environment.TickCount64 + Math.Max(100, withinMs);
        if (GesturePass.Count > 32) GesturePass.Clear();
    }

    public static bool TakeGesturePass(int vk)
    {
        if (!GesturePass.TryRemove(vk, out long until)) return false;
        return Environment.TickCount64 <= until;
    }

    public static bool WasEchoSeenRecently(int vk, int withinMs)
    {
        lock (InjectedGate)
        {
            if (!EchoSeenAt.TryGetValue(vk, out long at)) return false;
            return Environment.TickCount64 - at <= withinMs;
        }
    }

    /// <summary>账上还有几笔"注入后没回来"的记录（诊断用）。</summary>
    /// <summary>
    /// 整个"待回声"账本的条数（所有键加总）。
    ///
    /// 给诊断用：自检探针（<see cref="LevelSelfTest"/>）**不应该**让这个数字增长 ——
    /// 它带的是探针专用 level，钩子认出来直接放行，连销账都不会走。
    /// 如果跑完一轮自检这个数涨了，说明 level 语义没生效。
    /// </summary>
    public static int PendingEchoTotal
    {
        get
        {
            lock (InjectedGate)
            {
                int total = 0;
                foreach (var q in InjectedPending.Values) total += q.Count;
                return total;
            }
        }
    }

    public static int PendingEchoCount(int vk)
    {
        lock (InjectedGate)
        {
            return InjectedPending.TryGetValue(vk, out var q) ? q.Count : 0;
        }
    }

    /// <summary>
    /// 我们注入的键回到了钩子（带标记）：把对应的"待回声"账销掉。
    ///
    /// 不销账的话，之后用户真的按一次这个键会被当成回声吞掉一次 ——
    /// 而正常情况（标记没丢）恰恰是最常见的路径。
    /// </summary>
    public static void MarkInjectedEcho(int vk)
    {
        lock (InjectedGate)
        {
            long now = Environment.TickCount64;
            if (EchoSeenAt.Count > 128) EchoSeenAt.Clear();
            EchoSeenAt[vk] = now;

            if (!InjectedPending.TryGetValue(vk, out var q) || q.Count == 0) return;
            q.Dequeue();
            if (q.Count == 0) InjectedPending.Remove(vk);
        }
    }

    /// <summary>
    /// 这个键带着"没有注入标记"回来，但账上还有未销的注入 —— 判定为回声。
    ///
    /// 认了就从账上销一笔，返回 true（调用方放行，不参与改键 / 替换层）。
    /// 账上没有就返回 false，让真正的按键照常走规则。
    /// </summary>
    public static bool ConsumeInjectedEcho(int vk, int withinMs = EchoWindowMs)
    {
        lock (InjectedGate)
        {
            if (!InjectedPending.TryGetValue(vk, out var q) || q.Count == 0) return false;

            long now = Environment.TickCount64;
            while (q.Count > 0 && now - q.Peek() > withinMs) q.Dequeue();
            if (q.Count == 0)
            {
                InjectedPending.Remove(vk);
                return false;
            }

            q.Dequeue();
            if (q.Count == 0) InjectedPending.Remove(vk);
            return true;
        }
    }

    private static bool IsModifierVk(int vk) => vk is
        0x10 or 0x11 or 0x12 or 0x5B or 0x5C or      // 通用码 + Win
        0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5; // 左右码

    public static void KeyDown(int vk)
    {
        SendKey(vk, up: false);
        if (!IsModifierVk(vk)) return;
        lock (HeldGate) HeldModifiers[vk] = Environment.TickCount64;
    }

    public static void KeyUp(int vk)
    {
        SendKey(vk, up: true);
        if (!IsModifierVk(vk)) return;
        lock (HeldGate) HeldModifiers.Remove(vk);
    }

    /// <summary>这个修饰键当前是不是"我们注入按下、还没抬起"的状态。</summary>
    public static bool IsHeldByUs(int vk)
    {
        lock (HeldGate) return HeldModifiers.ContainsKey(vk);
    }

    /// <summary>
    /// 纠偏判定：只有**我们自己按下却没抬起**的修饰键才允许自动松手。
    ///
    /// 以前只看"系统说它按着 + 引擎没收到真实按下"——用户自己按住的 Ctrl/Alt
    /// 一旦因为钩子重装、宿主机掉线而没进 _physDown，就会被当成漏抬起**强制松开**，
    /// 于是正在进行的 Ctrl+C（手势工具、复制粘贴）当场失效。
    /// </summary>
    public static bool ShouldAutoRelease(int vk, bool physicallyDown)
        => !physicallyDown && IsHeldByUs(vk);

    /// <summary>把这些修饰键全部松开（退出 / 暂停 / 钩子丢失时用）。</summary>
    public static int ReleaseTrackedModifiers()
    {
        int[] keys;
        lock (HeldGate)
        {
            if (HeldModifiers.Count == 0) return 0;
            keys = HeldModifiers.Keys.ToArray();
            HeldModifiers.Clear();
        }

        foreach (int vk in keys)
        {
            try { SendKey(vk, up: true); }
            catch (Exception ex) { CoreLog.Swallow(ex, "松开修饰键"); }
        }
        return keys.Length;
    }

    /// <summary>
    /// 修饰键按住超过 <paramref name="maxAgeMs"/> 且最近没有任何注入 →
    /// 判定为"漏了抬起"，直接松开并记日志。
    ///
    /// 用途：兜住"某个动作抛异常 / 线程被结束 / 队列被丢弃"导致的目标键悬空。
    /// 正在播放宏时不调用（宏可以合法地按住修饰键很久）。
    /// </summary>
    public static int ReleaseStaleModifiers(int maxAgeMs = 10_000)
    {
        List<int>? stale = null;
        long now = Environment.TickCount64;

        lock (HeldGate)
        {
            if (HeldModifiers.Count == 0) return 0;

            foreach (var pair in HeldModifiers.ToArray())
            {
                if (now - pair.Value < maxAgeMs) continue;
                (stale ??= new List<int>()).Add(pair.Key);
                HeldModifiers.Remove(pair.Key);
            }
        }

        if (stale == null) return 0;

        foreach (int vk in stale)
        {
            try { SendKey(vk, up: true); }
            catch (Exception ex) { CoreLog.Swallow(ex, "松开超时修饰键"); }
        }

        CoreLog.Warn($"[注入] 修饰键按下超过 {maxAgeMs / 1000}s，已补发抬起：{string.Join(",", stale.Select(KeyName.NameOf))}");
        return stale.Count;
    }

    private static void SendKey(int vk, bool up)
    {
        if (SenderForTest is { } spy) { spy(vk, up); return; }

        /* 与鼠标走同一本账：注入时记一笔（InjectedAt + 待回声队列），
         * 回来的那一颗再由钩子销账。键盘回声一般是同步的，但这本账
         * 也给"别的工具复制键盘事件"留了兜底。 */
        NoteInjected(vk);
        Send(KeyInput(vk, up));
    }

    /// <summary>
    /// 自检探针注入账：最近一次探针敲的是哪个 vk、什么时候敲的。
    ///
    /// 为什么需要它：探针靠 <see cref="LevelSelfTest"/> 标记让**钩子**那条路认得出来
    /// （<c>HotkeyEngine.OnKeyEvent</c> 认出 level 直接放行），但 **Raw Input 那条路拿不到
    /// dwExtraInfo**，任何标记都认不出来 —— 于是探针的 F24 会以"用户按键"的身份
    /// 流进宏录制、按键捕获、选区监听。2026-12-14 用户报的
    /// "录制宏时没按 F24、录出来却有一个 F24"就是这么来的（钩子当时被摘，
    /// 录制完全靠 Raw Input 补录，探针一个不落全进了宏）。
    ///
    /// 记账只用两个字段、全程无锁：探针最快也是几秒一轮，不存在争用。
    /// </summary>
    private static int _selfTestTapVk = -1;
    private static long _selfTestTapAtMs;

    /// <summary>
    /// 探针回声窗口（毫秒）。
    ///
    /// 要盖住 down→up 之间那 12ms 的 <see cref="Thread.Sleep(int)"/>，加上两路
    /// （内核队列 / Raw Input 消息泵）各自的排队延迟；又不能开大 ——
    /// 开大了用户**真的**按 F24 会被当成探针吞掉不录。
    /// </summary>
    public const int SelfTestEchoWindowMs = 200;

    /// <summary>把一次探针注入记进"探针账"（<see cref="TapUntagged"/> 内部用）。</summary>
    internal static void NoteSelfTestTap(int vk) => NoteSelfTestTap(vk, Environment.TickCount64);

    /// <summary>同上，但时刻由调用方给 —— 自检要靠它把窗口挪到过去/未来。</summary>
    internal static void NoteSelfTestTap(int vk, long tickMs)
    {
        /* 先写 vk、再写时刻：读的一侧只要看到"时刻是刚写的"，vk 一定也已经是新的。 */
        Volatile.Write(ref _selfTestTapVk, vk);
        Interlocked.Exchange(ref _selfTestTapAtMs, tickMs);
    }

    /// <summary>清掉探针账（自检收尾用：一条假账会挡住后面的用例）。</summary>
    internal static void ClearSelfTestTap()
    {
        Volatile.Write(ref _selfTestTapVk, -1);
        Interlocked.Exchange(ref _selfTestTapAtMs, 0);
    }

    /// <summary>
    /// 这个 vk 是不是**我们自己刚敲的探针回声**。
    ///
    /// 给认不出注入标记的通路兜底用（Raw Input 分发点、宏录制器）：命中就当"不是用户按的"。
    /// </summary>
    public static bool IsSelfTestEcho(int vk, int windowMs = SelfTestEchoWindowMs)
        => IsSelfTestEcho(vk, windowMs, Environment.TickCount64);

    /// <summary>同上，时刻由调用方给（自检把窗口挪来挪去，不必真注入）。</summary>
    internal static bool IsSelfTestEcho(int vk, int windowMs, long nowMs)
    {
        if (Volatile.Read(ref _selfTestTapVk) != vk) return false;
        long at = Interlocked.Read(ref _selfTestTapAtMs);
        if (at == 0) return false;                       // 一笔账都没记过
        long delta = nowMs - at;                         // nowMs 可能早于 at（自检挪窗口）
        return delta >= -windowMs && delta <= windowMs;
    }

    /// <summary>
    /// 敲一个**绕过 <see cref="Send"/> 的重发护栏**的键，给钩子自检用。
    ///
    /// 2026-12-01 改：标记从"裸的 0"升级成 <see cref="LevelSelfTest"/>。
    /// 以前只能靠"不带任何标记"让钩子别把它当用户输入，代价是钩子完全认不出这是探针；
    /// 现在带一个专属 level，钩子既能认出"这是我们自己发的"（因此不吞、不进层、不动账本），
    /// 又能确认事件真的走到了钩子链上 —— 两个需求终于不打架了。
    ///
    /// 它仍然**不走 <see cref="Send"/>**：那个出口在启动静默期会 `return true` 但一个事件都不发，
    /// 拿它做自检会得到恒假的阴性（2026-12-01 那次 `--diag` 报 0/6 就是这么来的）。
    ///
    /// 自检键固定用 F24（0x87）：常规程序不认这个键，按下去不会有副作用。
    /// </summary>
    public static bool TapUntagged(int vk)
    {
        if (DryRun) return false;

        var down = KeyInput(vk, up: false);
        down.U.ki.dwExtraInfo = TagOf(LevelSelfTest);   // 探针专用 level：认得出来，但不当用户输入
        /* ★ 1.9.18：发之前先记账。Raw Input 那条路认不出标记，只能靠这本来分辨
         * "这颗 F24 是我们自己敲的"（见 IsSelfTestEcho）。记账必须在 SendInput 之前 ——
         * 事件回到本进程可能比这一行还快。 */
        NoteSelfTestTap(vk);
        if (SendInput(1, new[] { down }, InputSize) == 0)
        {
            LastInjectError = Marshal.GetLastWin32Error();
            return false;
        }

        System.Threading.Thread.Sleep(12);

        var upInput = KeyInput(vk, up: true);
        upInput.U.ki.dwExtraInfo = TagOf(LevelSelfTest);
        /* 抬起这一颗再刷一次账：窗口从"抬起发出"重新计满，up 的回声一定落在里面。 */
        NoteSelfTestTap(vk);
        if (SendInput(1, new[] { upInput }, InputSize) == 0)
        {
            LastInjectError = Marshal.GetLastWin32Error();
            return false;
        }

        LastInjectAt = DateTime.Now;
        return true;
    }

    /// <summary>完整敲击一个虚拟键（按下+抬起）。鼠标键 0x01~0x06 走鼠标注入。</summary>
    public static void Tap(int vk)
    {
        if (IsMouseVk(vk))
        {
            Press(vk, down: true);
            Press(vk, down: false);
            return;
        }
        Send(KeyInput(vk, false), KeyInput(vk, true));
    }

    /// <summary>
    /// <see cref="Tap(int)"/> 的鼠标分支，但带回"**这一下真的落地了吗**"。
    ///
    /// ★ 2026-12-04（BUG-07）：`TapAll` 的鼠标分支原来 `return times` —— 一次都不看
    /// `Send` 的结果。静默期里一个事件都没发却报"全部落地"，与键盘分支
    /// （`SendCount(arr) / 2` = 真的落地了几对）的契约不一致。这里按真的落地计数。
    ///
    /// 判据与 <see cref="Send"/> 保持一致：干跑算成功（自检/渲染的既定语义），
    /// 静默期算**没发**（一个事件都没发出去）。
    /// </summary>
    private static bool SendMouseTapCounted(int vk)
    {
        if (SenderForTest is { } spy)
        {
            /* 自检钩子：与 MouseDown/MouseUp 同等待遇，拦在这里不发真事件。 */
            spy(vk, false);
            spy(vk, true);
            return true;
        }

        /* 干跑：与 SendCount 同一套语义 —— 自检/渲染里"假装成功"是既定约定。 */
        if (DryRun)
        {
            Press(vk, down: true);
            Press(vk, down: false);
            return true;
        }

        long before = LandedEventCount;
        Press(vk, down: true);
        Press(vk, down: false);
        return LandedEventCount > before;
    }

    /// <summary>累计真的插进输入队列的事件条数（只增不减；给"落地了没有"记账用）。</summary>
    private static long _landedEvents;

    /// <summary>见 <see cref="_landedEvents"/>。</summary>
    private static long LandedEventCount => Interlocked.Read(ref _landedEvents);

    /// <summary>自检用：验证"补发的那几条不计入 <see cref="_landedEvents"/>"（v1.9.44）。</summary>
    internal static long LandedEventCountForTest => Interlocked.Read(ref _landedEvents);

    /// <summary>
    /// 补发一次鼠标点击，按下与抬起之间留 <paramref name="holdMs"/> 毫秒。
    ///
    /// 为什么不能像键盘那样「按下 + 抬起」一拍发完：真实的 mouse click 从按下到抬起
    /// 通常有 40~150ms，而在同一批 SendInput 里发完的点击，Explorer 桌面、Chromium
    /// 这类目标会当成一次合成事件、跳过它的默认动作 —— 右键不弹菜单、中键不开新标签页，
    /// 都是这么来的（用户看到的就是「鼠标键失效」）。
    /// 补发走的是线程池线程，睡这几十毫秒不影响钩子回调。
    /// </summary>
    public static void TapMouseWithHold(int vk, int holdMs = 40)
    {
        if (!IsMouseVk(vk)) { Tap(vk); return; }
        if (SenderForTest is { } spy) { spy(vk, false); spy(vk, true); return; }

        /* ★ v1.7.114：按下与抬起必须落在**同一个点**上。
         *
         * SendInput 的按键消息是发给"消息到达那一刻光标下的窗口"的，而这两条之间
         * 隔了 holdMs（默认 40ms）。以前两条各自 `GetCursorPos` 取一次坐标，
         * 中间光标只要挪过一条窗口边（贴边点、动画中的窗口、刚被切成前台的窗口），
         * 抬起就落到**另一个**窗口上 —— 前一个窗口只收到按下、永远等不到抬起，
         * 于是它一直以为键还按着：右键菜单不弹、拖着的东西粘在光标上、
         * 点什么都像"失灵"，直到下一次在这个窗口里按下再抬起。
         * 用户 2026-12-08 报的"划完手势之后鼠标失灵一阵子"就是这一类。
         *
         * 坐标只取一次，两条事件共用（WGestures 2 的补发也是这么发的）。 */
        var (dx, dy, position) = CursorAsAbsolute();
        SendMouseAt(vk, down: true, dx, dy, position);
        try
        {
            int wait = Math.Clamp(holdMs, 0, 200);
            if (wait > 0) Thread.Sleep(wait);
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "补发鼠标点击：按住时间"); }
        SendMouseAt(vk, down: false, dx, dy, position);
    }

    /// <summary>
    /// 自检用：拦在"真的要发鼠标位置事件"之前。三个参数是（屏幕 X，屏幕 Y，鼠标键 vk）。
    ///
    /// 与 <see cref="SenderForTest"/> 同一个待遇。为什么必须留这个口子：
    /// "点到了屏幕上的哪里"在自检里完全观察不到，只能在这里把坐标截下来断言；
    /// 否则坐标换算写错了（比如副屏原点没加），自检也只能验出"没抛异常"。
    /// </summary>
    internal static Action<int, int, int>? MouseAtForTest { get; set; }

    /// <summary>
    /// 把光标移到指定的**屏幕坐标**（虚拟桌面坐标，副屏在主屏左边时为负）。
    ///
    /// 与 <see cref="TapMouseWithHold"/> 那类"补发"不同，这是给宏工作流用的**落点**移动：
    /// 坐标由用户记下来，播放时按虚拟桌面归一化后发一条绝对移动。
    /// 返回 false 表示桌面几何取不到（不会把光标留在原处乱发一个相对位移）。
    /// </summary>
    public static bool MoveToScreen(int screenX, int screenY)
    {
        if (MouseAtForTest is { } spy) { spy(screenX, screenY, 0); return true; }

        var g = MacroPoint.Current();
        var (dx, dy) = MacroPoint.ToAbsolute(screenX, screenY, g);
        if (dx < 0) return false;

        return SendCount(new[] { AbsoluteMove(dx, dy) }) > 0;
    }

    /// <summary>
    /// 在指定的**屏幕坐标**上点一下（先移过去，再按下、抬起）。
    ///
    /// 三条事件**共用同一份绝对坐标**，理由与 <see cref="TapMouseWithHold"/> 完全一样：
    /// 按键消息是发给"消息到达那一刻光标下的窗口"的，中间隔了 <paramref name="holdMs"/>，
    /// 若两条各自取当前光标，贴边点/动画中的窗口会让抬起落到另一个窗口上，
    /// 前一个窗口便永远等不到抬起（右键菜单不弹、东西粘在光标上）。
    ///
    /// <paramref name="vk"/> 是鼠标键：1 左 / 2 右 / 4 中（见 <c>MacroPoint.MouseVkOf</c>）。
    /// </summary>
    public static bool ClickAtScreen(int screenX, int screenY, int vk, int holdMs = 40)
    {
        if (MouseAtForTest is { } spy) { spy(screenX, screenY, vk); return true; }

        var g = MacroPoint.Current();
        var (dx, dy) = MacroPoint.ToAbsolute(screenX, screenY, g);
        if (dx < 0) return false;

        uint position = MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK;

        /* 先单独发一条移动：目标程序在 DOWN 之前就能收到"光标进到我这里"，
         * 悬停效果（菜单展开、提示气泡）与真人操作的时序一致。
         * 抑制发不出去也无所谓 —— 下面的 DOWN/UP 自带坐标，落点靠它们保证。 */
        SendCount(new[] { AbsoluteMove(dx, dy) });

        /* 记账要早于 Send：低级钩子会在 SendInput 内部同步回调（见 MouseDown 那段），
         * 这本账让"我们注入的点击"能被钩子认出来、不被当成用户的手势起点。 */
        NoteInjected(vk);
        uint flag = vk switch
        {
            0x02 => MOUSEEVENTF_RIGHTDOWN,
            0x04 => MOUSEEVENTF_MIDDLEDOWN,
            _ => MOUSEEVENTF_LEFTDOWN,
        };
        SendCount(new[]
        {
            MouseInput(dx, dy, flag | position, vk),
        });

        try
        {
            int wait = Math.Clamp(holdMs, 0, 200);
            if (wait > 0) Thread.Sleep(wait);
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "宏落点点击：按住时间"); }

        uint up = vk switch
        {
            0x02 => MOUSEEVENTF_RIGHTUP,
            0x04 => MOUSEEVENTF_MIDDLEUP,
            _ => MOUSEEVENTF_LEFTUP,
        };
        return SendCount(new[] { MouseInput(dx, dy, up | position, vk) }) > 0;
    }

    /// <summary>一条"把我送到这个绝对坐标"的移动事件（不带任何键）。</summary>
    private static INPUT AbsoluteMove(int dx, int dy) => MouseInput(dx, dy,
        MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, 0);

    /// <summary>构造一条带绝对坐标的鼠标事件。侧键的 mouseData 一起带上（见 SendMouseAt）。</summary>
    private static INPUT MouseInput(int dx, int dy, uint flags, int vk) => new()
    {
        type = INPUT_MOUSE,
        U = new InputUnion
        {
            mi = new MOUSEINPUT
            {
                dx = dx,
                dy = dy,
                mouseData = vk switch { 0x05 => 1u, 0x06 => 2u, _ => 0u },
                dwFlags = flags,
                dwExtraInfo = TagOf(SendLevel),
            },
        },
    };

    /// <summary>
    /// 光标当前位置 → <c>SendInput</c> 要的绝对坐标（整个虚拟桌面）。
    ///
    /// 单独抽出来是为了让"补发一次点击"的按下与抬起**共用同一份坐标**
    /// （见 <see cref="TapMouseWithHold"/>）：按键消息是发给"那一刻光标下的窗口"的，
    /// 两条事件之间取两次坐标就可能落到两个窗口上，前一个窗口便永远等不到抬起。
    ///
    /// 换算按虚拟桌面做：多显示器时只用主屏尺寸会把右屏的点击落回左屏。
    /// 取不到位置时返回 (0,0,0) —— 不带坐标的裸事件，行为与老版本一致。
    ///
    /// ★ 1.9.21：换算本体搬到了 <see cref="MacroPoint.ToAbsolute"/>（宏落点也要用同一套），
    /// 这里只负责"取当前光标 + 读桌面几何"。一个公式只有一个实现，
    /// 免得"补发点击"和"宏点位置"在副屏上算出两种结果。
    /// </summary>
    private static (int dx, int dy, uint position) CursorAsAbsolute()
    {
        try
        {
            if (!NativeMethods.GetCursorPos(out NativeMethods.POINT pt)) return (0, 0, 0);
            var (dx, dy) = MacroPoint.ToAbsolute(pt.X, pt.Y, MacroPoint.Current());
            if (dx < 0) return (0, 0, 0);
            return (dx, dy,
                MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK);
        }
        catch (Exception ex)
        {
            CoreLog.Swallow(ex, "补发鼠标：取绝对坐标");
            return (0, 0, 0);
        }
    }

    /// <summary>
    /// 补发用的鼠标键：**带上绝对坐标**（整个虚拟桌面）。
    ///
    /// 这是照 WGestures 2 的做法（它的补发就是这么发的）：目标程序拿到的
    /// 是一条"指着某个屏幕坐标的按键事件"，而我们的老写法只发一个裸的
    /// RIGHTDOWN —— 坐标靠系统取当前光标，Explorer 桌面 / Chromium 这类目标
    /// 会当成合成事件、跳过默认动作（右键不弹菜单、中键不开新标签页）。
    /// 顺带把 XBUTTON 的 mouseData 一起带上，侧键补发才不会变成"XBUTTON1"。
    /// </summary>
    private static void SendMouseAt(int vk, bool down, int dx, int dy, uint position)
    {
        uint flag = down
            ? vk switch
            {
                0x01 => MOUSEEVENTF_LEFTDOWN,
                0x02 => MOUSEEVENTF_RIGHTDOWN,
                0x04 => MOUSEEVENTF_MIDDLEDOWN,
                0x05 or 0x06 => MOUSEEVENTF_XDOWN,
                _ => 0u,
            }
            : vk switch
            {
                0x01 => MOUSEEVENTF_LEFTUP,
                0x02 => MOUSEEVENTF_RIGHTUP,
                0x04 => MOUSEEVENTF_MIDDLEUP,
                0x05 or 0x06 => MOUSEEVENTF_XUP,
                _ => 0u,
            };
        if (flag == 0) return;

        var input = new INPUT
        {
            type = INPUT_MOUSE,
            U = new InputUnion
            {
                mi = new MOUSEINPUT
                {
                    dx = dx,
                    dy = dy,
                    mouseData = vk switch { 0x05 => 1u, 0x06 => 2u, _ => 0u },
                    dwFlags = flag | position,
                    dwExtraInfo = TagOf(SendLevel),
                },
            },
        };
        /* 记账要早于 Send：低级钩子会在 SendInput 内部同步回调（见 MouseDown 那段）。 */
        NoteInjected(vk);
        Send(input);
    }

    /// <summary>敲击一个虚拟键 N 次（等同于 SendInput {Left 5}）。</summary>
    public static void Tap(int vk, int times) => TapAll(vk, times);

    /// <summary>
    /// **一次** SendInput 敲 N 下同一个键，返回真的插进输入队列的"按键对数"。
    ///
    /// 为什么别名展开要一次发完，而不是"发一下、睡 20ms、再发一下"：
    ///   · 顺序有保证 —— 10 条事件连续插进系统输入队列，用户在这 100ms 里
    ///     按下的键不可能插到我们第 3 个和第 4 个退格中间；
    ///   · 不会"发一半" —— 一次调用只有一个返回值，`sent / 2` 就是落地了几下，
    ///     记账终于能写实际值（见 <see cref="SendCount"/>）；
    ///   · 少 4 次线程睡眠，动作队列（界面线程）不会被这 100ms 卡住，用户随后
    ///     敲的键不会被延后处理。
    ///
    /// 为什么不会更糟：目标程序收到的仍然是 N 组"按下 + 抬起"，
    /// 虚拟键码、扫描码、扩展键标志逐条与 <see cref="Tap(int)"/> 生成的一模一样，
    /// 只是不再分批。系统对同一批 SendInput 的事件是**按顺序逐条投递**的，
    /// 不存在"合并成一次"。
    /// </summary>
    public static int TapAll(int vk, int times)
    {
        if (times <= 0) return 0;

        /* 自检用：拦在"真的要发"之前，能构造"只插进去一部分"这种真机上极难复现的情形。
         * 不能拿 DryRun 顶替 —— 干跑时 SendCount 直接返回 inputs.Length（假装全成功），
         * 于是"少发 → 补发"那条分支在自检里永远走不到。 */
        if (TapAllForTest is { } spy) return Math.Clamp(spy(vk, times), 0, times);

        if (IsMouseVk(vk))
        {
            /* 鼠标键必须分开发：同一个 SendInput 里发完的点击会被 Explorer / Chromium
             * 当成合成事件（见 TapMouseWithHold 的说明）。
             *
             * ★ 2026-12-04（BUG-07）：这里原来 `return times` —— 一个都不看。
             * 静默期里 `Press` 走的是 `Send`，一个事件都没发却报"全部落地"，
             * 与键盘分支的契约（`SendCount(arr) / 2` = 真的落地了几对）不一致。
             * 改成按**真的落地**计数。 */
            int landed = 0;
            for (int i = 0; i < times; i++)
            {
                if (SendMouseTapCounted(vk)) landed++;
            }
            return landed;
        }

        var arr = new INPUT[times * 2];
        for (int i = 0; i < times; i++)
        {
            arr[i * 2] = KeyInput(vk, false);
            arr[i * 2 + 1] = KeyInput(vk, true);
        }
        return SendCount(arr) / 2;
    }

    /// <summary>这个虚拟键码是不是鼠标按键（左/右/中/侧 1/侧 2）。</summary>
    public static bool IsMouseVk(int vk)
        => vk is >= VK.LButton and <= 0x06 or VK.WheelLeft or VK.WheelRight;

    /// <summary>按住一组修饰键，执行动作，再按相反顺序释放。</summary>
    public static void WithModifiers(IEnumerable<int> modifiers, Action action)
    {
        var mods = modifiers.Distinct().ToList();
        foreach (var m in mods) KeyDown(m);
        try
        {
            action();
        }
        finally
        {
            for (int i = mods.Count - 1; i >= 0; i--) KeyUp(mods[i]);
        }
    }

    public static void Chord(int modifier, int vk)
    {
        KeyDown(modifier);
        try { Tap(vk); }
        finally { KeyUp(modifier); }
    }

    public static void Ctrl(int vk) => Chord(VK.Control, vk);
    public static void Shift(int vk) => Chord(VK.Shift, vk);
    public static void CtrlShift(int vk)
    {
        KeyDown(VK.Control);
        KeyDown(VK.Shift);
        try { Tap(vk); }
        finally
        {
            KeyUp(VK.Shift);
            KeyUp(VK.Control);
        }
    }

    /// <summary>
    /// 发一次 Ctrl+&lt;vk&gt;，但**带扫描码、分四次发送、每次间隔 8ms**。
    ///
    /// 为什么不能直接用 <see cref="Ctrl"/>：那条路径的 <c>wScan</c> 是 0，
    /// 而 Chromium（Chrome / Edge）与 Qt（微信 4.x）这类程序在处理快捷键时
    /// 会看扫描码 —— 留 0 的合成按键有被忽略的风险，表现就是
    /// "在浏览器里选中文字后按复制，程序收不到"。
    ///
    /// 另外四个按键必须分开发：塞在同一次 SendInput 里，
    /// 部分程序的按键队列会漏掉后半截（Ctrl 按下但 C 没到）。
    /// </summary>
    /// <param name="vk">与 Ctrl 组合的主键</param>
    /// <param name="gapMs">每次发送之间的间隔（毫秒）</param>
    public static void CopyChord(int vk, int gapMs = 8)
    {
        ushort ctrlScan = ScanOf(VK.Control);
        ushort keyScan = ScanOf(vk);

        void Send(int k, ushort scan, bool up)
        {
            var input = KeyInput(k, up, unicode: false, scan: scan);
            if (!DryRun) SendInput(1, new[] { input }, InputSize);
            if (gapMs > 0) Thread.Sleep(gapMs);
        }

        Send(VK.Control, ctrlScan, up: false);
        try
        {
            Send(vk, keyScan, up: false);
            Send(vk, keyScan, up: true);
        }
        finally
        {
            /* 无论如何都要把 Ctrl 抬起来：漏掉这一下，用户会看到
             * "程序像是一直按着 Ctrl"，随后点什么都变成快捷键。 */
            Send(VK.Control, ctrlScan, up: true);
        }
    }

    /// <summary>
    /// 发一个**带扫描码**的组合键：修饰键依次按下 → 主键按下/抬起 → 修饰键逆序抬起。
    /// 没有任何修饰键时就是一个普通按键（同样带扫描码）。
    ///
    /// 为什么「自定义按键」必须走这一条：<see cref="WithModifiers"/> 那条路 wScan 全是 0，
    /// 而 Chromium（Chrome / Edge）、Qt（微信 4.x）、一批 Electron 壳程序在处理快捷键时
    /// 会看扫描码 —— 留 0 的合成按键有被**直接忽略**的风险（<see cref="CopyChord"/> 的
    /// 注释里记着同一条现场的"复制收不到"）。用户报的「手势命中了、屏幕上还提示了，
    /// 浏览器里的标签页却没关」就是这种形状：程序收到了事件，但当成"不完整的快捷键"丢了。
    ///
    /// 每个键单独一次 SendInput + 间隔：塞在同一次里，有的程序会漏掉后半截
    /// （Ctrl 按下但 W 没到，表现同样是"什么都没发生"）。
    /// </summary>
    public static void ChordScanned(IReadOnlyList<int>? modifiers, int vk, int gapMs = 5)
    {
        if (vk == 0) return;

        var mods = new List<int>(4);
        if (modifiers != null)
            foreach (int m in modifiers)
                if (m != 0 && !mods.Contains(m)) mods.Add(m);

        void One(int key, bool up)
        {
            Send(KeyInput(key, up, unicode: false, scan: ScanOf(key)));
            if (gapMs > 0) Thread.Sleep(gapMs);
        }

        foreach (int m in mods) One(m, up: false);
        try
        {
            One(vk, up: false);
            One(vk, up: true);
        }
        finally
        {
            /* 无论如何都要把修饰键抬起来：漏掉这一下，用户会觉得"程序像是一直按着 Ctrl"。 */
            for (int i = mods.Count - 1; i >= 0; i--) One(mods[i], up: true);
        }
    }

    /// <summary>取虚拟键对应的扫描码（取不到则返回 0，退回不带扫描码的行为）。</summary>
    private static ushort ScanOf(int vk)
    {
        try
        {
            ushort scan = MapVirtualKey((uint)vk, MAPVK_VK_TO_VSC);
            return (ushort)(scan & 0xFF);
        }
        catch { return 0; }
    }

    private const uint MAPVK_VK_TO_VSC = 0;

    /// <summary>文本输入方式。</summary>
    public enum TextMode
    {
        /// <summary>
        /// 自动（默认）：长文本走剪贴板粘贴；短文本纯 ASCII 用**真实按键**逐字敲，
        /// 其它用 Unicode 注入。
        ///
        /// 为什么短文本用"真实按键"：密码框（浏览器、网银控件、部分安全软件）
        /// 会过滤掉 <c>KEYEVENTF_UNICODE</c> 这种"没有扫描码"的合成输入 ——
        /// 表现就是"文字打不进去，但普通输入框正常"。真实按键带完整扫描码，
        /// 和手打没有区别，这类框都认。
        ///
        /// 为什么长文本改用剪贴板：逐字注入在长文本上会被目标程序的输入吞吐
        /// 卡住，实测会零星丢字/错字符（见 <see cref="ClipboardPaster"/>）。
        ///
        /// ⚠ 输入法开着时短 ASCII 也改走 Unicode：软件不再为了敲几个字母
        /// 去切用户的输入语言（见 <see cref="TryTextAsKeys"/>）。
        /// </summary>
        Auto,

        /// <summary>
        /// 强制用真实按键（受键盘布局与输入法影响，但最像手打）。
        ///
        /// 注意它**不切换输入语言**：输入法开着时字母仍可能被拼成候选，
        /// 想稳一点就用 Auto（会自动退回 Unicode）。
        /// </summary>
        Keys,

        /// <summary>强制 Unicode 注入（不经过布局与输入法，中文/emoji 用它）。</summary>
        Unicode,
    }

    /// <summary>输入任意文本。</summary>
    public static void Text(string text, TextMode mode = TextMode.Auto)
    {
        if (string.IsNullOrEmpty(text)) return;

        /* 长文本改走剪贴板粘贴。
         *
         * 逐字注入在长文本上会被目标程序的输入吞吐卡住 —— 实测 Win11 记事本
         * 86 字一批能丢 10%，同一段文字在**英文布局**下也照样丢，所以这不是
         * 输入法的问题，是那条通道本身的上限。剪贴板粘贴一次完成，长度无关。
         *
         * 只改 Auto（默认）这一档：显式选了 Keys / Unicode 的用户是有具体理由的
         * （密码框不许粘贴、目标程序不认 Ctrl+V），不擅自把他们选的通道换掉。
         * 短文本也不受影响，仍然走原来的路 —— 那条路不碰剪贴板。
         *
         * TryPaste 返回 false（剪贴板拿不全 / 写不进去 / 不在 STA 线程）时
         * 原路继续，一个字都不会少。 */
        if (mode == TextMode.Auto && ShouldUseClipboard(text) && ClipboardPaster.TryPaste(text)) return;

        /* 通道选择：
         *   · Auto（默认）：输入法没开时，短 ASCII 走真实按键 —— 密码框那类
         *     不认 Unicode 注入的控件只认它；输入法开着就自动退回 Unicode，
         *     绝不为了敲几个字母去动用户的输入法；
         *   · Keys：同样走真实按键。原来这里会先把目标窗口的输入语言切到英文，
         *     那条路已经删掉 —— 现在它和 Auto 的区别只剩"不先在剪贴板/Unicode
         *     里挑"，能不能真敲出来取决于输入法状态（敲不出来就退回 Unicode）。 */
        if (mode == TextMode.Keys || (mode == TextMode.Auto && LooksLikePlainAscii(text)))
        {
            TryTextAsKeys(text, out int typed);

            /* ★ 2026-12-14：已经完整打出去的那一截**不再重打**。
             *
             * `typed` 是"从第一个字开始连续打全的字符数"。以前这里只有一个 bool：
             * 部分落地时返回 false → 下面那行 `TextUnicode(整段)` 把已经打上去的
             * 几十个字**再来一遍**（用户看到 "abc" 变成 "abcabc"）；全失败时又是
             * 一个字都不打。两种都不对，而区别只在于"打到第几个字"，那个数
             * `TypePlanAsKeys` 一直算得出来，缺的只是这个契约。
             *
             * 尾巴交给 Unicode 补：它不经过布局与输入法，与前面那截真实按键
             * 落在同一个控件里，前后文一致（不用担心中间被输入法吃掉）。 */
            if (typed >= text.Length) return;
            if (typed > 0)
            {
                CoreLog.Warn($"[注入] 真实按键打出前 {typed} 个字后中断：只补打剩下的 {text.Length - typed} 个");
                TextUnicode(text[typed..]);
                return;
            }
            /* typed == 0：一个字都没出去，整段交给下面的 Unicode。
             * 按键模拟整条不可用（输入法开着 / 布局映射不出来 / 没有前台窗口）
             * 也走这里 —— 强制 Keys 同样退回：什么都不输入比输入得"不够完美"更糟。 */
        }

        TextUnicode(text);
    }

    /// <summary>
    /// 这段文字够不够长、值得改走剪贴板粘贴。
    ///
    /// 只看长度：换行、中文、emoji 在剪贴板路径里都没有额外风险，
    /// 反而是逐字注入更难处理的那几种。
    /// </summary>
    internal static bool ShouldUseClipboard(string text)
        => text.Length >= ClipboardPaster.Threshold;

    /// <summary>
    /// 这段文字适不适合用"真实按键"逐字敲。
    ///
    /// 只放行可打印 ASCII（0x20~0x7E）且不含换行：
    ///   · 中文/emoji 必须走 Unicode（没有对应的按键）；
    ///   · 换行会变成 Enter，可能把表单提交掉 —— 多行一律走 Unicode 粘贴式注入。
    /// </summary>
    public static bool LooksLikePlainAscii(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (char ch in text)
            if (ch < 0x20 || ch > 0x7E) return false;
        return true;
    }

    // ---------------- 大写锁定 ----------------

    /// <summary>
    /// 大写锁定当前是否开启。
    ///
    /// 必须用 <c>GetKeyState</c>：它的最低位是真正的 toggle 位。
    /// <c>GetAsyncKeyState</c> 的最低位是"上次调用之后按过没有"，
    /// 连读两次第二次就变成 false —— 拿它当开关用会时对时错。
    /// </summary>
    internal static bool CapsLockOn => (GetKeyState(VK.CapsLock) & 1) != 0;

    /// <summary>
    /// 这个字符是不是"大写锁定会翻转 Shift 语义"的键（A–Z / a–z）。
    ///
    /// 大写锁定只影响**字母键**：Caps + 1 还是 1，Caps + Shift + 1 还是 !。
    /// 所以数字与符号一律不参与翻转 —— 这也是判断规则必须按"字符是不是字母"
    /// 而不是"这个键有没有 Shift 位"的原因（'!' 同样需要 Shift，但不翻转）。
    ///
    /// 本类只处理可打印 ASCII（见 <see cref="LooksLikePlainAscii"/>），
    /// 判断 ASCII 字母就够了，不必操心非拉丁字母布局。
    /// </summary>
    internal static bool IsCapsSensitive(char ch)
        => (ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z');

    /// <summary>
    /// 实际要不要按 Shift = 布局给出的 Shift ⊕ 大写锁定（只对字母生效）。
    /// </summary>
    internal static bool NeedsShift(bool shiftFromLayout, bool capsSensitive, bool capsOn)
        => shiftFromLayout ^ (capsSensitive && capsOn);

    /// <summary>
    /// 自检用：按英文（美国）布局把一段 ASCII 算成"每个字符要不要按 Shift"。
    /// 返回 null = 布局取不到或字符映射不了（极少数环境），调用方跳过断言。
    /// </summary>
    internal static bool[]? ShiftPlanForTest(string text, bool capsOn)
    {
        IntPtr layout = ImeGuard.EnglishLayout;
        if (layout == IntPtr.Zero) return null;

        var result = new bool[text.Length];
        for (int i = 0; i < text.Length; i++)
        {
            short scan = VkKeyScanEx(text[i], layout);
            if (scan == -1) return null;
            bool shiftFromLayout = (((scan >> 8) & 0xFF) & 0x01) != 0;
            result[i] = NeedsShift(shiftFromLayout, IsCapsSensitive(text[i]), capsOn);
        }
        return result;
    }

    /// <summary>
    /// 用真实按键逐字敲一段纯 ASCII。返回 false = 这条路走不通，调用方应改用 Unicode。
    ///
    /// 关键点：
    ///   1. 用**前台窗口所在线程的键盘布局**做映射（<c>VkKeyScanEx</c>），
    ///      否则德语键盘上打 `@` 会出错；
    ///   2. 需要 Ctrl/Alt 才能打出的字符直接放弃（会干扰系统快捷键）；
    ///   3. 输入语言是中文/日文/韩文/越南文时字母会被输入法拼成候选 ——
    ///      默认**放弃真实按键**，让调用方走 Unicode（不经过布局与输入法，
    ///      一样能落字，而且完全不碰用户的输入法）；
    ///      只有显式打开 <see cref="ForceKeyTyping"/>（"目标程序不认 Unicode 注入"）
    ///      时才继续；
    ///   4. 老式 IMM32 程序额外摘一次输入法上下文 —— **只在 ForceKeyTyping 时做**，
    ///      因为"摘上下文"本身也是改动这个窗口的输入法状态；
    ///   5. **大写锁定开着时字母的 Shift 语义是反的**，每批发送前把
    ///      「布局给的 Shift」与「CapsLock」异或一次，否则整串字母的大小写
    ///      会对调（见 <see cref="NeedsShift"/>）。
    ///
    /// ⚠ **绝不切换输入语言**：老做法是 WM_INPUTLANGCHANGEREQUEST 切英文布局、
    /// 敲完再切回来。切换是异步的，目标程序一不理会（或切回失败），
    /// 用户就被永久留在英文布局上 —— 用户的原话是"input plus 不应该能够自己换输入法"。
    /// </summary>
    public static bool TryTextAsKeys(string text) => TryTextAsKeys(text, out _);

    /// <summary>
    /// 同 <see cref="TryTextAsKeys(string)"/>，另外交回"从头开始连续打全了几个字"。
    ///
    /// 为什么需要这个数：部分落地时调用方要知道**从哪儿接着打**。只有一个 bool 时
    /// 只有两种烂选择 —— 整段重打（前缀重复）或整段不打（前面白打）。
    /// 返回值仍然是"是不是全部打完了"，`charsTyped` 在返回 false 时也可能大于 0。
    /// </summary>
    public static bool TryTextAsKeys(string text, out int charsTyped)
    {
        charsTyped = 0;
        if (string.IsNullOrEmpty(text)) return false;
        if (!LooksLikePlainAscii(text)) return false;

        IntPtr target = GetForegroundWindow();
        if (target == IntPtr.Zero) return false;

        uint tid = GetWindowThreadProcessId(target, out _);
        if (tid == 0) return false;

        /* 用户当前的键盘布局：只用来**映射**字符 → 虚拟键，不激活、不改它。 */
        IntPtr layout = GetKeyboardLayout(tid);
        if (layout == IntPtr.Zero) return false;

        /* 输入法开着时直接放弃真实按键（上层会自动退回 Unicode 注入）。
         * 干跑（自检 / 离屏渲染）时也当成"输入法开着"：那时前台是开发者自己的窗口，
         * 什么都不能碰。 */
        bool forceKey = ForceKeyTyping;
        if ((DryRun || ImeGuard.IsComposing(layout)) && !forceKey) return false;

        /* 先把整段文字映射成 (虚拟键, 布局是否需要 Shift, 是否受大写锁定影响)，
         * 有一个映射不了就整体放弃。 */
        var plan = new List<(int Vk, bool Shift, bool CapsSensitive)>(text.Length);
        foreach (char ch in text)
        {
            short scan = VkKeyScanEx(ch, layout);
            if (scan == -1) return false;

            int vk = scan & 0xFF;
            int state = (scan >> 8) & 0xFF;
            if (vk == 0) return false;
            if ((state & 0x06) != 0) return false;      // 需要 Ctrl / Alt
            plan.Add((vk, (state & 0x01) != 0, IsCapsSensitive(ch)));
        }

        /* 摘 IMM32 上下文只对**老式程序**有效，而且它确实改变了这个窗口的输入法状态
         * （虽然用完就还回去）。所以只在用户显式要求真实按键时才做；
         * 默认档宁可改走 Unicode，也不碰用户的输入法。
         * 干跑时一律不摘：那时前台是开发者自己的窗口，键盘布局/输入法都不该被测试影响。 */
        IntPtr oldIme = forceKey && !DryRun ? SuppressIme(target) : IntPtr.Zero;
        int landed = 0;
        int total = 0;
        int charsLanded = 0;
        try
        {
            (landed, total, charsLanded) = TypePlanAsKeys(plan);
        }
        finally
        {
            RestoreIme(target, oldIme);
        }

        /* ★ 2026-12-16：以前这里无条件 `return true`。
         *
         * 后果分两种情况，两种都是用户能看到的：
         *   · 全部被挡（UIPI / 安全软件）：一个字都没打出去，而返回 true 让
         *     `Text()` 跳过 Unicode 兜底 —— 用户看到的是"什么都没发生"，
         *     日志里连一行都没有。
         *   · 只进去了前几批：前 N 个字符在屏幕上，后面的没有，而 Shift 的
         *     按下/抬起是**跨批**配对的 —— 停在 `[Shift↓, vk↓, vk↑, Shift↑]`
         *     中间就是"Shift↓ 已发、Shift↑ 没发"，修饰键在前台程序里卡住。
         *
         * ★ 2026-12-14（第二轮）：`charsLanded` 现在**交回调用方**。
         * 上一轮只做到"如实报失败"，副作用是部分落地时 `Text()` 走
         * `TextUnicode(整段)` 把已经打上去的前缀重打一遍。现在 `Text()` 只补尾巴。
         * `charsLanded` 是"从头开始**连续**打全的字数"：`TypePlanAsKeys` 遇到第一个
         * 没打全的批就停下（继续发只会把后面的字打到前面缺字的文本上，错位比缺字难查），
         * 所以它一定是个真前缀。 */
        charsTyped = charsLanded;
        if (!LandingComplete(landed, total))
        {
            CoreLog.Warn($"[注入] 真实按键只落地 {landed}/{total} 条（完整字符 {charsLanded}/{plan.Count}）：" +
                         $"只补打剩下的 {plan.Count - charsLanded} 个字（不再整段重打）");
            return false;
        }
        return true;
    }

    /// <summary>
    /// 按批把"字符 → 虚拟键"的计划真正敲出去，返回
    /// (落地的事件条数, 计划的事件条数, 完整落地的字符数)。
    ///
    /// 从 `TryTextAsKeys` 里抽出来只为一件事：让自检能**不碰前台窗口**地
    /// 证明"部分落地不会被当成成功"（那条判定以前是硬编码 `return true`）。
    /// 前台窗口 / 键盘布局 / 输入法状态在自检进程里不可控，混在一起就永远测不到。
    /// </summary>
    private static (int Landed, int Total, int CharsLanded) TypePlanAsKeys(
        IReadOnlyList<(int Vk, bool Shift, bool CapsSensitive)> plan)
    {
        int landed = 0;
        int total = 0;
        int charsLanded = 0;
        const int Batch = 32;
        for (int start = 0; start < plan.Count; start += Batch)
        {
            int len = Math.Min(Batch, plan.Count - start);
            var arr = new List<INPUT>(len * 4);

            /* 每个字占几条事件（2 = 裸键，4 = 带 Shift）。
             * 部分落地时要靠它精确算出"停在第几个字"，所以边建边记 ——
             * 以前只有 `sent == requests` 这一个判断，停在批中间时**不知道**
             * 是哪几个字进去了，只能按"这批没打全"算，于是调用方只能整段重打。 */
            var costs = new int[len];

            /* 每批读一次大写锁定。
             *
             * 为什么必须读：布局给的 Shift 是"大写锁定关着"时的答案。
             * 大写锁定开着时字母键的语义是**反的** ——
             *   Caps + A = a，Caps + Shift + A = A，
             * 于是整串字母的大小写照原样翻个面：用户要 "Abc"，
             * 打出来是 "aBC"，密码框立刻报"大小写错误"。
             * 这在密码场景里最要命：错一次就可能被计一次失败。
             *
             * 为什么按批读而不是全程读一次：2000 字的文本要发几百毫秒，
             * 期间用户真去按了 CapsLock 也能立刻跟上（代价只是一次
             * GetKeyState，可以忽略）。 */
            bool capsOn = CapsLockOn;

            int requests = 0;
            for (int i = start; i < start + len; i++)
            {
                var (vk, shiftFromLayout, capsSensitive) = plan[i];
                bool shift = NeedsShift(shiftFromLayout, capsSensitive, capsOn);

                int cost = 0;
                if (shift) { arr.Add(KeyInput(VK.Shift, false)); cost++; }
                arr.Add(KeyInput(vk, false)); cost++;
                arr.Add(KeyInput(vk, true)); cost++;
                if (shift) { arr.Add(KeyInput(VK.Shift, true)); cost++; }
                costs[i - start] = cost;
                requests += cost;
            }

            /* 不看返回值的 `Send` 就是这条缺陷的源头：它把"全部落地"和
             * "只落地一部分"压成同一个 bool，而这里需要的是**条数**。 */
            int sent = SendCount(arr.ToArray());
            landed += sent;

            if (sent >= requests)
            {
                total += requests;
                charsLanded += len;
                if (start + len < plan.Count) Thread.Sleep(6);
                continue;
            }

            /* 这一批没打全 —— 位置在这里就断了，往后**不再尝试**。
             * 继续发只会把后面的字打到"前面缺一段"的文本上，结果是一段错位的
             * 乱码，比"少打一截"难查得多；而 `charsLanded` 也就不能保证是前缀了。 */
            int acc = 0, done = 0;
            for (int k = 0; k < costs.Length; k++)
            {
                if (acc + costs[k] > sent) break;
                acc += costs[k];
                done++;
            }

            /* 停在"某个字"中间：它可能发了 `vk↓` 却没发 `vk↑`（按键卡住 → 目标程序
             * 收到连发），也可能发了 `Shift↓` 却没发 `Shift↑`（整机每个键都变快捷键）。
             * 这里只补**抬起**，绝不补按下 —— 补按下就是凭空多敲一个字。
             * 对一个本来就抬着的键再发一次抬起是无害的，所以不必判断是哪一半丢了。 */
            if (done < costs.Length)
            {
                int vk = plan[start + done].Vk;
                try
                {
                    SendCount(new[] { KeyInput(vk, true), KeyInput(VK.Shift, true) });
                }
                catch (Exception ex) { CoreLog.Swallow(ex, "补齐抬起"); }
            }

            total += requests;
            charsLanded += done;
            /* 剩下没尝试的字仍在"计划"里：不加进去的话，`landed >= total`
             * 会在"最后一批部分落地"时误判成完整成功。每个字至少 2 条事件，
             * 用 2 做下界 —— 只会让 total 偏小，而 landed 已严格小于本批 requests，
             * 所以判定仍然是"没打全"。 */
            total += 2 * (plan.Count - (start + len));
            return (landed, total, charsLanded);
        }
        return (landed, total, charsLanded);
    }

    /// <summary>
    /// 自检用：把一串 (vk, 是否需要 Shift) 直接送进**真实的分批路径**，
    /// 返回"是不是全部落地"，并带回条数。
    ///
    /// 不碰前台窗口 / 键盘布局 / 输入法，这三样在自检进程里都不可控；
    /// 要验的只是"部分落地会不会被当成成功"，那件事全在 <see cref="TypePlanAsKeys"/> 里。
    /// </summary>
    internal static bool TypeKeyPlanForTest(IReadOnlyList<(int Vk, bool Shift)> keys,
        out int landed, out int total, out int charsLanded)
    {
        var plan = new List<(int Vk, bool Shift, bool CapsSensitive)>(keys.Count);
        foreach (var (vk, shift) in keys) plan.Add((vk, shift, false));
        (landed, total, charsLanded) = TypePlanAsKeys(plan);
        return LandingComplete(landed, total);
    }

    /// <summary>
    /// 是否强制用"真实按键"输入文本（输入法开着时也照敲）。
    ///
    /// 默认 false：输入法开着时改走 Unicode 注入，绝不碰用户的输入法。
    /// 只有在"目标程序不认 Unicode 注入"（个别游戏、老式控件）时才需要打开。
    ///
    /// 注意它**不会**切换输入语言 —— 那个能力已经整条删掉了。
    /// </summary>
    public static bool ForceKeyTyping { get; set; }

    // ---------------- 输入法临时挂起 ----------------

    [System.Runtime.InteropServices.DllImport("imm32.dll")]
    private static extern IntPtr ImmAssociateContext(IntPtr hWnd, IntPtr hIMC);

    /// <summary>
    /// 临时把输入法从前台窗口上摘下来，返回原来的上下文（用于恢复）。
    ///
    /// 不摘的话，中文输入法会把逐字发送的字母当成拼音组合，
    /// 屏幕上出现候选框而不是要输入的文字。
    ///
    /// 只在用户显式要求"真实按键"（<see cref="ForceKeyTyping"/> / TextMode.Keys）时调用：
    /// 摘上下文本身就是**改动这个窗口的输入法状态**，默认档宁可走 Unicode。
    /// </summary>
    private static IntPtr SuppressIme(IntPtr hwnd)
    {
        try
        {
            if (hwnd == IntPtr.Zero) return IntPtr.Zero;
            return ImmAssociateContext(hwnd, IntPtr.Zero);
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    private static void RestoreIme(IntPtr hwnd, IntPtr old)
    {
        try
        {
            if (hwnd != IntPtr.Zero && old != IntPtr.Zero) ImmAssociateContext(hwnd, old);
        }
        catch { }   /* 预期内：探测/重试型，失败即视为无结果 */
    }

    /// <summary>
    /// 自检用：这个虚拟键发出去时带的扫描码。
    ///
    /// 存在的意义是守住"扫描码不能是 0"这条底线（见 <see cref="KeyInput"/> 里的长注释）：
    /// 缺扫描码时，靠扫描码认键的程序（远程桌面客户端、部分密码控件）会漏键 ——
    /// 14 位密码只落 11 位就是这么来的。
    /// </summary>
    internal static ushort ScanForTest(int vk) => KeyInput(vk, up: false).U.ki.wScan;

    /// <summary>自检用：按英文布局把字符翻成 (vk|shift 位)，用于核对扫描码。</summary>
    internal static short VkKeyScanForTest(char ch)
    {
        IntPtr layout = ImeGuard.EnglishLayout;
        return layout == IntPtr.Zero ? (short)-1 : VkKeyScanEx(ch, layout);
    }

    /// <summary>自检用：Unicode 模式下 wScan/字符码不能被"补扫描码"动过。</summary>
    internal static ushort UnicodeScanForTest(char ch)
        => KeyInput(ch, up: false, unicode: true).U.ki.wScan;

    /// <summary>输入任意文本（走 Unicode 注入，不经过键盘布局）。</summary>
    private static void TextUnicode(string text)
    {
        if (string.IsNullOrEmpty(text)) return;

        /* 分批发送。
         *
         * 一次 SendInput 塞进几百上千个 INPUT，慢程序（Electron / 远程桌面 /
         * 老式编辑框）的消息队列消化不完，后半截会被丢掉 —— 用户看到的就是
         * "长文本只打出来一半"。
         * 每批 32 字符（64 个 INPUT），批次之间让出几毫秒。
         */
        const int Batch = 32;
        for (int start = 0; start < text.Length; )
        {
            int len = Math.Min(Batch, text.Length - start);

            // 别把代理对（emoji）劈在两批之间：末尾是高位代理就留到下一批。
            // 下一批必须从被保留的高位代理重新开始，所以循环增量要用实际发送的 len。
            if (start + len < text.Length && len > 1 && char.IsHighSurrogate(text[start + len - 1]))
                len--;

            var arr = new List<INPUT>(len * 2);
            for (int i = start; i < start + len; i++)
            {
                char ch = text[i];
                arr.Add(KeyInput(ch, false, unicode: true));
                arr.Add(KeyInput(ch, true, unicode: true));
            }
            Send(arr.ToArray());

            start += len;
            if (start < text.Length) Thread.Sleep(6);
        }
    }

    /// <summary>
    /// 仅供自检：返回"用 Unicode 方式输入这个字符"时实际带上的 KEYEVENTF_* 标志。
    ///
    /// 存在的意义是守住一个很隐蔽的回归：Unicode 模式下 <c>vk</c> 参数是字符码，
    /// 一旦被当成虚拟键去判"扩展键"，'.'(0x2E)、'o'(0x6F)、','(0x2C) 这些
    /// 就会被打上 EXTENDEDKEY，目标程序收到的就不是原字符 ——
    /// 表现是输入邮箱少了字符。
    /// </summary>
    internal static uint FlagsForUnicodeForTest(char ch)
        => KeyInput(ch, false, unicode: true).U.ki.dwFlags;

    // ---------------- 鼠标 ----------------

    public static void Wheel(int notches, bool horizontal = false)
    {
        var input = new INPUT
        {
            type = INPUT_MOUSE,
            U = new InputUnion
            {
                mi = new MOUSEINPUT
                {
                    mouseData = unchecked((uint)(notches * 120)),
                    dwFlags = horizontal ? MOUSEEVENTF_HWHEEL : MOUSEEVENTF_WHEEL,
                    dwExtraInfo = TagOf(SendLevel),
                },
            },
        };
        /* ★ v1.9.43：滚轮失败不喂手势熔断（见 SendNoBlock / BlockWheel）。
         * 「滚轮上/下滚」这类动作也是滚轮：一条没落地只该让滚轮自己冷却 30 秒，
         * 不该让整套鼠标手势 fail-open 15 秒~5 分钟。 */
        SendNoBlock(input);
    }

    /// <summary>
    /// 发一个任意大小的滚轮 delta（平滑滚动用）。
    ///
    /// 与 <see cref="Wheel"/> 只差一条：这里不乘 120。Windows 要求
    /// <c>mouseData</c> 是"像素/格"的整数倍，但**不要求**它是 120 的倍数 ——
    /// Chromium 系与 UWP 的 ScrollViewer 都按比例累加，所以 37、-12 这种小 delta
    /// 也能滚出平滑的一段。老式窗口会把它按格取整，这类程序里平滑会退化成整格。
    /// </summary>
    public static bool WheelDelta(int delta, bool horizontal = false)
    {
        if (delta == 0) return true;
        var input = new INPUT
        {
            type = INPUT_MOUSE,
            U = new InputUnion
            {
                mi = new MOUSEINPUT
                {
                    mouseData = unchecked((uint)delta),
                    dwFlags = horizontal ? MOUSEEVENTF_HWHEEL : MOUSEEVENTF_WHEEL,
                    dwExtraInfo = TagOf(SendLevel),
                },
            },
        };
        /* ★ v1.9.43：同 Wheel —— 平滑滚动的失败只冷却滚轮，不牵连手势熔断。 */
        return SendNoBlock(input);
    }

    public static void Click(bool right = false)
    {
        var down = new INPUT
        {
            type = INPUT_MOUSE,
            U = new InputUnion
            {
                mi = new MOUSEINPUT { dwFlags = right ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_LEFTDOWN, dwExtraInfo = TagOf(SendLevel) },
            },
        };
        var up = new INPUT
        {
            type = INPUT_MOUSE,
            U = new InputUnion
            {
                mi = new MOUSEINPUT { dwFlags = right ? MOUSEEVENTF_RIGHTUP : MOUSEEVENTF_LEFTUP, dwExtraInfo = TagOf(SendLevel) },
            },
        };
        Send(down, up);
    }

    /// <summary>
    /// 只发鼠标键的"按下"。
    ///
    /// 侧键（0x05 / 0x06）在 SendInput 里不是独立 flag，而是
    /// XDOWN/XUP + mouseData = 1 / 2（XBUTTON1 / XBUTTON2）。
    /// </summary>
    public static void MouseDown(int vk)
    {
        /* 自检钩子：鼠标也会真的点下去（点一下桌面可能选中图标、点一下浏览器可能跳转），
         * 所以测试时必须拦在这里，和键盘的 SenderForTest 一个待遇。 */
        if (SenderForTest is { } spy) { spy(vk, false); return; }

        uint flag = vk switch
        {
            0x01 => MOUSEEVENTF_LEFTDOWN,
            0x02 => MOUSEEVENTF_RIGHTDOWN,
            0x04 => MOUSEEVENTF_MIDDLEDOWN,
            0x05 or 0x06 => MOUSEEVENTF_XDOWN,
            /* 水平滚轮没有"按住"这回事：一次拨动就是一个 HWHEEL 事件。
             * 方向看 mouseData 的正负（负＝左拨，正＝右拨）。 */
            VK.WheelLeft or VK.WheelRight => MOUSEEVENTF_HWHEEL,
            _ => 0,
        };
        if (flag == 0) return;

        var input = new INPUT
        {
            type = INPUT_MOUSE,
            U = new InputUnion
            {
                mi = new MOUSEINPUT
                {
                    dwFlags = flag,
                    mouseData = vk switch
                    {
                        0x05 => 1u,
                        0x06 => 2u,
                        VK.WheelLeft => unchecked((uint)-120),
                        VK.WheelRight => 120u,
                        _ => 0u,
                    },
                    dwExtraInfo = TagOf(SendLevel),
                },
            },
        };
        /* 记账必须早于 Send：低级钩子是在 SendInput **内部**同步回调的，
         * 等 Send 返回再记就已经晚了 —— 自己注入的中键会先走一遍改键，
         * 于是"侧键→中键、中键→R"会变成按侧键直接出 R。 */
        NoteInjected(vk);
        Send(input);
    }

    /// <summary>
    /// 只发鼠标键的"抬起"。
    ///
    /// 善后必须用这个（而不是裸 mouse_event）：抬起带上 <see cref="InjectionTag"/> 之后，
    /// 我们自己的钩子会按"注入"直接放行，不会被改键 / 层逻辑误当成用户按下的键吞掉。
    /// </summary>
    public static void MouseUp(int vk)
    {
        if (SenderForTest is { } spy) { spy(vk, true); return; }

        /* 滚轮没有抬起：拨一下就已经结束了。这里直接返回，不再补一条 HWHEEL，
         * 否则一次"发送滚轮"会真的滚两格。 */
        if (vk is VK.WheelLeft or VK.WheelRight) return;

        uint flag = vk switch
        {
            0x01 => MOUSEEVENTF_LEFTUP,
            0x02 => MOUSEEVENTF_RIGHTUP,
            0x04 => MOUSEEVENTF_MIDDLEUP,
            0x05 or 0x06 => MOUSEEVENTF_XUP,
            _ => 0,
        };
        if (flag == 0) return;

        var input = new INPUT
        {
            type = INPUT_MOUSE,
            U = new InputUnion
            {
                mi = new MOUSEINPUT
                {
                    dwFlags = flag,
                    mouseData = vk switch { 0x05 => 1u, 0x06 => 2u, _ => 0u },
                    dwExtraInfo = TagOf(SendLevel),
                },
            },
        };
        /* 记账必须早于 Send：低级钩子是在 SendInput **内部**同步回调的，
         * 等 Send 返回再记就已经晚了 —— 自己注入的中键会先走一遍改键，
         * 于是"侧键→中键、中键→R"会变成按侧键直接出 R。 */
        NoteInjected(vk);
        Send(input);
    }

    /// <summary>
    /// 按下 / 抬起一个"输入键" —— 键盘键与鼠标键统一入口。
    ///
    /// 改键既能把键盘键换成鼠标键（Caps → 左键），也能反过来（侧键 → Ctrl），
    /// 所以发送端不能再假设参数一定是键盘虚拟码。
    /// </summary>
    public static void Press(int vk, bool down)
    {
        if (vk is >= 0x01 and <= 0x06)
        {
            if (down) MouseDown(vk); else MouseUp(vk);
            return;
        }

        if (down) KeyDown(vk); else KeyUp(vk);
    }

    /// <summary>统一松手（善后路径用）。</summary>
    public static void ReleaseInput(int vk) => Press(vk, down: false);

    /// <summary>记一条"这个键刚被我们注入过"（回声识别用；鼠标键也要记）。</summary>
    private static void NoteInjected(int vk, bool force = false)
    {
        lock (InjectedGate)
        {
            long now = Environment.TickCount64;
            if (InjectedAt.Count > 128) InjectedAt.Clear();
            InjectedAt[vk] = now;

            /* 干跑（自检 / 渲染）根本没把事件发出去，也就不会有回声回来。
             * 这时候还记账的话，后面真正的按键会被当成"还没回来的回声"吞掉。 */
            if (DryRun && !force) return;

            if (!InjectedPending.TryGetValue(vk, out var q))
            {
                q = new Queue<long>();
                InjectedPending[vk] = q;
            }

            /* 超时没回来的注入不能留着 —— 否则用户真按一次会被当成回声吞掉。 */
            while (q.Count > 0 && now - q.Peek() > EchoWindowMs) q.Dequeue();
            q.Enqueue(now);
            while (q.Count > EchoPendingMax) q.Dequeue();
        }
    }

    /// <summary>自检用：干跑下也记一笔"待回声"，用来验证配对记账。</summary>
    internal static void NoteInjectedForTest(int vk) => NoteInjected(vk, force: true);

    /// <summary>相对移动鼠标（像素）。</summary>
    public static void MoveRelative(int dx, int dy)
    {
        var input = new INPUT
        {
            type = INPUT_MOUSE,
            U = new InputUnion
            {
                mi = new MOUSEINPUT { dx = dx, dy = dy, dwFlags = 0x0001 /*MOVE*/, dwExtraInfo = TagOf(SendLevel) },
            },
        };
        Send(input);
    }

    /// <summary>当前物理按键是否按下（用于判断用户是否仍按住修饰键）。</summary>
    public static bool IsPhysicallyDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;
}
