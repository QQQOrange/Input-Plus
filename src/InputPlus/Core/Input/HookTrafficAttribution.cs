namespace InputPlus.Core.Input;

/// <summary>
/// 「Raw Input 收到的按键」里有多少颗**能拿来控告钩子**（纯函数，自检 <c>TestHookHygiene</c> 逐格钉住）。
///
/// ## 为什么需要这一层
///
/// 2026-12-14 11:13:32–11:13:59 的明文日志（v1.9.27，管理员模式，`--export-log` 导出）
/// 是同一分钟的连续序列，形状完全一致：
///
/// ```
/// 11:13:32.670 [WARN] [钩子] 自家窗口在前台（inputplus.exe）而钩子没有计数：改由 Raw Input 驱动
/// 11:13:32.812 [WARN] [钩子] 句柄仍在链上但系统已停止投递（本窗口 Raw 收到 25 个物理键）…
///                      （osStripped=0 rearms=360 installed=True pumpStalledMs=47）
/// 11:13:32.812 [WARN] 键盘钩子漏掉了 25 个**物理**按键（Raw Input 收到了）—— 本窗口第 1/2 次判定，重装一次
/// 11:13:38.810 [WARN] …（rearms=364）
/// 11:13:42.595 [WARN] 钩子自检失败，且 Raw Input 收到 9 个按键而钩子 0 个：钩子确实被摘掉了
/// 11:13:44.811 [WARN] 管理员模式下键盘钩子连续漏掉物理按键（本窗口重装额度已用完）
/// ```
///
/// 更早的 09:19:39 / 09:20:45 / 09:20:51 也是同一形状（12 / 36 / 18 颗），
/// `rearms` 从 128 一路涨到 364 —— 这条误判在**反复重装钩子链**。
///
/// 而它的真相是结构决定的、**完全正常**的一格：
///   · 用户当时就在 InputPlus 自己的窗口里打字（前台进程 = `inputplus.exe`）；
///   · 程序以**管理员**权限运行，而低级键盘钩子按设计下沉在普通权限的 `--hookhost` 子进程里
///     （见 `Core/App/HookHostLauncher.cs`：借 explorer 之手把子进程落到 medium IL）；
///   · Windows 的 UIPI 规则是"投递给高完整性级别窗口的输入不会送到低 IL 进程的低级钩子"，
///     于是用户在自家窗口敲的每一颗键，低级钩子**一颗都收不到**（`hookΔ = 0`），
///     而本进程的 `WM_INPUT` 全收到（`rawΔ = 25`）。
///
/// 引擎侧早就认得这一格（`HotkeyEngine.cs` 的 `OwnWindowInputMode` 分支：打印
/// 「自家窗口在前台…改由 Raw Input 驱动」并把 `RawFallbackActive` 打开），
/// 但两条独立看护路径（`AppHost.CheckHookTraffic` 的流量看护、`AppHost.ProbeHookOnce`
/// 的探针）不知道这件事：它们拿**未扣除**的 Raw 增量去和钩子增量比，
/// 于是把"用户在自己窗口里打字"判成"钩子被系统摘掉"，
/// 既写 WARN、又弹提示、又消耗重装额度、又补喂（`RawReplayPolicy`）——
/// 而引擎那条实时通路（`FeedFromRaw`）本来就在喂，同一批键有被喂两次的风险。
///
/// 所以：**归因**先做掉，判据再用剩下的数说话。这一层只做减法，不判"该不该重装"
/// （那是 <see cref="HookSilenceVerdict"/> / <see cref="HookHealPolicy"/> 的事）。
/// </summary>
internal static class HookTrafficAttribution
{
    /// <summary>
    /// 从「Raw Input 按键增量」里扣掉「前台是自家窗口时收到的那些」，
    /// 剩下的才是能拿来控告钩子的证据。
    ///
    /// 四格钳法（自检逐格钉住）：
    ///   · 全打在自家窗口（raw=5, own=5）→ 0：一个都不许算证据；
    ///   · 自家窗口一颗都没收到（raw=5, own=0）→ 5：全部算证据；
    ///   · 混合（raw=5, own=3）→ 2：只算别处那两颗；
    ///   · 自家窗口比 Raw 还多（前台切换的瞬间，两边计数在不同线程上采样）或
    ///     任一为负（计数器回绕 / 被重置）→ 0：**绝不返回负数**，
    ///     否则 `_rawSinceHook` 会被扣成负值，判据（`< 6`、`== 0`）永远不成立，
    ///     真被摘掉的钩子反而再也发现不了。
    /// </summary>
    /// <param name="rawDelta">本轮的 Raw Input 按键增量（可含注入键，见调用方注释）。</param>
    /// <param name="ownWindowDelta">其中「前台是自家窗口」时收到的增量。</param>
    internal static long Attributable(long rawDelta, long ownWindowDelta)
    {
        /* 负数只可能来自计数器回绕/重置（或采样顺序倒置），这种账一分都不能算。 */
        if (rawDelta < 0 || ownWindowDelta < 0) return 0;

        /* `>=` 而不是 `>`：自家窗口那部分用光了全部增量，或者还多出来
         * （前台切换的瞬间两个增量来自不同时刻），可归因的都是 0。
         * raw=0/own=0（这一拍没人按键）也落在这一格里，同样返回 0 —— 调用方本来就
         * 只把正数累加进静默账，语义一致。 */
        if (ownWindowDelta >= rawDelta) return 0;

        return rawDelta - ownWindowDelta;
    }

    /// <summary>
    /// 前台是自家窗口时，钩子 0 颗**证明不了任何事**。
    ///
    /// 为什么（不是"保守一点"，而是这一格在结构上不可能有回声）：
    /// 提权运行时低级钩子按设计落在 medium IL 的 `--hookhost` 子进程里，
    /// 而 UIPI 不允许把投递给高完整性级别（本进程）窗口的输入送进低 IL 进程的钩子 ——
    /// 所以"钩子 0 颗 + Raw 有 N 颗"在这段时间里是**预期状态**，`osStripped=0` 也印证了
    /// 句柄从没被系统摘掉。拿这一格去重装钩子，只会白造一次钩子空窗，
    /// 并把重装额度（每 10 分钟两次）烧光 —— 真出问题时反而没额度可用了。
    ///
    /// 探针（<c>AppHost.ProbeHookOnce</c>）用它做护栏：前台是自家窗口时就**不下结论**，
    /// 不累加失败次数、不重装、不弹提示。
    /// </summary>
    /// <param name="ownWindowForeground">前台进程是不是本进程（<c>HotkeyEngine.OwnWindowInputMode</c>）。</param>
    internal static bool SilenceIsConclusive(bool ownWindowForeground) => !ownWindowForeground;
}
