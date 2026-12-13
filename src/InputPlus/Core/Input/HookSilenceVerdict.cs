namespace InputPlus.Core.Input;

/// <summary>
/// 钩子"一个键都没收到"的**五种形态**（<see cref="HookSilenceVerdict"/> 的输出）。
///
/// 为什么必须分成五种：这五种在旧日志里长得**一模一样** —— 都是
/// "键盘钩子漏掉了 N 个物理按键，判定钩子被系统摘掉"，而处置与用户告知完全不同。
/// </summary>
internal enum HookSilenceKind
{
    /// <summary>没有证据说明钩子坏了（这个窗口里没人按键，或本来就不该判）。</summary>
    Ok = 0,

    /// <summary>
    /// **句柄仍在钩子链上，系统停止投递**（现场 2026-12-13 16:06:58~16:08:18 就是这一格）。
    ///
    /// 依据：`IsActive=True`、泵心跳在动（268→349→487 ≈ 9.8 拍/秒）、
    /// 键盘回调耗时 WARN 零条、`卸载返回 1404` 全库 0 条 —— 句柄从没被摘，
    /// 只是事件不再被投递进来。多半是安全软件 / 链上更前面的钩子在拦投递。
    /// </summary>
    SilentWhileInstalled = 1,

    /// <summary>
    /// 句柄**不在链上**：被系统摘掉，或者压根没装上。
    ///
    /// 注意：光看"收不到键"永远分不出"被摘"和"不投递"，卸载返回 1404
    /// （<c>ERROR_INVALID_HOOK_HANDLE</c>）才能确认"被摘"。
    /// </summary>
    HandleGone = 2,

    /// <summary>泵线程还活着，但心跳停了：疑似卡在某次回调里（不能重建，两条泵会抢同一个环形队列）。</summary>
    PumpStalled = 3,

    /// <summary>泵线程已经退出：钩子事件没人消费（只重建泵，不重装钩子）。</summary>
    PumpExited = 4,
}

/// <summary>
/// 「钩子静默」的裁决器（纯函数，自检 <c>TestHookHygiene</c> 逐格钉住）。
///
/// ## 为什么要有这一层
///
/// 2026-12-13 16:06:58–16:08:18 的明文日志是这样自相矛盾的：
///
/// ```
/// 宏录制开始：钩子=正常，泵=正常，钩子响应=正常（原生累计收到=10，钩子累计收到=10）
/// 泵心跳 268 → 349 → 487        ← 约 9.8 拍/秒，100ms 的正常节奏，泵没死
/// 系统已把键盘钩子摘掉（卸载 1404）  ← 全库 0 条
/// 键盘回调耗时 = …ms（WARN）        ← 零条
/// ```
///
/// 结论只有一种解释：**句柄在、投递停**。而所有日志都写成"判定钩子被系统摘掉"，
/// 用户拿着这句话去查，永远查不到卸载记录；我们照着这句话去修（`Rearm()`），
/// 修一万次也没用 —— 因为钩子链上本来就是好的。
///
/// 所以"有没有按键进来"这一件事必须再往下分：
/// 是**句柄没了**、是**泵没了**、还是**系统和钩子之间那段断了**。
///
/// ## 判决表
///
/// | installed | active | pumpAlive | pumpStalledMs | Raw 物理键 | 结论 |
/// |---|---|---|---|---|---|
/// | false | — | — | — | — | `HandleGone` |
/// | true | false | — | — | — | `HandleGone` |
/// | true | true | false | — | — | `PumpExited` |
/// | true | true | true | &gt; 阈值 | — | `PumpStalled` |
/// | true | true | true | 正常 | &gt; 0 | `SilentWhileInstalled` |
/// | true | true | true | 正常 | 0 | `Ok` |
///
/// ⚠ 顺序是判据的一部分：`HandleGone` 必须最先判 —— 句柄都不在链上了，
/// "泵卡住/泵退出"这些说法都只是后果，说成原因就会把人引到错误的修法上。
/// </summary>
internal static class HookSilenceVerdict
{
    /// <summary>
    /// 泵心跳停滞多久算"停了"。
    ///
    /// 1000ms = 正常情况下（100ms 一拍）连丢 10 拍。现场健康时的实测节奏是
    /// 9.8 拍/秒，留 10 倍余量既不会把一次 GC 停顿误判成"泵停了"，
    /// 又能在真卡住时 1 秒内就喊出来。
    ///
    /// <see cref="KeyboardHook.Ping"/> 用的是同一个常量 —— 两处不能各写一个数，
    /// 否则"探活说正常、裁决说泵停了"这种新的自相矛盾又会出现。
    /// </summary>
    internal const long PumpStallLimitMs = 1000;

