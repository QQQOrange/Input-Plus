//! 微信本地 OCR（v2.23.125）。
//!
//! 微信 PC 端自带一套离线 OCR 模型：`WeChatOCR.exe` + `mmmojo_64.dll`。
//! 它不提供命令行接口，官方用法是宿主进程通过 `mmmojo` 起一个子进程，
//! 再用 protobuf 在管道上收发消息。这里按公开的 Python 封装
//! （kanadeblisst00/wechat_ocr）把同一套调用翻译成 Rust：
//!
//! ```text
//! InitializeMMMojo
//!   → CreateMMMojoEnvironment
//!   → 设置回调 / kMMExePath / user-lib-dir
//!   → StartMMMojoEnvironment
//!   → SendMMMojoWriteInfo(OcrRequest{task_id, pic_path})
//!   → kMMReadPush 回调里拿 OcrResponse
//! ```
//!
//! 设计取舍：
//! * **不把模型和 exe 打进安装包** —— 它们随微信安装，版本也跟着微信更新；
//! * 只做「一张图、同步等结果」这一种用法，够 OCR 结果窗用；
//! * 所有失败都返回中文原因，交给结果窗显示，不 panic。

// 单测的函数名是中文（`真实腾讯二进制必须过CN白名单` 之类）—— 它们描述的是
// **业务规则**，翻成英文会丢掉一半信息。QA 那边就是这么写的，这里保留原样，
// 只把"非 snake_case"的 lint 关掉（否则每次编译两行噪音，久了就没人看告警了）。
#![allow(non_snake_case)]

use std::ffi::{c_char, c_void};
use std::os::windows::ffi::OsStrExt;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
use std::sync::mpsc::{channel, Receiver, Sender};
use std::sync::{Arc, Mutex, OnceLock};
use std::time::{Duration, Instant};

use libloading::Library;

type Handle = *mut c_void;
type ReadCb = unsafe extern "C" fn(u32, *mut c_void, *mut c_void);
type ConnectCb = unsafe extern "C" fn(u8, *mut c_void);
type VoidCb = unsafe extern "C" fn(*mut c_void);
type FailCb = unsafe extern "C" fn(i32, *mut c_void);
type ErrorCb = unsafe extern "C" fn(*mut c_void, i32, *mut c_void);

const CB_READ_PUSH: i32 = 1;
const CB_READ_PULL: i32 = 2;
const CB_READ_SHARED: i32 = 3;
const CB_REMOTE_CONNECT: i32 = 4;
const CB_REMOTE_DISCONNECT: i32 = 5;
const CB_REMOTE_LAUNCHED: i32 = 6;
const CB_REMOTE_LAUNCH_FAILED: i32 = 7;
const CB_REMOTE_MOJO_ERROR: i32 = 8;

const PARAM_HOST_PROCESS: i32 = 0;
const PARAM_EXE_PATH: i32 = 2;

const METHOD_PUSH: i32 = 1;
const REQUEST_ID_OCR_PUSH: u32 = 1;

/// 微信 OCR 的安装位置（两个文件就够跑）。
#[derive(Clone, Debug)]
pub struct Install {
    pub exe: PathBuf,
    pub lib_dir: PathBuf,
}

struct Api {
    _lib: Library,
    initialize: unsafe extern "C" fn(i32, *const *const c_char),
    create_env: unsafe extern "C" fn() -> Handle,
    set_cb: unsafe extern "C" fn(Handle, i32, Handle),
    set_param: unsafe extern "C" fn(Handle, i32, usize),
    append_switch: unsafe extern "C" fn(Handle, *const c_char, *const u16),
    start: unsafe extern "C" fn(Handle),
    stop: unsafe extern "C" fn(Handle),
    remove_env: unsafe extern "C" fn(Handle),
    get_read: unsafe extern "C" fn(Handle, *mut u32) -> *const c_void,
    remove_read: unsafe extern "C" fn(Handle),
    create_write: unsafe extern "C" fn(i32, u8, u32) -> Handle,
    get_write_request: unsafe extern "C" fn(Handle, u32) -> *mut c_void,
    send_write: unsafe extern "C" fn(Handle, Handle) -> u8,
}

struct Ctx {
    api: Arc<Api>,
    tx: Sender<Vec<u8>>,
    connected: AtomicBool,
    /// **正在执行中的回调数**（v3.0.5）。
    ///
    /// `Ctx` 是 9 个 DLL 回调的 user 指针。释放它之前必须等到这个计数归零，
    /// 否则任何一条还在飞的回调都会 UAF（读 `connected` / 调 `tx.send()` /
    /// 调已经随 `Arc<Api>` 一起 `FreeLibrary` 掉的函数指针）。
    /// 进出由 `InflightGuard` 自动加减 —— panic 也会减，所以不会漏。
    inflight: AtomicUsize,
    /// 释放方已经决定"要拆了"（v3.0.5）。
    ///
    /// 置 true 之后回调一进来就直接返回，什么都不碰 —— 尽量缩短"回调已经
    /// 拿到 ctx 指针、但释放方已经开始等静默"这段窗口里回调还能做的事。
    closing: AtomicBool,
}

unsafe impl Send for Ctx {}
unsafe impl Sync for Ctx {}

/// RAII：进入回调 +1，退出 -1（panic 也会减）。
///
/// ⚠ 必须在**解引用 `Ctx` 之后立刻**、任何其它操作之前 `enter`。
/// 加减用 `SeqCst`：释放方在另一个线程上忙等这个计数归零，顺序必须对。
struct InflightGuard<'a>(&'a AtomicUsize);

impl<'a> InflightGuard<'a> {
    fn enter(counter: &'a AtomicUsize) -> Self {
        counter.fetch_add(1, Ordering::SeqCst);
        InflightGuard(counter)
    }
}

impl Drop for InflightGuard<'_> {
    fn drop(&mut self) {
        self.0.fetch_sub(1, Ordering::SeqCst);
    }
}

/// 静默之后再多等的一小段（v3.0.5）。
///
/// 为什么需要：回调线程是"先拿到 `user` 指针、再 `fetch_add`"。释放方看到
/// `inflight == 0` 的那一瞬间，可能正有一条回调卡在"已解引用、还没 +1"上
/// —— 这时把 `Ctx` 释放掉，它接着 `fetch_add` 就是 UAF。
/// 多等 30ms 再复查一次，把这个窗口压到"回调线程被抢占超过 30ms"，
/// 现实中只在进程被调试器断住 / 机器极端卡顿时才可能发生。
const QUIET_GRACE: Duration = Duration::from_millis(30);

/// 等回调静默：`inflight` 归零**且**再复查一遍仍然是 0。
///
/// 返回 `true` = 可以安全释放 `Ctx`；`false` = 到上限还没静默，**必须放弃释放**
/// （`std::mem::forget`，泄漏一个 `Ctx` 远比 UAF 安全）。
///
/// 抽成吃 `&AtomicUsize` 的自由函数是为了能单测（不需要真的 DLL）。
pub(crate) fn wait_quiet(inflight: &AtomicUsize, cap: Duration) -> bool {
    let deadline = Instant::now() + cap;
    while inflight.load(Ordering::SeqCst) > 0 {
        if Instant::now() >= deadline {
            return false;
        }
        std::thread::sleep(Duration::from_millis(10));
    }
    std::thread::sleep(QUIET_GRACE);
    inflight.load(Ordering::SeqCst) == 0
}

/// 回调静默等待的上限（v3.0.5）。
///
/// 2 秒：正常情况下 `remove_env` 之后回调线程几十毫秒内就退了；DLL 内部
/// 死锁时不能无限等（那会把 OCR 那条调用链永久卡住），所以给个上限 ——
/// 到点还没静默就**泄漏**。
const QUIET_CAP: Duration = Duration::from_secs(2);

/// 拆掉一个已经注册过回调的 `Ctx`（v3.0.5）。
///
/// 步骤固定：`stop` → `remove_env`（让 DLL 别再发回调）→ 等静默 → 静默就
/// `drop`，等不到就 `mem::forget`。
///
/// ⚠ **`mem::forget` 是有意的**：`Ctx` 里攥着一个 `Arc<Api>`，而 `Api` 持有
/// `Library` —— 忘掉 `Ctx` 意味着 DLL **永远不卸载**，于是哪怕 DLL 内部还有
/// 线程在跑，也不会踩到已释放的代码页。代价是泄漏几十字节 + 一个 DLL 句柄，
/// 换来的是"不可能 UAF"。
unsafe fn teardown_ctx(api: &Api, env: Handle, ctx: *mut Ctx) {
    if ctx.is_null() {
        return;
    }
    (api.stop)(env);
    (api.remove_env)(env);
    (*ctx).closing.store(true, Ordering::SeqCst);
    if wait_quiet(&(*ctx).inflight, QUIET_CAP) {
        drop(Box::from_raw(ctx));
    } else {
        crate::win::log(&format!(
            "wechat-ocr: 回调线程 {} 秒内没静默，放弃释放 Ctx（防 UAF，泄漏几十字节 + 一个 DLL 句柄）",
            QUIET_CAP.as_secs()
        ));
        std::mem::forget(Box::from_raw(ctx));
    }
}

struct Engine {
    api: Arc<Api>,
    env: Handle,
    ctx: *mut Ctx,
    rx: Receiver<Vec<u8>>,
    next_task: u32,
    _install: Install,
    /// mmmojo 设置参数时传的是宽字符指针；不确认它是否复制，这里保活。
    _wide: Vec<Vec<u16>>,
}

unsafe impl Send for Engine {}

impl Drop for Engine {
    fn drop(&mut self) {
        /* ⚠ v3.0.5：以前这里是 `stop` → `remove_env` → `drop(Box::from_raw(ctx))`
         * 一步到位，和超时路径犯的是同一个错（回调可能还在飞 → UAF + 在已卸载的
         * DLL 代码页上执行）。这条路径目前是**死代码**（`recognize()` 只在
         * `slot.is_none()` 时 `Engine::start`，全文件没有任何地方把 slot 置回
         * `None`），但它是个给未来维护者埋的陷阱：谁加一个"引擎出错后重启"就会
         * 立刻激活这个 UAF。现在和超时路径共用 `teardown_ctx`。 */
        unsafe { teardown_ctx(&self.api, self.env, self.ctx) }
    }
}

static ENGINE: OnceLock<Mutex<Option<Engine>>> = OnceLock::new();

fn engine_slot() -> &'static Mutex<Option<Engine>> {
    ENGINE.get_or_init(|| Mutex::new(None))
}

/* ------------------------------------------------------------------ */
/* 路径探测                                                             */
/* ------------------------------------------------------------------ */

fn wide(s: &str) -> Vec<u16> {
    std::ffi::OsStr::new(s)
        .encode_wide()
        .chain(std::iter::once(0))
        .collect()
}

fn appdata_tencent() -> Option<PathBuf> {
    std::env::var_os("APPDATA").map(|p| PathBuf::from(p).join("Tencent"))
}

fn roots() -> Vec<PathBuf> {
    let mut out = Vec::new();
    for (key, name) in [
        ("Software\\Tencent\\WeChat", "InstallPath"),
        ("Software\\Tencent\\Weixin", "InstallPath"),
        ("Software\\Tencent\\WeChat", "InstallDir"),
    ] {
        if let Some(p) = crate::win::hkcu_get_sz(key, name) {
            if !p.trim().is_empty() {
                out.push(PathBuf::from(p));
            }
        }
    }
    for env in ["ProgramFiles", "ProgramFiles(x86)", "ProgramW6432"] {
        /* ⚠ v3.0.7（L8）：这里读 env **不是**信任判定，只是"去哪找"的候选目录。
         * 真正的信任判定在 `dll_load_verdict` → `is_trusted_install_path`，它用的是
         * `SHGetKnownFolderPath`（known-folder 只在 HKLM，仅管理员可写）。
         * 所以攻击者 `setx ProgramFiles "C:\Program FilesEvil"` 最多只能让我们
         * **多看一眼**那个目录 —— 找到的 DLL 照样要过 allowlist，会被拒。
         *
         * 别把这里误当成可信根：`trusted_install_roots()` 是另一个函数。 */
        if let Some(p) = std::env::var_os(env) {
            out.push(PathBuf::from(&p).join("Tencent").join("WeChat"));
            out.push(PathBuf::from(&p).join("Tencent").join("Weixin"));
        }
    }
    if let Some(t) = appdata_tencent() {
        out.push(t.join("WeChat"));
        out.push(t.join("Weixin"));
    }
    out
}

/// 找版本号最大的 `WeChatOCR.exe`（XPlugin 下每个版本一个目录）。
fn find_ocr_exe() -> Option<PathBuf> {
    let mut found: Vec<(Vec<u32>, PathBuf)> = Vec::new();
    let bases = [
        appdata_tencent().map(|t| t.join("WeChat").join("XPlugin").join("Plugins").join("WeChatOCR")),
        appdata_tencent().map(|t| t.join("Weixin").join("XPlugin").join("Plugins").join("WeChatOCR")),
    ];
    for base in bases.into_iter().flatten() {
        let Ok(rd) = std::fs::read_dir(&base) else { continue };
        for ent in rd.flatten() {
            let p = ent.path();
            let exe = p.join("extracted").join("WeChatOCR.exe");
            if !exe.is_file() {
                continue;
            }
            let ver: Vec<u32> = p
                .file_name()
                .and_then(|s| s.to_str())
                .unwrap_or("")
                .split(['.', '_', '-'])
                .filter_map(|x| x.parse().ok())
                .collect();
            found.push((ver, exe));
        }
    }
    found.sort_by(|a, b| b.0.cmp(&a.0));
    found.into_iter().next().map(|(_, p)| p)
}

fn find_mmmojo(ocr_exe: &Path) -> Option<PathBuf> {
    // 1) exe 所在目录及向上 5 层（XPlugin\...\extracted → WeChat 根）
    let mut cur = ocr_exe.parent();
    for _ in 0..6 {
        let Some(d) = cur else { break };
        for name in ["mmmojo_64.dll", "mmmojo.dll"] {
            let p = d.join(name);
            if p.is_file() {
                return Some(p);
            }
        }
        cur = d.parent();
    }
    // 2) 注册表 / 常见安装目录，最多再向下找两层
    for root in roots() {
        for name in ["mmmojo_64.dll", "mmmojo.dll"] {
            let p = root.join(name);
            if p.is_file() {
                return Some(p);
            }
        }
        for sub in ["bin", "WeChat", "Weixin"] {
            for name in ["mmmojo_64.dll", "mmmojo.dll"] {
                let p = root.join(sub).join(name);
                if p.is_file() {
                    return Some(p);
                }
            }
        }
    }
    // 3) 微信 4.x 把一部分运行库放在 XPlugin 下；在 %APPDATA% 的
    //    Tencent\WeChat / Weixin 里做一次有深度上限的搜索（最多 4 层）。
    for base in [
        appdata_tencent().map(|t| t.join("WeChat")),
        appdata_tencent().map(|t| t.join("Weixin")),
    ]
    .into_iter()
    .flatten()
    {
        if let Some(p) = find_named(&base, "mmmojo_64.dll", 4) {
            return Some(p);
        }
        if let Some(p) = find_named(&base, "mmmojo.dll", 4) {
            return Some(p);
        }
    }
    None
}

/// 在 `base` 下按名字找文件，最多 `depth` 层（0 = 只看当前目录）。
fn find_named(base: &Path, name: &str, depth: u8) -> Option<PathBuf> {
    if depth == 0 {
        let p = base.join(name);
        return p.is_file().then_some(p);
    }
    let Ok(rd) = std::fs::read_dir(base) else { return None };
    for ent in rd.flatten() {
        let p = ent.path();
        if p.is_file() {
            if p.file_name().and_then(|s| s.to_str()) == Some(name) {
                return Some(p);
            }
        } else if p.is_dir() {
            if let Some(hit) = find_named(&p, name, depth - 1) {
                return Some(hit);
            }
        }
    }
    None
}

/// 探测本机微信 OCR。找不到时返回可读的原因。
pub fn detect() -> Result<Install, String> {
    /* 调试 / 绿色版：允许显式指定两个路径（也方便自动化测试用
     * 参考项目的 bin 目录跑通 FFI，不必真装微信）。
     *
     * ⚠ v3.0.5：收进 `win::test_escape_hatch` 的门 —— **release 构建下失效**。
     * 这两个变量等于"把要 LoadLibrary 的 DLL 路径指到任意目录"，是本文件里
     * 风险最高的一个入口；正式版不该留它。debug 构建 / 自动化测试不受影响
     * （而且就算在 debug 下，指定的目录也会被 `is_user_writable_dll_path`
     * 判成"用户可控"，必须有过得去的签名才放行）。 */
    if let (Some(exe), Some(lib)) = (
        crate::win::test_escape_hatch("QS_WECHAT_OCR_EXE"),
        crate::win::test_escape_hatch("QS_WECHAT_LIB_DIR"),
    ) {
        let exe = PathBuf::from(exe.trim());
        let lib = PathBuf::from(lib.trim());
        if exe.is_file() && lib.is_dir() {
            return Ok(Install { exe, lib_dir: lib });
        }
    }
    /* 2) 软件自带的兼容引擎（可选）：微信 4.1 起把 OCR 做成了
     *    `WeChatOcr.bin` 插件，不再释放 `WeChatOCR.exe`；3.9 的独立
     *    引擎仍然能用。放在数据目录下时优先于「找不到」错误。 */
    let bundled = crate::config::data_dir().join("wechat-ocr");
    let bundled_exe = bundled.join("WeChatOCR.exe");
    let bundled_lib = bundled.join("mmmojo_64.dll");
    if bundled_exe.is_file() && bundled_lib.is_file() {
        return Ok(Install { exe: bundled_exe, lib_dir: bundled });
    }
    let exe = find_ocr_exe().ok_or_else(|| {
        "没找到微信 OCR：微信 4.1+ 不再释放 WeChatOCR.exe；可把 3.9 的 WeChatOCR.exe 放到数据目录的 wechat-ocr 下".to_string()
    })?;
    let lib = find_mmmojo(&exe).ok_or_else(|| {
        format!(
            "找到了 {}，但旁边没有 mmmojo_64.dll —— 请确认微信安装完整",
            exe.display()
        )
    })?;
    let mut lib_dir = lib
        .parent()
        .map(Path::to_path_buf)
        .unwrap_or_else(|| exe.parent().unwrap_or(Path::new(".")).to_path_buf());
    /* Python 封装传的是微信安装根目录（mmmojo_64.dll 通常在根或 bin/ 下）。
     * 如果 dll 在 bin/ 里，user-lib-dir 要给上一级，否则 WeChatOCR 找不到
     * 同级的其它依赖。 */
    if lib_dir
        .file_name()
        .and_then(|s| s.to_str())
        .map(|s| s.eq_ignore_ascii_case("bin"))
        .unwrap_or(false)
    {
        if let Some(parent) = lib_dir.parent() {
            lib_dir = parent.to_path_buf();
        }
    }
    Ok(Install { exe, lib_dir })
}

