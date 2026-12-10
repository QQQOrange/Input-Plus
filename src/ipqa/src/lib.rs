//! ipqa —— InputPlus 的 OCR / 翻译 / 识图内核（Quick Achieve 内核的 cdylib 封装）。
//!
//! # 为什么是 Rust + cdylib
//!
//! 这三块能力在 Quick Achieve 里已经打磨了三年：15+ 家 OCR 引擎的差异、
//! 微信 OCR 的 mmmojo 管道协议、11 家翻译接口的签名、10 家识图站点"哪家能真上传、
//! 哪家只能开页面"的实测结论 —— 全在那一份 Rust 代码里。用 C# 重写一遍等于把
//! 这些踩坑记录清零重踩一次。所以内核原样搬过来编成 dll，C# 侧只做界面。
//!
//! # 三条硬约束（违反任何一条都会让 WPF 进程直接消失，或者让错误变成静默的）
//!
//! 一、**每个导出函数的函数体都包在 `catch_unwind` 里**。panic 穿过 FFI 边界是
//!     未定义行为，在 Windows 上表现为整个进程被 abort —— 用户的界面会跟着一起没。
//!     所以 `Cargo.toml` 里不许写 `panic = "abort"`，每个入口都走 [`guarded`]。
//!
//! 二、**字符串一律 UTF-8**。不用 ANSI（Windows 的 ANSI 代码页会把中文路径变成
//!     问号），也不猜编码。出参是 `CString`，由调用方调 [`ipqa_free`] 交还所有权。
//!
//! 三、**错误必须是人话**。被搬的模块里所有 `Err(String)` 都是中文、都写了
//!     "为什么会这样、该怎么办"（那是 QA 三年攒下来的），这里**不许**把它们
//!     改成 `Error: E_FAIL (0x80004005)` 之类的机械翻译 —— 那些字符串会直接
//!     显示在用户的界面上。
//!
//! # 调用顺序
//!
//! ```text
//! ipqa_init(data_dir)     ← 必须先调一次（数据目录：微信 OCR 模型、结果页、日志）
//!   ├─ ipqa_version()            版本号
//!   ├─ ipqa_ocr_engines()        引擎注册表（界面据此渲染列表与凭据表单）
//!   ├─ ipqa_trans_engines()
//!   ├─ ipqa_imgsearch_engines()
//!   ├─ ipqa_ocr(png, len, json)          → {"ok":true,"data":{"text":"…","engine":"…"}}
//!   ├─ ipqa_translate(text, json)        → {"ok":true,"data":{"text":"…"}}
//!   ├─ ipqa_imgsearch(png, len, json)    → {"ok":true,"data":{"url":"https://…"}}
//!   ├─ ipqa_qr_decode(png, len)          → {"ok":true,"data":{"text":"…","count":1}}
//!   │                                     只解码、不联网；"只生成不解码"那条链路的补位
//!   ├─ ipqa_qa_import(qa_dir)            → {"ok":true,"data":{"config":{…},…}}
//!   │                                     只读 + 解密 Quick Achieve 的老数据，见下
//!   ├─ ipqa_image_png(path, &ptr, &len)  → 0 / 负错误码；图片文件解码成 PNG 字节
//!   ├─ ipqa_matte(png, len, &ptr, &len)  → 0 / -5 / 负错误码；本地抠图（去背景）
//!   └─ ipqa_bytes_free(ptr, len)         释放上面两个给的那块内存
//! ipqa_free(p)            ← 上面每个返回的字符串都要还回来
//! ```
//!
//! `ipqa_qa_import` 是**迁移专用**：Quick Achieve 的 `config.json` 可能是
//! Argon2id + AES-256-GCM 的信封（密码在 `backup.key` 里，用 Windows DPAPI 封着）。
//! 它只做"读 + 解"，**不写任何文件、不动 QA 的目录** —— 迁移怎么落盘由 C# 决定。
//!
//! 失败一律 `{"ok":false,"error":"人话"}`。
//!
//! ⚠ **这三个执行函数都是同步阻塞的**（底层是 ureq 同步客户端 + 本地 OCR 的
//! 15 秒硬超时）。C# 侧**不要**在 UI 线程上调，否则窗口会僵住几秒到十几秒。

pub mod config;
pub mod crypto;
pub mod imgupload;
pub mod imgsearch;
// 本地抠图（Levin 2006 闭式解）。纯算法、只依赖 `image`，整文件搬自 QA 的
// `matting.rs`，来源与差异写在那个文件的文件头。
pub mod matting;
pub mod net;
pub mod ocr;
pub mod ocr_engines;
// 二维码解码（v1.8.4）。生成在 C# 侧（QRCoder），这里只负责"把图里的码读出来" ——
// 自检要一条"编进去什么、解出来就是什么"的闭环，光钉 PNG 形状证明不了能扫。
pub mod qr;
pub mod trans;
pub mod trans_engines;
pub mod trans_vendor;
pub mod wechat_ocr;
pub mod win;

use std::ffi::{c_char, CStr, CString};
use std::panic::{catch_unwind, AssertUnwindSafe};

use serde::Deserialize;
use serde_json::{json, Value};

/// 内核版本号（`ipqa_version` 返回它）。
///
/// 带上"内核来自哪一版 QA"：排查时第一句话总是"你装的是哪个版本"，
/// 而这两条线的版本号会各自往前走，只报一个数字说不清。
pub fn version_string() -> String {
    format!(
        "{} (Quick Achieve 内核 3.0.8)",
        env!("CARGO_PKG_VERSION")
    )
}

/* ══════════════════════════════════════════════════════════════════════
 * 请求 JSON
 * ══════════════════════════════════════════════════════════════════════ */

/// 一起识别（OCR）的请求。
///
/// 字段与 Quick Achieve 的 `ocr_creds` + `ocr_opts` 一一对应，只是打平成
/// 一个 JSON：C# 侧一次 P/Invoke 就把"哪家引擎 + 什么凭据 + 什么参数"全传完，
/// 少一次跨边界调用。
#[derive(Debug, Deserialize)]
#[serde(default)]
pub struct OcrReq {
    /// 引擎 id（`ocr_engines::ENGINES[].id`）。`windows` / `wechat` 走本地，不要凭据。
    pub engine: String,
    /// API Key / SecretId / 应用 ID / Bearer token
    pub key: String,
    /// 副凭据（百度 Secret Key / 腾讯 SecretKey / 有道应用密钥）
    pub secret: String,
    /// OpenAI 兼容接口的 base_url（空 = 用注册表预置值）
    pub base: String,
    /// 视觉模型名（空 = 用注册表预置值）
    pub model: String,
    /// 语言档位。`auto` / 空 → 百度通道归一成 `CHN_ENG`（见 `ocr::normalize_lang`）
    pub lang: String,
    /// 百度通道要「高精度版」还是「标准版」
    pub accurate: bool,
    /// 单次请求超时（秒）。底层会 clamp 到 5~60。
    pub timeout_secs: u64,
}

impl Default for OcrReq {
    fn default() -> Self {
        Self {
            engine: String::new(),
            key: String::new(),
            secret: String::new(),
            base: String::new(),
            model: String::new(),
            lang: "auto".to_string(),
            // 与 QA 默认一致：高精度版是默认档（识别率优先，速度差 100ms 量级）
            accurate: true,
            timeout_secs: 60,
        }
    }
}

/// 翻译请求。
#[derive(Debug, Deserialize)]
#[serde(default)]
pub struct TransReq {
    /// 引擎 id（`trans_engines::ENGINES[].id`）
    pub engine: String,
    pub key: String,
    pub secret: String,
    pub base: String,
    pub model: String,
    /// 目标语言代码（`zh` / `en` / `ja` …，也认中文名）
    pub to: String,
    /// 源语言。**目前恒为自动检测**（各家接口的 auto），字段收下但不使用 ——
    /// 保留它是为了 C# 侧的请求形状稳定，将来真要指定源语言时不用改 ABI。
    pub from: String,
}

impl Default for TransReq {
    fn default() -> Self {
        Self {
            engine: String::new(),
            key: String::new(),
            secret: String::new(),
            base: String::new(),
            model: String::new(),
            to: "zh".to_string(),
            from: "auto".to_string(),
        }
    }
}

/// 识图请求。
#[derive(Debug, Deserialize)]
#[serde(default)]
pub struct ImgReq {
    /// 引擎 id（`imgsearch::ENGINES[].id`）
    pub engine: String,
    /// 公网图片地址。**只对"按图片地址搜"的那两家有意义**
    /// （`Mode::Url`：yandex-url / tracemoe-url），其余引擎忽略。
    pub url: String,
}

impl Default for ImgReq {
    fn default() -> Self {
        Self {
            engine: String::new(),
            url: String::new(),
        }
    }
}

/* ══════════════════════════════════════════════════════════════════════
 * 执行体（与 C ABI 分开，单独可测）
 * ══════════════════════════════════════════════════════════════════════ */

