using System;
using System.Runtime.InteropServices;
using InputPlus.Core.Glass;

namespace InputPlus;

/// <summary>
/// 自检：液态磨砂在**高 DPI 屏**上的缩放归一。
///
/// 背景（用户看到的症状）：150% / 200% 缩放的笔记本上，Qbar 面板的圆角、折射、
/// 边缘带、投影都只有该有的 2/3~1/2 —— 整块玻璃看起来"薄了、糊在边上"，
/// 而 100% 的外接屏上完全正常。根因是原生侧的几何**全在物理像素空间**算
/// （`rect_px` / `hs` / `d` 都是物理像素），而材质里填的是逻辑像素、
/// 着色器里还有一批"内置像素常量"（44 / 5 / 24 / 25 / 90 / 6 / 5 …）。
/// 只有圆角当年跟了 DPI，于是"圆角和其它一切不同步"。
///
/// 修法不是逐处补乘，而是只留**一个** choke point：原生 `MaterialDesc::apply_to`
/// 把所有逻辑像素字段统一乘一次 dpi，着色器里的内置常量乘 `DPI` 宏。
/// 所以这一组自检的验收点也只有两个：
///   1. **1x 时逐字节不变** —— 老机器 / `GlassCli` 的基线不能漂；
///   2. 换 dpi 时 8 个长度量**按倍率线性缩放**，且夹取在乘之前。
///
/// ⚠ 不断言像素 / SDF / 观感（没法自动验）：观感只能靠 150% 屏上肉眼比截图，
/// 本文件只钉"数值换算"这一层。
/// </summary>
public static partial class SelfTest
{
    /// <summary>探针输出的 8 个长度量，顺序与原生 `ipglass_dpi_probe` 写出的顺序一致。</summary>
    private static readonly string[] DpiProbeFields =
    {
        "圆角半径", "折射强度", "折射带宽", "色散",
        "边框宽度", "投影半径", "投影纵向偏移", "鼠标高光半径",
    };

    /// <summary>1x 下的期望值（= <see cref="DpiMat"/> 里填进去的逻辑值）。</summary>
    private static readonly float[] DpiProbeBase = { 8f, 40f, 40f, 6f, 1.4f, 46f, 16f, 40f };

    private static void TestGlassDpi()
    {
        TestGlassDpiLayout();

        if (!GlassSurface.Available)
        {
            Skip("液态磨砂 DPI 换算", "没有 ipglass.dll");
            return;
        }

        /* 旧行为硬约束：1x 下 8 个量必须**逐个等于**填进去的逻辑值。
         * 这条一破，所有既有探针 / 截图基线 / 现场观感都会跟着漂。 */
        var baseline = new float[8];
        CheckEqual("液态磨砂 DPI 探针返回 8 个长度量", GlassSurface.DpiProbe(DpiMat(1f), baseline), 8);
        CheckDpiGroup("液态磨砂 DPI 按 1 倍（旧行为）", 1f, 1f);

        /* 高 DPI：线性缩放。 */
        CheckDpiGroup("液态磨砂 DPI 中等缩放", 1.5f, 1.5f);
        CheckDpiGroup("液态磨砂 DPI 整倍缩放", 2f, 2f);

        /* 没填 = 旧行为（老托管侧 / 老 dll 混用不能变样）。0.01 是哨兵：
         * 它必须落进"没填"，**不能**被夹到 0.5 —— 否则老结构体里的垃圾值会让玻璃缩一半。 */
        CheckDpiGroup("液态磨砂 DPI 未填（0）", 0f, 1f);
        CheckDpiGroup("液态磨砂 DPI 未填（负数）", -1f, 1f);
        CheckDpiGroup("液态磨砂 DPI 未填（哨兵 0.01）", 0.01f, 1f);

        /* 两端夹取：太小/太大的 dpi（远程桌面虚标、用户手改设置文件）不能把玻璃缩没或撑爆。 */
        CheckDpiGroup("液态磨砂 DPI 下限夹取（0.1 → 0.5 倍）", 0.1f, 0.5f);
        CheckDpiGroup("液态磨砂 DPI 上限夹取（99 → 4 倍）", 99f, 4f);

        /* 夹取在**乘之前**：先乘再夹的话 999×2 会被夹到上限 80（完全另一回事）。 */
        var big = DpiMat(2f);
        big.ShadowRadius = 999f;
        big.RadiusPx = 999f;
        var clamped = new float[8];
        GlassSurface.DpiProbe(big, clamped);
        CheckNear("液态磨砂 DPI 先夹取再缩放：投影半径不突破上限", clamped[5], 160f);
        CheckNear("液态磨砂 DPI 先夹取再缩放：圆角半径不突破上限", clamped[0], 128f);

        /* 数组比 8 短：只写前 n 个、返回 n（原生侧 copy_nonoverlapping 的 count 就是 min(n,8)）。 */
        var trio = new float[3];
        CheckEqual("液态磨砂 DPI 探针按数组长度截断", GlassSurface.DpiProbe(DpiMat(2f), trio), 3);
        Check(
            "液态磨砂 DPI 探针截断后前三个值仍按倍率缩放",
            Math.Abs(trio[0] - 16f) < 1e-4f && Math.Abs(trio[1] - 80f) < 1e-4f && Math.Abs(trio[2] - 80f) < 1e-4f,
            $"实际 {trio[0]} / {trio[1]} / {trio[2]}");

        /* 空输入不能抛（自检里抛异常会整份报告断在半路）。 */
        CheckEqual("液态磨砂 DPI 探针：null 数组返回 0", GlassSurface.DpiProbe(DpiMat(1f), null!), 0);
        CheckEqual("液态磨砂 DPI 探针：空数组返回 0", GlassSurface.DpiProbe(DpiMat(1f), Array.Empty<float>()), 0);
    }

