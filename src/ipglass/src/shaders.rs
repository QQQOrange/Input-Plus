// HLSL 源码：全屏四边形 + Dual Kawase 降/升采样 + 合成。
// 用 D3DCompile（d3dcompiler_47.dll，Win10 起系统自带）在运行期编译，免去 fxc 工具链依赖。
//
// ⚠ 合成这一段的写法**照着 liquidDX11 的 PS_Glass 来的**（参考仓库
// `examples/example_win32_directx11/src/glass/shaders.h`）。之前那版只做了
// "模糊 + 平铺染色 + 一条固定 1.6px 白边"，缺了玻璃光学的主体，所以观感像
// "一块蒙了白纱的毛玻璃"，不像液态玻璃。缺什么、为什么缺，见每段注释。

use windows::core::PCSTR;
use windows::Win32::Graphics::Direct3D::Fxc::D3DCompile;
use windows::Win32::Graphics::Direct3D::ID3DBlob;
use windows::Win32::Graphics::Direct3D11::{ID3D11PixelShader, ID3D11VertexShader};
use windows::Win32::Graphics::Direct3D::Fxc::D3DCOMPILE_OPTIMIZATION_LEVEL3;

use crate::Glass;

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
//
// 以前这里是"四个对角平均 /4"—— 少了中心那一票，每一级扩散的权重分布都和参考
// 不同，模糊的质感（每一级的形状）会偏。参考：glass/shaders.h 的 PSDown。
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
// 常量缓冲按 **float4 槽位** 排布（mat0..mat5），不是随手写的 float：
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
    float  blur_mix;    // 磨砂：0 = soft 那档, 1 = heavy 那档
    float4 mat0;        // x=saturation y=brightness z=contrast w=grain
    float4 mat1;        // x=refr_strength y=refr_band z=chroma w=highlight
    float4 mat2;        // x=inner_shadow y=border_intensity z=border_width w=bevel
    float4 mat3;        // x=fresnel_exp y=sheen zw=light_dir
    float4 mat4;        // x=time y=liquid z=opacity w=adapt
    float4 mat5;        // x=adapt_th y=adapt_w zw=pad（投影边距，像素）
    float4 mat6;        // x=shadow_strength y=shadow_radius z=shadow_offset_y w=lens_amount
    float4 mat7;        // x=基础模糊混合（模糊滑杆 → heavy/soft 的插值权重） y=shadow_off_x z=bevel_tilt w=sat_pop
    float4 mat8;        // x=squircle_power y=edge_shadow z=front_spread w=back_spread
    float4 mat9;        // x=front_amt y=back_amt z=specular_exp w=specular_amt
    float4 mat10;       // x=lip y=ambient_rim z=light2_angle_deg w=light2_amt
    float4 mat11;       // x=panel_rim_angle y=panel_br_spread z=panel_br_smooth w=cursor_glow
    float4 cursor;      // xy = 鼠标位置（窗口内像素）
    float4 glow0;       // x=glow_weight y=glow_phase z=glow_edge0 w=glow_edge1
    float4 glow1;       // x=glow_bias y=glow_anim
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
/* ★ 2026-12-02：三项照参考实现 GlassEdgeConfig 补的（之前整个漏掉）：
 *   SHADOW_OX   投影横向偏移（参考默认 0）
 *   BEVEL_TILT  法线坡度倍数（参考默认 2.6）—— 漏掉它整块玻璃薄 2.6 倍
 *   SAT_POP     边缘饱和提升（参考默认 1.4）—— 漏掉它边缘偏灰 */
#define SHADOW_OX   mat7.y
#define BEVEL_TILT  mat7.z
#define SAT_POP     mat7.w
/* 第二轮照参考实现补的 16 项边缘光学（GlassEdgeConfig 的默认值） */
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
/* glow 谐波（参考 glow_*，默认全 0 → 乘数恒为 1，不影响画面） */
#define GLOW_W      glow0.x
#define GLOW_PHASE  glow0.y
#define GLOW_E0     glow0.z
#define GLOW_E1     glow0.w
#define GLOW_BIAS   glow1.x
#define GLOW_ANIM   glow1.y
/* 参考实现里光标高光的半径是常量 170px（没有做成参数） */
#define CURSOR_SIZE 170.0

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

