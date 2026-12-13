namespace InputPlus.Core.Input;

/// <summary>
/// 「探针没回声」到底是**钩子**坏了还是**泵**坏了（纯函数，自检逐格钉住）。
///
/// ## 为什么必须分这两种
///
/// 2026-12-14 用户的两个反馈连在一起：「录制宏的时候没按 F24，录制里却出现了 F24」
/// 和「录制过程当中键盘钩子掉了」。现场日志（13:50:50 → 13:52:08）是这样的：
///
/// ```
/// 钩子自检失败，且 Raw Input 收到 30 个按键而钩子 0 个
/// 钩子自检失败（连续第 2 次）：句柄非零=True，线程=存活，探活=有响应，最长回调=0ms，正在重装
/// 重装后自检仍然失败（这次重装没救回来）
/// …… 每 10 秒一轮，连到第 9 次，直到进程重启
/// ```
///
/// 那几条"状态正常"全是假绿：`IsRunning` / `HookInstalled` 只看
/// `_running` + `NativeHook.IsActive`，而事件是由**泵线程**消费的。泵一死，
/// 钩子照样挂在链上、照样把事件压进环形队列（`NativeHook.EventCount()` 在涨），
/// 只是**没人取**。
///
/// 两条自愈路径（内置看门狗、`RestartCore` 的原生分支）都只调 `NativeHook.Rearm()`——
/// 那是让 iphook 在自己线程里"卸了再装"，修的是钩子链，**从不动 C# 的泵线程**。
/// 于是修不好的东西被反复修，每轮还顺手制造一次空窗。
///
/// ## 四格判据
///
/// 探针窗口内同时取三个计数做差（原生事件数、C# 交付数、泵心跳）：
///
/// | 原生事件 | C# 交付 | 泵心跳 | 结论 |
/// |---|---|---|---|
/// | 有 | 有 | — | 钩子好的（`Healthy`） |
/// | 无 | 无 | — | 钩子真被摘（`HookSilent`）→ 重装 |
/// | 有 | 无 | 在动 | 消费滞后（`PumpBusy`）→ 别动手 |
/// | 有 | 无 | 不动 + 线程还在 | 泵卡住（`PumpStalled`）→ 喊出来，不能重建 |
/// | 有 | 无 | 不动 + 线程已退 | 泵退出（`PumpExited`）→ **只重建泵** |
///
/// ⚠ `NativeHook.Drain` 在 `!IsActive` 时直接返回 0，所以"钩子被摘"和"没人按键"
/// 在泵里长得一样 —— 这正是为什么判据要拿**原生事件数**当第一列，
/// 而不是问泵"你取到东西了吗"。
/// </summary>
internal static class HookPumpPolicy
{
    /// <summary>探针失败时的四种处置方式。</summary>
    internal enum Verdict
    {
        /// <summary>钩子在交付事件 —— 探针失败只是注入被挡，什么都别修。</summary>
        Healthy = 0,

        /// <summary>原生侧一条事件都没有：钩子真被摘（或压根没装上），重装。</summary>
        HookSilent = 1,

        /// <summary>原生侧有事件、C# 没交付、泵心跳在动：只是消费滞后，等下一轮。</summary>
        PumpBusy = 2,

        /// <summary>原生侧有事件、C# 没交付、心跳不动且线程还活着：泵卡死，只能报。</summary>
        PumpStalled = 3,

        /// <summary>原生侧有事件、C# 没交付、线程已经没了：重建泵（不重装钩子）。</summary>
        PumpExited = 4,
    }

    /// <summary>
    /// 判一格（纯函数，无副作用 —— 自检直接喂数）。
    /// </summary>
    /// <param name="nativeMode">当前是不是原生模式（iphook 接管键盘）。</param>
    /// <param name="nativeDelta">探针窗口内原生侧的事件增量（<c>NativeHook.EventCount()</c> 做差）。</param>
    /// <param name="hookDelta">探针窗口内 C# 交付的增量（<c>HotkeyEngine.KeyEventCount</c> 做差）。</param>
    /// <param name="pumpDelta">探针窗口内泵心跳的增量。</param>
    /// <param name="pumpAlive">泵线程<see cref="System.Threading.Thread.IsAlive"/>。</param>
    internal static Verdict Judge(
        bool nativeMode, long nativeDelta, long hookDelta, long pumpDelta, bool pumpAlive)
    {
        /* 钩子在交付：探针没回声只能是"我们注入的键被挡了"（UIPI、输入防护）。
         * 这条最优先：只要 C# 收到了键，钩子和泵就都是好的。 */
        if (hookDelta > 0) return Verdict.Healthy;

        /* C# 钩子模式没有"原生事件数"这一列可比，也没泵线程 —— 退回老判据：
         * 钩子没交付 + Raw Input 有流量 ⇒ 认定被摘，重装。 */
        if (!nativeMode) return Verdict.HookSilent;

        /* 原生侧一条事件都没收到：钩子真的不在链上了（这时泵是空转还是死的都不重要）。 */
        if (nativeDelta <= 0) return Verdict.HookSilent;

        /* 到这儿：原生侧收到了事件，但 C# 一个都没交付 —— 问题在消费端。 */
        if (pumpDelta > 0) return Verdict.PumpBusy;
        return pumpAlive ? Verdict.PumpStalled : Verdict.PumpExited;
    }
}
