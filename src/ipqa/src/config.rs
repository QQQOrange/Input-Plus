//! Quick Achieve `config.rs` 的**薄垫片**。
//!
//! 被搬过来的 ocr / ocr_engines / wechat_ocr 里只用到两样东西：
//! `base64` / `base64_decode`（图片编码）和 `data_dir()`（微信 OCR 找模型目录）。
//! 原版 `config.rs` 有 9000 行（配置、图标、主题、迁移全在里面），搬它是给
//! 自己找麻烦 —— 这里只留函数体逐字复制的那三个，语义一模一样。
//!
//! ⚠ 唯一的行为差异：`data_dir()` 不再读 `QS_DATA_DIR` 之类的环境变量，
//!   而是由 `ipqa_init` 注入（宿主 C# 决定数据放哪）。没初始化时退回
//!   `%APPDATA%\InputPlus\qa` —— 保证任何一条入口在 init 漏调时也不会 panic。

use std::path::PathBuf;
use std::sync::OnceLock;

/// 宿主通过 `ipqa_init` 注入的数据目录。只写一次，之后只读。
static DATA_DIR: OnceLock<PathBuf> = OnceLock::new();

/// 注入数据目录（`ipqa_init` 调用）。重复调用以**第一次**为准。
///
/// # 为什么是"第一次为准"而不是"后写覆盖"
///
/// 微信 OCR 那条路会在后台线程里按这个目录去 `LoadLibrary`。目录要是能在
/// 运行中被换掉，DLL 校验（签名 + 白名单）就会和实际加载的路径出现竞争窗口 ——
/// 安全校验最怕的就是"验的是 A、加载的是 B"。所以这里钉死。
pub fn set_data_dir(p: PathBuf) {
    let _ = DATA_DIR.set(p);
}

/// 数据目录。没初始化时退回 [`default_data_dir`]。
///
/// 不 `create_dir_all`：调用方写文件前自己会建（`ipqa_init` 里统一建一次），
/// 而 `data_dir()` 在只读路径上也会被调用（比如拼日志路径），不该有副作用。
pub fn data_dir() -> PathBuf {
    if let Some(p) = DATA_DIR.get() {
        return p.clone();
    }
    default_data_dir()
}

/// 兜底数据目录：`%APPDATA%\InputPlus\qa`。
///
/// 与宿主自己用的 `%APPDATA%\InputPlus` 同名但落在 `qa` 子目录，
/// 免得内核的日志 / 结果页 / 微信 OCR 模型和宿主的配置混在一起。
/// `%APPDATA%` 取不到（服务账户、极简环境）时退到临时目录 —— **必须**给一个
/// 可写的绝对路径，否则微信 OCR 那条路会在"找模型目录"时拿到相对路径并失败。
pub fn default_data_dir() -> PathBuf {
    let base = std::env::var_os("APPDATA")
        .map(PathBuf::from)
        .unwrap_or_else(std::env::temp_dir);
    base.join("InputPlus").join("qa")
}

/* ── 下面两个函数逐字复制自 Quick Achieve `src/config.rs`（约 6250 / 6277 行）──
 *
 * 为什么不用 base64 crate：它只有十几行，且解码是**宽容**语义
 * （遇到非字母表字符直接跳过、遇 '=' 就停）。各家接口回来的 base64 里
 * 偶尔带换行或 URL-safe 变体，宽容解码比严格报错实用。
 */

/* ── 测试用串行锁 ──────────────────────────────────────────────────────
 *
 * 搬过来的 `crypto.rs` 里有一条断言"同一个密码两次加密，盐必须相同"（缓存起
 * 作用了），它对**进程级缓存被别的测试换掉**极其敏感。QA 那边靠这把锁把
 * "会落盘加密的用例"排开。这里保留同名函数，语义一样：拿到锁 = 这段时间
 * 没人在动加密缓存。
 */
#[cfg(test)]
static CFG_TEST_LOCK: std::sync::Mutex<()> = std::sync::Mutex::new(());

/// 测试用串行锁。**中毒也照样给锁**（`unwrap_or_else(into_inner)`）——
/// 一个测试 panic 不该让后面所有测试跟着连环失败。
#[cfg(test)]
pub fn test_lock() -> std::sync::MutexGuard<'static, ()> {
    CFG_TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner())
}

const B64: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
/// 标准 base64 编码（带 `=` 补齐）。
pub fn base64(data: &[u8]) -> String {
    let mut out = String::with_capacity(data.len().div_ceil(3) * 4);
    for chunk in data.chunks(3) {
        let b0 = chunk[0] as u32;
        let b1 = *chunk.get(1).unwrap_or(&0) as u32;
        let b2 = *chunk.get(2).unwrap_or(&0) as u32;
        let n = (b0 << 16) | (b1 << 8) | b2;
        out.push(B64[((n >> 18) & 63) as usize] as char);
        out.push(B64[((n >> 12) & 63) as usize] as char);
        out.push(if chunk.len() > 1 {
            B64[((n >> 6) & 63) as usize] as char
        } else {
            '='
        });
        out.push(if chunk.len() > 2 {
            B64[(n & 63) as usize] as char
        } else {
            '='
        });
    }
    out
}

/// 宽容 base64 解码：非法字符跳过，遇到 `=` 立即结束。
pub fn base64_decode(s: &str) -> Vec<u8> {
    let mut acc: u32 = 0;
    let mut bits = 0u32;
    let mut out = Vec::with_capacity(s.len() / 4 * 3 + 3);
    for c in s.bytes() {
        let v = match c {
            b'A'..=b'Z' => c - b'A',
            b'a'..=b'z' => c - b'a' + 26,
            b'0'..=b'9' => c - b'0' + 52,
            b'+' => 62,
            b'/' => 63,
            b'=' => break,
            _ => continue,
        } as u32;
        acc = (acc << 6) | v;
        bits += 6;
        if bits >= 8 {
            bits -= 8;
            out.push(((acc >> bits) & 0xFF) as u8);
        }
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn base64_roundtrip() {
        for case in [
            &b""[..],
            b"f",
            b"fo",
            b"foo",
            b"foob",
            b"fooba",
            b"foobar",
            &[0u8, 255, 128, 1, 2, 3],
        ] {
            let enc = base64(case);
            assert_eq!(base64_decode(&enc), case, "case = {case:?}");
        }
    }

    #[test]
    fn base64_matches_rfc4648_vectors() {
        // RFC 4648 §10 的标准测试向量。
        assert_eq!(base64(b""), "");
        assert_eq!(base64(b"f"), "Zg==");
        assert_eq!(base64(b"fo"), "Zm8=");
        assert_eq!(base64(b"foo"), "Zm9v");
        assert_eq!(base64(b"foob"), "Zm9vYg==");
        assert_eq!(base64(b"fooba"), "Zm9vYmE=");
        assert_eq!(base64(b"foobar"), "Zm9vYmFy");
    }

    #[test]
    fn base64_decode_is_lenient() {
        // 换行 / 空格要跳过（各家接口回来的 base64 偶尔带折行）。
        assert_eq!(base64_decode("Zm9v\nYmFy"), b"foobar");
        // 遇到 '=' 就停，后面的内容忽略。
        assert_eq!(base64_decode("Zm8=garbage"), b"fo");
    }

    #[test]
    fn data_dir_is_stable_without_init() {
        // 没 init 时也必须给一个绝对路径，且两次调用一致。
        let a = data_dir();
        let b = data_dir();
        assert_eq!(a, b);
        assert!(a.is_absolute(), "兜底数据目录必须是绝对路径：{a:?}");
    }
}
