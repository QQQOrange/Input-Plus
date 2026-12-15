// `ipglass` 的上屏层（TD-10 第三步：从 `lib.rs` 里搬出来的）。
//
// 这里只干一件事：把合成好的 BGRA 像素真正贴到那个分层窗口上，并且**尽量少贴**。
// 它跟 D3D 设备没有关系 —— `LayeredSurface` 是 GDI 对象（内存 DC + DIB 段），
// 像素是 `Duplicator::readback` 从 GPU 拷下来的普通内存。于是有两条直接后果：
//   1. 设备重建时**不许**重建它（在本就丢失设备的那一拍重建 GDI 面，面板会黑一下）；
//   2. 它可以脱离 GPU 被测试（见文件末尾两个测试）。
//
// 为什么"磨砂合成"没有跟着搬进来：合成要用 `DeviceCtx` 的着色器与常量缓冲、
// 又要读 `Duplicator` 的纹理，把它塞进 `Presenter` 会让 `Presenter` 同时依赖
// 两个对象，比现在留在 `Glass` 上更耦合。`Presenter` 的输入只有一个
// "一帧紧凑 BGRA"，边界才立得住。

use windows::Win32::Foundation::{COLORREF, HANDLE, HWND, POINT, SIZE};
use windows::Win32::Graphics::Gdi::{
    CreateCompatibleDC, CreateDIBSection, DeleteDC, DeleteObject, GdiFlush, GetDC, ReleaseDC,
    SelectObject, BITMAPINFO, BITMAPINFOHEADER, BI_RGB, BLENDFUNCTION, DIB_RGB_COLORS, HBITMAP,
    HDC, HGDIOBJ,
};
/* `UpdateLayeredWindow` / `ULW_ALPHA` 在 `UI::WindowsAndMessaging` 里（不在 Gdi）——
 * 原来 lib.rs 是靠通配导入混进来的，拆成模块之后必须写清楚。
 * 这也正好说明"上屏"这件事跨了 Gdi 与 User32 两套 API。 */
use windows::Win32::UI::WindowsAndMessaging::{UpdateLayeredWindow, ULW_ALPHA};

/* 投影边距**必须**与 `lib.rs` 里那一份是同一个数：窗口坐标 = 面板坐标 - 这个边距，
 * 贴图时也要按它反推屏幕位置。所以这里不复制常量、直接引用 —— 两份常量迟早会分叉，
 * 分叉的症状是"玻璃整体偏了 64px"，而且只在某一条路径上偏（最难查的那一类）。 */
use crate::{Diag, SHADOW_PAD};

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

/// 上屏器：分层窗口的 GDI 面 + "上一帧贴出去的内容"。
///
/// `last_blit` 存在的理由（2026-12-02 现场）：ULW 每调一次，DWM 就要把这块区域
/// 重新合成一遍；Qbar 是分层窗口、玻璃还是置顶的，鼠标正好压在这块上时，
/// 用户看到的就是"光标慢半拍、不跟手"。背景静止时 blob 完全相同，
/// 1.5 MB 的 memcmp 比一次 ULW 便宜两个数量级。
pub(crate) struct Presenter {
    layered: LayeredSurface,
    /// 上一帧真正贴出去的内容（去重基准）。与 `Glass::blit` 组成一对双缓冲，**轮换**使用：
    /// 贴成功一帧后两者交换（`swap`），下一次 readback 直接写进换回来的那块（不分配、不拷贝）。
    last_blit: Vec<u8>,
    /// 当前帧在哪一块：true = 在 `last_blit`（刚贴完、已 swap），false = 在调用方的 `frame`（= `Glass::blit`）。
    /// 读侧（`ipglass_debug_pixel` / 导出）统一走 `current(&frame)`，**不允许**再假设 `gl.blit` 一定是当前帧。
    current_is_last: bool,
    /// 缓存的屏 DC（`GetDC(None)`）。ULW 只需要一个 hdcDst 做调色板匹配，每帧取还纯属浪费。
    screen_dc: Option<HDC>,
}