/* ------------------------------------------------------------------ */
/* 回调                                                                 */
/* ------------------------------------------------------------------ */

/* ⚠ v3.0.5：**所有**回调都走同一个 `with_ctx` 包装。
 *
 * 以前每个回调各自裸解引用 `user`；现在统一"先登记 inflight、再看 closing、
 * 最后才干活"。少登记一个就是一条还能 UAF 的路径，所以故意不给"这个回调
 * 很轻不用管"的例外 —— `on_noop` 也照登记（它虽然不碰 ctx，但万一以后
 * 有人往里加一行呢）。 */
unsafe fn with_ctx<R>(user: *mut c_void, f: impl FnOnce(&Ctx) -> R) -> Option<R> {
    if user.is_null() {
        return None;
    }
    let ctx = &*(user as *const Ctx);
    // 关键：登记必须排在最前面，释放方忙等的就是这个计数。
    let _guard = InflightGuard::enter(&ctx.inflight);
    if ctx.closing.load(Ordering::SeqCst) {
        return None; // 已经在拆了：什么都不碰，直接回 DLL
    }
    Some(f(ctx))
}

unsafe extern "C" fn on_read(_rid: u32, info: *mut c_void, user: *mut c_void) {
    if info.is_null() {
        return;
    }
    with_ctx(user, |ctx| {
        let mut size = 0u32;
        let p = (ctx.api.get_read)(info, &mut size);
        if !p.is_null() && size > 0 {
            let bytes = std::slice::from_raw_parts(p as *const u8, size as usize).to_vec();
            let _ = ctx.tx.send(bytes);
        }
        (ctx.api.remove_read)(info);
    });
}

unsafe extern "C" fn on_connect(ok: u8, user: *mut c_void) {
    with_ctx(user, |ctx| ctx.connected.store(ok != 0, Ordering::SeqCst));
}

unsafe extern "C" fn on_disconnect(user: *mut c_void) {
    with_ctx(user, |ctx| ctx.connected.store(false, Ordering::SeqCst));
}

unsafe extern "C" fn on_noop(user: *mut c_void) {
    // 什么都不做，但**照样登记**（见上面 with_ctx 的说明）。
    let _ = with_ctx(user, |_| ());
}

unsafe extern "C" fn on_launch_failed(code: i32, user: *mut c_void) {
    with_ctx(user, |ctx| ctx.connected.store(false, Ordering::SeqCst));
    crate::win::log(&format!("wechat-ocr: WeChatOCR.exe 启动失败（{code}）"));
}

unsafe extern "C" fn on_mojo_error(buf: *mut c_void, size: i32, user: *mut c_void) {
    let msg = if !buf.is_null() && size > 0 {
        let b = std::slice::from_raw_parts(buf as *const u8, size as usize);
        String::from_utf8_lossy(b).to_string()
    } else {
        String::new()
    };
    let _ = with_ctx(user, |_| ());
    crate::win::log(&format!("wechat-ocr: mmmojo 错误：{msg}"));
}

/* ------------------------------------------------------------------ */
/* DLL 信任校验（v3.0.5）                                                */
/* ------------------------------------------------------------------ */

/// 这个路径是不是**普通用户完全可控**的位置。
///
/// 判据只看"路径落在哪个目录下"，不做 ACL 查询（`GetNamedSecurityInfo` 那套
/// 太重，而且 ACL 可以被改；按目录归类更稳、更好解释）：
///
///   · 本应用自己的数据目录（`%APPDATA%\QuickAchieve`，含 `wechat-ocr` 子目录）
///     —— 任何同用户进程都能往里放文件，而且这个目录的存在本身不引人注意；
///   · `%APPDATA%\Tencent` / `%LOCALAPPDATA%\Tencent`
///     —— 微信 4.x 的 XPlugin 插件确实装在这里，所以**不能**直接禁掉；
///     正确做法是"这一类位置必须有有效签名才放行"（见 `dll_load_verdict`）；
///   · `%TEMP%` / `%USERPROFILE%\Downloads` —— 随手下载的东西；
///   · 调试逃生口指定的目录（`QS_WECHAT_LIB_DIR`）—— 已在 release 下失效，
///     但 debug 构建里仍要过同一道判定。
///
/// 反过来，可信安装根（`trusted_install_roots()`，v3.0.7 起改用
/// `SHGetKnownFolderPath` 读 `FOLDERID_ProgramFiles` / `FOLDERID_ProgramFilesX86`）
/// 下的微信官方安装目录需要管理员才能写，视为可信位置 —— 但**那是
/// `is_trusted_install_path` 的事，不是本函数**。本函数只回答
/// "这个路径是不是普通用户完全可控"。
///
/// 抽成纯函数（只吃路径 + 目录清单）是为了能单测：真机上的"哪个目录可写"
/// 没法在 CI 里造，但"给定一组用户可写根，落在里面就判不可信"这条规则可以。
pub(crate) fn is_user_writable_dll_path(path: &Path) -> bool {
    let mut roots: Vec<PathBuf> = Vec::new();
    roots.push(crate::config::data_dir());
    for env in ["APPDATA", "LOCALAPPDATA", "TEMP", "TMP", "USERPROFILE"] {
        if let Some(v) = std::env::var_os(env) {
            let p = PathBuf::from(v);
            if env == "USERPROFILE" {
                roots.push(p.join("Downloads"));
            } else {
                roots.push(p);
            }
        }
    }
    /* ⚠ v3.0.6（B1）：补 `C:\Users\Public`。它默认 Everyone 可写、且不属于
     * 任何单个用户，普通用户往里丢文件不会触发任何"这是你的目录"的提示 ——
     * 是个比 %TEMP% 更隐蔽的落点。 */
    if let Some(v) = std::env::var_os("PUBLIC") {
        roots.push(PathBuf::from(v));
    } else if let Some(v) = std::env::var_os("SystemDrive") {
        roots.push(PathBuf::from(v).join("Users").join("Public"));
    }
    // 调试逃生口指定的目录：它可能落在任何地方，一律按"用户可控"算。
    for name in ["QS_WECHAT_LIB_DIR", "QS_WECHAT_OCR_EXE"] {
        if let Some(v) = crate::win::test_escape_hatch(name) {
            let p = PathBuf::from(v);
            roots.push(if p.is_dir() { p } else { p.parent().map(Path::to_path_buf).unwrap_or(p) });
        }
    }
    // 大小写不敏感 + 规范化：Windows 路径 `C:\Program Files` 与 `c:/program files`
    // 是同一个地方。
    //
    // ⚠⚠ v3.0.5：这里原来写的是 `p.canonicalize().unwrap_or_else(|_| p.to_path_buf())`，
    // **有两个真 bug**，都是"用户可写"这道防线被绕过：
    //
    //   ① **不对称**：`canonicalize()` 要求路径真实存在，于是 root（`%APPDATA%` 这种
    //      真目录）成功、被展开成长名；target（`...\wechat-ocr\mmmojo_64.dll`，文件
    //      通常还不存在）失败、退回**原串**（可能带 8.3 短名）。两者 `starts_with`
    //      判假 —— 用短名写路径就能混过去。
    //   ② **符号链接逃逸**：`canonicalize()` 会把重解析点一路解开。本机
    //      `%APPDATA%\Tencent` 就是个指向 `D:\software\AppData\Roaming\Tencent`
    //      的符号链接，于是"落在 %APPDATA% 下"这个事实被解没了，未签名 DLL
    //      直接判成"可信位置"放行 —— 而那个真实位置同样是用户可写的。
    //
    // 现在的做法：**不做任何"解析"**，只做两件不改变拓扑的事 ——
    //   · `GetLongPathNameW` 把 8.3 短名展开成长名（它**不解析**符号链接/挂载点，
    //     只改写名字）；路径不存在时退到"最深的真实存在祖先"上展开，再把剩下的
    //     段原样接回去；
    //   · 纯词法归一（吃掉 `.` / `..`、统一分隔符与大小写、剥掉 `\\?\` / UNC 前缀）。
    // root 与 target 因此走**完全同一套**口径（`norm_path`），谁存在谁不存在、
    // 是不是链接都不影响。
    //
    // ⚠ v3.0.6（B1）：这一层现在是**纵深防御的第二层**，不再是唯一的门。
    // 主门是 `dll_load_verdict` 里的 allowlist（`is_trusted_install_path`）——
    // 不在 `%ProgramFiles%` 下就一律要求有效签名。原因是 denylist 原理上
    // 永远列不全（QA 实测用 HKCU 写 `InstallPath=D:\evil` 就完整绕过了它）。
    let target = norm_path(path);
    /* ⚠⚠ v3.0.7（B1'）：这里原来是 `target.starts_with(&r)` —— **字符串前缀**，
     * 而 `lexical_norm` 输出的 root 不带尾分隔符，于是 `%APPDATA%` 旁边的兄弟
     * 目录（`%APPDATA%evil\...`）会被判成"在坏目录里"，denylist 侧因此出现
     * **false-negative**（该报的没报）。同一个 bug 在 allowlist 侧是致命的
     * （见 `norm_path_is_under` 的注释）。 */
    roots.iter().any(|r| norm_path_is_under(&target, &norm_path(r)))
}

/// 归一化串 `target` 是否落在 `root` 之下 —— **按路径组件比，不是字符串前缀**。
///
/// ⚠⚠ v3.0.7（B1' 阻塞项）：这里原来写的是 `target.starts_with(root)`。那是
/// **字符串前缀**，而 `lexical_norm` 输出的 root **不带尾分隔符**（`"c:\program files"`），
/// 于是下面这些**根本不在 Program Files 里**的路径全部判真：
///
/// ```text
///   true  c:\program files\tencent\wechat\mmmojo_64.dll      ← 正常
///   true  c:\program filesevil\mmmojo_64.dll                 ← ★ 绕过
///   true  c:\program filesx\mmmojo_64.dll                    ← ★ 绕过
///   true  c:\program files (x86)evil\mmmojo_64.dll           ← ★ 绕过
/// ```
///
/// （QA 用 rustc **编译实证**，不是推演。）
///
/// 完整攻击链（8 步，**全部不需要管理员**）：
///   1. 建 `C:\Program FilesEvil\` —— `C:\` 的 ACL 有
///      `NT AUTHORITY\Authenticated Users:(AD)`，QA 实际建出并删除了探测目录；
///   2. 放未签名 `C:\Program FilesEvil\mmmojo_64.dll`；
///   3. `reg add HKCU\Software\Tencent\WeChat /v InstallPath /d "C:\Program FilesEvil"`；
///   4. exe 侧放**带腾讯签名的真 `WeChatOCR.exe`**（M2 的规则 1 放行）；
///   5. 触发 OCR → `find_mmmojo` 第 2 步遍历 `roots()` 命中；
///   6. `verify_signed` = `Some(false)` → 规则 2 → `is_trusted_install_path`
///      的 `starts_with` 判真 → 放行；
///   7. `Library::new` 加载恶意 DLL；
///   8. 配合 `auto_elevate` → 普通用户提权到 SYSTEM。
///
/// 正确判据只有两条：**完全相等**，或者 `target` 以 `root + 分隔符` 开头。
///
/// ⚠ **盘根特例必须单独处理**：`lexical_norm` 对 `C:\` 走 `RootDir` 分支补一个
/// `\`，输出是 `"c:\"`（**已经**以分隔符结尾）。这时再 `format!("{r}\\")` 会得到
/// `"c:\\"`（两个反斜杠），于是连 `c:\x.dll` 都判假 —— 静默把整条规则废掉。
/// 所以要先判"root 已经以分隔符结尾"。
///
/// ⚠ 顺带说明：盘根作 root 时 `c:\evil\x.dll` 与 `c:\x.dll` **都**判真（它们确实
/// 都在 `C:\` 下面）。这是"落在 root 之下"的正确语义；清单里写的
/// "`c:\evil\x.dll` 应判 false"与该语义不符 —— 详见测试
/// `盘根形态按路径组件判定` 里的实测记录。生产上 `C:\` 永远不会成为可信根
/// （`trusted_install_roots` 只返回 Program Files 两个 known-folder），所以这条
/// 不影响任何真实判定。
fn norm_path_is_under(target: &str, root: &str) -> bool {
    if root.is_empty() {
        return false;
    }
    if target == root {
        return true;
    }
    /* root 已经以分隔符结尾（盘根 `c:\`）就不要再补一个，否则变成 `c:\\`。 */
    let with_sep = if root.ends_with('\\') {
        root.to_string()
    } else {
        format!("{root}\\")
    };
    target.starts_with(&with_sep)
}

/// `GetLongPathNameW`：把 8.3 短名展开成长名。**不解析**符号链接 / 重解析点。
///
/// 为什么不用 `std::fs::canonicalize`：后者会把符号链接解开（见 `is_user_writable_dll_path`
/// 注释里的 bug ②），那正好是攻击者想要的逃逸方向。
///
/// 路径不存在时返回 `None` —— 调用方负责退到"最深的真实存在祖先"上再试。
fn long_path_name(p: &Path) -> Option<PathBuf> {
    use std::os::windows::ffi::OsStringExt;
    use windows::core::PCWSTR;
    use windows::Win32::Storage::FileSystem::GetLongPathNameW;
    let wide: Vec<u16> = p.as_os_str().encode_wide().chain(std::iter::once(0)).collect();
    let mut buf = vec![0u16; 512];
    loop {
        // windows 0.62 的签名是 `(PCWSTR, Option<&mut [u16]>)` —— 缓冲区长度由切片
        // 给出，不用再单独传 cchBuffer。
        let n = unsafe { GetLongPathNameW(PCWSTR(wide.as_ptr()), Some(&mut buf[..])) };
        if n == 0 {
            return None;
        }
        if (n as usize) < buf.len() {
            buf.truncate(n as usize);
            return Some(PathBuf::from(std::ffi::OsString::from_wide(&buf)));
        }
        // 缓冲区不够：返回值是"需要的长度（含结尾 NUL）"，扩容后重试。
        buf.resize(n as usize + 1, 0);
    }
}

/// 纯词法归一：吃掉 `.` / `..`、统一分隔符与大小写，**完全不碰文件系统**。
///
/// `..` 必须在这里消化掉：否则 `%APPDATA%\foo\..\bar\x.dll` 这种写法按组件比
/// 会因为多出一个 `..` 而判假，但它实际落点就在 `%APPDATA%\bar\` 下面。
///
/// ⚠ v3.0.6（B1）：**必须先剥掉 `Verbatim`（`\\?\`）与 UNC 前缀**，否则
/// 前缀比较会被绕过：
///   · `\\?\C:\Program Files\Tencent\WeChat\mmmojo_64.dll` 的 `Prefix`
///     组件是 `VerbatimDisk("C:")`，拼出来是 `\\?\c:\program files\...`，
///     而 allowlist 那边的 root 是 `c:\program files\...` —— `starts_with`
///     判假，等于"换个写法就能伪装成不在 allowlist 里"。反过来对 denylist
///     更糟：它会伪装成"不在坏目录里"而直接放行。
///   · `\\?\UNC\server\share\x.dll` 与 `\\server\share\x.dll` 同理。
///
/// 剥完之后 `\\?\C:\...` 与 `C:\...` 归一成同一个串，`\\?\UNC\a\b` 与
/// `\\a\b` 归一成同一个串 —— 攻击者换前缀写法不再有任何收益。
///
/// ⚠ 仍然**不解析**符号链接 / 重解析点（那是 `canonicalize` 的坑，见
/// `is_user_writable_dll_path` 注释里的 bug ②）。
fn lexical_norm(p: &Path) -> String {
    let mut prefix = String::new();
    let mut segs: Vec<String> = Vec::new();
    for c in p.components() {
        match c {
            std::path::Component::Prefix(pf) => {
                /* ⚠ v3.0.6（B1）：按前缀种类分别处理，**只保留"是哪个盘 / 哪个
                 * 网络共享"，丢掉 `\\?\` 这层语法糖** —— 它不改变实际指向的位置，
                 * 却会让前缀比较失配。 */
                use std::path::Prefix;
                let kept = match pf.kind() {
                    Prefix::Disk(d) | Prefix::VerbatimDisk(d) => {
                        format!("{}:", d as char)
                    }
                    // `\\server\share` 与 `\\?\UNC\server\share` 归一为同一个串。
                    //
                    // ⚠⚠ v3.0.7（L13）：这里**必须自带结尾分隔符**。原来只拼
                    // `//{server}/{share}`，而 `RootDir` 分支见到前缀以 `//` 开头就
                    // 不再补 `\` —— 于是 `\\server\share\x.dll` 归一成
                    // `//server/sharex.dll`（**少了分隔符**）。
                    //
                    // 后果不是 allowlist 绕过（可信根只可能是本机盘符路径，UNC 永远
                    // 匹配不上），而是**归一碰撞**：
                    //   `\\server\share\xy.dll`  → `//server/sharexy.dll`
                    //   `\\server\sharex\y.dll`  → `//server/sharexy.dll`  ← 同一个串
                    // 两个完全不同的路径归一成同一个，"归一"这件事就不再是单射，
                    // 后续任何按归一串做的比较都不可信。补上分隔符即可。
                    Prefix::UNC(s, sh) | Prefix::VerbatimUNC(s, sh) => {
                        format!("//{}/{}\\", s.to_string_lossy(), sh.to_string_lossy())
                    }
                    // 设备路径（`\\.\PIPE\x` 之类）本来就不该出现在这里，
                    // 原样留着 —— 它必然落在 allowlist 之外，会被要求签名。
                    _ => pf.as_os_str().to_string_lossy().into_owned(),
                };
                prefix = kept.to_ascii_lowercase();
            }
            std::path::Component::RootDir => {
                /* `\\?\C:\foo` 的 components 是 [VerbatimDisk, RootDir, foo...]，
                 * RootDir 照旧补一个 `\`。但 UNC 前缀我已经自己带了 `//`，
                 * 再补一个会变成 `///server/share` —— 所以只在盘符前缀后补。 */
                if !prefix.starts_with("//") {
                    prefix.push('\\');
                }
            }
            std::path::Component::CurDir => {}
            std::path::Component::ParentDir => {
                // 已经在盘根上了就无处可退，原样留着（这种路径本来就不该出现）。
                segs.pop();
            }
            std::path::Component::Normal(s) => {
                segs.push(s.to_string_lossy().to_ascii_lowercase());
            }
        }
    }
    format!("{prefix}{}", segs.join("\\"))
}

