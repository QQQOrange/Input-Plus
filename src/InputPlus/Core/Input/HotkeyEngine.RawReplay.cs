using InputPlus.Core.Macro;

namespace InputPlus.Core.Input;

/// <summary>
/// Raw Input 的「补喂」通道：钩子静默期间用户已经打出去的键，不能就这么丢了。
///
/// ## 为什么需要它（2026-12-03 现场）
///
/// 用户的机器上，「管理员身份 + 独立中继宿主」这条路线里键盘钩子在本进程
/// （`HookDelegatedToHost == false`），但 `_hookHostReady == true` —— 旧代码用
/// 「宿主就绪」当作「本进程没有钩子」的判据，于是 Raw Input 兜底被整条关掉。
/// 一旦钩子被系统/安全软件静默摘掉（句柄还在、`installed=True`、事件数一动不动），
/// 引擎就**一个键都收不到**：Qbar 里打 `;ipdv` + 空格，正文不出现、也不删字，
/// 日志里连一条 `[片段]` 都没有。
///
/// ## 它做什么
///
/// AppHost 在 Raw Input 那一路留一份「钩子计数没动期间看到的按键」。
/// 流量看护判定钩子真的死了之后，把这份按键**按原顺序**补喂给引擎 —— 用户正在打的
/// 那串触发词于是仍然完整地进了缓冲区，下一次空格就能命中。
///
/// ## 安全边界
///
/// * **只在判定"钩子确实没收到"之后调用**：调用方必须先确认钩子计数在这些键
///   期间一动没动（见 `AppHost.CheckHookTraffic`）。钩子正常时这条路径一次都不会走。
/// * 补喂是"重放历史按键"，不是"继续输入"：它不改屏幕、不注入任何东西，
///   只是让引擎的缓冲区追上用户已经打出去的字。
/// * 补喂完把 `RawFallbackActive` 置真：后续按键由 `FeedFromRaw` 直接喂，
///   不需要再等 `RawFallbackQuietMs`（10 秒）—— 那 10 秒正是用户"刚打开 Qbar
///   就打字"全部落在里面的窗口。
/// </summary>
public sealed partial class HotkeyEngine
{
    /// <summary>
    /// 把钩子静默期间 Raw Input 看到的按键补喂给引擎，并启用 Raw 兜底。
    /// </summary>
    /// <param name="keys">按发生顺序排列的 (vk, down, seq)。</param>
    /// <param name="reason">只用于日志。</param>
    /// <returns>真的喂进去几个键。</returns>
    /// <remarks>
    /// ★ 2026-12-04（BUG-01）：调用方（<c>AppHost</c> 的 Raw Input 回调）已经保证
    /// 这份名单里**只有物理键** —— 注入键（`hDevice == NULL` → `physical == false`）在
    /// 写入端就被过滤掉了。补喂是"重放历史"，把我们自己注入的键重放一遍等于自己吃
    /// 自己的输出，所以过滤必须发生在写入端：<see cref="RawReplayPolicy.PendingKey"/>
    /// 的类型与 <see cref="RawReplayPolicy.Plan"/> 的纯函数语义都不需要改。
    ///
    /// ★ 1.9.20：<c>seq</c> 是这颗键的**物理事件编号**，必须原样带进录制器。
    /// 这三个入口（Raw 直录 / `FeedFromRaw` / 补喂重放）说的是同一颗物理键，
    /// 只有共享同一个编号，录制器才能把它们精确折成一颗 —— 否则补喂会把已经录过的
    /// 那一颗再记一遍，用户看到的就是"每个键两遍"的第三个变种。
    /// </remarks>
    public int FeedMissedRawKeys(IReadOnlyList<(int Vk, bool Down, long Seq)> keys, string reason)
    {
        if (keys == null || keys.Count == 0) return 0;

        /* 先亮兜底位：接下来用户按的键由 Raw Input 继续喂，
         * 不再等 10 秒静默期。 */
        if (!RawFallbackActive)
        {
            RawFallbackActive = true;
            CoreLog.Warn($"[钩子] 钩子静默期间 Raw Input 收到了 {keys.Count} 个按键，补喂给引擎并启用兜底（{reason}）");
        }
        else
        {
            CoreLog.Info($"[钩子] 补喂 {keys.Count} 个静默期间的按键（{reason}）");
        }

        int fed = 0;
        foreach (var (vk, down, seq) in keys)
        {
            if (vk <= 0) continue;
            try
            {
                /* ★ 2026-12-14：补喂也要进 trace（明文 keys-trace.log）。
                 *
                 * 这条路径喂进来的键带 `injectLevel = -1`（"按物理键处理"），
                 * 会走**完整**判定链 —— 也就是说它能真的执行层内绑定。而 trace
                 * 原来只记钩子回调看到的事件，补喂的键在日志里**一颗都看不到**。
                 * 排查"没按这个键却执行了它的功能"时，这恰好是最需要看见的一段。 */
                KeyboardHook.TraceNote($"raw-replay  vk=0x{vk:X2} down={down} seq={seq}（{reason}）");
                /* 与 Raw Input 兜底同一条入口：injectLevel = -1 表示"按物理按键处理"。
                 * 这些键确实没有经过钩子，所以不会被重复消费一次。
                 * seq 一路带到录制器（同一颗物理键的第三次投喂必须被认出是同一次）。 */
                OnKeyEvent(vk, down, injectLevel: -1, nativeFlags: 0,
                           packetId: seq, macroSource: MacroKeySource.RawFallback);
                fed++;
            }
            catch (Exception ex)
            {
                CoreLog.Swallow(ex, "补喂静默期间的按键");
            }
        }
        return fed;
    }
}
