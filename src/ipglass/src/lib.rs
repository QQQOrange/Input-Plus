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
use windows::core::{Interface, PCWSTR};
use windows::Win32::Foundation::{HWND, LPARAM, LRESULT, WPARAM, HMODULE, RECT};
use windows::Win32::Foundation::{COLORREF, HANDLE, POINT, SIZE};

use windows::Win32::Graphics::Direct3D::{D3D_DRIVER_TYPE_HARDWARE, D3D_FEATURE_LEVEL_11_0};
use windows::Win32::Graphics::Direct3D11::*;
use windows::Win32::Graphics::Direct3D11::D3D11_SDK_VERSION;
use windows::Win32::Graphics::Dxgi::Common::{
    DXGI_FORMAT, DXGI_FORMAT_B8G8R8A8_UNORM, DXGI_FORMAT_UNKNOWN, DXGI_SAMPLE_DESC,
};
use windows::Win32::Graphics::Dxgi::*;
use windows::Win32::Graphics::Gdi::*;
use windows::Win32::UI::WindowsAndMessaging::*;

mod shaders;

const WDA_EXCLUDEFROMCAPTURE: u32 = 0x11;
const CLASS_NAME: &str = "InputPlus.LiquidGlass";
const DOWN_LEVELS: usize = 6;
const UP_LEVELS: usize = 5;

/// 面板四周留给投影的边距（物理像素）。
///
/// 玻璃窗口比 Qbar 面板**大一圈**：阴影要画在面板外面，而窗口就是我们的画布。
/// 64 是按参考实现里**最大那套**留的（Thick 材质 `shadow_radius=52 + offset_y=20`）；
/// 之前写的 40 只够 Thin（28+9），换到 Regular（46+16）就会被窗口边缘切掉。
const SHADOW_PAD: i32 = 64;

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
        }
    }
}

impl MaterialDesc {
    fn apply_to(&self, p: &mut ComposeParams) {
        p.tint = [
            self.tint_rgb[0],
            self.tint_rgb[1],
            self.tint_rgb[2],
            self.tint_opacity.clamp(0.0, 1.0),
        ];
        p.radius_px = self.radius_px.clamp(0.0, 64.0);
        /* 磨砂增益（乘在 erUse 上），不再是"整块均匀的模糊量"。 */
        p.blur_mix = self.frost.clamp(0.0, 1.0);
        p.mat0 = [
            self.saturation.clamp(0.0, 2.0),
            self.brightness.clamp(-0.5, 0.5),
            self.contrast.clamp(0.5, 2.0),
            self.grain.clamp(0.0, 0.12),
        ];
        /* chroma 上限从 12 放到 32：参考运行期是 30，原来那道上限让它永远追不上。 */
        p.mat1 = [
            self.refr_strength.clamp(0.0, 80.0),
            self.refr_band.clamp(1.0, 80.0),
            self.chroma.clamp(0.0, 32.0),
            self.highlight.clamp(0.0, 2.0),
        ];
        p.mat2 = [
            self.inner_shadow.clamp(0.0, 1.0),
            self.border_intensity.clamp(0.0, 1.0),
            self.border_width.clamp(0.5, 8.0),
            /* bevel_scale 参考运行期是 1.0（结构体默认 0.6），上限放到 1.5 */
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
            self.shadow_radius.clamp(0.0, 80.0),
            self.shadow_offset_y.clamp(-40.0, 40.0),
            self.lens_amount.clamp(0.0, 1.0),
        ];
        /* mat7.y/z/w：shadow_off_x / bevel_tilt / sat_pop。
         * mat7.x 留给 base_mix（compose 时按模糊滑杆算），这里不碰。 */
        p.mat7[1] = self.shadow_offset_x.clamp(-40.0, 40.0);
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
            self.cursor_size.clamp(2.0, 400.0),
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

/// 分层窗口用的 GDI 面：一张 32bpp 预乘 DIB + 一个内存 DC。
///
/// 为什么必须换成它：以前 present 走 `StretchDIBits` + `SRCCOPY` 直接糊到窗口 DC，
/// 而 GDI 的位图拷贝**根本不看 alpha** —— 也就是说合成着色器算出来的透明度
/// 在最后一步被整个丢掉，面板永远是实心的，用户拖"染色浓度"只能看到一点点色偏。
/// `UpdateLayeredWindow(ULW_ALPHA)` 才是 Windows 上真正认 per-pixel alpha 的路径。
struct LayeredSurface {
    dc: Option<HDC>,
    bitmap: Option<HBITMAP>,
    old: Option<HGDIOBJ>,
    bits: *mut core::ffi::c_void,
    w: u32,
    h: u32,
}

impl LayeredSurface {
    fn empty() -> Self {
        Self { dc: None, bitmap: None, old: None, bits: std::ptr::null_mut(), w: 0, h: 0 }
    }
}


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

    dev: ID3D11Device,
    ctx: ID3D11DeviceContext,
    dupl: Option<IDXGIOutputDuplication>,
    output_rect: RECT,

    desktop: Target,               // 抓到的整屏（源）
    down: Vec<Target>,             // 降采样链
    up: Vec<Target>,               // 升采样链
    blurred: Target,               // 模糊结果（重糊那一档，对应参考的 heavy_）
    soft: Target,                  // 轻糊那一档（对应参考的 soft_）：原图采一次 8 邻域
    final_tex: Target,             // 合成结果（窗口大小）
    staging: Option<ID3D11Texture2D>,

    vs_full: Option<ID3D11VertexShader>,
    ps_down: Option<ID3D11PixelShader>,
    ps_up: Option<ID3D11PixelShader>,
    ps_compose: Option<ID3D11PixelShader>,
    cb: Option<ID3D11Buffer>,
    /// 模糊强度（spread）用的小常量缓冲，down/up 两个着色器都读它。
    cb_blur: Option<ID3D11Buffer>,
    sampler: Option<ID3D11SamplerState>,
    raster: Option<ID3D11RasterizerState>,
    blend_none: Option<ID3D11BlendState>,
    depth_off: Option<ID3D11DepthStencilState>,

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
    /// 桌面复制源的格式（L2）。`desktop` 按它建，变化时重建。
    desktop_fmt: DXGI_FORMAT,
    /// 连续"没有新画面"的拍数（L3）。用来把抓帧降频，见 `ipglass_render`。
    idle_ticks: u32,
    /// 输出旋转（L1）：`DXGI_OUTDUPL_DESC.Rotation` 的原始值（1..4）。
    rotation: u32,
    /// 分层窗口的 GDI 面（per-pixel alpha 的落地处，见 LayeredSurface）。
    layered: LayeredSurface,
    /// 合成着色器的时间轴（液态波动用）。真实流逝时间，避免"唤起时跳一下"。
    epoch: std::time::Instant,
    /// 画面需要重新合成：新帧、窗口移动、参数变化都要重合成一次。
    needs_compose: bool,
    /// 已经 set_visible(true) 但还没贴上第一帧：等 render 成功后再 ShowWindow。
    pending_show: bool,
    /// 回读用的紧凑缓冲（宽×高×4）：D3D 的 `RowPitch` 会按 256 字节对齐，
    /// 直接把它喂给 `StretchDIBits` 会让每一行错位（现场：面板里出现斜线接缝）。
    blit: Vec<u8>,
    /// 上一帧已经贴出去的内容。和 `blit` 一样长；用来做"画面没变就不碰
    /// UpdateLayeredWindow"的判断 —— ULW 每调一次都会让 DWM 重新合成那块区域，
    /// 鼠标正好压在上面时就能感觉到"光标慢半拍"（2026-12-02 现场）。
    last_blit: Vec<u8>,
    last_error: Mutex<String>,
    /// 给托管的诊断串（NUL 结尾，见 ipglass_last_error）。
    last_error_c: Mutex<std::ffi::CString>,
}

fn set_err(g: &Glass, msg: &str) {
    if let Ok(mut e) = g.last_error.lock() {
        *e = msg.to_string();
    }
}

impl Glass {
    fn note(&self, msg: &str) {
        if let Ok(mut e) = self.last_error.lock() {
            *e = msg.to_string();
        }
        if let Ok(mut c) = self.last_error_c.lock() {
            if let Ok(s) = std::ffi::CString::new(msg.replace('\0', " ")) {
                *c = s;
            }
        }
    }

