using System;
using System.Runtime.InteropServices;

namespace InputPlus.Core.Glass;

/// <summary>
/// 「液态磨砂」玻璃层的托管入口（原生实现见 <c>src/ipglass</c>，Rust cdylib）。
///
/// 为什么是原生：这一层要做的事是 **DXGI Desktop Duplication 抓桌面 → D3D11 上跑
/// Dual Kawase 模糊 → HLSL 合成（染色/边缘高光/圆角裁切）→ 回读贴到窗口**。
/// WPF 那边没有桌面复制的接口，用 WinRT <c>Windows.Graphics.Capture</c> 又会把
/// 25MB 的 SDK 投影拖进单文件发布（见 BUILD.md 里的取舍），所以单独编一个
/// 150KB 的 dll，托管侧只管创建/定位/显隐。
///
/// 关键约束（都踩过）：
///   · 玻璃窗口必须 **WS_EX_NOACTIVATE + 排在 Qbar 正下方**，否则会抢焦点、或者把字盖住；
///   · 必须 SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE)，否则会把自己拍进背景，
///     越模糊越糊成一团；
///   · 失败要能整体退化成默认主题 —— 锁屏 / 远程桌面 / 某些显卡驱动下
///     DuplicateOutput 会直接 ACCESS_LOST。
/// </summary>
internal static class LiquidGlass
{
    private const string Dll = "ipglass.dll";

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr ipglass_create();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void ipglass_destroy(IntPtr g);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void ipglass_attach_qbar(IntPtr g, IntPtr qbar);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void ipglass_set_rect(IntPtr g, int x, int y, uint w, uint h);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void ipglass_set_visible(IntPtr g, int visible);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void ipglass_set_params(IntPtr g, uint tintArgb, float blur, float rim, float radius);

    /// <summary>
    /// 整套材质。字段顺序**必须**和 Rust 侧 `ipglass::MaterialDesc` 完全一致
    /// （见 src/ipglass/src/lib.rs）：两边都是 `#[repr(C)]` / Sequential 的裸 f32 序列，
    /// 加字段只能加在末尾，否则后面的全部错位 —— 症状是"某个滑杆拖到底才有一点点变化"。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct MaterialDesc
    {
        public float TintR, TintG, TintB, TintOpacity;
        public float Blur, Frost, RadiusPx, Saturation;
        public float Brightness, Contrast, Grain, RefrStrength;
        public float RefrBand, Chroma, Highlight, InnerShadow;
        public float BorderIntensity, BorderWidth, Bevel, FresnelExp;
        public float Sheen, LightX, LightY, Liquid;
        public float Opacity, Adapt, AdaptTh, AdaptW;
        /// <summary>投影：强度 / 半径（像素） / 纵向偏移（像素）。</summary>
        public float ShadowStrength, ShadowRadius, ShadowOffsetY;
        /// <summary>透镜压缩（参考实现默认 0 = 关闭）。</summary>
        public float LensAmount;
        /// <summary>投影横向偏移（参考实现 `shadow_off_x`，默认 0）。</summary>
        public float ShadowOffsetX;
        /// <summary>
        /// 斜切强度（参考实现 `bevel_tilt`，默认 **2.6**）。
        /// 它乘在法线上：漏掉这一项，菲涅尔/边缘折射只有参考的 1/2.6，玻璃看起来是"薄塑料"。
        /// </summary>
        public float BevelTilt;
        /// <summary>边缘饱和提升（参考实现 `sat_pop`，默认 **1.4**）。</summary>
        public float SatPop;

        /* ── 以下 16 项照参考实现 GlassEdgeConfig 补（2026-12-02 第二轮）── */
        /// <summary>圆角超椭圆幂（参考 2.0 = 普通圆角）。</summary>
        public float SquirclePower;
        /// <summary>内阴影强度倍率（参考 0.45）。</summary>
        public float EdgeShadow;
        /// <summary>前向光斑收束指数（参考 1.0）。</summary>
        public float FrontSpread;
        /// <summary>背向光斑收束指数（参考 1.0）。</summary>
        public float BackSpread;
        /// <summary>前向光强度（参考 1.0）。</summary>
        public float FrontAmt;
        /// <summary>背向光强度（参考 0.85）。</summary>
        public float BackAmt;
        /// <summary>镜面高光指数（参考 40）。</summary>
        public float SpecularExp;
        /// <summary>镜面高光强度（参考 1.05）。</summary>
        public float SpecularAmt;
        /// <summary>边缘唇线（参考 0.16）。</summary>
        public float Lip;
        /// <summary>环境轮廓光（参考 0.55）。</summary>
        public float AmbientRim;
        /// <summary>第二盏灯的角度（度，参考 161）。</summary>
        public float Light2AngleDeg;
        /// <summary>第二盏灯的强度（参考 0 = 关）。</summary>
        public float Light2Amt;
        /// <summary>面板主光方向角（度，参考 135）。</summary>
        public float PanelRimAngle;
        /// <summary>沿面板主光方向的收束（参考 1.0）。</summary>
        public float PanelBrSpread;
        /// <summary>沿面板主光方向的柔化（参考 1.0）。</summary>
        public float PanelBrSmooth;
        /// <summary>鼠标跟随高光（参考 0 = 关）。</summary>
        public float CursorGlow;
        /* glow 谐波：沿面板角度的正弦调制（参考默认全 0 → 画面不变） */
        public float GlowWeight;
        public float GlowPhase;
        public float GlowEdge0;
        public float GlowEdge1;
        public float GlowBias;
        public float GlowAnim;

        /* ── 2026-12-02 第三轮：参考里还有、之前整段没搬的 12 项 ──
         * 默认值见 <see cref="LiquidRuntime"/>（glass_config.inc 运行期值）。*/
        /// <summary>第一盏灯的强度（参考 light_intensity 0.474）。</summary>
        public float Light1Amt;
        /// <summary>光源高度（参考 light_height 0.2）。</summary>
        public float LightHeight;
        /// <summary>颗粒倍率（参考 grain_amt 4.0；着色器里是 grain×0.3×该值）。</summary>
        public float GrainAmt;
        /// <summary>sheen 倍率（参考 sheen_amt 1.056）。</summary>
        public float SheenAmt;
        /// <summary>边缘内侧亮带（参考 tbl_fill 2.0）。</summary>
        public float TblFill;
        /// <summary>透镜幂（参考 lens_power 4.0）。</summary>
        public float LensPower;
        /// <summary>透镜曲线 a/b/c/d（参考 1.505 / 2.020 / 2.143 / 3.214）。</summary>
        public float LensA;
        public float LensB;
        public float LensC;
        public float LensD;
        /// <summary>鼠标高光半径（参考 cursor_size 40）。</summary>
        public float CursorSize;
        /// <summary>折射平滑（参考 smooth_refraction 0 = 关）。</summary>
        public float SmoothRefr;
    }

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void ipglass_set_material(IntPtr g, ref MaterialDesc desc);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int ipglass_render(IntPtr g);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr ipglass_last_error(IntPtr g);

