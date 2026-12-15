// `ipglass` 的抓帧层（TD-10 第二步：从 `lib.rs` / `device.rs` 里搬出来的）。
//
// 这里只回答两个问题：
//   1. **这一拍有没有拿到新桌面**（`acquire`）—— 包括建/放复制会话、
//      `AcquireNextFrame` 的超时与 `ACCESS_LOST` 处理、按源格式重建桌面包；
//   2. **合成结果读回 CPU 了没有**（`readback`）—— 回读用的 staging 也归这里，
//      因为它是"从 GPU 往 CPU 拿像素"这条路的起点，和 `Presenter`（往屏幕送像素）
//      是相反的两半。
//
// 为什么单独一个文件：这一半的东西**全部挂在设备上**（复制会话、桌面包、staging），
// 设备一换代就必须整体重来；而"要不要重画""贴到哪"跟设备代次无关。
// 混在 `DeviceCtx` 里，"设备重建之后哪些东西要复位"就只能靠通读代码，
// 漏一样就是"重建了但画面还是坏的"。拆开之后本文件的 `reset()` 就是那张复位清单。

use windows::core::Interface;
use windows::Win32::Foundation::{POINT, RECT};
use windows::Win32::Graphics::Direct3D11::{
    ID3D11Texture2D, D3D11_CPU_ACCESS_READ, D3D11_MAPPED_SUBRESOURCE, D3D11_MAP_READ,
    D3D11_TEXTURE2D_DESC, D3D11_USAGE_STAGING,
};
use windows::Win32::Graphics::Dxgi::Common::{
    DXGI_FORMAT, DXGI_FORMAT_B8G8R8A8_UNORM, DXGI_FORMAT_UNKNOWN, DXGI_SAMPLE_DESC,
};
use windows::Win32::Graphics::Dxgi::{
    IDXGIDevice, IDXGIOutput1, IDXGIOutputDuplication, IDXGIResource, DXGI_OUTDUPL_FRAME_INFO,
};

use crate::{is_device_lost, CaptureOutcome, DeviceCtx, Diag, Target};

/// 一次 `acquire()` 的完整结果。
///
/// 为什么不直接返回 `CaptureOutcome`：抓帧这一趟会顺手产生三样**属于 `Glass`** 的
/// 跨代状态（输出旋转 / 最近一次设备丢失码 / 有没有真的拷到桌面图）。
/// 用返回值一次带出来，`Duplicator` 就不必认识 `Glass`、也不必持有一份 `&mut Glass`
/// —— 那样"拆开"就只是把代码挪了个位置，字段边界还是糊的。
pub(crate) struct AcquireReport {
    /// 这一拍抓到了什么（三分语义见 `CaptureOutcome`）。
    pub(crate) outcome: CaptureOutcome,
    /// 这一拍**新建**了复制会话时读到的输出旋转（1..4）；没建会话就是 `None`。
    pub(crate) rotation: Option<u32>,
    /// 这一拍问出来的设备丢失 HRESULT（`Glass::last_lost` 要留痕，不能被后面的 note 覆盖）。
    pub(crate) lost: Option<u32>,
    /// `desktop` 上是不是真的完成了一次 `CopyResource`。
    /// 只有它为真才允许把 `have_frame` 置起来 —— 否则上层会拿一张空纹理去合成。
    pub(crate) copied: bool,
}

impl AcquireReport {
    fn new() -> Self {
        Self {
            outcome: CaptureOutcome::Failed,
            rotation: None,
            lost: None,
            copied: false,
        }
    }
}

