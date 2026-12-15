// ipglass — Qbar「液态磨砂」玻璃层（原生窗口 + D3D11 桌面复制 + Dual Kawase 模糊）
//
// 设计要点（照 liquidDX11 的路子，但按 InputPlus 的场景裁剪）：
//   * 自己开一个无激活的置顶窗口，**排在 Qbar 窗口正下方一档**（SetWindowPos 的 hWndInsertAfter
//     直接给 Qbar 的 hwnd），所以 WPF 那层只管画字，玻璃这层只管画背景；
//   * 背景来自 DXGI Desktop Duplication（不是 DWM 模糊，绕开 Win11 26H1 上已退化的 accent API）；
//   * 模糊用 Dual Kawase（6 级降采样 + 5 级升采样），和 liquidDX11 的 backdrop.cpp 同一套；
//   * 合成（染色 / 边缘高光 / 内阴影）走一个 HLSL 像素着色器；
//   * 出图方式：渲染到离屏纹理 → staging 回读 → GDI StretchDIBits 贴到窗口 DC。
//     不用 swapchain / DComp：Qbar 是"弹出→几秒→收起"的窗口，十几帧每秒的回读完全够，
//     换来的是没有 present 队列、没有 DComp 交互，出图延迟稳定一帧。
//
// 所有坐标一律**物理像素**（进程是 per-monitor DPI aware，WPF 那边自己换算好再传进来）。

use std::panic::{catch_unwind, AssertUnwindSafe};
use std::sync::Mutex;
use windows::core::PCWSTR;
use windows::Win32::Foundation::{HWND, LPARAM, LRESULT, WPARAM};
use windows::Win32::Foundation::POINT;

use windows::Win32::Graphics::Direct3D11::*;
use windows::Win32::Graphics::Dxgi::*;
use windows::Win32::UI::WindowsAndMessaging::*;

/* ★ TD-10：`lib.rs` 原本 2400 余行，同时承载四件事（设备 / 抓帧 / 合成 / 上屏）。
 * 拆成三个子模块，`lib.rs` 只留"合成"与跨代状态：
 *   · `device`     —— 一代 D3D11 设备与它上面的全部资源（换设备成套重来）；
 *   · `duplicator` —— 桌面复制会话与取帧；
 *   · `presenter`  —— 上屏。
 * 三者共用的 `Target` / `DeviceCtx` / `CaptureOutcome` 等留在本文件。 */
mod device;
mod duplicator;
mod presenter;
mod shaders;

use device::DeviceCtx;
use duplicator::Duplicator;
use presenter::Presenter;

const WDA_EXCLUDEFROMCAPTURE: u32 = 0x11;
const CLASS_NAME: &str = "InputPlus.LiquidGlass";
const DOWN_LEVELS: usize = 6;
const UP_LEVELS: usize = 5;

/// 面板四周留给投影的**基准**边距（逻辑像素）：物理值 = `round(SHADOW_PAD × dpi)`，
/// 见 `Glass::pad_px`。
///
/// 玻璃窗口比 Qbar 面板**大一圈**：阴影要画在面板外面，而窗口就是我们的画布。
/// 80 而不是 64：Thick 档 `shadow_radius=52 + offset_y=20 = 72`，旧的 64 本来就已经
/// 把投影下沿切掉约 8px（基准值按 100% 缩放算，所以旧值在小 DPI 上也偏小）。
const SHADOW_PAD: i32 = 80;

/// 合成常量缓冲。
///
/// ★ 严格按 **float4 槽位** 排：HLSL 的 cbuffer 打包规则是"成员不跨 16 字节边界"，
/// 而 Rust 的 `#[repr(C)]` 是紧凑排布。混着写 float2 / float 的时候两边很容易差
/// 4~8 字节，症状是"某个滑杆拖到底才有一点点变化"（值落进了隔壁字段）。
/// 全 float4 之后两边都是 16 字节一步，永远不会错位。
///
/// 默认值**直接抄参考实现的 Thin 材质**（liquidDX11 `kMaterials[0]`）：
/// blur_mix .28 / sat 1.65 / bright .05 / contrast 1.04 / tint(.17,.17,.21) @ .30 /
/// grain .012 / refr 16 / refr_band 20 / highlight .42 / inner_shadow .12 /
/// border .18 × 1.4 / sheen .45 / chroma 1.0。先让"什么都不调"就是参考的样子。
#[repr(C)]
#[derive(Clone, Copy)]
struct ComposeParams {
    uv_origin: [f32; 2],
    uv_scale: [f32; 2],
    tint: [f32; 4],     // rgb = 染色, a = 染色不透明度
    rect_px: [f32; 2],
    radius_px: f32,
    blur_mix: f32,      // 磨砂强度
    mat0: [f32; 4],     // saturation brightness contrast grain
    mat1: [f32; 4],     // refr_strength refr_band chroma highlight
    mat2: [f32; 4],     // inner_shadow border_intensity border_width bevel
    mat3: [f32; 4],     // fresnel_exp sheen light_x light_y
    mat4: [f32; 4],     // time liquid opacity adapt
    mat5: [f32; 4],     // adapt_th adapt_w pad_x pad_y
    mat6: [f32; 4],     // shadow_strength shadow_radius shadow_offset_y lens_amount
    /// x = 基础模糊混合：模糊滑杆 → heavy / soft 的插值权重（0 = 几乎原样，1 = 完整模糊）。
    /// 以前这个权重是拿"磨砂"当的，所以磨砂=0 时模糊滑杆完全不影响画面。
    mat7: [f32; 4],     // base_mix shadow_off_x bevel_tilt sat_pop
    mat8: [f32; 4],     // squircle_power edge_shadow front_spread back_spread
    mat9: [f32; 4],     // front_amt back_amt specular_exp specular_amt
    mat10: [f32; 4],    // lip ambient_rim light2_angle_deg light2_amt
    mat11: [f32; 4],    // panel_rim_angle panel_br_spread panel_br_smooth cursor_glow
    /// 鼠标位置（窗口内像素 xy；zw 补齐）。参考实现的 cursor_glow 用它。
    cursor: [f32; 4],
    /// glow 谐波：weight / phase / edge0 / edge1（参考默认 0.0 / 0.5 / 0.5 / -0.5）
    glow0: [f32; 4],
    /// glow 谐波：bias / anim / pad / pad（参考默认 0.0 / 0.0）
    glow1: [f32; 4],
    /// 2026-12-02 第三轮补齐：x=light1_amt y=light_height z=grain_amt w=sheen_amt
    mat12: [f32; 4],
    /// x=tbl_fill y=lens_power z=cursor_size w=smooth_refraction
    mat13: [f32; 4],
    /// x=lens_a y=lens_b z=lens_c w=lens_d
    mat14: [f32; 4],
    /// x = 输出旋转代码（0 恒等 / 1 90° / 2 180° / 3 270°，见 shaders.rs 的 rotUv）。
    /// **只能加在最后**：前面每个 float4 的偏移都不能变。
    mat15: [f32; 4],
}

impl Default for ComposeParams {
    fn default() -> Self {
        Self {
            uv_origin: [0.0; 2],
            uv_scale: [1.0; 2],
            /* ★ 2026-12-02 第三轮：默认值改成参考**运行期**那一套
             * （liquidDX11 `src/app/config/glass_config.inc` 的 GlassConfig 默认值，
             *  每帧由 main.cpp:373-398 的 SetGlobalMaterial / SetEdgeConfig 灌进去）。
             * 之前这里抄的是 kMaterials[] 表和 GlassEdgeConfig 结构体默认值 —— 那两张表
             * 在参考里**跑起来就被覆盖了**，所以"数值全对上、观感还是不一样"。 */
            tint: [0.16, 0.16, 0.20, 0.306],
            rect_px: [1.0, 1.0],
            radius_px: 12.0,
            blur_mix: 1.0,
            mat0: [1.35, 0.05, 1.04, 0.010],
            mat1: [24.49, 24.49, 30.0, 0.485],
            mat2: [0.14, 0.20, 1.4, 1.0],
            mat3: [2.551, 0.40, -0.7826, -0.6239],
            mat4: [0.0, 16.0, 1.0, 0.0],
            mat5: [0.60, 0.30, 0.0, 0.0],
            mat6: [0.046, 46.0, 16.0, 1.0],
            mat7: [1.0, 0.0, 0.5, 1.439],
            mat8: [2.0, 2.0, 4.305, 3.417],
            mat9: [1.332, 2.281, 62.42, 1.071],
            mat10: [0.6, 2.0, 130.4, 0.490],
            mat11: [330.6, 4.377, 4.0, 0.0],
            cursor: [0.0; 4],
            glow0: [0.388, 1.089, 0.102, -0.571],
            glow1: [0.0, 0.857, 0.0, 0.0],
            mat12: [0.474, 0.2, 4.0, 1.056],
            mat13: [2.0, 4.0, 40.0, 0.0],
            mat14: [1.505, 2.020, 2.143, 3.214],
            mat15: [0.0; 4],
        }
    }
}

/// 材质参数（托管侧传进来的那一份）。字段与 <see>ComposeParams</see> 的材质部分一一对应，
/// 几何字段（uv/rect/radius）由原生侧每帧自己算，托管侧不该操心。
///
/// `#[repr(C)]` + 全 f32：C# 那边用 `[StructLayout(LayoutKind.Sequential)]` 对齐，
/// 两边字段顺序**必须完全一致**，加字段只能加在末尾。
#[repr(C)]
#[derive(Clone, Copy)]
pub struct MaterialDesc {
    pub tint_rgb: [f32; 3],
    pub tint_opacity: f32,
    pub blur: f32,
    pub frost: f32,
    pub radius_px: f32,
    pub saturation: f32,
    pub brightness: f32,
    pub contrast: f32,
    pub grain: f32,
    pub refr_strength: f32,
    pub refr_band: f32,
    pub chroma: f32,
    pub highlight: f32,
    pub inner_shadow: f32,
    pub border_intensity: f32,
    pub border_width: f32,
    pub bevel: f32,
    pub fresnel_exp: f32,
    pub sheen: f32,
    pub light_x: f32,
    pub light_y: f32,
    pub liquid: f32,
    pub opacity: f32,
    pub adapt: f32,
    pub adapt_th: f32,
    pub adapt_w: f32,
    /// 投影：强度 / 半径 / 纵向偏移（参考实现 Thin 材质是 .08 / 28 / 9）。
    pub shadow_strength: f32,
    pub shadow_radius: f32,
    pub shadow_offset_y: f32,
    /// 透镜压缩（参考实现默认 **0 = 关闭**，这里保持一致）。
    pub lens_amount: f32,
    /// 投影横向偏移（参考实现 `shadow_off_x`，默认 0）。
    pub shadow_offset_x: f32,
    /// 斜切强度：参考实现 `bevel_tilt`，默认 **2.6** —— 它乘在法线上，
    /// 决定"边缘折射/菲涅尔有多厚"。漏掉它等于整块玻璃薄了 2.6 倍。
    pub bevel_tilt: f32,
    /// 边缘饱和提升：参考实现 `sat_pop`，默认 **1.4**。
    pub sat_pop: f32,

