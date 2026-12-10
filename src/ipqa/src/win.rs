//! Quick Achieve `win.rs` 的**薄垫片**：只留被搬过来的四个内核模块用到的那几个函数。
//!
//! 原版 `win.rs` 有 5500 行（输入注入、UIA 取词、抓屏、提权、开机自启全在里面），
//! 那些能力在 InputPlus 里已经有 C# 实现，搬过来只会重复造轮子。这里保留：
//!
//!   · [`log`] / [`log_sync`] —— 内核模块里散落着几十条"为什么这么写"的运行期证据，
//!     全都走这两个函数；
//!   · [`hkcu_get_sz`] —— 微信 OCR 靠它从注册表找微信安装目录；
//!   · [`test_escape_hatch`] / [`test_escape_flag`] —— 微信 OCR 的排障逃生口，
//!     函数体**逐字照抄**（release 构建下恒失效，这是原来就有的安全闸门，不能松）。
//!
//! # 与 QA 版的差异（就这两条，别处都是原样）
//!
//! 一、**日志永远写、不往 stdout 打**。QA 是 WinExe 但带控制台调试路径；宿主是
//!     WPF（`WinExe`），stdout 根本没人看。这里固定写 `<data_dir>/ipqa.log`。
//! 二、超过 2 MB 时**轮转**（改名成 `ipqa.1.log`）而不是原地截断 —— 理由见
//!     [`log_flush_loop`] 里那段注释（QA 真机上吃过"出事前那几分钟被抹掉"的亏）。

use std::time::Duration;

use windows::core::PCWSTR;
use windows::Win32::System::Registry::{
    RegCloseKey, RegOpenKeyExW, RegQueryValueExW, HKEY, HKEY_CURRENT_USER, KEY_QUERY_VALUE,
};

/// 日志文件体积上限：超过就轮转（主文件 + 一代历史，总量上限 4 MB）。
const LOG_MAX_BYTES: u64 = 2_000_000;

/// 转成以 0 结尾的宽字符（Win32 API 只吃这个）。
pub fn wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain(std::iter::once(0)).collect()
}

/* ------------------------------------------------------------------ */
/* 日志                                                                */
/* ------------------------------------------------------------------ */

/* 日志写入用的后台线程和通道。
 *
 * 为什么要有它：调用方里有微信 OCR 的回调线程（mmmojo 的读回调是**别人的**
 * 线程，在里面做磁盘 IO 会把整条管道拖慢，表现为"识别越来越慢直到超时"），
 * 还有 OCR 的并行多引擎路径。以前每条日志都是"打开文件 + 写一行 + 关闭"，
 * 现在 log() 只往通道里塞一行（队列满就丢弃），真正的文件 IO 由后台线程批量做。
 *
 * 这层缓冲是照 QA 原样搬的 —— 那里踩过的坑是同一条。 */
static LOG_TX: std::sync::OnceLock<Option<std::sync::mpsc::SyncSender<String>>> =
    std::sync::OnceLock::new();

fn log_writer() -> Option<&'static std::sync::mpsc::SyncSender<String>> {
    LOG_TX
        .get_or_init(|| {
            let (tx, rx) = std::sync::mpsc::sync_channel::<String>(2048);
            if std::thread::Builder::new()
                .name("ipqa-log".into())
                .spawn(move || log_flush_loop(rx))
                .is_err()
            {
                return None;
            }
            Some(tx)
        })
        .as_ref()
}

fn log_flush_loop(rx: std::sync::mpsc::Receiver<String>) {
    use std::io::Write;
    let p = crate::config::data_dir().join("ipqa.log");
    /* 目录可能在 init 之后被用户删掉（清理软件、手动清空）。落盘前补建一次 ——
     * 日志写不进去不该是"整块功能静默失效"的理由，但也不该每行都试着建目录。 */
    if let Some(dir) = p.parent() {
        if !dir.exists() {
            let _ = std::fs::create_dir_all(dir);
        }
    }
    let mut buf: Vec<String> = Vec::new();
    loop {
        // 攒够一批、或等 300ms 没新东西就落一次盘；期间开着的句柄一直复用。
        match rx.recv_timeout(Duration::from_millis(300)) {
            Ok(line) => buf.push(line),
            Err(std::sync::mpsc::RecvTimeoutError::Timeout) => {
                if buf.is_empty() {
                    continue;
                }
            }
            Err(std::sync::mpsc::RecvTimeoutError::Disconnected) => {
                break;
            }
        }
        while buf.len() < 512 {
            match rx.try_recv() {
                Ok(line) => buf.push(line),
                Err(_) => break,
            }
        }
        if buf.is_empty() {
            continue;
        }
        /* 超过 2MB 时**轮转**而不是原地截断。
         *
         * 原来是 `truncate(true)` —— 从头重写。问题是它正好会抹掉最需要的那一段：
         * 卡死 / 崩溃之后重启，日志刚好越过 2MB，于是"出事前那几分钟"被清空，
         * 只剩重启后的几百行。
         *
         * 现在改名成 `ipqa.1.log`（覆盖上一代），主文件从空开始 —— 永远保留
         * 一节前一世代的历史，总量上限 4MB。 */
        let too_big = std::fs::metadata(&p)
            .map(|m| m.len() > LOG_MAX_BYTES)
            .unwrap_or(false);
        let mut opt = std::fs::OpenOptions::new();
        opt.create(true).append(true);
        if too_big {
            let p_old = crate::config::data_dir().join("ipqa.1.log");
            let _ = std::fs::rename(&p, &p_old);
            opt = std::fs::OpenOptions::new();
            opt.create(true).append(true);
        }
        if let Ok(mut f) = opt.open(&p) {
            if too_big {
                let _ = writeln!(f, "[上一段日志已轮转到 ipqa.1.log]");
            }
            for line in buf.drain(..) {
                let _ = writeln!(f, "{}", line);
            }
            let _ = f.flush();
        }
    }
}