/// 桌面复制会话 + 它抓下来的图 + 回读用的 staging。
///
/// ★ 字段顺序 = 释放顺序（见 `Drop`）：复制会话 → 桌面包 → staging。
/// 这几样都持有 `ID3D11Device` 的引用，所以它们**必须**在设备换代之前放掉；
/// `Glass::rebuild_device` 里 `reset()` 排在 `dctx.rebuild()` 之前，原因写在那里。
pub(crate) struct Duplicator {
    /// 复制会话。它同时持有 device 与 output 的引用，释放顺序排在纹理之前。
    dupl: Option<IDXGIOutputDuplication>,
    /// 抓到的整屏（模糊链的源，也是合成时"圆角外露原图"的那一张）。
    pub(crate) desktop: Target,
    /// 合成结果的 CPU 可读副本（`readback` 用）。尺寸跟窗口走，不跟桌面走。
    staging: Option<ID3D11Texture2D>,
    /// 复制会话所在输出的桌面矩形（`compose` 算 uv 要用）。
    pub(crate) output_rect: RECT,
    /// 桌面复制源的格式（L2）。`desktop` 按它建，取帧时发现变化就重建。
    pub(crate) desktop_fmt: DXGI_FORMAT,
}

impl Duplicator {
    /// 空的一套：还没建过复制会话，也没有任何纹理。
    pub(crate) fn empty() -> Self {
        Self {
            dupl: None,
            desktop: Target::empty(),
            staging: None,
            output_rect: RECT::default(),
            desktop_fmt: DXGI_FORMAT_UNKNOWN,
        }
    }

    /// **整体复位**：把挂在旧设备上的东西全放掉，并把两个"几何/格式记忆"清零。
    ///
    /// 为什么 `output_rect` / `desktop_fmt` 也要清：它们以前住在 `DeviceCtx` 里，
    /// 设备重建时 `DeviceCtx::create` 会把它们重新初始化成"空"。搬到本类型之后，
    /// 如果只放纹理不清这两个：
    ///   · `output_rect` 残留 → 重建后第一帧拿**上一代输出**的矩形算 uv
    ///     （换了屏 / 改了分辨率时整块内容错位）；
    ///   · `desktop_fmt` 残留 → "格式变了要重建"漏判一次，
    ///     于是按旧格式建纹理、`CopyResource` 静默失败（HDR 切换后是整片品红）。
    ///
    /// 调用点：`Glass::rebuild_device`（设备换代）与 `Drop`（进程收尾）。
    pub(crate) fn reset(&mut self) {
        // 1) 系统侧对象先走：复制会话持有 device + output 的引用。
        self.dupl = None;
        // 2) 视图 → 纹理：`Target` 内部就是 tex / rtv / srv 三件套，整块换掉即可。
        self.desktop = Target::empty();
        self.staging = None;
        // 3) 与"这一代输出"绑定的记忆。
        self.output_rect = RECT::default();
        self.desktop_fmt = DXGI_FORMAT_UNKNOWN;
    }

    /// 只放掉复制会话，**不动**已经抓到的桌面包。
    ///
    /// 用在"面板收起"这条路上：DXGI 的会话即使不取帧，也会让系统保持"有人在抓屏"
    /// 的状态；同进程里还有鼠标钩子，用户收起面板后鼠标照样发飘，所以会话必须放掉。
    /// 但桌面包没必要跟着丢 —— 下次显示时 `acquire` 会把新帧拷进同一张纹理。
    pub(crate) fn drop_session(&mut self) {
        self.dupl = None;
    }

    /// 只放掉回读用的 staging（窗口尺寸变了才调）。
    pub(crate) fn drop_staging(&mut self) {
        self.staging = None;
    }

    /// 保证回读缓冲存在（尺寸 = 窗口尺寸）。
    ///
    /// 只在"没有"的时候建：staging 只在两条路上被丢掉（窗口尺寸变化 / 设备换代），
    /// 这两条路上 `final_tex` 也一定会重建，所以"存在"就意味着尺寸是对的。
    /// 这个不变量由 `Glass::ensure_final`（唯一调用点）保证 —— 它是在
    /// "`final_tex` 需要重建"的分支里调进来的。
    pub(crate) fn ensure_staging(&mut self, dctx: &DeviceCtx, w: u32, h: u32) {
        if self.staging.is_some() {
            return;
        }
        // staging：CPU 可读，用于回读到 GDI
        let desc = D3D11_TEXTURE2D_DESC {
            Width: w.max(1),
            Height: h.max(1),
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
            let _ = dctx.dev.CreateTexture2D(&desc, None, Some(&mut st));
        }
        self.staging = st;
    }