/// **可信安装根**（v3.0.6 / B1；v3.0.7 / L8 换来源）。
///
/// 只有这些目录（及其子目录）下的文件，才允许在"没有有效签名"时被放行。
/// 它们都需要**管理员权限**才能写入，普通用户（以及同用户的低完整性进程）
/// 改不了 —— 这正是"可信"的全部含义。
///
/// ⚠ v3.0.5 之前的实现是**反过来的**（denylist：只列几个坏目录，不在其中
/// 就算好），于是 `D:\software\WeChat`（中国用户极常见的自定义安装位置）、
/// HKCU 注册表派生的任意路径、UNC 路径全都被判成"可信位置"放行 —— 那是
/// 一个可用的提权链（HKCU 写 InstallPath → 放未签名 DLL → `auto_elevate`
/// 提权到 SYSTEM）。所以 B1 把它改成真正的 allowlist：**不在这里 = 必须有
/// 有效签名**。
///
/// # ⚠⚠ v3.0.7（L8）：为什么必须从环境变量换成 known-folder
///
/// v3.0.6 这里读的是 `std::env::var_os("ProgramFiles" / "ProgramFiles(x86)" /
/// "ProgramW6432")`。而**本轮全部安全修复的威胁模型**恰恰是"同用户的低完整性
/// 进程只要能写 HKCU 就能设它们" —— QA 已实证 `HKCU\Environment` 当前用户有
/// **FullControl**。也就是说：攻击者只要
///
/// ```text
/// setx ProgramFiles "C:\Program FilesEvil"
/// ```
///
/// 就能把"可信根"整个挪到自己能写的目录，**allowlist 当场失效**。
/// 这是本文件里最后一个 env 读点造成的提权面。
///
/// 改用 `SHGetKnownFolderPath(FOLDERID_ProgramFiles / FOLDERID_ProgramFilesX86)`：
///   · known-folder 表只在 `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion`
///     （QA 已实证 `HKCU` 下的 `ProgramFilesDir` / `ProgramFilesDir (x86)` **absent**，
///     只有 `HKLM` 下有）→ **仅管理员可写，不受 `HKCU\Environment` 影响**；
///   · `Win32_UI_Shell` feature 早就开着（`Cargo.toml`），不用改依赖。
///
/// # 为什么不再取 `ProgramW6432`
///
/// 64 位上它与 `ProgramFiles` 相同（`FOLDERID_ProgramFiles` 在 64 位进程里就解析成
/// 64 位 Program Files），而 known-folder 没有对应的第三个 ID。**不留 env 读点**
/// —— 留一个就等于给上面那条攻击链留一扇门。
///
/// # 抽成"返回 roots"的函数而不是在判定里直接读
///
/// `is_trusted_install_path` 吃 `roots: &[PathBuf]`（v3.0.7 / M7），生产代码传这里
/// 的真实值，测试传空切片 —— 这样"roots 为空时不能退化成全部放行"这条规则**真的
/// 被测到**，而不是像 v3.0.6 那样只断言"正常机器上可信"（把 `return false` 改成
/// `return true` 那条测试照样绿）。
fn trusted_install_roots() -> Vec<PathBuf> {
    use windows::Win32::System::Com::CoTaskMemFree;
    use windows::Win32::UI::Shell::{
        SHGetKnownFolderPath, FOLDERID_ProgramFiles, FOLDERID_ProgramFilesX86, KF_FLAG_DEFAULT,
    };
    let mut out: Vec<PathBuf> = Vec::new();
    for id in [FOLDERID_ProgramFiles, FOLDERID_ProgramFilesX86] {
        /* `SHGetKnownFolderPath` 返回的 `PWSTR` 是 `CoTaskMemAlloc` 分配的，
         * 用完必须 `CoTaskMemFree` 还回去（`win.rs::webview2_version_api` 同一套）。 */
        let Ok(pwstr) = (unsafe { SHGetKnownFolderPath(&id, KF_FLAG_DEFAULT, None) }) else {
            continue;
        };
        if pwstr.is_null() {
            continue;
        }
        let s = unsafe { pwstr.to_string() }.unwrap_or_default();
        unsafe { CoTaskMemFree(Some(pwstr.0 as *const core::ffi::c_void)) };
        let s = s.trim();
        if s.is_empty() {
            continue;
        }
        let p = PathBuf::from(s);
        /* 64 位上两个 ID 有可能解析到同一个目录，去重免得白跑一遍。 */
        if !out.contains(&p) {
            out.push(p);
        }
    }
    out
}

/// 归一化后的路径是否落在**给定**的可信安装根下（allowlist 判定）。
///
/// 与 `is_user_writable_dll_path` 共用同一套归一化口径（`long_path_name` +
/// `lexical_norm`），保证 root 与 target 走完全一样的规则。
///
/// ⚠ v3.0.7（M7）：**roots 改成参数**。v3.0.6 这里自己调 `trusted_install_roots()`，
/// 于是"roots 为空时不能退化成全部放行"这条规则**根本没法被测**（测试没法造出
/// 空 roots，除非去改进程级环境变量，那会污染同进程里其它并行测试）。改成吃参数
/// 之后，测试传 `&[]` 就能真的钉住它。
fn is_trusted_install_path(path: &Path, roots: &[PathBuf]) -> bool {
    if roots.is_empty() {
        /* 读不到任何 Program Files（极少见）时**不能**退化成"全部放行"，
         * 那等于把 allowlist 悄悄降级回 denylist。返回 false = 一律要求签名。
         *
         * ⚠ v3.0.7（M7）：这条分支现在**真的被测到**了 —— 见测试
         * `empty_allowlist_never_degrades_to_allow_all`，它传 `&[]` 进来。 */
        return false;
    }
    let target = norm_path(path);
    /* ⚠⚠ v3.0.7（B1'）：必须是 `norm_path_is_under`（按路径组件比），
     * 不能再用 `starts_with`（字符串前缀）—— 后者会让
     * `c:\program filesevil\mmmojo_64.dll` 判真，allowlist 被完整绕过。 */
    roots.iter().any(|r| norm_path_is_under(&target, &norm_path(r)))
}

/// 统一的路径归一化：`GetLongPathNameW` 展开 8.3 短名（**不解析**符号链接）
/// + 纯词法归一。root 与 target 必须走同一套口径，否则 `starts_with` 会因为
/// "一个展开了一个没展开"而误判（这是 v3.0.5 修掉的 bug ①）。
fn norm_path(p: &Path) -> String {
    let mut tail: Vec<std::ffi::OsString> = Vec::new();
    let mut cur = p.to_path_buf();
    let base = loop {
        if let Some(long) = long_path_name(&cur) {
            break long;
        }
        // 到根了（没有 file_name / parent）还展开不了，就原样认它。
        let Some(name) = cur.file_name().map(|n| n.to_os_string()) else {
            break cur.clone();
        };
        let Some(parent) = cur.parent().map(|x| x.to_path_buf()) else {
            break cur.clone();
        };
        if parent == cur {
            break cur.clone();
        }
        tail.push(name);
        cur = parent;
    };
    let mut out = base;
    for seg in tail.iter().rev() {
        out.push(seg);
    }
    lexical_norm(&out)
}

/// 加载前的最终裁决（v3.0.6 / B1 重做）。
///
/// `signed` = `Some(true)` 有效签名**且发布者是腾讯** / `Some(false)` 无签名、
/// 签名无效或发布者不符 / `None` 验签本身跑不起来。
///
/// # 规则：**allowlist，不是 denylist**
///
///   1. **有有效签名（且签名者 CN 在 `TENCENT_SIGNER_CNS` 白名单内，全等）→ 放行**。
///      ⚠⚠ **规则 1 完全不看路径**（`signed == Some(true)` 直接 `return Ok(())`）——
///      也就是说 CN 白名单是这一支的**唯一**防线，不存在"CN 匹配 + 路径 allowlist
///      双条件"（v3.0.6 的 doc 曾这么写，是错的，见 `verify_signed` 的注释）。
///      本机实测：微信 4.2.0.53 / QQ 9.9.37 的 `mmmojo_64.dll` 与微信 3.9 的
///      `WeChatOCR.exe` **都带有效的腾讯签名**，所以正常用户走的是这一支。
///   2. 否则（无签名 / 签名坏了 / CN 不在白名单 / 验签跑不起来）：
///      **只有归一化后落在可信安装根下才放行**（`is_trusted_install_path`，
///      路径按**组件**比较、roots 来自 `SHGetKnownFolderPath`），
///      其余**一切**路径 —— HKCU 注册表派生目录、`D:\任意目录`、UNC、
///      `\\?\` 写法、任何其它盘符、以及 **Program Files 的兄弟目录**
///      （`C:\Program FilesEvil` 之类，v3.0.6 的 `starts_with` 会误放行）
///      —— **一律拒绝**。
///
/// # 为什么必须从 denylist 翻成 allowlist
///
/// v3.0.5 的实现是"不在那 5 个坏目录里就算可信"，而 **denylist 原理上列不全**。
/// QA 实测的完整提权链（我复核成立）：
///   1. `reg add HKCU\Software\Tencent\WeChat /v InstallPath /d "D:\evil"`
///      —— HKCU 普通用户随时可写，**不需要管理员**；
///   2. 放未签名的 `D:\evil\mmmojo_64.dll`；
///   3. 放任意 `%APPDATA%\Tencent\...\extracted\WeChatOCR.exe`（`find_ocr_exe`
///      只 `is_file()`，不校验）；
///   4. 触发 OCR → `find_mmmojo` 第 1 步落空 → 第 2 步遍历 `roots()` 命中
///      `D:\evil\mmmojo_64.dll`；
///   5. 旧 `is_user_writable_dll_path` 的 denylist 只有 data_dir / APPDATA /
///      LOCALAPPDATA / TEMP / TMP / USERPROFILE\Downloads —— `D:\evil` 一个都
///      不沾 → 返回 `false`（"可信"）；
///   6. 旧 `dll_load_verdict` 记"位于可信安装目录，按可信位置放行" →
///      `Library::new` 加载未签名 DLL；
///   7. 配合 `auto_elevate` = 普通用户 → SYSTEM。
///
/// 同样的洞还有：`D:\software\WeChat`（中国用户极常见的自定义安装位置）、
/// `\\localhost\C$\Users\...\AppData\...`、任何非 C 盘路径 —— 旧实现全都放行。
///
/// ⚠ 故意**不做**"首次记哈希、后续放行"：那等于没有校验 —— 攻击者只要先放
/// 一次自己的 DLL，hash 就被记成"合法的"了。
///
/// 抽成纯函数（不吃 Win32）是为了能单测"HKCU 派生目录里的未签名 DLL 被拒绝"。
pub(crate) fn dll_load_verdict(path: &Path, signed: Option<bool>) -> Result<(), String> {
    /* 规则 1：有效签名 + 发布者匹配 → 放行（不看路径）。 */
    if signed == Some(true) {
        return Ok(());
    }
    let why = match signed {
        Some(false) => "没有有效的数字签名（可能被第三方改过 / 去签名 / 发布者不是腾讯）",
        _ => "无法验证数字签名",
    };
    /* 规则 2：**allowlist**。不在 Program Files 下 = 拒绝，没有例外。
     *
     * ⚠ 注意这里是"不在 allowlist 就拒绝"，而不是先问 denylist —
     * `is_user_writable_dll_path` 那一层现在只是**第二层纵深防御**，
     * 用来在拒绝时给出更具体的解释（"这个目录普通用户能写"）。
     *
     * ⚠ v3.0.7（L8）：roots 来自 `trusted_install_roots()`，它现在用
     * `SHGetKnownFolderPath` 而不是环境变量 —— 以前读 `ProgramFiles` env 时，
     * 攻击者 `setx ProgramFiles "C:\Program FilesEvil"` 就能把可信根整个挪走。
     *
     * ⚠ v3.0.7（B1'）：`is_trusted_install_path` 内部按**路径组件**比，
     * 不再是字符串前缀 —— 否则 `C:\Program FilesEvil\...` 会被判成在
     * `C:\Program Files` 之下，allowlist 被完整绕过。 */
    if !is_trusted_install_path(path, &trusted_install_roots()) {
        let hint = if is_user_writable_dll_path(path) {
            "它位于普通用户可写的目录"
        } else {
            "它不在受信任的安装目录（Program Files）内"
        };
        return Err(format!(
            "{} {}，且{} —— 为防止被植入恶意文件，已拒绝加载。\
             请把微信装到默认目录（C:\\Program Files）后重试。",
            path.display(),
            why,
            hint
        ));
    }
    crate::win::log(&format!(
        "wechat-ocr: {} {}，但它位于受信任的安装目录（Program Files），按可信位置放行",
        path.display(),
        why
    ));
    Ok(())
}

