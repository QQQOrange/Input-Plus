namespace InputPlus.Core.Settings;

/// <summary>
/// 仅调试用的高级开关（默认全关；不接 UI 也可，靠手工改 settings.json 打开）。
///
/// 这里每一项都对应一条"高风险、默认关、可回退"的行为：默认 false 时行为与现网
/// 逐字一致，出问题删掉对应字段或把这个对象删掉即可回到老路径。
/// </summary>
public sealed class AdvancedOptions
{
    /// <summary>
    /// 强制走老的"提权拉中继宿主"路径（默认 false = 提权时钩子与注入都留在本进程）。
    /// 只影响 AppHost.StartHookHost 的早退条件，不改 INJECT/RELAY 协议。
    /// </summary>
    public bool ForceLegacyRelayHost { get; set; }

    /// <summary>
    /// 探针判 PumpStalled 时是否强制重建泵（默认 false = 只报不修，保持现网行为）。
    /// 重建前会先给 iphook 的 SPSC ring 绑定新的消费代次，避免两条泵抢队列。
    /// 真机 soak 通过之前不要默认开。
    /// </summary>
    public bool ForcePumpRebuild { get; set; }
}