    /// 建复制会话。
    ///
    /// `Ok(rotation)` = 建好了，`rotation` 是输出旋转（1 = 恒等）；
    /// `Err(Some(code))` = 失败且**是设备丢失**（调用方要留痕）；
    /// `Err(None)` = 失败但设备是好的（锁屏 / 别的进程占着输出 …）。
    fn open_session(
        &mut self,
        dctx: &DeviceCtx,
        center: POINT,
        diag: &Diag,
    ) -> Result<u32, Option<u32>> {
        unsafe {
            let dxgi_dev: IDXGIDevice = match dctx.dev.cast() {
                Ok(d) => d,
                Err(_) => {
                    diag.note("device.cast<IDXGIDevice> failed");
                    return Err(None);
                }
            };
            let adapter = match dxgi_dev.GetAdapter() {
                Ok(a) => a,
                Err(_) => {
                    diag.note("GetAdapter failed");
                    return Err(None);
                }
            };
            /* L4（2026-12-03）：先把候选 output 全收齐，再按"是否包含窗口"排序逐个试。
             *
             * 以前是"边枚举边试、第一个失败就 return false" ——
             * 混合显卡笔记本上经常第一个 output 是独显直连的那块、`DuplicateOutput`
             * 直接 ACCESS_LOST，于是整个玻璃层永远黑着，而后面那块屏其实是好的。
             * 现在失败只记一条、继续试下一个；一个都不包含窗口时退回**第一个 output**
             * （窗口刚好跨屏、或者坐标一时不对，也比"什么都不做"好）。 */
            let (cx, cy) = (center.x, center.y);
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
                    r.left == p.1.left
                        && r.top == p.1.top
                        && r.right == p.1.right
                        && r.bottom == p.1.bottom
                });
                if !dup {
                    hits.push(p);
                }
            }

            let mut last_err: u32 = 0;
            for (out1, r) in hits {
                match out1.DuplicateOutput(&dctx.dev) {
                    Ok(d) => {
                        /* L1：记下输出旋转。1 = 恒等，2/3/4 = 90/180/270。
                         * 旋转屏上复制回来的帧是**未旋转**的，合成时要自己转回来
                         * （见 shaders.rs 的 rotUv）。拿不到 desc 就按恒等处理。 */
                        let dd = d.GetDesc();
                        let rotation = dd.Rotation.0 as u32;
                        if rotation != 1 {
                            diag.note(&format!("output rotation = {rotation}"));
                        }
                        self.dupl = Some(d);
                        self.output_rect = r;
                        return Ok(rotation);
                    }
                    Err(e) => {
                        last_err = e.code().0 as u32;
                    }
                }
            }
            if last_err != 0 {
                /* `DuplicateOutput` 在设备丢失之后必定失败 —— 这是设备丢失最早期、
                 * 也是最常见的报法（锁屏恢复 / 驱动升级之后的第一拍）。
                 * 记下原因，让"设备代次 + 最近一次丢失原因"能对得上。 */
                let lost = if is_device_lost(last_err) {
                    Some(last_err)
                } else {
                    None
                };
                diag.note(&format!(
                    "DuplicateOutput failed on all outputs: 0x{last_err:08X}"
                ));
                return Err(lost);
            }
            diag.note("no DXGI output contains the glass rect");
            Err(None)
        }
    }

    /// 抓一帧桌面。
    ///
    /// 返回三种结果（见 `CaptureOutcome`）——"没有新画面"与"抓不到桌面"必须分得开，
    /// 否则上层无法把后者报成失败（TD-09）。
    ///
    /// `dctx` 要 `&mut`：桌面包尺寸/格式变化时要顺带重建模糊金字塔（那在 `DeviceCtx` 里）。
    pub(crate) fn acquire(
        &mut self,
        dctx: &mut DeviceCtx,
        center: POINT,
        have_frame: bool,
        diag: &Diag,
    ) -> AcquireReport {
        let mut rep = AcquireReport::new();
        if self.dupl.is_none() {
            match self.open_session(dctx, center, diag) {
                Ok(rotation) => rep.rotation = Some(rotation),
                Err(lost) => {
                    rep.lost = lost;
                    rep.outcome = CaptureOutcome::Failed;
                    return rep;
                }
            }
        }
        unsafe {
            /* 不 `unwrap()`：`open_session` 成功时它一定是 `Some`，
             * 但这一层是 `extern "C"` 的 panic 兜底路径，能不用 panic 就不用 ——
             * 万一以后有人改了 `open_session` 的返回契约，代价不该是"整个进程没了"。 */
            let dupl = match self.dupl.clone() {
                Some(d) => d,
                None => {
                    rep.outcome = CaptureOutcome::Failed;
                    return rep;
                }
            };
            let mut info = DXGI_OUTDUPL_FRAME_INFO::default();
            let mut res: Option<IDXGIResource> = None;
            let first = !have_frame;
            let timeout = if have_frame { 0 } else { 250 };
            let hr = dupl.AcquireNextFrame(timeout, &mut info, &mut res);
            if let Err(e) = hr {
                let code = e.code().0 as u32;
                // WAIT_TIMEOUT(0x887A0027) = 这一拍没有新帧；ACCESS_LOST = 需要重建
                if code == 0x887A0027 {
                    rep.outcome = CaptureOutcome::Idle; // 这一拍没有新帧（正常）
                    return rep;
                }
                self.dupl = None;
                /* ★ TD-09：设备丢失在这里**必须留痕**。
                 * 以前只写一条 note 就返回 false，上层 `render_frame` 于是既不合成、
                 * 也没失败，最后 return 0（"成功"）—— 设备丢失就这么被吃掉，
                 * 日志里唯一一条线索还是会被下一拍的 note 覆盖掉的。 */
                if is_device_lost(code) {
                    rep.lost = Some(code);
                    diag.note(&format!(
                        "设备丢失：AcquireNextFrame 返回 0x{code:08X}（等下一拍重建设备）"
                    ));
                } else {
                    diag.note(&format!("AcquireNextFrame failed: 0x{code:08X}"));
                }
                rep.outcome = CaptureOutcome::Failed;
                return rep;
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
                rep.outcome = CaptureOutcome::Idle;
                return rep;
            }
            let res = match res {
                Some(r) => r,
                None => {
                    let _ = dupl.ReleaseFrame();
                    rep.outcome = CaptureOutcome::Failed;
                    return rep;
                }
            };
            let tex: ID3D11Texture2D = match res.cast() {
                Ok(t) => t,
                Err(_) => {
                    let _ = dupl.ReleaseFrame();
                    rep.outcome = CaptureOutcome::Failed;
                    return rep;
                }
            };
            let mut desc = D3D11_TEXTURE2D_DESC::default();
            tex.GetDesc(&mut desc);
            /* 桌面复制的源格式不一定是 B8G8R8A8（HDR 是 R16G16B16A16_FLOAT）。
             * 只在不常见时记一条 —— 现在目标按源格式建，不会再静默失败。 */
            if desc.Format != DXGI_FORMAT_B8G8R8A8_UNORM && self.desktop_fmt != desc.Format {
                diag.note(&format!(
                    "desktop dup format {} != B8G8R8A8 ({}x{})",
                    desc.Format.0, desc.Width, desc.Height
                ));
            }
            /* L2（2026-12-03）：格式不一致不再只是"记一条 note 然后继续用坏纹理"。
             *
             * 以前目标固定 B8G8R8A8，源是 R16G16B16A16_FLOAT（HDR 打开）时
             * `CopyResource` **静默失败**，desktop 里是未初始化显存 ——
             * 合成出来整片品红/灰板。现在按**源格式**建 desktop，
             * 由模糊链第一次采样时做格式转换（见 `DeviceCtx::make_target_fmt` 的注释）。
             * 只在格式真的变化时才重建。 */
            let need_rebuild = self.desktop.w != desc.Width
                || self.desktop.h != desc.Height
                || self.desktop.tex.is_none()
                || self.desktop_fmt != desc.Format;
            if need_rebuild {
                self.desktop_fmt = desc.Format;
                /* 先建成局部变量再赋值：`dctx.make_target_fmt(..)` 借的是 `dctx`，
                 * 直接写成 `self.desktop = dctx.make_target_fmt(..)` 是两次不同的借用，
                 * 这里分开写只是为了可读（一处赋值、一处建资源）。 */
                let desktop =
                    dctx.make_target_fmt(desc.Width, desc.Height, true, true, desc.Format);
                self.desktop = desktop;
                if let Some(rtv) = self.desktop.rtv.as_ref() {
                    dctx.ctx.ClearRenderTargetView(rtv, &[0.5f32, 0.5, 0.5, 1.0]);
                }
                /* 金字塔的尺寸只能从桌面包来，而桌面包在本类型里 ——
                 * 所以尺寸由这里读、资源由 `DeviceCtx` 建（见那里的 `ensure_chain`）。 */
                let (dw, dh) = (self.desktop.w, self.desktop.h);
                dctx.ensure_chain(dw, dh);
            }
            if let Some(dst) = &self.desktop.tex {
                dctx.ctx.CopyResource(dst, &tex);
                rep.copied = true;
            }
            let _ = dupl.ReleaseFrame();
        }
        rep.outcome = CaptureOutcome::Frame;
        rep
    }

    /// 把合成结果回读到紧凑的 BGRA 缓冲（present 的第一步）。
    ///
    /// `Ok(())` = 读到了；`Err(None)` = 这一拍读不到（不是设备问题）；
    /// `Err(Some(code))` = 读不到**且**设备已经没了，`code` 是
    /// `GetDeviceRemovedReason` 的原始 HRESULT。
    ///
    /// 为什么"设备丢失"要在这里问一次：`Map` 是少数**会**返回失败的 D3D 调用之一
    /// （其余如 `CopyResource` / `Draw` 在设备丢失后是静默 no-op），所以这里是
    /// 设备丢失最好抓的一个现场。但"Map 失败"本身不够 —— 内存不足也会失败，
    /// 所以还要 `GetDeviceRemovedReason` 把原因问出来，交回 `Glass` 留痕
    /// （`last_lost` 与 note 是跨代状态，不属于"这一代抓帧资源"）。
    pub(crate) fn readback(
        &mut self,
        dctx: &DeviceCtx,
        final_tex: &ID3D11Texture2D,
        w: usize,
        h: usize,
        out: &mut Vec<u8>,
    ) -> Result<(), Option<u32>> {
        /* F07：不再 `self.staging.clone()`（每帧一次 COM AddRef/Release）——
         * `readback` 是 `&mut self`，只读借用 `self.staging` 与 `out` 无冲突。 */
        let Some(staging) = self.staging.as_ref() else {
            return Err(None);
        };
        let row_bytes = w * 4;
        if out.len() != row_bytes * h {
            out.resize(row_bytes * h, 0);
        }
        unsafe {
            dctx.ctx.CopyResource(staging, final_tex);
            let mut mapped = D3D11_MAPPED_SUBRESOURCE::default();
            if dctx
                .ctx
                .Map(staging, 0, D3D11_MAP_READ, 0, Some(&mut mapped))
                .is_err()
            {
                return Err(dctx.device_lost_reason());
            }
            /* 逐行拷到紧凑缓冲：mapped.RowPitch 通常按 256 字节对齐
             * （700×4=2800 → 2816），整块连续喂给 GDI 会逐行漂移，
             * 屏幕上就是一道斜线接缝。 */
            let src_base = mapped.pData as *const u8;
            let pitch = mapped.RowPitch as usize;
            for y in 0..h {
                let src = src_base.add(y * pitch);
                let dst = out.as_mut_ptr().add(y * row_bytes);
                std::ptr::copy_nonoverlapping(src, dst, row_bytes);
            }
            dctx.ctx.Unmap(staging, 0);
        }
        Ok(())
    }
}

