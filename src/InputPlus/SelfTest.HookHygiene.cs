using InputPlus.Core.Input;

namespace InputPlus;

/// <summary>
/// 「钩子静默」的判据与自愈额度的回归护栏（纯函数，逐格钉住）。
///
/// ## 这一组为什么必须存在
///
/// 2026-12-13 16:06:58–16:08:18 的明文日志证明了一件反直觉的事：
///
/// ```
/// 宏录制开始：钩子=正常，泵=正常，钩子响应=正常（原生累计收到=10，钩子累计收到=10）
/// 泵心跳 268 → 349 → 487                      ← 约 9.8 拍/秒，泵是好的
/// 系统已把键盘钩子摘掉（卸载 1404）             ← 全库 0 条
/// 键盘"回调耗时"WARN                          ← 零条（不是我们回调太慢）
/// ```
///
/// 结论是「**句柄在、投递停**」——钩子链上一直是好的，是系统侧不再往里投递
/// （多半是安全软件 / 链上更前面的钩子拦了）。而当时：
///   · `Ping` 在原生模式下只问 `NativeHook.IsActive`，句柄在就报"正常" → **假绿**
///     （用户在"钩子响应=正常"之后一个键都收不到）；
///   · 所有日志一律写"判定钩子被系统摘掉" → 照着这句话去查/去修，方向全错；
///   · 重装额度是"一辈子两次" → 用完永久放弃，而且放弃之后连"录制中挂起"都不置，
///     `AppHost.cs` 里"录制结束补做"永远不触发。
///
/// 这一组把三件事钉死：额度按时间窗复位、**录制优先于额度**、静默必须分类。
/// 后来的人若把 <see cref="HookHealPolicy.Decide"/> 的顺序或
/// <see cref="HookSilenceVerdict.Judge"/> 的格改回去，这里会立刻红。
/// </summary>
public static partial class SelfTest
{
    /// <summary>10 分钟（与 <see cref="HookHealPolicy.BudgetWindowMs"/> 同义，用例里写给人看）。</summary>
    private const int HygieneWindowMs = 10 * 60_000;

    /// <summary>
    /// 额度时间窗 + 决策顺序 + 静默分类 + `Ping` 的阈值 + Raw 按键归因。
    /// </summary>
    private static void TestHookHygiene()
    {
        TestHealBudgetWindow();
        TestHealDecisionOrder();
        TestHealGiveUpTip();
        TestHookSilenceVerdict();
        TestHookTrafficAttribution();
        TestPingThreshold();
    }

    /// <summary>
    /// `HookHealPolicy.TryResetBudget`：额度是「每 10 分钟两次」，**不是一辈子两次**。
    /// </summary>
    private static void TestHealBudgetWindow()
    {
        CheckEqual("额度上限是 2", HookHealPolicy.MaxHeals, 2);
        CheckEqual("额度窗口是 10 分钟", HookHealPolicy.BudgetWindowMs, HygieneWindowMs);

        /* 首次调用只记起点，不算一次复位（否则第一轮就会多打一条"已重置"日志）。 */
        int heals = HookHealPolicy.MaxHeals;
        long windowStart = 0;
        bool first = HookHealPolicy.TryResetBudget(ref heals, ref windowStart, 1_000_000);
        Check("首次调用不重置", !first);
        CheckEqual("首次调用记下起点", windowStart, 1_000_000L);
        CheckEqual("首次调用不动已用额度", heals, HookHealPolicy.MaxHeals);

        /* 9 分钟：还没跨窗 → 不重置。 */
        Check("9 分钟不重置",
            !HookHealPolicy.TryResetBudget(ref heals, ref windowStart, 1_000_000 + 9 * 60_000));
        CheckEqual("9 分钟时额度没被清零", heals, HookHealPolicy.MaxHeals);

        /* 正好 10 分钟：边界上**仍然不重置**（"超过"才算跨窗，避免窗口边缘抖成循环）。 */
        Check("正好 10 分钟（边界）不重置",
            !HookHealPolicy.TryResetBudget(ref heals, ref windowStart, 1_000_000 + HygieneWindowMs));

        /* 11 分钟：跨窗 → 重置。 */
        bool reset = HookHealPolicy.TryResetBudget(ref heals, ref windowStart, 1_000_000 + 11 * 60_000);
        Check("11 分钟重置", reset);
        CheckEqual("重置后额度归零", heals, 0);
        CheckEqual("重置后起点前移到现在", windowStart, 1_000_000L + 11 * 60_000);
        CheckEqual("重置不改上限", HookHealPolicy.MaxHeals, 2);

        /* 重置之后又是一个完整的两格额度（这是"不再永久放弃"的可执行证据）。 */
        Check("重置后还能重装（第 1 次）",
            HookHealPolicy.Decide(recording: false, heals: 0) == HealDecision.Retry);
        Check("重置后还能重装（第 2 次）",
            HookHealPolicy.Decide(recording: false, heals: 1) == HealDecision.Retry);
        Check("本窗口两次用完才放弃",
            HookHealPolicy.Decide(recording: false, heals: 2) == HealDecision.GiveUpNotify);
    }