    // ---------- 资源 ----------

    fn make_target(&self, w: u32, h: u32, want_rtv: bool, want_srv: bool) -> Target {
        self.make_target_fmt(w, h, want_rtv, want_srv, DXGI_FORMAT_B8G8R8A8_UNORM)
    }

    /// 同 `make_target`，但可以指定格式。
    ///
    /// L2（2026-12-03）需要它：桌面复制给过来的源格式不一定是 B8G8R8A8 ——
    /// 开了 HDR 的机器上是 `R16G16B16A16_FLOAT`。`CopyResource` 要求两边格式
    /// **完全一致**，不一致就静默失败（返回 void），我们以前只记一条 note
    /// 然后继续用一张未初始化的纹理 → 面板变成一块灰板，用户以为坏了。
    /// 现在按源格式建 `desktop`，模糊链的第一次采样会把 R16F 自动转成 UNORM
    /// 写进 B8G8R8A8 的 down[0]（D3D 在 RT 写入时做格式转换），HDR 只是被 clamp，
    /// 但画面是对的 —— 与参考实现 `CreateRT(desktop_, w, h, fd.Format, …)` 同构。
    fn make_target_fmt(
        &self,
        w: u32,
        h: u32,
        want_rtv: bool,
        want_srv: bool,
        format: DXGI_FORMAT,
    ) -> Target {
        let mut t = Target::empty();
        if w == 0 || h == 0 {
            return t;
        }
        let desc = D3D11_TEXTURE2D_DESC {
            Width: w,
            Height: h,
            MipLevels: 1,
            ArraySize: 1,
            Format: format,
            SampleDesc: DXGI_SAMPLE_DESC { Count: 1, Quality: 0 },
            Usage: D3D11_USAGE_DEFAULT,
            BindFlags: {
                let mut f = 0u32;
                if want_rtv {
                    f |= D3D11_BIND_RENDER_TARGET.0 as u32;
                }
                if want_srv {
                    f |= D3D11_BIND_SHADER_RESOURCE.0 as u32;
                }
                f
            },
            CPUAccessFlags: 0,
            MiscFlags: 0,
        };
        let mut tex: Option<ID3D11Texture2D> = None;
        unsafe {
            if self.dev.CreateTexture2D(&desc, None, Some(&mut tex)).is_err() {
                return t;
            }
        }
        let tex = match tex {
            Some(t) => t,
            None => return t,
        };
        if want_rtv {
            let mut rtv: Option<ID3D11RenderTargetView> = None;
            unsafe {
                let _ = self.dev.CreateRenderTargetView(&tex, None, Some(&mut rtv));
            }
            t.rtv = rtv;
        }
        if want_srv {
            let mut srv: Option<ID3D11ShaderResourceView> = None;
            unsafe {
                let _ = self.dev.CreateShaderResourceView(&tex, None, Some(&mut srv));
            }
            t.srv = srv;
        }
        t.tex = Some(tex);
        t.w = w;
        t.h = h;
        t
    }

    fn ensure_chain(&mut self) {
        // 降采样链：每次减半，最短边不小于 8；升采样链回到 desktop 尺寸
        let (dw, dh) = (self.desktop.w, self.desktop.h);
        if dw == 0 || dh == 0 {
            return;
        }
        self.down.clear();
        let mut w = dw;
        let mut h = dh;
        for _ in 0..DOWN_LEVELS {
            w = (w / 2).max(8);
            h = (h / 2).max(8);
            self.down.push(self.make_target(w, h, true, true));
        }
        self.up.clear();
        for i in (0..UP_LEVELS).rev() {
            let (uw, uh) = (self.down[i].w, self.down[i].h);
            self.up.push(self.make_target(uw, uh, true, true));
        }
        self.blurred = self.make_target(dw, dh, true, true);
        self.soft = self.make_target(dw, dh, true, true);

        /* ★ 建完立刻清成中性灰（0.5）。
         *
         * 为什么必须清：D3D11 的纹理**初始内容未定义**。以前"抓到帧就模糊、没抓到也照样合成"
         * 的时候，只要 Desktop Duplication 拿不到帧（另一个进程正占着这个输出、
         * 锁屏刚恢复、驱动重置），全屏合成读的就是这块未初始化的显存 ——
         * 实测会整片糊成品红（#FF00FF），因为采样到了随机位模式。
         * 参考实现也是这么干的（backdrop.cpp 的 CreateChain 里 ClearRenderTargetView 成灰）。
         * 灰底至少是"一块没内容的玻璃"，不会让人以为程序坏了。 */
        self.clear_targets_grey();
    }

    /// 把整条模糊链 + 结果图清成 0.5 灰（见 ensure_chain 的注释）。
    fn clear_targets_grey(&self) {
        let grey = [0.5f32, 0.5, 0.5, 1.0];
        unsafe {
            for t in self.down.iter().chain(self.up.iter())
                .chain(std::iter::once(&self.blurred))
                .chain(std::iter::once(&self.soft)) {
                if let Some(rtv) = t.rtv.as_ref() {
                    self.ctx.ClearRenderTargetView(rtv, &grey);
                }
            }
        }
    }

    fn ensure_final(&mut self) {
        if self.final_tex.w == self.w && self.final_tex.h == self.h && self.final_tex.tex.is_some() {
            return;
        }
        self.final_tex = self.make_target(self.w.max(1), self.h.max(1), true, false);
        // staging：CPU 可读，用于回读到 GDI
        let desc = D3D11_TEXTURE2D_DESC {
            Width: self.w.max(1),
            Height: self.h.max(1),
            MipLevels: 1,
            ArraySize: 1,
            Format: DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleDesc: DXGI_SAMPLE_DESC { Count: 1, Quality: 0 },
            Usage: D3D11_USAGE_STAGING,
            BindFlags: 0,
            CPUAccessFlags: D3D11_CPU_ACCESS_READ.0 as u32,
            MiscFlags: 0,
        };
        let mut st: Option<ID3D11Texture2D> = None;
        unsafe {
            let _ = self.dev.CreateTexture2D(&desc, None, Some(&mut st));
        }
        self.staging = st;
    }