/// 用 `WinVerifyTrust` 校验文件的 Authenticode 签名**并核对发布者主体名**。
///
/// 返回 `Some(true)` = 已签名、证书链有效、**且签名者主体 CN 是腾讯**；
/// `Some(false)` = 没签名 / 签名坏了 / 证书链验不通 / **发布者不是腾讯**；
/// `None` = 验签本身跑不起来（拿不到证书信息等）。
///
/// ⚠ v3.0.6（L5）：原来的 doc 写"返回 `None` = 验签跑不起来"，但函数体是
/// `Some(rc == 0)` —— **永远不返回 `None`**，doc 在撒谎，`dll_load_verdict`
/// 里那个 `_ => "无法验证数字签名"` 分支因此不可达。现在把 `None` 做成真分支
/// （拿不到 signer 信息时），doc 与实现一致。
///
/// # 为什么钉发布者 CN 而不是指纹
///
/// 指纹（thumbprint）钉死会在腾讯换证书那天让**所有用户**失去微信 OCR。
/// 而 CN（证书 Subject 的 Common Name）比指纹稳得多：换证书、换 CA、换
/// 密钥长度都不影响 CN，只有公司改名才会变。
///
/// ⚠ **绝不允许"签名有效就无条件放行"**：任何带合法签名的东西（比如攻击者
/// 自己买一张代码签名证书签的 DLL）都能过 `WinVerifyTrust`。必须钉发布者，
/// 否则整条签名链等于没有。
///
/// # 钉 CN 的误伤风险与取舍（v3.0.7 / M5 重做）
///
/// ## v3.0.6 的实现与它的 doc 不一致（M4）
///
/// v3.0.6 用的是 `contains("tencent")` **子串匹配**，并且 doc 声称
/// "当前取包含匹配 + 路径 allowlist **双条件**：即使 CN 匹配，仍需满足
/// `dll_load_verdict` 的规则"。**那句话是错的**：`dll_load_verdict` 规则 1
/// 明确**不看路径**（`signed == Some(true)` 直接 `return Ok(())`），CN 匹配 →
/// `signed = Some(true)` → 规则 1 立刻放行，**根本走不到规则 2**。
/// 所以 v3.0.6 **不存在"双条件"**，CN 匹配是**唯一**防线。
///
/// ## v3.0.7（M5）：收紧成全等白名单
///
/// 子串匹配 + 唯一防线 = 攻击者只要**注册一家名称含 "tencent" 的公司**、
/// 申请一张 OV/EV 代码签名证书（CA 只验公司存在，不做名称冲突检查）、
/// 签恶意 DLL，`WinVerifyTrust` 就会通过且 CN 含 tencent → 规则 1 直接放行。
/// 成本几百到几千美元，**远低于"攻破腾讯"**。
///
/// 现在改成**全等白名单**（大小写不敏感，**不做子串匹配**）。
///
/// ## 白名单里的两个 CN 是**实测**出来的，不是猜的
///
/// 本机装了微信 4.2.0.53、QQ 9.9.37 与微信 3.9 的 OCR 组件，逐个用
/// `Get-AuthenticodeSignature` 读出来（**两个 CN 都真实存在于本机**）：
///
/// | 文件 | 签名状态 | CN |
/// |---|---|---|
/// | `D:\software\Weixin\4.2.0.53\mmmojo_64.dll` | Valid | `Tencent Technology (Shenzhen) Company Limited` |
/// | `D:\software\QQ\...\resources\app\mmmojo_64.dll` | Valid | 同上 |
/// | `D:\software\Weixin\4.2.0.53\Weixin.dll` / `WeixinExt.exe` / `WeixinUpdate.exe` / `XNet.dll` | Valid | 同上 |
/// | `%APPDATA%\QuickAchieve\wechat-ocr\WeChatOCR.exe`（3.9） | Valid | 同上 |
/// | `%APPDATA%\QuickAchieve\wechat-ocr\mmmojo_64.dll`（3.9） | Valid | `Tencent Technology(Shenzhen) Company Limited` ← **括号前没有空格** |
///
/// ⚠⚠ 最后一行是关键：**同一家公司、同一个法务名称，证书里的 CN 串有两种写法**
/// （差一个空格）。这正是"不能凭空猜一个 CN 就上全等白名单"的实证理由 ——
/// 只写一个会让另一批用户直接失去微信 OCR。
///
/// **因此：真实微信 DLL 确实带腾讯签名**（这是主理人点名要查的事实），
/// 规则 2（未签名但在 Program Files 下放行）对**当前**微信版本并不是必需的；
/// 但它仍是老版本 / 第三方打包的兜底，且删掉它需要产品侧决策，**本轮按裁定保留**。
///
/// ## 仍然**绝不允许**"签名有效就无条件放行"
///
/// 任何带合法签名的东西（攻击者自己买的代码签名证书）都能过 `WinVerifyTrust`。
/// 必须钉发布者，否则整条签名链等于没有。
///
/// ⚠ **不做吊销检查**（`WTD_REVOKE_NONE` + `WTD_CACHE_ONLY_URL_RETRIEVAL`）：
///   · 吊销检查要联网，离线机器上会卡住 OCR 启动；
///   · 微信升级会换证书，查全链吊销会误伤正常用户。
///
/// # 返回值口径（v3.0.7 修正）
///
/// `Some(true)` 只在 **签名有效 且 CN 在白名单内（全等）** 时给出。
/// CN 取不到（证书里没有 CN 属性）时返回 `None` —— **不退回 OU/O**，
/// 见 `signer_cn` 的注释。
fn verify_signed(path: &Path) -> Option<bool> {
    use windows::Win32::Foundation::HWND;
    use windows::Win32::Security::WinTrust::{
        WinVerifyTrust, WINTRUST_ACTION_GENERIC_VERIFY_V2, WINTRUST_DATA, WINTRUST_DATA_0,
        WINTRUST_FILE_INFO, WTD_CACHE_ONLY_URL_RETRIEVAL, WTD_CHOICE_FILE, WTD_REVOKE_NONE,
        WTD_STATEACTION_IGNORE, WTD_UI_NONE, WTD_UICONTEXT_EXECUTE,
    };

    let wide_path: Vec<u16> = path
        .as_os_str()
        .encode_wide()
        .chain(std::iter::once(0))
        .collect();
    let rc = unsafe {
        let mut file_info = WINTRUST_FILE_INFO {
            cbStruct: std::mem::size_of::<WINTRUST_FILE_INFO>() as u32,
            pcwszFilePath: windows::core::PCWSTR(wide_path.as_ptr()),
            hFile: windows::Win32::Foundation::HANDLE::default(),
            pgKnownSubject: std::ptr::null_mut(),
        };
        let mut data = WINTRUST_DATA {
            cbStruct: std::mem::size_of::<WINTRUST_DATA>() as u32,
            pPolicyCallbackData: std::ptr::null_mut(),
            pSIPClientData: std::ptr::null_mut(),
            dwUIChoice: WTD_UI_NONE,
            fdwRevocationChecks: WTD_REVOKE_NONE,
            dwUnionChoice: WTD_CHOICE_FILE,
            Anonymous: WINTRUST_DATA_0 {
                pFile: &mut file_info as *mut WINTRUST_FILE_INFO,
            },
            // IGNORE：不保留状态句柄，省掉必须成对的 STATEACTION_CLOSE
            dwStateAction: WTD_STATEACTION_IGNORE,
            hWVTStateData: windows::Win32::Foundation::HANDLE::default(),
            pwszURLReference: windows::core::PWSTR::null(),
            dwProvFlags: WTD_CACHE_ONLY_URL_RETRIEVAL,
            dwUIContext: WTD_UICONTEXT_EXECUTE,
            pSignatureSettings: std::ptr::null_mut(),
        };
        let mut action = WINTRUST_ACTION_GENERIC_VERIFY_V2;
        WinVerifyTrust(
            HWND::default(),
            &mut action as *mut _,
            &mut data as *mut WINTRUST_DATA as *mut c_void,
        )
    };
    // 0 = ERROR_SUCCESS；TRUST_E_NOSIGNATURE / TRUST_E_BAD_DIGEST 等都是非 0。
    if rc != 0 {
        return Some(false);
    }
    /* ⚠ v3.0.6（L5）：签名验通了还不够，**必须核对发布者**。
     * 否则攻击者自己买一张代码签名证书就能让任意 DLL 通过。
     *
     * ⚠⚠ v3.0.7（M5）：从 `contains("tencent")` 子串匹配改成**全等白名单**。
     * 子串匹配 + 规则 1 不看路径 = 攻击者注册一家名称含 "tencent" 的公司、
     * 买一张 OV/EV 代码签名证书就能让恶意 DLL 通过（CA 只验公司存在，
     * 不做名称冲突检查）。白名单里的 CN 是**从本机真实微信 / QQ 二进制里实测
     * 出来的**，见 `TENCENT_SIGNER_CNS` 的注释。 */
    let cn = signer_cn(path)?;
    if !cn_in_allowlist(&cn) {
        crate::win::log(&format!(
            "wechat-ocr: {} 的签名有效，但发布者 CN 不在白名单内（实际 CN：{cn}）—— \
             按不可信处理。若这是腾讯的新主体，请把该 CN 补进 wechat_ocr.rs 的 \
             TENCENT_SIGNER_CNS（必须全等，不要改成子串匹配）",
            path.display()
        ));
        return Some(false);
    }
    Some(true)
}

/// 允许放行的签名者 CN —— **全等匹配**（大小写不敏感，**不做子串匹配**）。
///
/// ⚠⚠ v3.0.7（M5）：这两个串是**实测**出来的，不是猜的。本机逐个用
/// `Get-AuthenticodeSignature` 读真实签名：
///
/// | 文件 | CN |
/// |---|---|
/// | `D:\software\Weixin\4.2.0.53\mmmojo_64.dll`（微信 4.2） | `Tencent Technology (Shenzhen) Company Limited` |
/// | `D:\software\QQ\versions\9.9.37-54395\resources\app\mmmojo_64.dll` | 同上 |
/// | `D:\software\Weixin\4.2.0.53\{Weixin.dll,WeixinExt.exe,WeixinUpdate.exe,XNet.dll}` | 同上 |
/// | `%APPDATA%\QuickAchieve\wechat-ocr\WeChatOCR.exe`（微信 3.9 OCR） | 同上 |
/// | `%APPDATA%\QuickAchieve\wechat-ocr\mmmojo_64.dll`（微信 3.9 OCR） | `Tencent Technology(Shenzhen) Company Limited` |
///
/// ⚠ **最后一行括号前没有空格** —— 同一家公司、同一个法务名称，证书里的 CN 串
/// 有两种写法。**只写一个会让另一批用户直接失去微信 OCR**，所以两个都必须留。
///
/// # 将来要加新 CN 时
///
/// 1. 先用 `Get-AuthenticodeSignature` 从**真实**二进制里读出 CN（不要凭印象写）；
/// 2. 全等加进这张表（小写）；
/// 3. **绝不要**改回 `contains` 子串匹配 —— 那等于把 M5 修掉的提权面放回来。
const TENCENT_SIGNER_CNS: &[&str] = &[
    "tencent technology (shenzhen) company limited",
    "tencent technology(shenzhen) company limited",
];

/// 签名者 CN 是否在白名单内 —— **全等**匹配（大小写不敏感）。
///
/// ⚠⚠ v3.0.7（M5-T2）：抽成独立函数的**唯一**理由是让测试能真的测到它。
/// 原来判定是 `verify_signed` 里内联的
/// `TENCENT_SIGNER_CNS.iter().any(|w| *w == cn_lc)`，测试只能**复刻**一份表达式
/// 去验 —— 那测的是"测试自己写的比较逻辑"，把生产代码改回 `contains`
/// 测试照样绿（第一版实测如此）。抽出来之后测试调的就是生产判据本身。
///
/// # 为什么必须全等而不是 `contains`
///
/// `contains("tencent")` 之下，攻击者只要注册一家名称里含 `tencent` 的公司
/// （CA 只验公司存在，不验它是不是腾讯）就能签发有效证书并通过校验。
/// 全等把门槛提到"冒充腾讯的法定名称"—— 那在 CA 的组织验证阶段就会被拒
/// （工商不允许同名公司）。
pub(crate) fn cn_in_allowlist(cn: &str) -> bool {
    let cn_lc = cn.to_ascii_lowercase();
    TENCENT_SIGNER_CNS.iter().any(|w| *w == cn_lc)
}

/// 取签名者的证书主体名（`CryptQueryObject` + `CryptMsgGetParam` +
/// `CertFindCertificateInStore` + `CertGetNameStringW`，拿 CN）。
///
/// 拿不到（没签名 / API 失败 / 缓冲区不够 / store 里找不到那张证书）返回
/// `None` —— 这就是 `verify_signed` 里那个**真** `None` 分支（v3.0.6 之前
/// 它不可达，因为函数体是 `Some(rc == 0)`）。
///
/// ⚠ 全部用 windows crate 的**类型化** API（`CMSG_SIGNER_INFO` /
/// `CERT_INFO` 都是现成结构体），**不手写 `#[repr(C)]` 裸结构去 reinterpret**
/// —— 那类代码一旦字段顺序记错就是内存安全问题，而且编译器不会报。
/// 取签名者证书的 **CN 属性**（`CryptQueryObject` + `CryptMsgGetParam` +
/// `CertFindCertificateInStore` + `CertGetNameStringW`，只取 `2.5.4.3`）。
///
/// 拿不到（没签名 / API 失败 / 缓冲区不够 / store 里找不到那张证书 /
/// **证书里根本没有 CN 属性**）返回 `None` —— 这就是 `verify_signed` 里那个
/// **真** `None` 分支（v3.0.6 之前它不可达，因为函数体是 `Some(rc == 0)`）。
///
/// # ⚠⚠ v3.0.7（M5）：为什么从 `CERT_NAME_SIMPLE_DISPLAY_TYPE` 换成
/// `CERT_NAME_ATTR_TYPE` + `szOID_COMMON_NAME`
///
/// v3.0.6 用的是 `CERT_NAME_SIMPLE_DISPLAY_TYPE`，它给的是"最适合显示的那个
/// 名字" —— **有 CN 用 CN，没有才退到 OU / O**。也就是说攻击者只要构造一张
/// **没有 CN、只有 `O=Tencent Fake Ltd`** 的证书，就能让 `signer_cn`
/// 返回一个含 "tencent" 的串，v3.0.6 的 `contains("tencent")` 当场命中放行。
///
/// 现在用 `CERT_NAME_ATTR_TYPE` + `pvTypePara = szOID_COMMON_NAME("2.5.4.3")`，
/// 它**只**返回 CN 这一个属性的值；证书里没有 CN 就返回空串 → 这里返回 `None`
/// → `verify_signed` 给出 `None` → `dll_load_verdict` 只能走规则 2（必须在
/// Program Files 下）。**OU/O 退路被彻底堵掉。**
///
/// ⚠ 全部用 windows crate 的**类型化** API（`CMSG_SIGNER_INFO` /
/// `CERT_INFO` 都是现成结构体），**不手写 `#[repr(C)]` 裸结构去 reinterpret**
/// —— 那类代码一旦字段顺序记错就是内存安全问题，而且编译器不会报。
fn signer_cn(path: &Path) -> Option<String> {
    use windows::Win32::Security::Cryptography::{
        CertCloseStore, CertFindCertificateInStore, CertFreeCertificateContext,
        CertGetNameStringW, CryptMsgGetParam, CryptQueryObject, CERT_FIND_SUBJECT_CERT,
        CERT_INFO, CERT_NAME_ATTR_TYPE, CERT_QUERY_CONTENT_FLAG_PKCS7_SIGNED_EMBED,
        CERT_QUERY_FORMAT_FLAG_BINARY, CERT_QUERY_OBJECT_FILE, CMSG_SIGNER_INFO,
        CMSG_SIGNER_INFO_PARAM, CRYPT_INTEGER_BLOB, PKCS_7_ASN_ENCODING, X509_ASN_ENCODING,
        szOID_COMMON_NAME,
    };

    let wide_path: Vec<u16> = path
        .as_os_str()
        .encode_wide()
        .chain(std::iter::once(0))
        .collect();

    unsafe {
        /* ① 打开文件里的 PKCS#7 签名块，拿到 store 句柄与 msg 句柄。 */
        let mut store = windows::Win32::Security::Cryptography::HCERTSTORE::default();
        let mut msg: *mut c_void = std::ptr::null_mut();
        let r = CryptQueryObject(
            CERT_QUERY_OBJECT_FILE,
            windows::core::PCWSTR(wide_path.as_ptr()).as_ptr() as *const c_void,
            CERT_QUERY_CONTENT_FLAG_PKCS7_SIGNED_EMBED,
            CERT_QUERY_FORMAT_FLAG_BINARY,
            0,
            None,
            None,
            None,
            Some(&mut store),
            Some(&mut msg),
            None,
        );
        if r.is_err() || msg.is_null() {
            let _ = CertCloseStore(Some(store), 0);
            return None;
        }

        /* ② 先问长度，再取 `CMSG_SIGNER_INFO` 本体（两段式是这套 API 的惯例）。 */
        let mut cb: u32 = 0;
        if CryptMsgGetParam(msg, CMSG_SIGNER_INFO_PARAM, 0, None, &mut cb).is_err() || cb == 0 {
            let _ = CertCloseStore(Some(store), 0);
            return None;
        }
        let mut buf = vec![0u8; cb as usize];
        if CryptMsgGetParam(
            msg,
            CMSG_SIGNER_INFO_PARAM,
            0,
            Some(buf.as_mut_ptr() as *mut c_void),
            &mut cb,
        )
        .is_err()
        {
            let _ = CertCloseStore(Some(store), 0);
            return None;
        }
        /* 缓冲区是按 API 报告的长度分配的，且 `CMSG_SIGNER_INFO` 是 `repr(C)`，
         * 这里只读它、不改写，字段由 windows crate 的定义保证布局正确。 */
        let info = &*(buf.as_ptr() as *const CMSG_SIGNER_INFO);

        /* ③ 按 signer 的 issuer + serial 在 store 里定位那张叶子证书。 */
        let find = CERT_INFO {
            Issuer: CRYPT_INTEGER_BLOB {
                cbData: info.Issuer.cbData,
                pbData: info.Issuer.pbData,
            },
            SerialNumber: CRYPT_INTEGER_BLOB {
                cbData: info.SerialNumber.cbData,
                pbData: info.SerialNumber.pbData,
            },
            ..Default::default()
        };
        let cert = CertFindCertificateInStore(
            store,
            // 这两个常量本身已经是 `CERT_QUERY_ENCODING_TYPE`（windows 0.62 把
            // 编码类型做成了 newtype），**不能**再 `as u32` 强转。
            X509_ASN_ENCODING | PKCS_7_ASN_ENCODING,
            0,
            CERT_FIND_SUBJECT_CERT,
            Some(&find as *const CERT_INFO as *const c_void),
            None,
        );
        if cert.is_null() {
            let _ = CertCloseStore(Some(store), 0);
            return None;
        }

        /* ④ **只**取 CN 属性（OID `2.5.4.3`）。
         *
         * ⚠ v3.0.7（M5）：不能用 `CERT_NAME_SIMPLE_DISPLAY_TYPE` —— 它在没有 CN
         * 时会退到 OU / O，攻击者构造"无 CN、只有 O=Tencent Fake Ltd"的证书就能
         * 混过去。`CERT_NAME_ATTR_TYPE` + `pvTypePara = szOID_COMMON_NAME` 只返回
         * CN 这一个属性，没有就是空串。
         *
         * `pvTypePara` 要传 OID 字符串的指针（`szOID_COMMON_NAME` 本身就是
         * `PCSTR`，指向一个以 NUL 结尾的静态串）。 */
        let mut name_buf = [0u16; 256];
        let n = CertGetNameStringW(
            cert,
            CERT_NAME_ATTR_TYPE,
            0,
            Some(szOID_COMMON_NAME.as_ptr() as *const c_void),
            Some(&mut name_buf[..]),
        );
        let _ = CertFreeCertificateContext(Some(cert));
        let _ = CertCloseStore(Some(store), 0);
        if n <= 1 {
            /* n == 0 = 失败；n == 1 = 只有结尾 NUL（**证书里没有 CN 属性**）。
             * 两种都返回 `None` —— 绝不退回 OU/O。 */
            return None;
        }
        /* ⚠ v3.0.7（L12）：**缓冲区不足必须显式判失败**，不能静默截断。
         *
         * `CertGetNameStringW` 的返回值是"需要的字符数（含结尾 NUL）"。当它大于
         * 缓冲区容量时，MSDN 说缓冲区内容**未定义**（实测是全 0）。原来的写法是
         * `let len = (n as usize).saturating_sub(1).min(name_buf.len());` ——
         * `.min()` 确实挡住了**越界读**（不会 panic，安全上是 fail-closed 的），
         * 但语义错了：它会拿一段被截断 / 全 NUL 的内容当成"真实 CN"返回
         * `Some("...")`，而调用方无从区分"这就是完整 CN"与"这是截断产物"。
         *
         * 当前 CN 只有 45 字符、缓冲区 256，实际不触发；但这是个**只会在异常
         * 证书上才暴露**的隐患 —— 到那时白名单全等匹配必然失败（fail-closed），
         * 用户看到的是"微信 OCR 突然不认了"，而日志里看不出真实原因。
         * 明确 `return None` 让 `verify_signed` 走"无法验证签名"分支，日志能说清。 */
        if (n as usize) > name_buf.len() {
            crate::win::log_sync(&format!(
                "wechat-ocr: 签名者 CN 长度 {n} 超出缓冲区 {} —— 按\"无法验证\"处理",
                name_buf.len()
            ));
            return None;
        }
        // 返回值含结尾 NUL，去掉它。
        let len = (n as usize).saturating_sub(1).min(name_buf.len());
        let cn = String::from_utf16_lossy(&name_buf[..len]);
        let cn = cn.trim();
        if cn.is_empty() {
            return None;
        }
        Some(cn.to_string())
    }
}