    /// <summary>
    /// `HookHealPolicy.Decide` 的完整真值表 —— 重点是**录制优先于额度**。
    ///
    /// 最后那条 `<c>recording: true, heals: 2</c>` 就是顺序 bug 的回归护栏：
    /// 旧代码里 `_hookHeals >= 2` 的早退排在"录制中 → 置 pending"之前，
    /// 额度用完后录制期间连挂起都不置，"录制结束补做"永远不触发。
    /// </summary>
    private static void TestHealDecisionOrder()
    {
        /* 没在录制、还有额度 → 重装。 */
        Check("决策：未录制 + 0 次 → 重装", HookHealPolicy.Decide(false, 0) == HealDecision.Retry);
        Check("决策：未录制 + 1 次 → 重装", HookHealPolicy.Decide(false, 1) == HealDecision.Retry);

        /* 没在录制、额度用完 → 放弃（但要说一次降级范围）。 */
        Check("决策：未录制 + 2 次 → 放弃并提示",
            HookHealPolicy.Decide(false, 2) == HealDecision.GiveUpNotify);
        Check("决策：未录制 + 3 次（防御）→ 放弃并提示",
            HookHealPolicy.Decide(false, 3) == HealDecision.GiveUpNotify);

        /* 在录制、还有额度 → 仍然只挂起（录制期间绝不重装，1.9.18 的既定规矩）。 */
        Check("决策：录制中 + 0 次 → 挂起到录制结束",
            HookHealPolicy.Decide(true, 0) == HealDecision.DeferUntilRecordingEnds);
        Check("决策：录制中 + 1 次 → 挂起到录制结束",
            HookHealPolicy.Decide(true, 1) == HealDecision.DeferUntilRecordingEnds);

        /* ★ 顺序护栏：额度用完 + 录制中，必须**仍然是挂起**，不是放弃。 */
        Check("决策：录制中 + 额度已用完 → 仍要挂起（顺序不变量）",
            HookHealPolicy.Decide(true, 2) == HealDecision.DeferUntilRecordingEnds);
        Check("决策：录制中 + 额度早已用完 → 仍要挂起",
            HookHealPolicy.Decide(true, 9) == HealDecision.DeferUntilRecordingEnds);
    }

    /// <summary>
    /// `GiveUpTipMentionsSelfRestart`：额度用完后，"以普通权限重启"这句话该不该提。
    ///
    /// 为什么值得单独钉：旧代码靠"管理员才提示、普通权限静默 return"实现这个差异，
    /// 结果普通用户永远看不到"钩子反复漏键"这件事。现在两种身份都提示，
    /// 只有管理员那侧多一条降权重启的出口。
    /// </summary>
    private static void TestHealGiveUpTip()
    {
        Check("提示：管理员 + 还没提示过 → 提「以普通权限重启」",
            HookHealPolicy.GiveUpTipMentionsSelfRestart(elevated: true, selfRestartTried: false));
        Check("提示：管理员 + 已经提过 → 不再提（避免每 3 秒唠叨）",
            !HookHealPolicy.GiveUpTipMentionsSelfRestart(elevated: true, selfRestartTried: true));
        Check("提示：普通权限 → 不提降权重启（他本来就不是管理员）",
            !HookHealPolicy.GiveUpTipMentionsSelfRestart(elevated: false, selfRestartTried: false));
    }