    fn compile_shaders(&mut self) -> bool {
        unsafe {
            let (mut vs, mut psd, mut psu, mut psc) = (None, None, None, None);
            if !shaders::compile(self, &mut vs, &mut psd, &mut psu, &mut psc) {
                return false;
            }
            self.vs_full = vs;
            self.ps_down = psd;
            self.ps_up = psu;
            self.ps_compose = psc;

            // 常量缓冲
            let cb_desc = D3D11_BUFFER_DESC {
                ByteWidth: std::mem::size_of::<ComposeParams>() as u32,
                Usage: D3D11_USAGE_DYNAMIC,
                BindFlags: D3D11_BIND_CONSTANT_BUFFER.0 as u32,
                CPUAccessFlags: D3D11_CPU_ACCESS_WRITE.0 as u32,
                MiscFlags: 0,
                StructureByteStride: 0,
            };
            let mut cb: Option<ID3D11Buffer> = None;
            if self.dev.CreateBuffer(&cb_desc, None, Some(&mut cb)).is_err() {
                self.note("CreateBuffer(constant) failed");
                return false;
            }
            self.cb = cb;

            /* 模糊强度用一条独立的小常量缓冲：down/up 两个着色器各读一个 spread，
             * 乘在半个纹素的偏移上 —— 3.0 就是"糊得更开"，0.5 就是"轻薄"。 */
            let cb2_desc = D3D11_BUFFER_DESC {
                ByteWidth: 16,
                Usage: D3D11_USAGE_DYNAMIC,
                BindFlags: D3D11_BIND_CONSTANT_BUFFER.0 as u32,
                CPUAccessFlags: D3D11_CPU_ACCESS_WRITE.0 as u32,
                MiscFlags: 0,
                StructureByteStride: 0,
            };
            let mut cb2: Option<ID3D11Buffer> = None;
            let _ = self.dev.CreateBuffer(&cb2_desc, None, Some(&mut cb2));
            self.cb_blur = cb2;

            let samp_desc = D3D11_SAMPLER_DESC {
                Filter: D3D11_FILTER_MIN_MAG_MIP_LINEAR,
                AddressU: D3D11_TEXTURE_ADDRESS_CLAMP,
                AddressV: D3D11_TEXTURE_ADDRESS_CLAMP,
                AddressW: D3D11_TEXTURE_ADDRESS_CLAMP,
                MipLODBias: 0.0,
                MaxAnisotropy: 1,
                ComparisonFunc: D3D11_COMPARISON_ALWAYS,
                BorderColor: [0.0; 4],
                MinLOD: 0.0,
                MaxLOD: 0.0,
            };
            let mut samp: Option<ID3D11SamplerState> = None;
            let _ = self.dev.CreateSamplerState(&samp_desc, Some(&mut samp));
            self.sampler = samp;

            let rs = D3D11_RASTERIZER_DESC {
                FillMode: D3D11_FILL_SOLID,
                CullMode: D3D11_CULL_NONE,
                FrontCounterClockwise: false.into(),
                DepthBias: 0,
                DepthBiasClamp: 0.0,
                SlopeScaledDepthBias: 0.0,
                DepthClipEnable: true.into(),
                ScissorEnable: false.into(),
                MultisampleEnable: false.into(),
                AntialiasedLineEnable: false.into(),
            };
            let mut rast: Option<ID3D11RasterizerState> = None;
            let _ = self.dev.CreateRasterizerState(&rs, Some(&mut rast));
            self.raster = rast;

            let mut blend: Option<ID3D11BlendState> = None;
            let _ = self.dev.CreateBlendState(&D3D11_BLEND_DESC::default(), Some(&mut blend));
            self.blend_none = blend;

            let ds = D3D11_DEPTH_STENCIL_DESC {
                DepthEnable: false.into(),
                DepthWriteMask: D3D11_DEPTH_WRITE_MASK_ZERO,
                DepthFunc: D3D11_COMPARISON_ALWAYS,
                StencilEnable: false.into(),
                ..Default::default()
            };
            let mut dss: Option<ID3D11DepthStencilState> = None;
            let _ = self.dev.CreateDepthStencilState(&ds, Some(&mut dss));
            self.depth_off = dss;
        }
        true
    }

    // ---------- 捕获 ----------

    fn ensure_duplication(&mut self) -> bool {
        if self.dupl.is_some() {
            return true;
        }
        unsafe {
            let dxgi_dev: IDXGIDevice = match self.dev.cast() {
                Ok(d) => d,
                Err(_) => {
                    self.note("device.cast<IDXGIDevice> failed");
                    return false;
                }
            };
            let adapter = match dxgi_dev.GetAdapter() {
                Ok(a) => a,
                Err(_) => {
                    self.note("GetAdapter failed");
                    return false;
                }
            };
            /* L4（2026-12-03）：先把候选 output 全收齐，再按"是否包含窗口"排序逐个试。
             *
             * 以前是"边枚举边试、第一个失败就 return false" ——
             * 混合显卡笔记本上经常第一个 output 是独显直连的那块、`DuplicateOutput`
             * 直接 ACCESS_LOST，于是整个玻璃层永远黑着，而后面那块屏其实是好的。
             * 现在失败只记一条、继续试下一个；一个都不包含窗口时退回**第一个 output**
             * （窗口刚好跨屏、或者坐标一时不对，也比"什么都不做"好）。 */
            let cx = self.x + (self.w as i32) / 2;
            let cy = self.y + (self.h as i32) / 2;
            let mut primary: Option<(IDXGIOutput1, RECT)> = None;
            let mut hits: Vec<(IDXGIOutput1, RECT)> = Vec::new();
            let mut idx = 0u32;
            loop {
                let out = match adapter.EnumOutputs(idx) {
                    Ok(o) => o,
                    Err(_) => break,
                };
                idx += 1;
                let desc = match out.GetDesc() {
                    Ok(d) => d,
                    Err(_) => continue,
                };
                let r = desc.DesktopCoordinates;
                let out1: IDXGIOutput1 = match out.cast() {
                    Ok(o) => o,
                    Err(_) => continue,
                };
                let inside = cx >= r.left && cx < r.right && cy >= r.top && cy < r.bottom;
                if primary.is_none() {
                    primary = Some((out1.clone(), r));
                }
                if inside {
                    hits.push((out1, r));
                }
            }
            if let Some(p) = primary {
                /* 兜底：都不包含窗口时也试一次第一个 output。
                 * 已经被 hits 收进去的就不再重复试（同一个 output 只允许一个 duplication，
                 * 第二次必定失败，白白多一次内核调用）。 */
                let dup = hits.iter().any(|(_, r)| {
                    r.left == p.1.left && r.top == p.1.top && r.right == p.1.right && r.bottom == p.1.bottom
                });
                if !dup {
                    hits.push(p);
                }
            }

            let mut last_err: u32 = 0;
            for (out1, r) in hits {
                match out1.DuplicateOutput(&self.dev) {
                    Ok(d) => {
                        /* L1：记下输出旋转。1 = 恒等，2/3/4 = 90/180/270。
                         * 旋转屏上复制回来的帧是**未旋转**的，合成时要自己转回来
                         * （见 shaders.rs 的 rotUv）。拿不到 desc 就按恒等处理。 */
                        let dd = d.GetDesc();
                        self.rotation = dd.Rotation.0 as u32;
                        if self.rotation != 1 {
                            self.note(&format!("output rotation = {}", self.rotation));
                        }
                        self.dupl = Some(d);
                        self.output_rect = r;
                        return true;
                    }
                    Err(e) => {
                        last_err = e.code().0 as u32;
                    }
                }
            }
            if last_err != 0 {
                self.note(&format!("DuplicateOutput failed on all outputs: 0x{last_err:08X}"));
            } else {
                self.note("no DXGI output contains the glass rect");
            }
        }
        false
    }