/// 现在时刻，形如 `2026-11-13 10:04:36.123`（**本地时间**）。
///
/// 用 `GetLocalTime` 而不是自己从 UNIX 秒算：时区、夏令时都交给系统，
/// 也省得为一行日志引日期库。打 `{:?}` 的 SystemTime 会得到
/// `intervals: 134390073465027177` 这种要把人逼疯的东西（QA 的教训）。
pub fn now_stamp() -> String {
    use windows::Win32::System::SystemInformation::GetLocalTime;
    let t = unsafe { GetLocalTime() };
    format!(
        "{:04}-{:02}-{:02} {:02}:{:02}:{:02}.{:03}",
        t.wYear, t.wMonth, t.wDay, t.wHour, t.wMinute, t.wSecond, t.wMilliseconds
    )
}

/// 写一行日志（异步入队，队列满就丢）。
///
/// 绝不能反过来把业务线程堵住 —— 堵住的后果在 OCR 那边是"识别超时"，
/// 而超时的表象和"模型不行"一模一样，排查成本极高。
pub fn log(msg: &str) {
    let Some(tx) = log_writer() else { return };
    let line = format!("[{}] {}", now_stamp(), msg);
    // try_send：队列满就丢 —— 日志永远是"有就行"
    let _ = tx.try_send(line);
}

/// **同步**写一行日志（绕过后台队列，直接落盘）。
///
/// 只给"马上就要放弃 / 超时返回"的那几条路径用：那些行是在错误返回前几百微秒
/// 内产生的，后台写线程大概率还没被调度到，走队列的话这一行会直接丢 ——
/// 排查时的表现是"日志里一行都没有，看起来像日志开关没生效"（QA 真踩过）。
pub fn log_sync(msg: &str) {
    use std::io::Write;
    let dir = crate::config::data_dir();
    if !dir.exists() {
        let _ = std::fs::create_dir_all(&dir);
    }
    let p = dir.join("ipqa.log");
    let line = format!("[{}] {}", now_stamp(), msg);
    if let Ok(mut f) = std::fs::OpenOptions::new().create(true).append(true).open(&p) {
        let _ = writeln!(f, "{}", line);
        let _ = f.flush();
    }
}

/* ------------------------------------------------------------------ */
/* 测试逃生口的统一闸门（v3.0.5）                                        */
/* ------------------------------------------------------------------ */

/// 读一个**仅测试用**的环境变量；release 构建下一律当作"没设"。
///
/// # 为什么要有这道门
///
/// `QS_WECHAT_OCR_EXE` / `QS_WECHAT_LIB_DIR` 把要 `LoadLibrary` 的 **DLL 路径**
/// 指到任意目录 —— 同用户的低完整性进程只要能写 HKCU 环境变量就能设它们，
/// 那就是一条"从普通用户到加载任意 DLL"的路。**release 构建下这些变量彻底失效。**
///
/// debug 构建和 `cargo test` 不受影响（排障要用）。函数体与 QA 逐字相同。
///
/// ⚠ 返回 `None` 时调用方必须走"写死的生产默认值"，**不许**因此报错或降级。
#[inline]
pub fn test_escape_hatch(name: &str) -> Option<String> {
    if cfg!(any(debug_assertions, test)) {
        std::env::var(name).ok().filter(|s| !s.trim().is_empty())
    } else {
        None
    }
}

/// `test_escape_hatch` 的布尔版：变量值恰好是 `"1"` 才算开。
#[inline]
pub fn test_escape_flag(name: &str) -> bool {
    if cfg!(any(debug_assertions, test)) {
        std::env::var(name).map(|v| v == "1").unwrap_or(false)
    } else {
        false
    }
}

/* ------------------------------------------------------------------ */
/* 注册表（只读一个 REG_SZ，给微信 OCR 找安装目录用）                    */
/* ------------------------------------------------------------------ */

/// 读 HKCU 下的一个 REG_SZ（空串 / 读不到都算 `None`）。
pub fn hkcu_get_sz(sub: &str, name: &str) -> Option<String> {
    reg_read_sz(HKEY_CURRENT_USER, sub, name)
}