// 两级模糊之间插值：soft（几乎原样）↔ heavy（完整 Kawase）
float3 sampleBackdrop(float2 uv, float mixv) {
    float3 h = t0.SampleLevel(s0, uv, 0).rgb;
    float3 s = t1.SampleLevel(s0, uv, 0).rgb;
    return lerp(s, h, saturate(mixv));
}

/* 玻璃后面的背景 = 两级模糊插值（由**模糊滑杆** BASEMIX 决定） + 磨砂（blur_mix）。
 *
 * 以前这里只有一句 `sampleBackdrop(uv, blur_mix + frost)`：
 *   · blur_mix 是"磨砂"，却被当成了 heavy/soft 的插值权重 —— 于是"模糊强度"滑杆
 *     在磨砂=0 时**完全不影响画面**（探针实测 1.38/255），磨砂滑杆也只是换一张图；
 *   · 真正做"霜面颗粒"的四邻域平均用的是边缘因子，不是材质磨砂。
 * 现在两件事拆开：BASEMIX 由模糊滑杆算、blur_mix 只负责霜面。 */
float3 sampleGlass(float2 uv, float2 pxToUv) {
    float3 c = sampleBackdrop(uv, saturate(BASEMIX + blur_mix * 0.35));
    if (blur_mix > 0.001) {
        float  tpx = 1.0 + blur_mix * 10.0;
        float2 tuv = clamp(float2(tpx, tpx) * pxToUv, -uv_scale * 0.03, uv_scale * 0.03);
        float3 ft = sampleBackdrop(uv + float2( tuv.x,  tuv.y), saturate(BASEMIX + blur_mix))
                  + sampleBackdrop(uv + float2(-tuv.x,  tuv.y), saturate(BASEMIX + blur_mix))
                  + sampleBackdrop(uv + float2( tuv.x, -tuv.y), saturate(BASEMIX + blur_mix))
                  + sampleBackdrop(uv + float2(-tuv.x, -tuv.y), saturate(BASEMIX + blur_mix));
        c = lerp(c, ft * 0.25, saturate(blur_mix * 0.9));
    }
    return c;
}

/* 一盏方向光的贡献（照参考实现 `DirLight`）：前/背向菲涅尔 + 镜面 + sheen。
 * 参考里 `highlight` 也是从这个函数外面传进来的（`highlight` 字段）。 */
float DirLight(float2 L, float2 nrm, float3 N3, float2 np, float fresR, float band, float hl) {
    float3 Lp = normalize(float3(L * 0.9, 0.8));      // light_height 默认 0.8
    float3 Hh = normalize(Lp + float3(0.0, 0.0, 1.0));

    float l  = dot(nrm, L);
    float fr = pow(max(0.0,  l), max(1.2, 2.0 / max(F_SPREAD, 0.2)));
    float bk = pow(max(0.0, -l), max(1.2, 2.0 / max(B_SPREAD, 0.2)));
    float c  = fresR * hl * (fr * F_AMT + bk * B_AMT);
    c += pow(saturate(dot(N3, Hh)), max(SPEC_EXP, 2.0)) * hl * SPEC_AMT;

    float tp = saturate(0.5 + 0.62 * dot(np, L)); tp *= tp;
    float ur = pow(saturate(dot(nrm, L)), 2.0) * band;
    c += (tp * 0.11 + ur * 0.20) * SHEEN;
    return c;
}