/// 识别一张图。
///
/// `png` 其实是"任意图片字节"（PNG / JPEG / BMP / WebP / GIF 都认，见
/// `ocr_engines::mime_of_bytes`），叫 png 只是沿用 ABI 的参数名。
fn ocr_impl(png: &[u8], req: &OcrReq) -> Result<Value, String> {
    let id = req.engine.trim();
    if id.is_empty() {
        return Err("没有指定识别引擎（请求里的 engine 字段是空的）".to_string());
    }
    if png.is_empty() {
        return Err("没有图片内容".to_string());
    }
    let info = ocr_engines::find(id)
        .ok_or_else(|| format!("不认识的识别引擎：{id}（引擎列表见 ipqa_ocr_engines）"))?;
    // 凭据缺失要当场说清楚是哪一样，别让用户对着"401"猜。
    if info.need_key && req.key.trim().is_empty() {
        return Err(format!("「{}」需要填 API Key", info.name));
    }
    if info.need_secret && req.secret.trim().is_empty() {
        return Err(format!("「{}」需要填密钥（Secret Key）", info.name));
    }

    let creds = ocr_engines::Creds {
        key: req.key.clone(),
        secret: req.secret.clone(),
        base: req.base.clone(),
        model: req.model.clone(),
    };
    let started = std::time::Instant::now();
    let out = ocr_engines::recognize(
        id,
        &creds,
        png,
        &req.lang,
        req.accurate,
        req.timeout_secs,
        &ocr_engines::OcrUrls::default(),
    )?;
    /* 口径照 QA：**只记引擎 / 字数 / 耗时，绝不记识别出来的文字**。
     * 用户截图里是身份证、聊天记录、合同 —— 日志里出现原文就是事故。 */
    win::log(&format!(
        "ocr: {} 成功，{} 字，耗时 {}ms",
        out.engine,
        out.text.chars().count(),
        started.elapsed().as_millis()
    ));
    /* 两个字段并存，别合并：
     *   · `engine`      = 请求里的 id（`baidu` / `windows` …）—— 给程序用，
     *                     比如"把这条结果记到哪个引擎名下"；
     *   · `engine_name` = 注册表里的显示名（`百度云` / `本地识别` …）—— 给界面用，
     *                     结果窗上那行【标注】直接显示它。
     * 交付说明里写的是"engine 取注册表里的 id"、示例值却是中文名 —— 干脆两个都给，
     * C# 那边取哪个都不会错（多出来的键会被 System.Text.Json 忽略）。 */
    Ok(json!({
        "text": out.text,
        "engine": info.id,
        "engine_name": out.engine,
    }))
}

/// 翻译一段文字。
fn translate_impl(text: &str, req: &TransReq) -> Result<Value, String> {
    let id = req.engine.trim();
    if id.is_empty() {
        return Err("没有指定翻译引擎（请求里的 engine 字段是空的）".to_string());
    }
    if text.trim().is_empty() {
        return Err("没有要翻译的文字".to_string());
    }
    let info = trans_engines::find(id)
        .ok_or_else(|| format!("不认识的翻译引擎：{id}（引擎列表见 ipqa_trans_engines）"))?;
    if info.need_key && req.key.trim().is_empty() {
        return Err(format!("「{}」需要填 API Key", info.name));
    }
    if info.need_secret && req.secret.trim().is_empty() {
        return Err(format!("「{}」需要填密钥（Secret Key）", info.name));
    }
    let creds = trans_engines::Creds {
        key: req.key.clone(),
        secret: req.secret.clone(),
        base: req.base.clone(),
        model: req.model.clone(),
    };
    // 目标语言：认代码也认中文名，认不出来落回 zh（见 trans::normalize_lang）。
    let target = trans::normalize_lang(&req.to);
    let started = std::time::Instant::now();
    // 走**非流式**：DLL 的 ABI 是"一问一答"，流式增量没有地方可送
    // （逐字回传要给 C# 回调，那是另一套 ABI，等真需要时再加）。
    // 老牌三家（百度/谷歌/有道）本来就只支持一问一答，行为完全一致。
    let out = trans_vendor::translate(info, &creds, text, &target)?;
    win::log(&format!(
        "trans: {} → {} 成功，输入 {} 字 / 输出 {} 字，耗时 {}ms",
        info.id,
        target,
        text.chars().count(),
        out.chars().count(),
        started.elapsed().as_millis()
    ));
    Ok(json!({ "text": out }))
}

/// 识图：返回要打开的地址。
///
/// 额外字段 `file`：只有"只吃原生文件框"的那几家（AI 六家）会带 —— 那是
/// 给用户去文件对话框里选的那张临时截图。C# 侧可以把它显示在提示里
/// （"图已存到 …"），不显示也不影响功能。
fn imgsearch_impl(bytes: &[u8], req: &ImgReq) -> Result<Value, String> {
    let id = req.engine.trim();
    if id.is_empty() {
        return Err("没有指定识图引擎（请求里的 engine 字段是空的）".to_string());
    }
    let e = imgsearch::find(id)
        .ok_or_else(|| format!("不认识的识图引擎：{id}（引擎列表见 ipqa_imgsearch_engines）"))?;
    let public = Some(req.url.as_str()).filter(|s| !s.trim().is_empty());
    let url = imgupload::search(e, bytes, public)?;
    /* 需要文件框的那几家要留一张临时图（浏览器不允许往 file 输入框里粘贴）。
     * 写失败只记日志 —— 用户退化成"自己再截一次"，功能不算坏。 */
    let mut data = serde_json::Map::new();
    data.insert("url".to_string(), Value::String(url.clone()));
    if imgsearch::needs_file_pick(e.id) {
        if let Some(p) = imgupload::keep_temp_shot(bytes) {
            /* 统一成 Windows 的反斜杠：宿主会把这个路径**显示**给用户
             * （"图已存到 …"），`C:/Users/a\img\shot.png` 这种混着来的写法
             * 看着像 bug。data_dir 是 C# 传进来的，分隔符风格不由我们决定。 */
            let shown = p.to_string_lossy().replace('/', "\\");
            data.insert("file".to_string(), Value::String(shown));
        }
    }
    /* 日志里的这个 URL 可能是**结果页**（带 `?url=…` 之类），也可能带着某家
     * 上传接口的 query 参数 —— 先打码再截断。**顺序不能反**：先截断会把
     * 一个密钥切成半截，半截照样是泄漏。 */
    win::log(&format!(
        "img: {} → {}",
        e.id,
        net::redact(&url).chars().take(180).collect::<String>()
    ));
    Ok(Value::Object(data))
}

/* ══════════════════════════════════════════════════════════════════════
 * Quick Achieve 数据迁移（只读 + 解密）
 * ══════════════════════════════════════════════════════════════════════ */

/// 从 `backup.key` 里读备份密码。读不到 / 解不开一律返回空串。
///
/// 逐字对应 Quick Achieve `config.rs::load_backup_password`（约 3993 行）的三种形态：
///
///   · v1.4.0 起的 **DPAPI 信封**（`{"qsEnc":2,"alg":"dpapi","data":"…"}`，正常路径）；
///   · 老版本的**明文存档**（`# 注释` + 一行密码）；
///   · 文件不存在 / 解不开 → 空串（调用方按"没有密码"处理）。
///
/// ⚠ 空串不等于"用户没设过密码" —— 也可能是"换过 Windows 用户，DPAPI 解不开"。
///   这两种情况在 `qa_import_impl` 里会给出不同的错误话术，别在这里合并掉。
fn read_backup_password(p: &std::path::Path) -> String {
    let Ok(s) = std::fs::read_to_string(p) else {
        return String::new();
    };
    let s = s.trim();
    if s.is_empty() {
        return String::new();
    }
    if crypto::looks_dpapi(s) {
        return match crypto::decrypt_dpapi(s) {
            Ok(pw) => pw.trim().to_string(),
            Err(e) => {
                // 只记"解不开"，**绝不记密码本身**（日志会被用户发给开发者）。
                win::log(&format!("qa-import: backup.key 解不开（{e}）"));
                String::new()
            }
        };
    }
    // 老格式：跳过以 # 开头的注释行，取第一行非空内容
    for line in s.lines() {
        let t = line.trim();
        if t.is_empty() || t.starts_with('#') {
            continue;
        }
        return t.to_string();
    }
    String::new()
}

/// 读一份 Quick Achieve 的数据目录，把 `config.json` 解成明文对象。
///
/// # 为什么不能"试着 `serde_json::from_str::<Config>` 看成功没有"
///
/// `Config` 整份带 `#[serde(default)]`：加密信封也会"解析成功"，只是内容全默认。
/// QA 在 r92 真机上就吃过这一口（表现是"更新后设置全归零"）。所以判密文**只看**
/// `crypto::envelope_version`，那是唯一权威的判据。
fn qa_import_impl(qa_dir: &str) -> Result<Value, String> {
    let dir = std::path::PathBuf::from(qa_dir.trim());
    if qa_dir.trim().is_empty() {
        return Err("没有指定 Quick Achieve 数据目录".to_string());
    }
    if !dir.is_dir() {
        return Err(format!("这个目录不存在：{}", dir.display()));
    }
    let cfg_path = dir.join("config.json");
    let raw = std::fs::read_to_string(&cfg_path).map_err(|e| {
        if e.kind() == std::io::ErrorKind::NotFound {
            format!("这个目录里没有 config.json：{}", cfg_path.display())
        } else {
            format!("读 config.json 失败（{}）：{e}", cfg_path.display())
        }
    })?;
    if raw.trim().is_empty() {
        return Err(format!("config.json 是空文件：{}", cfg_path.display()));
    }

    // ① 先把密码取出来（有没有是两件事：解 DPAPI 失败也算"没有"）
    let password = read_backup_password(&dir.join("backup.key"));
    let has_password = !password.is_empty();

    // ② 判信封：明文直接用；DPAPI 信封不需要密码；密码信封必须给对密码
    let plain = match crypto::envelope_version(&raw) {
        None => raw,
        Some(v) => crypto::unseal(&raw, &password).map_err(|e| {
            format!(
                "config.json 是加密的（信封 v{v}）但解不开：{e}。\
                 如果你设过备份密码，请确认本机的 backup.key 还在、且是同一个 Windows 用户"
            )
        })?,
    };

    // ③ 解出来的必须是 JSON 对象（QA 的 Config 就是一个对象）
    let config: Value =
        serde_json::from_str(&plain).map_err(|e| format!("配置不是有效 JSON：{e}"))?;
    if !config.is_object() {
        return Err("配置的顶层不是 JSON 对象 —— 这个文件可能不是 Quick Achieve 的配置"
            .to_string());
    }

    /* 日志只记"解开了、有多少个顶层键"，**绝不记内容**（里面有 API Key）。 */
    win::log(&format!(
        "qa-import: {} 解开，顶层 {} 个键，has_password={has_password}",
        cfg_path.display(),
        config.as_object().map(|o| o.len()).unwrap_or(0)
    ));

    Ok(json!({
        "config": config,
        "has_password": has_password,
        // 统一成反斜杠：C# 侧拿这个串直接拼文件名，混用 `/` 和 `\` 虽然 Windows 认，
        // 但 `Path.GetFullPath` / `File.Exists` 之外的日志与显示会很难看（实测混用过）。
        "icons_dir": win_path(&dir.join("icons")),
        "wechat_ocr_dir": win_path(&dir.join("wechat-ocr")),
    }))
}

