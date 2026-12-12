using InputPlus.Core.Input;
using InputPlus.Core.Settings;
using InputPlus.UI;

namespace InputPlus;

/// <summary>
/// 「钩子在谁手里」的判据（2026-12-03：Qbar 里别名完全没反应）。
///
/// ## 这一组为什么必须存在
///
/// 现场（用户日志 19:19:57 → 19:20:06）：Qbar 打开后开始打 `;ipdv`，
/// 低级键盘钩子**静默失联**（`installed=True`、事件数一动不动），
/// 而 Raw Input 把那 53 个按键全收到了。引擎却一个键都没看见 ——
/// 因为提权模式下钩子留在**本进程**、宿主只是中继，旧代码用
/// `_hookHostReady` 当"本进程没有钩子"的判据，把 Raw Input 兜底整条关掉了，
/// 又把 REHOOK 发给不装钩子的中继宿主。
///
/// 结果就是：缓冲区从来没累积、`[片段]` 一条日志都没有、屏幕上也不删字。
/// 这不是匹配器/焦点判据的问题，而是**引擎压根没收到键**。
///
/// 这里钉住三格判据（纯函数）：谁持有钩子 → 该不该喂 Raw Input / 该让谁重装。
/// </summary>
public static partial class SelfTest
{
    /// <summary>
    /// `HostOwnsHookFor` 的三格真值表 + 「全局别名不受本进程前台影响」。
    /// </summary>
    private static void TestHookHostGate()
    {
        /* ① 提权/中继：宿主 READY、钩子没交出去（还在本进程）。 */
        Check("钩子归属：中继宿主（READY + 钩子在本进程）→ 宿主没持有",
            !AppHost.HostOwnsHookFor(hostReady: true, hookDelegatedToHost: false));
        Check("钩子归属：中继宿主 → Raw Input 必须继续喂引擎（兜底不能关）",
            !AppHost.HostOwnsHookFor(true, false), "这就是 Qbar 里引擎收不到键的那一格");

        /* ② 普通用户的宿主模式：钩子真的交给宿主了。 */
        Check("钩子归属：宿主持有（READY + 已交出）→ true",
            AppHost.HostOwnsHookFor(hostReady: true, hookDelegatedToHost: true));
        Check("钩子归属：宿主持有 → 本进程不该再喂 Raw Input（会双触发）",
            AppHost.HostOwnsHookFor(true, true));

        /* ③ 宿主没起来：本进程自己装钩子。 */
        Check("钩子归属：宿主没就绪 → 不算宿主持有",
            !AppHost.HostOwnsHookFor(hostReady: false, hookDelegatedToHost: false));
        Check("钩子归属：宿主没就绪 → 本进程喂 Raw Input",
            !AppHost.HostOwnsHookFor(false, false));

        /* ④ 「前台是本程序」不能拦住全局别名。
         *
         * Qbar 是 WPF 单 HWND，`ForegroundProcess` 会变成 inputplus.exe；
         * 代码里**没有**"前台是自己就跳过片段"的分支，这里把这条事实钉住，
         * 防止以后有人为了修 Qbar 又加回一条"自己进程不展开"的判据。 */
        var list = new List<Snippet> { new() { Trigger = ";ipdv", Text = "内容", Apps = "" } };
        var hitSelf = SnippetMatcher.MatchSpan(list, ";ipdv", "inputplus.exe");
        Check("片段：前台是本程序时全局别名仍然命中", hitSelf != null);
        CheckEqual("片段：命中时删除数仍等于触发词长度",
            hitSelf?.ConsumedLength ?? -1, 5);
        Check("片段：只在本程序展开（Apps=inputplus）也允许",
            SnippetMatcher.MatchSpan(
                new List<Snippet> { new() { Trigger = ";ipdv", Text = "x", Apps = "inputplus" } },
                ";ipdv", "inputplus.exe") != null);
    }

