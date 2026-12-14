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

        /// <summary>
        /// ★ v1.9.39：DPI 缩放（1.0 = 96 DPI；0 / 负 = <b>没填</b>，原生侧按 1.0 处理 ——
        /// 老托管侧 / 老 dll 混用不会变样）。
        ///
        /// 原生侧把它乘到所有"逻辑像素"字段上（圆角 / 折射 / 边框 / 投影 / 鼠标高光），
        /// 着色器里的像素常量也乘它。<b>托管侧只能填逻辑值</b>：两边都乘就是平方。
        /// **必须是最后一个字段**（见 `SelfTest.GlassDpi`）。
        /// </summary>
        public float DpiScale;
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

    /// <summary>设备代次（每次 create / rebuild 各 +1）。</summary>
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int ipglass_device_generation(IntPtr g);

    /// <summary>最近一次设备丢失的 HRESULT（0 = 这一代设备从未丢过）。</summary>
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int ipglass_device_lost_reason(IntPtr g);

    /// <summary>原生侧 `MaterialDesc` 的字节数（结构体字段增删不同步的哨兵）。</summary>
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern uint ipglass_material_size();

    /// <summary>
    /// 诊断：原生侧把 `desc` 做一次 `apply_to`，按固定顺序写
    /// `[圆角, 折射强度, 折射带宽, 色散, 边框宽度, 投影半径, 投影纵向偏移, 鼠标高光半径]`
    /// —— 全是**已经乘过 dpi** 的值。返回实际写入个数（最多 8）。
    /// </summary>
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int ipglass_dpi_probe(ref MaterialDesc desc, float[] outValues, uint count);

    /* ── 以下三个 DXGI 码抄自 dxgi.h（DllImport 拿不到常量，只能写字面量）── */
    private const int DxgiErrorDeviceRemoved = unchecked((int)0x887A0005);
    private const int DxgiErrorDeviceReset   = unchecked((int)0x887A0007);
    private const int DxgiErrorDeviceHung    = unchecked((int)0x887A0006);
    private const int DxgiErrorDriverInternalError = unchecked((int)0x887A0020);

    /// <summary>
    /// 设备代次：每次 `D3D11CreateDevice` 成功都 +1。
    ///
    /// 为什么要看它（TD-09）：设备丢失之后画面会**自己恢复** —— 日志里除了一条 note
    /// 没有任何可见变化，"玻璃刚才黑了一下又好了"和"玻璃一直是好的"在观感上分不出来。
    /// 代次 &gt; 1 就说明这台机器上设备被重建过，也就是图形栈确实不稳
    /// （驱动升级 / TDR / 远程桌面接管）。返回 -1 = 句柄无效 / 导出不存在。
    /// </summary>
    public static int DeviceGeneration(IntPtr g)
    {
        if (g == IntPtr.Zero) return -1;
        try { return ipglass_device_generation(g); }
        catch (EntryPointNotFoundException) { return -1; }   // 旧版 dll 没这个导出
        catch (Exception ex) { CoreLog.Swallow(ex, "液态磨砂：读设备代次"); return -1; }
    }

    /// <summary>
    /// 最近一次设备丢失的 HRESULT（0 = 从未丢过）。
    ///
    /// 与 <see cref="LastError"/> 的区别：`LastError` 是"最近一条 note"，会被后面任何
    /// 一条 note 覆盖（诊断时经常已经被别的话顶掉）；这个值是**只写一次、不会被覆盖**的，
    /// 专门回答"这一代设备为什么被换掉"。
    /// </summary>
    public static int DeviceLostReason(IntPtr g)
    {
        if (g == IntPtr.Zero) return 0;
        try { return ipglass_device_lost_reason(g); }
        catch (EntryPointNotFoundException) { return 0; }
        catch (Exception ex) { CoreLog.Swallow(ex, "液态磨砂：读设备丢失原因"); return 0; }
    }

    /// <summary>
    /// 原生侧 `MaterialDesc` 的字节数（0 = dll 没有这个导出 / 原生层不可用）。
    ///
    /// 自检拿它和 `Marshal.SizeOf&lt;MaterialDesc&gt;()` 对：两边字段增删不同步时**不会报错**，
    /// 症状是花屏 / 越界 / "某个滑杆拖到底才有一点点变化"，只有这个数能当哨兵。
    /// </summary>
    internal static uint MaterialStructSize()
    {
        try { return ipglass_material_size(); }
        catch (EntryPointNotFoundException) { return 0; }   // 旧版 dll 没这个导出
        catch (Exception) { return 0; }
    }

    /// <summary>
    /// 诊断用：让原生侧把 <paramref name="desc"/> 做一次 `apply_to`，按固定顺序回填
    /// `[圆角, 折射强度, 折射带宽, 色散, 边框宽度, 投影半径, 投影纵向偏移, 鼠标高光半径]`
    /// —— 全是**已经乘过 dpi** 的值。返回实际写入个数；失败返回 0。
    ///
    /// 存在的理由：DPI 换算只有一个 choke point（原生 `apply_to`），这里就是它唯一
    /// 可被托管侧断言到的出口 —— 否则"逻辑像素到底乘了几次"只能靠肉眼比截图。
    /// </summary>
    internal static int DpiProbe(in MaterialDesc desc, float[] outValues)
    {
        if (outValues == null || outValues.Length == 0) return 0;
        var copy = desc;   // in 参数不能直接按 ref 传
        try { return ipglass_dpi_probe(ref copy, outValues, (uint)Math.Min(outValues.Length, 8)); }
        catch (EntryPointNotFoundException) { return 0; }   // 旧版 dll 没这个导出
        catch (Exception) { return 0; }
    }

    /// <summary>把设备丢失的 HRESULT 翻成人话（诊断输出用）。</summary>
    public static string DescribeDeviceLost(int hr) => hr switch
    {
        0 => "无",
        DxgiErrorDeviceRemoved => $"DEVICE_REMOVED (0x{hr:X8}) —— 驱动升级/休眠唤醒/TDR/切显卡",
        DxgiErrorDeviceReset => $"DEVICE_RESET (0x{hr:X8}) —— 驱动被重置",
        DxgiErrorDeviceHung => $"DEVICE_HUNG (0x{hr:X8}) —— GPU 挂起（通常是 TDR）",
        DxgiErrorDriverInternalError => $"DRIVER_INTERNAL_ERROR (0x{hr:X8}) —— 驱动内部错误",
        _ => $"0x{hr:X8}",
    };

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

    /// <summary>
    /// 一帧的判定：**合成的结果**分成三档（TD-09，2026-12-05）。
    ///
    /// 为什么必须分三档：原生侧 `ipglass_render` 以前只有"0 = 成功"和"负数 = 失败"。
    /// 于是"这一拍不需要合成"（画面本来就是对的）也只能回 0 —— 而 0 在调用方那里
    /// 会被当成成功并**重置**失败计数。设备丢失之后 `capture()` 每拍都失败、
    /// `needs_compose` 永远是 false，于是每拍都回 0（"成功"）：
    /// 面板**永久**没有背景，而那条"连续 30 帧失败就退回默认材质"的兜底
    /// 一次也数不到失败 —— 它是死代码。用户看到的就是
    /// 「液态磨砂突然没了，日志一片安静，重开程序才好」。
    /// </summary>
    public enum GlassFrameVerdict
    {
        /// <summary>`rc == 0`：**真的画出了新帧**。可以重置失败计数、可以认为玻璃是活的。</summary>
        Composed,

        /// <summary>
        /// `rc == 1`：这一拍**不需要合成**（`needs_compose == false` / 不可见）。
        /// 没做事、也没出错 —— 既不能重置失败计数，也不能累加。
        /// </summary>
        Skipped,

        /// <summary>负数码 / 未知值：失败。累加失败计数，到阈值就整层退回默认材质。</summary>
        Failed,
    }

    /// <summary>
    /// 把 <see cref="Render"/> 的返回码翻成 <see cref="GlassFrameVerdict"/>。
    ///
    /// 抽成**纯函数**的理由：这是"原生侧返回码 ↔ 托管侧动作"的唯一判据，
    /// 而它以前是散在 `QbarWindow.GlassLoop` 里的一个 `if (rc >= 0)` ——
    /// 那正是本缺陷的所在地（"没干活"被判成了"成功"）。纯函数才断言得动，
    /// 断言在 `SelfTest.GlassRender.cs`（`TestGlassRenderVerdict`）。
    ///
    /// 返回码表（原生侧 `src/ipglass/src/lib.rs`）：
    /// <list type="table">
    /// <item><term>0</term><description>合成了新帧 → <see cref="GlassFrameVerdict.Composed"/></description></item>
    /// <item><term>1</term><description>不需要合成 → <see cref="GlassFrameVerdict.Skipped"/></description></item>
    /// <item><term>-1</term><description>句柄为空 → Failed</description></item>
    /// <item><term>-2</term><description>还没等到第一帧（桌面复制一次都没成功）→ Failed</description></item>
    /// <item><term>-3</term><description>present 失败（合成完了贴不上去）→ Failed</description></item>
    /// <item><term>-4</term><description>原生侧 panic（`catch_unwind` 拦下）→ Failed</description></item>
    /// <item><term>-5</term><description>设备丢失且**重建失败** → Failed</description></item>
    /// <item><term>-6</term><description>**抓不到桌面**（锁屏 / 远程桌面 / 别的进程占着输出）→ Failed</description></item>
    /// <item><term>其它</term><description>未知值（包括 2 以上的正数）一律按 Failed —— 宁可多撤一层，也不要拿未知码当成功</description></item>
    /// </list>
    /// </summary>
    internal static GlassFrameVerdict Classify(int rc) => rc switch
    {
        0 => GlassFrameVerdict.Composed,
        1 => GlassFrameVerdict.Skipped,
        _ => GlassFrameVerdict.Failed,
    };

    /// <summary>
    /// 渲染一帧，并把返回值翻成三档判定。
    ///
    /// 用法与 <see cref="Render"/> 完全一样，只是**不再允许**调用方自己写 `rc >= 0` ——
    /// 那个判据在 TD-09 里是错的（把"没干活"算成"成功"）。
    /// </summary>
    public static GlassFrameVerdict RenderVerdict(IntPtr g) => Classify(Render(g));

    /// <summary>这一拍**真的画出了新帧**吗（`rc == 0`）。</summary>
    /// <remarks>
    /// 给不方便写枚举名的调用点（`QbarWindow.GlassLoop` 里那段首帧逻辑）留的糖。
    /// 注意它和"成功"不完全等价：`1`（不需要合成）返回 <c>false</c> —— 这正是要的，
    /// 首帧判定必须等一次**真的合成**。
    /// </remarks>
    public static bool IsComposed(int rc) => Classify(rc) == GlassFrameVerdict.Composed;

    /// <returns>
    /// 三档返回码：<c>0</c> 合成了新帧 / <c>1</c> 这一拍不需要合成 / 负数码 = 失败。
    /// 负数码的逐条含义见 <see cref="Classify"/> 的表格。
    /// </returns>
    /// <remarks>
    /// ★ 2026-12-05（TD-09）语义变更，调用方必须一起改：
    /// <list type="bullet">
    /// <item>以前只判 <c>rc &gt;= 0</c> 是不够的 —— <c>1</c>（"不需要合成"）不属于成功，
    /// 它**不能**重置失败计数。请改用 <see cref="Classify"/> 或 <see cref="RenderVerdict"/>。</item>
    /// <item><c>-4</c> 仍然是"原生侧 panic"；<c>-5</c>（设备丢失且重建失败）与
    /// <c>-6</c>（抓不到桌面）是**新增**的码，既有码一个都没有重新编号。</item>
    /// <item><c>-4</c> 只能来自 <c>ipglass_render</c>：其余 6 个 unit 导出
    /// （<c>set_rect</c> / <c>set_params</c> / <c>set_material</c> / <c>set_visible</c> /
    /// <c>attach_qbar</c> / <c>destroy</c>）走的是 <c>ffi_guard_unit</c>，panic 只
    /// <c>eprintln!</c> 到 stderr —— 而本进程是 <c>WinExe</c>（无控制台），那行输出
    /// 不进 <see cref="CoreLog"/>、也不进自检日志。所以那 6 个若 panic 是**静默失败**
    /// （用户表现是"玻璃参数不生效"），这里拿不到 <c>-4</c>，也读不到任何线索。</item>
    /// </list>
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
