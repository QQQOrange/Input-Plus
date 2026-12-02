namespace InputPlus.Core.Glass;

/// <summary>
/// 「液态磨砂」的三套材质预设。**数值直接取自参考实现 liquidDX11 的
/// `kMaterials[Thin / Regular / Thick]`**（`glass.cpp:264-271`），按下面的单位换算：
///
///   · tint_opacity → 染色 %（×100）
///   · blur_mix     → 磨砂 %（×100）
///   · refr_strength→ 折射 %（/80×100）
///   · chroma       → 色散 %（/12×100）
///   · highlight    → 边缘高光 %（/1.2×100）
///   · saturation / brightness → %（×100）
///   · shadow_strength → 投影 %（/0.6×100）
///
/// 2026-12-02 之前这三组是"故意拉开间距"的改版（常规档饱和度被改成 100%），
/// 用户要求与参考配置一致，这一版全部改回 kMaterials 的原始数值。
///
/// 字段单位统一成界面滑杆的口径（百分比 / 百分数），这样预设可以直接填进滑杆，
/// 用户拖过之后就是"从这套预设出发的微调"，不会因为两套单位不同而打架。
/// </summary>
internal readonly record struct LiquidPreset(
    string Key,
    string Label,
    int Tint,          // 染色浓度 %          ← tint_opacity × 100
    int Frost,         // 磨砂 %              ← blur_mix × 100
    int Refraction,    // 折射 %              ← refr_strength / 80 × 100
    int Chroma,        // 色散 %              ← chroma / 12 × 100
    int Rim,           // 边缘高光 %          ← highlight / 1.2 × 100
    int Saturation,    // 饱和度 %            ← saturation × 100
    int Brightness,    // 亮度 %              ← brightness × 100
    int Shadow,        // 投影强度 %          ← shadow_strength / 0.6 × 100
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
    /// <summary>kMaterials[0] —— 薄雾玻璃：浅、亮、颜色透，边缘光最弱。</summary>
    public static readonly LiquidPreset Thin = new(
        "thin", "薄（薄雾玻璃）",
        Tint: 30, Frost: 28, Refraction: 20, Chroma: 8, Rim: 35,
        Saturation: 165, Brightness: 5, Shadow: 13,
        Contrast: 1.04, Grain: 0.012, InnerShadow: 0.12, BorderIntensity: 0.18,
        BorderWidth: 1.4, Sheen: 0.45, ShadowRadius: 28, ShadowOffsetY: 9);

    /// <summary>kMaterials[1] —— 清透液态玻璃：0 染色 / 0 磨砂，靠折射和边缘光撑厚度。</summary>
    public static readonly LiquidPreset Regular = new(
        "regular", "常规（清透液态，参考默认）",
        Tint: 0, Frost: 0, Refraction: 50, Chroma: 50, Rim: 83,
        Saturation: 50, Brightness: 5, Shadow: 100,
        Contrast: 1.04, Grain: 0.010, InnerShadow: 0.14, BorderIntensity: 0.20,
        BorderWidth: 1.4, Sheen: 0.40, ShadowRadius: 46, ShadowOffsetY: 16);

    /// <summary>kMaterials[2] —— 厚玻璃：深色、粗霜面、宽斜切，投影和内阴影都最重。</summary>
    public static readonly LiquidPreset Thick = new(
        "thick", "厚（厚玻璃）",
        Tint: 52, Frost: 58, Refraction: 33, Chroma: 15, Rim: 46,
        Saturation: 165, Brightness: 4, Shadow: 30,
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