    /// <summary>
    /// 补喂的**有界 + 幂等**判据（纯函数，真起钩子会假绿，这里只钉记账）。
    ///
    /// 这条比补喂本身重要：补喂写错一次，用户就会看到"打了 3 个字、屏幕上出现 6 个"。
    /// 四条规矩：
    ///   ① 同一颗物理键（单调 Seq）**永远**只补一次；
    ///   ② 钩子正常（没有候选）时补喂必须是 0；
    ///   ③ 一次最多 32 颗、只补最近 3 秒，丢弃数要能报出来；
    ///   ④ 一场最多补 2 次；重装钩子两次之间至少 30 秒。
    /// </summary>
    private static void TestRawReplayPolicy()
    {
        long now = 10_000_000;

        /* ① 钩子正常工作（候选为空）→ 一颗都不补。 */
        var none = RawReplayPolicy.Plan(Array.Empty<RawReplayPolicy.PendingKey>(), 0, now, 0);
        CheckEqual("补喂：钩子正常时补 0 颗", none.Keys.Count, 0);
        CheckEqual("补喂：钩子正常时不丢弃", none.Dropped, 0);

        /* ② 同一颗键只补一次：补完把 ThroughSeq 记账，再问一次必须是 0。 */
        var three = new List<RawReplayPolicy.PendingKey>
        {
            new(';', true, 1, now), new(';', false, 2, now),
            new('I', true, 3, now),
        };
        var first = RawReplayPolicy.Plan(three, 0, now, 0);
        CheckEqual("补喂：三颗键按原顺序补", first.Keys.Count, 3);
        CheckEqual("补喂：顺序保持（; → I）", first.Keys[2].Vk, (int)'I');
        CheckEqual("补喂：记账记到最后序号", first.ThroughSeq, 3);
        var again = RawReplayPolicy.Plan(three, first.ThroughSeq, now, 1);
        CheckEqual("补喂：同一批键第二次一颗都不补（不会重复输入）", again.Keys.Count, 0);

        /* ③ 有界：100 颗只补最后 32 颗，其余算丢弃，且记账仍到最后。 */
        var many = new List<RawReplayPolicy.PendingKey>();
        for (int i = 1; i <= 100; i++) many.Add(new RawReplayPolicy.PendingKey(0x41, true, i, now));
        var capped = RawReplayPolicy.Plan(many, 0, now, 0);
        CheckEqual("补喂：一次最多补 32 颗", capped.Keys.Count, RawReplayPolicy.MaxKeysPerReplay);
        CheckEqual("补喂：丢弃数 = 100 - 32", capped.Dropped, 68);
        CheckEqual("补喂：记账记到最后一颗（丢弃的也不许再补）", capped.ThroughSeq, 100);
        var afterCap = RawReplayPolicy.Plan(many, capped.ThroughSeq, now, 1);
        CheckEqual("补喂：被丢弃的旧键不会再被捞回来", afterCap.Keys.Count, 0);

        /* ④ 时间窗：超过 3 秒的键不补（补了只会多出旧动作）。 */
        var stale = new List<RawReplayPolicy.PendingKey>
        {
            new('A', true, 1, now - RawReplayPolicy.ReplayWindowMs - 1),
            new('B', true, 2, now),
        };
        var fresh = RawReplayPolicy.Plan(stale, 0, now, 0);
        CheckEqual("补喂：超出时间窗的旧键被丢掉", fresh.Keys.Count, 1);
        CheckEqual("补喂：留下的那一颗是新的", fresh.Keys[0].Vk, (int)'B');
        CheckEqual("补喂：旧键计入丢弃", fresh.Dropped, 1);

        /* ⑤ 每场次数上限：第 3 次一律不补（只保留实时 Raw 兜底）。 */
        var over = RawReplayPolicy.Plan(three, 0, now, RawReplayPolicy.MaxReplaysPerSession);
        CheckEqual("补喂：本场次数用完 → 一颗都不补", over.Keys.Count, 0);
        CheckEqual("补喂：次数用完时仍报出丢弃数", over.Dropped, 3);

        /* ⑥ 重装限频：30 秒内只允许一次；时钟回拨放行（宁可多修一次）。 */
        Check("重装：本场还没重装过 → 允许", RawReplayPolicy.ShouldRestartHook(0, now));
        Check("重装：刚装过（10 秒）→ 不允许",
            !RawReplayPolicy.ShouldRestartHook(now - 10_000, now));
        Check("重装：满 30 秒 → 允许",
            RawReplayPolicy.ShouldRestartHook(now - RawReplayPolicy.RestartIntervalMs, now));
        Check("重装：时钟回拨 → 允许（不能因为改过表就永远不修）",
            RawReplayPolicy.ShouldRestartHook(now + 60_000, now));
    }

    /// <summary>
    /// 等宿主 READY 的三格判据（2026-12-12）：READY 最优先、宿主死了立刻放手、预算到才认输。
    /// 钉的是"启动不再白等 2.5 秒"这件事本身 —— 三格错任何一格，现场形状分别是
    /// "交接不生效"、"白等 2 秒"、"两个引擎同时装钩子（按键执行两次）"。
    /// </summary>
    private static void TestHookHostWait()
    {
        Check("宿主等待：READY 到了 → 交接",
            AppHost.DecideHostWait(true, false, false) == AppHost.HostWaitOutcome.Ready);

        /* 两格同时为真：READY 已到、进程紧接着退出。必须按 READY 交接 ——
         * 按"宿主没了"处理就是"本进程又装一次钩子"，即"按一下打开两个程序"。 */
        Check("宿主等待：READY 与进程退出同时 → 仍按 READY 交接",
            AppHost.DecideHostWait(true, false, true) == AppHost.HostWaitOutcome.Ready,
            "这一格判反 = 两套钩子同时装");

        Check("宿主等待：宿主自报装不上 → 立刻回退",
            AppHost.DecideHostWait(false, true, false) == AppHost.HostWaitOutcome.HookFailed);

        /* 本次改动唯一的行为变化就在这一格：改前要坐满 2500ms。 */
        Check("宿主等待：宿主进程已退出 → 不再等满预算",
            AppHost.DecideHostWait(false, false, true) == AppHost.HostWaitOutcome.HostExited,
            "改前这一格白等 2500ms");

        Check("宿主等待：三格都没动静 → 预算用完才回退",
            AppHost.DecideHostWait(false, false, false) == AppHost.HostWaitOutcome.Timeout);
    }
}
