// `ipglass` 的设备层（TD-10 第一步：从 `lib.rs` 整体搬出来的）。
//
// 这里只有**一代** D3D11 设备以及挂在它上面的全部资源。为什么它值得单独一个文件：
// `D3D11CreateDevice` 全文件只有一处，`dev` 之后再也不重新赋值 —— 也就是说
// "换设备"这件事如果不在一个地方成套地做，就一定会漏掉某个子对象。
// 设备被系统回收（驱动升级 / 休眠唤醒 / TDR / 切独显集显 / 远程桌面接管）之后，
// 每一次合成都失败，面板就**永久**没有背景（薄/常规/厚三档看起来一模一样），
// 重开程序才好。把整代资源收进一个结构体，`rebuild()` 才能一次性换掉它们。
//
// ★ 字段顺序 = 释放顺序（见本文件的 `Drop`）：资源 → `ctx` → `dev`。
// 这一条是硬要求，`Drop` 里写了为什么。

use windows::Win32::Foundation::HMODULE;
use windows::Win32::Graphics::Direct3D::{D3D_DRIVER_TYPE_HARDWARE, D3D_FEATURE_LEVEL_11_0};
use windows::Win32::Graphics::Direct3D11::*;
use windows::Win32::Graphics::Direct3D11::D3D11_SDK_VERSION;
use windows::Win32::Graphics::Dxgi::Common::{
    DXGI_FORMAT, DXGI_FORMAT_B8G8R8A8_UNORM, DXGI_SAMPLE_DESC,
};

use crate::{shaders, ComposeParams, DeviceError, Target, DOWN_LEVELS, UP_LEVELS};

/// 一代 D3D11 设备 + 挂在它上面的**全部**资源。
///
/// ★ 为什么要把这一大块从 `Glass` 里拆出来（TD-09）：
/// 拆出来之后 `rebuild()` 能把整代资源一次性换掉，而 `Glass` 里与设备无关的东西
/// （窗口坐标、材质参数、回读缓冲、诊断信息）原样留着。
///
/// ★ TD-10 的边界：**"换设备必须重来"的留给本类型；"换设备才需要重来一次"的
/// 交给 `Duplicator`**。抓桌面那一侧（复制会话 / 桌面包 / 回读 staging /
/// 输出矩形 / 源格式）已经搬走；模糊金字塔（`down` / `up` / `blurred` / `soft`）
/// 留在本类型 —— 它是**设备侧的派生资源**，建它只用 `dev`，尺寸由调用方给，
/// 放在 `Duplicator` 里反而要为了"建一张纹理"去借两个对象。
///
/// ★ 字段顺序 = 释放顺序（见 `Drop`）：资源 → `ctx` → `dev`。
///
/// ★ TD-10：结构体整体从 `lib.rs` 搬进本文件，**字段一个都没动、一枚都没重排**。
/// 上一次尝试"边搬边重新划分字段"直接留了 46 个编译错误 —— 一个结构体的字段
/// 一旦被两个模块同时当成"自己的一部分"引用，所有字段访问都会变成"未定义字段"。
/// 所以这一步只搬不改：先让 `DeviceCtx` 自己成为一个能编译的整体，
/// 后续要挪字段（`desktop` / `dupl` / `staging` …）再单独一步一步做。
pub(crate) struct DeviceCtx {
    /* ── 挂在设备上的资源（先放） ── */
    pub(crate) down: Vec<Target>,    // 降采样链
    pub(crate) up: Vec<Target>,      // 升采样链
    pub(crate) blurred: Target,      // 模糊结果（重糊那一档，对应参考的 heavy_）
    pub(crate) soft: Target,         // 轻糊那一档（对应参考的 soft_）：原图采一次 8 邻域
    pub(crate) final_tex: Target,    // 合成结果（窗口大小）
    pub(crate) vs_full: Option<ID3D11VertexShader>,
    pub(crate) ps_down: Option<ID3D11PixelShader>,
    pub(crate) ps_up: Option<ID3D11PixelShader>,
    pub(crate) ps_compose: Option<ID3D11PixelShader>,
    pub(crate) cb: Option<ID3D11Buffer>,
    /// 模糊强度（spread）用的小常量缓冲，down/up 两个着色器都读它。
    pub(crate) cb_blur: Option<ID3D11Buffer>,
    pub(crate) sampler: Option<ID3D11SamplerState>,
    pub(crate) raster: Option<ID3D11RasterizerState>,
    pub(crate) blend_none: Option<ID3D11BlendState>,
    pub(crate) depth_off: Option<ID3D11DepthStencilState>,
    /// 设备代次：每 `create` / `rebuild` 各 +1（`ipglass_device_generation` 导出它）。
    pub(crate) generation: u32,