    /* ── 以下 16 项照参考实现 GlassEdgeConfig 补（2026-12-02 第二轮）──
     * 它们决定"边缘光是不是玻璃"，之前整套没搬。 */
    /// 圆角超椭圆幂（参考 2.0 = 普通圆角；越大越像 squircle）。
    pub squircle_power: f32,
    /// 内阴影的强度倍率（参考 `edge_shadow` 0.45）。
    pub edge_shadow: f32,
    /// 前向光斑的收束指数（参考 `front_spread` 1.0；越大越聚集）。
    pub front_spread: f32,
    /// 背向光斑的收束指数（参考 `back_spread` 1.0）。
    pub back_spread: f32,
    /// 前向光强度（参考 `front_amt` 1.0）。
    pub front_amt: f32,
    /// 背向光强度（参考 `back_amt` 0.85）。
    pub back_amt: f32,
    /// 镜面高光指数（参考 `specular_exp` 40）。
    pub specular_exp: f32,
    /// 镜面高光强度（参考 `specular_amt` 1.05）。
    pub specular_amt: f32,
    /// 边缘唇线（参考 `lip` 0.16）。
    pub lip: f32,
    /// 环境轮廓光（参考 `ambient_rim` 0.55）。
    pub ambient_rim: f32,
    /// 第二盏灯的角度（度，参考 161）与强度（参考 0 = 关）。
    pub light2_angle_deg: f32,
    pub light2_amt: f32,
    /// 面板主光方向角（度，参考 135）与沿该方向的收束/柔化。
    pub panel_rim_angle: f32,
    pub panel_br_spread: f32,
    pub panel_br_smooth: f32,
    /// 鼠标跟随高光强度（参考 `cursor_glow`，默认 0 = 关）。
    pub cursor_glow: f32,
    /* glow 谐波（参考 glow_weight / glow_phase / glow_edge0 / glow_edge1 / glow_bias / glow_anim） */
    pub glow_weight: f32,
    pub glow_phase: f32,
    pub glow_edge0: f32,
    pub glow_edge1: f32,
    pub glow_bias: f32,
    pub glow_anim: f32,
    /* ── 2026-12-02 第三轮：参考 GlassEdgeConfig 里还有、之前整段没搬的 12 项 ── */
    /// 第一盏灯的强度（参考 `light_intensity` 0.474，每帧乘在 DirLight 上）。
    pub light1_amt: f32,
    /// 光源高度（参考 `light_height` 0.2，决定镜面高光的方向）。
    pub light_height: f32,
    /// 颗粒倍率（参考 `grain_amt` 4.0；公式是 grain × 0.3 × grain_amt）。
    pub grain_amt: f32,
    /// sheen 倍率（参考 `sheen_amt` 1.056）。
    pub sheen_amt: f32,
    /// 边缘内侧亮带（参考 `tbl_fill` 2.0）——加在 fresR 上的那一圈光。
    pub tbl_fill: f32,
    /// 透镜幂（参考 `lens_power` 4.0）。
    pub lens_power: f32,
    /// 透镜曲线 a/b/c/d（参考 1.505 / 2.020 / 2.143 / 3.214）。
    pub lens_a: f32,
    pub lens_b: f32,
    pub lens_c: f32,
    pub lens_d: f32,
    /// 鼠标高光半径（参考 `cursor_size` 40）。
    pub cursor_size: f32,
    /// 折射平滑（参考 `smooth_refraction` 0 = 关）。
    pub smooth_refr: f32,
    /// DPI 缩放因子（1.0 = 96 DPI；0 / 负数 = **没填**，按 1.0 处理）。
    ///
    /// 只能加在**末尾**：前面每个字段的偏移都不能变（老托管侧 / 老 dll 混用时，
    /// 多出来的字段被忽略而不是错位）。所有"逻辑像素"字段都由 `apply_to` 乘上它。
    pub dpi_scale: f32,
}

impl Default for MaterialDesc {
    fn default() -> Self {
        let d = ComposeParams::default();
        Self {
            tint_rgb: [d.tint[0], d.tint[1], d.tint[2]],
            tint_opacity: d.tint[3],
            blur: 1.0,
            // 磨砂增益（乘在 erUse 上）：参考运行期是 1.0，即"整条边缘带都霜"。
            frost: 1.0,
            radius_px: 12.0,
            saturation: d.mat0[0],
            brightness: d.mat0[1],
            contrast: d.mat0[2],
            grain: d.mat0[3],
            refr_strength: d.mat1[0],
            refr_band: d.mat1[1],
            chroma: d.mat1[2],
            highlight: d.mat1[3],
            inner_shadow: d.mat2[0],
            border_intensity: d.mat2[1],
            border_width: d.mat2[2],
            bevel: d.mat2[3],
            fresnel_exp: d.mat3[0],
            sheen: d.mat3[1],
            light_x: d.mat3[2],
            light_y: d.mat3[3],
            liquid: d.mat4[1],
            opacity: d.mat4[2],
            adapt: d.mat4[3],
            adapt_th: d.mat5[0],
            adapt_w: d.mat5[1],
            shadow_strength: d.mat6[0],
            shadow_radius: d.mat6[1],
            shadow_offset_y: d.mat6[2],
            lens_amount: d.mat6[3],
            shadow_offset_x: d.mat7[1],
            bevel_tilt: d.mat7[2],
            sat_pop: d.mat7[3],
            squircle_power: d.mat8[0],
            edge_shadow: d.mat8[1],
            front_spread: d.mat8[2],
            back_spread: d.mat8[3],
            front_amt: d.mat9[0],
            back_amt: d.mat9[1],
            specular_exp: d.mat9[2],
            specular_amt: d.mat9[3],
            lip: d.mat10[0],
            ambient_rim: d.mat10[1],
            light2_angle_deg: d.mat10[2],
            light2_amt: d.mat10[3],
            panel_rim_angle: d.mat11[0],
            panel_br_spread: d.mat11[1],
            panel_br_smooth: d.mat11[2],
            cursor_glow: d.mat11[3],
            glow_weight: d.glow0[0],
            glow_phase: d.glow0[1],
            glow_edge0: d.glow0[2],
            glow_edge1: d.glow0[3],
            glow_bias: d.glow1[0],
            glow_anim: d.glow1[1],
            /* 第三轮补的 12 项，默认同样取参考运行期 */
            light1_amt: d.mat12[0],
            light_height: d.mat12[1],
            grain_amt: d.mat12[2],
            sheen_amt: d.mat12[3],
            tbl_fill: d.mat13[0],
            lens_power: d.mat13[1],
            cursor_size: d.mat13[2],
            smooth_refr: d.mat13[3],
            lens_a: d.mat14[0],
            lens_b: d.mat14[1],
            lens_c: d.mat14[2],
            lens_d: d.mat14[3],
            /* 1.0 = 96 DPI（"没填"也走这里，见 `dpi()`）。 */
            dpi_scale: 1.0,
        }
    }
}

impl MaterialDesc {
    /// DPI 缩放因子。0 / 负数 = **没填**（老托管侧、`GlassCli`）→ 当作 1.0
    /// （旧行为一个字节不变）。
    ///
    /// `> 0.01` 这个判据让 `0.01` 也落到 1.0 —— 这是有意的"没填"哨兵：
    /// 托管侧永远填真实 DPI（≥ 1.0），0.01 这种值只可能是老结构体里的垃圾/默认 0 附近。
    fn dpi(&self) -> f32 {
        if self.dpi_scale > 0.01 { self.dpi_scale.clamp(0.5, 4.0) } else { 1.0 }
    }

    /// 把材质写进合成参数。★ v1.9.39：**这里是"逻辑像素 → 物理像素"唯一的换算 choke point**：
    /// 托管侧一律只填逻辑值（96 DPI 下看到的那一套），乘 dpi 只在这里做一次。
    /// 两处都乘就是平方 —— 所以 C# 那边绝不能再乘。
    fn apply_to(&self, p: &mut ComposeParams) {
        /* 长度量统一乘它；比例 / 角度 / 强度（bevel、grain、exponent…）一个都不乘。 */
        let dpi = self.dpi();
        p.tint = [
            self.tint_rgb[0],
            self.tint_rgb[1],
            self.tint_rgb[2],
            self.tint_opacity.clamp(0.0, 1.0),
        ];
        /* 长度量：圆角半径（px） */
        p.radius_px = self.radius_px.clamp(0.0, 64.0) * dpi;
        /* 磨砂增益（乘在 erUse 上），不再是"整块均匀的模糊量"。 */
        p.blur_mix = self.frost.clamp(0.0, 1.0);
        p.mat0 = [
            self.saturation.clamp(0.0, 2.0),
            self.brightness.clamp(-0.5, 0.5),
            self.contrast.clamp(0.5, 2.0),
            self.grain.clamp(0.0, 0.12),
        ];
        /* chroma 上限从 12 放到 32：参考运行期是 30，原来那道上限让它永远追不上。
         * x/y/z 是长度量（折射位移 px / 边缘带宽 px / 色散位移 px）→ 乘 dpi；
         * w（highlight）是强度，不乘。 */
        p.mat1 = [
            self.refr_strength.clamp(0.0, 80.0) * dpi,
            self.refr_band.clamp(1.0, 80.0) * dpi,
            self.chroma.clamp(0.0, 32.0) * dpi,
            self.highlight.clamp(0.0, 2.0),
        ];
        p.mat2 = [
            self.inner_shadow.clamp(0.0, 1.0),
            self.border_intensity.clamp(0.0, 1.0),
            /* 长度量：边框线宽（px） */
            self.border_width.clamp(0.5, 8.0) * dpi,
            /* bevel_scale 参考运行期是 1.0（结构体默认 0.6），上限放到 1.5。
             * **比例**，不是长度量：不乘 dpi。 */
            self.bevel.clamp(0.02, 1.5),
        ];
        p.mat3 = [
            self.fresnel_exp.clamp(0.5, 6.0),
            self.sheen.clamp(0.0, 2.0),
            self.light_x,
            self.light_y,
        ];
        p.mat4 = [
            0.0,
            /* 液态波动：参考 SetLiquidFlow 的夹取范围就是 0~24，运行期默认 16。 */
            self.liquid.clamp(0.0, 24.0),
            self.opacity.clamp(0.05, 1.0),
            self.adapt.clamp(0.0, 1.0),
        ];
        p.mat5 = [
            self.adapt_th.clamp(0.0, 1.0),
            self.adapt_w.clamp(0.05, 0.6),
            0.0,
            0.0,
        ];
        p.mat6 = [
            self.shadow_strength.clamp(0.0, 1.0),
            /* 长度量：投影半径 / 纵向偏移（px） */
            self.shadow_radius.clamp(0.0, 80.0) * dpi,
            self.shadow_offset_y.clamp(-40.0, 40.0) * dpi,
            self.lens_amount.clamp(0.0, 1.0),
        ];
        /* mat7.y/z/w：shadow_off_x / bevel_tilt / sat_pop。
         * mat7.x 留给 base_mix（compose 时按模糊滑杆算），这里不碰。 */
        /* 长度量：投影横向偏移（px） */
        p.mat7[1] = self.shadow_offset_x.clamp(-40.0, 40.0) * dpi;
        p.mat7[2] = self.bevel_tilt.clamp(0.0, 6.0);
        p.mat7[3] = self.sat_pop.clamp(0.0, 4.0);
        p.mat8 = [
            self.squircle_power.clamp(2.0, 8.0),
            self.edge_shadow.clamp(0.0, 4.0),
            /* 参考运行期 front/back_spread = 430.5 / 341.7 × 0.01 = 4.305 / 3.417 */
            self.front_spread.clamp(0.2, 8.0),
            self.back_spread.clamp(0.2, 8.0),
        ];
        p.mat9 = [
            self.front_amt.clamp(0.0, 2.0),
            self.back_amt.clamp(0.0, 2.0),
            self.specular_exp.clamp(2.0, 200.0),
            self.specular_amt.clamp(0.0, 3.0),
        ];
        p.mat10 = [
            self.lip.clamp(0.0, 1.0),
            self.ambient_rim.clamp(0.0, 4.0),
            self.light2_angle_deg,
            self.light2_amt.clamp(0.0, 2.0),
        ];
        p.mat11 = [
            self.panel_rim_angle,
            /* 参考运行期 panel_br_spread 437.7×0.01=4.377、smooth 400×0.01=4.0 */
            self.panel_br_spread.clamp(0.05, 8.0),
            self.panel_br_smooth.clamp(0.3, 8.0),
            self.cursor_glow.clamp(0.0, 2.0),
        ];
        p.glow0 = [
            self.glow_weight.clamp(0.0, 1.0),
            self.glow_phase,
            self.glow_edge0,
            self.glow_edge1,
        ];
        p.glow1 = [self.glow_bias.clamp(-1.0, 1.0), self.glow_anim, 0.0, 0.0];
        /* 第三轮补的 12 项 */
        p.mat12 = [
            self.light1_amt.clamp(0.0, 3.0),
            self.light_height.clamp(0.01, 4.0),
            self.grain_amt.clamp(0.0, 8.0),
            self.sheen_amt.clamp(0.0, 3.0),
        ];
        p.mat13 = [
            self.tbl_fill.clamp(0.0, 4.0),
            self.lens_power.clamp(0.1, 12.0),
            /* 长度量：鼠标高光半径（px） */
            self.cursor_size.clamp(2.0, 400.0) * dpi,
            self.smooth_refr.clamp(0.0, 1.0),
        ];
        p.mat14 = [
            self.lens_a.clamp(-8.0, 8.0),
            self.lens_b.clamp(0.0, 8.0),
            self.lens_c.clamp(0.0, 16.0),
            self.lens_d.clamp(0.0, 16.0),
        ];
    }
}

/* `LayeredSurface`（分层窗口的 GDI 面：预乘 DIB + 内存 DC）已经搬到 `presenter.rs`。
 *
 * 为什么它跟着 `Presenter` 走、而不是留在 `Glass` 里：它**与 D3D 设备无关**
 * （设备重建时一行都不该动 —— 在设备丢失那一拍重建它，面板会黑一下），
 * 而 `Glass` 里其他所有 D3D 资源都是"换设备就作废"的。两种寿命完全不同的东西
 * 放在一个结构体里，总有一天有人会在 `rebuild_device` 里顺手把它一起清了。 */

struct Target {
    tex: Option<ID3D11Texture2D>,
    rtv: Option<ID3D11RenderTargetView>,
    srv: Option<ID3D11ShaderResourceView>,
    w: u32,
    h: u32,
}

impl Target {
    fn empty() -> Self {
        Self { tex: None, rtv: None, srv: None, w: 0, h: 0 }
    }
}