/// 去重判据：画面和上一帧是否完全一致（与旧实现 `len == len && ==` 等价）。
pub(crate) fn frame_unchanged(prev: &[u8], cur: &[u8]) -> bool {
    prev.len() == cur.len() && prev == cur
}

impl Presenter {
    /// 空的上屏器：还没有 GDI 面，也没有"上一帧"。
    pub(crate) fn empty() -> Self {
        Self {
            layered: LayeredSurface::empty(),
            last_blit: Vec::new(),
            current_is_last: false,
            screen_dc: None,
        }
    }

    /// 丢弃缓存的屏 DC（失败/重置/重建时调用；下一次 blit 会重新取）。
    pub(crate) fn invalidate_screen_dc(&mut self) {
        if let Some(dc) = self.screen_dc.take() {
            unsafe {
                let _ = ReleaseDC(None, dc);
            }
        }
    }

    /// 读侧唯一入口：返回"最近一次贴图/回读后的当前帧"。
    /// `current_is_last` 的写入点共四处：命中 → false、成功 swap → true、失败/reset → false、
    /// `invalidate_current()`（`blit.clear()` 之后）→ false。
    pub(crate) fn current<'a>(&'a self, frame: &'a Vec<u8>) -> &'a [u8] {
        if self.current_is_last {
            &self.last_blit
        } else {
            frame
        }
    }

    /// F07（第二轮）：只把"当前帧归属"拨回调用方的 `frame` 一侧，**不动任何帧数据、不碰 GDI 面**。
    ///
    /// 用途：`set_rect` 尺寸变化 / `set_material` 的 dpi 变化把 `Glass::blit` 清空之后。
    /// 那两处 `current_is_last` 还是上一帧留下的 true —— 读侧（调试像素 / 导出）会去读
    /// `last_blit` 里的**旧帧**，而调用方手里 `blit` 已经是空缓冲。这里只改归属位；
    /// 不用 `reset()`（那是设备重建/收起用的，会清 `last_blit`、丢屏 DC，这里不需要）。
    pub(crate) fn invalidate_current(&mut self) {
        self.current_is_last = false;
    }

    /// **设备重建后复位**：只忘掉"上一帧贴出去的内容"。
    ///
    /// 为什么 `last_blit` 必须清：不清的话"新画面 == 旧画面"这个判断会把重建后
    /// 第一次 `UpdateLayeredWindow` 整个省掉，窗口就停在**上一个驱动**留下的旧内容上
    /// （DWM 不会主动重画它）—— 症状是"设备已经重建好了，画面还是坏的"。
    ///
    /// 为什么 `layered` **不能**动：它是 GDI 对象、与设备无关；在这里重建它
    /// 等于在设备丢失那一刻先删掉内存 DC 再建一张 —— 面板会黑一下，
    /// 而这一步对本帧没有任何好处（DIB 里的像素马上就会被新的一帧覆盖）。
    ///
    /// 同一个方法也用在"面板收起"那条路上（`ipglass_set_visible(false)`）：
    /// 那里要的同样是"忘掉上一帧"，否则下次显示会拿上一轮的旧画面去比"有没有变化"。
    pub(crate) fn reset(&mut self) {
        self.last_blit.clear();
        self.current_is_last = false;   // 读侧回到"当前帧在 frame(= Glass::blit)"分支
        self.invalidate_screen_dc();
    }