float4 main(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target {
    float2 hs = rect_px * 0.5;
    float  r  = min(radius_px, min(hs.x, hs.y));
    float2 winPx = rect_px + PAD * 2.0;

    // 相对**面板中心**的像素坐标（窗口比面板大一圈，那是留给投影的）
    float2 client = uv * winPx;
    float2 p = client - (PAD + hs);

    float d = sdRoundRect(p, hs, r);
    float shape = 1.0 - smoothstep(-1.0, 1.0, d);

    // ---- 投影：面板整体朝下偏移一点，做一圈柔和的黑影
    float2 pS = p - float2(SHADOW_OX, SHADOW_OY);
    float  dS = sdRoundRect(pS, hs, r);
    float  saf = 1.0 - smoothstep(0.0, max(SHADOW_R, 1.0), dS);
    float  shadowA = saf * saf * SHADOW_S;

    if (shape <= 0.0001) {
        // 圆角/面板之外：只留阴影。预乘 alpha 下 rgb 必须是 0（黑），否则会发亮。
        return float4(0.0, 0.0, 0.0, saturate(shadowA));
    }

    /* ---- 法线：SDF 的梯度。整片玻璃的光学效果全靠它。
     *
     * ⚠ 两个坑都踩过（2026-12-02）：
     *   1. 差分步长取 1px 时，圆角矩形 SDF 里 `min(max(q.x,q.y),0)` 的梯度在
     *      |q.x| == |q.y| 的对角线上**硬跳变**（左边缘法线 vs 上边缘法线差 90°），
     *      折射方向跟着跳 —— 面板四角各折出一条对角线，看起来被分成
     *      "左右两个三角形 + 上下两个梯形"；
     *   2. 换成解析法线也不解决：那条对角线本身是折线，解析式在中轴线两侧
     *      照样是两个不同的常量方向。
     * 现在把差分步长放大到 5px（等于把这条折线**糊开**成 5px 的过渡带），
     * 再叠加"离边缘越远法线越弱"，接缝就没了。 */
    const float e = 5.0;
    float dx = sdRoundRect(p + float2(e, 0.0), hs, r) - sdRoundRect(p - float2(e, 0.0), hs, r);
    float dy = sdRoundRect(p + float2(0.0, e), hs, r) - sdRoundRect(p - float2(0.0, e), hs, r);
    float2 nrm = normalize(float2(dx, dy) + 1e-5);
    /* 远离边缘的内部：法线没有意义，衰减掉（那片区域也没有边缘效果）。 */
    nrm *= saturate(1.0 - smoothstep(0.0, max(REFR_BAND, 8.0), -d));

    float sizeMin = max(min(hs.x, hs.y), 6.0);
    float refScale = clamp(44.0 / sizeMin, 0.35, 1.7);

    // ---- 斜切 + Fresnel
    float bevelW = clamp(sizeMin * max(BEVEL, 0.02), 5.0, 24.0);   // 参考实现上限 24
    float rimT   = saturate(1.0 - smoothstep(0.0, bevelW, -d));
    float slope  = rimT * rimT;
    /* 参考实现：`normalize(float3(nrm * slope * bevel_tilt, 1.0))`，默认 2.6。
     * 之前这里少乘这一项，法线坡度只有参考的 1/2.6 —— 菲涅尔和边缘折射都偏弱，
     * 玻璃看起来是"薄塑料"。 */
    float3 N3    = normalize(float3(nrm * slope * max(BEVEL_TILT, 0.01), 1.0));
    float  fresR = pow(saturate(1.0 - N3.z), max(FRESNEL_E, 0.5));

    // ---- 边缘带
    float band  = max(REFR_BAND, 1.0);
    float edge  = saturate(1.0 - smoothstep(0.0, band, -d));
    float erUse = edge * edge;
    float distN = saturate(-d / sizeMin);

    // ---- 透镜压缩：中心轻微放大、越靠边越还原（参考实现的 lens_*）
    float2 effClient = client;
    if (LENS > 0.001) {
        float  lensProf  = 1.0 - 2.3 * pow(5.2 * 2.71828183, -6.9 * distN - 0.7);
        float  lensScale = pow(max(lensProf, 0.001), 2.0);
        float2 lensClient = (PAD + hs) + (client - (PAD + hs)) * lensScale;
        effClient = lerp(client, lensClient, saturate(LENS));
    }

    float2 winUv   = effClient / winPx;
    float2 pxToUv  = uv_scale / max(winPx, float2(1.0, 1.0));
    float2 refrPx  = nrm * erUse * REFR * refScale;
    /* ★ 折射不许把取样点推到面板外面。
     *
     * 以前没有这一步：四个角上的法线是斜的，位移也是斜的，取样点直接跑到面板外，
     * 取回来的是"面板外面那圈桌面"—— 于是四个角各折出一条对角线，整块面板
     * 看起来被分成"左右两个三角形 + 上下两个梯形"（2026-12-02 现场）。
     * 现在按"到边缘的距离"截断位移：最远只能采到边缘为止，观感是边缘把背景压扁，
     * 而不是把外面的东西折进来。 */
    {
        float distEdge = max(-d, 0.0);
        float mag = length(refrPx);
        if (mag > distEdge && mag > 1e-4) refrPx *= distEdge / mag;
    }
    float2 uvOff   = refrPx * pxToUv;

    /* 参考实现还有一项**始终存在**的透镜偏移（不只是 lens_amount 那条压缩曲线）：
     *   lens = (client - center) * 0.05 * (1 - edge²) * refScale
     * 效果是"越靠中间越把背景往里吸一点"，面板看起来是凸的。之前整套漏掉。 */
    float2 lensBase = (client - (PAD + hs)) * (0.05 * (1.0 - edge * edge)) * refScale;
    uvOff -= lensBase * pxToUv;

    if (LIQUID > 0.001) {
        float2 q = p * 0.011;
        float2 warp = float2(
            sin(q.y + TIME * 0.55) + 0.6 * sin(q.y * 2.3 - TIME * 0.37),
            cos(q.x + TIME * 0.48) + 0.6 * cos(q.x * 2.1 + TIME * 0.31));
        uvOff += warp * LIQUID * pxToUv;
    }
    float2 maxOff = uv_scale * 0.12;
    uvOff = clamp(uvOff, -maxOff, maxOff);

    float2 baseUv = uv_origin + winUv * uv_scale + uvOff;

    // ---- 色散：只在开了 chroma 时三通道分开，且限幅
    float3 B;
    /* 原来这里是 nrm*erUse*CHROMA*refScale*pxToUv：erUse 本身就是 edge² 的衰减，
     * 乘完只剩最外面一两个像素有位移，探针实测"色散 0 vs 6"只差 0.66/255 —— 等于没有。
     * 现在给一个底数 (0.18)，让整条边缘带都参与，幅度按 0.00035/单位换算：
     * 默认 6 → 边缘约 3~4px，拉满 12 → 约 7px，肉眼是一圈清楚的彩边。 */
    float2 cdir = clamp(nrm * (0.30 + 0.70 * erUse) * CHROMA * refScale * 0.00038,
                        -uv_scale * 0.02, uv_scale * 0.02);
    if (CHROMA > 0.001) {
        B.r = sampleGlass(baseUv + cdir, pxToUv).r;
        B.g = sampleGlass(baseUv, pxToUv).g;
        B.b = sampleGlass(baseUv - cdir, pxToUv).b;
    } else {
        B = sampleGlass(baseUv, pxToUv);
    }

    // ---- 色彩
    float lum = dot(B, float3(0.2126, 0.7152, 0.0722));
    /* 参考实现是 `saturation + fresR * sat_pop`（sat_pop 默认 1.4）；
     * 我们之前把这一项写死成 0.35 —— 边缘那圈饱和提升弱了 4 倍，玻璃边缘发灰。 */
    B = lerp(float3(lum, lum, lum), B, SATURATION + fresR * SAT_POP);
    B = (B - 0.5) * CONTRAST + 0.5 + BRIGHTNESS;
    B = max(B, 0.0);

    // ---- 染色 + 亮度自适应
    float bgLum = dot(B, float3(0.2126, 0.7152, 0.0722));
    float ad    = ADAPT * smoothstep(ADAPT_TH - ADAPT_W, ADAPT_TH + ADAPT_W, bgLum);
    float opEff = saturate(tint.a + ad);
    float3 glass = lerp(B, tint.rgb, opEff);

    /* 参考实现的"方向渐变"：面板朝着光的那一侧整体提亮 5%（litfield）。
     * 单看很微弱，但和边缘光叠在一起，"光从哪来"才统一。 */
    float2 np0 = p / hs;
    float litfield = saturate(dot(np0, normalize(LIGHT_DIR)) * 0.5 + 0.5);
    glass += (litfield - 0.5) * 0.05;

    // ---- 颗粒
    float g = hash21(p + float2(TIME * 3.0, TIME * 2.0)) - 0.5;
    /* 0.3 → 1.4：旧系数下 GRAIN=0.012 只有 ±0.0018（0.5/255），
     * 等于给画面加了一层看不见的噪声。 */
    glass += g * GRAIN * 1.4;

    // ---- 边缘光：整套照参考实现（两盏灯 + 唇线 + 环境轮廓 + 面板主光方向）
    float2 np   = p / max(hs, float2(1.0, 1.0));
    float2 Ld1  = normalize(LIGHT_DIR);
    float2 Ld2  = normalize(float2(cos(radians(LIGHT2_DEG)), sin(radians(LIGHT2_DEG))));
    float  rimBand = saturate(1.0 - smoothstep(0.0, max(BORDER_W, 1.0) * 3.0, -d));

    /* dcov：两个光照方向上取覆盖最大者；bigf 是"面板够大才让方向门控生效"。
     * 参考实现注释里这两项就是为了"小面板不要被方向光切成两半"。 */
    float dcov = max(abs(dot(nrm, Ld1)), abs(dot(nrm, Ld2)));
    float bigf = smoothstep(25.0, 90.0, min(hs.x, hs.y));
    float pbf  = smoothstep(16.0, 70.0, max(hs.x, hs.y));

    /* 面板主光方向（参考 panel_rim_angle 默认 135°）：沿这个方向的边缘更亮，
     * 和"从左上来的一盏灯"完全不是一回事 —— 它给的是面板整体的朝向感。 */
    float2 BR   = float2(cos(radians(PANEL_DEG)), sin(radians(PANEL_DEG)));
    float  sP    = saturate(dot(np, BR));
    float  reach = pow(max(sP, 1e-4), max(0.2, 2.0 / max(PANEL_SPRD, 0.05)));
    reach = lerp(reach, smoothstep(0.0, 1.0, reach), saturate((PANEL_SMTH - 1.0) / 3.0));
    float  brShape = lerp(1.0, reach, pbf * saturate(dot(nrm, BR)));

    float rim = fresR * (LIP + BORDER_I * AMB_RIM) * lerp(1.0, dcov, bigf)
              + DirLight(Ld1, nrm, N3, np, fresR, rimBand, HIGHLIGHT)
              + DirLight(Ld2, nrm, N3, np, fresR, rimBand, HIGHLIGHT) * LIGHT2_AMT;

    glass += rim * lerp(1.0, brShape, rimBand);

    // ---- 内阴影（照参考实现：只乘 fresR，指数由前后向收束决定）
    float l1 = dot(nrm, Ld1);
    float f1 = pow(max(0.0,  l1), max(1.2, 2.0 / max(F_SPREAD, 0.2)));
    float b1 = pow(max(0.0, -l1), max(1.2, 2.0 / max(B_SPREAD, 0.2)));
    glass -= fresR * (1.0 - f1) * (1.0 - b1) * INNER_SH * EDGE_SH;

    // ---- 鼠标跟随高光（参考 `cursor_glow`，默认 0 = 关）
    float cdist = length(client - cursor.xy);
    float cspec = exp(-cdist * cdist / (CURSOR_SIZE * CURSOR_SIZE));
    glass += cspec * (0.07 + 0.13 * rimBand) * CURSOR_GLOW;

    /* ---- glow 谐波（参考实现最后那一小段）：沿面板角度的正弦调制。
     * 默认 weight=0 / bias=0 → gmul 恒为 1，画面不变；调起来才有"呼吸的轮廓光"。 */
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

pub fn compile(
    g: &Glass,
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
        if g.dev.CreateVertexShader(buf, None, Some(&mut sh)).is_err() {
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
            if g.dev.CreatePixelShader(buf, None, Some(&mut sh)).is_err() {
                return false;
            }
            *dst = sh;
        }
    }
    true
}
