using System.Collections.Generic;
using InputPlus.Core;
using InputPlus.Core.Input;
using InputPlus.Core.Settings;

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
        Check("未启动的钩子拓扑名报「(未启动)」", hook.BackendName == "(未启动)", hook.BackendName);
        Check("非原生模式：泵判据中性为真（不参与判断）", hook.NativePumpAlive);
        CheckEqual("非原生模式：心跳停滞时间为 0", hook.NativePumpStalledMs, 0);
    }

    /// <summary>
    /// 旧钩子线程退出时**不许**改新一代的生命周期（P0，2026-12-16）。
    ///
    /// 现场机理：`Stop()` 的 `Join(3000)` 超时之后 `Start()` 照样会拉起下一条线程
    /// （不能"等不到就放弃安装"），于是"旧线程还在跑、新线程已经装好"是真实状态。
    /// 旧线程收尾时无条件写 `_running = false; _threadId = 0;` 等于**把新一代打死**：
    /// 新线程立刻退出、看门狗从此空转、`EnsureNativePump` 还报"已重建"，
    /// 而句柄非零、界面全绿、一个键都收不到，只能重启进程。
    /// 自检 9930 项全都测不到这一格 —— 它需要"跨两代线程"的时序。
    /// </summary>
    private static void TestHookRunGeneration()
    {
        /* 旧代退出：一个字都不许动。 */
        Check("钩子代次：旧线程（代 1）退出时不许清当前代（2）的生命周期",
            !KeyboardHook.ShouldClearLifecycle(1, 2));
        Check("钩子代次：旧线程（代 1）退出时不许清更后面的代（7）",
            !KeyboardHook.ShouldClearLifecycle(1, 7));

        /* 同代退出：必须清 —— 否则看门狗看到 `_running=true` + `_threadId!=0`
         * 会以为还有救，`PostThreadMessage(WM_APP_REARM)` 全打进空气。 */
        Check("钩子代次：当前代（2）自己退出时必须清", KeyboardHook.ShouldClearLifecycle(2, 2));
        Check("钩子代次：0/0（从没起过线程）视为同代，无害", KeyboardHook.ShouldClearLifecycle(0, 0));

        /* ★ 2026-12-16（TD-12）：只钉纯函数是不够的 —— v1.9.29 的 P0-4 正是
         * "判据对、但没接线"。TD-12 把三条拓扑的代次账本收成 <see cref="HookRunGeneration"/>
         * 一份，这里就在**那本真账**上跑两代出来，断言"旧代收尾一个字都不写"。
         * 不真装钩子：这一格要验的是"谁有资格写"，不是钩子链。 */
        var gen = new HookRunGeneration();
        int first = gen.Next();
        int second = gen.Next();
        Check("钩子代次账本：Next 单调递增", second > first);
        Check("钩子代次账本：旧代（1）已不是当前代", !gen.IsCurrent(first));
        Check("钩子代次账本：新代（2）就是当前代", gen.IsCurrent(second));

        bool oldWrote = false;
        Check("钩子代次账本：旧代收尾返回 false",
            !gen.ClearIfCurrent(first, () => oldWrote = true));
        Check("钩子代次账本：旧代收尾真的一个字都没写", !oldWrote);

        bool newWrote = false;
        Check("钩子代次账本：当前代收尾返回 true",
            gen.ClearIfCurrent(second, () => newWrote = true));
        Check("钩子代次账本：当前代收尾真的写了", newWrote);
    }

    /// <summary>
    /// v1.9.46：钩子线程退出**不许一律记成故障**。
    ///
    /// 现场：v1.9.45 的 app.log 里有 5 条
    /// `[ERROR] 钩子线程退出（_running=False）：从此不再收到任何按键`，
    /// 时间分别对得上 12-13 21:03、12-14 09:21 / 12:01 / 14:09 / 19:20 ——
    /// 全是"部署后重启"那一刻，程序是正常退出的。
    ///
    /// 根因：`PumpMessages` 的退出条件有三个（意愿归零 / 代次被换掉 / GetMessage 报错），
    /// 线程收尾那段却不看是哪一个，一律 `CoreLog.Error`。日志里最刺眼的那条是假的时候，
    /// 真出事（钩子泵真的死了）就没人再信它。
    ///
    /// 这一格钉的是"三种情形判据互不串味"，接线程体那段 switch 见
    /// <see cref="ManagedThreadBackend.KeyboardThreadBody"/>。
    /// </summary>
    private static void TestHookExitClassification()
    {
        CheckEqual("钩子退出：意愿归零（Stop/Uninstall）算正常退出",
            HookBackendBase.ClassifyHookExit(running: false, genCurrent: true), HookExitKind.Requested);
        CheckEqual("钩子退出：意愿已归零但代次也被换掉 —— 仍算正常退出（Stop 与重装撞在一起时就是这格）",
            HookBackendBase.ClassifyHookExit(running: false, genCurrent: false), HookExitKind.Requested);
        CheckEqual("钩子退出：意愿还在、但这一代已被接替 —— 旧线程让位，不是故障",
            HookBackendBase.ClassifyHookExit(running: true, genCurrent: false), HookExitKind.Superseded);
        CheckEqual("钩子退出：意愿还在、代次也还是自己 —— 这才是真的泵死了",
            HookBackendBase.ClassifyHookExit(running: true, genCurrent: true), HookExitKind.Crashed);

        /* 只有 Crashed 那一格才配 Error 级（线程体里就是这么接的）。
         * 这条钉子防的是"以后有人把判据简化成 if (running) again"。 */
        int errorWorthy = 0;
        foreach (bool running in new[] { true, false })
        {
            foreach (bool current in new[] { true, false })
            {
                if (HookBackendBase.ClassifyHookExit(running, current) == HookExitKind.Crashed) errorWorthy++;
            }
        }
        CheckEqual("钩子退出：四种组合里只有一格该记 ERROR（多一格就是又一次假故障）", errorWorthy, 1);
    }

    /// <summary>
    /// 物理修饰键位图：原生与托管两条拓扑**共用同一套位**（bit0=LCTRL … bit7=RWIN）。
    ///
    /// 为什么必须钉死：原生模式下 `IsPhysicalModifierDown` 读的是 iphook 的 `PHYS_MODS`
    /// （`iphook/src/lib.rs:375-382` 的位布局），托管模式下读 C# 自己那份。
    /// 两份布局一旦分叉，"Ctrl/Alt+滚轮放行""Shift+滚轮=横向"就会在两条路上
    /// 给出不同答案 —— 而这种不一致只在换机器 / 关掉 `CLP_NATIVE_HOOK` 时才复现。
    /// </summary>
    private static void TestPhysicalModifierBits()
    {
        const int VkShiftNeutral = 0x10, VkControlNeutral = 0x11;
        const int VkLShift = 0xA0, VkLControl = 0xA2, VkRControl = 0xA3;
        const int VkLWin = 0x5B, VkRWin = 0x5C;

        Check("修饰键位：0x10（LSHIFT）就是左 Shift", KeyboardHook.BitsDown(0x10, VkLShift));
        Check("修饰键位：0x20（RSHIFT）不是左 Shift", !KeyboardHook.BitsDown(0x20, VkLShift));
        Check("修饰键位：中立 VK_SHIFT 任一侧按下都算",
            KeyboardHook.BitsDown(0x10, VkShiftNeutral) && KeyboardHook.BitsDown(0x20, VkShiftNeutral));
        Check("修饰键位：中立 VK_CONTROL 任一侧按下都算",
            KeyboardHook.BitsDown(0x03, VkControlNeutral) && KeyboardHook.BitsDown(0x02, VkControlNeutral));
        /* 这一条是左右键分位的意义所在：以前三个 int 左右共用，
         * 右 Ctrl 按着也会让"左 Ctrl 按着"报 true。 */
        Check("修饰键位：只知道右 Ctrl 时左 Ctrl 必须报「没按着」",
            !KeyboardHook.BitsDown(0x02, VkLControl));
        Check("修饰键位：右 Ctrl 位就是右 Ctrl", KeyboardHook.BitsDown(0x02, VkRControl));
        Check("修饰键位：Win 左右各一位",
            KeyboardHook.BitsDown(0x40, VkLWin) && KeyboardHook.BitsDown(0x80, VkRWin)
            && !KeyboardHook.BitsDown(0x40, VkRWin));
        Check("修饰键位：非修饰键一律不认",
            KeyboardHook.ModMaskOf(0x41) == 0 && !KeyboardHook.BitsDown(0xFF, 0x41));
    }

    /// <summary>
    /// 吞键表对账（TD-12）。
    ///
    /// ## 这一组为什么必须存在
    ///
    /// 同一张「哪些键要吞」的表现在有三份副本：
    ///   ① <see cref="SwallowTable"/> 里的**期望值**（HotkeyEngine 按层/绑定算出来）；
    ///   ② <see cref="SwallowTable"/> 里的**已推值**（上一次真写进原生库的差分缓存）；
    ///   ③ iphook `SWALLOW_MODS[64]` 里真正生效的那一份。
    ///
    /// ② 与 ③ 一旦脱节，故障形态极其隐蔽：下一次全量推表会把那个 vk 当成
    /// 「已经对齐」而**跳过**，于是某个键永远不再被吞 —— 而界面、日志、自检全绿。
    /// 用户那侧的描述只有一句「层里这个键有时候能用有时候不能用」。
    ///
    /// 所以这里钉住四个入口，任何一个被改回去都会立刻红：
    ///   · 第一次推 N 条、第二次推 0 条（差分真的在算）；
    ///   · 退层时上一层的键必须写回**掩码 0**（不是不写 —— 不写就是「退层了键还没了」）；
    ///   · <see cref="SwallowTable.ResetPushed"/> 之后 256 个全要重写（这是原生
    ///     `iphook_swallow_clear` 之后唯一正确的状态）；
    ///   · 写失败绝不能先记账（先记后写 = 缓存说推了、原生没推）。
    ///
    /// 最后两条是**接线**断言：<see cref="NativeHook.SetSwallowMaskNow"/> 走真实入口，
    /// 证明它真的同时更新了期望值与已推值，而不是只改了一半。
    /// </summary>
    private static void TestSwallowTable()
    {
        const int VkA = 0x41;   // 层里绑了 A
        const int VkB = 0x42;   // 层里绑了 B
        const int VkC = 0x43;   // 层里没绑

        /* ── 1. 新表：0 条待写、总闸关 ── */
        var t = new SwallowTable();
        Check("吞键表：新表 0 条待写", t.PendingWrites().Count == 0);
        Check("吞键表：新表总闸是关的", !t.Enabled);
        Check("吞键表：新表漂移为 0", t.DriftCount == 0);

        /* ── 2. 首次填表：只为真正想要的 vk 记账 ── */
        var layer = new Dictionary<int, int> { [VkA] = 0xFFFF, [VkB] = 0x0002 };
        t.WantAll(layer);
        var pending = t.PendingWrites();
        Check("吞键表：第一次推表要写 2 条", pending.Count == 2);
        /* 升序是契约的一部分：调用方边写边 MarkPushed，顺序错了不会崩，
         * 但"第一条是哪个"就没法断言了，而且日志里的人肉比对会变得没意义。 */
        Check("吞键表：待写按 vk 升序", pending.Count == 2 && pending[0].Vk == VkA && pending[1].Vk == VkB);
        Check("吞键表：待写带上期望掩码",
            pending.Count == 2 && pending[0].Mask == 0xFFFF && pending[1].Mask == 0x0002);

        /* ── 3. 写完记账 → 再推 0 条（差分生效，不是每次全量重写） ── */
        foreach (var (vk, mask) in t.PendingWrites()) t.MarkPushed(vk, mask);
        Check("吞键表：写完再推是 0 条", t.PendingWrites().Count == 0);
        Check("吞键表：对账之后漂移为 0", t.DriftCount == 0);
        Check("吞键表：期望值留在表里（供诊断）",
            t.WantedMaskOf(VkA) == 0xFFFF && t.WantedMaskOf(VkB) == 0x0002);

        /* ── 4. 同一个层再推一次：还是 0 条（差分不是"每次都写"） ── */
        t.WantAll(layer);
        Check("吞键表：同一张表重复推是 0 条", t.PendingWrites().Count == 0);

        /* ── 5. 退层：上一层的键必须写回掩码 0 ── */
        /* 这条是「退出层了快捷键还没了」的直接护栏：只清期望值、不清原生表，
         * 原生那边会一直吞着 A。所以 A 必须出现在待写里，且掩码是 0。 */
        t.WantAll(new Dictionary<int, int> { [VkB] = 0x0002 });
        var retreat = t.PendingWrites();
        Check("吞键表：退层要写回 1 条（把 A 恢复成不吞）", retreat.Count == 1);
        Check("吞键表：退层写回的掩码是 0", retreat.Count == 1 && retreat[0].Vk == VkA && retreat[0].Mask == 0);
        Check("吞键表：退层后 B 不受影响", t.WantedMaskOf(VkB) == 0x0002);

        /* ── 6. 空表 / null：全部清零 ── */
        t.WantAll(null);
        Check("吞键表：null 表等于全不吞", t.WantedMaskOf(VkA) == 0 && t.WantedMaskOf(VkB) == 0);

        /* ── 7. 掩码截断 ── */
        /* 原生侧是 `uint mask`，但我们只认低 16 位（Ctrl/Shift/Alt/Win 各一位，
         * 见 iphook `SWALLOW_MODS`）。高位若漏下去，iphook 会把它当未知位忽略，
         * 缓存却记着"0x1FFFF 已推" —— 又是一次脱节。 */
        t.Want(VkC, 0x1FFFF);
        Check("吞键表：掩码高位被截断到 16 位", t.WantedMaskOf(VkC) == 0xFFFF);
        t.MarkPushed(VkC, 0x1FFFF);
        Check("吞键表：已推值同样截断", t.PushedMaskOf(VkC) == 0xFFFF);

        /* ── 8. vk 越界不抛 ── */
        int before = t.PendingWrites().Count;
        t.Want(-1, 0xFFFF);
        t.Want(256, 0xFFFF);
        t.Want(int.MinValue, 0xFFFF);
        t.MarkPushed(300, 0xFFFF);
        Check("吞键表：越界 vk 不抛也不记账", t.PendingWrites().Count == before);
        Check("吞键表：越界 vk 读出来是 0", t.WantedMaskOf(-1) == 0 && t.PushedMaskOf(256) == 0);

        /* ── 9. ResetPushed：认账全丢，下次全量重写 ── */
        /* 这是本类存在的**核心理由**。原生 `iphook_swallow_clear()` 之后原生表是空的，
         * 缓存若还留着"已对齐"，全量推表会一条都不写 —— 界面显示层已生效，实际一个键都不吞。
         * 所以这里必须断言"清完之后待写条数 = 期望值非零的 vk 个数"，而不是"0 条"。 */
        var full = new Dictionary<int, int> { [VkA] = 0xFFFF, [VkB] = 0x0001, [VkC] = 0x0004 };
        t.WantAll(full);
        foreach (var (vk, mask) in t.PendingWrites()) t.MarkPushed(vk, mask);
        t.SetEnabled(true);
        Check("吞键表：清账前 0 条待写", t.PendingWrites().Count == 0);
        t.ResetPushed();
        Check("吞键表：ResetPushed 连总闸一起关", !t.Enabled);
        Check("吞键表：ResetPushed 之后 3 个 vk 全要重写", t.PendingWrites().Count == 3);
        Check("吞键表：ResetPushed 不动期望值", t.WantedMaskOf(VkA) == 0xFFFF);
        Check("吞键表：ResetPushed 之后漂移数就是待写数", t.DriftCount == 3);

        /* 重写完 → 漂移归零（证明 MarkPushed 是真能消账的） */
        foreach (var (vk, mask) in t.PendingWrites()) t.MarkPushed(vk, mask);
        Check("吞键表：重写之后漂移归零", t.DriftCount == 0);

        /* ── 10. 只记账不写 = 漂移（诊断口径） ── */
        t.Want(VkA, 0x0002);
        Check("吞键表：期望改了但没写，漂移记 1", t.DriftCount == 1);
        t.MarkPushed(VkA, 0x0002);
        Check("吞键表：补写之后漂移归零", t.DriftCount == 0);

        /* ── 11. 接线：SetSwallowMaskNow 必须同时改期望值与已推值 ── */
        /* 走到真实入口（探针分支），断言的是"预装吞空格 / arm / disarm 这几条
         * 直写路径有没有把账记全"。只改一半的话，下一次全量推表会重复写一遍
         * （无害但日志对不上），或者更糟：以为对齐了而漏写。 */
        var seen = new List<(int Vk, int Mask)>();
        Action<int, int> spy = (vk, mask) => seen.Add((vk, mask));
        NativeHook.SwallowMaskWriterForTest = spy;
        try
        {
            const int VkSpace = 0x20;
            bool ok = NativeHook.SetSwallowMaskNow(VkSpace, 0xFFFF);
            Check("吞键表接线：直写返回成功", ok);
            Check("吞键表接线：直写真的落到了探针",
                seen.Count == 1 && seen[0].Vk == VkSpace && seen[0].Mask == 0xFFFF);
            Check("吞键表接线：直写同时更新了期望值",
                NativeHook.SwallowWantedMaskOf(VkSpace) == 0xFFFF);
            Check("吞键表接线：直写同时更新了已推值",
                NativeHook.SwallowPushedMaskOf(VkSpace) == 0xFFFF);

            /* 关掉（写 0）也要记账 —— 否则下次推表会把"已经关过了"再写一遍，
             * 更麻烦的是 disarm 之后的那次全量推表会以为它还开着。 */
            seen.Clear();
            _ = NativeHook.SetSwallowMaskNow(VkSpace, 0);
            Check("吞键表接线：写 0 同样落到探针并记两笔",
                seen.Count == 1 && seen[0].Mask == 0
                && NativeHook.SwallowWantedMaskOf(VkSpace) == 0
                && NativeHook.SwallowPushedMaskOf(VkSpace) == 0);
        }
        finally
        {
            NativeHook.SwallowMaskWriterForTest = null;
        }
    }

    /// <summary>
    /// F09：钩子热路径（鼠标回调 GC 采样摊销 / 触发键指纹无分配 / 一次事件只算一次 IsTrigger）。
    ///
    /// 旧实现在**每一条鼠标消息**入口读一次 `GC.GetTotalPauseDuration()`（QCall），
    /// 鼠标移动一秒上千次时"十几纳秒可以忽略"的键盘论证不成立；
    /// `TriggerStamp` 每次按键都要 `new StringBuilder` + `ToString` + LINQ；
    /// `OnKeyEventCoreInner` 里 `IsTrigger` 一次事件被调两次。
    /// 这一组把三个纯判据 + 触发键缓存的失配条件 + 真实 SimulateKey 入口的调用次数一起钉住。
    /// </summary>
    private static void TestHookHotPath()
    {
        // ---- 1~9：GC 采样摊销与归因纯判据 ----
        Check("GC 采样摊销：刚采过不重复采",
            !KeyboardHook.ShouldRefreshGcMark(1000, 1000) && !KeyboardHook.ShouldRefreshGcMark(1049, 1000));
        Check("GC 采样摊销：满 50ms 才再采", KeyboardHook.ShouldRefreshGcMark(1050, 1000));

        {
            long mark = 0;
            int n = 0;
            for (int i = 0; i < 1000; i++)
                if (KeyboardHook.ShouldRefreshGcMark(5000, mark)) { n++; mark = 5000; }
            CheckEqual("GC 采样摊销：同一时刻连来 1000 个事件只采 1 次（模拟）", n, 1);
        }

        Check("GC 差值夹取：负增量当 0", KeyboardHook.ClampGcDelta(10, 12, 40) == 0);
        Check("GC 差值夹取：超过窗口只算窗口", KeyboardHook.ClampGcDelta(100, 0, 40) == 40);
        Check("GC 差值夹取：窗口内原样返回", KeyboardHook.ClampGcDelta(30, 10, 40) == 20);
        Check("GC 归因：占大头算 GC", KeyboardHook.IsGcAttributed(40, 30));
        Check("GC 归因：零头不算 GC", !KeyboardHook.IsGcAttributed(40, 10));
        Check("GC 归因：刚好 60% 算 GC（边界与原实现一致）", KeyboardHook.IsGcAttributed(50, 30));

        // ---- 10~15：触发键缓存（(Enabled, Key 引用) 快照）----
        var s = DefaultSettings.Create();
        s.Triggers.Clear();
        s.Triggers.Add(new TriggerKey
        {
            Key = "f5",
            LayerId = 1,
            HoldMs = 3000,
            TapAction = "doNothing",
            Enabled = true,
        });
        var queue = new ActionQueue();
        using (var engine = new HotkeyEngine(queue, () => s, (_, _) => true))
        {
            var first = engine.TriggerMatchListForTest(s);
            var second = engine.TriggerMatchListForTest(s);
            Check("触发键缓存：配置不变复用同一实例", ReferenceEquals(first, second));

            /* 改 Key：F6 = 0x75（设计稿写的 0x76 是 F7，按实际 VK 表取 0x75） */
            s.Triggers[0].Key = "f6";
            var rebuilt = engine.TriggerMatchListForTest(s);
            Check("触发键缓存：改 Key 后重建（旧键不再算触发）",
                !ReferenceEquals(first, rebuilt)
                && !engine.IsTriggerForTest(s, 0x74) && engine.IsTriggerForTest(s, 0x75));

            s.Triggers[0].Enabled = false;
            Check("触发键缓存：只改 Enabled 也重建", !engine.IsTriggerForTest(s, 0x75));

            s.Triggers[0].Enabled = true;
            s.Triggers.Add(new TriggerKey { Key = "f7", Enabled = true });
            Check("触发键缓存：增/删条目重建",
                engine.IsTriggerForTest(s, 0x76));
            s.Triggers.Clear();
            Check("触发键缓存：清空后全 false", !engine.IsTriggerForTest(s, 0x76));

            // 14：Combo 写法仍按主键匹配（老配置不失效）
            s.Triggers.Add(new TriggerKey { Key = "caps_ctrl_k", Enabled = true });
            Check("触发键缓存：Combo 写法仍按主键匹配（老配置不失效）",
                engine.IsTriggerForTest(s, 0x4B));

            // 15：修饰键等价（SameKey 语义保留）
            s.Triggers.Clear();
            s.Triggers.Add(new TriggerKey { Key = "ralt", Enabled = true });
            Check("触发键缓存：修饰键等价（SameKey 语义保留）",
                engine.IsTriggerForTest(s, 0x12) && engine.IsTriggerForTest(s, 0xA5)
                && !engine.IsTriggerForTest(s, 0xA4));
        }
        queue.Dispose();

        // ---- 16~19：一次按键事件只算一次 IsTrigger + 零分配 ----
        var s2 = DefaultSettings.Create();
        s2.Triggers.Clear();
        s2.Triggers.Add(new TriggerKey
        {
            Key = "f5",
            LayerId = 1,
            HoldMs = 3000,
            TapAction = "doNothing",
            Enabled = true,
        });
        var queue2 = new ActionQueue();
        using (var engine = new HotkeyEngine(queue2, () => s2, (_, _) => true))
        {
            /* 16：非触发键（F8 = 0x77）按下 → IsTrigger 恰好求值 1 次 */
            int b = engine.TriggerEvalCountForTest;
            engine.SimulateKey(0x77, true);
            CheckEqual("同一按键事件只算一次 IsTrigger（非触发键，按下）",
                1, engine.TriggerEvalCountForTest - b);
            engine.SimulateKey(0x77, false);

            /* 17：触发键（F5 = 0x74）按下 → 同样只算 1 次 */
            b = engine.TriggerEvalCountForTest;
            engine.SimulateKey(0x74, true);
            CheckEqual("同一按键事件只算一次 IsTrigger（触发键，按下）",
                1, engine.TriggerEvalCountForTest - b);
            engine.SimulateKey(0x74, false);

            /* 18：IsTrigger 1000 次零分配（先预热让缓存建好） */
            for (int i = 0; i < 50; i++)
            {
                engine.IsTriggerForTest(s2, 0x74);
                engine.IsTriggerForTest(s2, 0x30);
            }
            long a0 = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; i++)
            {
                engine.IsTriggerForTest(s2, 0x74);
                engine.IsTriggerForTest(s2, 0x30);
            }
            long alloc = GC.GetAllocatedBytesForCurrentThread() - a0;
            CheckEqual("IsTrigger 1000 次零分配", 0L, alloc);

            /* 19：改配置后第一次求值允许分配、之后不再分配 */
            s2.Triggers[0].Key = "f6";
            engine.IsTriggerForTest(s2, 0x75);       // 这一次重建（允许分配）
            long a1 = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; i++)
            {
                engine.IsTriggerForTest(s2, 0x75);
                engine.IsTriggerForTest(s2, 0x30);
            }
            CheckEqual("改配置后第一次求值允许分配、之后不再分配",
                0L, GC.GetAllocatedBytesForCurrentThread() - a1);
        }
        queue2.Dispose();

        // ---- 20：对外探针属性没被删 ----
        using (var hook = new KeyboardHook())
        {
            Check("鼠标回调入口仍在（探针属性还在）",
                hook.MaxMouseCallbackCostMs >= 0 && hook.MouseCallbackStuckMs == 0 && hook.MouseStuckMsg == 0);
        }
    }
}