    /// <summary>
    /// 判一格（纯函数，无副作用、不读任何全局状态 —— 自检直接喂数）。
    /// </summary>
    /// <param name="installed">句柄在不在（<c>NativeHook.HookInstalled</c> / C# 模式的 <c>HookInstalled</c>）。</param>
    /// <param name="active">钩子是否可用（<c>NativeHook.IsActive</c>：句柄 + 原生库 running）。</param>
    /// <param name="pumpAlive">消费线程是否活着（非原生模式恒为 true）。</param>
    /// <param name="pumpStalledMs">心跳停滞毫秒数；-1 = 还没跑过第一轮。</param>
    /// <param name="rawPhysicalInWindow">本窗口 Raw Input 收到的**物理**按键数。</param>
    internal static HookSilenceKind Judge(
        bool installed, bool active, bool pumpAlive, long pumpStalledMs, long rawPhysicalInWindow)
    {
        /* ① 句柄不在链上：被摘或安装失败。这条必须最先判 —— 泵的状态只是后果。 */
        if (!installed || !active) return HookSilenceKind.HandleGone;

        /* ② 句柄在、消费端线程没了：事件压进环形队列却没人取。 */
        if (!pumpAlive) return HookSilenceKind.PumpExited;

        /* ③ 线程还在、心跳停了：多半卡在某次回调里（重建泵会变成两条泵抢同一个队列）。 */
        if (pumpStalledMs > PumpStallLimitMs) return HookSilenceKind.PumpStalled;

        /* ④ 句柄在、泵活着、心跳正常，而这期间 Raw Input 明明收到了物理按键
         *    ⇒ 系统在我们和钩子之间停止投递（外部抑制）。这一格是这次的现场。 */
        if (rawPhysicalInWindow > 0) return HookSilenceKind.SilentWhileInstalled;

        /* ⑤ 其它：这个窗口里根本没人按键，或不该由这里下结论。 */
        return HookSilenceKind.Ok;
    }

    /// <summary>
    /// 一格 → 一句可直接写进日志的中文说明。
    ///
    /// 文案的三条硬要求（全部来自用户反馈）：
    ///   1. **不许**把"没收到键"直接说成"被系统摘掉" —— 这是这次假绿的源头；
    ///   2. `SilentWhileInstalled` 必须带上判断依据（本窗口 Raw 收到多少物理键）
    ///      和降级范围（哪些功能还能用、哪些暂时不行）；
    ///   3. `HandleGone` 必须写明"1404 才能确认被摘"，让人知道去查哪里。
    ///
    /// 调用方（<c>AppHost.CheckHookTraffic</c>）在句末追加四个计数
    /// （osStripped / rearms / installed / pumpStalledMs），所以这里不重复。
    /// </summary>
    /// <param name="kind">判决。</param>
    /// <param name="rawPhysicalInWindow">本窗口 Raw Input 收到的物理按键数（写进文案当依据）。</param>
    /// <param name="pumpStalledMs">心跳停滞毫秒数（只有 <see cref="HookSilenceKind.PumpStalled"/> 用）。</param>
    internal static string Describe(HookSilenceKind kind, long rawPhysicalInWindow, long pumpStalledMs)
    {
        switch (kind)
        {
            case HookSilenceKind.SilentWhileInstalled:
                return $"[钩子] 句柄仍在链上但系统已停止投递（本窗口 Raw 收到 {rawPhysicalInWindow} 个物理键）："
                       + "多半是安全软件/前置钩子拦投递，不是被摘——已切 Raw Input，"
                       + "热键与宏录制正常，吞键/长按抑制暂不可用";

            case HookSilenceKind.HandleGone:
                return "[钩子] 句柄已失效（不在钩子链上：被摘或安装失败，卸载返回 1404 才能确认被摘）"
                       + "——已切 Raw Input，热键与宏录制正常，吞键/长按抑制暂不可用";

            case HookSilenceKind.PumpStalled:
                return $"[钩子] 泵线程还在，但心跳已经停了 {pumpStalledMs}ms：疑似卡在某次回调"
                       + "（只报不重建——两条泵会抢同一个环形队列）";

            case HookSilenceKind.PumpExited:
                return "[钩子] 泵线程已退出：钩子事件没人消费（只重建泵，不重装钩子、没有空窗）";

            default:
                return "[钩子] 钩子静默的原因暂不能判定（本窗口 Raw Input 也没收到按键，可能只是没人按键）";
        }
    }
}