/// 释放顺序：复制会话 → 桌面包 → staging。
///
/// 这条顺序原来由 `DeviceCtx::Drop` 一处保证（那时这些字段住在 `DeviceCtx` 里）。
/// 拆出来之后必须在本类型里重新保证一次：顺序错了不会当场崩，但会话或视图
/// 还攥着 device 的引用时，`Glass::rebuild_device` 里换掉的那一代 device
/// 就不会真正释放（显存泄漏，重建几次就爆）。
impl Drop for Duplicator {
    fn drop(&mut self) {
        self.reset();
    }
}

// ---------- 单元测试（纯状态机，不需要 GPU、不建窗口） ----------

#[cfg(test)]
mod tests {
    use super::*;

    /// `reset()` 的复位清单自证。
    ///
    /// 为什么值得写：`Glass::rebuild_device` 之后"画面还是坏的"几乎全部来自
    /// 这里漏清一项 —— `output_rect` 残留会让 uv 按上一代输出算（换屏/改分辨率就错位），
    /// `desktop_fmt` 残留会让"格式变了要重建"漏判一次（HDR 切换后 `CopyResource`
    /// 静默失败），纹理残留则会让旧 device 被引用吊着不释放。
    #[test]
    fn reset_clears_every_piece_of_capture_state() {
        let mut d = Duplicator::empty();
        d.desktop_fmt = DXGI_FORMAT_B8G8R8A8_UNORM;
        d.output_rect = RECT { left: 10, top: 20, right: 30, bottom: 40 };
        d.desktop = Target { tex: None, rtv: None, srv: None, w: 1920, h: 1080 };

        d.reset();

        assert!(d.dupl.is_none(), "复制会话必须放掉");
        assert!(d.desktop.tex.is_none() && d.desktop.w == 0, "桌面包必须放掉");
        assert!(d.staging.is_none(), "回读缓冲必须放掉");
        assert_eq!(
            (d.output_rect.left, d.output_rect.top, d.output_rect.right, d.output_rect.bottom),
            (0, 0, 0, 0),
            "输出矩形必须归零（否则重建后 uv 按上一代输出算）"
        );
        assert_eq!(d.desktop_fmt, DXGI_FORMAT_UNKNOWN, "格式记忆必须清零");
    }

    /// 两条"外科手术"路径不能顺手清掉别的东西。
    ///
    /// `drop_session` 用在面板收起：会话必须放（否则系统一直认为有人在抓屏，
    /// 鼠标跟着发飘），但已经抓到的桌面包没必要丢。
    #[test]
    fn drop_session_and_staging_keep_the_captured_desktop() {
        let mut d = Duplicator::empty();
        d.desktop = Target { tex: None, rtv: None, srv: None, w: 1920, h: 1080 };
        d.output_rect = RECT { left: 0, top: 0, right: 1920, bottom: 1080 };

        d.drop_session();
        assert!(d.dupl.is_none());
        assert_eq!(d.desktop.w, 1920, "收起面板不该把已经抓到的桌面图丢掉");
        assert_eq!(d.output_rect.right, 1920);

        d.drop_staging();
        assert!(d.staging.is_none());
        assert_eq!(d.desktop.w, 1920);
    }
}