    /// <summary>诊断用：回读缓冲里正中心那个像素（BGRA，小端 u32）。</summary>
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern uint ipglass_debug_pixel(IntPtr g);

    public static uint DebugPixel(IntPtr g)
    {
        if (g == IntPtr.Zero) return 0;
        try { return ipglass_debug_pixel(g); } catch { return 0; }
    }

    /// <summary>
    /// 原生层是否可用。
    ///
    /// 不能靠"exe 旁边有没有 ipglass.dll"来判断：发布是**单文件**（IncludeNativeLibrariesForSelfExtract），
    /// 原生库打在主程序里、运行时解压到临时目录再由 DllImport 解析，
    /// 目录里根本没有这个文件。只能真去碰一下入口点、接住 DllNotFoundException。
    /// </summary>
    public static bool Available
    {
        get
        {
            try
            {
                ipglass_last_error(IntPtr.Zero);
                return true;
            }
            catch (DllNotFoundException) { return false; }
            catch (EntryPointNotFoundException) { return false; }
            catch (BadImageFormatException) { return false; }
        }
    }

    public static IntPtr Create()
    {
        try { return ipglass_create(); }
        catch (Exception ex)
        {
            CoreLog.Warn("液态磨砂：创建玻璃层失败（" + ex.GetType().Name + "），本次退回默认主题");
            return IntPtr.Zero;
        }
    }

    public static void Destroy(IntPtr g)
    {
        if (g == IntPtr.Zero) return;
        try { ipglass_destroy(g); } catch { }
    }

    public static void AttachQbar(IntPtr g, IntPtr qbar) => Guard(g, () => ipglass_attach_qbar(g, qbar));

    public static void SetRect(IntPtr g, int x, int y, int w, int h) => Guard(g, () => ipglass_set_rect(g, x, y, (uint)Math.Max(1, w), (uint)Math.Max(1, h)));

    public static void SetVisible(IntPtr g, bool visible) => Guard(g, () => ipglass_set_visible(g, visible ? 1 : 0));

    /// <param name="tintArgb">染色（AARRGGBB），alpha 决定"雾"的厚度。</param>
    /// <param name="blur">模糊强度倍率（0.3~4，1 = 默认）。</param>
    /// <param name="rim">边缘高光强度（0~1）。</param>
    /// <param name="radius">圆角半径（物理像素）。</param>
    public static void SetParams(IntPtr g, uint tintArgb, float blur, float rim, float radius)
        => Guard(g, () => ipglass_set_params(g, tintArgb, blur, rim, radius));