/// 读一个 REG_SZ。**逐字复制**自 QA `win.rs`（约 606 行）。
///
/// 为什么手写而不是用 `RegGetValueW`：这边只读 HKCU、只读一种类型，
/// 手写这条路径的字节布局最可控（`RegGetValueW` 在 32/64 位视图上的
/// 重定向规则会把"微信装在 Program Files 还是 Program Files (x86)"搞混）。
fn reg_read_sz(root: HKEY, sub: &str, name: &str) -> Option<String> {
    unsafe {
        let subw = wide(sub);
        let mut hkey = HKEY::default();
        if RegOpenKeyExW(root, PCWSTR(subw.as_ptr()), None, KEY_QUERY_VALUE, &mut hkey).0 != 0 {
            return None;
        }
        let namew = wide(name);
        let mut buf = [0u8; 1024];
        let mut size = buf.len() as u32;
        let rc = RegQueryValueExW(
            hkey,
            PCWSTR(namew.as_ptr()),
            None,
            None,
            Some(buf.as_mut_ptr()),
            Some(&mut size),
        );
        let _ = RegCloseKey(hkey);
        if rc.0 != 0 || size < 2 {
            return None;
        }
        let units = (size as usize / 2).min(buf.len() / 2);
        let mut v: Vec<u16> = (0..units)
            .map(|i| u16::from_le_bytes([buf[i * 2], buf[i * 2 + 1]]))
            .collect();
        while v.last() == Some(&0) {
            v.pop();
        }
        let s = String::from_utf16_lossy(&v).trim().to_string();
        if s.is_empty() {
            None
        } else {
            Some(s)
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn wide_is_nul_terminated() {
        let w = wide("ab");
        assert_eq!(w, vec![b'a' as u16, b'b' as u16, 0]);
        // 中文也要能转（微信安装路径里带中文是常态）。
        let w = wide("微信");
        assert_eq!(w.last(), Some(&0));
        assert_eq!(w.len(), 3, "两个汉字 + 一个结尾 0");
    }

    #[test]
    fn now_stamp_shape() {
        let s = now_stamp();
        // `YYYY-MM-DD HH:MM:SS.mmm`
        assert_eq!(s.len(), 23, "时间戳长度不对：{s}");
        assert_eq!(s.as_bytes()[4], b'-');
        assert_eq!(s.as_bytes()[10], b' ');
        assert_eq!(s.as_bytes()[19], b'.');
    }

    #[test]
    fn log_writes_into_data_dir() {
        // 用临时目录当 data_dir，验证日志真的落在 ipqa.log 里。
        let dir = std::env::temp_dir().join(format!("ipqa-win-test-{}", std::process::id()));
        std::fs::create_dir_all(&dir).expect("建临时目录");
        crate::config::set_data_dir(dir.clone());
        // 注意：DATA_DIR 是进程级 OnceLock，这里 set 之后所有测试都看这个目录。
        // 单测只断言"文件被创建且内容含标记"，不依赖目录具体是哪一个。
        log_sync("ipqa-selftest-marker");
        let p = crate::config::data_dir().join("ipqa.log");
        let text = std::fs::read_to_string(&p).unwrap_or_default();
        assert!(
            text.contains("ipqa-selftest-marker"),
            "日志里没找到标记行，实际读的是 {p:?}"
        );
    }

    #[test]
    fn escape_hatch_works_in_debug() {
        /* 这道闸门只在 debug / test 构建下放行，release 下恒为 None / false
         * （见 test_escape_hatch 的注释）。所以 `cargo test --release` 跑到的
         * 时候要整条跳过 —— 否则它会红，而红的不是 bug，是它在正确地工作。 */
        if !cfg!(debug_assertions) {
            return;
        }
        std::env::set_var("QS_IPQA_SELFTEST", "1");
        assert_eq!(
            test_escape_hatch("QS_IPQA_SELFTEST").as_deref(),
            Some("1")
        );
        assert!(test_escape_flag("QS_IPQA_SELFTEST"));
        std::env::remove_var("QS_IPQA_SELFTEST");
        assert_eq!(test_escape_hatch("QS_IPQA_SELFTEST"), None);
    }

    #[test]
    fn hkcu_read_missing_key_is_none() {
        // 读一个几乎不可能存在的键：必须安全返回 None 而不是 panic。
        assert_eq!(
            hkcu_get_sz("Software\\IPQA\\DefinitelyNotInstalled", "Nope"),
            None
        );
    }

    #[test]
    fn log_queue_never_blocks() {
        use std::time::Instant;
        // 连写 5000 行进队列（容量 2048）：必须全程不阻塞、不 panic。
        // 这里只钉"不卡住"这个性质，文件内容由 log_writes_into_data_dir 覆盖。
        let t0 = Instant::now();
        for i in 0..5000 {
            log(&format!("ipqa-flood-{i}"));
        }
        assert!(
            t0.elapsed() < Duration::from_secs(10),
            "写日志把线程堵住了：{:?}",
            t0.elapsed()
        );
    }
}