/// 一次抓帧尝试的结果。
///
/// ★ TD-09：以前 `capture()` 只有 `bool`，于是"**这一拍没有新画面**"（正常，桌面静止）
/// 和"**抓不到桌面**"（异常：锁屏 / 远程桌面接管 / 别的进程占着输出）**完全分不出来**。
/// 两者都返回 `false`，上层于是既不报失败也不合成，最后 `ipglass_render` 回 `0`（成功）——
/// 这就是托管侧那条"连续 30 帧失败就退回默认材质"的兜底永远数不到失败的原因。
/// 拆成三种结果之后，"异常"才能变成负数返回码，兜底才真的会触发。
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum CaptureOutcome {
    /// 拿到新画面（`CopyResource` 已完成，模糊链该跑了）。
    Frame,
    /// 这一拍桌面没有变化（指针移动也会走到这里）。正常，不该算失败。
    Idle,
    /// 抓不到桌面：设备/复制会话层面的硬失败。**必须**让上层知道。
    Failed,
}

// ---------- D3D11 设备上下文（可重建，TD-09） ----------

/// 建（或重建）设备上下文时，**哪一步**失败了。
///
/// 存在的意义只有一个：让"设备没了"这件事能一路进到 `ipglass_last_error` 与
/// `--glass-diag` 的输出里。以前设备创建失败只 `eprintln!`（本进程是 WinExe，
/// stderr 没人看得到），托管侧能观察到的只有"玻璃层是空的"。
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
struct DeviceError {
    /// 失败所在的阶段（纯粹给日志读的）。
    stage: &'static str,
    /// 原始 HRESULT；0 = 这一步不是 HRESULT 型失败（例如着色器编译不过）。
    hr: u32,
}

impl DeviceError {
    /// 没有 HRESULT 的失败（着色器编译 / 返回值缺失）。
    fn stage(stage: &'static str) -> Self {
        Self { stage, hr: 0 }
    }

    /// `windows` crate 的 `Error` → 本类型。
    fn from_win(stage: &'static str, e: &windows::core::Error) -> Self {
        Self { stage, hr: e.code().0 as u32 }
    }

    fn message(&self) -> String {
        if self.hr == 0 {
            format!("{} 失败", self.stage)
        } else {
            format!("{} 失败（HRESULT 0x{:08X}）", self.stage, self.hr)
        }
    }
}

/// 这个 HRESULT 是不是"设备已经废了，除了重建没别的办法"。
///
/// 任务点名的是 `DXGI_ERROR_DEVICE_REMOVED`(0x887A0005) 与
/// `DXGI_ERROR_DEVICE_RESET`(0x887A0007)；这里把 `DXGI_ERROR_DEVICE_HUNG`(0x887A0006)
/// 和 `DXGI_ERROR_DRIVER_INTERNAL_ERROR`(0x887A0020) 也算进来 ——
/// 它们的语义同样是"这个 `ID3D11Device` 不可再用"。
/// 现场（驱动升级、休眠唤醒、TDR、切独显/集显、远程桌面接管）报的并不总是同一个码，
/// 只认前两个会漏掉一部分，而漏掉的后果正是本缺陷：**永久没有背景、日志一片安静**。
fn is_device_lost(code: u32) -> bool {
    // `DXGI_ERROR_*` 在 windows crate 里是 `WIN32_ERROR`（`.0` 是 `i32`，值是负数），
    // 而我们从 `Error::code().0` 拿到的是同一串位的 `u32`，所以统一 `as u32` 比较。
    code == DXGI_ERROR_DEVICE_REMOVED.0 as u32
        || code == DXGI_ERROR_DEVICE_RESET.0 as u32
        || code == DXGI_ERROR_DEVICE_HUNG.0 as u32
        || code == DXGI_ERROR_DRIVER_INTERNAL_ERROR.0 as u32
}

/* `DeviceCtx`（设备 / 上下文 / 着色器 / 固定管线状态 / 整代资源 + `Drop` 顺序）
 * 已经整体搬到 `device.rs`。这一步**只搬不改**：字段、方法签名、`Drop` 顺序全部原样，
 * 因为上一轮的教训是"边搬边重新划分字段"会把结构体撕成两半、
 * 所有字段访问一起变成"未定义字段"。字段的重新归属放到后续单步里做。 */

struct Glass {
    hwnd: HWND,
    qbar: HWND,
    visible: bool,
    x: i32,
    y: i32,
    /// **窗口**尺寸 = 面板 + 两侧 SHADOW_PAD。
    w: u32,
    h: u32,
    /// **面板**尺寸（托管侧传进来那个，不含投影边距）。
    panel_w: u32,
    panel_h: u32,
    /// 缩放因子（来自 `MaterialDesc.dpi_scale`；1.0 = 96 DPI）。
    ///
    /// 只影响**几何**（投影边距 → 窗口尺寸）；材质里的长度量由 `apply_to` 自己乘。
    /// 它必须留在 `Glass` 上：`ipglass_set_rect` 每次都要用它算窗口尺寸，
    /// 而那条路径拿不到 `MaterialDesc`。
    dpi: f32,

    /// 一代 D3D11 设备 + 它上面的全部资源（见 `DeviceCtx`；设备丢失时整体换掉）。
    dctx: DeviceCtx,
    /// 抓桌面 + 回读（见 `Duplicator`；设备换代时 `reset()` 整体复位）。
    duplicator: Duplicator,

    /// 材质：染色 / 折射 / 色散 / 磨砂 / 边缘光 / 整体透明度 全在这一份里。
    /// 几何字段（uv、rect、radius）每帧由 compose() 现填，托管侧只写材质。
    mat: ComposeParams,
    /// 模糊强度倍率：乘在 Kawase 半个纹素偏移上，1 = 默认。
    /// 和 mat.blur_mix（磨砂）是两件事：这个决定"糊多开"，那个决定"粗不粗"。
    blur_strength: f32,
    /// 用户原始倍率（0.3~3.0）。`blur_strength` 是它换算后的 spread，
    /// 但**金字塔层数**要从原始倍率算 —— 只改 spread 的话，6 级降采样本身
    /// 已经把半径顶死了，滑杆拖到底也只差 1.4/255（探针实测）。
    blur_amt: f32,
    have_frame: bool,
    /// 连续"没有新画面"的拍数（L3）。用来把抓帧降频，见 `ipglass_render`。
    idle_ticks: u32,
    /// 输出旋转（L1）：`DXGI_OUTDUPL_DESC.Rotation` 的原始值（1..4）。
    rotation: u32,
    /// 上屏（见 `Presenter`；设备换代时只 `reset()` 掉"上一帧"，GDI 面留着）。
    presenter: Presenter,
    /// 合成着色器的时间轴（液态波动用）。真实流逝时间，避免"唤起时跳一下"。
    epoch: std::time::Instant,
    /// 画面需要重新合成：新帧、窗口移动、参数变化都要重合成一次。
    needs_compose: bool,
    /// 已经 set_visible(true) 但还没贴上第一帧：等 render 成功后再 ShowWindow。
    pending_show: bool,
    /// 回读用的紧凑缓冲（宽×高×4）：D3D 的 `RowPitch` 会按 256 字节对齐，
    /// 直接把它喂给 `StretchDIBits` 会让每一行错位（现场：面板里出现斜线接缝）。
    blit: Vec<u8>,
    /// 最近一次"设备丢失"的 HRESULT（0 = 从未丢过）。
    ///
    /// 单独留一份、不塞进 `diag`：`diag` 是"最近一条 note"，会被后面任何
    /// 一条 note 覆盖掉，而诊断要回答的是"这代设备为什么被换掉"—— 这条**不能**被覆盖。
    last_lost: u32,
    /// 诊断通道。`Duplicator` / `Presenter` 也往里写，见 `Diag`。
    diag: Diag,
}

/// 诊断消息的落地处（`ipglass_last_error` 与 `--glass-diag` 读的就是它）。
///
/// ★ 为什么从 `Glass` 里单独拆成一个类型（TD-10）：`Duplicator` 也要写日志
/// （抓帧失败 / 设备丢失 / 格式变化），而它**不能**持有 `&mut Glass` ——
/// 那样 `Glass` 的其余字段在同一段代码里就不能再借，拆出去的类型等于只能"回读"、
/// 不能"上报"。内部是 `Mutex`，`&Diag` 就能写；于是
/// `self.duplicator.acquire(&mut self.dctx, .., &self.diag)` 这种
/// "几个字段各借各的"写法才成立（否则只能把整条抓帧路径塞回 `Glass`，拆了等于没拆）。
pub(crate) struct Diag {
    /// 最近一条 note（人类可读，会被后面的 note 覆盖）。
    text: Mutex<String>,
    /// 给托管的诊断串（NUL 结尾，见 `ipglass_last_error`）。
    cstr: Mutex<std::ffi::CString>,
}

impl Diag {
    fn new() -> Self {
        Self {
            text: Mutex::new(String::new()),
            cstr: Mutex::new(std::ffi::CString::new("").unwrap()),
        }
    }

    /// 记一条诊断。行为与原来 `Glass::note` **逐字相同**：文本与 C 串一起更新，
    /// 内嵌的 `\0` 换成空格（`CString::new` 遇到内嵌 NUL 会失败，那样
    /// `ipglass_last_error` 会一直吐上一条，看起来像"日志卡住了"）。
    fn note(&self, msg: &str) {
        if let Ok(mut e) = self.text.lock() {
            *e = msg.to_string();
        }
        if let Ok(mut c) = self.cstr.lock() {
            if let Ok(s) = std::ffi::CString::new(msg.replace('\0', " ")) {
                *c = s;
            }
        }
    }

    /// C 串指针（`ipglass_last_error` 用）。锁失败时回空指针，与原来的行为一致。
    fn cstr_ptr(&self) -> *const u8 {
        match self.cstr.lock() {
            Ok(s) => s.as_ptr() as *const u8,
            Err(_) => std::ptr::null(),
        }
    }
}

fn set_err(g: &Glass, msg: &str) {
    if let Ok(mut e) = g.diag.text.lock() {
        *e = msg.to_string();
    }
}

impl Glass {
    /// 记一条诊断（转发给 `diag`）。
    ///
    /// 保留这个薄壳而不是把调用点全改成 `self.diag.note(..)`：`Glass` 里
    /// 有十余处 note，逐个改是纯粹的噪声，而且 `Duplicator` / `Presenter`
    /// 拿到的是 `&Diag`，两边语义本来就是同一个。
    fn note(&self, msg: &str) {
        self.diag.note(msg);
    }

    /// 投影边距（**物理像素**）= 基准（逻辑像素）× dpi。
    ///
    /// 全文件**唯一**允许从 `SHADOW_PAD` 算边距的地方：`compose` / `set_rect` /
    /// `place_glass_window` 都必须走它，否则窗口尺寸和着色器里的 `PAD` 会对不上
    /// （症状：投影被窗口边缘切掉、uv_origin 整体偏移）。
    fn pad_px(&self) -> i32 {
        ((SHADOW_PAD as f32) * self.dpi).round().max(0.0) as i32
    }

    // ---------- 资源 ----------

    /* `make_target` / `make_target_fmt` / `ensure_chain` / `clear_targets_grey`
     * 都搬到了 `DeviceCtx`：前两个只用 `dev` 一个输入，后两个是**桌面包的派生资源**
     * （尺寸完全由桌面图决定，和材质、窗口都无关）。把它们留在 `Glass` 上，
     * `Duplicator` 想建自己的桌面包就得先借到整个 `Glass`。
     *
     * `ensure_final` 留在这里：它建的是**合成结果**（窗口大小），属于"合成"这一侧。 */

    fn ensure_final(&mut self) {
        if self.dctx.final_tex.w == self.w && self.dctx.final_tex.h == self.h && self.dctx.final_tex.tex.is_some() {
            return;
        }
        /* 先建成局部变量再赋值：`self.dctx.make_target(..)` 借的是 `self.dctx`，
         * 直接写成 `self.dctx.final_tex = self.dctx.make_target(..)` 会同时
         * 借"这个字段的可变"和"这个对象的不变"，借用检查过不去。 */
        let final_tex = self.dctx.make_target(self.w.max(1), self.h.max(1), true, false);
        self.dctx.final_tex = final_tex;
        /* 回读用的 staging 归 `Duplicator`（它是"GPU → CPU"那条路的起点）。
         * 尺寸必须跟 `final_tex` 一致，所以就在这个"final_tex 刚重建"的分支里补上 ——
         * 两条触发路径（窗口尺寸变化 / 设备换代）都会走到这里。 */
        self.duplicator.ensure_staging(&self.dctx, self.w.max(1), self.h.max(1));
    }

    /* 着色器编译 / 常量缓冲 / 固定管线状态已经搬到 `DeviceCtx::compile_shaders`。
     *
     * 为什么搬走（TD-09）：这些东西**全是设备的子对象**，换设备就必须整套重来一遍。
     * 留在 `Glass` 上、只在 `ipglass_create` 里编译一次，等于"设备重建之后着色器
     * 还是上一代的"——那比没有重建更糟：Draw 会静默失败，画面永远不出来。
     * 留两份实现一定会不同步，所以这里直接不留。 */