    /// <summary>
    /// 设置整套材质（染色 / 磨砂 / 折射 / 色散 / 边缘光 / 整体透明度 / 亮度自适应）。
    ///
    /// 换成这个入口的原因：老的 <see cref="SetParams"/> 只有 4 个旋钮，
    /// 而"液态玻璃"的观感八成来自折射、色散和基于法线的边缘光 —— 那几项根本没地方传。
    /// </summary>
    public static void SetMaterial(IntPtr g, in MaterialDesc desc)
    {
        if (g == IntPtr.Zero) return;
        try
        {
            var copy = desc;
            ipglass_set_material(g, ref copy);
        }
        catch (EntryPointNotFoundException)
        {
            /* 旧版 ipglass.dll（没有这个导出）：退回 4 参数接口，玻璃照样能画，
             * 只是折射/色散/磨砂这些新项不生效。避免"升级了托管但 dll 是旧的"直接黑屏。 */
            var fallback = desc;   // 拷一份：in 参数不能进 lambda
            uint argb = ((uint)Math.Clamp((int)(fallback.TintOpacity * 255f), 0, 255) << 24)
                        | ((uint)Math.Clamp((int)(fallback.TintR * 255f), 0, 255) << 16)
                        | ((uint)Math.Clamp((int)(fallback.TintG * 255f), 0, 255) << 8)
                        | (uint)Math.Clamp((int)(fallback.TintB * 255f), 0, 255);
            float blur = fallback.Blur;
            float rim = fallback.Highlight / 1.2f;
            float radius = fallback.RadiusPx;
            Guard(g, () => ipglass_set_params(g, argb, blur, rim, radius));
        }
        catch (Exception ex) { CoreLog.Swallow(ex, "液态磨砂：设置材质"); }
    }

    /// <returns>
    /// 0 成功；负数是原生侧的失败码：
    /// <list type="bullet">
    /// <item><c>-1</c> 句柄为空（原生侧）；<c>-1</c> 也是本方法自己的早退值。</item>
    /// <item><c>-2</c> 还没等到第一帧。</item>
    /// <item><c>-3</c> present 失败（出图失败）。</item>
    /// <item><c>-4</c> **原生侧 panic** —— 架构 2.4（2026-12-04）起 <c>extern "C"</c>
    ///       导出都包了 <c>catch_unwind</c>，panic 不再 abort 整个进程，而是回这个码
    ///       （<c>lib.rs:1433 IPGLASS_ERR_PANIC</c> / <c>:1728</c>）。</item>
    /// </list>
    /// </returns>
    /// <remarks>
    /// <c>-4</c> 的行为是安全的：调用方（<c>QbarWindow</c> 的 <c>GlassLoop</c>）判
    /// <c>rc &gt;= 0</c>，<c>-4</c> 落失败分支 —— 连续 30 次才整层撤掉玻璃。也就是说
    /// 单次原生 panic 只会让玻璃晚一帧，比"进程没了"轻几个数量级。
    ///
    /// 但排障时注意：<c>-4</c> 目前**只可能来自 <c>ipglass_render</c>**。其余 6 个
    /// unit 导出（<c>set_rect</c> / <c>set_params</c> / <c>set_material</c> /
    /// <c>set_visible</c> / <c>attach_qbar</c> / <c>destroy</c>）走的是
    /// <c>ffi_guard_unit</c>，panic 只 <c>eprintln!</c> 到 stderr —— 而本进程是
    /// <c>WinExe</c>（无控制台），那行输出不进 <see cref="CoreLog"/>、也不进自检日志。
    /// 所以那 6 个若 panic 是**静默失败**（用户表现是"玻璃参数不生效"），
    /// 这里拿不到 <c>-4</c>，也读不到任何线索。
    /// </remarks>
    public static int Render(IntPtr g)
    {
        if (g == IntPtr.Zero) return -1;
        try { return ipglass_render(g); }
        catch (Exception ex) { CoreLog.Swallow(ex, "液态磨砂：渲染一帧"); return -1; }
    }

    public static string LastError(IntPtr g)
    {
        if (g == IntPtr.Zero) return "";
        try
        {
            IntPtr p = ipglass_last_error(g);
            return p == IntPtr.Zero ? "" : Marshal.PtrToStringAnsi(p) ?? "";
        }
        catch { return ""; }
    }

    private static void Guard(IntPtr g, Action action)
    {
        if (g == IntPtr.Zero) return;
        try { action(); } catch (Exception ex) { CoreLog.Swallow(ex, "液态磨砂：原生调用"); }
    }
}