    /* ── 上下文与设备（**最后**放：`Drop` 之后字段按声明顺序析构，ctx 必须早于 dev） ── */
    pub(crate) ctx: ID3D11DeviceContext,
    pub(crate) dev: ID3D11Device,
}

impl DeviceCtx {
    /// 建一代新的设备 + 上下文 + 着色器 + 固定管线状态。
    ///
    /// `generation` 由调用方给：初次创建传 1，`rebuild()` 传上一代 +1。
    /// 返回 `Err` 时**没有**任何东西被创建出来（调用方手里的旧一代仍然有效）。
    pub(crate) fn create(generation: u32) -> Result<Self, DeviceError> {
        let mut dev: Option<ID3D11Device> = None;
        let mut ctx: Option<ID3D11DeviceContext> = None;
        let mut fl = D3D_FEATURE_LEVEL_11_0;
        let hr = unsafe {
            D3D11CreateDevice(
                None,
                D3D_DRIVER_TYPE_HARDWARE,
                HMODULE::default(),
                D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                Some(&[D3D_FEATURE_LEVEL_11_0]),
                D3D11_SDK_VERSION,
                Some(&mut dev),
                Some(&mut fl),
                Some(&mut ctx),
            )
        };
        if let Err(e) = hr {
            return Err(DeviceError::from_win("D3D11CreateDevice", &e));
        }
        let dev = match dev {
            Some(d) => d,
            None => return Err(DeviceError::stage("D3D11CreateDevice: device 为空")),
        };
        let ctx = match ctx {
            Some(c) => c,
            None => return Err(DeviceError::stage("D3D11CreateDevice: context 为空")),
        };
        let _ = fl;
        let mut s = Self {
            down: Vec::new(),
            up: Vec::new(),
            blurred: Target::empty(),
            soft: Target::empty(),
            final_tex: Target::empty(),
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
            generation,
            ctx,
            dev,
        };
        s.compile_shaders()?;
        Ok(s)
    }

    /// 换一代设备上下文：**先建好新一代，再换掉旧的**。
    ///
    /// 顺序是有意的。新一代建起来之前不碰旧一代，于是：
    ///   · 建失败（驱动彻底掉了、连 WARP 都没起来）时旧的那一代原样留着，
    ///     调用方拿到 `Err`，可以把它当成"这一帧失败"，而不是手里连设备都没有；
    ///   · 建成功时赋值语句 `*self = next` 才会析构旧一代，析构顺序见 `Drop`。
    ///
    /// 注意新建的这一代里模糊链 / `final_tex` 都是空的（`Target::empty()`）——
    /// 它们由懒建逻辑（`Glass::ensure_final` / `Duplicator::acquire` 里的 `need_rebuild`）
    /// 在随后一帧里自然补回来，**不需要在这里重复一遍建资源的代码**。
    /// 唯一需要注意的是 `rebuild()` 的调用方必须先放掉 `Duplicator` 里的桌面包 ——
    /// 那些纹理还攥着旧 device 的引用，见 `Glass::rebuild_device`。
    pub(crate) fn rebuild(&mut self) -> Result<(), DeviceError> {
        let next_gen = self.generation.saturating_add(1);
        let next = Self::create(next_gen)?;
        *self = next;
        Ok(())
    }

    /// 设备是不是已经没了。`Some(code)` = 没了，`code` 是 `GetDeviceRemovedReason` 的原始 HRESULT。
    ///
    /// ★ 为什么不靠"某次调用返回失败"来判断：D3D11 在设备丢失之后**大部分调用是静默
    /// no-op**（`Draw` 什么都不画、`CopyResource` 什么都不拷，都不返回错误）。
    /// 这正是本缺陷"日志一片安静"的来源。`GetDeviceRemovedReason` 是唯一权威的问法。
    pub(crate) fn device_lost_reason(&self) -> Option<u32> {
        match unsafe { self.dev.GetDeviceRemovedReason() } {
            // S_OK = 设备健康（这是正常路径）。
            Ok(()) => None,
            /* 任何非 0 的失败码都意味着这一代设备不可再用（MSDN：这个 API 只在设备
             * 出问题时才返回失败）。不按 `is_device_lost` 过滤 —— 过滤掉的那些码
             * 会变成"永远不重建"，也就是回到本缺陷的原始行为。 */
            Err(e) => {
                let code = e.code().0 as u32;
                if code == 0 { None } else { Some(code) }
            }
        }
    }

