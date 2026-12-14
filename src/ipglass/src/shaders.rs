// HLSL 源码：全屏四边形 + Dual Kawase 降/升采样 + 合成。
// 用 D3DCompile（d3dcompiler_47.dll，Win10 起系统自带）在运行期编译，免去 fxc 工具链依赖。
//
// ⚠ 合成这一段**逐行对照** liquidDX11 的 PS_Glass（参考仓库
// `examples/example_win32_directx11/src/glass/shaders.h`），2026-12-02 第三轮补齐：
//   · tbl_fill / lens（power + a/b/c/d）/ cursor_size / light1_amt / light_height /
//     grain_amt / sheen_amt / smooth_refraction —— 之前整段没搬的项
//   · 磨砂重新绑回**边缘因子** erUse（参考就是"越靠边越霜"，不是整块均匀）
//   · 法线差分回到 e=1.5、去掉折射的"到边截断"：参考允许把面板外的背景折进来
//   · 光方向由 Rust 侧按 (sinθ, -cosθ) 传，shader 不再自己换算

use windows::core::PCSTR;
use windows::Win32::Graphics::Direct3D::Fxc::D3DCompile;
use windows::Win32::Graphics::Direct3D::ID3DBlob;
use windows::Win32::Graphics::Direct3D11::{ID3D11Device, ID3D11PixelShader, ID3D11VertexShader};
use windows::Win32::Graphics::Direct3D::Fxc::D3DCOMPILE_OPTIMIZATION_LEVEL3;

