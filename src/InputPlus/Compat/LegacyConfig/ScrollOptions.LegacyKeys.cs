using System.Text.Json.Serialization;

namespace InputPlus.Core.Settings;

/// <summary>
/// 旧版平滑滚动配置（<c>settings.json</c> 的 <c>Scroll</c> / <c>ScrollApps</c>）的旧键名兼容层。
/// 每个属性只有 setter：反序列化时把旧键的值落到新属性上，保存时只写新键。
/// 整数项带宽容读转换器（旧版写过 137.5 这类小数值，按四舍五入吸收）。
/// 全仓只有这一处知道旧键拼写；兼容周期（2 个大版本）结束后整文件删除。
/// </summary>
public sealed partial class ScrollOptions
{
    [JsonPropertyName("Enabled")] public bool OldEnabled { set => Active = value; }
    [JsonPropertyName("StepSize")] [JsonConverter(typeof(LenientIntJsonConverter))] public int OldStepSize { set => StepPixels = value; }
    [JsonPropertyName("AnimationTime")] [JsonConverter(typeof(LenientIntJsonConverter))] public int OldAnimationTime { set => GlideMs = value; }
    [JsonPropertyName("PulseScale")] public double OldPulseScale { set => GlideTailRatio = value; }
    [JsonPropertyName("Acceleration")] public bool OldAcceleration { set => BurstBoost = value; }
    [JsonPropertyName("AccelerationDelta")] [JsonConverter(typeof(LenientIntJsonConverter))] public int OldAccelerationDelta { set => BurstWindowMs = value; }
    [JsonPropertyName("AccelerationMax")] [JsonConverter(typeof(LenientIntJsonConverter))] public int OldAccelerationMax { set => BurstCeiling = value; }
    [JsonPropertyName("Horizontal")] public bool OldHorizontal { set => AllowHorizontal = value; }
    [JsonPropertyName("HorizontalShift")] public bool OldHorizontalShift { set => ShiftTurnsHorizontal = value; }
    [JsonPropertyName("Reverse")] public bool OldReverse { set => InvertDirection = value; }
    [JsonPropertyName("IgnoreTouchpad")] public bool OldIgnoreTouchpad { set => TouchpadPassThrough = value; }
}

/// <summary>单程序例外规则的旧键名兼容层（同 <see cref="ScrollOptions"/> 的约定）。</summary>
public sealed partial class ScrollAppRule
{
    [JsonPropertyName("StepSize")] [JsonConverter(typeof(LenientNullableIntJsonConverter))] public int? OldStepSize { set => StepPixels = value; }
    [JsonPropertyName("AnimationTime")] [JsonConverter(typeof(LenientNullableIntJsonConverter))] public int? OldAnimationTime { set => GlideMs = value; }
}