    // ---------- 捕获 ----------

    /* `ensure_duplication` / `capture` 的实体搬到了 `Duplicator::acquire`
     * （见 `duplicator.rs`：挑 output、建复制会话、`AcquireNextFrame`、
     * 按源格式重建桌面包、必要时重建模糊金字塔，全在那一处）。
     *
     * 这里只剩"把抓帧结论写回 `Glass`"这一层薄壳。抓帧顺手产生的三样东西
     * （输出旋转 / 设备丢失码 / 有没有真拷到图）是 `Glass` 的**跨代**状态，
     * 原来是在 `capture` 里就地赋值的。写成薄壳的好处：`Duplicator` 完全不必
     * 认识 `Glass`，也就能被单独构造和测试（见它的单元测试）。 */

    fn capture(&mut self) -> CaptureOutcome {
        /* 选 output 要的是窗口**中心点**（L4：混合显卡机器上第一个 output 常常
         * 不包含窗口，要按"谁包含这个点"排序）。这里算好再传，`Duplicator`
         * 不必知道窗口几何，也就不用跟着窗口布局一起改。 */
        let center = POINT {
            x: self.x + (self.w as i32) / 2,
            y: self.y + (self.h as i32) / 2,
        };
        /* ★ 三个字段各借各的：`&mut duplicator` + `&mut dctx` + `&diag`。
         * 这正是把诊断通道拆成独立字段（`Diag`）的原因 —— 否则这里要借两次
         * 整个 `self`，借用检查过不去，结果只能把整条抓帧路径塞回 `Glass`。 */
        let rep = self
            .duplicator
            .acquire(&mut self.dctx, center, self.have_frame, &self.diag);
        if let Some(rotation) = rep.rotation {
            self.rotation = rotation;
        }
        if let Some(code) = rep.lost {
            self.last_lost = code;
        }
        /* 只有真的完成过 `CopyResource` 才允许置 `have_frame`：
         * 否则上层会拿一张空纹理去合成（症状：重建后第一帧灰板/黑块）。 */
        if rep.copied {
            self.have_frame = true;
        }
        rep.outcome
    }

    // ---------- 渲染 ----------