/// 把路径转成 Windows 习惯的反斜杠形式，只用于**输出给 C#**。
///
/// `PathBuf` 从 `&str` 构造时会原样保留用户传进来的分隔符，
/// 所以 `"C:/x".join("icons")` 会得到 `C:/x\icons`（混用）。
/// 这里只做显示层归一，实际文件操作用的是 `PathBuf` 本身，不受影响。
fn win_path(p: &std::path::Path) -> String {
    p.to_string_lossy().replace('/', "\\")
}

/* ══════════════════════════════════════════════════════════════════════
 * 图片 → PNG
 * ══════════════════════════════════════════════════════════════════════ */

/// `ipqa_image_png` 的错误码（**负值**；0 是成功）。
///
/// 为什么给不同的码而不是统一的 -1：C# 侧要按情况给不同的提示
/// （"文件不存在"和"这张图坏了"对用户是两件事），而 ABI 上只能回一个 `int`。
/// 详细原因另外写进 `ipqa.log`。
pub const IMG_ERR_ARG: i32 = -1;
pub const IMG_ERR_IO: i32 = -2;
pub const IMG_ERR_DECODE: i32 = -3;
pub const IMG_ERR_ENCODE: i32 = -4;
pub const IMG_ERR_PANIC: i32 = -90;

/// `ipqa_matte` 的错误码（**负值**；0 是成功）。命名与 [`IMG_ERR_ARG`] 那套一致。
///
/// 与 `ipqa_image_png` 的**唯一**结构差异：[`MATTE_NO_BACKGROUND`] 不是失败，
/// 它**同时**给了出参（见 [`ipqa_matte`] 的文档）。分这一档是因为"C# 把图抠没了"
/// 和"C# 拿不到图"要给用户两种完全不同的提示 —— 前者是"这张图可能没有背景，
/// 没敢动它"，后者才是报错。
pub const MATTE_ERR_ARG: i32 = -1;
pub const MATTE_ERR_DECODE: i32 = -2;
pub const MATTE_ERR_SOLVE: i32 = -3;
pub const MATTE_ERR_ENCODE: i32 = -4;
/// 主体顶满四边 / 没有可靠背景样本 → 退回**保守结果**（原样的图）并给出这个码。
pub const MATTE_NO_BACKGROUND: i32 = -5;
pub const MATTE_ERR_PANIC: i32 = -90;

/// 读一个图片文件（webp / png / jpg），解码再编码成 **PNG 字节**。
///
/// # 为什么转 PNG 而不是回原始 RGBA
///
/// C# 那边是 `BitmapFrame.Create(stream)`：它吃的是**编码后的图片流**，不吃
/// 裸像素（裸像素要自己造 BitmapSource、还要管 stride 和预乘 alpha）。
/// 一张 256×256 的 RGBA 是 256KB，转成 PNG 通常只有几 KB —— 跨 FFI 传也更省。
///
/// # 为什么 WPF 自己解不了 webp
///
/// `BitmapDecoder` 只认系统装了编码器的格式。WebP 在 Windows 上要用户另装
/// "Webp 图像扩展"，装了才有 —— 也就是说在**大多数机器上解不开**。而
/// Quick Achieve 的图标集里有几百个 `.webp`，迁移时不能指望用户去装扩展。
/// `image` crate 自带 libwebp，所以这条路是稳的。
fn image_png_impl(path: &str) -> Result<Vec<u8>, (i32, String)> {
    let p = std::path::Path::new(path.trim());
    if path.trim().is_empty() {
        return Err((IMG_ERR_ARG, "没有给出图片路径".to_string()));
    }
    let data = std::fs::read(p)
        .map_err(|e| (IMG_ERR_IO, format!("读文件失败（{}）：{e}", p.display())))?;
    if data.is_empty() {
        return Err((IMG_ERR_DECODE, format!("文件是空的：{}", p.display())));
    }
    let img = image::load_from_memory(&data).map_err(|e| {
        (
            IMG_ERR_DECODE,
            format!("这张图解不开（只支持 png / jpeg / webp）：{e}"),
        )
    })?;
    let mut out: Vec<u8> = Vec::new();
    img.write_to(&mut std::io::Cursor::new(&mut out), image::ImageFormat::Png)
        .map_err(|e| (IMG_ERR_ENCODE, format!("转成 PNG 失败：{e}")))?;
    Ok(out)
}

/* ══════════════════════════════════════════════════════════════════════
 * PNG 字节 → 抠好的 PNG 字节（本地抠图 / 去背景）
 * ══════════════════════════════════════════════════════════════════════ */

/// 自动 trimap 的**容差**（色距基准倍数）。
///
/// 48 是从 QA 那边原样带过来的：图标编辑器里"去掉背景"按钮按一下就出结果，
/// 没有滑块可调，所以这里必须选一个能覆盖大多数图标的中间档 —— 太小会把
/// 主体边缘的抗锯齿像素算成背景（边缘发灰），太大又会留一圈原底色。
pub const MATTE_TOLERANCE: u32 = 48;

/// "这张图有没有可信背景"的**对比度下限**（最大背景色距，0..441）。
///
/// 全图到最近背景色的距离都不到 8 → 底和主体肉眼分不开（纯色图、白主体白底），
/// 此时估出来的"底色"就是主体色，抠下去等于把主体一起抠掉。
///
/// 为什么是 8 而不是 0：`matting::build_trimap` 的色距阈值有 4.0 的下限，
/// 也就是说小于 4 的差距本来就会被当成"同一色"；再留一倍余量给渐变底和
/// JPEG 压缩噪声（实测同一块白底在 jpeg 里能有 ±3 的抖动）。
pub const MATTE_MIN_CONTRAST: f32 = 8.0;

/// 把一张 PNG（也吃 jpeg / webp）抠成**透明底 PNG**。
///
/// 返回 `(PNG 字节, no_background)`；`no_background == true` 表示"图上找不到
/// 可信的背景"，此时它给回来的图片是**保守结果**（见下），不是抠好的。
///
/// # 流水线（顺序不能换）
///
/// ```text
/// prepare              解码 + 等比缩到长边 ≤ 512（未知量只有几千个，毫秒级）
/// estimate_background  四周边带聚类估底色（跳过本来透明的像素、最多 12 个代表色）
/// build_trimap         色距 + 边距双判据 → 腐蚀/膨胀留一条窄带（Unknown 才解方程）
/// solve_alpha          闭式解 alpha：拟合背景二次曲面 → 局部前景色 → 颜色解混
/// apply_alpha          alpha **相乘**（原图自带半透明时两者都保留）
/// encode_png           恒走 PNG（图标必须保 alpha）
/// ```
///
/// # 两种"没有背景"的情况，必须分开
///
/// · **本来就是透明底**（四角 alpha 已经是 0）→ 不用抠，`build_trimap` 按原
///   alpha 直接定三态，输出基本等于输入。这算成功（0），不是 -5。
/// · **主体顶满四边 / 主体与底同色**（全图色距都不到 [`MATTE_MIN_CONTRAST`]）→
///   估出来的"背景色"其实是主体色，整张图都会被判成背景，抠下去等于
///   **把图抠没了**。这时退回保守结果：原样返回、`no_background = true`、码 -5。
///
/// 第二种是本段的已知死角，不是算法 bug（见 `matting.rs` 模块注释"已知边界"）。
/// 文案上要让用户看到"这张图可能没有背景"，而不是一个空白的预览。
fn matte_png_impl(bytes: &[u8]) -> Result<(Vec<u8>, bool), (i32, String)> {
    if bytes.is_empty() {
        return Err((MATTE_ERR_ARG, "没有给出图片数据".to_string()));
    }
    let mut rgba = matting::prepare(bytes).map_err(|e| (MATTE_ERR_DECODE, e))?;
    let (w, h) = rgba.dimensions();
    if w < 2 || h < 2 {
        /* 2×2 是 `build_trimap` / `estimate_background` 能工作的下限（四周边带
         * 至少要 2px 才有"环带"可言）。报"图太小"而不是让它算出垃圾。 */
        return Err((
            MATTE_ERR_DECODE,
            format!("图太小了（{w}×{h}），至少 2×2"),
        ));
    }
    let n = (w as usize) * (h as usize);

    // 原来就带透明的像素数（`< 200` 与 `matting::estimate_background` 同一口径）
    let has_transparent = rgba.as_raw().iter().skip(3).step_by(4).any(|a| *a < 200);

    let samples = matting::estimate_background(&rgba);

    /* —— 有没有**可信的背景** ——
     *
     * 判据是"整张图的色距最大值"：如果连离底色最远的那个像素都只在 8 以内，
     * 说明四边估出来的"底色"其实就是主体自己的颜色（主体顶满四边，
     * 或者白主体落在白底上）。这时 `build_trimap` 会把整张图判成背景，
     * 解出来的 alpha 一片 0 —— 用户点一下"去掉背景"，图标就没了。
     *
     * 所以这里先拦下来，退回**保守结果**：原样返回 + -5，
     * 由界面提示"这张图可能没有背景"，而不是把图抠空。
     *
     * 为什么判断放在 build_trimap **之前**而不是之后看 `fg` 的数量：
     * 形态学那一步会把贴边一圈的背景腐蚀成 Unknown，于是纯色图也能算出
     * `fg = 0 / bg ≈ 88%` 这种看着像"主体顶满"的组合 —— 那个信号分辨不出
     * "整张图一个色"和"主体真的顶满四边"，而色距最大值一眼就能分开。
     * （详见 `matting::max_background_distance` 的注释。） */
    let contrast = matting::max_background_distance(&rgba, &samples);
    if !has_transparent && contrast < MATTE_MIN_CONTRAST {
        let png = matting::encode_png(&rgba).map_err(|e| (MATTE_ERR_ENCODE, e))?;
        win::log(&format!(
            "matte: {w}×{h} 没有可信背景（最大色距 {contrast:.1} < {MATTE_MIN_CONTRAST}），原样返回"
        ));
        return Ok((png, true));
    }

    let (tri, (fg, bg, unk)) = matting::build_trimap(&rgba, &samples, MATTE_TOLERANCE, None);
    debug_assert_eq!(fg + bg + unk, n, "trimap 的三态要盖满每个像素");

    /* `solve_alpha` 不返回 Result（它是纯计算，唯一可能的"失败"是内部 panic）。
     * 单独包一层 unwinding 是为了把这种崩掉映射成 -3 而不是笼统的 -90 ——
     * 求解失败与"参数错"在界面上是两个提示。 */
    let alpha = catch_unwind(AssertUnwindSafe(|| {
        matting::solve_alpha(&mut rgba, &tri, None)
    }))
    .map_err(|p| {
        (
            MATTE_ERR_SOLVE,
            format!("alpha 求解失败：{}", panic_text(p.as_ref())),
        )
    })?;

    let removed = matting::apply_alpha(&mut rgba, &alpha);
    let png = matting::encode_png(&rgba).map_err(|e| (MATTE_ERR_ENCODE, e))?;
    win::log(&format!(
        "matte: {w}×{h} fg={fg} bg={bg} unknown={unk} 去掉 {removed}px"
    ));
    Ok((png, false))
}

