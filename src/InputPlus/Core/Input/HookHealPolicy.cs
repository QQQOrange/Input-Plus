namespace InputPlus.Core.Input;

/// <summary>
/// 钩子"反复漏键"时该干什么（<see cref="HookHealPolicy.Decide"/> 的输出）。
/// </summary>
internal enum HealDecision
{
    /// <summary>还有重装额度：老老实实重装一次。</summary>
    Retry = 0,

    /// <summary>
    /// 正在宏录制：**只挂起**，录制结束后由 <c>AppHost.SetMacroRecorder(null)</c> 补做。
    ///
    /// 这条**优先于**额度：录制期间重装会空一次钩子链、`ResetTriggerState("钩子重装")`
    /// 还会把正在录的键序打断（录出来的宏多一步/少一步，事后查不出原因）。
    /// </summary>
    DeferUntilRecordingEnds = 1,

    /// <summary>额度用完：不再重装，如实告知降级范围（只在判定点提示一次）。</summary>
    GiveUpNotify = 2,
}

/// <summary>
/// 钩子自愈的**决策规则**（纯函数，自检 <c>TestHookHygiene</c> 逐格钉住）。
///
/// ## 为什么要有这一层
///
/// `AppHost.CheckHookTraffic` 里原来是一条手写的 if 链，它有两个毛病，
/// 后者只有在真实现场才会暴露：
///
///   1. **额度是"一辈子两次"**：`if (_hookHeals >= 2)` 之后永久放弃，攒够两次就再也不重装。
///      而线上用户一开就是一整天 —— 两轮判定用完，后面真有键漏了也永远不修。
///      正确语义是"**每 10 分钟两次**"（见 <see cref="TryResetBudget"/>）。
///
///   2. **顺序错了**（这条是本次的回归重点）：`_reinstallPending = true`（"录制中先挂起"）
///      写在 `_hookHeals >= 2` 早退**之后**。于是额度一用完，录制期间连"挂起"都不置，
///      `AppHost.cs` 里那段"录制结束补做"（`if (_reinstallPending)`）永远不触发 ——
///      "边录边坏"的用户在额度耗尽后彻底失去自愈。
///
/// ## 顺序不变量
///
/// **录制中 > 额度**。写成纯函数就是为了让这条不变量能被断言
/// （`Decide(recording: true, heals: 2)` 必须返回
/// <see cref="HealDecision.DeferUntilRecordingEnds"/>，而不是放弃）。
/// </summary>
internal static class HookHealPolicy
{
    /// <summary>一个时间窗内允许的重装次数上限。</summary>
    internal const int MaxHeals = 2;

    /// <summary>
    /// 额度的时间窗（毫秒）：**每 10 分钟两次，不是一辈子两次**。
    ///
    /// 为什么是 10 分钟：重装本身有代价（钩子链空一下，Alt+Tab 期间会漏键）。
    /// 10 分钟足够跨过一次"外部抑制持续存在"的窗口，又能让一整天的使用中
    /// 反复出现的新问题都还能被修一次 —— 而不是"前半场用完就永久躺平"。
    /// </summary>
    internal const int BudgetWindowMs = 10 * 60_000;

    /// <summary>
    /// 时间窗到期就把额度复位。返回 true = 这一次真的复位了（调用方可以记一条日志）。
    ///
    /// 语义细节都钉在这里，别在调用点重写：
    ///   · <paramref name="windowStartMs"/> 为 0（首次调用）→ 只记起点，**不**复位；
    ///   · 距起点 **不到** <paramref name="windowMs"/> → 不动（9 分钟不重置）；
    ///   · 距起点 **超过** <paramref name="windowMs"/> → `heals = 0` 并把起点推到 `nowMs`
    ///     （11 分钟重置）。
    /// </summary>
    /// <param name="heals">已用掉的额度（原地清零）。</param>
    /// <param name="windowStartMs">当前时间窗的起点（TickCount64；0 = 还没记过）。</param>
    /// <param name="nowMs">当前时刻（TickCount64）—— 由调用方传入，自检可以喂任意数。</param>
    /// <param name="windowMs">时间窗长度。</param>
    /// <param name="max">额度上限（复位后 `heals` 归零，上限**不变**）。</param>
    internal static bool TryResetBudget(
        ref int heals, ref long windowStartMs, long nowMs,
        int windowMs = BudgetWindowMs, int max = MaxHeals)
    {
        /* 首次调用：记下起点。**不**算一次复位 —— 否则第一轮就会多打一条日志。 */
        if (windowStartMs <= 0)
        {
            windowStartMs = nowMs;
            return false;
        }

        /* 还没跨窗：额度照旧。严格用 `<=`（"超过 10 分钟才重置"）——
         * 边界上宁可晚一拍复位，也不要在窗口边缘抖出"刚重置又用完"的循环。 */
        if (nowMs - windowStartMs <= windowMs) return false;

        /* 只清"用掉了几次"，上限本身**不变**（max 是常量语义，复位不该改它）。 */
        heals = 0;
        windowStartMs = nowMs;
        return true;
    }

    /// <summary>
    /// 判一件事：这次"钩子漏掉物理键"该怎么处置。
    ///
    /// **顺序不变量：录制优先于额度。** 顺序反了就是 1.9.18 那个"额度用完后录制期间
    /// 连挂起都不置"的 bug（见类注释）。
    /// </summary>
    /// <param name="recording">是否正在宏录制（<c>Engine.MacroRecorder is { IsRecording: true }</c>）。</param>
    /// <param name="heals">当前时间窗内已经用掉的重装次数。</param>
    /// <param name="max">上限。</param>
    internal static HealDecision Decide(bool recording, int heals, int max = MaxHeals)
    {
        /* ① 录制中：只挂起，**不消耗额度**。这条压过额度判定 —— 额度用完了也得挂起，
         *    否则"录制结束补做"永远不会触发。 */
        if (recording) return HealDecision.DeferUntilRecordingEnds;

        /* ② 还有额度：重装。 */
        if (heals < max) return HealDecision.Retry;

        /* ③ 额度用完：放弃重装，只如实说一次降级范围。 */
        return HealDecision.GiveUpNotify;
    }

    /// <summary>
    /// 额度用完时，给用户的那句话要不要带"以普通权限重启"这条出口。
    ///
    /// 为什么单独一个纯函数：管理员模式下"降权重启"是一条**真实可用**的出路
    /// （有些机器的提升进程装全局低级钩子会被安全软件掐），而普通权限下这句话
    /// 对用户毫无意义 —— 他本来就不是管理员。旧代码靠"管理员分支才提示、
    /// 非管理员分支静默 return"来实现这个差异，结果普通用户永远看不到真相。
    ///
    /// 现在的约定：**两种身份都提示**，只是话不一样。
    /// </summary>
    /// <param name="elevated">本进程是否提升。</param>
    /// <param name="selfRestartTried">本次运行是否已经给过"降权重启"这条提示。</param>
    internal static bool GiveUpTipMentionsSelfRestart(bool elevated, bool selfRestartTried)
        => elevated && !selfRestartTried;
}
