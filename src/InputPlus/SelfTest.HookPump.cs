using InputPlus.Core.Input;

namespace InputPlus;

/// <summary>
/// 「探针没回声，到底是钩子死了还是泵死了」的判据（纯函数，逐格钉住）。
///
/// ## 为什么这一组必须存在
///
/// 2026-12-14 用户反馈两件事连在一起：「录制宏的时候没按 F24，录制里却出现了 F24」
/// 和「录制过程当中键盘钩子也掉了」。后者的现场日志是：
///
/// ```
/// 钩子自检失败（连续第 2 次）：句柄非零=True，线程=存活，探活=有响应，最长回调=0ms，正在重装
/// 重装后自检仍然失败（这次重装没救回来）
/// ```
///
/// "句柄非零 / 线程存活 / 探活有响应"全是假绿 —— 它们只看"钩子挂在链上"，
/// 而事件是由**原生泵线程**消费的。泵一死，钩子照样把事件压进环形队列，
/// 只是没人取。而两条自愈路径都只调 `NativeHook.Rearm()`（iphook 自己卸了再装），
/// 从不重建那条泵 —— 于是每 10 秒一轮"失败→重装→仍失败"，连刷 9 轮，只能重启进程。
///
/// 这组用例把"该修哪一头"的判据钉死，防止以后有人又把它合并回"失败就重装"。
/// </summary>
public static partial class SelfTest
{
    /// <summary>
    /// `HookPumpPolicy.Judge` 的真值表 + 泵健康属性在非原生模式下的语义。
    /// </summary>
    private static void TestHookPumpVerdict()
    {
        /* ① 钩子在交付事件 → 健康。探针没回声只能是"注入被挡"（UIPI / 输入防护），
         * 这条优先于其它所有判据：C# 收到了键，钩子和泵就都是好的。 */
        Check("泵判据：钩子在交付 → 健康（不修任何东西）",
            HookPumpPolicy.Judge(nativeMode: true, nativeDelta: 5, hookDelta: 2,
                                 pumpDelta: 0, pumpAlive: false) == HookPumpPolicy.Verdict.Healthy);

        /* ② 原生侧一条事件都没有 → 钩子真被摘，重装（老逻辑，保留）。 */
        Check("泵判据：原生侧也没事件 → 钩子被摘，重装",
            HookPumpPolicy.Judge(true, 0, 0, 8, true) == HookPumpPolicy.Verdict.HookSilent);

        /* ③ 原生有事件、C# 没交付、心跳在动 → 消费滞后。
         * 这时重装钩子是打空靶，只记日志。 */
        Check("泵判据：原生有事件 + 心跳在动 → 消费滞后（别重装）",
            HookPumpPolicy.Judge(true, 6, 0, 4, true) == HookPumpPolicy.Verdict.PumpBusy);

        /* ④ 原生有事件、心跳不动、线程还活着 → 泵卡死。
         * 不能重建（两条泵会抢同一个环形队列），只能把 StuckVk 报出来。 */
        Check("泵判据：原生有事件 + 心跳停住 + 线程还在 → 泵卡死（只能报）",
            HookPumpPolicy.Judge(true, 6, 0, 0, true) == HookPumpPolicy.Verdict.PumpStalled);

        /* ⑤ 原生有事件、心跳不动、线程已退出 → **只重建泵**。
         * 这就是这次事故的那一格：钩子好的，消费端没了。 */
        Check("泵判据：原生有事件 + 线程已退出 → 只重建泵（不重装钩子）",
            HookPumpPolicy.Judge(true, 6, 0, 0, false) == HookPumpPolicy.Verdict.PumpExited);

        /* ⑥ C# 钩子模式（非原生）：没有"原生事件数"和泵可看，退回老判据。 */
        Check("泵判据：C# 钩子模式 → 按被摘处理（老逻辑不变）",
            HookPumpPolicy.Judge(false, 0, 0, 0, false) == HookPumpPolicy.Verdict.HookSilent);

        /* ⑦ 泵健康属性在非原生模式下必须是"不参与判断"的中性值 ——
         * 否则 `--diag`、录制前预检这类地方会对 C# 钩子模式误报"泵停了"。 */
        var hook = new KeyboardHook();
        Check("非原生模式：泵判据恒为真", hook.NativePumpAlive);
        CheckEqual("非原生模式：泵心跳停滞时间为 0", hook.NativePumpStalledMs, 0);
        CheckEqual("非原生模式：原生事件数为 0", hook.NativeEventCount, 0);
        CheckEqual("非原生模式：泵心跳为 0", hook.NativePumpBeats, 0);
        Check("改模式前不报泵线程已退出", !hook.EnsureNativePump("自检（非原生模式不该重建）"));
    }
}