    fn capture(&mut self) -> bool {
        if !self.ensure_duplication() {
            return false;
        }
        unsafe {
            let dupl = self.dupl.clone().unwrap();
            let mut info = DXGI_OUTDUPL_FRAME_INFO::default();
            let mut res: Option<IDXGIResource> = None;
            let first = !self.have_frame;
            let timeout = if self.have_frame { 0 } else { 250 };
            let hr = dupl.AcquireNextFrame(timeout, &mut info, &mut res);
            if hr.is_err() {
                let code = hr.err().unwrap().code().0 as u32;
                // WAIT_TIMEOUT(0x887A0027) = 这一拍没有新帧；ACCESS_LOST = 需要重建
                if code == 0x887A0027 {
                    return false; // 这一拍没有新帧
                }
                self.dupl = None;
                self.note(&format!("AcquireNextFrame failed: 0x{:08X}", code));
                return false;
            }
            /* ★ 只跟着鼠标动的那一帧**没有新画面**（2026-12-03）。
             *
             * Desktop Duplication 的语义：`AcquireNextFrame(0)` 只要"有东西变了"就返回成功，
             * 而**指针位置变化也算变了** —— 此时 `LastPresentTime == 0`，桌面图像原样未更新。
             * 参考实现正是靠这一个字段判断的（liquidDX11 的 backdrop.cpp:274
             * `new_image = (info.LastPresentTime.QuadPart != 0) || !have_first_`）。
             *
             * 我们以前不看它：光标扫过 Qbar 面板时，每一拍都成功返回 → 每拍
             * CopyResource 一整屏 + 重跑 6 级 down / 5 级 up 的 Kawase 链
             * （1080p 约 550 万像素写入、4000 万次采样）。面板开着、鼠标在动的时候
             * 就等于把一条本来只在"真有动画"时才跑的 GPU 链跑成了常驻。
             *
             * 现在：没有新画面就只 ReleaseFrame 走人，模糊图原样留着 ——
             * 布局（needs_compose）没变，画面本来就是对的。 */
            if !first && info.LastPresentTime == 0 {
                let _ = dupl.ReleaseFrame();
                return false;
            }
            let res = match res {
                Some(r) => r,
                None => {
                    let _ = dupl.ReleaseFrame();
                    return false;
                }
            };
            let tex: ID3D11Texture2D = match res.cast() {
                Ok(t) => t,
                Err(_) => {
                    let _ = dupl.ReleaseFrame();
                    return false;
                }
            };
            let mut desc = D3D11_TEXTURE2D_DESC::default();
            tex.GetDesc(&mut desc);
            /* 桌面复制的源格式不一定是 B8G8R8A8（HDR 是 R16G16B16A16_FLOAT）。
             * 只在不常见时记一条 —— 现在目标按源格式建，不会再静默失败。 */
            if desc.Format != DXGI_FORMAT_B8G8R8A8_UNORM && self.desktop_fmt != desc.Format {
                self.note(&format!(
                    "desktop dup format {} != B8G8R8A8 ({}x{})",
                    desc.Format.0, desc.Width, desc.Height));
            }
            /* L2（2026-12-03）：格式不一致不再只是"记一条 note 然后继续用坏纹理"。
             *
             * 以前目标固定 B8G8R8A8，源是 R16G16B16A16_FLOAT（HDR 打开）时
             * `CopyResource` **静默失败**，desktop 里是未初始化显存 ——
             * 合成出来整片品红/灰板。现在按**源格式**建 desktop，
             * 由模糊链第一次采样时做格式转换（见 make_target_fmt 的注释）。
             * 只在格式真的变化时才重建。 */
            let need_rebuild = self.desktop.w != desc.Width
                || self.desktop.h != desc.Height
                || self.desktop.tex.is_none()
                || self.desktop_fmt != desc.Format;
            if need_rebuild {
                self.desktop_fmt = desc.Format;
                self.desktop = self.make_target_fmt(desc.Width, desc.Height, true, true, desc.Format);
                if let Some(rtv) = self.desktop.rtv.as_ref() {
                    self.ctx.ClearRenderTargetView(rtv, &[0.5f32, 0.5, 0.5, 1.0]);
                }
                self.ensure_chain();
            }
            if let Some(dst) = &self.desktop.tex {
                self.ctx.CopyResource(dst, &tex);
                self.have_frame = true;
            }
            let _ = dupl.ReleaseFrame();
        }
        true
    }

    // ---------- 渲染 ----------

