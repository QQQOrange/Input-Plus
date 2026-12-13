namespace InputPlus.Core.Input;

/// <summary>
/// 「钩子静默期间补喂按键」与「重装钩子」的**纯策略**（无 IO、无钩子、无线程）。
///
/// 抽出来的原因：这两条路都会直接影响用户输入，判错了要么重复输入、
/// 要么在 Alt+Tab 期间把键漏掉。放到纯函数里，自检可以逐格钉死：
///   · 同一颗物理键**只能**被补喂一次（用单调序号 `Seq` 记账）；
///   · 每场失联最多补 <see cref="MaxKeysPerReplay"/> 颗、只补最近
///     <see cref="ReplayWindowMs"/> 内的；丢掉多少颗要能报出来；
///   · 一场会话最多补 <see cref="MaxReplaysPerSession"/> 次；
///   · 重装钩子至少间隔 <see cref="RestartIntervalMs"/>。
/// </summary>
public static class RawReplayPolicy
{
    /// <summary>一次补喂最多补几颗键。用户打一串触发词最多十几个键，32 够用且不会把很久以前的键翻出来。</summary>
    public const int MaxKeysPerReplay = 32;

    /// <summary>只补"最近这么久以内"的按键（毫秒）。更早的键补了也没有意义，只会多出旧动作。</summary>
    public const int ReplayWindowMs = 3000;

    /// <summary>一场会话最多补喂几次（每次失联算一次机会；超过之后只保留"实时 Raw 兜底"）。</summary>
    public const int MaxReplaysPerSession = 2;

    /// <summary>两次重装钩子之间的最小间隔（毫秒）。重装会在 Alt+Tab 期间漏键，不能连着来。</summary>
    public const int RestartIntervalMs = 30_000;

    /// <summary>Raw Input 看到的一颗键（`Seq` 单调递增，用于"只补一次"的记账）。</summary>
    public readonly record struct PendingKey(int Vk, bool Down, long Seq, long TickMs);

    /// <summary>
    /// 一次补喂的计划：要补哪些键、丢弃几颗、记账记到哪个序号。
    ///
    /// ★ 1.9.20：<see cref="Keys"/> 的每一格多带一个 <c>Seq</c> —— 补喂时必须把这颗键的
    /// **物理事件编号**一路带到录制器，否则"补喂重放"会把 Raw 直录已经记过的同一颗键
    /// 再记一遍（这是"每个键记两遍"的第三个入口，前两个是 Raw 直录与 `FeedFromRaw`）。
    /// </summary>
    public readonly record struct ReplayPlan(
        IReadOnlyList<(int Vk, bool Down, long Seq)> Keys, int Dropped, long ThroughSeq);

    private static readonly ReplayPlan Empty = new(Array.Empty<(int, bool, long)>(), 0, 0);

    /// <summary>
    /// 现在能不能重装钩子。
    ///
    /// `lastRestartTickMs == 0` = 本场还没重装过；时钟回拨（now &lt; last）也放行 ——
    /// 对"什么时候该放手"只能保守，不能因为时钟被改过就永远不修。
    /// </summary>
    public static bool ShouldRestartHook(long lastRestartTickMs, long nowMs)
        => lastRestartTickMs == 0
           || nowMs < lastRestartTickMs
           || nowMs - lastRestartTickMs >= RestartIntervalMs;

    /// <summary>
    /// 算出这一次该补喂哪些键。
    /// </summary>
    /// <param name="pending">按发生顺序排列的候选键（调用方已确认钩子在这期间一动不动）。</param>
    /// <param name="lastReplayedSeq">上一次补喂记到的序号；小于等于它的键**永不**再补。</param>
    /// <param name="nowMs">当前时刻（<see cref="Environment.TickCount64"/>）。</param>
    /// <param name="replaysSoFar">本场已经补过几次。</param>
    public static ReplayPlan Plan(
        IReadOnlyList<PendingKey>? pending, long lastReplayedSeq, long nowMs, int replaysSoFar)
    {
        if (pending == null || pending.Count == 0) return Empty;

        /* 本场次数用完：**不再补喂**。保留实时 Raw 兜底即可 ——
         * 反复补历史按键只会让"打 3 个字出现 6 个"变成可能。 */
        if (replaysSoFar >= MaxReplaysPerSession)
            return new ReplayPlan(Array.Empty<(int, bool, long)>(), CountUnreplayed(pending, lastReplayedSeq), lastReplayedSeq);

        var eligible = new List<(int Vk, bool Down, long Seq)>(pending.Count);
        long maxSeq = lastReplayedSeq;
        int dropped = 0;

        foreach (var k in pending)
        {
            /* 已经补过的（或更早的）一律不再碰：这是"同一颗键只补一次"的硬保证。 */
            if (k.Seq <= lastReplayedSeq) { dropped++; continue; }
            if (k.Seq > maxSeq) maxSeq = k.Seq;

            if (k.Vk <= 0) { dropped++; continue; }
            if (nowMs >= k.TickMs && nowMs - k.TickMs > ReplayWindowMs) { dropped++; continue; }

            eligible.Add((k.Vk, k.Down, k.Seq));
        }

        if (eligible.Count == 0)
            return new ReplayPlan(Array.Empty<(int, bool, long)>(), dropped, maxSeq);

        /* 超过上限只补**最近**的（末尾）MaxKeysPerReplay 颗：
         * 用户正在打的触发词一定在最后，前面的旧键补了只会多出旧动作。 */
        int skip = Math.Max(0, eligible.Count - MaxKeysPerReplay);
        dropped += skip;

        var keys = new List<(int Vk, bool Down, long Seq)>(Math.Min(eligible.Count, MaxKeysPerReplay));
        for (int i = skip; i < eligible.Count; i++) keys.Add((eligible[i].Vk, eligible[i].Down, eligible[i].Seq));

        /* ThroughSeq 取**所有**候选里的最大序号（含被丢弃的）：
         * 丢弃是"有意不补"，不能因为下一次检查又把它捞回来。 */
        return new ReplayPlan(keys, dropped, maxSeq);
    }

    private static int CountUnreplayed(IReadOnlyList<PendingKey> pending, long lastReplayedSeq)
    {
        int n = 0;
        foreach (var k in pending) if (k.Seq > lastReplayedSeq) n++;
        return n;
    }
}