    fn draw_fullscreen(&self, src: &Option<ID3D11ShaderResourceView>, dst: &Target, ps: Option<&ID3D11PixelShader>, params: Option<&ComposeParams>) {
        let (rtv, ps, w, h) = match (dst.rtv.as_ref(), ps, dst.w, dst.h) {
            (Some(r), Some(p), w, h) => (r, p, w, h),
            _ => return,
        };
        unsafe {
            if let Some(p) = params {
                if let Some(cb) = &self.dctx.cb {
                    let mut mapped = D3D11_MAPPED_SUBRESOURCE::default();
                    if self.dctx.ctx.Map(cb, 0, D3D11_MAP_WRITE_DISCARD, 0, Some(&mut mapped)).is_ok() {
                        std::ptr::copy_nonoverlapping(p as *const ComposeParams as *const u8, mapped.pData as *mut u8, std::mem::size_of::<ComposeParams>());
                        self.dctx.ctx.Unmap(cb, 0);
                    }
                }
            }
            self.dctx.ctx.OMSetRenderTargets(Some(&[Some(rtv.clone())]), None);
            let vp = D3D11_VIEWPORT { TopLeftX: 0.0, TopLeftY: 0.0, Width: w as f32, Height: h as f32, MinDepth: 0.0, MaxDepth: 1.0 };
            self.dctx.ctx.RSSetViewports(Some(&[vp]));
            self.dctx.ctx.IASetPrimitiveTopology(windows::Win32::Graphics::Direct3D::D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            self.dctx.ctx.VSSetShader(self.dctx.vs_full.as_ref(), None);
            self.dctx.ctx.PSSetShader(Some(ps), None);
            self.dctx.ctx.PSSetSamplers(0, Some(&[self.dctx.sampler.clone()]));
            if let Some(cb) = &self.dctx.cb {
                self.dctx.ctx.PSSetConstantBuffers(0, Some(&[Some(cb.clone())]));
                if let Some(cb2) = &self.dctx.cb_blur {
                    self.dctx.ctx.PSSetConstantBuffers(1, Some(&[Some(cb2.clone())]));
                }
            }
            self.dctx.ctx.PSSetShaderResources(0, Some(&[src.clone()]));
            self.dctx.ctx.Draw(6, 0);
            self.dctx.ctx.PSSetShaderResources(0, Some(&[None]));
        }
    }

    /// 把模糊 spread 写进 b1（down/up 两个着色器都读它）。
    ///
    /// 抽成方法是因为一条 blur() 里要写两次：主链用用户调的强度，
    /// 而 soft 那一张固定用 1.0（对齐参考实现的 `RunBlur`：`blur_spread_ = 1.0f`）。
    fn write_blur_spread(&self, spread: f32) {
        unsafe {
            if let Some(cb2) = &self.dctx.cb_blur {
                let mut mapped = D3D11_MAPPED_SUBRESOURCE::default();
                if self.dctx.ctx.Map(cb2, 0, D3D11_MAP_WRITE_DISCARD, 0, Some(&mut mapped)).is_ok() {
                    let data: [f32; 4] = [spread, 0.0, 0.0, 0.0];
                    std::ptr::copy_nonoverlapping(data.as_ptr() as *const u8, mapped.pData as *mut u8, 16);
                    self.dctx.ctx.Unmap(cb2, 0);
                }
            }
        }
    }

    fn blur(&self) {
        if self.duplicator.desktop.srv.is_none() || self.dctx.down.is_empty() {
            return;
        }
        self.write_blur_spread(self.blur_strength);
        /* 模糊半径由**金字塔层数**决定：每多一级，半径翻倍。
         *
         * 以前固定跑满 6 级、只让 spread 在半纹素~两纹素之间挪，结果是
         * "模糊强度"滑杆拖到底和拖到顶几乎同一个画面（探针：1.38/255）。
         * 现在 0.3 → 2 级、1.0 → 4 级、3.0 → 6 级，半径整整 16 倍差。 */
        let levels = self.blur_levels();
        let mut src = self.duplicator.desktop.srv.clone();
        for i in 0..levels {
            self.draw_fullscreen(&src, &self.dctx.down[i], self.dctx.ps_down.as_ref(), None);
            src = self.dctx.down[i].srv.clone();
        }
        // 升采样：从用到的最粗一级往上，叠加上一级的 down
        let mut prev = self.dctx.down[levels - 1].srv.clone();
        for j in (0..levels - 1).rev() {
            // up[idx] 的尺寸正好等于 down[j]（见 ensure_chain 的构建顺序）
            let idx = UP_LEVELS - 1 - j;
            self.draw_fullscreen(&prev, &self.dctx.up[idx], self.dctx.ps_up.as_ref(), None);
            prev = self.dctx.up[idx].srv.clone();
        }
        self.draw_fullscreen(&prev, &self.dctx.blurred, self.dctx.ps_up.as_ref(), None);

        /* soft：对**原图**做一次 8 邻域采样（半个纹素偏移），几乎是"没糊、只柔化了一点点"。
         *
         * 参考实现的"两级模糊"其实就是这个 —— 不是两条 Kawase 链，而是
         * "完整链"（heavy）和"一次采样"（soft）两张全屏图，合成时按 blur_mix 插值。
         * 以前我们只有 heavy，blur_mix 只能靠抖动采样假装"粗磨砂"，
         * 观感是"一张糊图加了噪点"；现在两档之间是真插值。 */
        self.write_blur_spread(1.0);
        self.draw_fullscreen(&self.duplicator.desktop.srv, &self.dctx.soft, self.dctx.ps_up.as_ref(), None);
    }

    /// 模糊倍率 → 金字塔层数。
    ///
    /// 参考的桌面模糊固定 6 级降 + 5 级升（`RunBlur`），所以 **1.0 必须给 6 级**；
    /// 往下拖才减层（0.3 → 2 级），往上不再加（spread 已经到 2.2 了）。
    fn blur_levels(&self) -> usize {
        let amt = self.blur_amt.clamp(0.3, 3.0);
        let l = 6.0 + 3.0 * (amt / 1.0).log2();
        (l.round() as usize).clamp(2, DOWN_LEVELS)
    }

    fn compose(&self) {
        /* 材质那一半由托管侧写（ipglass_set_material），几何这几项每帧现算。
         * 分开的好处：拖滑杆改材质，和"窗口被拖动/改高度"两条路互不覆盖。
         *
         * 注意坐标系：窗口比面板大 SHADOW_PAD 一圈，所以 uv_origin/uv_scale 说的是
         * **窗口**在桌面上的位置和尺寸，rect_px 说的是**面板**尺寸 ——两者别混。 */
        let mut p = self.mat;
        /* 投影边距是**物理像素**：基准 × dpi（见 `pad_px`）。着色器里 mat5.zw 和
         * 窗口尺寸必须是同一个数，否则整块内容会按比例错位。 */
        let pad_i = self.pad_px();
        let pad = pad_i as f32;
        let win_w = self.w.max(1) as f32;
        let win_h = self.h.max(1) as f32;
        /* L1（2026-12-03）：uv 一律在**输出矩形**的归一化坐标里算，再交给着色器旋转。
         * 以前除的是 desktop.w/h —— 不旋转时两者相等（结果逐位不变），
         * 但旋转屏上 desktop 的宽高是"未旋转"的那一对（90° 时正好互换），
         * 除下去整块内容就错位了。 */
        let out_w = (self.duplicator.output_rect.right - self.duplicator.output_rect.left).max(1) as f32;
        let out_h = (self.duplicator.output_rect.bottom - self.duplicator.output_rect.top).max(1) as f32;
        p.uv_origin = [
            (self.x - pad_i - self.duplicator.output_rect.left).max(0) as f32 / out_w,
            (self.y - pad_i - self.duplicator.output_rect.top).max(0) as f32 / out_h,
        ];
        p.uv_scale = [win_w / out_w, win_h / out_h];
        /* 旋转代码：1 = 恒等（DXGI_MODE_ROTATION_IDENTITY），2..4 → 0..3。 */
        p.mat15[0] = self.rotation.saturating_sub(1).min(3) as f32;
        /* DPI 缩放：着色器里那些"内置像素常量"（44 / 6 / 5 / 24 / 25 / 90 …）要乘它，
         * 否则 150% 屏上整块玻璃的折射/斜切/边缘带都只有 2/3 宽。 */
        p.mat15[1] = self.dpi;
        p.rect_px = [self.panel_w.max(1) as f32, self.panel_h.max(1) as f32];
        p.mat5[2] = pad;
        p.mat5[3] = pad;
        /* 液态波动要一个走时的时间轴；用真实流逝时间，窗口重新唤起时不会"跳一下"。 */
        p.mat4[0] = self.epoch.elapsed().as_secs_f32();
        /* 基础模糊混合：0.3 → 0.25（几乎只用 soft），1.0 → 约 0.58，3.0 → 1.0。
         * 这样"模糊强度"在不磨砂的档位上也真的改画面（以前它被磨砂滑杆挡着）。 */
        p.mat7[0] = base_mix(self.blur_amt);
        /* 鼠标位置（窗口内像素）：参考实现的 cursor_glow 用它算"跟着光标的高光"。
         * 每帧问一次 GetCursorPos，成本可忽略；cursor_glow 默认 0，所以默认不算这一项。 */
        unsafe {
            let mut pt = POINT::default();
            if GetCursorPos(&mut pt).is_ok() {
                p.cursor[0] = (pt.x - (self.x - pad_i)) as f32;
                p.cursor[1] = (pt.y - (self.y - pad_i)) as f32;
            }
        }
        self.draw_compose(&p);
    }

    /// 合成这一趟要同时绑两张图：t0 = 模糊、t1 = 原图（圆角外露原图）。
    fn draw_compose(&self, p: &ComposeParams) {
        let (rtv, ps, w, h) = match (self.dctx.final_tex.rtv.as_ref(), self.dctx.ps_compose.as_ref(), self.dctx.final_tex.w, self.dctx.final_tex.h) {
            (Some(r), Some(p), w, h) => (r, p, w, h),
            _ => return,
        };
        unsafe {
            if let Some(cb) = &self.dctx.cb {
                let mut mapped = D3D11_MAPPED_SUBRESOURCE::default();
                if self.dctx.ctx.Map(cb, 0, D3D11_MAP_WRITE_DISCARD, 0, Some(&mut mapped)).is_ok() {
                    std::ptr::copy_nonoverlapping(
                        p as *const ComposeParams as *const u8,
                        mapped.pData as *mut u8,
                        std::mem::size_of::<ComposeParams>(),
                    );
                    self.dctx.ctx.Unmap(cb, 0);
                }
            }
            self.dctx.ctx.OMSetRenderTargets(Some(&[Some(rtv.clone())]), None);
            let vp = D3D11_VIEWPORT { TopLeftX: 0.0, TopLeftY: 0.0, Width: w as f32, Height: h as f32, MinDepth: 0.0, MaxDepth: 1.0 };
            self.dctx.ctx.RSSetViewports(Some(&[vp]));
            self.dctx.ctx.IASetPrimitiveTopology(windows::Win32::Graphics::Direct3D::D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            self.dctx.ctx.VSSetShader(self.dctx.vs_full.as_ref(), None);
            self.dctx.ctx.PSSetShader(Some(ps), None);
            self.dctx.ctx.PSSetSamplers(0, Some(&[self.dctx.sampler.clone()]));
            if let Some(cb) = &self.dctx.cb {
                self.dctx.ctx.PSSetConstantBuffers(0, Some(&[Some(cb.clone())]));
                if let Some(cb2) = &self.dctx.cb_blur {
                    self.dctx.ctx.PSSetConstantBuffers(1, Some(&[Some(cb2.clone())]));
                }
            }
            /* t0 = 重糊（heavy）、t1 = 轻糊（soft）、t2 = 原图（圆角外/兜底用）。
             * 合成时按 blur_mix 在 heavy 与 soft 之间插值 —— 这才是参考实现的磨砂观感。 */
            self.dctx.ctx.PSSetShaderResources(0, Some(&[
                self.dctx.blurred.srv.clone(),
                self.dctx.soft.srv.clone(),
                self.duplicator.desktop.srv.clone(),
            ]));
            self.dctx.ctx.Draw(6, 0);
            self.dctx.ctx.PSSetShaderResources(0, Some(&[None, None, None]));
        }
    }

    /// 上屏：GPU → CPU 回读（`Duplicator`）→ 分层窗口（`Presenter`）。
    ///
    /// 拆开之后本函数只剩"顺序"：先回读；回读失败就按设备丢失留痕并放弃这一帧；
    /// 再贴图。`false` = 这一帧没贴上去，调用方按 `-3` 报失败（与拆之前一致）。
    fn present(&mut self) -> bool {
        let (w, h) = (self.w as usize, self.h as usize);
        let final_tex = match &self.dctx.final_tex.tex {
            Some(f) => f.clone(),
            /* 拆之前这里要求 `final_tex` 与 `staging` 都必须是 `Some` 才继续；
             * `staging` 缺失现在由 `readback` 自己判（返回 `Err(None)`），
             * 两条路的返回值都是 `false`，语义不变。 */
            None => return false,
        };
        match self
            .duplicator
            .readback(&self.dctx, &final_tex, w, h, &mut self.blit)
        {
            Ok(()) => {}
            Err(lost) => {
                /* 设备丢失的第二个现场：`Map` 是少数**会**返回失败的调用之一
                 * （其余如 `CopyResource` / `Draw` 在设备丢失后是静默 no-op）。
                 * 记下原因，`ipglass_render_impl` 随后就能认出来并重建。 */
                if let Some(code) = lost {
                    self.last_lost = code;
                    self.note(&format!("贴图失败：设备丢失 0x{code:08X}"));
                }
                return false;
            }
        }
        /* 贴图那一半（去重 / GDI 面 / ULW）全在 `Presenter` 里：它只认
         * "一帧紧凑 BGRA + 窗口矩形"，不需要设备，也不需要材质。 */
        self.presenter
            .blit(self.hwnd, self.x, self.y, self.w, self.h, &mut self.blit, &self.diag)
    }
}

/// ★ 释放顺序是**硬要求**，拆成三个对象之后只能在这里显式串起来（TD-10）。
///
/// D3D11 的规矩（原来由 `DeviceCtx::Drop` 一处保证）：视图必须先解绑，
/// 否则 immediate context 还攥着对纹理的引用；顺序是
///   1. 解绑（`ClearState` + `Flush`）；
///   2. 复制会话（持有 device + output 的引用）；
///   3. 视图 → 纹理（桌面包 / 回读 staging）；
///   4. 着色器 / 常量缓冲 / 采样器 / 状态；
///   5. `ctx` → `dev`（由 `DeviceCtx` 的字段声明顺序保证）。
///
/// 现在第 2、3 步在 `Duplicator`、第 4、5 步在 `DeviceCtx`，靠字段声明顺序
/// 只能保证"整体先于整体" —— 那会让 `DeviceCtx` 先析构（连同 `dev`），
/// 纹理却还攥着它的引用，于是旧 device 永远不真正释放（显存泄漏，重建几次就爆）。
/// 所以顺序必须写在这里。
///
/// `Presenter` 不参与：它是 GDI 对象，与设备无关（也正因为如此，重建时
/// `presenter.reset()` 只清去重基准与当前帧归属，不动那张 DIB）。
impl Drop for Glass {
    fn drop(&mut self) {
        self.dctx.unbind();            // 1) context 松手
        self.duplicator.reset();       // 2)+3) 复制会话 → 桌面包 → staging
        self.dctx.release_pipeline();  // 4) 着色器 / 常量缓冲 / 状态
        /* 5) `ctx` / `dev` 交给 `DeviceCtx::Drop` 的字段声明顺序（ctx 在 dev 之前）。
         * 再调一次 `unbind()` / 清空一遍是幂等的，代价只在销毁时付一次。 */
    }
}
// ---------- C ABI ----------

// ★ 架构 2.4（2026-12-04）：FFI panic 守卫。
//
// 为什么需要：Rust 1.81 起 `extern "C"` 函数里的 panic 默认就是 abort（"panic in a
// function that cannot unwind"），再加上 `Cargo.toml` 以前写的 `panic = "abort"`，
// 12 个导出里**任何一处** panic 都会把整个 WPF 进程带走 —— 用户的输入法跟着一起没。
// 剩下的 `unwrap()`（`ipglass_create` 里的窗口/类名构造，以及 `GetModuleHandleW` 的
// `unwrap_or_default`）都有前置守卫，所以这是**风险而非已发缺陷**；但"守卫以后不会被
// 改坏"没有任何机制保证。
//
// ★ 2026-12-05（TD-09）：`capture()` 里原本那两处 `unwrap()`（`dupl.clone().unwrap()`
// 与 `hr.err().unwrap()`）已经改成 `match` / `if let` —— 设备重建之后这两条路径的
// 不变量最容易被改坏，不值得留 panic 点。
//
// 做法与 iphook / ipidx 一致：导出函数只做一层薄壳，函数体搬到 `*_impl`，
// 薄壳里 `catch_unwind(AssertUnwindSafe(..))`，panic 变成一个明确的失败返回值。
//
// 为什么用 `AssertUnwindSafe`：这些导出的入参是 `*mut Glass` / `HWND` /
// `*const MaterialDesc`，指向的 `Glass` 里全是 COM 接口指针（`ID3D11Device` 等），
// 它们不满足 `RefUnwindSafe`，裸 `catch_unwind` 编不过。这里断言是安全的：
// panic 展开时 `Glass` 的所有权仍在调用方手里，没有任何 `&mut` 借出到闭包外。

/// 拦下 panic（返回 `()` 的导出用）。
fn ffi_guard_unit<F: FnOnce()>(what: &str, f: F) {
    if catch_unwind(AssertUnwindSafe(f)).is_err() {
        eprintln!("[ipglass] {what} 内部 panic，已拦下（进程继续）");
    }
}

/// 把 panic 变成 `fallback`（返回 `i32` 的导出用）。
fn ffi_guard_i32<F: FnOnce() -> i32>(what: &str, fallback: i32, f: F) -> i32 {
    match catch_unwind(AssertUnwindSafe(f)) {
        Ok(v) => v,
        Err(_) => {
            eprintln!("[ipglass] {what} 内部 panic，已拦下（进程继续）");
            fallback
        }
    }
}

/// 把 panic 变成 `fallback`（返回 `u32` 的导出用）。
fn ffi_guard_u32<F: FnOnce() -> u32>(what: &str, fallback: u32, f: F) -> u32 {
    match catch_unwind(AssertUnwindSafe(f)) {
        Ok(v) => v,
        Err(_) => {
            eprintln!("[ipglass] {what} 内部 panic，已拦下（进程继续）");
            fallback
        }
    }
}

/// 把 panic 变成空指针（返回指针的导出用）。
fn ffi_guard_ptr<F, T>(what: &str, f: F) -> *mut T
where
    F: FnOnce() -> *mut T,
{
    match catch_unwind(AssertUnwindSafe(f)) {
        Ok(v) => v,
        Err(_) => {
            eprintln!("[ipglass] {what} 内部 panic，已拦下（进程继续）");
            std::ptr::null_mut()
        }
    }
}

/// 把 panic 变成空指针（返回 `*const u8` 的导出用）。
fn ffi_guard_cstr<F: FnOnce() -> *const u8>(what: &str, f: F) -> *const u8 {
    match catch_unwind(AssertUnwindSafe(f)) {
        Ok(v) => v,
        Err(_) => {
            eprintln!("[ipglass] {what} 内部 panic，已拦下（进程继续）");
            std::ptr::null()
        }
    }
}

// ---------- `ipglass_render` 的返回码（托管侧 `LiquidGlass.Classify` 按这张表解析） ----------
//
// ★ TD-09（2026-12-05）：以前只有"0 = 成功"和"负数 = 失败"两档，于是
// "这一拍不需要合成"（`needs_compose == false`）也只能 `return 0`。
// 托管侧把 `rc >= 0` 一律当成功并**重置**失败计数，后果是：
// 设备丢失之后 `capture()` 每拍都失败 → `needs_compose` 永远是 false →
// `ipglass_render` 每拍都回 0（"成功"）→ 那条"连续 30 帧失败就退回默认材质"的
// 兜底**永远不会触发**（死代码）。用户看到的就是"液态磨砂突然没了、日志一片安静"。
//
// 现在分成三档：
//   · `0`  = **成功合成了新帧**（含"设备丢失→重建→重试"成功这一路）；
//   · `1`  = **这一拍不需要合成**，画面本来就是对的。没做事、也没出错 ——
//            托管侧既不能拿它重置失败计数，也不能拿它累加失败计数；
//   · `<0` = 失败。既有码**一个都不重新编号**（托管侧日志、自检、历史工单都按它们对）。

/// 成功合成了新帧。
pub const IPGLASS_OK_COMPOSED: i32 = 0;

/// 这一拍不需要合成（`needs_compose == false` / 不可见）。
pub const IPGLASS_OK_SKIPPED: i32 = 1;

/// 句柄为空（原生侧）。
pub const IPGLASS_ERR_NULL: i32 = -1;

/// 还没等到第一帧（桌面复制一次都没成功过）。
pub const IPGLASS_ERR_NO_FRAME: i32 = -2;

/// present 失败（合成算完了，但贴不到分层窗口上）。
pub const IPGLASS_ERR_PRESENT: i32 = -3;

/// 这次调用内部 panic 了（见 `ffi_guard*`）。
pub const IPGLASS_ERR_PANIC: i32 = -4;

/// 设备丢失（`DXGI_ERROR_DEVICE_REMOVED` / `RESET` …）且**重建也失败**。
///
/// 新增的这一档是为了让"这台机器的图形栈彻底坏了"和"这一帧运气不好"在日志里分得开：
/// 前者每帧都会回这个码，30 帧兜底一定会把玻璃整层撤掉（退回默认材质）；
/// 后者只会零星出现，画面自己就恢复了。
pub const IPGLASS_ERR_DEVICE_LOST: i32 = -5;

/// **抓不到桌面**（设备是健康的，是桌面复制这一层不行）。
///
/// 典型现场：锁屏、远程桌面接管、别的进程正占着同一个 output（`ACCESS_LOST` 之后
/// 重试仍失败）、HDR 源格式反复变化。
///
/// 新增这一档的理由与 `-5` 相同：以前这种"我一直抓不到帧"的状态在导出层看起来
/// 是 `0`（成功），托管侧于是永远不撤玻璃 —— 面板是一块**没有背景的空玻璃**，
/// 用户以为功能坏了，日志一片安静。现在它会稳定回负数，30 帧兜底就会把整层撤掉、
/// 退回默认材质（宁可不好看，也不能是一块空洞）。
pub const IPGLASS_ERR_CAPTURE: i32 = -6;

unsafe extern "system" fn wndproc(hwnd: HWND, msg: u32, wp: WPARAM, lp: LPARAM) -> LRESULT {
    DefWindowProcW(hwnd, msg, wp, lp)
}

#[no_mangle]
pub extern "C" fn ipglass_create() -> *mut Glass {
    ffi_guard_ptr("ipglass_create", ipglass_create_impl)
}

fn ipglass_create_impl() -> *mut Glass {
    unsafe {
        let hinst = windows::Win32::System::LibraryLoader::GetModuleHandleW(None).unwrap_or_default();
        let cls = windows::core::HSTRING::from(CLASS_NAME);
        let wc = WNDCLASSW {
            style: CS_HREDRAW | CS_VREDRAW,
            lpfnWndProc: Some(wndproc),
            hInstance: hinst.into(),
            lpszClassName: PCWSTR(cls.as_ptr()),
            ..Default::default()
        };
        RegisterClassW(&wc);

        let hwnd = match CreateWindowExW(
            /* WS_EX_TRANSPARENT：玻璃窗口现在比面板大一圈（四周是投影边距），
             * 不加这个的话那一圈会**吃掉鼠标点击** —— 面板旁边 40px 的桌面也点不动了。
             * 面板本体在 Qbar 窗口下面一层，Qbar 自己照常收点击。 */
            WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST | WS_EX_LAYERED | WS_EX_TRANSPARENT,
            PCWSTR(cls.as_ptr()),
            PCWSTR(windows::core::HSTRING::from("InputPlus Glass").as_ptr()),
            WS_POPUP,
            -32000, -32000, 100, 100,
            None, None, Some(windows::Win32::Foundation::HINSTANCE(hinst.0)),
            None,
        ) {
            Ok(h) => h,
            Err(e) => {
                eprintln!("[ipglass] CreateWindowExW failed: {e}");
                return std::ptr::null_mut();
            }
        };
        /* 默认把自己排除在抓屏之外（否则会把自己拍进背景，越糊越糊）。
         * IPGLASS_ALLOW_CAPTURE=1 时跳过 —— 只给"验证截图"用，因为排除之后
         * 连我们自己的截图 API 也看不见这个窗口。 */
        if std::env::var_os("IPGLASS_ALLOW_CAPTURE").is_none() {
            let _ = SetWindowDisplayAffinity(hwnd, WINDOW_DISPLAY_AFFINITY(WDA_EXCLUDEFROMCAPTURE));
        }

        /* 第 1 代设备上下文：设备 + 上下文 + 着色器 + 固定管线状态，全部封在 `DeviceCtx` 里
         * （见那里的注释）。设备丢失之后 `rebuild()` 会再建第 2、3…代。 */
        let dctx = match DeviceCtx::create(1) {
            Ok(c) => c,
            Err(e) => {
                eprintln!("[ipglass] 设备上下文创建失败: {}", e.message());
                let _ = DestroyWindow(hwnd);
                return std::ptr::null_mut();
            }
        };

        let g = Box::new(Glass {
            hwnd,
            qbar: HWND::default(),
            visible: false,
            x: 0,
            y: 0,
            w: 100,
            h: 100,
            panel_w: 100,
            panel_h: 100,
            dpi: 1.0,
            dctx,
            duplicator: Duplicator::empty(),
            mat: ComposeParams::default(),
            blur_strength: 1.0,
            blur_amt: 1.0,
            have_frame: false,
            idle_ticks: 0,
            rotation: 1,
            presenter: Presenter::empty(),
            epoch: std::time::Instant::now(),
            needs_compose: true,
            pending_show: false,
            blit: Vec::new(),
            last_lost: 0,
            diag: Diag::new(),
        });
        Box::into_raw(g)
    }
}

#[no_mangle]
pub extern "C" fn ipglass_destroy(g: *mut Glass) {
    ffi_guard_unit("ipglass_destroy", || ipglass_destroy_impl(g));
}

fn ipglass_destroy_impl(g: *mut Glass) {
    if g.is_null() {
        return;
    }
    unsafe {
        let b = Box::from_raw(g);
        let _ = DestroyWindow(b.hwnd);
    }
}

#[no_mangle]
pub extern "C" fn ipglass_attach_qbar(g: *mut Glass, qbar: HWND) {
    ffi_guard_unit("ipglass_attach_qbar", || ipglass_attach_qbar_impl(g, qbar));
}

fn ipglass_attach_qbar_impl(g: *mut Glass, qbar: HWND) {
    if let Some(gl) = unsafe { g.as_mut() } {
        gl.qbar = qbar;
    }
}

#[no_mangle]
pub extern "C" fn ipglass_set_rect(g: *mut Glass, x: i32, y: i32, w: u32, h: u32) {
    ffi_guard_unit("ipglass_set_rect", || ipglass_set_rect_impl(g, x, y, w, h));
}

fn ipglass_set_rect_impl(g: *mut Glass, x: i32, y: i32, w: u32, h: u32) {
    if let Some(gl) = unsafe { g.as_mut() } {
        let pw = w.max(1);
        let ph = h.max(1);
        /* 窗口尺寸 = 面板 + 两侧投影边距，边距本身随 dpi 变。所以**先把边距和
         * 目标窗口尺寸算出来**，提前返回的判据必须把它们一起比：
         * 只比面板矩形的话，换到另一台不同 DPI 的显示器时面板没变、
         * 边距就永远不会更新（画面整体偏移 + 投影被切）。 */
        let pad = gl.pad_px() as u32;
        let win_w = pw + pad * 2;
        let win_h = ph + pad * 2;
        if gl.panel_w == pw
            && gl.panel_h == ph
            && gl.x == x
            && gl.y == y
            && gl.w == win_w
            && gl.h == win_h
        {
            return;
        }
        /* 只有**尺寸**变了才需要重建出图那一半（final_tex / staging / blit）。
         * 纯移动（拖 Qbar、贴边换位置）时尺寸没变，重建等于每帧丢一张 824×447 的
         * 纹理再分配一张 —— 拖动时白白抖内存，还让"上一帧"的比较永远失效。 */
        let size_changed = gl.panel_w != pw || gl.panel_h != ph || gl.w != win_w || gl.h != win_h;
        gl.panel_w = pw;
        gl.panel_h = ph;
        gl.x = x;                                   // 面板左上角（桌面坐标）
        gl.y = y;
        gl.w = win_w;                               // 窗口 = 面板 + 两侧投影边距
        gl.h = win_h;
        place_glass_window(gl, SWP_NOACTIVATE);
        /* 尺寸变了才重建"出图那一半"：桌面复制的会话**必须留着** ——
         * Qbar 的高度会随搜索结果条数变化，每次重建 DuplicateOutput
         * 要几十毫秒，打字时会明显卡。 */
        if size_changed {
            gl.dctx.final_tex = Target::empty();
            gl.duplicator.drop_staging();
            gl.blit.clear();
            /* F07：blit 已清空，读侧归属必须拨回 frame 侧 —— 否则 `current()` 还会去读
             * `last_blit` 里的旧帧（调试像素 / 导出拿到的是上一个尺寸的画面）。 */
            gl.presenter.invalidate_current();
        }
        gl.needs_compose = true;
    }
}

#[no_mangle]
pub extern "C" fn ipglass_set_visible(g: *mut Glass, visible: i32) {
    ffi_guard_unit("ipglass_set_visible", || ipglass_set_visible_impl(g, visible));
}

fn ipglass_set_visible_impl(g: *mut Glass, visible: i32) {
    if let Some(gl) = unsafe { g.as_mut() } {
        gl.visible = visible != 0;
        unsafe {
            gl.needs_compose = true;
            if gl.visible {
                /* 先不 Show：等 render() 把第一帧贴上去再显示，
                 * 免得"窗口已弹出、画面还没画"的那几十毫秒露馅。 */
                gl.pending_show = true;
            } else {
                gl.pending_show = false;
                /* 收起时把桌面复制会话**放掉**，别一直攥着。
                 *
                 * DXGI 的 DuplicateOutput 会话即使不取帧，也会让系统保持"有人在抓屏"
                 * 的状态；同进程里还有鼠标钩子，用户收起面板后鼠标照样发飘。
                 * 下次显示时 ensure_duplication 会重建（几十毫秒，面板本来就是渐入）。
                 * have_frame / last_blit 一起清掉：让下一次显示走完整的"抓帧 → 合成 →
                 * 贴图"，否则会拿上一轮的旧画面去比"有没有变化"。 */
                gl.duplicator.drop_session();
                gl.have_frame = false;
                gl.presenter.reset();
                let _ = ShowWindow(gl.hwnd, SW_HIDE);
            }
        }
    }
}

/// 兼容入口：老的 4 参数版本（染色 ARGB / 模糊 / 边缘高光 / 圆角）。
///
/// 保留它是为了让托管侧可以**分两步升级**：新代码走 `ipglass_set_material`，
/// 老代码继续调这个也还工作，只是其余材质项取默认值。
#[no_mangle]
pub extern "C" fn ipglass_set_params(g: *mut Glass, tint_argb: u32, blur: f32, rim: f32, radius: f32) {
    ffi_guard_unit("ipglass_set_params", || {
        ipglass_set_params_impl(g, tint_argb, blur, rim, radius)
    });
}

fn ipglass_set_params_impl(g: *mut Glass, tint_argb: u32, blur: f32, rim: f32, radius: f32) {
    if let Some(gl) = unsafe { g.as_mut() } {
        let mut d = MaterialDesc::default();
        d.tint_rgb = [
            ((tint_argb >> 16) & 0xFF) as f32 / 255.0,
            ((tint_argb >> 8) & 0xFF) as f32 / 255.0,
            (tint_argb & 0xFF) as f32 / 255.0,
        ];
        d.tint_opacity = ((tint_argb >> 24) & 0xFF) as f32 / 255.0;
        d.blur = blur;
        d.radius_px = radius;
        /* 旧的 rim（0~1）粗映射到新的 highlight（0~2）：老配置里的 0.8
         * 大致等于参考实现 Thin 材质的 0.42 那档观感。 */
        d.highlight = (rim * 1.05).clamp(0.0, 2.0);
        gl.blur_amt = d.blur;
        gl.blur_strength = spread_of(d.blur);
        d.apply_to(&mut gl.mat);
        gl.needs_compose = true;
    }
}

/// 模糊倍率 → Kawase 的半个纹素偏移。
///
/// 参考实现的**桌面**模糊是 `RunBlur`：`blur_spread_ = 1.0f` 写死（`backdrop.cpp:243`），
/// 那条 `amt * 0.7` 是给 UI 模糊用的（`BlurUI`）。所以这里 1.0 必须还原成 1.0，
/// 以前乘 0.7 等于"默认就比参考清 30%"。
fn spread_of(blur: f32) -> f32 {
    blur.clamp(0.25, 2.2)
}

/// 模糊滑杆（0.3~3.0）→ heavy / soft 的基础混合权重。
///
/// 参考运行期 `mat_blur = 1.0`，即 **100% heavy**（`SetGlobalMaterial` 把三档的
/// blur_mix 全设成 1.0）。这里只给到 **0.90** 而不是 1.0，是为了给"磨砂"滑杆留
/// 10% 的余量 —— 到 1.0 的话 frost 再加也被 saturate 吃掉，磨砂滑杆会变成死滑杆
/// （probe 实测差 1.09/255，等于没接线）。0.90 与 1.0 的观感差在噪声底附近。
fn base_mix(blur_amt: f32) -> f32 {
    (blur_amt.clamp(0.3, 3.0) / 1.0).powf(0.85).clamp(0.0, 0.90)
}

/// 设置整套材质。托管侧每次参数变化调一次即可（内部只记字段，不重建资源）。
///
/// 结构体字段顺序必须和 C# 的 `LiquidGlass.MaterialDesc` **完全一致**；
/// 加字段只能加在末尾（老 DLL / 老托管侧混用时，多出来的字段被忽略而不是错位）。
#[no_mangle]
pub extern "C" fn ipglass_set_material(g: *mut Glass, desc: *const MaterialDesc) {
    ffi_guard_unit("ipglass_set_material", || ipglass_set_material_impl(g, desc));
}

fn ipglass_set_material_impl(g: *mut Glass, desc: *const MaterialDesc) {
    if g.is_null() || desc.is_null() {
        return;
    }
    let gl = unsafe { &mut *g };
    let d = unsafe { *desc };
    let new_dpi = d.dpi();
    let dpi_changed = (gl.dpi - new_dpi).abs() > 1e-4;
    gl.dpi = new_dpi;
    gl.blur_amt = d.blur;
    gl.blur_strength = spread_of(d.blur);
    d.apply_to(&mut gl.mat);
    /* 投影边距 = 基准 × dpi，所以 dpi 一变窗口尺寸就变（拖到另一台不同缩放的显示器
     * 就是这条路）。处置照 `set_rect` 的 `size_changed`：重算窗口、摆位置，
     * 并把"出图那一半"（final_tex / staging / blit）作废 —— 它们的尺寸必须是窗口尺寸。 */
    if dpi_changed && gl.panel_w > 0 {
        let pad = gl.pad_px() as u32;
        gl.w = gl.panel_w + pad * 2;
        gl.h = gl.panel_h + pad * 2;
        place_glass_window(gl, SWP_NOACTIVATE);
        gl.dctx.final_tex = Target::empty();
        gl.duplicator.drop_staging();
        gl.blit.clear();
        /* F07：同 set_rect —— blit 清空后读侧归属拨回 frame 侧（不能读旧帧）。 */
        gl.presenter.invalidate_current();
    }
    gl.needs_compose = true;
}

#[no_mangle]
pub extern "C" fn ipglass_render(g: *mut Glass) -> i32 {
    /* panic 时回 -4：托管侧 `GlassLoop` 只把它算作一次失败，连续 30 次才整层撤掉 ——
     * 也就是说单次 panic 只会让玻璃晚一帧，比"进程没了"轻几个数量级。 */
    ffi_guard_i32("ipglass_render", IPGLASS_ERR_PANIC, || ipglass_render_impl(g))
}

fn ipglass_render_impl(g: *mut Glass) -> i32 {
    let gl = match unsafe { g.as_mut() } {
        Some(x) => x,
        None => return IPGLASS_ERR_NULL,
    };
    /* 不可见 = 这一拍什么都不做。**这不等于成功**（回 1，见返回码表）：
     * 托管侧靠"成功"重置失败计数，把"没干活"报成成功正是本缺陷的一半原因 ——
     * 面板收起 / 玻璃还没显示的那些拍，全都在悄悄给失败计数清零。 */
    if !gl.visible {
        return IPGLASS_OK_SKIPPED;
    }
    /* 设备健康检查放在最前面：D3D11 在设备丢失之后**大部分调用是静默 no-op**，
     * 等"某次调用返回失败"往往已经白跑好几帧（而且失败的那次不一定是设备引起的）。
     * `GetDeviceRemovedReason` 是唯一权威的问法 —— 这一句就是"设备丢了也能自己好"的入口。 */
    if let Some(code) = gl.device_lost_reason() {
        return render_after_device_lost(gl, code);
    }
    let rc = gl.render_frame();
    /* 这一帧失败了，再问一次设备 —— 抓帧 / 贴图失败常常**正是**设备丢失的第一现场
     * （`AcquireNextFrame` 返回 DEVICE_REMOVED、`Map` 返回 DEVICE_REMOVED）。
     * 是设备问题就地重建 + 重试一次；不是的话按原语义把负数码交回去。 */
    if rc < 0 {
        if let Some(code) = gl.device_lost_reason() {
            return render_after_device_lost(gl, code);
        }
    }
    rc
}

/// 设备丢了之后：重建设备上下文，成功后**重试一次本帧**。
///
/// 为什么是"重试一次"而不是"等下一拍"：Qbar 是弹出式窗口，一次只显示几秒；
/// 驱动升级 / 休眠唤醒 / TDR 恰好落在这几秒里时，用户要么看到玻璃、要么看到没有玻璃。
/// 重建一次的成本是 `D3D11CreateDevice`（硬件路径，几毫秒）+ 4 个 HLSL 编译，
/// 在这一帧里做完画面就是连续的；留给下一拍的话这一帧一定是空的。
///
/// 只重试**一次**：重建之后设备还是不可用（驱动彻底坏了、显卡被禁用了），
/// 那就不是"这一帧"的问题，把 `IPGLASS_ERR_DEVICE_LOST` 交回去让托管侧的
/// 30 帧兜底把整层撤掉 —— 每帧都重建会变成一条在渲染线程上不停建 D3D 设备的死循环。
fn render_after_device_lost(gl: &mut Glass, code: u32) -> i32 {
    /* 记下来（不会被后续 note 覆盖，见 `Glass::last_lost`），
     * 再写一条人能读的 note 给 `ipglass_last_error` / `--glass-diag`。 */
    gl.last_lost = code;
    gl.note(&format!("设备丢失 0x{code:08X}，正在重建设备上下文"));
    match gl.rebuild_device() {
        Ok(()) => {
            let gen = gl.generation();
            let rc = gl.render_frame();
            if rc < 0 {
                gl.note(&format!(
                    "设备丢失 0x{code:08X}：已重建为第 {gen} 代设备，但重试本帧仍失败 (rc={rc})"
                ));
            } else {
                gl.note(&format!("设备丢失 0x{code:08X}：已重建为第 {gen} 代设备，本帧已恢复"));
            }
            rc
        }
        Err(e) => {
            gl.note(&format!("设备丢失 0x{code:08X}：重建失败 —— {}", e.message()));
            IPGLASS_ERR_DEVICE_LOST
        }
    }
}

/// 设备丢失之后要用到的几个跨代操作（都挂在这里，`DeviceCtx` 只管它自己那一代）。
impl Glass {
    /// 设备是不是已经没了（转发给 `DeviceCtx`，见那里的注释）。
    fn device_lost_reason(&self) -> Option<u32> {
        self.dctx.device_lost_reason()
    }

    /// 当前设备代次（`ipglass_device_generation` 导出它）。
    fn generation(&self) -> u32 {
        self.dctx.generation
    }

    /// 换一代设备上下文，并把**依赖上一代设备的所有状态**复位。
    ///
    /// 除了 `DeviceCtx` 自己那些资源（它在 `Drop` 里按 D3D 的严格顺序放掉），
    /// 还要清三样跨代状态，缺一样都会留下"重建了但画面还是坏的"：
    ///   · `have_frame` —— 上一代的桌面图像没了。不清的话 `render_frame` 会以为
    ///     "已经有帧了"，拿一张空的 `desktop` 去合成（症状：重建后第一帧灰板/黑块）；
    ///   · `idle_ticks` —— 不清的话可能正好落在"降频"的那几拍上，
    ///     重建后的第一帧根本不试抓屏，直接回 `-2`；
    ///   · `presenter.reset()`（去重基准 `last_blit` 与当前帧归属）—— 不清的话"新画面 == 旧画面"会把第一次
    ///     `UpdateLayeredWindow` 省掉，窗口在 DWM 重新合成之前停在上一个驱动的旧内容上。
    fn rebuild_device(&mut self) -> Result<(), DeviceError> {
        /* ★ 顺序是有意的：**先把挂在旧设备上的资源放掉，再换设备**。
         *
         * `Duplicator` 里的桌面包与复制会话还攥着旧 `ID3D11Device` 的 COM 引用。
         * 如果先 `dctx.rebuild()`（`*self = next` 析构旧一代），旧 device 会被这些
         * 纹理吊着不放 —— 正是 `DeviceCtx::Drop` 注释里那条"某一代 device 永远不真正
         * 释放（显存泄漏，重建几次就爆）"。
         *
         * 代价是：即使这一代重建失败，桌面包也已经放掉了。但那是**该放**的 ——
         * 它属于一代已经废掉的设备，留着也用不了；下一拍 `acquire` 会按
         * `tex.is_none()` 重新建（`need_rebuild` 那一支），自我修复。 */
        self.duplicator.reset();
        self.dctx.rebuild()?;
        self.have_frame = false;
        self.idle_ticks = 0;
        self.presenter.reset();
        self.needs_compose = true;
        Ok(())
    }

    /// 一帧：抓帧（必要时）→ 模糊 → 合成 → 贴图。
    ///
    /// 返回值就是导出层的返回码，语义见文件里那张返回码表：
    /// `0` 合成了新帧 / `1` 不需要合成 / 负数码失败。
    /// **本函数不碰设备重建** —— 那是 `ipglass_render_impl` 的事（见
    /// `render_after_device_lost`），这样"重试一次"就是简单地再调一次本函数。
    fn render_frame(&mut self) -> i32 {
        /* 出图那一半（final_tex / staging）放在这里而不是写在调用方：
         * 设备重建之后它们是空的（`Target::empty()`），必须**每一帧**都确认一次。
         * `ensure_final` 自己会比对尺寸短路，存在时不花任何代价。 */
        self.ensure_final();
        /* 只在"真的需要重画"的时候干活：
         *   · 桌面来了新帧 → 跑一遍模糊；
         *   · 窗口挪了 / 参数变了 → 用已有的模糊图重新合成。
         * 两样都没有就直接返回 —— 这是 Qbar 打开着但背后静止时 CPU 接近 0 的原因
         * （以前每拍都跑 6+5 级 Kawase，实测吃掉约 3 个核）。 */
        /* L3（2026-12-03）：静止时把**抓帧**也降频。
         *
         * `AcquireNextFrame(0)` 本身不贵，但它是每拍一次内核调用，宿主会按渲染帧率
         * 一直调进来；桌面静止时 60 次/秒全是白问。连续 8 拍没有新画面之后，
         * 改成每 8 拍问一次（≈8Hz）—— 有变化最多晚 125ms 发现，而"静止"这个前提
         * 下 125ms 完全够（人眼要的是面板出现时是新的，不是静止时每帧都问一遍）。 */
        let idle = self.idle_ticks;
        let probe = idle < 8 || idle % 8 == 0;
        if probe {
            /* ★ TD-09：三种结果分开处理。
             *   · Frame  → 跑模糊、标脏，随后合成（0）；
             *   · Idle   → 这一拍桌面没变，什么都不用做（后续会走 1 = 不需要合成）；
             *   · Failed → **抓不到桌面**，直接报失败（-6）。以前这一支同样返回"成功"，
             *     于是"设备还好、但永远抓不到帧"的机器（锁屏 / 远程桌面接管 /
             *     别的进程占着输出）上，30 帧兜底永远数不到失败 —— 面板一辈子是空玻璃。 */
            match self.capture() {
                CaptureOutcome::Frame => {
                    self.blur();
                    self.needs_compose = true;
                    self.idle_ticks = 0;
                }
                CaptureOutcome::Idle => {
                    if self.idle_ticks < 1000 {
                        self.idle_ticks += 1;
                    }
                }
                CaptureOutcome::Failed => {
                    if self.idle_ticks < 1000 {
                        self.idle_ticks += 1;
                    }
                    return IPGLASS_ERR_CAPTURE;
                }
            }
        } else if self.idle_ticks < 1000 {
            self.idle_ticks += 1;
        }
        /* 液态波动是**时间函数**：背后不动也得重画，否则那个 sin/cos 永远不会重新求值
         * （`needs_compose` 只会被"新帧/参数变化/窗口移动"置位）。
         * 以前这一项是死的：打开"液态波动"看不出任何动静。 */
        if self.mat.mat4[1] > 0.001 {
            self.needs_compose = true;
        }
        /* 一帧桌面都没抓到过：**不要出图**。
         *
         * 以前这里会继续拿未初始化的纹理去合成，实测整片糊成品红（#FF00FF）——
         * 因为 D3D11 的纹理初始内容未定义，采样到的是随机位模式。
         * 现在模糊链虽然清成了灰，但"一块灰板盖住桌面"同样像坏了；
         * 返回 -2 让上层知道"还在等第一帧"，它只会记一次失败、下一拍再来。 */
        if !self.have_frame {
            return IPGLASS_ERR_NO_FRAME;
        }
        /* ★ TD-09：这里以前是 `return 0`（"成功"）。现在回 1（"不需要合成"）——
         * 托管侧据此区分"真的画了一帧"和"这一拍什么都没干"，那条 30 帧兜底才数得到失败。 */
        if !self.needs_compose {
            return IPGLASS_OK_SKIPPED;
        }
        self.compose();
        if self.present() {
            self.needs_compose = false;
            if self.pending_show {
                self.pending_show = false;
                place_glass_window(self, SWP_NOACTIVATE | SWP_SHOWWINDOW);
            }
            IPGLASS_OK_COMPOSED
        } else {
            IPGLASS_ERR_PRESENT
        }
    }
}

/// 把玻璃窗口摆到"面板矩形 + 四周一圈投影边距"的位置。
///
/// ★ 2026-12-03 修：**全文件只有这一处允许算窗口坐标**。
///
/// 以前 `set_rect` 和 `pending_show` 各写了一遍 SetWindowPos，而后者漏了
/// `- SHADOW_PAD` —— 首次显示时玻璃窗口比面板整整右下偏一整圈边距。
/// 更糟的是它不会被下一帧纠正：`set_rect` 在"宽高与坐标都没变"时提前返回，
/// 所以这个偏移会一直留着，直到窗口尺寸变化（打字、结果条数变了）才被顺手带回
/// 正确位置 —— 这正是用户报的"弹出来不完整/两个 Qbar 错位，一打字就正常"。
///
/// 边距也必须走 `pad_px()`（基准 × dpi）：这里和 `set_rect` 里算窗口尺寸用的是
/// 同一个数，否则 150% 屏上窗口和内容会差一圈。
fn place_glass_window(gl: &Glass, flags: SET_WINDOW_POS_FLAGS) {
    let insert_after = if gl.qbar.is_invalid() { HWND::default() } else { gl.qbar };
    let pad = gl.pad_px();
    unsafe {
        let _ = SetWindowPos(
            gl.hwnd,
            Some(insert_after),
            gl.x - pad,
            gl.y - pad,
            gl.w as i32,
            gl.h as i32,
            flags,
        );
    }
}

/// 诊断用：返回回读缓冲里**正中心那个像素**的原始 BGRA 值（小端 u32）。
///
/// 为什么需要它：屏幕上看到怪颜色时，"到底是着色器算错了，还是 DIB/分层窗口这条
/// 落地路径错了"光看截图分不出来。直接读这个值就能定性：
///   · 值本身就不对 → 是 HLSL 或纹理格式的问题；
///   · 值是对的、屏幕不对 → 是 UpdateLayeredWindow / DIB 这一段的问题。
///
/// 取**中心**而不是左上角：左上角落在圆角之外，本来就该是 (0,0,0,0)。
#[no_mangle]
pub extern "C" fn ipglass_debug_pixel(g: *mut Glass) -> u32 {
    ffi_guard_u32("ipglass_debug_pixel", 0, || ipglass_debug_pixel_impl(g))
}

fn ipglass_debug_pixel_impl(g: *mut Glass) -> u32 {
    if let Some(gl) = unsafe { g.as_ref() } {
        let (w, h) = (gl.w as usize, gl.h as usize);
        /* F07：贴图成功后 `gl.blit` 与 `presenter.last_blit` 会交换 —— 当前帧只能走
         * 唯一入口 `current()`（直接读 gl.blit 会读到上一帧的旧缓冲）。 */
        let cur = gl.presenter.current(&gl.blit);
        if w > 0 && h > 0 && cur.len() >= w * 4 * h {
            let idx = (h / 2) * w * 4 + (w / 2) * 4;
            return u32::from_le_bytes([cur[idx], cur[idx + 1], cur[idx + 2], cur[idx + 3]]);
        }
    }
    0
}

#[no_mangle]
pub extern "C" fn ipglass_debug_mask(g: *mut Glass) -> i32 {
    ffi_guard_i32("ipglass_debug_mask", -1, || ipglass_debug_mask_impl(g))
}

fn ipglass_debug_mask_impl(g: *mut Glass) -> i32 {    let gl = match unsafe { g.as_mut() } { Some(x) => x, None => return -1 };
    let mut m = 0i32;
    if gl.duplicator.desktop.tex.is_some() { m |= 1; }
    if gl.duplicator.desktop.srv.is_some() { m |= 2; }
    m |= (gl.dctx.down.len() as i32) << 4;
    m |= (gl.dctx.up.len() as i32) << 8;
    if gl.dctx.blurred.srv.is_some() { m |= 4; }
    if gl.dctx.final_tex.rtv.is_some() { m |= 8; }
    if gl.dctx.ps_down.is_some() { m |= 1 << 16; }
    if gl.dctx.ps_up.is_some() { m |= 1 << 17; }
    if gl.dctx.ps_compose.is_some() { m |= 1 << 18; }
    m
}

/// 诊断用：把**上一帧真正贴到屏幕上的像素**（present 用的回读缓冲）存成 BMP。
///
/// 为什么不用屏幕截图：玻璃窗口带 `WDA_EXCLUDEFROMCAPTURE`（否则会把自己拍进背景），
/// 这条限制对 BitBlt 同样生效；而关掉它又会让模糊链吃进自己的上一帧，画面越糊越亮。
/// 直接导出 `blit` 既绕开这两件事，又正是"呈现效果"本身。
///
/// 返回 0 成功；-1 没有可用的帧。
#[no_mangle]
pub extern "C" fn ipglass_debug_save_bmp(g: *mut Glass, path: *const u8) -> i32 {
    ffi_guard_i32("ipglass_debug_save_bmp", -1, || ipglass_debug_save_bmp_impl(g, path))
}

fn ipglass_debug_save_bmp_impl(g: *mut Glass, path: *const u8) -> i32 {
    let gl = match unsafe { g.as_mut() } {
        Some(x) => x,
        None => return -1,
    };
    /* F07：当前帧可能在上屏器手里（贴图成功后做过 swap）—— 统一走 current()。 */
    let cur = gl.presenter.current(&gl.blit);
    let (w, h) = (gl.w as usize, gl.h as usize);
    if w == 0 || h == 0 || cur.len() < w * 4 * h || path.is_null() {
        return -1;
    }
    let path = unsafe { std::ffi::CStr::from_ptr(path as *const i8) }
        .to_string_lossy()
        .to_string();
    let row = w * 4;
    let image = row * h;
    let mut out = Vec::with_capacity(54 + image);
    out.extend_from_slice(b"BM");
    out.extend_from_slice(&((54 + image) as u32).to_le_bytes());
    out.extend_from_slice(&0u32.to_le_bytes());
    out.extend_from_slice(&54u32.to_le_bytes());
    out.extend_from_slice(&40u32.to_le_bytes());          // BITMAPINFOHEADER
    out.extend_from_slice(&(w as i32).to_le_bytes());
    out.extend_from_slice(&(h as i32).to_le_bytes());     // bottom-up
    out.extend_from_slice(&1u16.to_le_bytes());
    out.extend_from_slice(&32u16.to_le_bytes());
    out.extend_from_slice(&0u32.to_le_bytes());           // BI_RGB
    out.extend_from_slice(&(image as u32).to_le_bytes());
    out.extend_from_slice(&2835u32.to_le_bytes());
    out.extend_from_slice(&2835u32.to_le_bytes());
    out.extend_from_slice(&0u32.to_le_bytes());
    out.extend_from_slice(&0u32.to_le_bytes());
    for y in (0..h).rev() {
        out.extend_from_slice(&cur[y * row..y * row + row]);
    }
    match std::fs::write(&path, &out) {
        Ok(_) => 0,
        Err(e) => {
            gl.note(&format!("写 BMP 失败: {e}"));
            -1
        }
    }
}

#[no_mangle]
pub extern "C" fn ipglass_last_error(g: *mut Glass) -> *const u8 {
    ffi_guard_cstr("ipglass_last_error", || ipglass_last_error_impl(g))
}

fn ipglass_last_error_impl(g: *mut Glass) -> *const u8 {    if g.is_null() {
        return std::ptr::null();
    }
    let gl = unsafe { &*g };
    /* 必须回一个 **NUL 结尾** 的字符串：托管侧是按 ANSI C 字符串读的。
     * 以前这里返回的是 `String::as_ptr()` —— String 不保证结尾有 0，
     * 于是诊断信息读出来是乱码（甚至读越界）。缓存成 CString 才对。 */
    gl.diag.cstr_ptr()
}

/// 设备代次：每次 `D3D11CreateDevice` 成功（初次创建 / 设备丢失后重建）都 +1。
///
/// ★ 为什么托管侧需要它（TD-09 的诊断要求）：设备丢失之后画面会**自己恢复**，
/// 日志里除了一条 note 没有任何可见变化 —— "玻璃刚才黑了一下又好了"和
/// "玻璃一直是好的"在观感上分不出来。把代次暴露出来之后，`--glass-diag` 就能回答
/// "这台机器上跑一次诊断，设备被重建过几次"：代次 > 1 说明这台机器的图形栈确实不稳
/// （驱动升级 / TDR / 远程桌面接管），值得写进报告而不是当成偶发。
///
/// 返回 `-1` = 句柄为空。
#[no_mangle]
pub extern "C" fn ipglass_device_generation(g: *mut Glass) -> i32 {
    ffi_guard_i32("ipglass_device_generation", -1, || {
        match unsafe { g.as_ref() } {
            Some(gl) => gl.dctx.generation as i32,
            None => -1,
        }
    })
}

/// 最近一次设备丢失的 HRESULT（`0` = 这一代设备从未丢过）。
///
/// 单独一个导出而不是并进 `ipglass_last_error`：`last_error` 是"最近一条 note"，
/// 会被任何后续 note 覆盖，而"这代设备为什么被换掉"必须能稳定读到。
/// 托管侧拿它去查 `DXGI_ERROR_DEVICE_REMOVED` / `RESET` / `HUNG` / `DRIVER_INTERNAL_ERROR`
/// 这几个人话名字（`--glass-diag` 输出的"最近一次丢失原因"就是它）。
#[no_mangle]
pub extern "C" fn ipglass_device_lost_reason(g: *mut Glass) -> i32 {
    ffi_guard_i32("ipglass_device_lost_reason", 0, || {
        match unsafe { g.as_ref() } {
            Some(gl) => gl.last_lost as i32,
            None => 0,
        }
    })
}

/// 两侧结构体大小（字节）—— C# 自检拿 `Marshal.SizeOf` 对。
///
/// 为什么需要它：`MaterialDesc` 是裸 `#[repr(C)]` / `Sequential` 的 f32 序列，
/// 字段增删不同步时**不报错**，症状是花屏 / 越界 / 某个滑杆拖到底才有变化。
/// 只有这个数能当哨兵（`--selftest` 里那条"结构体大小一致"）。
#[no_mangle]
pub extern "C" fn ipglass_material_size() -> u32 {
    std::mem::size_of::<MaterialDesc>() as u32
}

/// 诊断：把 `desc` 做一次 `apply_to`（纯栈上计算，不碰设备、不碰任何 `Glass`），
/// 按固定顺序写 float 到 `out`：
/// `[radius_px, refr_strength, refr_band, chroma, border_width,
///   shadow_radius, shadow_offset_y, cursor_size]`
/// —— 全是 `ComposeParams` 里**已经乘过 dpi 之后**的值。
///
/// 返回**实际写入个数**：最多 8 个（`n > 8` 按 8 算，多出来的槽位不碰）。
/// `desc` / `out` 为空返回 -1（一个都不写）；`n == 0` 返回 0。
///
/// 存在的理由：DPI 换算只有一个 choke point（`apply_to`），这里就是它唯一
/// 可被托管侧断言到的出口 —— 否则"逻辑像素乘了几次"只能靠肉眼比截图。
#[no_mangle]
pub extern "C" fn ipglass_dpi_probe(desc: *const MaterialDesc, out: *mut f32, n: u32) -> i32 {
    ffi_guard_i32("ipglass_dpi_probe", -1, || {
        if desc.is_null() || out.is_null() {
            return -1;
        }
        let count = n.min(8) as usize;
        if count == 0 {
            return 0;
        }
        let d = unsafe { *desc };
        let mut p = ComposeParams::default();
        d.apply_to(&mut p);
        let vals = [
            p.radius_px,
            p.mat1[0],
            p.mat1[1],
            p.mat1[2],
            p.mat2[2],
            p.mat6[1],
            p.mat6[2],
            p.mat13[2],
        ];
        unsafe { std::ptr::copy_nonoverlapping(vals.as_ptr(), out, count) };
        count as i32
    })
}

// ---------- 单元测试（`cargo test`，不依赖 D3D 设备） ----------

#[cfg(test)]
mod tests {
    use super::*;

    /// 返回码表自证。
    ///
    /// 为什么值得写：这张表是**跨语言契约**（原生侧 `ipglass_render` ↔ 托管侧
    /// `LiquidGlass.Classify`）。TD-09 的要害就是"0 同时表示成功与没干活"，
    /// 谁把这个区分改回去，这里会立刻红。
    #[test]
    fn render_codes_keep_their_meaning() {
        assert_eq!(IPGLASS_OK_COMPOSED, 0);
        assert_eq!(IPGLASS_OK_SKIPPED, 1);
        assert_eq!(IPGLASS_ERR_NULL, -1);
        assert_eq!(IPGLASS_ERR_NO_FRAME, -2);
        assert_eq!(IPGLASS_ERR_PRESENT, -3);
        assert_eq!(IPGLASS_ERR_PANIC, -4);
        assert_eq!(IPGLASS_ERR_DEVICE_LOST, -5);
        assert_eq!(IPGLASS_ERR_CAPTURE, -6);
        /* "这一拍不需要合成"必须严格区别于"合成成功" —— 这一个 assert 就是本缺陷的
         * 全部要害：两者一旦相等，托管侧那条 30 帧兜底立刻退化成死代码。 */
        assert_ne!(IPGLASS_OK_COMPOSED, IPGLASS_OK_SKIPPED);
        /* 托管侧既有判据是 `rc < 0` = 失败，新码不能破它。 */
        for code in [
            IPGLASS_ERR_NULL,
            IPGLASS_ERR_NO_FRAME,
            IPGLASS_ERR_PRESENT,
            IPGLASS_ERR_PANIC,
            IPGLASS_ERR_DEVICE_LOST,
            IPGLASS_ERR_CAPTURE,
        ] {
            assert!(code < 0, "失败码必须是负数：{code}");
        }
    }

    #[test]
    fn device_lost_codes_are_recognised() {
        assert!(is_device_lost(0x887A0005)); // DXGI_ERROR_DEVICE_REMOVED
        assert!(is_device_lost(0x887A0007)); // DXGI_ERROR_DEVICE_RESET
        assert!(is_device_lost(0x887A0006)); // DXGI_ERROR_DEVICE_HUNG
        assert!(is_device_lost(0x887A0020)); // DXGI_ERROR_DRIVER_INTERNAL_ERROR
        /* 下面这三个**绝对不能**算设备丢失：
         *   · 0x887A0027 WAIT_TIMEOUT —— 桌面静止时的正常返回，算错就是每帧重建设备；
         *   · 0x887A0022 ACCESS_LOST —— 另一个进程接管了输出，放掉复制会话重取即可；
         *   · 0 —— S_OK。 */
        assert!(!is_device_lost(0x887A0027));
        assert!(!is_device_lost(0x887A0022));
        assert!(!is_device_lost(0));
    }
}