    fn draw_fullscreen(&self, src: &Option<ID3D11ShaderResourceView>, dst: &Target, ps: Option<&ID3D11PixelShader>, params: Option<&ComposeParams>) {
        let (rtv, ps, w, h) = match (dst.rtv.as_ref(), ps, dst.w, dst.h) {
            (Some(r), Some(p), w, h) => (r, p, w, h),
            _ => return,
        };
        unsafe {
            if let Some(p) = params {
                if let Some(cb) = &self.cb {
                    let mut mapped = D3D11_MAPPED_SUBRESOURCE::default();
                    if self.ctx.Map(cb, 0, D3D11_MAP_WRITE_DISCARD, 0, Some(&mut mapped)).is_ok() {
                        std::ptr::copy_nonoverlapping(p as *const ComposeParams as *const u8, mapped.pData as *mut u8, std::mem::size_of::<ComposeParams>());
                        self.ctx.Unmap(cb, 0);
                    }
                }
            }
            self.ctx.OMSetRenderTargets(Some(&[Some(rtv.clone())]), None);
            let vp = D3D11_VIEWPORT { TopLeftX: 0.0, TopLeftY: 0.0, Width: w as f32, Height: h as f32, MinDepth: 0.0, MaxDepth: 1.0 };
            self.ctx.RSSetViewports(Some(&[vp]));
            self.ctx.IASetPrimitiveTopology(windows::Win32::Graphics::Direct3D::D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            self.ctx.VSSetShader(self.vs_full.as_ref(), None);
            self.ctx.PSSetShader(Some(ps), None);
            self.ctx.PSSetSamplers(0, Some(&[self.sampler.clone()]));
            if let Some(cb) = &self.cb {
                self.ctx.PSSetConstantBuffers(0, Some(&[Some(cb.clone())]));
                if let Some(cb2) = &self.cb_blur {
                    self.ctx.PSSetConstantBuffers(1, Some(&[Some(cb2.clone())]));
                }
            }
            self.ctx.PSSetShaderResources(0, Some(&[src.clone()]));
            self.ctx.Draw(6, 0);
            self.ctx.PSSetShaderResources(0, Some(&[None]));
        }
    }

    /// 把模糊 spread 写进 b1（down/up 两个着色器都读它）。
    ///
    /// 抽成方法是因为一条 blur() 里要写两次：主链用用户调的强度，
    /// 而 soft 那一张固定用 1.0（对齐参考实现的 `RunBlur`：`blur_spread_ = 1.0f`）。
    fn write_blur_spread(&self, spread: f32) {
        unsafe {
            if let Some(cb2) = &self.cb_blur {
                let mut mapped = D3D11_MAPPED_SUBRESOURCE::default();
                if self.ctx.Map(cb2, 0, D3D11_MAP_WRITE_DISCARD, 0, Some(&mut mapped)).is_ok() {
                    let data: [f32; 4] = [spread, 0.0, 0.0, 0.0];
                    std::ptr::copy_nonoverlapping(data.as_ptr() as *const u8, mapped.pData as *mut u8, 16);
                    self.ctx.Unmap(cb2, 0);
                }
            }
        }
    }

    fn blur(&self) {
        if self.desktop.srv.is_none() || self.down.is_empty() {
            return;
        }
        self.write_blur_spread(self.blur_strength);
        /* 模糊半径由**金字塔层数**决定：每多一级，半径翻倍。
         *
         * 以前固定跑满 6 级、只让 spread 在半纹素~两纹素之间挪，结果是
         * "模糊强度"滑杆拖到底和拖到顶几乎同一个画面（探针：1.38/255）。
         * 现在 0.3 → 2 级、1.0 → 4 级、3.0 → 6 级，半径整整 16 倍差。 */
        let levels = self.blur_levels();
        let mut src = self.desktop.srv.clone();
        for i in 0..levels {
            self.draw_fullscreen(&src, &self.down[i], self.ps_down.as_ref(), None);
            src = self.down[i].srv.clone();
        }
        // 升采样：从用到的最粗一级往上，叠加上一级的 down
        let mut prev = self.down[levels - 1].srv.clone();
        for j in (0..levels - 1).rev() {
            // up[idx] 的尺寸正好等于 down[j]（见 ensure_chain 的构建顺序）
            let idx = UP_LEVELS - 1 - j;
            self.draw_fullscreen(&prev, &self.up[idx], self.ps_up.as_ref(), None);
            prev = self.up[idx].srv.clone();
        }
        self.draw_fullscreen(&prev, &self.blurred, self.ps_up.as_ref(), None);

        /* soft：对**原图**做一次 8 邻域采样（半个纹素偏移），几乎是"没糊、只柔化了一点点"。
         *
         * 参考实现的"两级模糊"其实就是这个 —— 不是两条 Kawase 链，而是
         * "完整链"（heavy）和"一次采样"（soft）两张全屏图，合成时按 blur_mix 插值。
         * 以前我们只有 heavy，blur_mix 只能靠抖动采样假装"粗磨砂"，
         * 观感是"一张糊图加了噪点"；现在两档之间是真插值。 */
        self.write_blur_spread(1.0);
        self.draw_fullscreen(&self.desktop.srv, &self.soft, self.ps_up.as_ref(), None);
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
        let pad = SHADOW_PAD as f32;
        let win_w = self.w.max(1) as f32;
        let win_h = self.h.max(1) as f32;
        /* L1（2026-12-03）：uv 一律在**输出矩形**的归一化坐标里算，再交给着色器旋转。
         * 以前除的是 desktop.w/h —— 不旋转时两者相等（结果逐位不变），
         * 但旋转屏上 desktop 的宽高是"未旋转"的那一对（90° 时正好互换），
         * 除下去整块内容就错位了。 */
        let out_w = (self.output_rect.right - self.output_rect.left).max(1) as f32;
        let out_h = (self.output_rect.bottom - self.output_rect.top).max(1) as f32;
        p.uv_origin = [
            (self.x - SHADOW_PAD - self.output_rect.left).max(0) as f32 / out_w,
            (self.y - SHADOW_PAD - self.output_rect.top).max(0) as f32 / out_h,
        ];
        p.uv_scale = [win_w / out_w, win_h / out_h];
        /* 旋转代码：1 = 恒等（DXGI_MODE_ROTATION_IDENTITY），2..4 → 0..3。 */
        p.mat15[0] = self.rotation.saturating_sub(1).min(3) as f32;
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
                p.cursor[0] = (pt.x - (self.x - SHADOW_PAD)) as f32;
                p.cursor[1] = (pt.y - (self.y - SHADOW_PAD)) as f32;
            }
        }
        self.draw_compose(&p);
    }

