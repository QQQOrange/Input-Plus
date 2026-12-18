using InputPlus.Core.Input;

namespace InputPlus;

/// <summary>
/// 自检：泵卡死（PumpStalled）的端到端故障注入状态机（P0-3）。
///
/// 只用 fake <see cref="IHookPumpControl"/> 驱动，不装钩子、不起真泵、不改全局状态。
/// 这一组钉的是"判据 → 开关 → 绑定新代次 → 复验 → 失败 notify+backoff"的接线，
/// 防止又一次出现"判据对了但没接调用点"或"默认开把现网搞坏"。
/// </summary>
public static partial class SelfTest
{
    /// <summary>记录每一次调用的假泵控制面。</summary>
    private sealed class FakePumpControl : IHookPumpControl
    {
        internal int RebuildCalls;
        internal int VerifyCalls;
        internal int NotifyCalls;
        internal int BackOffCalls;
        internal bool RebuildResult = true;
        internal bool VerifyResult = true;

        public bool RebuildWithNewEpoch() { RebuildCalls++; return RebuildResult; }
        public bool Reverify() { VerifyCalls++; return VerifyResult; }
        public void NotifyDegraded() { NotifyCalls++; }
        public void BackOff() { BackOffCalls++; }
    }

    private static void TestHookPumpFault()
    {
        /* ① 纯判据：只有 PumpStalled + enabled 才 true。其它三格一律不动。 */
        bool policy =
               HookPumpPolicy.ShouldForceRebuild(HookPumpPolicy.Verdict.PumpStalled, true)
            && !HookPumpPolicy.ShouldForceRebuild(HookPumpPolicy.Verdict.PumpStalled, false)
            && !HookPumpPolicy.ShouldForceRebuild(HookPumpPolicy.Verdict.PumpExited, true)
            && !HookPumpPolicy.ShouldForceRebuild(HookPumpPolicy.Verdict.PumpBusy, true)
            && !HookPumpPolicy.ShouldForceRebuild(HookPumpPolicy.Verdict.HookSilent, true)
            && !HookPumpPolicy.ShouldForceRebuild(HookPumpPolicy.Verdict.Healthy, true);
        Check("泵故障判据：仅 PumpStalled 且开关开才强制重建", policy);

        /* ② 默认关：判据是 Stalled 但开关 false → 一步都不走（现网"只报不修"）。
         * 这一格最重要：开关默认 false 时行为必须与现网逐字一致。 */
        var off = new FakePumpControl();
        PumpFaultOutcome offOutcome = HookPumpRecovery.RecoverPump(
            off, HookPumpPolicy.Verdict.PumpStalled, forceEnabled: false);
        Check("泵故障状态机：开关关 → 不绑定、不重建、不提示、不退避",
            offOutcome == PumpFaultOutcome.NoAction
            && off.RebuildCalls == 0 && off.VerifyCalls == 0
            && off.NotifyCalls == 0 && off.BackOffCalls == 0);

        /* ③ 开关开 + 重建成功 + 复验通过：绑定一次、起新泵一次、复验一次，
         * 不提示、不退避（成功不该骚扰用户，也没有失败计数要累加）。 */
        var ok = new FakePumpControl();
        PumpFaultOutcome okOutcome = HookPumpRecovery.RecoverPump(
            ok, HookPumpPolicy.Verdict.PumpStalled, forceEnabled: true);
        Check("泵故障状态机：重建成功且复验通过 → 恢复，不提示不退避",
            okOutcome == PumpFaultOutcome.RebuiltAndRecovered
            && ok.RebuildCalls == 1 && ok.VerifyCalls == 1
            && ok.NotifyCalls == 0 && ok.BackOffCalls == 0);

        /* ④ 重建成功但复验失败：必须 notify + backoff，一次且仅一次。 */
        var failedVerify = new FakePumpControl { VerifyResult = false };
        PumpFaultOutcome badVerify = HookPumpRecovery.RecoverPump(
            failedVerify, HookPumpPolicy.Verdict.PumpStalled, forceEnabled: true);
        Check("泵故障状态机：复验失败 → notify + backoff",
            badVerify == PumpFaultOutcome.RebuiltButFailed
            && failedVerify.RebuildCalls == 1 && failedVerify.VerifyCalls == 1
            && failedVerify.NotifyCalls == 1 && failedVerify.BackOffCalls == 1);

        /* ⑤ 绑定/重建都失败：连复验都不该做（没有新泵可验），同样 notify + backoff。 */
        var failedRebuild = new FakePumpControl { RebuildResult = false };
        PumpFaultOutcome badRebuild = HookPumpRecovery.RecoverPump(
            failedRebuild, HookPumpPolicy.Verdict.PumpStalled, forceEnabled: true);
        Check("泵故障状态机：绑定失败 → 不复验，notify + backoff",
            badRebuild == PumpFaultOutcome.RebuiltButFailed
            && failedRebuild.RebuildCalls == 1 && failedRebuild.VerifyCalls == 0
            && failedRebuild.NotifyCalls == 1 && failedRebuild.BackOffCalls == 1);

        /* ⑥ PumpExited 走老路径（Engine.EnsureHookPump），不受这个开关影响 ——
         * 那条路本来就允许重建，不需要代次绑定。 */
        var exited = new FakePumpControl();
        PumpFaultOutcome exitedOutcome = HookPumpRecovery.RecoverPump(
            exited, HookPumpPolicy.Verdict.PumpExited, forceEnabled: true);
        Check("泵故障状态机：PumpExited 不触发强制重建（走老路径）",
            exitedOutcome == PumpFaultOutcome.NoAction && exited.RebuildCalls == 0);
    }
}