// 全屏 **四边形**（两个三角形）。
//
// 为什么不用常见的"一个大三角形"技巧：那个技巧要求顶点 (-1,1)(3,1)(-1,-3) 的斜边
// 恰好穿过视口右下角，边界像素落在光栅化的 top-left 规则上，一旦视口尺寸/裁剪和
// 假设不一致，就会看到"面板里一道斜线、另一半是旧内容"（2026-11-30 现场）。
// 两个三角形没有这种边界巧合，多画 3 个顶点不值一提。
const VS_FULL: &str = r#"
struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };
VSOut main(uint id : SV_VertexID) {
    static const float2 V[6] = {
        float2(0.0, 0.0), float2(1.0, 0.0), float2(0.0, 1.0),
        float2(1.0, 0.0), float2(1.0, 1.0), float2(0.0, 1.0)
    };
    float2 p = V[id];
    VSOut o;
    o.uv = p;
    o.pos = float4(p * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
    return o;
}
"#;

// Dual Kawase 降采样：**照抄参考实现的 PSDown**（中心×4 + 四角，除以 8）。
const PS_DOWN: &str = r#"
Texture2D t0 : register(t0);
SamplerState s0 : register(s0);
cbuffer BlurParams : register(b1) { float spread; float3 pad_blur; };
float4 main(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target {
    uint w, h; t0.GetDimensions(w, h);
    float2 ts = (0.5 * max(spread, 0.05)) / float2(max(w,1), max(h,1));
    float3 s = t0.Sample(s0, uv).rgb * 4.0
             + t0.Sample(s0, uv + float2(-ts.x, -ts.y)).rgb
             + t0.Sample(s0, uv + float2( ts.x, -ts.y)).rgb
             + t0.Sample(s0, uv + float2(-ts.x,  ts.y)).rgb
             + t0.Sample(s0, uv + float2( ts.x,  ts.y)).rgb;
    return float4(s / 8.0, 1.0);
}
"#;

// Dual Kawase 升采样：**照抄参考实现的 PSUp** —— 轴向 ±2h 权重 1、对角 ±h 权重 2，除以 12。
const PS_UP: &str = r#"
Texture2D t0 : register(t0);
SamplerState s0 : register(s0);
cbuffer BlurParams : register(b1) { float spread; float3 pad_blur; };
float4 main(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target {
    uint w, h; t0.GetDimensions(w, h);
    float2 ts = (0.5 * max(spread, 0.05)) / float2(max(w,1), max(h,1));
    float3 s = t0.Sample(s0, uv + float2(-ts.x * 2.0, 0.0)).rgb
             + t0.Sample(s0, uv + float2(-ts.x,  ts.y)).rgb * 2.0
             + t0.Sample(s0, uv + float2( 0.0,   ts.y * 2.0)).rgb
             + t0.Sample(s0, uv + float2( ts.x,  ts.y)).rgb * 2.0
             + t0.Sample(s0, uv + float2( ts.x * 2.0, 0.0)).rgb
             + t0.Sample(s0, uv + float2( ts.x, -ts.y)).rgb * 2.0
             + t0.Sample(s0, uv + float2( 0.0,  -ts.y * 2.0)).rgb
             + t0.Sample(s0, uv + float2(-ts.x, -ts.y)).rgb * 2.0;
    return float4(s / 12.0, 1.0);
}
"#;

// ---------------------------------------------------------------------------
// 合成
//
// 常量缓冲按 **float4 槽位** 排布（mat0..mat14），不是随手写的 float：
// HLSL 的 cbuffer 打包规则是"成员不跨 16 字节边界"，而 Rust 的 #[repr(C)]
// 是紧凑排布 —— 混着写 float2/float 时两边很容易差 4~8 字节，
// 症状是"某个参数调到最大才有一点点变化"（值落到了隔壁字段）。
// 全部用 float4 之后，两边都是 16 字节一步，永远不会错位。
//
// 输出 **预乘 alpha**（rgb * a, a）：present() 走 UpdateLayeredWindow，
// 它只认预乘；不预乘的话半透明区域会发白、边缘一圈亮边。
// ---------------------------------------------------------------------------
const PS_COMPOSE: &str = r#"
cbuffer Params : register(b0) {
    float2 uv_origin;   // 窗口左上角在桌面纹理里的 uv
    float2 uv_scale;    // 窗口尺寸 / 桌面纹理尺寸
    float4 tint;        // rgb = 染色, a = 染色不透明度
    float2 rect_px;     // **面板**物理宽高（不含投影边距）
    float  radius_px;
    float  blur_mix;    // 磨砂：边缘霜面的增益（参考里就是 erUse 的系数）
    float4 mat0;        // x=saturation y=brightness z=contrast w=grain
    float4 mat1;        // x=refr_strength y=refr_band z=chroma w=highlight
    float4 mat2;        // x=inner_shadow y=border_intensity z=border_width w=bevel
    float4 mat3;        // x=fresnel_exp y=sheen zw=light_dir
    float4 mat4;        // x=time y=liquid z=opacity w=adapt
    float4 mat5;        // x=adapt_th y=adapt_w zw=投影边距（像素）
    float4 mat6;        // x=shadow_strength y=shadow_radius z=shadow_offset_y w=lens_amount
    float4 mat7;        // x=基础模糊混合 y=shadow_off_x z=bevel_tilt w=sat_pop
    float4 mat8;        // x=squircle_power y=edge_shadow z=front_spread w=back_spread
    float4 mat9;        // x=front_amt y=back_amt z=specular_exp w=specular_amt
    float4 mat10;       // x=lip y=ambient_rim z=light2_angle_deg w=light2_amt
    float4 mat11;       // x=panel_rim_angle y=panel_br_spread z=panel_br_smooth w=cursor_glow
    float4 cursor;      // xy = 鼠标位置（窗口内像素）
    float4 glow0;       // x=glow_weight y=glow_phase z=glow_edge0 w=glow_edge1
    float4 glow1;       // x=glow_bias y=glow_anim
    float4 mat12;       // x=light1_amt y=light_height z=grain_amt w=sheen_amt
    float4 mat13;       // x=tbl_fill y=lens_power z=cursor_size w=smooth_refraction
    float4 mat14;       // x=lens_a y=lens_b z=lens_c w=lens_d
    /* L1（2026-12-03）：x = 输出旋转代码（0 = 不旋转 / 1 = 90° / 2 = 180° / 3 = 270°），
     * y = DPI 缩放（1.0 = 96 DPI）。
     * 只加在**末尾**，前面每一个 float4 的偏移都不变 —— 加在中间会让所有 #define 错位。 */
    float4 mat15;
};

Texture2D    t0 : register(t0);   // heavy（完整 Kawase 链）
Texture2D    t1 : register(t1);   // soft（原图采一次 8 邻域）
Texture2D    t2 : register(t2);   // 原图
SamplerState s0 : register(s0);

#define SATURATION  mat0.x
#define BRIGHTNESS  mat0.y
#define CONTRAST    mat0.z
#define GRAIN       mat0.w
#define REFR        mat1.x
#define REFR_BAND   mat1.y
#define CHROMA      mat1.z
#define HIGHLIGHT   mat1.w
#define INNER_SH    mat2.x
#define BORDER_I    mat2.y
#define BORDER_W    mat2.z
#define BEVEL       mat2.w
#define FRESNEL_E   mat3.x
#define SHEEN       mat3.y
#define LIGHT_DIR   mat3.zw
#define TIME        mat4.x
#define LIQUID      mat4.y
#define OPACITY     mat4.z
#define ADAPT       mat4.w
#define ADAPT_TH    mat5.x
#define ADAPT_W     mat5.y
#define PAD         mat5.zw
#define SHADOW_S    mat6.x
#define SHADOW_R    mat6.y
#define SHADOW_OY   mat6.z
#define LENS        mat6.w
#define BASEMIX     mat7.x
#define FROST_GAIN  blur_mix   // 磨砂增益：乘在 erUse 上，1.0 = 参考那套"整条边缘带都霜"
#define SHADOW_OX   mat7.y
#define BEVEL_TILT  mat7.z
#define SAT_POP     mat7.w
#define SQUIRCLE    mat8.x
#define EDGE_SH     mat8.y
#define F_SPREAD    mat8.z
#define B_SPREAD    mat8.w
#define F_AMT       mat9.x
#define B_AMT       mat9.y
#define SPEC_EXP    mat9.z
#define SPEC_AMT    mat9.w
#define LIP         mat10.x
#define AMB_RIM     mat10.y
#define LIGHT2_DEG  mat10.z
#define LIGHT2_AMT  mat10.w
#define PANEL_DEG   mat11.x
#define PANEL_SPRD  mat11.y
#define PANEL_SMTH  mat11.z
#define CURSOR_GLOW mat11.w
#define GLOW_W      glow0.x
#define GLOW_PHASE  glow0.y
#define GLOW_E0     glow0.z
#define GLOW_E1     glow0.w
#define GLOW_BIAS   glow1.x
#define GLOW_ANIM   glow1.y
/* ── 2026-12-02 第三轮补齐的项（参考 GlassEdgeConfig / GlassCB 里一直有、我们没搬的）── */
#define LIGHT1_AMT  mat12.x
#define LIGHT_H     mat12.y
#define GRAIN_AMT   mat12.z
#define SHEEN_AMT   mat12.w
#define TBL_FILL    mat13.x
#define LENS_POWER  mat13.y
#define CURSOR_SIZE mat13.z
#define SMOOTH_REFR mat13.w
#define LENS_A      mat14.x
#define LENS_B      mat14.y
#define LENS_C      mat14.z
#define LENS_D      mat14.w
/* L1：输出旋转（0 = 恒等，1..3 = 90/180/270）。见 main() 里的 rotUv。 */
#define ROT         mat15.x

/* ★ v1.9.39：DPI 缩放（1.0 = 96 DPI）。着色器里那些**表示长度的内置常量**都要乘它：
 * 44 / 6（参考尺寸）、5 / 24（斜切带宽）、25 / 90 / 16 / 70（大面板判据）、
 * 6 / 5（磨砂采样步长）、1（带宽/投影/高光半径下限）、0.011（液态波动频率）。
 * 托管侧只填逻辑值，乘 dpi 在 Rust 的 `apply_to` / 这里各做一次、各管一半 ——
 * 所以**物理像素量（d / hs / sizeMin / client / fwidth）绝不能再乘**，否则平方。 */
#define DPI         mat15.y

/* 显示空间 uv → 桌面纹理 uv。
 *
 * 只有当显示器被旋转（竖屏 / 平板模式）时才不等于恒等 —— 那时 Desktop Duplication
 * 给回来的帧是**未旋转**的，必须自己转回来，否则面板里是横过来的桌面内容。
 * 0 次旋转时整段被编译器消掉，热路径一条指令都不多。
 * 映射推导：把源图顺时针转 N×90°，显示上 (dx,dy) 对应的源纹理坐标如下。 */
float2 rotUv(float2 d) {
    if (ROT < 0.5)  return d;                                  // 不旋转
    if (ROT < 1.5)  return float2(d.y, 1.0 - d.x);              // 90°
    if (ROT < 2.5)  return float2(1.0 - d.x, 1.0 - d.y);        // 180°
    return float2(1.0 - d.y, d.x);                              // 270°
}

float sdRoundRect(float2 p, float2 hs, float r) {
    float2 q = abs(p) - hs + r;
    float2 qm = max(q, 0.0);
    /* 圆角形状照参考实现：`squircle_power > 2` 时用超椭圆幂（方中带圆的 squircle），
     * 默认 2.0 = 普通圆角。参考实现把它放在 edge_p8.x，默认也是 2.0。 */
    float n = max(SQUIRCLE, 2.0);
    float corner = (n <= 2.001) ? length(qm) : pow(pow(qm.x, n) + pow(qm.y, n), 1.0 / n);
    return min(max(q.x, q.y), 0.0) + corner - r;
}

float hash21(float2 p) {
    p = frac(p * float2(123.34, 345.45));
    p += dot(p, p + 34.345);
    return frac(p.x * p.y);
}

// 两级模糊之间插值：soft（几乎原样）↔ heavy（完整 Kawase）。
// 参考的 `sampleBackdrop(uv)` / `sampleBackdropFrost(uv, frost)` 是同一段代码，
// 差别只在插值权重是 blur_mix 还是 blur_mix + frost —— 这里合成一个带 mixv 的版本。
float3 sampleBackdrop(float2 uv, float mixv) {
    float3 h = t0.SampleLevel(s0, uv, 0).rgb;
    float3 s = t1.SampleLevel(s0, uv, 0).rgb;
    return lerp(s, h, saturate(mixv));
}

/* 玻璃后面的背景。
 *
 * frost 是**边缘因子**（参考里 `frost = erUse`），所以这块玻璃"越靠边越霜"；
 * 之前这里把磨砂做成了整块均匀的常数，观感是"糊了一层纱"，不像玻璃。
 * 四邻域那 4 次额外采样也是参考的写法（tpx = 1 + frost*6 + rblur*5）。 */
float3 sampleGlass(float2 uv, float frost, float rblur, float2 pxToUv) {
    float mixv = BASEMIX + frost * 0.6 + rblur;
    float3 c = sampleBackdrop(uv, mixv);
    if (frost > 0.001 || rblur > 0.001) {
        /* 6 / 5 是**逻辑像素**的采样步长 → 乘 DPI（4 次额外采样的距离）。 */
        float  tpx = (1.0 + frost * 6.0 + rblur * 5.0) * DPI;
        float2 tuv = float2(tpx, tpx) * pxToUv;
        float  m2  = BASEMIX + frost + rblur;
        float3 ft = sampleBackdrop(uv + float2( tuv.x,  tuv.y), m2)
                  + sampleBackdrop(uv + float2(-tuv.x,  tuv.y), m2)
                  + sampleBackdrop(uv + float2( tuv.x, -tuv.y), m2)
                  + sampleBackdrop(uv + float2(-tuv.x, -tuv.y), m2);
        c = lerp(c, ft * 0.25, saturate(frost * 0.7 + rblur * 0.3));
    }
    return c;
}

/* 一盏方向光的贡献（照参考实现 `DirLight`）：前/背向菲涅尔 + 镜面 + sheen。
 * 参考里 `sheen_amt` 也是从这里乘进来的（edge3.y），之前我们写死 1.0。 */
float DirLight(float2 L, float2 nrm, float3 N3, float2 np, float fresR, float band, float hl) {
    float3 Lp = normalize(float3(L * 0.9, max(LIGHT_H, 0.01)));
    float3 Hh = normalize(Lp + float3(0.0, 0.0, 1.0));

    float l  = dot(nrm, L);
    float fr = pow(max(0.0,  l), max(1.2, 2.0 / max(F_SPREAD, 0.2)));
    float bk = pow(max(0.0, -l), max(1.2, 2.0 / max(B_SPREAD, 0.2)));
    float c  = fresR * hl * (fr * F_AMT + bk * B_AMT);
    c += pow(saturate(dot(N3, Hh)), max(SPEC_EXP, 2.0)) * hl * SPEC_AMT;

    float tp = saturate(0.5 + 0.62 * dot(np, L)); tp *= tp;
    float ur = pow(saturate(dot(nrm, L)), 2.0) * band;
    c += (tp * 0.11 + ur * 0.20) * SHEEN * SHEEN_AMT;
    return c;
}

float4 main(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target {
    float2 hs = rect_px * 0.5;
    float  r  = min(radius_px, min(hs.x, hs.y));
    float2 winPx = rect_px + PAD * 2.0;

    // 相对**面板中心**的像素坐标（窗口比面板大一圈，那是留给投影的）
    float2 client = uv * winPx;
    float2 center = PAD + hs;
    float2 p = client - center;

    float d  = sdRoundRect(p, hs, r);
    float aa = max(fwidth(d), 0.75);
    float sizeMin = max(min(hs.x, hs.y), 1.0);
    float distN = saturate(-d / sizeMin);

    // ---- 投影：面板整体朝下偏移一点，做一圈柔和的黑影
    float2 pS = p - float2(SHADOW_OX, SHADOW_OY);
    float  dS = sdRoundRect(pS, hs, r);
    /* 投影半径是物理像素（Rust 乘过 dpi），只有那个 1 物理像素的下限还要乘 DPI。 */
    float  saf = 1.0 - smoothstep(0.0, max(SHADOW_R, DPI), dS);
    float  shadowA = saf * saf * SHADOW_S;

    float shape = 1.0 - smoothstep(-aa, aa, d);
    if (shape <= 0.0001) {
        // 圆角/面板之外：只留阴影。预乘 alpha 下 rgb 必须是 0（黑），否则会发亮。
        return float4(0.0, 0.0, 0.0, saturate(shadowA));
    }

    /* ---- 法线：SDF 的梯度，整片玻璃的光学全靠它。
     * 差分步长照参考实现取 1.5px（第三轮从 5.0 改回来）：
     * 5px 是把"对角线折角"糊开换平顺，代价是整块玻璃的斜面变缓、边缘光发散。
     *
     * L5（2026-12-03）：中心差分改**前向差分**，复用上面已经算好的 d。
     * 一次像素的 SDF 求值从 4 次降到 2 次（整段 main 从 6 次降到 4 次），
     * 而 squircle 模式下每次求值含两次 pow —— 这是本像素着色器里最贵的一块。
     * 代价：梯度取样点从 p 变成 p+e/2，法线**平移 0.75px**（幅度不变、方向不变），
     * 边缘光/折射因此最多挪不到一个像素。视觉上在噪声底，probe 可复核。 */
    const float e = 1.5;
    float dx = sdRoundRect(p + float2(e, 0.0), hs, r) - d;
    float dy = sdRoundRect(p + float2(0.0, e), hs, r) - d;
    float2 nrm = normalize(float2(dx, dy) + 1e-5);

    /* 44 / 6 是**逻辑像素**的参考尺寸，sizeMin 是物理像素 → 先除回逻辑尺寸再比。 */
    float refScale = clamp(44.0 / max(sizeMin / max(DPI, 0.01), 6.0), 0.35, 1.7);

    // ---- 斜切 + Fresnel
    /* 上下界 5 / 24 是逻辑像素的长度量 → 乘 DPI。 */
    float bevelW = clamp(sizeMin * max(BEVEL, 0.02), 5.0 * DPI, 24.0 * DPI);
    float rimT   = saturate(1.0 - smoothstep(0.0, bevelW, -d));
    float slope  = rimT * rimT;
    float3 N3    = normalize(float3(nrm * slope * max(BEVEL_TILT, 0.01), 1.0));
    float fresR  = pow(saturate(1.0 - N3.z), max(FRESNEL_E, 0.5));

    // ---- 边缘带
    /* REFR_BAND 已是物理像素（Rust 乘过 dpi），下限 1 改成 1 逻辑像素。 */
    float band = max(REFR_BAND, DPI);
    float edge = saturate(1.0 - smoothstep(0.0, band, -d));
    float erUse = edge * edge;
    /* smooth_refraction：参考 edge_p7.w，0 = 关；开了就把 erUse 的过渡做成 smoothstep
     * 并额外加一点"边缘再糊一层"。运行期配置里它是 0，搬过来是为了以后能开。 */
    float smR = SMOOTH_REFR;
    erUse = lerp(erUse, erUse * erUse * (3.0 - 2.0 * erUse), smR);
    float rblur = smR * edge * 0.4;

    float2 effClient = client;
    // ---- 透镜压缩（参考 lens_*）：整体形状按 distN 做幂曲线缩放
    if (LENS > 0.001) {
        float  lensProf  = 1.0 - LENS_B * pow(LENS_C * 2.71828183, -LENS_D * distN - LENS_A);
        float  lensScale = pow(max(lensProf, 0.001), max(LENS_POWER, 0.1));
        float2 lensClient = center + (client - center) * lensScale;
        effClient = lerp(client, lensClient, saturate(LENS));
    }

    float2 winUv  = effClient / winPx;
    float2 pxToUv = uv_scale / max(winPx, float2(1.0, 1.0));

    // ---- 折射：nrm * erUse，**不做"到边截断"**（参考允许把面板外的背景折进来，
    //      那段弯折正是"液态玻璃"最像玻璃的地方；截断后边缘只会被压扁）
    float2 refrPx = nrm * erUse * REFR * refScale;
    float2 uvOff  = refrPx * pxToUv;

    /* 参考实现还有一项**始终存在**的透镜偏移（不只是 lens_amount 那条压缩曲线）：
     *   lens = (client - center) * 0.05 * (1 - edge²) * refScale
     * 效果是"越靠中间越把背景往里吸一点"，面板看起来是凸的。 */
    float2 lensBase = (client - center) * (0.05 * (1.0 - edge * edge)) * refScale;
    uvOff -= lensBase * pxToUv;

    if (LIQUID > 0.001) {
        /* 0.011 是"每逻辑像素的相位步长"→ 物理像素要除回 DPI（频率与 DPI 无关）。 */
        float2 q = client * (0.011 / max(DPI, 0.01));
        float2 warp = float2(
            sin(q.y + TIME * 0.55) + 0.6 * sin(q.y * 2.3 - TIME * 0.37),
            cos(q.x + TIME * 0.48) + 0.6 * cos(q.x * 2.1 + TIME * 0.31));
        /* 液态偏移的**幅度**是长度量（px）→ 乘 DPI。 */
        uvOff += warp * (LIQUID * DPI) * pxToUv;
    }
    float2 maxOff = uv_scale * 0.12;
    uvOff = clamp(uvOff, -maxOff, maxOff);

    float2 baseUv = uv_origin + winUv * uv_scale + uvOff;


    /* ---- 色散：三通道分开采样（照参考 `nrm * erUse * chroma * refScale / desktop`）。
     * 之前的 `(0.3 + 0.7*erUse) * 0.00038` 是为了在 chroma 只有 1~6 时还能看见，
     * 现在色散的上限放到 32（参考运行期 30），不再需要那套放大。 */
    float2 cdir = clamp(nrm * erUse * CHROMA * refScale * pxToUv,
                        -uv_scale * 0.05, uv_scale * 0.05);

    /* L1：把显示空间 uv 转到纹理空间（ROT == 0 时是空操作）。
     * 三个采样点的方向向量 cdir 也要跟着转 —— 旋转是仿射的，
     * 所以只需要转一次 baseUv+cdir，差值就是转过的方向，
     * 下面 baseUv ± cdir 就等价于 rot(d0 ± cdir)。 */
    if (ROT > 0.5) {
        float2 d1 = rotUv(baseUv + cdir);
        baseUv = rotUv(baseUv);
        cdir   = d1 - baseUv;
    }
    float  frost = erUse * max(FROST_GAIN, 0.0);
    float3 B;
    B.r = sampleGlass(baseUv + cdir, frost, rblur, pxToUv).r;
    B.g = sampleGlass(baseUv,        frost, rblur, pxToUv).g;
    B.b = sampleGlass(baseUv - cdir, frost, rblur, pxToUv).b;

    // ---- 色彩
    float lum = dot(B, float3(0.2126, 0.7152, 0.0722));
    B = lerp(float3(lum, lum, lum), B, SATURATION + fresR * SAT_POP);
    B = (B - 0.5) * CONTRAST + 0.5 + BRIGHTNESS;
    B = max(B, 0.0);

    // ---- 染色 + 亮度自适应
    float bgLum = dot(B, float3(0.2126, 0.7152, 0.0722));
    float ad    = ADAPT * smoothstep(ADAPT_TH - ADAPT_W, ADAPT_TH + ADAPT_W, bgLum);
    float opEff = saturate(tint.a + ad);
    float3 glass = lerp(B, tint.rgb, opEff);

    /* 参考实现的"方向渐变"：面板朝着光的那一侧整体提亮 5%（litfield）。 */
    float2 np0 = p / hs;
    float litfield = saturate(dot(np0, normalize(LIGHT_DIR)) * 0.5 + 0.5);
    glass += (litfield - 0.5) * 0.05;

    // ---- 颗粒（参考：g * grain * 0.3 * grain_amt）
    float g = hash21(client + float2(TIME * 3.0, TIME * 2.0)) - 0.5;
    glass += g * GRAIN * 0.3 * GRAIN_AMT;

    // ---- 边缘光：两盏灯 + 唇线 + 环境轮廓 + 面板主光方向
    float2 np   = p / max(hs, float2(1.0, 1.0));
    float2 Ld1  = normalize(LIGHT_DIR);
    float2 Ld2  = normalize(float2(cos(radians(LIGHT2_DEG)), sin(radians(LIGHT2_DEG))));
    /* BORDER_W 已是物理像素（Rust 乘过 dpi），下限 1 改成 1 逻辑像素。 */
    float  rimBand = saturate(1.0 - smoothstep(0.0, max(BORDER_W, DPI) * 3.0, -d));

    float dcov = max(abs(dot(nrm, Ld1)), abs(dot(nrm, Ld2)));
    /* 这两对判据（大面板 / 投影跟随尺寸）说的是**逻辑像素**的尺寸阈值 → 乘 DPI。 */
    float bigf = smoothstep(25.0 * DPI, 90.0 * DPI, min(hs.x, hs.y));
    float pbf  = smoothstep(16.0 * DPI, 70.0 * DPI, max(hs.x, hs.y));

    float2 BR   = float2(cos(radians(PANEL_DEG)), sin(radians(PANEL_DEG)));
    float  sP    = saturate(dot(np, BR));
    float  reach = pow(max(sP, 1e-4), max(0.2, 2.0 / max(PANEL_SPRD, 0.05)));
    reach = lerp(reach, smoothstep(0.0, 1.0, reach), saturate((PANEL_SMTH - 1.0) / 3.0));
    float  brShape = lerp(1.0, reach, pbf * saturate(dot(nrm, BR)));

    float rim = fresR * (LIP + BORDER_I * AMB_RIM) * lerp(1.0, dcov, bigf)
              + DirLight(Ld1, nrm, N3, np, fresR, rimBand, HIGHLIGHT) * LIGHT1_AMT
              + DirLight(Ld2, nrm, N3, np, fresR, rimBand, HIGHLIGHT) * LIGHT2_AMT;

    glass += rim * lerp(1.0, brShape, rimBand);

    // ---- 内阴影 + 边缘内侧亮带（参考的 tbl_fill，之前整段没搬）
    float l1 = dot(nrm, Ld1);
    float f1 = pow(max(0.0,  l1), max(1.2, 2.0 / max(F_SPREAD, 0.2)));
    float b1 = pow(max(0.0, -l1), max(1.2, 2.0 / max(B_SPREAD, 0.2)));
    glass -= fresR * (1.0 - f1) * (1.0 - b1) * INNER_SH * EDGE_SH;
    glass += fresR * (1.0 - f1) * (1.0 - b1) * TBL_FILL;

    // ---- 鼠标跟随高光（参考 cursor_glow / cursor_size，默认关）
    float cdist = length(client - cursor.xy);
    /* CURSOR_SIZE 已是物理像素（Rust 乘过 dpi），只有分母下限还是 1 物理像素 → DPI²。 */
    float cspec = exp(-cdist * cdist / max(CURSOR_SIZE * CURSOR_SIZE, DPI * DPI));
    glass += cspec * (0.07 + 0.13 * rimBand) * CURSOR_GLOW;

    // ---- glow 谐波（参考最后那一小段）：沿面板角度的正弦调制
    {
        float ang  = atan2(np.y, np.x);
        float gph  = GLOW_PHASE + TIME * GLOW_ANIM;
        float gmul = sin(ang - gph) * GLOW_W * smoothstep(GLOW_E0, GLOW_E1, distN) + 1.0 + GLOW_BIAS;
        glass *= gmul;
    }

    glass = saturate(glass);

    // ---- 预乘输出：面板本体 + 投影共用一条 alpha（阴影在面板外侧，两者不重叠）
    float a = shape * saturate(OPACITY);
    float outA = a + shadowA * (1.0 - a);
    return float4(glass * a, saturate(outA));
}
"#;

unsafe fn compile_one(src: &str, entry: &str, target: &str) -> Option<ID3DBlob> {
    let src_c = std::ffi::CString::new(src).ok()?;
    let entry_c = std::ffi::CString::new(entry).ok()?;
    let target_c = std::ffi::CString::new(target).ok()?;
    let mut blob: Option<ID3DBlob> = None;
    let mut err: Option<ID3DBlob> = None;
    let hr = D3DCompile(
        src_c.as_ptr() as *const _,
        src.len(),
        PCSTR::null(),
        None,
        None,
        PCSTR(entry_c.as_ptr() as *const u8),
        PCSTR(target_c.as_ptr() as *const u8),
        D3DCOMPILE_OPTIMIZATION_LEVEL3,
        0,
        &mut blob,
        Some(&mut err),
    );
    if hr.is_err() {
        if let Some(e) = err {
            let msg = std::slice::from_raw_parts(e.GetBufferPointer() as *const u8, e.GetBufferSize());
            eprintln!("[ipglass] shader({entry}) compile failed: {}", String::from_utf8_lossy(msg));
        }
        return None;
    }
    blob
}

/// 编译 4 个着色器并写回调用方给的槽位。
///
/// ★ TD-09（2026-12-05）：入参从 `&Glass` 改成 `&ID3D11Device`。
/// 着色器对象是**设备的子对象**，设备丢失之后整代设备连同着色器一起作废、
/// 由 `DeviceCtx::rebuild()` 重新建 —— 所以这里只需要设备，不需要整个 `Glass`。
pub fn compile(
    dev: &ID3D11Device,
    vs: &mut Option<ID3D11VertexShader>,
    ps_down: &mut Option<ID3D11PixelShader>,
    ps_up: &mut Option<ID3D11PixelShader>,
    ps_compose: &mut Option<ID3D11PixelShader>,
) -> bool {
    unsafe {
        let b = match compile_one(VS_FULL, "main", "vs_5_0") {
            Some(b) => b,
            None => return false,
        };
        let buf = std::slice::from_raw_parts(b.GetBufferPointer() as *const u8, b.GetBufferSize());
        let mut sh: Option<ID3D11VertexShader> = None;
        if dev.CreateVertexShader(buf, None, Some(&mut sh)).is_err() {
            return false;
        }
        *vs = sh;

        for (src, dst) in [
            (PS_DOWN, &mut *ps_down as *mut Option<ID3D11PixelShader>),
            (PS_UP, &mut *ps_up as *mut Option<ID3D11PixelShader>),
            (PS_COMPOSE, &mut *ps_compose as *mut Option<ID3D11PixelShader>),
        ] {
            let b = match compile_one(src, "main", "ps_5_0") {
                Some(b) => b,
                None => return false,
            };
            let buf = std::slice::from_raw_parts(b.GetBufferPointer() as *const u8, b.GetBufferSize());
            let mut sh: Option<ID3D11PixelShader> = None;
            if dev.CreatePixelShader(buf, None, Some(&mut sh)).is_err() {
                return false;
            }
            *dst = sh;
        }
    }
    true
}