    /// 合成这一趟要同时绑两张图：t0 = 模糊、t1 = 原图（圆角外露原图）。
    fn draw_compose(&self, p: &ComposeParams) {
        let (rtv, ps, w, h) = match (self.final_tex.rtv.as_ref(), self.ps_compose.as_ref(), self.final_tex.w, self.final_tex.h) {
            (Some(r), Some(p), w, h) => (r, p, w, h),
            _ => return,
        };
        unsafe {
            if let Some(cb) = &self.cb {
                let mut mapped = D3D11_MAPPED_SUBRESOURCE::default();
                if self.ctx.Map(cb, 0, D3D11_MAP_WRITE_DISCARD, 0, Some(&mut mapped)).is_ok() {
                    std::ptr::copy_nonoverlapping(
                        p as *const ComposeParams as *const u8,
                        mapped.pData as *mut u8,
                        std::mem::size_of::<ComposeParams>(),
                    );
                    self.ctx.Unmap(cb, 0);
                }
            }
            self.ctx.OMSetRenderTargets(Some(&[Some(rtv.clone())]), None);
            let vp = D3D11_VIEWPORT { TopLeftX: 0.0, TopLeftY: 0.0, Width: w as f32, Height: h as f32, MinDepth: 0.0, MaxDepth: 1.0 };
            self.ctx.RSSetViewports(Some(&[vp]));
            self.ctx.IASetPrimitiveTopology(windows::Win32::Graphics::Direct3D::D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            self.ctx.VSSetShader(self.vs_full.as_ref(), None);
            self.ctx.PSSetShader(Some(ps), None);
            self.ctx.PSSetSamplers(0, Some(&[self.sampler.clone()]));
            if let Some(cb) = &self.cb {
                self.ctx.PSSetConstantBuffers(0, Some(&[Some(cb.clone())]));
                if let Some(cb2) = &self.cb_blur {
                    self.ctx.PSSetConstantBuffers(1, Some(&[Some(cb2.clone())]));
                }
            }
            /* t0 = 重糊（heavy）、t1 = 轻糊（soft）、t2 = 原图（圆角外/兜底用）。
             * 合成时按 blur_mix 在 heavy 与 soft 之间插值 —— 这才是参考实现的磨砂观感。 */
            self.ctx.PSSetShaderResources(0, Some(&[
                self.blurred.srv.clone(),
                self.soft.srv.clone(),
                self.desktop.srv.clone(),
            ]));
            self.ctx.Draw(6, 0);
            self.ctx.PSSetShaderResources(0, Some(&[None, None, None]));
        }
    }

    fn present(&mut self) -> bool {
        let (final_tex, staging) = match (&self.final_tex.tex, &self.staging) {
            (Some(f), Some(s)) => (f.clone(), s.clone()),
            _ => return false,
        };
        let (w, h) = (self.w as usize, self.h as usize);
        let row_bytes = w * 4;
        if self.blit.len() != row_bytes * h {
            self.blit.resize(row_bytes * h, 0);
        }
        unsafe {
            self.ctx.CopyResource(&staging, &final_tex);
            let mut mapped = D3D11_MAPPED_SUBRESOURCE::default();
            if self.ctx.Map(&staging, 0, D3D11_MAP_READ, 0, Some(&mut mapped)).is_err() {
                return false;
            }
            /* 逐行拷到紧凑缓冲：mapped.RowPitch 通常按 256 字节对齐
             * （700×4=2800 → 2816），整块连续喂给 GDI 会逐行漂移，
             * 屏幕上就是一道斜线接缝。 */
            let src_base = mapped.pData as *const u8;
            let pitch = mapped.RowPitch as usize;
            for y in 0..h {
                let src = src_base.add(y * pitch);
                let dst = self.blit.as_mut_ptr().add(y * row_bytes);
                std::ptr::copy_nonoverlapping(src, dst, row_bytes);
            }
            self.ctx.Unmap(&staging, 0);

            /* ★ 画面和上一帧一模一样时**不要**再调 UpdateLayeredWindow。
             *
             * ULW 每调一次，DWM 就要把这块区域重新合成一遍；Qbar 又是分层窗口、
             * 玻璃还是置顶的，鼠标正好压在这块上时，用户看到的就是"光标慢半拍、
             * 不跟手"（2026-12-02 现场：Qbar 开着时鼠标明显发飘）。
             * 背景静止时 blob 完全相同，这次比较能省掉绝大部分 ULW。
             * 1.5 MB 的 memcmp 比一次合成便宜两个数量级。 */
            if self.last_blit.len() == self.blit.len() && self.last_blit == self.blit {
                return true;
            }
            /* G3（2026-12-10）：比较在这里，"记住已贴"必须等到呈现成功之后。
             *
             * 以前这一句就是 `last_blit = blit`，而 `ensure_layered` /
             * `UpdateLayeredWindow` 都排在它后面。只要 ULW 失败一次（驱动重置、
             * 锁屏后 DWM 拒绝、显存不足），`present` 返回 false，但 `last_blit`
             * 已经被写成"这一帧贴过了"；下一拍合成结果逐字节相同 → 上面那句
             * 直接 `return true`，宿主据此把 `_glassFailures` 清零
             * （`QbarWindow.xaml.cs:2363-2365`），而窗口实际是
             * "有 `WS_EX_LAYERED` 但没有有效表面"（DWM 会画成品红/空），
             * 要等画面内容真的变化才可能自愈。
             * 现在改成：失败分支一律 `last_blit.clear()`，只有 ULW 返回成功
             * 之后才把本帧记成"已贴"。（代价最多是多调一次 ULW。） */

            /* ★★ 这里是"透明度调不动"的根因所在，2026-11-30 修。
             *
             * 以前这一段是 `GetDC(hwnd)` + `StretchDIBits(..., SRCCOPY)`：
             * GDI 的位图拷贝**完全不看 alpha**，它把 BGRA 当 BGRX 直接覆盖像素。
             * 也就是说合成着色器辛苦算出来的 per-pixel alpha 在最后一步被整个丢掉，
             * 面板永远是实心的 —— 用户拖"染色浓度/整体透明度"只能看到一点点色偏，
             * 因为那点差异全来自"往模糊图上混多少颜色"，而不是真正的透明。
             *
             * 换成 `UpdateLayeredWindow(ULW_ALPHA)`：这是 Windows 上唯一认
             * per-pixel alpha 的呈现路径（要求窗口带 WS_EX_LAYERED、像素预乘）。
             * 圆角之外 alpha=0 → 桌面直接透出来，这才是"玻璃"。 */
            if !self.ensure_layered() {
                self.last_blit.clear();
                return false;
            }
            /* DIB 是 **bottom-up**（biHeight 为正），所以这里要逐行倒着写。
             *
             * 为什么不用 top-down（负 biHeight）：`UpdateLayeredWindow` 在部分
             * Windows 版本 / 驱动组合下对 top-down DIB 的处理是错的 ——
             * 实测 DIB 里明明是浅灰蓝（回读中心像素 0xFFC4C6CE），屏幕上却是一整片
             * 品红 #FF00FF（DWM 表示"这个表面没有有效内容"的经典颜色）。
             * bottom-up 是 MSDN 示例的写法，踩坑少。 */
            let dst = self.layered.bits as *mut u8;
            if dst.is_null() {
                self.note("分层缓冲为空");
                self.last_blit.clear();
                return false;
            }
            for y in 0..h {
                std::ptr::copy_nonoverlapping(
                    self.blit.as_ptr().add(y * row_bytes),
                    dst.add((h - 1 - y) * row_bytes),
                    row_bytes,
                );
            }
            /* 把 GDI 的批处理刷出去再交给 UpdateLayeredWindow：
             * 这一步在部分驱动上是必需的（否则 ULW 读到的还是上一批的旧表面）。 */
            let _ = GdiFlush();
            let src_dc = match self.layered.dc {
                Some(d) => d,
                None => {
                    self.last_blit.clear();
                    return false;
                }
            };
            let pt_dst = POINT { x: self.x - SHADOW_PAD, y: self.y - SHADOW_PAD };
            let size = SIZE { cx: self.w as i32, cy: self.h as i32 };
            let pt_src = POINT { x: 0, y: 0 };
            let blend = BLENDFUNCTION {
                BlendOp: 0,          // AC_SRC_OVER
                BlendFlags: 0,
                SourceConstantAlpha: 255,
                AlphaFormat: 1,      // AC_SRC_ALPHA：源像素已预乘
            };
            let screen = GetDC(None);
            if screen.is_invalid() {
                self.note("GetDC(screen) 失败");
                self.last_blit.clear();
                return false;
            }
            let lay = UpdateLayeredWindow(
                self.hwnd,
                Some(screen),
                Some(&pt_dst),
                Some(&size),
                Some(src_dc),
                Some(&pt_src),
                COLORREF(0),
                Some(&blend),
                ULW_ALPHA,
            );
            let _ = ReleaseDC(None, screen);
            if let Err(e) = lay {
                /* 把错误码留下来：ULW 失败时窗口是"有 WS_EX_LAYERED 但没有有效表面"，
                 * DWM 会把它显示成一片品红 —— 极易被误判成"着色器算错了"。 */
                self.note(&format!("UpdateLayeredWindow failed: 0x{:08X}", e.code().0 as u32));
                self.last_blit.clear();
                return false;
            }
            /* G3：到这里才承认"这一帧贴出去了"。放在 ULW 成功之后，
             * 上一拍的失败就不会被当成"已贴"而让下一拍直接 return true。 */
            self.last_blit.clear();
            self.last_blit.extend_from_slice(&self.blit);
        }
        true
    }

    /// 保证分层窗口的 GDI 面尺寸正确（尺寸变了才重建）。
    ///
    /// DIB 用 **bottom-up**（`biHeight` 取正，见下面 `CreateDIBSection` 处），
    /// 所以 `present` 往里写像素时要**逐行倒着写**（最后一行写进第 0 行）。
    /// 为什么不用 top-down（负 `biHeight`，"D3D 回读什么行序就写什么行序"看着更省事）：
    /// `UpdateLayeredWindow` 在部分 Windows 版本 / 驱动组合下对 top-down DIB 的处理是错的；
    /// 实测 DIB 里明明是浅灰蓝，屏幕上却是一整片品红（DWM 表示"没有有效表面"的经典颜色）。
    /// bottom-up 才是 MSDN 示例的写法，踩坑少。**改这段前先读 `present` 里的那段实测记录。**
    fn ensure_layered(&mut self) -> bool {
        if self.layered.dc.is_some() && self.layered.w == self.w && self.layered.h == self.h {
            return true;
        }
        unsafe {
            /* 释放顺序：先把原对象选回去，再删位图，最后删 DC。 */
            if let Some(old) = self.layered.old.take() {
                if let Some(dc) = self.layered.dc {
                    let _ = SelectObject(dc, old);
                }
            }
            if let Some(bmp) = self.layered.bitmap.take() {
                let _ = DeleteObject(bmp.into());
            }
            if let Some(dc) = self.layered.dc.take() {
                let _ = DeleteDC(dc);
            }
            self.layered.bits = std::ptr::null_mut();

            let dc = CreateCompatibleDC(None);
            if dc.is_invalid() {
                self.note("CreateCompatibleDC 失败");
                return false;
            }
            let bmi = BITMAPINFO {
                bmiHeader: BITMAPINFOHEADER {
                    biSize: std::mem::size_of::<BITMAPINFOHEADER>() as u32,
                    biWidth: self.w as i32,
                    biHeight: self.h as i32, // bottom-up（见 present 里的说明）
                    biPlanes: 1,
                    biBitCount: 32,
                    biCompression: BI_RGB.0,
                    ..Default::default()
                },
                ..Default::default()
            };
            let mut bits: *mut core::ffi::c_void = std::ptr::null_mut();
            let bmp = match CreateDIBSection(Some(dc), &bmi, DIB_RGB_COLORS, &mut bits, Some(HANDLE::default()), 0) {
                Ok(b) => b,
                Err(_) => {
                    let _ = DeleteDC(dc);
                    self.note("CreateDIBSection 失败");
                    return false;
                }
            };
            let old = SelectObject(dc, bmp.into());
            self.layered = LayeredSurface {
                dc: Some(dc),
                bitmap: Some(bmp),
                old: Some(old),
                bits,
                w: self.w,
                h: self.h,
            };
            true
        }
    }
}

// ---------- C ABI ----------

// ★ 架构 2.4（2026-12-04）：FFI panic 守卫。
//
// 为什么需要：Rust 1.81 起 `extern "C"` 函数里的 panic 默认就是 abort（"panic in a
// function that cannot unwind"），再加上 `Cargo.toml` 以前写的 `panic = "abort"`，
// 12 个导出里**任何一处** panic 都会把整个 WPF 进程带走 —— 用户的输入法跟着一起没。
// 现有 5 处 `unwrap()`（:908 / :915 / :1434 / :1435 / :1469）目前都有前置守卫，
// 所以这是**风险而非已发缺陷**；但"守卫以后不会被改坏"没有任何机制保证。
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

/// `-4` = "这次调用内部 panic 了"。与既有错误码不冲突：
/// `-1` 句柄为空 / `-2` 还没等到第一帧 / `-3` present 失败。
pub const IPGLASS_ERR_PANIC: i32 = -4;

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