    /// <summary>
    /// 结构体一致：字段顺序/数量是跨语言契约，不同步时**不报错**，只花屏。
    ///
    /// 大小对不上说明两边字段增删不同步；`DpiScale` 不在末尾说明有人把新字段插到中间
    /// （那会让它后面所有字段整体错 4 字节，症状是"某个滑杆拖到底才有一点点变化"）。
    /// 老 dll 没有 `ipglass_material_size` 导出时按设计跳过，不算失败。
    /// </summary>
    private static void TestGlassDpiLayout()
    {
        int managed = Marshal.SizeOf<GlassSurface.MaterialDesc>();
        uint native = GlassSurface.MaterialStructSize();
        if (native == 0)
        {
            Skip("液态磨砂 DPI：结构体大小与原生侧一致", "ipglass.dll 没有 ipglass_material_size 导出");
        }
        else
        {
            CheckEqual("液态磨砂 DPI：结构体大小与原生侧一致", managed, (int)native);
        }

        int offset = (int)Marshal.OffsetOf<GlassSurface.MaterialDesc>("DpiScale");
        Check(
            "液态磨砂 DPI：DpiScale 是最后一个字段",
            offset + 4 == managed,
            $"偏移 {offset} + 4 ≠ 结构体大小 {managed}");
    }

    /// <summary>
    /// 一组"按某倍率缩放"的断言：8 个长度量逐个对 `逻辑值 × 倍率`。
    /// 名字只写场景（哪一档），实测值/期望值走 detail，免得名字随数值漂。
    /// </summary>
    private static void CheckDpiGroup(string label, float dpiScale, float mul)
    {
        var got = new float[8];
        GlassSurface.DpiProbe(DpiMat(dpiScale), got);
        for (int i = 0; i < DpiProbeFields.Length; i++)
            CheckNear($"{label}：{DpiProbeFields[i]}", got[i], DpiProbeBase[i] * mul);
    }

    /// <summary>
    /// 一份"完整"的材质（字段照 `GlassCli.Mat`，只把 dpi 当参数）。
    ///
    /// 为什么用完整初始化而不是 `new MaterialDesc()`：探针输出的是 `apply_to` 之后的值，
    /// 而 `apply_to` 有夹取 —— 空结构体（全 0）会被夹到下限，量不出"乘了几倍"这件事。
    /// </summary>
    private static GlassSurface.MaterialDesc DpiMat(float dpiScale) => new()
    {
        TintR = 0.17f, TintG = 0.17f, TintB = 0.21f, TintOpacity = 0.31f,
        Blur = 1f, Frost = 0f, RadiusPx = 8f, Saturation = 1.0f,
        Brightness = 0.05f, Contrast = 1.04f, Grain = 0.010f, RefrStrength = 40f,
        RefrBand = 40f, Chroma = 6f, Highlight = 1.0f, InnerShadow = 0.14f,
        BorderIntensity = 0.20f, BorderWidth = 1.4f, Bevel = 0.6f, FresnelExp = 2.5f,
        Sheen = 0.40f, LightX = 0.9455f, LightY = -0.3256f, Liquid = 0f,
        Opacity = 1.0f, Adapt = 0f, AdaptTh = 0.55f, AdaptW = 0.25f,
        ShadowStrength = 0.6f, ShadowRadius = 46f, ShadowOffsetY = 16f, LensAmount = 0f,
        ShadowOffsetX = 0f, BevelTilt = 2.6f, SatPop = 1.4f,
        SquirclePower = 2.0f, EdgeShadow = 0.45f, FrontSpread = 1f, BackSpread = 1f,
        FrontAmt = 1f, BackAmt = 0.85f, SpecularExp = 40f, SpecularAmt = 1.05f,
        Lip = 0.16f, AmbientRim = 0.55f, Light2AngleDeg = 161f, Light2Amt = 0f,
        PanelRimAngle = 135f, PanelBrSpread = 1f, PanelBrSmooth = 1f, CursorGlow = 0f,
        GlowWeight = 0f, GlowPhase = 0.5f, GlowEdge0 = 0.5f, GlowEdge1 = -0.5f, GlowBias = 0f, GlowAnim = 0f,
        Light1Amt = 0.474f, LightHeight = 0.2f, GrainAmt = 4f, SheenAmt = 1.056f,
        TblFill = 2f, LensPower = 4f, CursorSize = 40f, SmoothRefr = 0f,
        LensA = 1.505f, LensB = 2.020f, LensC = 2.143f, LensD = 3.214f,
        DpiScale = dpiScale,
    };
}