/// 加载前的一整套校验：验签 + 路径裁决。给 `Engine::start` 和 `probe()` 共用。
pub(crate) fn verify_dll_loadable(path: &Path) -> Result<(), String> {
    let signed = verify_signed(path);
    dll_load_verdict(path, signed)
}

/// ⚠ v3.0.6（M2）：**`WeChatOCR.exe` 与 DLL 是同一个信任边界，必须走同一套裁决。**
///
/// # 为什么 exe 之前零校验是个真洞
///
/// `detect()` 找到的 exe 来自 `%APPDATA%\Tencent\...\extracted\WeChatOCR.exe`
/// 或 `data_dir/wechat-ocr/WeChatOCR.exe` —— **两个都是普通用户可写的目录**，
/// 而 `find_ocr_exe()` 只做 `is_file()`、不校验任何东西。`Engine::start` 把它
/// 当 `PARAM_EXE_PATH` 交给 mmmojo 去**启动**（`on_launch_failed` 的日志证明
/// 确实会启）。
///
/// 推演（与 B1 同一类 EoP）：恶意 exe 放进上述目录 + 旁边放一份**从真微信拷来的
/// 带合法签名** `mmmojo_64.dll` → DLL 侧 `verify_dll_loadable` 通过（signed）
/// → 提权后的 QuickAchieve **spawn 攻击者的 exe**。所以只修 DLL 不修 exe 等于
/// 白做。
///
/// # 为什么复用 `dll_load_verdict` 而不是复制一份
///
/// 两者的判据完全一样（签名 + allowlist），复制一份逻辑必然漂移 —— 哪天有人
/// 只改了 DLL 那份，exe 这条路就悄悄回到"无校验"。所以这里只是把参数换掉，
/// 裁决函数本身只有一份。
pub(crate) fn verify_exe_loadable(path: &Path) -> Result<(), String> {
    let signed = verify_signed(path);
    verify_exe_loadable_with(path, signed)
}

/// `verify_exe_loadable` 的**可注入**版本：把"验签结果"当参数传进来。
///
/// ⚠⚠ v3.0.7（M8）：这个函数存在的**唯一**理由是让测试能做**真对拍**。
///
/// v3.0.6 / v3.0.7 前两版里，`exe_goes_through_the_same_verdict_as_dll` 写的是
///
/// ```text
/// assert_eq!(dll_load_verdict(&trusted_exe, signed).is_ok(),
///            dll_load_verdict(&trusted_exe, signed).is_ok());
/// ```
///
/// —— 同一个表达式跟自己比，**恒真、零信息量**。QA 实测：把 `dll_load_verdict`
/// 的拒绝文案整个改掉、把 `verify_exe_loadable` 的 `.replace()` 删掉，这条测试
/// **照样绿**。
///
/// 根因是：`verify_exe_loadable` 内部自己去调 `verify_signed`，外部**无法**把
/// 一个指定的 `signed` 喂进去，于是测试只能拿同一个函数自己比自己。拆出
/// `signed` 参数之后，测试就能拿**两个不同的函数**、喂**同一个输入**、比**结果
/// 必须一致** —— 这才是对拍。
pub(crate) fn verify_exe_loadable_with(path: &Path, signed: Option<bool>) -> Result<(), String> {
    /* 复用同一个裁决函数：exe 与 dll 的 allowlist / 签名要求完全相同。 */
    dll_load_verdict(path, signed).map_err(|e| e.replace("恶意文件", "恶意程序"))
}

/* ------------------------------------------------------------------ */
/* 启停                                                                 */
/* ------------------------------------------------------------------ */

impl Engine {
    fn start(install: Install) -> Result<Self, String> {
        let lib_path = install
            .lib_dir
            .join("mmmojo_64.dll");
        let lib_path = if lib_path.is_file() {
            lib_path
        } else {
            install.lib_dir.join("mmmojo.dll")
        };
        /* ⚠ v3.0.5：**加载前必须过一遍签名 / 路径裁决**。
         *
         * 以前是 `Library::new` 之后直接 `lib.get` + transmute 13 个符号，
         * **零校验**。而 `detect()` 的搜索路径里有三处是普通用户完全可控的
         * （`%APPDATA%\QuickAchieve\wechat-ocr`、`%APPDATA%\Tencent`、
         * 调试逃生口指定目录），`find_mmmojo()` 更是"递归 4 层、第一个命中即用"。
         * 往 `%APPDATA%\QuickAchieve\wechat-ocr\` 放一个 `mmmojo_64.dll`，
         * 下次 OCR 就会加载并执行它 —— 配合 `auto_elevate`（计划任务以最高
         * 权限启动）就是普通用户 → SYSTEM 的权限提升。
         *
         * 同项目里 `onnxruntime.dll`（`src/aimodels.rs::runtime_ready`）早就做了
         * SHA256 + 精确字节数校验；微信这个 DLL 是第三方随微信安装的，**没法预知
         * 哈希**，所以改用"代码签名 + 路径可信度"两层（见 `dll_load_verdict`）。 */
        verify_dll_loadable(&lib_path)?;
        /* ⚠ v3.0.6（M2）：**exe 同样要过裁决**，而且必须在 `set_param`
         * 把它交出去之前。
         *
         * 以前 exe 零校验：它来自 `%APPDATA%\Tencent\...\extracted\` 或
         * `data_dir/wechat-ocr/`，两个都是普通用户可写的目录，而 `find_ocr_exe`
         * 只做 `is_file()`。攻击者放一份自己的 exe + 旁边放一份从真微信拷来的
         * 带合法签名的 `mmmojo_64.dll`，DLL 那道门是过的，然后提权后的本进程
         * 就去 **spawn 攻击者的 exe** —— 同一个信任边界，只修一半等于没修。 */
        verify_exe_loadable(&install.exe)?;
        let lib = unsafe { Library::new(&lib_path) }
            .map_err(|e| format!("加载 {} 失败：{e}", lib_path.display()))?;
        // 逐个取符号；每个类型单独 transmute，避免把不同 fn 指针混在一个泛型里。
        let initialize = unsafe {
            *lib.get::<unsafe extern "C" fn(i32, *const *const c_char)>(
                b"InitializeMMMojo\0",
            )
            .map_err(|e| format!("mmmojo 缺少 InitializeMMMojo：{e}"))?
        };
        let create_env = unsafe {
            *lib.get::<unsafe extern "C" fn() -> Handle>(b"CreateMMMojoEnvironment\0")
                .map_err(|e| format!("mmmojo 缺少 CreateMMMojoEnvironment：{e}"))?
        };
        let set_cb = unsafe {
            *lib.get::<unsafe extern "C" fn(Handle, i32, Handle)>(
                b"SetMMMojoEnvironmentCallbacks\0",
            )
            .map_err(|e| format!("mmmojo 缺少 SetMMMojoEnvironmentCallbacks：{e}"))?
        };
        let set_param = unsafe {
            *lib.get::<unsafe extern "C" fn(Handle, i32, usize)>(
                b"SetMMMojoEnvironmentInitParams\0",
            )
            .map_err(|e| format!("mmmojo 缺少 SetMMMojoEnvironmentInitParams：{e}"))?
        };
        let append_switch = unsafe {
            *lib.get::<unsafe extern "C" fn(Handle, *const c_char, *const u16)>(
                b"AppendMMSubProcessSwitchNative\0",
            )
            .map_err(|e| format!("mmmojo 缺少 AppendMMSubProcessSwitchNative：{e}"))?
        };
        let start = unsafe {
            *lib.get::<unsafe extern "C" fn(Handle)>(b"StartMMMojoEnvironment\0")
                .map_err(|e| format!("mmmojo 缺少 StartMMMojoEnvironment：{e}"))?
        };
        let stop = unsafe {
            *lib.get::<unsafe extern "C" fn(Handle)>(b"StopMMMojoEnvironment\0")
                .map_err(|e| format!("mmmojo 缺少 StopMMMojoEnvironment：{e}"))?
        };
        let remove_env = unsafe {
            *lib.get::<unsafe extern "C" fn(Handle)>(b"RemoveMMMojoEnvironment\0")
                .map_err(|e| format!("mmmojo 缺少 RemoveMMMojoEnvironment：{e}"))?
        };
        let get_read = unsafe {
            *lib.get::<unsafe extern "C" fn(Handle, *mut u32) -> *const c_void>(
                b"GetMMMojoReadInfoRequest\0",
            )
            .map_err(|e| format!("mmmojo 缺少 GetMMMojoReadInfoRequest：{e}"))?
        };
        let remove_read = unsafe {
            *lib.get::<unsafe extern "C" fn(Handle)>(b"RemoveMMMojoReadInfo\0")
                .map_err(|e| format!("mmmojo 缺少 RemoveMMMojoReadInfo：{e}"))?
        };
        let create_write = unsafe {
            *lib.get::<unsafe extern "C" fn(i32, u8, u32) -> Handle>(
                b"CreateMMMojoWriteInfo\0",
            )
            .map_err(|e| format!("mmmojo 缺少 CreateMMMojoWriteInfo：{e}"))?
        };
        let get_write_request = unsafe {
            *lib.get::<unsafe extern "C" fn(Handle, u32) -> *mut c_void>(
                b"GetMMMojoWriteInfoRequest\0",
            )
            .map_err(|e| format!("mmmojo 缺少 GetMMMojoWriteInfoRequest：{e}"))?
        };
        let send_write = unsafe {
            *lib.get::<unsafe extern "C" fn(Handle, Handle) -> u8>(b"SendMMMojoWriteInfo\0")
                .map_err(|e| format!("mmmojo 缺少 SendMMMojoWriteInfo：{e}"))?
        };

        let api = Arc::new(Api {
            _lib: lib,
            initialize,
            create_env,
            set_cb,
            set_param,
            append_switch,
            start,
            stop,
            remove_env,
            get_read,
            remove_read,
            create_write,
            get_write_request,
            send_write,
        });
        let (tx, rx) = channel();
        let ctx = Box::into_raw(Box::new(Ctx {
            api: api.clone(),
            tx: tx.clone(),
            connected: AtomicBool::new(false),
            inflight: AtomicUsize::new(0),
            closing: AtomicBool::new(false),
        }));

        unsafe {
            (api.initialize)(0, std::ptr::null());
            let env = (api.create_env)();
            if env.is_null() {
                /* ⚠ 这个释放点是**安全**的：此时 `set_cb` 还没调过，DLL 根本
                 * 不知道 `ctx` 的存在，没有任何回调能拿到它。 */
                drop(Box::from_raw(ctx));
                return Err("CreateMMMojoEnvironment 失败（微信 OCR 环境起不来）".into());
            }
            (api.set_cb)(env, 0, ctx as Handle);
            (api.set_cb)(env, CB_READ_PUSH, on_read as ReadCb as Handle);
            (api.set_cb)(env, CB_READ_PULL, on_read as ReadCb as Handle);
            (api.set_cb)(env, CB_READ_SHARED, on_read as ReadCb as Handle);
            (api.set_cb)(env, CB_REMOTE_CONNECT, on_connect as ConnectCb as Handle);
            (api.set_cb)(env, CB_REMOTE_DISCONNECT, on_disconnect as VoidCb as Handle);
            (api.set_cb)(env, CB_REMOTE_LAUNCHED, on_noop as VoidCb as Handle);
            (api.set_cb)(env, CB_REMOTE_LAUNCH_FAILED, on_launch_failed as FailCb as Handle);
            (api.set_cb)(env, CB_REMOTE_MOJO_ERROR, on_mojo_error as ErrorCb as Handle);

            (api.set_param)(env, PARAM_HOST_PROCESS, 1);
            let exe_w = wide(install.exe.to_string_lossy().as_ref());
            (api.set_param)(env, PARAM_EXE_PATH, exe_w.as_ptr() as usize);
            let key = b"user-lib-dir\0";
            let val = wide(install.lib_dir.to_string_lossy().as_ref());
            (api.append_switch)(env, key.as_ptr() as *const c_char, val.as_ptr());
            (api.start)(env);

            let deadline = Instant::now() + Duration::from_secs(12);
            while !(*ctx).connected.load(Ordering::SeqCst) {
                if Instant::now() >= deadline {
                    /* ⚠⚠ v3.0.5：这里以前是 `stop` → `remove_env` →
                     * `drop(Box::from_raw(ctx))` 一步到位，而**回调在此之前已经
                     * 全部注册**（上面那 9 行 `set_cb`），`ctx` 就是它们的 user 指针。
                     * `stop` / `remove_env` 并不保证 DLL 的回调线程已经退出
                     * （mmmojo 是微信的私有 ABI，没有文档承诺这一点），于是：
                     *   ① 释放 `Ctx` → 任何在飞的 `on_read` / `on_connect` UAF；
                     *   ② `return Err` 触发 `Arc<Api>` drop → `Library` drop →
                     *      `FreeLibrary` → DLL 回调线程在**已释放的代码页**上执行。
                     * 触发条件就是这条错误消息自己写的场景：安全软件拦截、微信正在
                     * 更新、微信未登录、进程被挂起 —— 桌面环境的常态。
                     *
                     * 现在交给 `teardown_ctx`：先注销、等静默（2 秒上限），
                     * 等不到就 `mem::forget`（泄漏几十字节换绝对安全）。 */
                    teardown_ctx(&api, env, ctx);
                    return Err("微信 OCR 子进程 12 秒内没有连上（可能被安全软件拦住）".into());
                }
                std::thread::sleep(Duration::from_millis(50));
            }

            Ok(Engine {
                api,
                env,
                ctx,
                rx,
                next_task: 1,
                _install: install,
                _wide: vec![exe_w, val],
            })
        }
    }

    fn recognize(&mut self, png: &[u8], timeout: Duration) -> Result<String, String> {
        let dir = std::env::temp_dir();
        let ext = if png.starts_with(&[0xFF, 0xD8, 0xFF]) { "jpg" } else { "png" };
        let path = dir.join(format!(
            // 前缀带上产品名：这是落在用户 %TEMP% 里的文件，出问题时用户/工具
            // 一眼能看出是谁写的（QA 那边叫 QuickAchieve-wechat-*）。
            "InputPlus-wechat-{}-{}.{ext}",
            std::process::id(),
            self.next_task
        ));
        std::fs::write(&path, png).map_err(|e| format!("写临时图片失败：{e}"))?;
        let task = self.next_task;
        self.next_task = if self.next_task >= 32 { 1 } else { self.next_task + 1 };

        let req = encode_request(task as i32, &path.to_string_lossy());
        let deadline = Instant::now() + timeout;
        let result = unsafe {
            let wi = (self.api.create_write)(METHOD_PUSH, 0, REQUEST_ID_OCR_PUSH);
            if wi.is_null() {
                Err("CreateMMMojoWriteInfo 失败".to_string())
            } else {
                let buf = (self.api.get_write_request)(wi, req.len() as u32);
                if buf.is_null() {
                    Err("GetMMMojoWriteInfoRequest 返回空".to_string())
                } else {
                    std::ptr::copy_nonoverlapping(req.as_ptr(), buf as *mut u8, req.len());
                    let ok = (self.api.send_write)(self.env, wi) != 0;
                    if !ok {
                        Err("SendMMMojoWriteInfo 失败（微信 OCR 管道断了）".to_string())
                    } else {
                        wait_response(self, task as i32, deadline)
                    }
                }
            }
        };
        let _ = std::fs::remove_file(&path);
        result
    }
}

fn wait_response(engine: &Engine, task: i32, deadline: Instant) -> Result<String, String> {
    // 回调把响应塞进 channel；Engine 持有唯一的接收端。识别是串行化的
    // （外层 Mutex），队列里不会有别的任务的响应。
    let rx = &engine.rx;
    let mut saw_empty = false;
    loop {
        let left = deadline.saturating_duration_since(Instant::now());
        if left.is_zero() {
            if saw_empty {
                return Ok(String::new()); // 图里确实没有字
            }
            return Err("微信 OCR 超时（20 秒没有返回）".into());
        }
        match rx.recv_timeout(left.min(Duration::from_millis(200))) {
            Ok(bytes) => {
                if bytes.len() <= 10 {
                    /* 微信先回一个 6 字节的「收到」ack（type=1/task/err=0），
                     * 真正的结果在后面；Python 封装同样用 >10 过滤。 */
                    continue;
                }
                if let Some((id, err, text)) = decode_response(&bytes) {
                    if id != task {
                        continue; // 上一轮迟到的响应
                    }
                    if err != 0 {
                        return Err(format!("微信 OCR 返回错误码 {err}"));
                    }
                    if !text.trim().is_empty() {
                        return Ok(text);
                    }
                    saw_empty = true;
                }
            }
            Err(std::sync::mpsc::RecvTimeoutError::Timeout) => continue,
            Err(std::sync::mpsc::RecvTimeoutError::Disconnected) => {
                return Err("微信 OCR 管道已断开".into())
            }
        }
    }
}

/* ------------------------------------------------------------------ */
/* protobuf（只覆盖用到的字段）                                          */
/* ------------------------------------------------------------------ */

fn put_varint(out: &mut Vec<u8>, mut n: u64) {
    loop {
        let b = (n & 0x7f) as u8;
        n >>= 7;
        if n == 0 {
            out.push(b);
            break;
        }
        out.push(b | 0x80);
    }
}