/* ══════════════════════════════════════════════════════════════════════
 * 引擎注册表 → JSON
 *
 * 字段形状由 C# 侧约定（见交付说明）。多出来的 `note` / `need_base` 是
 * "界面上那行小字"和"要不要显示 base_url 输入框"，都在注册表里现成有。
 * ══════════════════════════════════════════════════════════════════════ */

fn ocr_engines_json() -> Value {
    let list: Vec<Value> = ocr_engines::ENGINES
        .iter()
        .map(|e| {
            json!({
                "id": e.id,
                "name": e.name,
                "kind": e.kind.as_str(),
                "signup": e.signup,
                "docs": e.docs,
                "need_key": e.need_key,
                "need_secret": e.need_secret,
                "need_model": e.need_model,
                "need_base": e.need_base,
                "default_base": e.base,
                "default_model": e.model,
                "note": e.note,
            })
        })
        .collect();
    Value::Array(list)
}

fn trans_engines_json() -> Value {
    let list: Vec<Value> = trans_engines::ENGINES
        .iter()
        .map(|e| {
            json!({
                "id": e.id,
                "name": e.name,
                "kind": e.kind.as_str(),
                "signup": e.signup,
                "docs": e.docs,
                "need_key": e.need_key,
                "need_secret": e.need_secret,
                "need_model": e.need_model,
                "need_base": e.need_base,
                "default_base": e.base,
                "default_model": e.model,
                "note": e.note,
            })
        })
        .collect();
    Value::Array(list)
}

fn imgsearch_engines_json() -> Value {
    let list: Vec<Value> = imgsearch::ENGINES
        .iter()
        .map(|e| {
            json!({
                "id": e.id,
                "name": e.name,
                // 识图这边 `kind` 就是"走法"：upload（软件自己传图）/ page（只开页面）/ url（按地址搜）
                "kind": e.mode.as_str(),
                "signup": e.help,
                "docs": e.help,
                // 识图不需要任何凭据
                "need_key": false,
                "need_secret": false,
                "need_model": false,
                "need_base": e.mode == imgsearch::Mode::Url,
                "default_base": e.page,
                "default_model": "",
                "note": e.note,
                // 这一家要不要留一张临时图（浏览器只吃原生文件框的那几家）
                "needs_file_pick": imgsearch::needs_file_pick(e.id),
                // 能不能真上传（false = 只会打开页面，别在界面上承诺"直接出结果"）
                "can_upload": e.upload != imgsearch::Upload::None,
            })
        })
        .collect();
    Value::Array(list)
}

/* ══════════════════════════════════════════════════════════════════════
 * FFI 小工具
 * ══════════════════════════════════════════════════════════════════════ */

/// 把 panic 的 payload 取成人话。
fn panic_text(p: &(dyn std::any::Any + Send)) -> String {
    if let Some(s) = p.downcast_ref::<&str>() {
        (*s).to_string()
    } else if let Some(s) = p.downcast_ref::<String>() {
        s.clone()
    } else {
        "未知 panic（payload 不是字符串）".to_string()
    }
}

