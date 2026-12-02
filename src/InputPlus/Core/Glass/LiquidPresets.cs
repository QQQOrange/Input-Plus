namespace InputPlus.Core.Glass;

/// <summary>
/// 「液态磨砂」的三套材质档位。
///
/// **数值来源改了（2026-12-02 第三轮）**：以前抄的是 liquidDX11 的 `kMaterials[]`
/// 静态表，但参考一开跑就被 `SetGlobalMaterial()` 覆盖 —— 染色/饱和/折射/色散/
/// 边缘高光/投影/磨砂这 7 项**三档其实是同一个值**。所以现在：
///
///   · 这 7 项取 <see cref="LiquidRuntime"/>（运行期配置），三档一致；
///   · 剩下 9 项（亮度/对比/颗粒/内阴影/描边/宽度/sheen/投影半径/投影偏移）
///     运行期不覆盖，仍按 kMaterials 的 Thin / Regular / Thick 各走各的。
///
/// 结果就是参考真实的样子：三档之间只差"亮度、颗粒、内阴影、描边、投影"这一层
/// 很细的性格差异，不再有"薄档染色 30%、常规档 0%"那种大跳。
/// </summary>
internal readonly record struct LiquidPreset(
    string Key,
    string Label,
    int Tint,          // 染色浓度 %          ← tint_opacity
    int Frost,         // 磨砂（边缘霜面）%   ← 乘在 erUse 上的增益
    int Refraction,    // 折射 %              ← refr_strength / 80
    int Chroma,        // 色散 %              ← chroma / 32
    int Rim,           // 边缘高光 %          ← highlight / 1.2
    int Saturation,    // 饱和度 %            ← saturation
    int Brightness,    // 亮度 %              ← brightness
    int Shadow,        // 投影强度 %          ← shadow_strength / 0.6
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
    /* 运行期三档共用的 7 项（见类注释）。 */
    private const int SharedTint = 31;        // 0.306
    private const int SharedFrost = 100;      // 1.0 = 整条边缘带都霜
    private const int SharedRefraction = 31;  // 24.49 / 80
    private const int SharedChroma = 94;      // 30 / 32
    private const int SharedRim = 40;         // 0.485 / 1.2
    private const int SharedSaturation = 135; // 1.35
    private const int SharedShadow = 8;       // 0.046 / 0.6

    /// <summary>kMaterials[0] —— 薄雾玻璃：颗粒最粗、投影最近，边缘更"散"。</summary>
    public static readonly LiquidPreset Thin = new(
        "thin", "薄（薄雾玻璃）",
        Tint: SharedTint, Frost: SharedFrost, Refraction: SharedRefraction, Chroma: SharedChroma,
        Rim: SharedRim, Saturation: SharedSaturation, Brightness: 5, Shadow: SharedShadow,
        Contrast: 1.04, Grain: 0.012, InnerShadow: 0.12, BorderIntensity: 0.18,
        BorderWidth: 1.4, Sheen: 0.45, ShadowRadius: 28, ShadowOffsetY: 9);

    /// <summary>kMaterials[1] —— 常规（参考默认）：内阴影居中、投影最远。</summary>
    public static readonly LiquidPreset Regular = new(
        "regular", "常规（参考默认）",
        Tint: SharedTint, Frost: SharedFrost, Refraction: SharedRefraction, Chroma: SharedChroma,
        Rim: SharedRim, Saturation: SharedSaturation, Brightness: 5, Shadow: SharedShadow,
        Contrast: 1.04, Grain: 0.010, InnerShadow: 0.14, BorderIntensity: 0.20,
        BorderWidth: 1.4, Sheen: 0.40, ShadowRadius: 46, ShadowOffsetY: 16);

    /// <summary>kMaterials[2] —— 厚玻璃：亮度更低、颗粒更细、描边与投影最重。</summary>
    public static readonly LiquidPreset Thick = new(
        "thick", "厚（厚玻璃）",
        Tint: SharedTint, Frost: SharedFrost, Refraction: SharedRefraction, Chroma: SharedChroma,
        Rim: SharedRim, Saturation: SharedSaturation, Brightness: 4, Shadow: SharedShadow,
        Contrast: 1.04, Grain: 0.008, InnerShadow: 0.16, BorderIntensity: 0.22,
        BorderWidth: 1.4, Sheen: 0.50, ShadowRadius: 52, ShadowOffsetY: 20);

    public static LiquidPreset For(string? key) => key?.Trim().ToLowerInvariant() switch
    {
        "thin" => Thin,
        "thick" => Thick,
        _ => Regular,
    };

    public static LiquidPreset[] All { get; } = { Thin, Regular, Thick };
}