fn encode_request(task: i32, path: &str) -> Vec<u8> {
    let mut pic = Vec::new();
    pic.push(0x0a); // PicPaths.pic_path = 1
    put_varint(&mut pic, path.len() as u64);
    pic.extend_from_slice(path.as_bytes());

    let mut out = Vec::new();
    out.push(0x08); // unknow = 1
    put_varint(&mut out, 0);
    out.push(0x10); // task_id = 2
    put_varint(&mut out, task as u64);
    out.push(0x1a); // pic_path = 3
    put_varint(&mut out, pic.len() as u64);
    out.extend_from_slice(&pic);
    out
}

fn get_varint(b: &[u8], i: &mut usize) -> Option<u64> {
    let mut n = 0u64;
    let mut shift = 0;
    loop {
        let byte = *b.get(*i)?;
        *i += 1;
        n |= ((byte & 0x7f) as u64) << shift;
        if byte & 0x80 == 0 {
            return Some(n);
        }
        shift += 7;
        if shift >= 64 {
            return None;
        }
    }
}

/// 解析 `OcrResponse`：返回 `(task_id, err_code, 文本)`。
fn decode_response(b: &[u8]) -> Option<(i32, i32, String)> {
    let mut i = 0usize;
    let mut task = 0i32;
    let mut err = 0i32;
    let mut lines: Vec<String> = Vec::new();
    while i < b.len() {
        let key = get_varint(b, &mut i)?;
        let field = key >> 3;
        let wire = key & 7;
        match (field, wire) {
            (2, 0) => task = get_varint(b, &mut i)? as i32,
            (3, 0) => err = get_varint(b, &mut i)? as i32,
            (4, 2) => {
                let n = get_varint(b, &mut i)? as usize;
                let sub = b.get(i..i + n)?;
                collect_result(sub, &mut lines);
                i += n;
            }
            (1, 0) | (1, 2) => skip_field(b, &mut i, wire)?,
            (_, 0) => {
                let _ = get_varint(b, &mut i)?;
            }
            (_, 1) => i += 8,
            (_, 2) => {
                let n = get_varint(b, &mut i)? as usize;
                i += n;
            }
            (_, 5) => i += 4,
            _ => return None,
        }
        if i > b.len() {
            return None;
        }
    }
    Some((task, err, lines.join("\n")))
}

fn skip_field(b: &[u8], i: &mut usize, wire: u64) -> Option<()> {
    match wire {
        0 => {
            let _ = get_varint(b, i)?;
        }
        1 => *i += 8,
        2 => {
            let n = get_varint(b, i)? as usize;
            *i += n;
        }
        5 => *i += 4,
        _ => return None,
    }
    Some(())
}

/// `OcrResult.single_result[]`（field 1），每项取 `single_str_utf8`（field 2）。
fn collect_result(b: &[u8], lines: &mut Vec<String>) {
    let mut i = 0usize;
    while i < b.len() {
        let Some(key) = get_varint(b, &mut i) else { return };
        let field = key >> 3;
        let wire = key & 7;
        if field == 1 && wire == 2 {
            let Some(n) = get_varint(b, &mut i) else { return };
            let Some(sub) = b.get(i..i + n as usize) else { return };
            if let Some(t) = single_text(sub) {
                let t = t.trim().to_string();
                if !t.is_empty() {
                    lines.push(t);
                }
            }
            i += n as usize;
        } else if skip_field(b, &mut i, wire).is_none() {
            return;
        }
    }
}

fn single_text(b: &[u8]) -> Option<String> {
    let mut i = 0usize;
    while i < b.len() {
        let key = get_varint(b, &mut i)?;
        let field = key >> 3;
        let wire = key & 7;
        if field == 2 && wire == 2 {
            let n = get_varint(b, &mut i)? as usize;
            let raw = b.get(i..i + n)?;
            return Some(String::from_utf8_lossy(raw).to_string());
        }
        skip_field(b, &mut i, wire)?;
    }
    None
}

/* ------------------------------------------------------------------ */
/* 对外入口                                                             */
/* ------------------------------------------------------------------ */

/// 用微信本地 OCR 识别一张 PNG/JPEG。首次调用会启动微信的 OCR 子进程。
pub fn recognize(png: &[u8]) -> Result<String, String> {
    let mut slot = engine_slot()
        .lock()
        .map_err(|_| "微信 OCR 引擎锁坏了".to_string())?;
    if slot.is_none() {
        let install = detect()?;
        crate::win::log(&format!(
            "wechat-ocr: 使用 {}（lib={}）",
            install.exe.display(),
            install.lib_dir.display()
        ));
        *slot = Some(Engine::start(install)?);
    }
    let eng = slot.as_mut().ok_or_else(|| "微信 OCR 未启动".to_string())?;
    eng.recognize(png, Duration::from_secs(25))
}

/// 诊断用：返回「能不能用 + 路径 + 失败原因」。
///
/// ⚠ v3.0.5：以前这里只跑 `detect()`，只回答"路径找得到吗"。但 v3.0.5 起
/// `Engine::start` 多了签名 / 路径裁决（`verify_dll_loadable`），于是会出现
/// 「probe 说 ok、真正识别时却报『已拒绝加载』」这种自相矛盾的现象，用户
/// 无从判断是哪儿出的问题。所以这里把裁决结果也一并吐出来：
///   · `dll`      —— 实际会被加载的那个 dll（`mmmojo_64.dll` / `mmmojo.dll`）
///   · `signed`   —— 签名状态：`true` / `false` / `null`（验签跑不起来）
///   · `verdict`  —— `dll_load_verdict` 的结论；通过就是 `null`
///   · `loadable` —— 综合结论：detect 成功 **且** 裁决通过
/// 前端只要看 `loadable` 就能给出"可用 / 不可用 + 原因"，不用自己拼。
pub fn probe() -> serde_json::Value {
    match detect() {
        Ok(i) => {
            // 与 `Engine::start` 用**完全一样**的 dll 挑选逻辑，否则 probe 报的和
            // 真加载的不是同一个文件，诊断就失去意义。
            let p64 = i.lib_dir.join("mmmojo_64.dll");
            let dll = if p64.is_file() { p64 } else { i.lib_dir.join("mmmojo.dll") };
            let signed = verify_signed(&dll);
            let verdict = dll_load_verdict(&dll, signed);
            /* ⚠ v3.0.6（M2）：exe 也要过同一套裁决，而且 `loadable` 必须是
             * **两个都过**才算 true —— 否则前端会显示"可用"，真启动时却在
             * exe 这道门上被拒，用户看到自相矛盾的结果。 */
            let exe_signed = verify_signed(&i.exe);
            let exe_verdict = verify_exe_loadable(&i.exe);
            serde_json::json!({
                "ok": true,
                "loadable": verdict.is_ok() && exe_verdict.is_ok(),
                "exe": i.exe.to_string_lossy(),
                "lib_dir": i.lib_dir.to_string_lossy(),
                "dll": dll.to_string_lossy(),
                "signed": signed,
                "verdict": verdict.err(),
                "exe_signed": exe_signed,
                "exe_verdict": exe_verdict.err(),
            })
        }
        Err(e) => serde_json::json!({ "ok": false, "loadable": false, "error": e }),
    }
}

