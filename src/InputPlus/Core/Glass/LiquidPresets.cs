using InputPlus.Core.Settings;

namespace InputPlus.Core.Glass;

/// <summary>
/// 「液态磨砂」的一套**完整**材质参数。
///
/// 2026-12-14 修：以前三档只写 6 个"三档共用"的滑杆值（而且那 6 个值还一模一样），
/// 其余 7 项渲染时却直接读 <c>QbarOptions.Liquid*</c>（界面下方那排滑杆）。
/// 结果就是：**选薄 / 常规 / 厚，画面都由下面的滑杆决定** —— 换档什么都不动。
///
/// 现在每一档自带全部 20 项（= 10 个滑杆参数 + 10 个只在档位里的光学参数）：
///   · 选预设档：渲染只读档位值，下面的滑杆整块隐藏；
///   · 选「自定义」：20 项里 10 个滑杆参数读 <c>QbarOptions.Liquid*</c>，
///     另外 10 项跟随进入自定义时的基准档（<see cref="QbarOptions.LiquidCustomBase"/>）。
/// </summary>
internal readonly record struct LiquidPreset(
    string Key,
    string Label,
    int Opacity,       // 整体不透明度 %        （滑杆）
    double Blur,       // 模糊强度倍率 0.3~3.0  （滑杆）
    int Frost,         // 磨砂（边缘霜面）%     ← kMaterials.blur_mix
    int Tint,          // 染色浓度 %            ← tint_opacity
    int Refraction,    // 折射 %                ← refr_strength / 80
    int Chroma,        // 色散 %                ← chroma / 32
    int Rim,           // 边缘高光 %            ← highlight / 1.2
    int Adapt,         // 亮度自适应 %          （滑杆）
    int Shadow,        // 投影强度 %            ← shadow_strength / 0.6
    int Lens,          // 透镜压缩 %            （滑杆）
    int Saturation,    // 饱和度 %              ← saturation
    int Brightness,    // 亮度 %                ← brightness
    double Contrast,
    double Grain,
    double InnerShadow,
    double BorderIntensity,
    double BorderWidth,
    double Sheen,
    double ShadowRadius,
    double ShadowOffsetY);

internal static class LiquidPresets
{
    /// <summary>「自定义」档的 key。</summary>
    public const string CustomKey = "custom";

    /// <summary>出厂档位（老配置里没有这个键、或写着不认识的值时都落在这里）。</summary>
    public const string DefaultKey = "regular";

    /* ── 三档数值 = 参考 liquidDX11 `kMaterials[Thin/Regular/Thick]`（glass.cpp:264-267）──
     *
     * v1.7.68 曾经原样抄过这张表，v1.7.69 又以"参考运行时 SetGlobalMaterial() 会把 7 项盖掉"
     * 为由把它们改成了三档相同。那样做的后果就是"三档看起来一模一样、全靠滑杆"。
     * 现在每一档的默认值就是这张表里的**整行**（含那 7 项）：
     *   · tint_opacity → Tint（×100）      · blur_mix → Frost（×100）
     *   · refr_strength → Refraction（/80）· highlight → Rim（/1.2）
     *   · saturation / brightness → %（×100）· shadow_strength → Shadow（/0.6）
     *   · chroma → Chroma（/32，见 LiquidRuntime.ChromaMax）
     * 参考表里没有的 4 项滑杆参数：
     *   · Opacity = 100（窗口整层 alpha，三档都不省）
     *   · Blur = 1.0（模糊金字塔倍率，1 = 参考运行期）
     *   · Adapt = 0、Lens = 100（参考运行期 lens 1.0 开）
     * 它们每档都写全，所以预设档**不读**任何 q.Liquid* 字段。 */

    /// <summary>kMaterials[0] —— 薄雾玻璃：浅、亮、颜色透，边缘光最弱。</summary>
    public static readonly LiquidPreset Thin = new(
        "thin", "薄（薄雾玻璃）",
        Opacity: 100, Blur: 1.0, Frost: 28, Tint: 30, Refraction: 20, Chroma: 3, Rim: 35,
        Adapt: 0, Shadow: 13, Lens: 100,
        Saturation: 165, Brightness: 5,
        Contrast: 1.04, Grain: 0.012, InnerShadow: 0.12, BorderIntensity: 0.18,
        BorderWidth: 1.4, Sheen: 0.45, ShadowRadius: 28, ShadowOffsetY: 9);

    /// <summary>kMaterials[1] —— 清透液态（参考默认）：0 染色 / 0 磨砂，靠折射和边缘光撑厚度。</summary>
    public static readonly LiquidPreset Regular = new(
        "regular", "常规（清透液态，参考默认）",
        Opacity: 100, Blur: 1.0, Frost: 0, Tint: 0, Refraction: 50, Chroma: 19, Rim: 83,
        Adapt: 0, Shadow: 100, Lens: 100,
        Saturation: 50, Brightness: 5,
        Contrast: 1.04, Grain: 0.010, InnerShadow: 0.14, BorderIntensity: 0.20,
        BorderWidth: 1.4, Sheen: 0.40, ShadowRadius: 46, ShadowOffsetY: 16);