        // D3D11 设备
        let mut dev: Option<ID3D11Device> = None;
        let mut ctx: Option<ID3D11DeviceContext> = None;
        let mut fl = D3D_FEATURE_LEVEL_11_0;
        let hr = D3D11CreateDevice(
            None,
            D3D_DRIVER_TYPE_HARDWARE,
            HMODULE::default(),
            D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            Some(&[D3D_FEATURE_LEVEL_11_0]),
            D3D11_SDK_VERSION,
            Some(&mut dev),
            Some(&mut fl),
            Some(&mut ctx),
        );
        if hr.is_err() || dev.is_none() || ctx.is_none() {
            eprintln!("[ipglass] D3D11CreateDevice failed: {:?}", hr);
            let _ = DestroyWindow(hwnd);
            return std::ptr::null_mut();
        }

        let mut g = Box::new(Glass {
            hwnd,
            qbar: HWND::default(),
            visible: false,
            x: 0,
            y: 0,
            w: 100,
            h: 100,
            panel_w: 100,
            panel_h: 100,
            dev: dev.unwrap(),
            ctx: ctx.unwrap(),
            dupl: None,
            output_rect: RECT::default(),
            desktop: Target::empty(),
            down: Vec::new(),
            up: Vec::new(),
            blurred: Target::empty(),
            soft: Target::empty(),
            final_tex: Target::empty(),
            staging: None,
            vs_full: None,
            ps_down: None,
            ps_up: None,
            ps_compose: None,
            cb: None,
            cb_blur: None,
            sampler: None,
            raster: None,
            blend_none: None,
            depth_off: None,
            mat: ComposeParams::default(),
            blur_strength: 1.0,
            blur_amt: 1.0,
            have_frame: false,
            desktop_fmt: DXGI_FORMAT_UNKNOWN,
            idle_ticks: 0,
            rotation: 1,
            layered: LayeredSurface::empty(),
            epoch: std::time::Instant::now(),
            needs_compose: true,
            pending_show: false,
            blit: Vec::new(),
            last_blit: Vec::new(),
            last_error: Mutex::new(String::new()),
            last_error_c: Mutex::new(std::ffi::CString::new("").unwrap()),
        });
        if !g.compile_shaders() {
            eprintln!("[ipglass] shader compile failed: {}", g.last_error.lock().map(|s| s.clone()).unwrap_or_default());
            let _ = DestroyWindow(hwnd);
            return std::ptr::null_mut();
        }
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
        if gl.panel_w == pw && gl.panel_h == ph && gl.x == x && gl.y == y {
            return;
        }
        /* 只有**尺寸**变了才需要重建出图那一半（final_tex / staging / blit）。
         * 纯移动（拖 Qbar、贴边换位置）时尺寸没变，重建等于每帧丢一张 824×447 的
         * 纹理再分配一张 —— 拖动时白白抖内存，还让"上一帧"的比较永远失效。 */
        let size_changed = gl.panel_w != pw || gl.panel_h != ph;
        gl.panel_w = pw;
        gl.panel_h = ph;
        gl.x = x;                                   // 面板左上角（桌面坐标）
        gl.y = y;
        gl.w = pw + SHADOW_PAD as u32 * 2;          // 窗口 = 面板 + 两侧投影边距
        gl.h = ph + SHADOW_PAD as u32 * 2;
        place_glass_window(gl, SWP_NOACTIVATE);
        /* 尺寸变了才重建"出图那一半"：桌面复制的会话**必须留着** ——
         * Qbar 的高度会随搜索结果条数变化，每次重建 DuplicateOutput
         * 要几十毫秒，打字时会明显卡。 */
        if size_changed {
            gl.final_tex = Target::empty();
            gl.staging = None;
            gl.blit.clear();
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
                /* G2（2026-12-10）：必须复位静止计数器。
                 *
                 * 收起时上面清了 dupl/have_frame/last_blit，下一拍是完整的
                 * "抓帧 → 合成 → 贴图"；但如果 idle_ticks 停在 ≥8 的旧值，
                 * `probe = idle < 8 || idle % 8 == 0` 就会先空转最多 7 拍
                 * （30fps → 平均多等 116ms、最多 231ms）才发起第一次
                 * AcquireNextFrame。这段等待正好压进 `OnGlassFirstFrame` 的
                 * 60ms 阈值，于是 v1.7.97 修掉的"先透出空白底板、随后玻璃才盖上来"
                 * 会从另一条路径复现。 */
                gl.idle_ticks = 0;
            } else {
                gl.pending_show = false;
                /* 收起时把桌面复制会话**放掉**，别一直攥着。
                 *
                 * DXGI 的 DuplicateOutput 会话即使不取帧，也会让系统保持"有人在抓屏"
                 * 的状态；同进程里还有鼠标钩子，用户收起面板后鼠标照样发飘。
                 * 下次显示时 ensure_duplication 会重建（几十毫秒，面板本来就是渐入）。
                 * have_frame / last_blit 一起清掉：让下一次显示走完整的"抓帧 → 合成 →
                 * 贴图"，否则会拿上一轮的旧画面去比"有没有变化"。 */
                gl.dupl = None;
                gl.have_frame = false;
                gl.last_blit.clear();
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
    gl.blur_amt = d.blur;
    gl.blur_strength = spread_of(d.blur);
    d.apply_to(&mut gl.mat);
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
        None => return -1,
    };
    if !gl.visible {
        return 0;
    }
    gl.ensure_final();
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
    let idle = gl.idle_ticks;
    let probe = idle < 8 || idle % 8 == 0;
    if probe && gl.capture() {
        gl.blur();
        gl.needs_compose = true;
        gl.idle_ticks = 0;
    } else {
        if gl.idle_ticks < 1000 {
            gl.idle_ticks += 1;
        }
    }
    /* 液态波动是**时间函数**：背后不动也得重画，否则那个 sin/cos 永远不会重新求值
     * （`needs_compose` 只会被"新帧/参数变化/窗口移动"置位）。
     * 以前这一项是死的：打开"液态波动"看不出任何动静。 */
    if gl.mat.mat4[1] > 0.001 {
        gl.needs_compose = true;
    }
    /* 一帧桌面都没抓到过：**不要出图**。
     *
     * 以前这里会继续拿未初始化的纹理去合成，实测整片糊成品红（#FF00FF）——
     * 因为 D3D11 的纹理初始内容未定义，采样到的是随机位模式。
     * 现在模糊链虽然清成了灰，但"一块灰板盖住桌面"同样像坏了；
     * 返回 -2 让上层知道"还在等第一帧"，它只会记一次失败、下一拍再来。 */
    if !gl.have_frame {
        return -2;
    }
    if !gl.needs_compose {
        return 0;
    }
    gl.compose();
    if gl.present() {
        gl.needs_compose = false;
        if gl.pending_show {
            gl.pending_show = false;
            place_glass_window(gl, SWP_NOACTIVATE | SWP_SHOWWINDOW);
        }
        0
    } else {
        -3
    }
}