    /// 让 immediate context 松手：不再持有任何 RTV / SRV / 着色器 / 常量缓冲的引用。
    ///
    /// 抽成方法是因为它有两个调用点，而**顺序**在两个调用点里都必须排在最前面：
    /// 本类型的 `Drop`（自己这一代收尾）和 `Glass::drop`（三个对象一起收尾）。
    pub(crate) fn unbind(&self) {
        unsafe {
            self.ctx.ClearState();
            self.ctx.Flush();
        }
    }

    /// 放掉着色器 / 常量缓冲 / 采样器 / 光栅化·混合·深度状态。
    ///
    /// 同样是"顺序由调用方保证"的一步：它必须排在纹理之后 —— 视图先死，纹理才真正释放。
    pub(crate) fn release_pipeline(&mut self) {
        self.vs_full = None;
        self.ps_down = None;
        self.ps_up = None;
        self.ps_compose = None;
        self.cb = None;
        self.cb_blur = None;
        self.sampler = None;
        self.raster = None;
        self.blend_none = None;
        self.depth_off = None;
    }

    /// 编译 4 个着色器 + 建常量缓冲 / 采样器 / 光栅化·混合·深度状态。
    ///
    /// 抽到 `DeviceCtx` 里的原因很直接：**这些东西全都是设备的子对象**，
    /// 换设备就必须全部重来一遍。以前它挂在 `Glass` 上、只在 `ipglass_create` 里调过一次。
    fn compile_shaders(&mut self) -> Result<(), DeviceError> {
        unsafe {
            let (mut vs, mut psd, mut psu, mut psc) = (None, None, None, None);
            if !shaders::compile(&self.dev, &mut vs, &mut psd, &mut psu, &mut psc) {
                return Err(DeviceError::stage("shader compile"));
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
            if let Err(e) = self.dev.CreateBuffer(&cb_desc, None, Some(&mut cb)) {
                return Err(DeviceError::from_win("CreateBuffer(constant)", &e));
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
        Ok(())
    }

    pub(crate) fn make_target(&self, w: u32, h: u32, want_rtv: bool, want_srv: bool) -> Target {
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
    pub(crate) fn make_target_fmt(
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

    /// 按桌面尺寸重建模糊金字塔。
    ///
    /// `dw` / `dh` 由调用方给（就是桌面包的宽高）：金字塔是**桌面包的派生资源**，
    /// 但桌面包本身归 `Duplicator`（抓帧那一侧），所以这里只收尺寸、不持图。
    pub(crate) fn ensure_chain(&mut self, dw: u32, dh: u32) {
        // 降采样链：每次减半，最短边不小于 8；升采样链回到 desktop 尺寸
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
}

/// ★ 释放顺序是**硬要求**，不能只靠字段声明顺序碰运气（虽然这里也留了兜底）。
///
/// D3D11 的规矩：视图（RTV / SRV）必须先解绑，否则 immediate context 还攥着对纹理的引用；
/// 释放时的正确顺序是：
///   1. 解绑视图 / 着色器 / 常量缓冲；
///   2. 放"系统那侧"的对象（桌面复制会话 —— 它同时持有 device 与 output 的引用）；
///   3. 放纹理与它们的视图；
///   4. 放 immediate context；
///   5. 最后放 device。
///
/// 顺序错了不会当场崩，但在"重建"这条路上会留下野引用：轻则重建后第一帧又
/// `DEVICE_REMOVED`，重则某一代 device 永远不真正释放（显存泄漏，重建几次就爆）。
///
/// ★ TD-10：第 2 步（复制会话）与桌面包已经搬进 `Duplicator`，完整顺序现在
/// **跨两个对象**，由 `Glass::drop` 显式串起来（靠字段声明顺序只能保证
/// "整体先于整体"，保证不了"context 解绑必须早于纹理释放"）。
impl Drop for DeviceCtx {
    fn drop(&mut self) {
        // 1) 解绑：context 不再持有任何 RTV / SRV / 着色器 / 常量缓冲的引用。
        self.unbind();
        /* 2)+3) 复制会话与桌面包**已经不在这里**（`Duplicator`）：
         * 完整的跨对象顺序由 `Glass::drop` 串起来，见那里的注释。 */
        self.down.clear();
        self.up.clear();
        self.blurred = Target::empty();
        self.soft = Target::empty();
        self.final_tex = Target::empty();
        // 4) 着色器 / 常量缓冲 / 采样器 / 光栅化·混合·深度状态。
        self.release_pipeline();
        /* 5) `ctx` / `dev` 没有 `Option` 包着，这里拿不走 —— 交给字段声明顺序：
         * `ctx` 声明在 `dev` 之前，所以一定先于 `dev` 析构。 */
    }
}