    /// <summary>
    /// `HookSilenceVerdict.Judge` 的判决表（五格）—— "被摘"和"不投递"必须分开。
    /// </summary>
    private static void TestHookSilenceVerdict()
    {
        CheckEqual("阈值：心跳停滞判据是 1000ms", HookSilenceVerdict.PumpStallLimitMs, 1000L);

        /* ① 句柄不在链上 → HandleGone（被摘或安装失败）。 */
        Check("静默：句柄不在 → 句柄失效",
            HookSilenceVerdict.Judge(installed: false, active: false, pumpAlive: true,
                                     pumpStalledMs: 0, rawPhysicalInWindow: 30) == HookSilenceKind.HandleGone);
        /* 句柄非零但原生库说"没在跑"（IsActive=false）同样是句柄失效 —— 这一格最容易漏。 */
        Check("静默：句柄在但钩子不可用（IsActive=false）→ 句柄失效",
            HookSilenceVerdict.Judge(installed: true, active: false, pumpAlive: true,
                                     pumpStalledMs: 0, rawPhysicalInWindow: 30) == HookSilenceKind.HandleGone);

        /* ② 句柄在、泵线程已退出 → PumpExited（只重建泵，不重装钩子）。 */
        Check("静默：句柄在 + 泵线程已退出 → 泵退出",
            HookSilenceVerdict.Judge(installed: true, active: true, pumpAlive: false,
                                     pumpStalledMs: 5_000, rawPhysicalInWindow: 30) == HookSilenceKind.PumpExited);

        /* ③ 句柄在、泵活着但心跳停了 → PumpStalled（只报，不重建）。 */
        Check("静默：句柄在 + 心跳停了 → 泵卡住",
            HookSilenceVerdict.Judge(installed: true, active: true, pumpAlive: true,
                                     pumpStalledMs: HookSilenceVerdict.PumpStallLimitMs + 1,
                                     rawPhysicalInWindow: 30) == HookSilenceKind.PumpStalled);
        Check("静默：心跳正好在阈值上仍算正常（不算卡住）",
            HookSilenceVerdict.Judge(installed: true, active: true, pumpAlive: true,
                                     pumpStalledMs: HookSilenceVerdict.PumpStallLimitMs,
                                     rawPhysicalInWindow: 30) == HookSilenceKind.SilentWhileInstalled);

        /* ④ ★ 这次的那一格：句柄在、泵活着、心跳正常，而 Raw Input 收到了物理按键
         *    → 系统停止投递（不是被摘）。所有旧文案都把这一格说成"被系统摘掉"。 */
        Check("静默：句柄在 + 泵正常 + Raw 有物理键 → 在链上但不投递",
            HookSilenceVerdict.Judge(installed: true, active: true, pumpAlive: true,
                                     pumpStalledMs: 100, rawPhysicalInWindow: 30)
            == HookSilenceKind.SilentWhileInstalled);

        /* ⑤ 其它：没人按键，无从判断。 */
        Check("静默：一切正常但窗口内没键 → 不判定",
            HookSilenceVerdict.Judge(installed: true, active: true, pumpAlive: true,
                                     pumpStalledMs: 100, rawPhysicalInWindow: 0) == HookSilenceKind.Ok);
        Check("静默：泵还没跑过第一轮（-1）且没键 → 不判定",
            HookSilenceVerdict.Judge(installed: true, active: true, pumpAlive: true,
                                     pumpStalledMs: -1, rawPhysicalInWindow: 0) == HookSilenceKind.Ok);

        /* 文案：当年那句"判定钩子被系统摘掉"必须彻底消失，
         * 而"在链上但不投递"必须带上判断依据（Raw 收到多少），"被摘"必须提到 1404。 */
        string silent = HookSilenceVerdict.Describe(HookSilenceKind.SilentWhileInstalled, 30, 0);
        Check("文案：在链上但不投递要说清「不是被摘」",
            silent.Contains("不是被摘"), silent);
        Check("文案：在链上但不投递要带判断依据（Raw 物理键数）",
            silent.Contains("30"), silent);
        Check("文案：在链上但不投递要说清降级范围",
            silent.Contains("吞键") && silent.Contains("热键"), silent);

        string gone = HookSilenceVerdict.Describe(HookSilenceKind.HandleGone, 30, 0);
        Check("文案：句柄失效要提到 1404 才能确认被摘", gone.Contains("1404"), gone);
        Check("文案：句柄失效不再写成「判定钩子被系统摘掉」",
            !gone.Contains("判定钩子被系统摘掉"), gone);

        string stalled = HookSilenceVerdict.Describe(HookSilenceKind.PumpStalled, 30, 4321);
        Check("文案：泵卡住要带上停了多久", stalled.Contains("4321"), stalled);
    }