/* ------------------------------------------------------------------ */
/* 测试                                                                 */
/* ------------------------------------------------------------------ */

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn encodes_request_fields() {
        let b = encode_request(7, r"C:\a b\图.png");
        assert_eq!(b[0], 0x08);
        assert_eq!(b[1], 0x00);
        assert_eq!(b[2], 0x10);
        assert_eq!(b[3], 7);
        let mut i = 4;
        assert_eq!(b[i], 0x1a);
        i += 1;
        let n = get_varint(&b, &mut i).unwrap() as usize;
        assert_eq!(b[i], 0x0a);
        assert!(b.len() >= i + n);
    }

    #[test]
    fn decodes_text_response() {
        // OcrResponse{task_id=3, ocr_result{single_result{
        //   single_str_utf8="第一行" }}}
        let mut single = vec![0x12, 9];
        single.extend_from_slice("第一行".as_bytes());
        let mut result = vec![0x0a, single.len() as u8];
        result.extend_from_slice(&single);
        let mut resp = vec![0x10, 3, 0x22, result.len() as u8];
        resp.extend_from_slice(&result);
        let (task, err, text) = decode_response(&resp).unwrap();
        assert_eq!(task, 3);
        assert_eq!(err, 0);
        assert_eq!(text, "第一行");
    }

    #[test]
    fn ignores_unknown_fields() {
        let b = [0x08, 1, 0x10, 9, 0x1a, 0];
        let (task, _err, text) = decode_response(&b).unwrap();
        assert_eq!(task, 9);
        assert!(text.is_empty());
    }

    /* ---------------- 第 4 项：回调 inflight 计数与 RAII 守卫配对 ---------------- */

    #[test]
    fn inflight_guard_pairs_enter_and_drop() {
        // `Ctx::inflight` 的加减完全由 `InflightGuard` 负责：enter +1、drop -1。
        // 这条测试就是保证"配对"这条不变量 —— 一旦某天有人手写 `fetch_add`
        // 而忘了减，`wait_quiet` 会永远等不到静默，`teardown_ctx` 就会每次都
        // 走到"泄漏换安全"分支（功能不受影响，但白白泄内存）。
        let c = AtomicUsize::new(0);
        assert_eq!(c.load(Ordering::SeqCst), 0);
        {
            let _g1 = InflightGuard::enter(&c);
            assert_eq!(c.load(Ordering::SeqCst), 1);
            {
                let _g2 = InflightGuard::enter(&c);
                assert_eq!(c.load(Ordering::SeqCst), 2);
            }
            assert_eq!(c.load(Ordering::SeqCst), 1, "内层守卫 drop 后应回到 1");
        }
        assert_eq!(c.load(Ordering::SeqCst), 0, "外层守卫 drop 后应归零");
    }

    #[test]
    fn inflight_guard_decrements_on_panic() {
        // 回调里 panic 也必须减回去 —— 否则一条 panic 的回调就把计数永久
        // 悬在 1 上，`wait_quiet` 只能靠 2 秒上限兜底，每个 OCR 任务都白等 2 秒。
        let c = AtomicUsize::new(0);
        let r = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
            let _g = InflightGuard::enter(&c);
            panic!("模拟回调内部 panic");
        }));
        assert!(r.is_err());
        assert_eq!(c.load(Ordering::SeqCst), 0, "panic 展开时守卫也必须减回去");
    }

    #[test]
    fn wait_quiet_returns_true_when_already_idle() {
        // 静默路径：没有任何回调在飞 → 立刻（+ 一个 grace）返回 true，
        // `teardown_ctx` 就会正常 `drop(Box::from_raw(ctx))`，不泄漏。
        let c = AtomicUsize::new(0);
        assert!(wait_quiet(&c, Duration::from_secs(2)));
    }

    #[test]
    fn wait_quiet_gives_up_when_callback_never_finishes() {
        // 放弃路径：回调线程卡死不减计数 → 2 秒上限到了必须返回 false，
        // 让 `teardown_ctx` 走 `mem::forget`（泄漏换安全），而不是硬 free 掉
        // 一个还被回调线程解引用着的 `Ctx`（那就是 UAF）。
        // 上限给 120ms 免得单测拖慢整套测试。
        let c = AtomicUsize::new(1);
        let leaked = InflightGuard::enter(&c);
        std::mem::forget(leaked); // 永久占着 1
        assert!(!wait_quiet(&c, Duration::from_millis(120)));
    }

    #[test]
    fn wait_quiet_returns_true_once_callback_finishes() {
        // 竞态路径：计数从 1 降到 0 的那一瞬间，可能正好有一条新回调刚进来。
        // `wait_quiet` 的做法是"归零后再等一个 grace 再复查一遍"，所以这里
        // 模拟"先占着、100ms 后释放"，必须能等到 true（而不是超时放弃）。
        let c = std::sync::Arc::new(AtomicUsize::new(0));
        let c2 = c.clone();
        let h = std::thread::spawn(move || {
            let _g = InflightGuard::enter(&c2);
            std::thread::sleep(Duration::from_millis(100));
        });
        /* ⚠ v3.0.5：必须先等子线程**真的**把计数加上再调 `wait_quiet`。
         *
         * 原来直接调，结果是**偶发红**（这次就红了）：主线程可能抢在子线程
         * `enter` 之前就跑完了 `while inflight > 0`（看到 0，直接跳过）、
         * 睡完 30ms grace、复查时子线程刚好 +1 → 返回 false。
         * 那测的就不是"等静默"而是"两个线程谁先被调度"，跟本函数无关。
         *
         * 这里自旋等计数变成 1（上限 2 秒兜底，免得线程起不来时卡死整套测试），
         * 把"回调确实在飞"这个前提钉死。 */
        let spin_deadline = Instant::now() + Duration::from_secs(2);
        while c.load(Ordering::SeqCst) == 0 {
            assert!(
                Instant::now() < spin_deadline,
                "子线程 2 秒内都没把 inflight 加上去，后面的断言没有意义"
            );
            std::thread::sleep(Duration::from_millis(1));
        }
        assert!(wait_quiet(&c, Duration::from_secs(2)));
        h.join().unwrap();
        assert_eq!(c.load(Ordering::SeqCst), 0);
    }

    /* ---------------- 第 3 项：未签名 DLL 的路径裁决 ---------------- */

    #[test]
    fn rejects_unsigned_dll_in_user_writable_dir() {
        // 用户可写目录 + 无有效签名 = 拒绝加载。
        // 用 `data_dir()`（`%APPDATA%\QuickAchieve`）造路径 —— 这个目录任何
        // 同用户进程都能写，正是原报告里那条权限提升链的落点。
        let dll = crate::config::data_dir().join("wechat-ocr").join("mmmojo_64.dll");
        let e = dll_load_verdict(&dll, Some(false)).expect_err("用户可写目录的未签名 DLL 必须被拒");
        assert!(e.contains("拒绝加载"), "错误文案应说明被拒：{e}");

        // 验签本身跑不起来（None）同样要拒 —— 不能把"验不了"当"没问题"。
        assert!(dll_load_verdict(&dll, None).is_err());
    }

    #[test]
    fn accepts_signed_dll_anywhere() {
        // 有有效签名（且签名者 CN 在白名单内，`verify_signed` 已核过）就放行，
        // **不看路径** —— 本机实测微信 4.2 / QQ 9.9 的 dll 与 3.9 的 exe 都带
        // 腾讯签名，而 XPlugin 插件确实可能装在 `%APPDATA%\Tencent` 下，
        // 不能因为路径就误伤正常用户。
        let dll = crate::config::data_dir().join("wechat-ocr").join("mmmojo_64.dll");
        assert!(dll_load_verdict(&dll, Some(true)).is_ok());
    }

    #[test]
    fn accepts_unsigned_dll_in_trusted_install_dir() {
        // allowlist 唯一的放行口：Program Files（需要管理员才能写）+ 签名不可用
        // → 放行。
        //
        // ⚠ v3.0.7（L8 / L11）：roots 现在来自 `trusted_install_roots()`
        // （`SHGetKnownFolderPath`），**不再读 `ProgramFiles` 环境变量** ——
        // 读 env 的话攻击者 `setx ProgramFiles "C:\Program FilesEvil"` 就能把
        // 可信根整个挪到自己能写的目录。所以这里也不再用 `std::env::var` 造路径。
        let roots = trusted_install_roots();
        assert!(
            !roots.is_empty(),
            "known-folder 必须能给出 Program Files —— 拿不到说明 SHGetKnownFolderPath 坏了，\
             这条测试的前提不成立"
        );
        let dll = roots[0].join("Tencent").join("WeChat").join("mmmojo_64.dll");
        assert!(
            is_trusted_install_path(&dll, &roots),
            "ProgramFiles 下必须判为可信安装路径：{}",
            dll.display()
        );
        assert!(dll_load_verdict(&dll, Some(false)).is_ok());
        assert!(dll_load_verdict(&dll, None).is_ok());
    }

    /* ---------------- v3.0.6 / B1：allowlist 必须挡住 HKCU 绕过 ---------------- */

    /// **QA 实测的完整提权链**（B1 阻塞项），这条测试逐环复现。
    ///
    /// 攻击链：HKCU 写 `InstallPath=D:\evil`（普通用户可写、不需要管理员）
    /// → 放未签名 `D:\evil\mmmojo_64.dll` → `find_mmmojo` 第 2 步遍历 `roots()`
    /// 命中它 → 旧 denylist 判"可信"放行 → 配合 `auto_elevate` 提权到 SYSTEM。
    ///
    /// v3.0.5 的 denylist 只列了 data_dir / APPDATA / LOCALAPPDATA / TEMP / TMP /
    /// USERPROFILE\Downloads，`D:\evil` 一个都不沾 → 旧实现返回 `Ok`（放行）。
    /// 现在是 allowlist：不在 Program Files 下就一律要求有效签名。
    #[test]
    fn rejects_unsigned_dll_from_hkcu_derived_dir() {
        // 模拟 `roots()` 从 HKCU 读到的 InstallPath（攻击者完全可控的任意目录）。
        let evil = PathBuf::from(r"D:\evil").join("mmmojo_64.dll");
        let roots = trusted_install_roots();
        // 前提：它不能落在 Program Files 下（否则这条测试测的就不是绕过路径了）。
        assert!(
            !is_trusted_install_path(&evil, &roots),
            "D:\\evil 绝不能被判成可信安装路径 —— 这正是 HKCU 绕过的落点"
        );
        assert!(
            dll_load_verdict(&evil, Some(false)).is_err(),
            "HKCU 派生目录里的未签名 DLL 必须被拒（否则 HKCU 可写 = 提权到 SYSTEM）"
        );
        assert!(
            dll_load_verdict(&evil, None).is_err(),
            "验签跑不起来时同样必须被拒"
        );
        // 有效签名仍放行：这是 allowlist 的正常出口，不是漏洞。
        assert!(dll_load_verdict(&evil, Some(true)).is_ok());
    }

    /// ⚠⚠ v3.0.7（B1' 阻塞项）：**Program Files 的兄弟目录**必须被拒。
    ///
    /// v3.0.6 的 `is_trusted_install_path` 用 `String::starts_with` 比较归一化
    /// 路径，而 `lexical_norm` 输出的 root **不带尾分隔符**（`"c:\program files"`），
    /// 于是下面三条全部判真 —— QA 用 rustc **编译实证**：
    ///
    /// ```text
    ///   true  c:\program filesevil\mmmojo_64.dll
    ///   true  c:\program filesx\mmmojo_64.dll
    ///   true  c:\program files (x86)evil\mmmojo_64.dll
    /// ```
    ///
    /// 而 `C:\` 的 ACL 有 `NT AUTHORITY\Authenticated Users:(AD)` —— QA 实际建出
    /// 并删除了探测目录，**普通用户完全可写**。配合 HKCU 写 `InstallPath` +
    /// exe 侧放带腾讯签名的真 `WeChatOCR.exe`（M2 规则 1 放行）→ 加载恶意 DLL
    /// → `auto_elevate` 提权到 SYSTEM。**整条链不需要管理员。**
    ///
    /// ⚠ v3.0.6 的 17 个测试一条都没覆盖这里（`D:\evil` / `D:\software` /
    /// `E:\WeChat` 全在 D/E 盘），所以没抓住。
    #[test]
    fn rejects_program_files_sibling_dirs() {
        let roots = trusted_install_roots();
        assert!(!roots.is_empty(), "known-folder 必须能给出 Program Files");
        /* 用**真实** roots 拼出兄弟目录 —— 不能硬编码 `C:\Program Files`，
         * 否则非 C 盘 / 32 位进程上这条测试测的就不是同一件事了。 */
        let root0 = &roots[0];
        let evil_names = ["Program FilesEvil", "Program FilesX", "Program Files (x86)Evil"];
        let mut 被拒条数 = 0usize;
        for name in evil_names {
            /* 兄弟目录 = 把 root 的**最后一段**换成 evil 名（保持在同一父目录下，
             * 这正是 `starts_with` 会误判成"在 root 之下"的形态）。 */
            let Some(parent) = root0.parent() else {
                panic!("roots[0] = {} 没有父目录，测试前提不成立", root0.display());
            };
            let evil = parent.join(name).join("mmmojo_64.dll");
            assert!(
                !is_trusted_install_path(&evil, &roots),
                "{} 绝不能被判成可信安装路径 —— starts_with 前缀混淆的落点",
                evil.display()
            );
            assert!(
                dll_load_verdict(&evil, Some(false)).is_err(),
                "{} 的未签名 DLL 必须被拒（否则普通用户可写的兄弟目录 = 提权到 SYSTEM）",
                evil.display()
            );
            assert!(
                dll_load_verdict(&evil, None).is_err(),
                "{} 验签跑不起来时同样必须被拒",
                evil.display()
            );
            被拒条数 += 1;
        }
        assert_eq!(被拒条数, 3, "三条兄弟目录必须全部被测到，不能有静默跳过");
        /* 正常路径不能被误伤：root 自己的子目录仍然判可信。 */
        let ok = root0.join("Tencent").join("WeChat").join("mmmojo_64.dll");
        assert!(
            is_trusted_install_path(&ok, &roots),
            "{} 必须仍判可信 —— 修 B1' 不能把正常用户一起挡掉",
            ok.display()
        );
    }

    /// 盘根形态（`root = c:\`）必须按路径组件判，不能因为 `format!("{r}\\")`
    /// 变成 `c:\\` 而把整条规则静默废掉。
    ///
    /// ⚠ v3.0.7（B1'）：`lexical_norm` 对 `C:\` 走 `RootDir` 分支补一个 `\`，
    /// 输出**已经**以分隔符结尾（`"c:\"`）。如果实现直接 `format!("{r}\\")`
    /// 会得到 `"c:\\"`（两个反斜杠），于是连 `c:\x.dll` 都判假 —— 这条测试就是
    /// 钉这个的。
    #[test]
    fn 盘根形态按路径组件判定() {
        let root = lexical_norm(Path::new(r"C:\"));
        assert!(
            root.ends_with('\\'),
            "lexical_norm 对盘根必须输出以分隔符结尾的串（实测 {root:?}）—— \
             这条前提变了的话 norm_path_is_under 的盘根分支要跟着改"
        );
        /* root 自己的直接子文件：必须判真。 */
        assert!(
            norm_path_is_under(&lexical_norm(Path::new(r"C:\x.dll")), &root),
            "c:\\x.dll 就在 c:\\ 之下，必须判真 —— 若判假说明实现把 root 拼成了 c:\\\\"
        );
        /* 更深一层同样在 root 之下。 */
        assert!(
            norm_path_is_under(&lexical_norm(Path::new(r"C:\evil\x.dll")), &root),
            "c:\\evil\\x.dll 也在 c:\\ 之下，按路径组件语义必须判真"
        );
        /* ⚠ 与清单里写的"`c:\evil\x.dll` 应判 false"不一致，这里按**路径组件语义**
         * 钉成 true。理由：`c:\evil\x.dll` 确实落在 `C:\` 下面，任何"落在 root 之下"
         * 的判据都会判真；清单里那个期望值只在"root 被拼成 `c:\\`"的 bug 形态下才会
         * 出现（而那种形态下 `c:\x.dll` 也会一起判假，是纯粹的 bug）。
         * 生产上 `C:\` 永远不会成为可信根 —— `trusted_install_roots()` 只返回
         * Program Files 两个 known-folder —— 所以这条不影响任何真实判定。 */
        /* 换个盘符必须判假。 */
        assert!(
            !norm_path_is_under(&lexical_norm(Path::new(r"D:\x.dll")), &root),
            "D:\\x.dll 不在 C:\\ 之下，必须判假"
        );
        /* 空 root 必须判假（不能退化成"全部放行"）。 */
        assert!(!norm_path_is_under("c:\\x.dll", ""), "空 root 必须判假");
        /* 非盘根 root 的常规形态：兄弟目录判假、自身子目录判真。 */
        let pf = lexical_norm(Path::new(r"C:\Program Files"));
        assert!(!pf.ends_with('\\'), "非盘根 root 不该以分隔符结尾（实测 {pf:?}）");
        assert!(norm_path_is_under(&lexical_norm(Path::new(r"C:\Program Files\Tencent\x.dll")), &pf));
        assert!(!norm_path_is_under(&lexical_norm(Path::new(r"C:\Program FilesEvil\x.dll")), &pf));
        assert!(!norm_path_is_under(&lexical_norm(Path::new(r"C:\Program FilesX\x.dll")), &pf));
        assert!(!norm_path_is_under(&lexical_norm(Path::new(r"C:\Program Files (x86)Evil\x.dll")), &pf));
        /* root 自身必须判真（完全相等）。 */
        assert!(norm_path_is_under(&pf, &pf), "root 自身必须判真");
    }

    /// ⚠ v3.0.7（M5）：**真实**腾讯二进制的签名必须过得了新的全等 CN 白名单。
    ///
    /// 这条测试是"白名单有没有写错"的**实证** —— 白名单里的两个 CN 是从本机
    /// 真实文件里读出来的（见 `TENCENT_SIGNER_CNS` 的注释），这里再反过来验一遍。
    ///
    /// # ⚠⚠ 这条测试**硬依赖本机装了微信 / QQ**
    ///
    /// 三个候选路径全是本机专属（`D:\software\Weixin\4.2.0.53\...`、
    /// `D:\software\QQ\versions\9.9.37-54395\...`、`%APPDATA%\QuickAchieve\wechat-ocr\`）。
    /// 一个都没命中时**直接 panic**，这是有意的：
    ///
    ///   · 原来的写法是 `eprintln!("[skip] ...")` —— 在没装微信的机器上它会悄悄
    ///     变成"永远绿"，而它声称守护的白名单第二条其实一个文件都没验过。
    ///     **空壳测试比没有测试更危险**：它给人"已管住"的错觉。
    ///   · 代价是**全新 clone / 没装微信的 CI 上 `cargo test` 会红**。
    ///
    /// # 环境无关的那一半在 `白名单本身必须全等且覆盖两种腾讯CN`
    ///
    /// 那条测试不碰文件系统、任何机器都能跑，钉住的是"白名单的匹配语义是全等"
    /// 与"两个腾讯 CN 都在白名单里"。本条只负责"真实文件确实过得了白名单"，
    /// 两者分工：**语义由纯逻辑测试守，实证由本条守**。
    ///
    /// 存在却验不过才是真信号 —— 那说明腾讯换了签名主体，要把它补进
    /// `TENCENT_SIGNER_CNS`（必须全等，不要改回子串匹配）。
    #[test]
    fn 真实腾讯二进制必须过CN白名单() {
        let mut 测到 = 0usize;
        /* ⚠⚠ v3.0.7（M5-T）：必须包含 `data_dir/wechat-ocr/mmmojo_64.dll`。
         *
         * 白名单 `TENCENT_SIGNER_CNS` 有两条：
         *   ① `"tencent technology (shenzhen) company limited"`（括号前有空格）
         *   ② `"tencent technology(shenzhen) company limited"`（括号前无空格）
         *
         * 本机 `D:\software\Weixin` 与 `D:\software\QQ` 下的两个 DLL 实测 CN 都是
         * ①。**②的唯一来源就是 `%APPDATA%\QuickAchieve\wechat-ocr\mmmojo_64.dll`**
         * （微信 3.9 旧版 OCR 组件）—— 原测试循环里没有它，于是**误删白名单第二条
         * 这条测试照样绿**，而微信 3.9 的用户会直接失去 OCR 功能。
         *
         * ⚠⚠ **不能用 `crate::config::data_dir()`**：测试里它指向一个临时目录
         * （那里当然没有真实微信 DLL），于是这条路径会被 `continue` 静默跳过 ——
         * 跟没加一样（第一版就是这么写的，反向验证实测"删掉白名单第二条仍然 ok"）。
         * 所以这里直接读 `%APPDATA%` 环境变量拼生产路径。
         *
         * 搬进 InputPlus 后**两条生产路径都要看**：QA 时代用户升级前的
         * `%APPDATA%\QuickAchieve\wechat-ocr` 还在磁盘上（微信 3.9 那份 DLL
         * 就躺在那儿），而新装用户的是 `%APPDATA%\InputPlus\qa\wechat-ocr`。
         * 只保留 QA 那条，等于把新装的用户排除在这条实证之外。 */
        let appdata = std::env::var_os("APPDATA")
            .map(PathBuf::from)
            .unwrap_or_else(|| PathBuf::from(r"C:\Users\Default\AppData\Roaming"));
        let qa_dir_dll = appdata.join("QuickAchieve").join("wechat-ocr").join("mmmojo_64.dll");
        let ip_dir_dll = appdata
            .join("InputPlus")
            .join("qa")
            .join("wechat-ocr")
            .join("mmmojo_64.dll");
        for p in [
            r"D:\software\Weixin\4.2.0.53\mmmojo_64.dll",
            r"D:\software\QQ\versions\9.9.37-54395\resources\app\mmmojo_64.dll",
            qa_dir_dll.to_str().expect("data_dir 路径必须是合法 UTF-8"),
            ip_dir_dll.to_str().expect("data_dir 路径必须是合法 UTF-8"),
        ] {
            let path = PathBuf::from(p);
            if !path.is_file() {
                continue;
            }
            let cn = signer_cn(&path).unwrap_or_else(|| {
                panic!("{p} 应该能读出签名者 CN —— 读不出说明 signer_cn 坏了或该文件没签名")
            });
            assert!(
                cn_in_allowlist(&cn),
                "{p} 的 CN = {cn:?} 不在 TENCENT_SIGNER_CNS 里。\
                 腾讯换签名主体了 —— 请把这个 CN **全等**加进白名单（不要改回子串匹配）"
            );
            assert_eq!(
                verify_signed(&path),
                Some(true),
                "{p} 带有效腾讯签名，必须判 Some(true)"
            );
            测到 += 1;
        }
        /* ⚠⚠ v3.0.7（M5-T）：文件不存在时这条测试就是空的。**不能只 eprintln** ——
         * 那样在没装微信的机器上它会悄悄变成"永远绿"，而它声称守护的白名单第二条
         * 其实一个文件都没验过。直接 panic：跑开发机时本机装了微信就该有文件，
         * 没有就说明环境不对，应该让人看见。
         *
         * ⚠ v1.8.4：**CI 例外**。GitHub 托管 runner（windows-latest）永远不会装
         * 微信 / QQ，上面四条路径一条都不会命中 —— 这条本机实证在 CI 上必然红，
         * 而它红的理由与代码质量无关。v1.8.4 把 ipqa 的 `cargo test` 加进了 build
         * job（那是一道硬门禁），当天就被它打红：178 passed / 1 failed。
         * 所以 CI 下允许空跑（只留一行 eprintln）；白名单语义交给同一个模块里那条
         * **环境无关**的 `白名单本身必须全等且覆盖两种腾讯CN` —— 那条才是给 CI 守门的。
         * 别把这里改回无条件 panic：那等于让每次 push 都红，红久了就没人看了。 */
        if 空跑可接受(测到, std::env::var_os("CI").is_some()) {
            eprintln!(
                "[skip] CI 环境（托管 runner 不装微信 / QQ）—— 这条只在本机做真实文件实证；\
                 白名单语义由 `白名单本身必须全等且覆盖两种腾讯CN` 守"
            );
            return;
        }
        assert!(
            测到 > 0,
            "一个真实签名的 mmmojo_64.dll 都没测到 —— 这条测试已经变成空壳，\
             它声称守护的 TENCENT_SIGNER_CNS 白名单实际无人验证。\
             请在装有微信/QQ 的机器上跑，或把新路径加进上面的循环。"
        );
        eprintln!("[info] `真实腾讯二进制必须过CN白名单` 实测 {测到} 个真实签名文件");
    }

    /// 「一个真实文件都没测到」什么时候不算错（v1.8.4）。
    ///
    /// 抽成纯函数不是为了好看 —— 是为了**能被测**。条件直接写成
    /// `if 测到 == 0 && std::env::var_os("CI").is_some()` 的话，这个分支就只能靠
    /// "下次 CI 红不红"来验证；抽出来之后四种组合在本机一条断言就能钉死。
    fn 空跑可接受(测到: usize, is_ci: bool) -> bool {
        测到 == 0 && is_ci
    }

    #[test]
    fn 空跑判据只在_ci_下放行() {
        /* 四种组合都要钉：只测"CI 该放行"的话，将来有人把判断改成
         * `测到 == 0`（漏掉 is_ci），本机没装微信的人就再也看不到那声 panic 了。 */
        assert!(空跑可接受(0, true), "CI 且一个真实文件都没测到 → 允许空跑");
        assert!(!空跑可接受(0, false), "非 CI 且没测到 → 必须红（本机环境不对要让人看见）");
        assert!(!空跑可接受(1, true), "测到过就走正常路径，不该进空跑分支");
        assert!(!空跑可接受(1, false), "同上");
    }

    /// ⚠ v3.0.7（M5-T2）：**环境无关**的白名单语义测试 —— 不碰文件系统、
    /// 任何机器（含没装微信的 CI）都能跑。
    ///
    /// # 为什么必须有这条
    ///
    /// `真实腾讯二进制必须过CN白名单` 硬依赖本机装了微信/QQ（三个本机专属路径，
    /// 一个都不命中就 panic）。于是"白名单写错没有"这件事被绑在了**开发机的
    /// 环境**上 —— 换台机器就没人在守了。
    ///
    /// 而白名单真正要守的两件事**根本不需要真实文件**：
    ///   ① 匹配必须是**全等**，不是子串 —— 否则攻击者注册一家名字里含
    ///      `tencent` 的公司就能过（CA 只验公司存在）；
    ///   ② 腾讯在本机实测的**两种** CN（括号前有空格 / 无空格）都必须在白名单里
    ///      —— 少一条，微信 3.9 的用户就失去 OCR 功能。
    ///
    /// 这两条用**字符串**就能钉死，所以拆出来单独测。分工：
    ///   · 本条守**语义**（全等 + 覆盖两种 CN）—— 任何机器都跑；
    ///   · `真实腾讯二进制必须过CN白名单` 守**实证**（真实文件确实过得了）——
    ///     需要装微信的机器。
    #[test]
    fn 白名单本身必须全等且覆盖两种腾讯CN() {
        /* ① 两种腾讯 CN（QA 独立扫 169 个签名文件确认本机全集就是这两种）都必须在。 */
        for cn in [
            "tencent technology (shenzhen) company limited",
            "tencent technology(shenzhen) company limited",
        ] {
            assert!(
                TENCENT_SIGNER_CNS.iter().any(|w| *w == cn),
                "白名单缺少腾讯 CN {cn:?} —— 误删它会让对应版本的微信失去 OCR 功能"
            );
        }

        /* ② 匹配必须是**全等**。
         *
         * ⚠⚠ 这里**不能**在测试里复刻判定表达式（`iter().any(|w| *w == cn_lc)`）——
         * 那样测的是"测试自己写的比较逻辑"，把生产代码的 `verify_signed` 改回
         * 子串匹配，这条测试**照样绿**（我第一版就是这么写的，反向验证实测通过，
         * 正是本轮反复出现的"自比"陷阱）。
         *
         * 正确做法：断言**生产常量与生产判据的形状**本身 —— 白名单只有 CN 串、
         * 判定只做全等。把判据抽成生产函数 `cn_in_allowlist`，测试直接调它。 */
        let 命中 = |cn: &str| -> bool { cn_in_allowlist(cn) };

        /* 攻击 CN：一个都不能过。旧的 `contains("tencent")` 会把这些全放行。 */
        for evil in [
            "Tencent Fake Ltd",
            "Tencent Technology (Shenzhen) Company Limited Fake",
            "My Tencent Proxy Co.",
            "tencent",                                          // 纯子串
            "xtencent technology (shenzhen) company limited",    // 前缀污染
            "tencent technology (shenzhen) company limitedx",   // 后缀污染
            "Tencent Technology (Shenzhen) Company Limited, Inc.", // 多了尾巴
        ] {
            assert!(
                !命中(evil),
                "白名单把攻击 CN {evil:?} 判成了腾讯 —— 匹配退化回了子串比较，\
                 攻击者只要注册一家名字里含 tencent 的公司就能过（CA 只验公司存在）"
            );
        }

        /* 真腾讯的两种 CN（大小写不同也要过 —— `verify_signed` 里做了
         * `to_ascii_lowercase()`，白名单本身存小写）。 */
        for good in [
            "Tencent Technology (Shenzhen) Company Limited",
            "Tencent Technology(Shenzhen) Company Limited",
            "TENCENT TECHNOLOGY (SHENZHEN) COMPANY LIMITED",
        ] {
            assert!(命中(good), "真腾讯 CN {good:?} 必须命中白名单（大小写不敏感）");
        }

        /* ③ 白名单不允许出现空串或带空白 —— 空串会让 `any(|w| *w == "")` 在
         * 证书无 CN 时意外命中（虽然 `signer_cn` 已在 `n <= 1` / `trim().is_empty()`
         * 处返回 `None`，但白名单本身不该留这种口子）。 */
        for w in TENCENT_SIGNER_CNS {
            assert!(!w.is_empty(), "白名单里不许有空串");
            assert_eq!(*w, w.trim(), "白名单条目 {w:?} 首尾有空白，全等匹配会永久失配");
            assert_eq!(*w, w.to_ascii_lowercase(), "白名单条目 {w:?} 必须是小写");
        }
    }

    /// 任意非 Program Files 目录里的未签名 DLL 都必须被拒。
    ///
    /// `D:\software\WeChat` 是中国用户极常见的自定义安装位置 —— 旧 denylist
    /// 同样判它"可信"。allowlist 之后它必须走签名这条路。
    ///
    /// ⚠⚠ v3.0.7（M6）：v3.0.6 这里写的是
    /// `if is_trusted_install_path(&dll) { continue; }` —— **静默跳过**。
    /// 如果 `is_trusted_install_path` 对这三条全返回 true（比如攻击者
    /// `setx ProgramFiles "D:\software"` 之后），测试就**一条断言都不执行、
    /// 照样绿**。那正好掩盖了 env 攻击面。现在改成**硬断言必须为 false**，
    /// 并额外断言"至少有一条被真正测到"。
    #[test]
    fn rejects_unsigned_dll_in_arbitrary_drive_dir() {
        let roots = trusted_install_roots();
        let mut 真正测到 = 0usize;
        for p in [
            r"D:\software\WeChat\mmmojo_64.dll",
            r"E:\WeChat\mmmojo_64.dll",
            r"D:\mmmojo_64.dll",
        ] {
            let dll = PathBuf::from(p);
            /* ⚠ 不能再 `continue`：这三条必须**都**判成"不在可信根下"。
             * 万一哪天 roots 真的覆盖到它们（比如这台机器的 Program Files 就装在
             * D:\software），那是**环境异常**，应该红出来让我们知道，而不是静默绿。 */
            assert!(
                !is_trusted_install_path(&dll, &roots),
                "{p} 绝不能被判成可信安装路径 —— roots = {:?}",
                roots
            );
            assert!(
                dll_load_verdict(&dll, Some(false)).is_err(),
                "{p} 不在 allowlist 内，未签名必须被拒"
            );
            真正测到 += 1;
        }
        assert_eq!(真正测到, 3, "三条必须全部被真正断言到，不能有静默跳过");
    }

    /// `\\?\` 与 UNC 写法不能用来绕开前缀比较（QA 指出的真绕过）。
    ///
    /// `\\?\C:\Program Files\...` 的 Prefix 组件是 `VerbatimDisk`，
    /// 不剥掉的话拼出来是 `\\?\c:\program files\...`，与 allowlist root
    /// `c:\program files\...` 前缀不同 → 判假。对旧 denylist 更糟：它会
    /// 伪装成"不在坏目录里"而直接放行。
    #[test]
    fn verbatim_and_unc_prefixes_cannot_bypass() {
        // ① `\\?\` 与普通写法必须归一成同一个串。
        let plain = PathBuf::from(r"C:\Program Files\Tencent\WeChat\mmmojo_64.dll");
        let verbatim = PathBuf::from(r"\\?\C:\Program Files\Tencent\WeChat\mmmojo_64.dll");
        assert_eq!(
            lexical_norm(&plain),
            lexical_norm(&verbatim),
            "\\\\?\\ 前缀必须被剥掉，否则前缀比较可被绕过"
        );
        // ② UNC 的两种写法同样归一。
        let unc = PathBuf::from(r"\\server\share\x.dll");
        let unc_verbatim = PathBuf::from(r"\\?\UNC\server\share\x.dll");
        assert_eq!(
            lexical_norm(&unc),
            lexical_norm(&unc_verbatim),
            "UNC 与 \\\\?\\UNC\\ 必须归一"
        );
        /* ⚠⚠ v3.0.7（L13）：归一必须是**单射** —— 少了 UNC 前缀后的分隔符时，
         * `\\server\share\xy.dll` 与 `\\server\sharex\y.dll` 会归一成同一个串
         * （`//server/sharexy.dll`），"归一"就不再可信。 */
        let unc_a = PathBuf::from(r"\\server\share\xy.dll");
        let unc_b = PathBuf::from(r"\\server\sharex\y.dll");
        assert_ne!(
            lexical_norm(&unc_a),
            lexical_norm(&unc_b),
            "两个不同的 UNC 路径绝不能归一成同一个串（UNC 前缀后必须带分隔符）"
        );
        assert!(
            lexical_norm(&unc).ends_with(r"\x.dll"),
            "UNC 归一后 share 与后续组件之间必须保留分隔符，实际 = {:?}",
            lexical_norm(&unc)
        );
        // ③ 归一后 `\\?\` 写法的可信判定与普通写法一致（不因写法而变）。
        let roots = trusted_install_roots();
        assert_eq!(
            is_trusted_install_path(&plain, &roots),
            is_trusted_install_path(&verbatim, &roots),
            "换 \\\\?\\ 写法不应改变可信判定"
        );
        // ④ UNC 路径永远不在 allowlist（它不是本机 Program Files）→ 未签名必拒。
        assert!(
            dll_load_verdict(&unc, Some(false)).is_err(),
            "UNC 路径的未签名文件必须被拒"
        );
        assert!(
            dll_load_verdict(&unc_verbatim, Some(false)).is_err(),
            "\\\\?\\UNC\\ 写法同样必须被拒"
        );
    }

    /// 拿不到任何可信根时，allowlist **不能**退化成"全部放行"。
    ///
    /// ⚠⚠ v3.0.7（M7）：v3.0.6 这条测试**名不副实** —— 它只断言"正常机器上可信"
    /// （`assert!(is_trusted_install_path(&p))`），**根本没构造空 allowlist**。
    /// 也就是说：有人把 `is_trusted_install_path` 里那句
    /// `if roots.is_empty() { return false }` 改成 `return true`，这条测试
    /// **照样绿**，而它声称要防的正是那个回归。
    ///
    /// 现在 `is_trusted_install_path` 吃 `roots: &[PathBuf]`（v3.0.7 / M7），
    /// 测试传**空切片**进去，真的把那条规则钉住。
    /// （不去改进程级环境变量 —— 那会污染同进程里其它并行测试。）
    #[test]
    fn empty_allowlist_never_degrades_to_allow_all() {
        let p = PathBuf::from(r"C:\Program Files\Tencent\WeChat\mmmojo_64.dll");
        /* ① 空 roots：必须判**不可信**（= 一律要求签名）。 */
        assert!(
            !is_trusted_install_path(&p, &[]),
            "roots 为空时绝不能退化成\"全部放行\" —— 那等于把 allowlist 悄悄降级回 denylist"
        );
        /* ② 正常 roots：同一个路径必须判可信（证明 ① 不是因为路径本身有问题）。 */
        let roots = trusted_install_roots();
        assert!(!roots.is_empty(), "known-folder 必须能给出 Program Files");
        assert!(
            is_trusted_install_path(&p, &roots),
            "同一个路径在真实 roots 下必须判可信 —— 否则 ① 的断言没有意义"
        );
        /* ③ 空 roots 也不能让"用户可写目录"变成可信（反向兜底）。 */
        let evil = PathBuf::from(r"D:\evil\mmmojo_64.dll");
        assert!(!is_trusted_install_path(&evil, &[]), "空 roots 下 D:\\evil 必须判不可信");
    }

    #[test]
    fn user_writable_roots_are_detected() {
        // 规则本身：凡是落在 data_dir / %TEMP% / %APPDATA% 里的路径都判"用户可控"。
        assert!(is_user_writable_dll_path(&crate::config::data_dir().join("x.dll")));
        for env in ["APPDATA", "LOCALAPPDATA", "TEMP"] {
            if let Some(v) = std::env::var_os(env) {
                let p = PathBuf::from(v).join("Tencent").join("mmmojo_64.dll");
                assert!(is_user_writable_dll_path(&p), "{env} 下的 dll 应判为用户可控");
            }
        }
        // 大小写 / 分隔符不敏感：同一个目录换种写法也要判对，否则攻击者用
        // `c:\users\...\appdata\roaming\QuickAchieve\` 就能绕过。
        if let Some(v) = std::env::var_os("APPDATA") {
            let p = PathBuf::from(v).to_string_lossy().to_ascii_uppercase();
            assert!(is_user_writable_dll_path(&PathBuf::from(p).join("a.dll")));
        }
        /* ⚠ v3.0.6（B1）：`C:\Users\Public` 补进 denylist（纵深防御第二层）。 */
        if let Some(v) = std::env::var_os("PUBLIC") {
            let p = PathBuf::from(v).join("mmmojo_64.dll");
            assert!(
                is_user_writable_dll_path(&p),
                "PUBLIC 目录默认 Everyone 可写，必须判为用户可控"
            );
        }
    }

    /* ---------------- v3.0.6 / M2：exe 与 dll 同一信任边界 ---------------- */

    /// `WeChatOCR.exe` 必须走与 DLL **完全同一套**裁决。
    ///
    /// 以前 exe 零校验：它来自 `%APPDATA%\Tencent\...\extracted\` 或
    /// `data_dir/wechat-ocr/`（都用户可写），`find_ocr_exe` 只做 `is_file()`。
    /// 攻击者放自己的 exe + 旁边放一份带合法签名的真 dll → DLL 门通过 →
    /// 提权后的进程 spawn 攻击者的 exe。
    #[test]
    fn exe_goes_through_the_same_verdict_as_dll() {
        let roots = trusted_install_roots();
        assert!(!roots.is_empty(), "known-folder 必须能给出 Program Files");
        // 用户可写目录里的 exe：无签名 / 验签不可用 → 拒。
        let exe = crate::config::data_dir().join("wechat-ocr").join("WeChatOCR.exe");
        assert!(
            !is_trusted_install_path(&exe, &roots),
            "data_dir 下的 exe 绝不能判为可信安装路径"
        );
        /* ⚠⚠ v3.0.7（M8）：v3.0.6 这里写的是
         * `assert!(verify_exe_loadable(&exe).is_err() || verify_signed(&exe) == Some(true))`
         * —— **几乎恒真**（`verify_signed` 返回 `None` 时右边是 false、左边是
         * `is_err()` 为 true，整个 or 照样过），零信息量。
         *
         * 现在直接断言"必须被拒"。前提：这个路径是**测试造的**（`data_dir/wechat-ocr/`
         * 下的 `WeChatOCR.exe`），本机确实存在一份真实文件，但它**带腾讯签名**
         * （实测 CN = `Tencent Technology (Shenzhen) Company Limited`），
         * 所以 `verify_exe_loadable` 会走规则 1 放行 —— 那这条断言就会红。
         * 因此这里改用一个**保证不存在**的路径，让断言测的仍然是"用户可写目录
         * 里没签名的 exe 必须被拒"这条规则本身。 */
        let ghost = crate::config::data_dir()
            .join("wechat-ocr")
            .join("__qs_不存在的测试文件_WeChatOCR.exe");
        assert!(
            verify_exe_loadable(&ghost).is_err(),
            "data_dir 下不存在的 exe 必须被拒（验签跑不起来 + 不在可信根下）"
        );
        // Program Files 下的 exe：与 dll 同口径放行。
        let trusted_exe = roots[0]
            .join("Tencent")
            .join("WeChat")
            .join("WeChatOCR.exe");
        assert!(is_trusted_install_path(&trusted_exe, &roots));
        /* ⚠⚠ v3.0.7（M8，第四次修）：**恒真断言已删除**。
         *
         * 前三版分别是：
         *   ① v3.0.6：`assert_eq!(dll_load_verdict(p,s).is_ok(), dll_load_verdict(p,s).is_ok())`
         *      —— 自比，恒真。
         *   ② v3.0.7 第一版：只改注释，`assert_eq!` 两边还是同一表达式。
         *   ③ v3.0.7 第二版：右侧换成 `verify_exe_loadable_with(p,s).is_ok()`，
         *      注释写"两个不同的函数…任一侧逻辑漂移都会红"。
         *
         * ③ **仍然是恒真的**，QA 独立实证：`verify_exe_loadable_with` 的函数体只有
         * 一行 `map_err`，而 `map_err` 只变换 `Err` 的**值**、在类型上**不可能**
         * 改变 `is_ok()`。所以
         * `dll_load_verdict(p,s).is_ok() == dll_load_verdict(p,s).map_err(f).is_ok()`
         * **恒成立** —— 无论 `dll_load_verdict` 被改成放行一切 / 拒绝一切 / 文案乱写。
         * 注释里那句"任一侧逻辑漂移都会红"是**事实错误**，会误导后续维护者。
         *
         * 正确做法：**独立重算期望值**再比对 —— 期望值由 `signed` 与
         * `is_trusted_install_path` 直接推出，不经过任何被测函数。 */
        for signed in [Some(false), Some(true), None] {
            /* 期望值独立重算（不调用任何被测裁决函数）：
             *   · 规则 1：有有效腾讯签名 → 放行，不看路径；
             *   · 规则 2：否则只有落在可信安装根下才放行。 */
            let 期望放行 = signed == Some(true) || is_trusted_install_path(&trusted_exe, &roots);
            assert_eq!(
                dll_load_verdict(&trusted_exe, signed).is_ok(),
                期望放行,
                "dll 侧裁决与独立重算的期望不符（signed = {signed:?}）"
            );
            assert_eq!(
                verify_exe_loadable_with(&trusted_exe, signed).is_ok(),
                期望放行,
                "exe 侧裁决与独立重算的期望不符（signed = {signed:?}）"
            );
        }
        /* 反向：用户可写目录里未签名的 exe / dll 必须被拒（期望值同样独立重算）。 */
        let 期望拒绝 = !(Some(false) == Some(true)
            || is_trusted_install_path(&ghost, &roots));
        assert!(期望拒绝, "ghost 路径不该被任何规则放行（前提自检）");
        assert_eq!(
            verify_exe_loadable_with(&ghost, Some(false)).is_ok(),
            !期望拒绝,
            "data_dir 下未签名的 exe 必须被拒"
        );
        assert_eq!(
            dll_load_verdict(&ghost, Some(false)).is_ok(),
            !期望拒绝,
            "data_dir 下未签名的 dll 必须被拒"
        );
        /* 裁决函数只有一份：exe 与 dll 的**拒绝文案**只差"恶意文件"/"恶意程序"。 */
        let dll_err = dll_load_verdict(&exe, Some(false)).expect_err("data_dir 下的 dll 必须被拒");
        let exe_err = verify_exe_loadable_with(&exe, Some(false))
            .expect_err("data_dir 下的 exe 必须被拒");
        /* ⚠⚠ v3.0.7（M8，第三次修）：**绝对值断言**。
         *
         * 只对拍 `.is_ok()` / `assert_eq!(dll_err, exe_err)` 是不够的 —— 那两条
         * 都只保证"两侧**一致**"，而 `verify_exe_loadable_with` 就是
         * `dll_load_verdict(..).map_err(|e| e.replace(..))`，**两侧永远一致**：
         * 把 `dll_load_verdict` 的文案整个改坏，两侧一起变坏、照样一致 → 测试绿。
         * QA 实测正是这个结果（改坏文案 → `exe_goes_through_the_same_verdict_as_dll`
         * 报 `ok`）。
         *
         * 所以必须钉**绝对内容**：dll 侧文案里必须出现"恶意文件"、exe 侧必须出现
         * "恶意程序"且**不得**再出现"恶意文件"（`replace` 真的生效了）。 */
        assert!(
            dll_err.contains("恶意文件"),
            "dll 侧拒绝文案必须含\"恶意文件\"，实际 = {dll_err:?}"
        );
        assert!(
            exe_err.contains("恶意程序"),
            "exe 侧拒绝文案必须含\"恶意程序\"（verify_exe_loadable_with 的 replace 生效），\
             实际 = {exe_err:?}"
        );
        assert!(
            !exe_err.contains("恶意文件"),
            "exe 侧文案里的\"恶意文件\"必须已被 replace 成\"恶意程序\"，实际 = {exe_err:?}"
        );
        assert_eq!(
            dll_err,
            exe_err.replace("恶意程序", "恶意文件"),
            "exe 与 dll 的裁决必须完全一致（只有文案里的\"恶意文件/恶意程序\"不同）"
        );
    }
}