    /// 贴一帧。`frame` 是"紧凑 BGRA（w*4 行宽）"的工作缓冲，**所有权交换**：
    /// 返回后 `frame` 里装的是上一帧贴出去的旧缓冲（下次回读直接写它，不重新分配）。
    /// 返回 `false` = 这一帧没能贴上去（调用方按 `-3` 报失败）。
    pub(crate) fn blit(
        &mut self,
        hwnd: HWND,
        x: i32,
        y: i32,
        w: u32,
        h: u32,
        frame: &mut Vec<u8>,
        diag: &Diag,
    ) -> bool {
        /* ★ 画面和上一帧一模一样时**不要**再调 UpdateLayeredWindow（见类型上的注释）。
         * F07：命中时当前帧归到调用方的 frame 侧（两块字节相等，读侧走哪块都对）。 */
        if frame_unchanged(&self.last_blit, frame) {
            self.current_is_last = false;
            return true;
        }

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
        if !self.ensure_layered(w, h, diag) {
            self.current_is_last = false;   // 没有 swap → 当前帧仍在 frame
            return false;
        }
        if !self.write_dib_frame(frame, w, h, diag) {
            self.current_is_last = false;
            return false;
        }

        unsafe {
            let src_dc = match self.layered.dc {
                Some(d) => d,
                None => {
                    self.current_is_last = false;
                    return false;
                }
            };
            let pt_dst = POINT { x: x - SHADOW_PAD, y: y - SHADOW_PAD };
            let size = SIZE { cx: w as i32, cy: h as i32 };
            let pt_src = POINT { x: 0, y: 0 };
            let blend = BLENDFUNCTION {
                BlendOp: 0,          // AC_SRC_OVER
                BlendFlags: 0,
                SourceConstantAlpha: 255,
                AlphaFormat: 1,      // AC_SRC_ALPHA：源像素已预乘
            };
            /* F07：缓存屏 DC（ULW 只拿它做调色板匹配）。失败/重置会丢掉缓存、下次重取。 */
            let screen = match self.screen_dc {
                Some(dc) if !dc.is_invalid() => dc,
                _ => {
                    let dc = GetDC(None);
                    if dc.is_invalid() {
                        diag.note("GetDC(screen) 失败");
                        self.current_is_last = false;
                        return false;
                    }
                    self.screen_dc = Some(dc);
                    dc
                }
            };
            let lay = UpdateLayeredWindow(
                hwnd,
                Some(screen),
                Some(&pt_dst),
                Some(&size),
                Some(src_dc),
                Some(&pt_src),
                COLORREF(0),
                Some(&blend),
                ULW_ALPHA,
            );
            if let Err(e) = lay {
                /* 把错误码留下来：ULW 失败时窗口是"有 WS_EX_LAYERED 但没有有效表面"，
                 * DWM 会把它显示成一片品红 —— 极易被误判成"着色器算错了"。 */
                diag.note(&format!(
                    "UpdateLayeredWindow failed: 0x{:08X}",
                    e.code().0 as u32
                ));
                self.invalidate_screen_dc();    // 失败：丢缓存 DC（可能换了桌面/会话），下次重取
                self.current_is_last = false;   // 没有 swap → 当前帧仍在 frame
                return false;
            }
        }
        std::mem::swap(&mut self.last_blit, frame);   // 零拷贝：刚贴出去的那份成为 last_blit
        self.current_is_last = true;                  // 当前帧此刻在 last_blit
        true
    }

    /// 把一帧紧凑 BGRA 倒行写进 DIB 并刷 GDI 批处理（F07：读调用方的 frame，不再读 last_blit）。
    /// 返回 `false` = 写不进去（调用方按 `-3` 报失败）。
    fn write_dib_frame(&self, blit: &[u8], w: u32, h: u32, diag: &Diag) -> bool {
        let row_bytes = w as usize * 4;
        let rows = h as usize;
        unsafe {
            /* DIB 是 **bottom-up**（biHeight 为正），所以这里要逐行倒着写。
             *
             * 为什么不用 top-down（负 biHeight）：`UpdateLayeredWindow` 在部分
             * Windows 版本 / 驱动组合下对 top-down DIB 的处理是错的 ——
             * 实测 DIB 里明明是浅灰蓝（回读中心像素 0xFFC4C6CE），屏幕上却是一整片
             * 品红 #FF00FF（DWM 表示"这个表面没有有效内容"的经典颜色）。
             * bottom-up 是 MSDN 示例的写法，踩坑少。 */
            let dst = self.layered.bits as *mut u8;
            if dst.is_null() {
                diag.note("分层缓冲为空");
                return false;
            }
            for y in 0..rows {
                std::ptr::copy_nonoverlapping(
                    blit.as_ptr().add(y * row_bytes),
                    dst.add((rows - 1 - y) * row_bytes),
                    row_bytes,
                );
            }
            /* 把 GDI 的批处理刷出去再交给 UpdateLayeredWindow：
             * 这一步在部分驱动上是必需的（否则 ULW 读到的还是上一批的旧表面）。 */
            let _ = GdiFlush();
        }
        true
    }