    /// <summary>
    /// `HookTrafficAttribution` 的两条判据：Raw 按键怎么归因、自家窗口前台时静默算不算证据。
    ///
    /// 为什么必须钉住（2026-12-14 11:13:32~11:13:59 的现场）：
    /// 用户在 InputPlus 自己的窗口里打字，程序是管理员权限，而低级钩子下沉在
    /// medium IL 的 `--hookhost` 子进程里 —— UIPI 不把投递给高完整性级别窗口的输入
    /// 送进低 IL 进程的钩子，所以 `hookΔ = 0` / `rawΔ = 25` 是**正常**状态。
    /// 两条看护路径（`CheckHookTraffic` / `ProbeHookOnce`）拿未扣除的 Raw 增量当证据，
    /// 把同一批键判成"钩子被系统摘掉"：写 WARN、弹提示、消耗重装额度、补喂，
    /// `rearms` 从 128 涨到 364 —— 钩子链被反复空窗重装。
    ///
    /// 这几格守的就是"扣干净、不许扣成负数、自家窗口前台时静默不算证据"。
    /// 谁把 `Attributable` 的钳法或 `SilenceIsConclusive` 的极性改回去，这里立刻红。
    /// </summary>
    private static void TestHookTrafficAttribution()
    {
        /* ① 全打在自家窗口：一颗都不许算证据（否则 6 颗就够触发一次重装判定）。 */
        CheckEqual("钩子静默：Raw 5 颗全打在自家窗口 → 可归因 0 颗",
            HookTrafficAttribution.Attributable(rawDelta: 5, ownWindowDelta: 5), 0L);

        /* ② 自家窗口一颗都没收到：全部算证据（真被摘掉时正是这一格）。 */
        CheckEqual("钩子静默：Raw 5 颗、自家窗口 0 颗 → 5 颗全算证据",
            HookTrafficAttribution.Attributable(rawDelta: 5, ownWindowDelta: 0), 5L);

        /* ③ 混合：前台在自家窗口与别的程序之间切换，只算别处那几颗。 */
        CheckEqual("钩子静默：Raw 5 颗、自家窗口 3 颗 → 可归因 2 颗",
            HookTrafficAttribution.Attributable(rawDelta: 5, ownWindowDelta: 3), 2L);

        /* ④ 前台切换的瞬间两个增量来自不同时刻（own 可能比 raw 还大）：
         *    必须钳到 0。一旦返回负数，`_rawSinceHook` 会被扣成负值，
         *    判据（`< 6`、`== 0`）永远不成立 → 真被摘掉的钩子反而再也发现不了。 */
        CheckEqual("钩子静默：自家窗口比 Raw 还多（前台切换瞬间）→ 钳到 0，不出负数",
            HookTrafficAttribution.Attributable(rawDelta: 3, ownWindowDelta: 5), 0L);

        /* ⑤ 计数器回绕 / 被重置：负数一分都不能算（这是唯一的"脏数据"入口）。 */
        CheckEqual("钩子静默：增量为负（计数器回绕/重置）→ 钳到 0",
            HookTrafficAttribution.Attributable(rawDelta: -4, ownWindowDelta: 2)
            + HookTrafficAttribution.Attributable(rawDelta: 6, ownWindowDelta: -1), 0L);

        /* ⑥⑦ 探针的护栏极性：提权时自家窗口前台 = 钩子 0 颗是预期状态，不是证据；
         *      在别人的程序里打字，钩子 0 颗照样是有力的证据（真被摘那一格）。 */
        Check("探针：前台是自家窗口 → 0 颗钩子事件不构成证据",
            !HookTrafficAttribution.SilenceIsConclusive(ownWindowForeground: true));
        Check("探针：前台是别人 → 0 颗钩子事件照样是证据",
            HookTrafficAttribution.SilenceIsConclusive(ownWindowForeground: false));
    }

    /// <summary>
    /// `Ping` 的语义：原生模式下必须**同时**满足"句柄在 + 泵活着 + 心跳没停"。
    ///
    /// 为什么这里只断言常量区间、不去真装钩子：这一格要造出"句柄在、投递停"
    /// 需要真实钩子 + 外部抑制（安全软件），自检里造不出来 —— 硬造出来的
    /// 只会是又一个假绿（自检装钩子失败时的表现和"被摘"一模一样）。
    /// 所以这里守两件能守的事：
    ///   1. 阈值本身就是 1 秒级（`PumpStallLimitMs <= 1000`）—— 现场健康节奏是
    ///      100ms 一拍，10 倍余量足够区分"一次 GC 停顿"和"泵真的停了"；
    ///   2. 未启动的实例 `Ping` 必须为 false（不能因为"模式没设上"就报正常）。
    /// </summary>
    private static void TestPingThreshold()
    {
        Check("探活阈值是 1 秒级（<= 1000ms）", HookSilenceVerdict.PumpStallLimitMs <= 1000,
            $"实际 {HookSilenceVerdict.PumpStallLimitMs}ms");

        /* 未启动：非原生模式下 IsRunning=false → 必须如实说"没响应"。
         * 这条防的是"模式一改就报正常"这类假绿（Ping 原生分支以前就是这个毛病）。 */
        using var hook = new KeyboardHook();
        Check("未启动的钩子探活必须是 false", !hook.Ping(50));
        Check("非原生模式：泵判据中性为真（不参与判断）", hook.NativePumpAlive);
        CheckEqual("非原生模式：心跳停滞时间为 0", hook.NativePumpStalledMs, 0);
    }
}