    /// <summary>kMaterials[2] —— 厚玻璃：深色、粗霜面、宽斜切，投影和内阴影都最重。</summary>
    public static readonly LiquidPreset Thick = new(
        "thick", "厚（厚玻璃）",
        Opacity: 100, Blur: 1.0, Frost: 58, Tint: 52, Refraction: 33, Chroma: 6, Rim: 46,
        Adapt: 0, Shadow: 30, Lens: 100,
        Saturation: 165, Brightness: 4,
        Contrast: 1.04, Grain: 0.008, InnerShadow: 0.16, BorderIntensity: 0.22,
        BorderWidth: 1.4, Sheen: 0.50, ShadowRadius: 52, ShadowOffsetY: 20);

    public static LiquidPreset[] All { get; } = { Thin, Regular, Thick };

    /// <summary>把任意配置值收成四个合法档位之一（不认识的一律回常规，不抛异常）。</summary>
    public static string NormalizeKey(string? key) => key?.Trim().ToLowerInvariant() switch
    {
        "thin" => "thin",
        "thick" => "thick",
        CustomKey => CustomKey,
        _ => DefaultKey,
    };

    public static bool IsCustom(string? key) => NormalizeKey(key) == CustomKey;

    /// <summary>三档预设（不含自定义）。传 "custom" 或空值时退回常规档，只作兜底基准用。</summary>
    public static LiquidPreset For(string? key) => key?.Trim().ToLowerInvariant() switch
    {
        "thin" => Thin,
        "thick" => Thick,
        _ => Regular,
    };

    /// <summary>
    /// 当前生效的**整套**液态参数（纯函数，渲染与自检共用这一个入口）。
    ///
    /// 预设档：直接返回档位表里的完整值，**完全忽略** q.Liquid*；
    /// 自定义档：10 个滑杆项取 q.Liquid*（夹回合法区间，防手改配置越界），
    /// 其余 10 个光学项取基准档 <see cref="QbarOptions.LiquidCustomBase"/>。
    /// </summary>
    public static LiquidPreset Resolve(QbarOptions q)
    {
        if (!IsCustom(q.LiquidPreset)) return For(q.LiquidPreset);
        LiquidPreset b = For(q.LiquidCustomBase);
        return new LiquidPreset(
            CustomKey, "自定义",
            Opacity: ClampInt(q.LiquidOpacity, 20, 100),
            Blur: ClampDouble(q.LiquidBlur, 0.3, 3.0),
            Frost: ClampInt(q.LiquidFrost, 0, 100),
            Tint: ClampInt(q.LiquidTint, 0, 100),
            Refraction: ClampInt(q.LiquidRefraction, 0, 100),
            Chroma: ClampInt(q.LiquidChroma, 0, 100),
            Rim: ClampInt(q.LiquidRim, 0, 100),
            Adapt: ClampInt(q.LiquidAdapt, 0, 100),
            Shadow: ClampInt(q.LiquidShadow, 0, 100),
            Lens: ClampInt(q.LiquidLens, 0, 100),
            Saturation: b.Saturation,
            Brightness: b.Brightness,
            Contrast: b.Contrast,
            Grain: b.Grain,
            InnerShadow: b.InnerShadow,
            BorderIntensity: b.BorderIntensity,
            BorderWidth: b.BorderWidth,
            Sheen: b.Sheen,
            ShadowRadius: b.ShadowRadius,
            ShadowOffsetY: b.ShadowOffsetY);
    }

    /// <summary>
    /// 从某个预设档切进「自定义」时调用：把该档的**完整**参数抄进 q.Liquid* 滑杆字段，
    /// 并把 <see cref="QbarOptions.LiquidCustomBase"/> 记为这一档。
    ///
    /// 为什么要抄：切过去的一瞬间画面不能跳 —— 用户点「自定义」是想在**眼前这套**
    /// 上微调，而不是被扔回一套不相干的出厂值。
    /// </summary>
    public static void SeedCustomFrom(QbarOptions q, string? presetKey)
    {
        LiquidPreset p = For(presetKey);
        q.LiquidCustomBase = p.Key;
        q.LiquidOpacity = p.Opacity;
        q.LiquidBlur = p.Blur;
        q.LiquidFrost = p.Frost;
        q.LiquidTint = p.Tint;
        q.LiquidRefraction = p.Refraction;
        q.LiquidChroma = p.Chroma;
        q.LiquidRim = p.Rim;
        q.LiquidAdapt = p.Adapt;
        q.LiquidShadow = p.Shadow;
        q.LiquidLens = p.Lens;
    }

    private static int ClampInt(int v, int lo, int hi) => v < lo ? lo : v > hi ? hi : v;

    private static double ClampDouble(double v, double lo, double hi) =>
        double.IsNaN(v) ? lo : v < lo ? lo : v > hi ? hi : v;
}