    /// 保证分层窗口的 GDI 面尺寸正确（尺寸变了才重建）。
    ///
    /// DIB 用 **bottom-up**（biHeight 为正），与 `blit` 里的逐行倒写是一对 ——
    /// 两处必须同时改，只改一处就是"画面上下颠倒"或"逐行漂移"。
    fn ensure_layered(&mut self, w: u32, h: u32, diag: &Diag) -> bool {
        if self.layered.dc.is_some() && self.layered.w == w && self.layered.h == h {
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
                diag.note("CreateCompatibleDC 失败");
                return false;
            }
            let bmi = BITMAPINFO {
                bmiHeader: BITMAPINFOHEADER {
                    biSize: std::mem::size_of::<BITMAPINFOHEADER>() as u32,
                    biWidth: w as i32,
                    biHeight: h as i32, // bottom-up（见 blit 里的说明）
                    biPlanes: 1,
                    biBitCount: 32,
                    biCompression: BI_RGB.0,
                    ..Default::default()
                },
                ..Default::default()
            };
            let mut bits: *mut core::ffi::c_void = std::ptr::null_mut();
            let bmp = match CreateDIBSection(
                Some(dc),
                &bmi,
                DIB_RGB_COLORS,
                &mut bits,
                Some(HANDLE::default()),
                0,
            ) {
                Ok(b) => b,
                Err(_) => {
                    let _ = DeleteDC(dc);
                    diag.note("CreateDIBSection 失败");
                    return false;
                }
            };
            let old = SelectObject(dc, bmp.into());
            self.layered = LayeredSurface {
                dc: Some(dc),
                bitmap: Some(bmp),
                old: Some(old),
                bits,
                w,
                h,
            };
            true
        }
    }
}

/// F07：析构时把缓存的屏 DC 还掉（只还屏 DC；`LayeredSurface` 自身的 Drop 不动）。
impl Drop for Presenter {
    fn drop(&mut self) {
        self.invalidate_screen_dc();
    }
}

// ---------- 单元测试（不建窗口、不碰 GPU） ----------

#[cfg(test)]
mod tests {
    use super::*;

    /// 设备重建后 `reset()` 必须让"画面没变就不贴"的判断失效。
    ///
    /// 这条测试钉的是 TD-10 最容易漏的一项复位：漏了 `last_blit`，
    /// 重建后第一次 `UpdateLayeredWindow` 会被"新画面 == 旧画面"省掉，
    /// 窗口停在上一个驱动的旧内容上 —— 看起来就像"设备重建没生效"。
    #[test]
    fn reset_forgets_the_previous_frame() {
        let mut p = Presenter::empty();
        p.last_blit.extend_from_slice(&[0x11, 0x22, 0x33, 0xFF]);
        assert_eq!(p.last_blit.len(), 4);

        p.reset();

        assert!(p.last_blit.is_empty(), "reset 之后不能还记得上一帧");
        /* 下一帧即使像素与上一帧完全一样，也必须重新贴一次：
         * `blit()` 的去重判据是 `last_blit.len() == blit.len() && last_blit == blit`，
         * 长度为 0 时第一项就不成立，判断必然落空。 */
        let same = [0x11u8, 0x22, 0x33, 0xFF];
        assert_ne!(p.last_blit.len(), same.len());
    }

    /// `reset()` 绝不能碰 GDI 面（它是设备无关的，重建它会让面板黑一下）。
    #[test]
    fn reset_never_touches_the_gdi_surface() {
        let mut p = Presenter::empty();
        /* 只摆"尺寸记忆"，不真建 DC（那要 GDI 环境）。
         * 验证的是 `reset` 不会去清/重建 `layered` 的任何一项。 */
        p.layered.w = 824;
        p.layered.h = 447;

        p.reset();

        assert_eq!((p.layered.w, p.layered.h), (824, 447));
        assert!(p.layered.bits.is_null(), "reset 不该凭空造出 DIB");
    }

