using System.Text.Json.Serialization;

namespace InputPlus.Core.Settings;

/// <summary>
/// 平滑滚动的参数（<b>持久化形状</b>）：这组数字定义滚轮的手感 —— 一格 =
/// <see cref="StepPixels"/> 像素、动画时长 <see cref="GlideMs"/> 毫秒、曲线尾巴长度
/// <see cref="GlideTailRatio"/>。属性名就是新配置键（自有命名）；旧版 JSON 键名由
/// <c>Compat/LegacyConfig/ScrollOptions.LegacyKeys.cs</c> 的 set-only 兼容属性读入，写回只写新键。
///
/// 类型规则（Wave G）：像素/毫秒这类**整数量**（<see cref="StepPixels"/>、<see cref="GlideMs"/>、
/// <see cref="BurstWindowMs"/>、<see cref="BurstCeiling"/>，以及 <see cref="ScrollAppRule"/>
/// 的两个可空覆盖项）是 <c>int</c> / <c>int?</c>；旧版写过的小数值（含 <c>137.5</c> 这类）在
/// 反序列化时由宽容读的 converter 按四舍五入吸收（不抛、不丢），投影到引擎因此无损；
/// <see cref="GlideTailRatio"/> 是连续量，仍为 <c>double</c>。
///
/// <see cref="Active"/> 出厂是关的：全系统的滚轮手感不该在用户没点过任何东西时被改掉。
///
/// 运行时由 <c>Core.Scroll.ScrollTuningProjection</c> 单向投影成引擎参数
/// （<c>InputPlus.Wheelflow.WheelTuning</c>）—— 那份对象的默认值和这里相反
/// （引擎侧 `WheelTuning.Enabled` 默认 true），所以投影里必须**显式**传这一位。
/// </summary>
public sealed partial class ScrollOptions
{
    /// <summary>总开关。关掉时滚轮事件原样放行，一个字节都不改。</summary>
    public bool Active { get; set; }

    /// <summary>一格滚轮（120）滚动多少像素（整数像素）。</summary>
    [JsonConverter(typeof(LenientIntJsonConverter))]
    public int StepPixels { get; set; } = 120;

    /// <summary>一格滚轮滚完这段距离用的时间（整数毫秒）。</summary>
    [JsonConverter(typeof(LenientIntJsonConverter))]
    public int GlideMs { get; set; } = 360;

    /// <summary>
    /// 缓动曲线的"尾巴"长度：4 = 尾巴是前半段的 4 倍长。
    /// 越大越"滑"，越小越干脆。
    /// </summary>
    public double GlideTailRatio { get; set; } = 4;

    /// <summary>连续快速滚动时按倍数加速（默认关）。</summary>
    public bool BurstBoost { get; set; }

    /// <summary>两次滚轮间隔小于这个毫秒数才算"连续快滚"（整数毫秒）。</summary>
    [JsonConverter(typeof(LenientIntJsonConverter))]
    public int BurstWindowMs { get; set; } = 70;

    /// <summary>加速的上限倍数（整数倍）。</summary>
    [JsonConverter(typeof(LenientIntJsonConverter))]
    public int BurstCeiling { get; set; } = 7;

    /// <summary>横向滚轮（触摸板左右滑 / 滚轮左右拨）也平滑。</summary>
    public bool AllowHorizontal { get; set; } = true;

    /// <summary>按住 Shift 滚轮时，垂直滚动转成横向平滑滚动。</summary>
    public bool ShiftTurnsHorizontal { get; set; } = true;

    /// <summary>方向反过来（滚轮上 = 内容往下）。</summary>
    public bool InvertDirection { get; set; }

    /// <summary>
    /// 触摸板/精密滚轮发的细碎 delta（小于一格 120）交给系统原样处理。
    ///
    /// 这类设备本来就是连续的，再插一层缓动只会发黏；而且它们一格能发几十个
    /// 小事件，全吞下来会明显增加钩子回调的负担。
    /// </summary>
    public bool TouchpadPassThrough { get; set; } = true;

    public ScrollOptions Clone() => new()
    {
        Active = Active,
        StepPixels = StepPixels,
        GlideMs = GlideMs,
        GlideTailRatio = GlideTailRatio,
        BurstBoost = BurstBoost,
        BurstWindowMs = BurstWindowMs,
        BurstCeiling = BurstCeiling,
        AllowHorizontal = AllowHorizontal,
        ShiftTurnsHorizontal = ShiftTurnsHorizontal,
        InvertDirection = InvertDirection,
        TouchpadPassThrough = TouchpadPassThrough,
    };
}

/// <summary>
/// 单个程序的平滑滚动设置。留着 <c>null</c> 的字段表示"跟随全局" ——
/// 与手势的作用目标表一个思路：只在用户真的改过某一项时才存这一项。
/// </summary>
public sealed partial class ScrollAppRule
{
    /// <summary>exe 全路径或文件名；匹配语义（全路径 / 主干 / 同族 / WPS 套件）见 <c>docs/GATE.md §8.1</c>。</summary>
    public string AppPath { get; set; } = "";

    /// <summary>这个程序里要不要平滑滚动。false = 整个放行，交给系统。</summary>
    public bool Active { get; set; } = true;

    /// <summary>这个程序里一格滚轮滚多少像素；<c>null</c> = 跟随全局。</summary>
    [JsonConverter(typeof(LenientNullableIntJsonConverter))]
    public int? StepPixels { get; set; }

    /// <summary>这个程序里的动画时长（毫秒）；<c>null</c> = 跟随全局。</summary>
    [JsonConverter(typeof(LenientNullableIntJsonConverter))]
    public int? GlideMs { get; set; }

    public ScrollAppRule Clone() => new()
    {
        AppPath = AppPath,
        Active = Active,
        StepPixels = StepPixels,
        GlideMs = GlideMs,
    };
}
