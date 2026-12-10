using System;

namespace InputPlus.Core.Glass;

/// <summary>
/// liquidDX11 **运行期**那套材质数值。
///
/// 来源：`examples/example_win32_directx11/src/app/config/glass_config.inc` 的
/// `GlassConfig` 默认值 —— 它每帧被 `main.cpp:373-398` 灌进
/// `SetGlobalMaterial(...)` 和 `SetEdgeConfig(ec)`，**把 kMaterials[] 表和
/// GlassEdgeConfig 结构体默认值盖掉**。
///
/// 为什么单独拿一个类：2026-12-02 之前我们抄的是那两张静态表，于是"数值一项项
/// 对上了、观感还是不一样"—— 参考真正跑的是这一层。现在默认值只有这一个来源，
/// 预设（<see cref="LiquidPresets"/>）和 Qbar 都从这里取，想改口径只改这里。
/// </summary>
internal static class LiquidRuntime
{
    /* ── SetGlobalMaterial 的 7 项（三档在运行期其实是同一套）── */
    public const double TintOpacity = 0.306;
    public const double Saturation = 1.35;
    public const double Refraction = 24.49;
    public const double Chroma = 30.0;
    public const double Rim = 0.485;
    public const double Shadow = 0.046;
    public const double Blur = 1.0;
    public const double Flow = 16.0;

    /* ── GlassEdgeConfig ── */
    public const double FresnelExp = 2.551;
    public const double BevelScale = 1.0;
    public const double Lip = 0.6;
    public const double SpecularExp = 62.42;
    public const double SpecularAmt = 1.071;
    public const double FrontAmt = 1.332;
    public const double BackAmt = 2.281;
    public const double SatPop = 1.439;
    public const double BevelTilt = 0.5;
    public const double LightHeight = 0.2;
    public const double EdgeShadow = 2.0;
    public const double CursorSize = 40.0;
    public const double CursorGlow = 0.0;
    public const double SheenAmt = 1.056;
    public const double GrainAmt = 4.0;
    public const double AmbientRim = 2.0;
    /// <summary>cf. `edge_front_spread = 430.5`，进 shader 前 ×0.01。</summary>
    public const double FrontSpread = 4.305;
    /// <summary>cf. `edge_back_spread = 341.7`，进 shader 前 ×0.01。</summary>
    public const double BackSpread = 3.417;
    /// <summary>cf. `edge_panel_br_spread = 437.7`，进 shader 前 ×0.01。</summary>
    public const double PanelBrSpread = 4.377;
    /// <summary>cf. `edge_panel_br_smooth = 400.0`，进 shader 前 ×0.01。</summary>
    public const double PanelBrSmooth = 4.0;
    public const double PanelRimAngle = 330.6;
    /// <summary>边缘内侧那条亮带（`edge_tbl_fill`，运行期 2.0）。</summary>
    public const double TblFill = 2.0;
    public const double LensAmount = 1.0;
    public const double LensPower = 4.0;
    public const double LensA = 1.505, LensB = 2.020, LensC = 2.143, LensD = 3.214;

    /* ── glow 谐波（呼吸的轮廓光）── */
    public const double GlowWeight = 0.388, GlowPhase = 1.089;
    public const double GlowEdge0 = 0.102, GlowEdge1 = -0.571;
    public const double GlowBias = 0.0, GlowAnim = 0.857;

    /* ── 两盏灯 ── */
    public const double LightAngleDeg = 308.6, LightIntensity = 0.474;
    public const double Light2AngleDeg = 130.4, Light2Intensity = 0.490;

    /// <summary>色散滑杆的 native 上限。参考运行期是 30，夹在 12 就永远追不上。</summary>
    public const double ChromaMax = 32.0;

    /// <summary>
    /// 光方向。参考是 `light_x = sin(θ)`、`light_y = -cos(θ)`（`glass.cpp:439`）；
    /// 之前这里写成 `(cosθ, sinθ)`，等于把整盏灯转了 90° —— 亮的是右端而不是左上。
    /// </summary>
    public static (float X, float Y) LightDir()
    {
        double th = LightAngleDeg * Math.PI / 180.0;
        return ((float)Math.Sin(th), (float)-Math.Cos(th));
    }

    /* ── 滑杆口径换算：界面是 0~100 的整数百分比，native 侧是物理量 ── */
    public static int PercentOf(double v, double max) => (int)Math.Round(Math.Clamp(v / max * 100.0, 0, 100));
    public static double FromPercent(int p, double max) => Math.Clamp(p / 100.0 * max, 0, max);

    public static int TintPercent => PercentOf(TintOpacity, 1.0);         // 31
    public static int RefractionPercent => PercentOf(Refraction, 80.0);   // 31
    public static int ChromaPercent => PercentOf(Chroma, ChromaMax);      // 94
    public static int RimPercent => PercentOf(Rim, 1.2);                  // 40
    public static int ShadowPercent => PercentOf(Shadow, 0.6);            // 8

    /// <summary>
    /// 「浮层阴影」开关 × 「投影」滑杆 → 着色器真正吃的 <c>shadow_strength</c>。
    ///
    /// 为什么是二元组而不是只读滑杆：投影和别的光学量不一样 —— 它是**唯一一种
    /// 会画到面板外面去的像素**。用户说"我不要那圈灰"时必须能一次清零，
    /// 而不是让他先把滑杆拖到 0、下次换档位又被预设改回来（预设里 Shadow 恒为 8）。
    ///
    /// 抽成纯函数是为了能离线自检：`(false, 100) → 0`、`(true, 100) → 0.6`。
    /// 直接在窗口里 `? :` 一句就没人能测它了。
    /// </summary>
    public static float ShadowStrength(bool enabled, int percent)
        => enabled ? (float)FromPercent(percent, 0.6) : 0f;
}