/// 把一个 `String` 交给调用方（所有权转移）。
///
/// # 为什么用 `CString::into_raw`
///
/// 返回 `*mut c_char` + 配套的 [`ipqa_free`] 是 C# `Marshal.PtrToStringUTF8` +
/// 手动释放最省事的组合。**不能用 `std::mem::forget` 的 `Box<str>`**：那样
/// C# 侧无法知道该如何释放，必须由我们提供释放函数，所以干脆统一用 CString。
fn into_c(s: String) -> *mut c_char {
    match CString::new(s) {
        Ok(c) => c.into_raw(),
        // JSON 序列化不会产出 NUL，但万一有（极端错误信息里带了 \0），
        // 宁可回一个固定错误也不能返回空指针 —— 空指针会让 C# 侧 NRE。
        Err(_) => CString::new(r#"{"ok":false,"error":"内部错误: 返回内容含 NUL 字节"}"#)
            .expect("固定串不含 NUL")
            .into_raw(),
    }
}

/// 执行一段可能 panic 的逻辑，把结果包成 `{"ok":…}` 再降到 C 字符串。
///
/// **所有** `#[no_mangle] extern "C"` 入口都必须经过这里（见模块注释第一条硬约束）。
///
/// # 为什么手拼前缀而不是 `json!({"ok":true,"data":data})`
///
/// `serde_json::Value` 的 Map 默认是 `BTreeMap` —— 键会被**按字母排序**，
/// 于是日志里看到的是 `{"data":…,"ok":true}`，和交付说明写的形状顺序不一致。
/// 语义上没差别（JSON 对象无序），但排查时人会先怀疑"是不是 ok 没生效"。
/// 手拼两个前缀就能让输出与文档逐字一致，代价是两行 `format!`。
fn guarded<F>(f: F) -> *mut c_char
where
    F: FnOnce() -> Result<Value, String>,
{
    let outcome = catch_unwind(AssertUnwindSafe(f));
    let text = match outcome {
        Ok(Ok(data)) => format!("{{\"ok\":true,\"data\":{data}}}"),
        /* ⚠ 这是**所有**错误串出到 C# 的唯一闸口，所以在这里兜最后一道打码。
         * 各引擎的实现已经各自打过一遍（`ocr::explain` / `net::redact`），
         * 但漏改一处就是密钥泄漏 —— 用户的截图会直接发到群里。
         * 打码是幂等的：已经成 `***` 的值再打一次还是 `***`，没有副作用。 */
        Ok(Err(msg)) => format!(
            "{{\"ok\":false,\"error\":{}}}",
            Value::String(net::redact(&msg))
        ),
        Err(p) => {
            let msg = net::redact(&format!("内部错误: {}", panic_text(p.as_ref())));
            // panic 必须留痕：宿主那边只会看到一句"内部错误"，没有日志就只能靠猜。
            win::log_sync(&format!("panic: {msg}"));
            format!("{{\"ok\":false,\"error\":{}}}", Value::String(msg))
        }
    };
    into_c(text)
}

/// 读一个 `*const c_char`（UTF-8）。空指针当空串。
///
/// # Safety
///
/// 调用方保证指针要么是 null，要么指向以 0 结尾的合法 UTF-8 字节序列。
unsafe fn read_cstr(p: *const c_char) -> Result<String, String> {
    if p.is_null() {
        return Ok(String::new());
    }
    CStr::from_ptr(p)
        .to_str()
        .map(|s| s.to_string())
        .map_err(|e| format!("参数不是合法 UTF-8：{e}"))
}

/// 读一段二进制（指针 + 长度）。空指针或 0 长度当空切片。
///
/// # Safety
///
/// 调用方保证 `p` 指向至少 `len` 字节的可读内存。
unsafe fn read_bytes<'a>(p: *const u8, len: usize) -> &'a [u8] {
    if p.is_null() || len == 0 {
        return &[];
    }
    std::slice::from_raw_parts(p, len)
}

/* ══════════════════════════════════════════════════════════════════════
 * 导出的 C ABI
 * ══════════════════════════════════════════════════════════════════════ */

/// 初始化。**必须先调**，且在整个进程生命周期里只调一次。
///
/// `data_dir_utf8`：数据目录（UTF-8 的绝对路径）。微信 OCR 的模型目录、
/// 识图结果页、日志都落在它下面。传 null / 空串则退回
/// `%APPDATA%\InputPlus\qa`。
///
/// 返回 `0` = 成功，`-1` = 参数或建目录失败（原因写进 `ipqa.log`）。
///
/// # Safety
///
/// `data_dir_utf8` 要么是 null，要么是指向以 0 结尾的 UTF-8 字符串。
#[no_mangle]
pub extern "C" fn ipqa_init(data_dir_utf8: *const c_char) -> i32 {
    let r = catch_unwind(|| -> Result<std::path::PathBuf, String> {
        let raw = unsafe { read_cstr(data_dir_utf8)? };
        let dir = if raw.trim().is_empty() {
            config::default_data_dir()
        } else {
            std::path::PathBuf::from(raw.trim())
        };
        std::fs::create_dir_all(&dir)
            .map_err(|e| format!("建数据目录失败（{}）：{e}", dir.display()))?;
        config::set_data_dir(dir.clone());
        Ok(dir)
    });
    match r {
        Ok(Ok(dir)) => {
            /* 把 panic 也接进日志：宿主是 WinExe，stderr 没人看，默认 hook 打出去
             * 等于什么都没留下。这里只在 init 之后覆盖（init 之前的 panic 极少，
             * 且那时连数据目录都还不知道）。 */
            std::panic::set_hook(Box::new(|info| {
                win::log_sync(&format!("panic: {info}"));
            }));
            win::log(&format!(
                "=== ipqa {} 初始化，数据目录 {} ===",
                version_string(),
                dir.display()
            ));
            0
        }
        Ok(Err(msg)) => {
            win::log_sync(&format!("ipqa_init 失败：{msg}"));
            -1
        }
        Err(p) => {
            win::log_sync(&format!("ipqa_init panic：{}", panic_text(p.as_ref())));
            -1
        }
    }
}

/// 版本号（形如 `0.1.0 (Quick Achieve 内核 3.0.8)`）。返回值要 [`ipqa_free`]。
#[no_mangle]
pub extern "C" fn ipqa_version() -> *mut c_char {
    guarded(|| Ok(Value::String(version_string())))
}

/// 释放本库返回的所有字符串。传 null 是安全的空操作。
///
/// # Safety
///
/// `p` 必须是本库返回的、还没释放过的指针（同一个指针不能释放两次）。
#[no_mangle]
pub unsafe extern "C" fn ipqa_free(p: *mut c_char) {
    if p.is_null() {
        return;
    }
    drop(CString::from_raw(p));
}

/// OCR 引擎注册表（`{"ok":true,"data":[…]}`）。
#[no_mangle]
pub extern "C" fn ipqa_ocr_engines() -> *mut c_char {
    guarded(|| Ok(ocr_engines_json()))
}

/// 翻译引擎注册表。
#[no_mangle]
pub extern "C" fn ipqa_trans_engines() -> *mut c_char {
    guarded(|| Ok(trans_engines_json()))
}

/// 识图引擎注册表。
#[no_mangle]
pub extern "C" fn ipqa_imgsearch_engines() -> *mut c_char {
    guarded(|| Ok(imgsearch_engines_json()))
}

/// 识别一张图。
///
/// `png` / `len`：图片字节（PNG / JPEG / BMP / WebP / GIF 都认）。
/// `req_json`：`OcrReq` 的 UTF-8 JSON，形状见模块注释。
///
/// ⚠ **同步阻塞**（网络请求 + 本地识别最长 15 秒），C# 侧别在 UI 线程调。
///
/// # Safety
///
/// `png` 指向至少 `len` 字节，`req_json` 是 null 或以 0 结尾的 UTF-8。
#[no_mangle]
pub extern "C" fn ipqa_ocr(png: *const u8, len: usize, req_json: *const c_char) -> *mut c_char {
    guarded(|| {
        let raw = unsafe { read_cstr(req_json)? };
        let req: OcrReq = parse_json_or_default(&raw)?;
        let bytes = unsafe { read_bytes(png, len) };
        ocr_impl(bytes, &req)
    })
}

/// 翻译一段文字。
///
/// `text_utf8`：要翻的原文（UTF-8）。单次上限 20000 字（超了会返回人话错误）。
/// `req_json`：`TransReq` 的 UTF-8 JSON。
///
/// # Safety
///
/// `text_utf8` / `req_json` 要么是 null，要么是以 0 结尾的 UTF-8 字符串。
#[no_mangle]
pub extern "C" fn ipqa_translate(text_utf8: *const c_char, req_json: *const c_char) -> *mut c_char {
    guarded(|| {
        let text = unsafe { read_cstr(text_utf8)? };
        let raw_req = unsafe { read_cstr(req_json)? };
        let req: TransReq = parse_json_or_default(&raw_req)?;
        translate_impl(&text, &req)
    })
}

/// 识图，返回要在浏览器里打开的地址。
///
/// `png` / `len`：截图字节。`req_json`：`ImgReq` 的 UTF-8 JSON。
///
/// # Safety
///
/// `png` 指向至少 `len` 字节，`req_json` 是 null 或以 0 结尾的 UTF-8。
#[no_mangle]
pub extern "C" fn ipqa_imgsearch(png: *const u8, len: usize, req_json: *const c_char) -> *mut c_char {
    guarded(|| {
        let raw = unsafe { read_cstr(req_json)? };
        let req: ImgReq = parse_json_or_default(&raw)?;
        let bytes = unsafe { read_bytes(png, len) };
        imgsearch_impl(bytes, &req)
    })
}

/// 解码一张图里的二维码。
///
/// `png` / `len`：PNG 字节（也认 JPEG / WebP，但契约是 PNG —— 调用方给的是
/// `QrCode.Encode` 刚吐出来的那串字节）。
///
/// 返回 `{"ok":true,"data":{"text":"…","count":1}}`：
///   · `text` —— **第一个**解出来的内容，与编进去的逐字相同（不 trim，见 `qr::decode`）；
///   · `count` —— 真正解出来的二维码个数（不是候选框数量）。
///
/// 图里没有码 / 码解不开 → `{"ok":false,"error":"图里没有识别到二维码"}`；
/// 图本身解不开 → `{"ok":false,"error":"图片解不开：…"}`。
///
/// 这条**不联网、不阻塞**（纯 CPU，一张 264×264 的码是微秒级），
/// 所以和那三个"同步阻塞"的执行函数不是一类。
///
/// # Safety
///
/// `png` 指向至少 `len` 字节的可读内存。
#[no_mangle]
pub extern "C" fn ipqa_qr_decode(png: *const u8, len: usize) -> *mut c_char {
    guarded(|| {
        let bytes = unsafe { read_bytes(png, len) };
        let (text, count) = qr::decode(bytes)?;
        /* 与 `ocr_impl` / `imgsearch_impl` 一样用 `json!` 拼 data。
         * `serde_json::Value` 的 Map 是 BTreeMap，键会按字母排（`count` 在 `text` 前）——
         * JSON 对象本来就无序，C# 侧按名字取，所以不必像 `guarded` 那样手拼前缀。 */
        Ok(json!({ "text": text, "count": count }))
    })
}

/// 迁移：读 Quick Achieve 的数据目录，把 `config.json` 解成明文 JSON 返回。
///
/// `qa_data_dir_utf8` 是**源**目录（如 `C:\Users\你\AppData\Roaming\QuickAchieve`），
/// 不是本库的数据目录。只读 + 解密，不写任何文件。
///
/// 返回 `{"ok":true,"data":{"config":{…},"has_password":true,"icons_dir":"…","wechat_ocr_dir":"…"}}`。
///
/// # Safety
///
/// `qa_data_dir_utf8` 要么是 null，要么是指向以 0 结尾的 UTF-8 字符串。
#[no_mangle]
pub extern "C" fn ipqa_qa_import(qa_data_dir_utf8: *const c_char) -> *mut c_char {
    guarded(|| {
        let dir = unsafe { read_cstr(qa_data_dir_utf8)? };
        qa_import_impl(&dir)
    })
}

/// 读一个图片文件（webp / png / jpg），解码成 **PNG 字节**写进 `out_ptr` / `out_len`。
///
/// 返回 `0` 成功；失败返回负错误码（[`IMG_ERR_ARG`] / [`IMG_ERR_IO`] /
/// [`IMG_ERR_DECODE`] / [`IMG_ERR_ENCODE`] / [`IMG_ERR_PANIC`]），此时两个出参
/// 都会被置为 null / 0（调用方不会拿到野指针）。失败原因另见 `ipqa.log`。
///
/// ⚠ 拿到的内存**必须**用 [`ipqa_bytes_free`] 还，不能 `Marshal.FreeHGlobal`
/// （那块内存是 Rust 的全局分配器分配的）。
///
/// # Safety
///
/// `path_utf8` 是以 0 结尾的 UTF-8；`out_ptr` / `out_len` 是可写指针。
#[no_mangle]
pub extern "C" fn ipqa_image_png(
    path_utf8: *const c_char,
    out_ptr: *mut *mut u8,
    out_len: *mut usize,
) -> i32 {
    // 先把出参清空：调用方拿到失败码时不该看到一个野指针。
    if !out_ptr.is_null() {
        unsafe { *out_ptr = std::ptr::null_mut() };
    }
    if !out_len.is_null() {
        unsafe { *out_len = 0 };
    }
    if out_ptr.is_null() || out_len.is_null() {
        return IMG_ERR_ARG;
    }
    let r = catch_unwind(AssertUnwindSafe(|| -> Result<Vec<u8>, (i32, String)> {
        let path = unsafe { read_cstr(path_utf8) }.map_err(|e| (IMG_ERR_ARG, e))?;
        image_png_impl(&path)
    }));
    match r {
        Ok(Ok(bytes)) => {
            /* 交给 C 侧的内存必须"一块就是这么多字节"：`into_boxed_slice` 会把
             * 多余的容量收掉，于是长度 == 容量 == 分配大小 —— 这样
             * `ipqa_bytes_free` 里 `Vec::from_raw_parts(p, len, len)` 才是合法的。 */
            let boxed = bytes.into_boxed_slice();
            let len = boxed.len();
            let raw = Box::into_raw(boxed) as *mut u8;
            unsafe {
                *out_ptr = raw;
                *out_len = len;
            }
            0
        }
        Ok(Err((code, msg))) => {
            win::log(&format!("img-png: {msg}"));
            code
        }
        Err(p) => {
            let msg = panic_text(p.as_ref());
            win::log_sync(&format!("img-png panic: {msg}"));
            IMG_ERR_PANIC
        }
    }
}

/// 抠图：把一张 PNG / JPEG / WebP 的**字节**抠成透明底 PNG，写进 `out_ptr` / `out_len`。
///
/// # 返回码
///
/// | 码 | 含义 | 出参 |
/// |----|------|------|
/// | `0`  | 抠好了 | 抠完的 PNG |
/// | `-5` [`MATTE_NO_BACKGROUND`] | **不是失败**：主体顶满四边 / 没有可靠背景样本，退回保守结果 | 原样的 PNG（**也填**，见下） |
/// | `-1` [`MATTE_ERR_ARG`] | 参数为空 | null / 0 |
/// | `-2` [`MATTE_ERR_DECODE`] | 解不开 / 图太小 | null / 0 |
/// | `-3` [`MATTE_ERR_SOLVE`] | alpha 求解失败 | null / 0 |
/// | `-4` [`MATTE_ERR_ENCODE`] | PNG 编码失败 | null / 0 |
/// | `-90` [`MATTE_ERR_PANIC`] | 内部 panic（原因见 `ipqa.log`） | null / 0 |
///
/// # ⚠ `-5` 的例外必须照做
///
/// 除了 `-5`，所有非 0 返回码的两个出参都是 `null` / `0`（调用方不会拿到野指针）。
/// `-5` 是唯一**又给码又给图**的分支：那个图是"没敢动"的原图，C# 侧据此可以
/// 提示"这张图可能没有背景"并**保持画布不变**。所以 C# 必须写成
/// "先看 `rc`，`-5` 时照样接手并释放那块内存"，不能按"非 0 就丢弃"处理 ——
/// 丢了就是内存泄漏（`ipqa_bytes_free` 需要那对指针）。
///
/// 出参内存一律用 [`ipqa_bytes_free`] 还，别新开释放函数。
///
/// # Safety
///
/// `png` 指向至少 `len` 字节可读内存；`out_ptr` / `out_len` 是可写指针。
#[no_mangle]
pub extern "C" fn ipqa_matte(
    png: *const u8,
    len: usize,
    out_ptr: *mut *mut u8,
    out_len: *mut usize,
) -> i32 {
    // 先把出参清空：调用方拿到失败码时不该看到一个野指针。
    if !out_ptr.is_null() {
        unsafe { *out_ptr = std::ptr::null_mut() };
    }
    if !out_len.is_null() {
        unsafe { *out_len = 0 };
    }
    if out_ptr.is_null() || out_len.is_null() {
        return MATTE_ERR_ARG;
    }
    let r = catch_unwind(AssertUnwindSafe(
        || -> Result<(Vec<u8>, bool), (i32, String)> {
            let bytes = unsafe { read_bytes(png, len) };
            matte_png_impl(bytes)
        },
    ));
    match r {
        Ok(Ok((bytes, no_bg))) => {
            /* 与 `ipqa_image_png` 同一套装箱手法：`into_boxed_slice` 让
             * 长度 == 容量 == 分配大小，`ipqa_bytes_free` 那边才对得上。 */
            let boxed = bytes.into_boxed_slice();
            let n = boxed.len();
            let raw = Box::into_raw(boxed) as *mut u8;
            unsafe {
                *out_ptr = raw;
                *out_len = n;
            }
            if no_bg {
                MATTE_NO_BACKGROUND
            } else {
                0
            }
        }
        Ok(Err((code, msg))) => {
            win::log(&format!("matte: {msg}"));
            code
        }
        Err(p) => {
            let msg = panic_text(p.as_ref());
            win::log_sync(&format!("matte panic: {msg}"));
            MATTE_ERR_PANIC
        }
    }
}

/// 释放 [`ipqa_image_png`] 返回的那块内存。传 null 是安全的空操作。
///
/// # Safety
///
/// `p` / `len` 必须是 `ipqa_image_png` 原样给出来的那一对，且只能释放一次。
#[no_mangle]
pub unsafe extern "C" fn ipqa_bytes_free(p: *mut u8, len: usize) {
    if p.is_null() {
        return;
    }
    drop(Vec::from_raw_parts(p, len, len));
}

/// 解析请求 JSON：空串当 `{}`（全用默认值），非法 JSON 报人话。
fn parse_json_or_default<T: Default + serde::de::DeserializeOwned>(
    raw: &str,
) -> Result<T, String> {
    let t = raw.trim();
    let text = if t.is_empty() { "{}" } else { t };
    serde_json::from_str(text).map_err(|e| format!("请求 JSON 解析失败：{e}"))
}

#[cfg(test)]
mod tests {
    use super::*;

    /// 把 `guarded` 的返回值读回来并释放（模拟 C# 侧那一来一回）。
    fn take(p: *mut c_char) -> Value {
        assert!(!p.is_null(), "guarded 不能返回空指针");
        let s = unsafe { CStr::from_ptr(p) }
            .to_str()
            .expect("返回的必须是合法 UTF-8")
            .to_string();
        unsafe { ipqa_free(p) };
        serde_json::from_str(&s).expect("返回的必须是合法 JSON")
    }

    #[test]
    fn guarded_ok_shape() {
        let v = take(guarded(|| Ok(json!({"text": "你好"}))));
        assert_eq!(v["ok"], json!(true));
        assert_eq!(v["data"]["text"], json!("你好"));
    }

    #[test]
    fn guarded_err_shape() {
        let v = take(guarded(|| Err::<Value, _>("没网".to_string())));
        assert_eq!(v["ok"], json!(false));
        assert_eq!(v["error"], json!("没网"));
    }

    #[test]
    fn guarded_catches_panic() {
        // 这一条是模块注释里第一条硬约束的回归测试：
        // panic 必须变成 {"ok":false}，而不是穿过 FFI 把进程带走。
        let v = take(guarded(|| -> Result<Value, String> {
            panic!("故意炸一下")
        }));
        assert_eq!(v["ok"], json!(false));
        let e = v["error"].as_str().expect("error 必须是字符串");
        assert!(e.starts_with("内部错误: "), "错误要以『内部错误: 』开头：{e}");
        assert!(e.contains("故意炸一下"), "要带出 panic 原文：{e}");
    }

    #[test]
    fn version_is_not_empty() {
        let v = take(guarded(|| Ok(Value::String(version_string()))));
        assert_eq!(v["ok"], json!(true));
        assert!(v["data"].as_str().unwrap().contains(env!("CARGO_PKG_VERSION")));
    }

    #[test]
    fn registries_are_complete() {
        let ocr = take(guarded(|| Ok(ocr_engines_json())));
        let list = ocr["data"].as_array().expect("data 必须是数组");
        /* QA 的注册表里有 16 家（任务书写的是 15，实际数出来 16：
         * windows / wechat / baidu / tencent / youdao / ocrspace / mistral /
         * zhipu / dashscope / ark / siliconflow / moonshot / openai / gemini /
         * openrouter / custom）。这里钉"不少于 15"，加引擎时不必改测试。 */
        assert!(list.len() >= 15, "OCR 引擎只有 {} 家", list.len());
        for id in ["windows", "wechat", "baidu"] {
            assert!(
                list.iter().any(|e| e["id"] == json!(id)),
                "OCR 注册表里没有 {id}"
            );
        }
        // 每家都必须有 id/name/kind 三个非空字段，否则界面上会出现一行空白。
        for e in list {
            assert!(!e["id"].as_str().unwrap_or("").is_empty());
            assert!(!e["name"].as_str().unwrap_or("").is_empty());
            assert!(!e["kind"].as_str().unwrap_or("").is_empty());
        }

        let trans = take(guarded(|| Ok(trans_engines_json())));
        let list = trans["data"].as_array().expect("data 必须是数组");
        assert_eq!(list.len(), 11, "翻译引擎数量变了：{}", list.len());
        for id in ["baidu", "google", "youdao"] {
            assert!(list.iter().any(|e| e["id"] == json!(id)), "翻译注册表里没有 {id}");
        }

        let img = take(guarded(|| Ok(imgsearch_engines_json())));
        let list = img["data"].as_array().expect("data 必须是数组");
        assert!(list.len() >= 10, "识图引擎只有 {} 家", list.len());
        for id in ["yandex", "saucenao", "tracemoe"] {
            assert!(list.iter().any(|e| e["id"] == json!(id)), "识图注册表里没有 {id}");
        }
    }

    #[test]
    fn ocr_req_defaults_match_qa() {
        let r: OcrReq = parse_json_or_default("{}").expect("空对象要能吃");
        assert!(r.accurate, "默认必须是高精度版");
        assert_eq!(r.timeout_secs, 60);
        assert_eq!(r.lang, "auto");
        // C# 那边传的完整形状
        let r: OcrReq = parse_json_or_default(
            r#"{"engine":"baidu","key":"k","secret":"s","base":"","model":"","lang":"CHN_ENG","accurate":false,"timeout_secs":30}"#,
        )
        .expect("完整请求要能解析");
        assert_eq!(r.engine, "baidu");
        assert!(!r.accurate);
        assert_eq!(r.timeout_secs, 30);
    }

    #[test]
    fn translate_req_defaults() {
        let r: TransReq = parse_json_or_default(
            r#"{"engine":"baidu","key":"","secret":"","base":"","model":"","to":"zh","from":"auto"}"#,
        )
        .expect("解析");
        assert_eq!(r.to, "zh");
        assert_eq!(trans::normalize_lang(&r.to), "zh");
        // 脏值也归一得回来，不能变成空白
        assert_eq!(trans::normalize_lang("看不懂"), "zh");
    }

    #[test]
    fn unknown_engine_gives_human_error() {
        let req = OcrReq {
            engine: "nope".to_string(),
            ..Default::default()
        };
        let err = ocr_impl(b"x", &req).expect_err("不认识的引擎必须报错");
        assert!(err.contains("不认识的识别引擎"), "{err}");

        let req = ImgReq {
            engine: "nope".to_string(),
            ..Default::default()
        };
        let err = imgsearch_impl(b"x", &req).expect_err("不认识的引擎必须报错");
        assert!(err.contains("不认识的识图引擎"), "{err}");

        let req = TransReq {
            engine: String::new(),
            ..Default::default()
        };
        let err = translate_impl("hi", &req).expect_err("空引擎必须报错");
        assert!(err.contains("没有指定翻译引擎"), "{err}");
    }

    #[test]
    fn missing_creds_is_reported_before_network() {
        // 百度缺 Key：必须在**发请求之前**就报出来（否则用户要等一次超时才知道）。
        let req = OcrReq {
            engine: "baidu".to_string(),
            ..Default::default()
        };
        let err = ocr_impl(b"\x89PNG\r\n\x1a\n", &req).expect_err("缺 Key 必须报错");
        assert!(err.contains("API Key"), "{err}");

        let req = TransReq {
            engine: "baidu".to_string(),
            ..Default::default()
        };
        let err = translate_impl("hi", &req).expect_err("缺 Key 必须报错");
        assert!(err.contains("API Key"), "{err}");
    }

    #[test]
    fn empty_input_is_rejected() {
        let req = OcrReq {
            engine: "windows".to_string(),
            ..Default::default()
        };
        assert!(ocr_impl(&[], &req).is_err());
        let req = TransReq {
            engine: "baidu".to_string(),
            ..Default::default()
        };
        assert!(translate_impl("   ", &req).is_err());
    }

    #[test]
    fn parse_json_rejects_garbage() {
        let e = parse_json_or_default::<OcrReq>("{not json").expect_err("非法 JSON 必须报错");
        assert!(e.contains("请求 JSON 解析失败"), "{e}");
        // 空串/空白当默认值
        let _: OcrReq = parse_json_or_default("   ").expect("空白要当 {}");
    }

    /* ══════════════════ Quick Achieve 迁移 ══════════════════ */

    /// 每个用例独占一个临时目录（用 pid + tag 区分，避免并行测试互踩）。
    fn scratch_dir(tag: &str) -> std::path::PathBuf {
        let d = std::env::temp_dir().join(format!("ipqa-{tag}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&d);
        std::fs::create_dir_all(&d).expect("建临时目录");
        d
    }

    #[test]
    fn qa_import_reads_plaintext_config() {
        let dir = scratch_dir("qa-plain");
        std::fs::write(
            dir.join("config.json"),
            r#"{"ocr_engine":"baidu","ocr_key":"k1","trans_engine":"google"}"#,
        )
        .expect("写 config.json");
        let v = qa_import_impl(dir.to_str().expect("路径是 UTF-8")).expect("明文配置要能读");
        assert_eq!(v["config"]["ocr_engine"], json!("baidu"));
        assert_eq!(v["config"]["ocr_key"], json!("k1"));
        assert_eq!(v["has_password"], json!(false), "没有 backup.key 就是没密码");
        assert!(v["icons_dir"].as_str().unwrap().ends_with("icons"));
        assert!(v["wechat_ocr_dir"]
            .as_str()
            .unwrap()
            .ends_with("wechat-ocr"));

        // C# 传进来的可能是正斜杠形式（`C:/...`）；输出必须已归一成反斜杠。
        let fwd = dir.to_str().expect("路径是 UTF-8").replace('\\', "/");
        let v2 = qa_import_impl(&fwd).expect("正斜杠输入也要能读");
        let icons = v2["icons_dir"].as_str().expect("icons_dir 是字符串");
        assert!(
            !icons.contains('/'),
            "输出路径不能混用分隔符：{icons}"
        );
        assert_eq!(icons, v["icons_dir"].as_str().unwrap(), "两种写法归一后应一致");
    }

    #[test]
    fn win_path_normalises_mixed_separators() {
        /* C# 传进来的目录常写成 "C:/x/qa"（正斜杠）。`PathBuf` 会原样保留分隔符，
         * 再 `join("icons")` 就变成 `C:/x/qa\icons` —— Windows 认，但日志和
         * `Path.Combine` 之后的结果会很难看，所以输出层统一反斜杠。 */
        let p = std::path::PathBuf::from("C:/x/qa");
        assert_eq!(win_path(&p.join("icons")), r"C:\x\qa\icons");
        // 本来就是反斜杠的不能被改坏（含空格、中文）。
        let q = std::path::Path::new(r"D:\Program Files\Quick Achieve\qa").join("wechat-ocr");
        assert_eq!(win_path(&q), r"D:\Program Files\Quick Achieve\qa\wechat-ocr");
    }

    #[test]
    fn qa_import_unseals_password_envelope_with_dpapi_key() {
        /* 整条真实链路：config.json 用 Argon2id+AES-GCM 加密、backup.key 用 DPAPI
         * 封密码 —— 正是 QA 用户磁盘上那两份文件的样子。DPAPI 只有当前 Windows
         * 用户能解，所以这条也顺带证明了"同一用户下迁移能成"。 */
        let dir = scratch_dir("qa-enc");
        let pw = "pw-测试-123";
        let plain = r#"{"ocr_key":"secret-key","wechat_ocr_path":"D:\\wx"}"#;
        let env = crypto::encrypt(plain, pw).expect("加密配置");
        assert!(
            crypto::envelope_version(&env).is_some(),
            "加密后必须是信封"
        );
        std::fs::write(dir.join("config.json"), &env).expect("写 config.json");
        std::fs::write(dir.join("backup.key"), crypto::encrypt_dpapi(pw).expect("DPAPI 封密码"))
            .expect("写 backup.key");

        let v = qa_import_impl(dir.to_str().unwrap()).expect("密码信封要能解开");
        assert_eq!(v["config"]["ocr_key"], json!("secret-key"));
        assert_eq!(v["config"]["wechat_ocr_path"], json!(r"D:\wx"));
        assert_eq!(v["has_password"], json!(true));
        // 返回体里**不能**出现密码本身（这是最容易写漏的一条）。
        let text = v.to_string();
        assert!(!text.contains(pw), "返回的 JSON 里不许出现密码明文");
    }

    #[test]
    fn qa_import_reports_missing_password() {
        let dir = scratch_dir("qa-nopw");
        let env = crypto::encrypt(r#"{"a":1}"#, "right-pw").expect("加密");
        std::fs::write(dir.join("config.json"), env).expect("写 config.json");
        // 故意不写 backup.key
        let err = qa_import_impl(dir.to_str().unwrap()).expect_err("缺密码必须报错");
        assert!(err.contains("backup.key"), "错误要指向 backup.key：{err}");
        assert!(err.contains("加密"), "错误要说清是加密的：{err}");
    }

    #[test]
    fn qa_import_rejects_bad_input() {
        let err = qa_import_impl("").expect_err("空路径要报错");
        assert!(err.contains("没有指定"), "{err}");

        let ghost = std::env::temp_dir().join("ipqa-绝对不存在的QA目录");
        let err = qa_import_impl(ghost.to_str().unwrap()).expect_err("目录不存在要报错");
        assert!(err.contains("目录不存在"), "{err}");

        let dir = scratch_dir("qa-bad");
        let err = qa_import_impl(dir.to_str().unwrap()).expect_err("没有 config.json 要报错");
        assert!(err.contains("config.json"), "{err}");

        std::fs::write(dir.join("config.json"), "这不是 JSON").expect("写");
        let err = qa_import_impl(dir.to_str().unwrap()).expect_err("非 JSON 要报错");
        assert!(err.contains("不是有效 JSON"), "{err}");

        // 顶层是数组（不是对象）：也要拒绝，否则 C# 侧反序列化会炸在更难懂的地方
        std::fs::write(dir.join("config.json"), "[1,2,3]").expect("写");
        let err = qa_import_impl(dir.to_str().unwrap()).expect_err("顶层非对象要报错");
        assert!(err.contains("顶层不是 JSON 对象"), "{err}");
    }

    /* ══════════════════ 图片 → PNG ══════════════════ */

    /// 造一张真 JPEG 落到磁盘（两头都真走一遍 image 的解码/编码）。
    fn write_jpeg(dir: &std::path::Path, name: &str) -> std::path::PathBuf {
        let img = image::RgbImage::from_pixel(8, 8, image::Rgb([10, 20, 30]));
        let mut jpg: Vec<u8> = Vec::new();
        img.write_to(
            &mut std::io::Cursor::new(&mut jpg),
            image::ImageFormat::Jpeg,
        )
        .expect("编码 JPEG");
        let p = dir.join(name);
        std::fs::write(&p, &jpg).expect("写图片文件");
        p
    }

    #[test]
    fn image_png_converts_jpeg_file() {
        let dir = scratch_dir("img-jpg");
        let p = write_jpeg(&dir, "a.jpg");
        let out = image_png_impl(p.to_str().unwrap()).expect("jpeg 要能转 PNG");
        assert_eq!(&out[..8], b"\x89PNG\r\n\x1a\n", "输出必须是 PNG 魔数");
    }

    #[test]
    fn image_png_error_codes() {
        assert_eq!(image_png_impl("  ").unwrap_err().0, IMG_ERR_ARG);

        let ghost = std::env::temp_dir().join("ipqa-绝对不存在的图.png");
        assert_eq!(
            image_png_impl(ghost.to_str().unwrap()).unwrap_err().0,
            IMG_ERR_IO
        );

        let dir = scratch_dir("img-bad");
        let p = dir.join("bad.webp");
        std::fs::write(&p, b"not an image at all").expect("写");
        assert_eq!(
            image_png_impl(p.to_str().unwrap()).unwrap_err().0,
            IMG_ERR_DECODE
        );
    }

    #[test]
    fn image_png_ffi_roundtrip_and_free() {
        // 这条钉的是"分配/释放配对"：`into_boxed_slice` + `Vec::from_raw_parts`
        // 一旦不匹配（比如容量 != 长度），这里就会崩或读到垃圾。
        let dir = scratch_dir("img-ffi");
        let p = write_jpeg(&dir, "b.jpg");
        let c = CString::new(p.to_str().unwrap()).expect("CString");
        let mut ptr: *mut u8 = std::ptr::null_mut();
        let mut len: usize = 0;
        let rc = ipqa_image_png(c.as_ptr(), &mut ptr, &mut len);
        assert_eq!(rc, 0, "转换必须成功");
        assert!(!ptr.is_null(), "成功时不能给 null");
        assert!(len > 8, "长度看起来不对：{len}");
        let bytes = unsafe { std::slice::from_raw_parts(ptr, len) }.to_vec();
        unsafe { ipqa_bytes_free(ptr, len) };
        assert_eq!(&bytes[..8], b"\x89PNG\r\n\x1a\n");

        // null 指针释放必须安全
        unsafe { ipqa_bytes_free(std::ptr::null_mut(), 0) };
        // 出参为 null 时给 IMG_ERR_ARG，且不能崩
        let rc = ipqa_image_png(c.as_ptr(), std::ptr::null_mut(), std::ptr::null_mut());
        assert_eq!(rc, IMG_ERR_ARG);
    }

    /* ══════════════════ 本地抠图（ipqa_matte） ══════════════════ */

    /// 造一张"白底 + 居中黑色方块"的 PNG **字节**（方块四周留 `pad` 的纯白底）。
    fn white_png_with_block(size: u32, pad: u32) -> Vec<u8> {
        let mut img = image::RgbaImage::from_pixel(size, size, image::Rgba([255, 255, 255, 255]));
        for y in pad..size.saturating_sub(pad) {
            for x in pad..size.saturating_sub(pad) {
                img.put_pixel(x, y, image::Rgba([0, 0, 0, 255]));
            }
        }
        let mut out: Vec<u8> = Vec::new();
        image::DynamicImage::ImageRgba8(img)
            .write_to(
                &mut std::io::Cursor::new(&mut out),
                image::ImageFormat::Png,
            )
            .expect("编码 PNG");
        out
    }

    /// 跑一遍 ABI 并把出参接回来（**`-5` 的那块内存也要接**，见 `ipqa_matte` 文档）。
    fn run_matte(png: &[u8]) -> (i32, Vec<u8>) {
        let mut ptr: *mut u8 = std::ptr::null_mut();
        let mut len: usize = 0;
        let rc = ipqa_matte(png.as_ptr(), png.len(), &mut ptr, &mut len);
        if ptr.is_null() || len == 0 {
            return (rc, Vec::new());
        }
        let bytes = unsafe { std::slice::from_raw_parts(ptr, len) }.to_vec();
        unsafe { ipqa_bytes_free(ptr, len) };
        (rc, bytes)
    }

    #[test]
    fn matte_白底黑块抠成透明底() {
        // 这条是"离线可证"的主证据：不靠眼睛看，直接量四个角和中心的 alpha。
        let src = white_png_with_block(96, 24);
        let (rc, out) = run_matte(&src);
        assert_eq!(rc, 0, "白底黑块必须抠成功");
        assert_eq!(&out[..8], b"\x89PNG\r\n\x1a\n", "输出必须还是 PNG");

        let img = image::load_from_memory(&out).expect("输出要能解码").to_rgba8();
        assert_eq!(img.dimensions(), (96, 96), "尺寸不能变（原图本来 ≤ 512）");

        for (x, y) in [(0u32, 0u32), (95, 0), (0, 95), (95, 95)] {
            let a = img.get_pixel(x, y)[3];
            assert!(a <= 8, "角 ({x},{y}) 的白底应该被抠掉，alpha={a}");
        }
        // 贴边那一圈在 trimap 里是 Unknown，但解混时 I≈B 会自然算出 0 —— 也验一下，
        // 免得"只抠掉四个角、边上一圈白框还在"也被判成通过。
        assert!(
            img.get_pixel(48, 1)[3] <= 8,
            "上边缘的白底也要被抠掉，alpha={}",
            img.get_pixel(48, 1)[3]
        );
        let c = img.get_pixel(48, 48)[3];
        assert!(c >= 247, "方块中心必须还是实心的，alpha={c}");
        // 方块四分之一处（仍在主体内）也要实心
        let q = img.get_pixel(30, 30)[3];
        assert!(q >= 200, "主体内部不该被啃（30,30）alpha={q}");
    }

    #[test]
    fn matte_没可信背景时回5且照样给图() {
        // 整张图一个色 = 主体顶满四边的极端情况。抠下去会把图抠空，
        // 所以必须回 -5 **并**把原样的图还回来（C# 侧据此提示、保持画布不动）。
        let img = image::RgbaImage::from_pixel(64, 64, image::Rgba([30, 40, 50, 255]));
        let mut src: Vec<u8> = Vec::new();
        image::DynamicImage::ImageRgba8(img)
            .write_to(&mut std::io::Cursor::new(&mut src), image::ImageFormat::Png)
            .expect("编码 PNG");

        let (rc, out) = run_matte(&src);
        assert_eq!(rc, MATTE_NO_BACKGROUND, "-5 是「没有可信背景」，不是普通失败");
        assert!(!out.is_empty(), "-5 也要给出保守结果（原图），否则 C# 没东西可显示");

        let got = image::load_from_memory(&out)
            .expect("保守结果也必须是可解码的 PNG")
            .to_rgba8();
        assert_eq!(got.dimensions(), (64, 64));
        // 保守结果 = 没动过：不透明像素一个都不能少
        for (x, y) in [(0u32, 0u32), (32, 32), (63, 63)] {
            let p = got.get_pixel(x, y);
            assert_eq!(p[3], 255, "({x},{y}) 不该被动过，alpha={}", p[3]);
            assert_eq!([p[0], p[1], p[2]], [30, 40, 50], "({x},{y}) 颜色也不该变");
        }
    }

    #[test]
    fn matte_已经透明底的不算没背景() {
        // 透明底的图不需要抠：它已经抠好了，-5 会误报成"这张图没背景"。
        // 用一张中心不透明、四周全透明的图钉住这条。
        let mut img = image::RgbaImage::from_pixel(64, 64, image::Rgba([0, 0, 0, 0]));
        for y in 24..40 {
            for x in 24..40 {
                img.put_pixel(x, y, image::Rgba([200, 30, 30, 255]));
            }
        }
        let mut src: Vec<u8> = Vec::new();
        image::DynamicImage::ImageRgba8(img)
            .write_to(&mut std::io::Cursor::new(&mut src), image::ImageFormat::Png)
            .expect("编码 PNG");

        let (rc, out) = run_matte(&src);
        assert_eq!(rc, 0, "透明底的图要直接算成功，不能回 -5");
        let got = image::load_from_memory(&out).expect("要能解码").to_rgba8();
        assert_eq!(got.get_pixel(0, 0)[3], 0, "角还是透明的");
        assert!(got.get_pixel(32, 32)[3] >= 247, "主体不能被动过");
    }

    #[test]
    fn matte_error_codes_and_null_safety() {
        // 空数据 → -1
        assert_eq!(matte_png_impl(&[]).unwrap_err().0, MATTE_ERR_ARG);
        let mut ptr: *mut u8 = std::ptr::null_mut();
        let mut len: usize = 7; // 故意给个脏值，验证会被清成 0
        assert_eq!(
            ipqa_matte(b"x".as_ptr(), 1, &mut ptr, &mut len),
            MATTE_ERR_DECODE
        );
        assert!(ptr.is_null(), "失败时出参必须是 null");
        assert_eq!(len, 0, "失败时长度必须是 0");

        // 解不开的数据 → -2
        assert_eq!(matte_png_impl(b"not a png at all").unwrap_err().0, MATTE_ERR_DECODE);

        // 1×1 的图 → -2（太小，没有"四边环带"可言）
        let tiny: Vec<u8> = {
            let mut out: Vec<u8> = Vec::new();
            image::DynamicImage::ImageRgba8(image::RgbaImage::from_pixel(
                1,
                1,
                image::Rgba([1, 2, 3, 255]),
            ))
            .write_to(&mut std::io::Cursor::new(&mut out), image::ImageFormat::Png)
            .expect("编码 PNG");
            out
        };
        let err = matte_png_impl(&tiny).unwrap_err();
        assert_eq!(err.0, MATTE_ERR_DECODE);
        assert!(err.1.contains("太小"), "错误要是人话：{}", err.1);

        // 出参为 null → -1，且不能崩
        let rc = ipqa_matte(tiny.as_ptr(), tiny.len(), std::ptr::null_mut(), std::ptr::null_mut());
        assert_eq!(rc, MATTE_ERR_ARG);
    }
}