/// 把玻璃窗口摆到"面板矩形 + 四周一圈投影边距"的位置。
///
/// ★ 2026-12-03 修：**全文件只有这一处允许算窗口坐标**。
///
/// 以前 `set_rect` 和 `pending_show` 各写了一遍 SetWindowPos，而后者漏了
/// `- SHADOW_PAD` —— 首次显示时玻璃窗口比面板整整右下偏 64px（SHADOW_PAD=64）。
/// 更糟的是它不会被下一帧纠正：`set_rect` 在"宽高与坐标都没变"时提前返回，
/// 所以这个偏移会一直留着，直到窗口尺寸变化（打字、结果条数变了）才被顺手带回
/// 正确位置 —— 这正是用户报的"弹出来不完整/两个 Qbar 错位，一打字就正常"。
fn place_glass_window(gl: &Glass, flags: SET_WINDOW_POS_FLAGS) {
    let insert_after = if gl.qbar.is_invalid() { HWND::default() } else { gl.qbar };
    unsafe {
        let _ = SetWindowPos(
            gl.hwnd,
            Some(insert_after),
            gl.x - SHADOW_PAD,
            gl.y - SHADOW_PAD,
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
        if w > 0 && h > 0 && gl.blit.len() >= w * 4 * h {
            let idx = (h / 2) * w * 4 + (w / 2) * 4;
            return u32::from_le_bytes([gl.blit[idx], gl.blit[idx + 1], gl.blit[idx + 2], gl.blit[idx + 3]]);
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
    if gl.desktop.tex.is_some() { m |= 1; }
    if gl.desktop.srv.is_some() { m |= 2; }
    m |= (gl.down.len() as i32) << 4;
    m |= (gl.up.len() as i32) << 8;
    if gl.blurred.srv.is_some() { m |= 4; }
    if gl.final_tex.rtv.is_some() { m |= 8; }
    if gl.ps_down.is_some() { m |= 1 << 16; }
    if gl.ps_up.is_some() { m |= 1 << 17; }
    if gl.ps_compose.is_some() { m |= 1 << 18; }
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
    let (w, h) = (gl.w as usize, gl.h as usize);
    if w == 0 || h == 0 || gl.blit.len() < w * 4 * h || path.is_null() {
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
        out.extend_from_slice(&gl.blit[y * row..y * row + row]);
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
    match gl.last_error_c.lock() {
        Ok(s) => s.as_ptr() as *const u8,
        Err(_) => std::ptr::null(),
    }
}