    /// F07：去重判据与旧实现 `len == len && ==` 等价（同内容 / 不同长 / 不同内容）。
    #[test]
    fn frame_unchanged_dedups_identical_frames() {
        assert!(frame_unchanged(&[1, 2, 3, 4], &[1, 2, 3, 4]), "同内容必须判为没变");
        assert!(!frame_unchanged(&[1, 2, 3, 4], &[1, 2, 3]), "不同长度必须判为变了");
        assert!(!frame_unchanged(&[1, 2, 3, 4], &[1, 2, 3, 5]), "不同内容必须判为变了");
        assert!(frame_unchanged(&[], &[]), "两个空缓冲也算没变（长度相等且逐字节相等）");
    }

    /// F07：所有权交换不拷贝 —— 新帧成为 `last_blit`，旧帧缓冲被交回调用方复用。
    #[test]
    fn swap_keeps_both_buffers_without_copying() {
        let mut p = Presenter::empty();
        p.last_blit = vec![1, 2, 3, 4];
        let mut frame = vec![9, 9, 9, 9];
        let cap_before = frame.capacity();
        std::mem::swap(&mut p.last_blit, &mut frame);
        assert_eq!(p.last_blit, vec![9, 9, 9, 9]);   // 新帧成为"上一帧"
        assert_eq!(frame, vec![1, 2, 3, 4]);         // 旧帧缓冲被交回去复用
        assert!(frame.capacity() >= cap_before);     // 不重新分配
    }

    /// F07：没缓存屏 DC 时 `invalidate_screen_dc()` 是空操作（不造假 handle）。
    #[test]
    fn invalidate_screen_dc_without_dc_is_noop() {
        let mut p = Presenter::empty();
        p.screen_dc = None;
        p.invalidate_screen_dc();
        assert!(p.screen_dc.is_none());
    }

    /// F07：`reset()` 连带清掉"当前帧归属"与缓存的屏 DC（不构造真 HDC）。
    #[test]
    fn reset_drops_cached_screen_dc_state() {
        let mut p = Presenter::empty();
        p.last_blit.extend_from_slice(&[0xAA, 0xBB]);
        p.current_is_last = true;
        p.screen_dc = None;

        p.reset();

        assert!(p.last_blit.is_empty(), "reset 后去重基准必须清空");
        assert!(!p.current_is_last, "reset 后当前帧归属回到调用方的 frame 侧");
        assert!(p.screen_dc.is_none());
    }

    /// F07：读侧唯一入口 `current()` 跟随 swap 状态；`reset()` 后回到 `frame` 侧。
    #[test]
    fn presenter_current_frame_follows_swap_state() {
        let mut p = Presenter::empty();
        p.last_blit = vec![7];
        let frame = vec![9];

        p.current_is_last = true;
        assert_eq!(p.current(&frame), &[7], "已 swap：当前帧在 last_blit");
        p.current_is_last = false;
        assert_eq!(p.current(&frame), &[9], "未 swap：当前帧在调用方的 frame");

        p.current_is_last = true;
        p.reset();
        assert_eq!(p.current(&frame), &[9], "reset 后读侧回到 frame");
    }

    /// F07（第二轮）：`invalidate_current()` 只拨归属位 —— `current()` 回到 `frame` 分支，
    /// 帧数据原样（`last_blit` 不清）、屏 DC 不动。用于 `blit.clear()` 之后防止读侧读旧帧。
    #[test]
    fn invalidate_current_returns_reader_to_frame_branch() {
        let mut p = Presenter::empty();
        p.last_blit = vec![0xAA, 0xBB, 0xCC, 0xFF];
        p.current_is_last = true;
        let frame = vec![0x01, 0x02, 0x03, 0x04];
        assert_eq!(p.current(&frame), &[0xAA, 0xBB, 0xCC, 0xFF], "作废前：读侧还在 last_blit");

        p.invalidate_current();

        assert_eq!(p.current(&frame), &[0x01, 0x02, 0x03, 0x04], "作废后：读侧必须回到 frame");
        assert_eq!(p.last_blit, vec![0xAA, 0xBB, 0xCC, 0xFF], "只拨归属：last_blit 数据不动");
        assert!(!p.current_is_last);
    }
}
