//! 识图的**执行层**：把一张截图变成"要在浏览器里打开的地址"。
//!
//! 这里的代码是从 Quick Achieve `src/main.rs` 整体搬过来的（`img_upload` 约 8924 行、
//! `tracemoe_result_page` 约 9179 行、`result_page_path` 约 9378 行），**算法一个字没改**，
//! 只做了三件"搬进 DLL 必须做"的事：
//!
//! 一、**HTTP 上传不再由 UI 线程发起**。`search()` 是同步阻塞的，超时见 [`img_agent`]；
//!     宿主在后台线程里调它就行（C# 侧不要在主线程调，否则窗口会僵住 1~12 秒）。
//! 二、**multipart 的文件名 / Content-Type 按真实字节判**（`mime_of_bytes`）。
//!     QA 那边框选产物固定是 JPEG，所以原来把 `filename="image.jpg"` 写死；
//!     InputPlus 这边传进来的是 PNG，写死就会把 PNG 谎称成 JPEG —— 严格的网关直接 415。
//! 三、**不再做剪贴板 / Ctrl+V / 开标签页**。那是宿主（C#）的事：DLL 只回答
//!     "该打开哪个地址"。所以 `img_open_tab`、`img_clip_restore`、`paste_ctrl_v`
//!     这些一个都没搬。
//!
//! # 失败时的语义（照 QA 的 `open_uploaded`）
//!
//! 上传失败**不是错误**：退回打开这一家的上传页，让用户自己传。这是 r78 的决定
//! —— 否则用户点了一家、失败后**什么页面都没有**，看着像软件坏了。
//! 真正的错误只有"这家引擎不认识"和"按图片地址搜但没给地址"。

use std::path::PathBuf;
use std::time::Duration;

use crate::imgsearch::{self, Engine, Upload};

/// 走一趟识图，返回**要打开的地址**（可能是 `file:///` 本地结果页）。
///
/// `public_url` 只对 `Mode::Url` 那几家有意义（它们要一张公网图片地址拼直链）。
pub fn search(
    e: &'static Engine,
    bytes: &[u8],
    public_url: Option<&str>,
) -> Result<String, String> {
    if bytes.is_empty() {
        return Err("没有图片内容".to_string());
    }
    match e.mode {
        imgsearch::Mode::Url => {
            let Some(u) = public_url.map(str::trim).filter(|s| !s.is_empty()) else {
                return Err(format!(
                    "「{}」是按图片地址搜的引擎：要先在设置里填一张公网图片地址",
                    e.name
                ));
            };
            imgsearch::url_for(e, u).ok_or_else(|| {
                format!("「{}」的图片地址必须以 http:// 或 https:// 开头", e.name)
            })
        }
        imgsearch::Mode::Page => Ok(e.page.to_string()),
        imgsearch::Mode::Upload => {
            // 先真的把图交出去（这才是"框选完直接出结果"）。
            match img_upload(e, bytes) {
                Ok(u) => Ok(u),
                Err(msg) => {
                    /* r78：上传失败退回打开上传页 —— 见模块注释。
                     * 一行日志必须留：这一退让"到底传上去了没有"完全看不见，
                     * 用户报"识图不准"时唯一的线索就是它。 */
                    crate::win::log(&format!(
                        "img: {} 上传失败（{}），退回打开页面 {}",
                        e.id,
                        crate::net::redact(&msg),
                        e.page
                    ));
                    Ok(e.page.to_string())
                }
            }
        }
    }
}

/// 真的 POST 一次图，返回结果页地址。**逐字搬**自 QA `main.rs` 的 `img_upload`。
fn img_upload(e: &Engine, jpeg: &[u8]) -> Result<String, String> {
    if e.upload == Upload::None {
        return Err("这家没有上传接口".into());
    }

    let boundary = format!(
        "----qsBoundary{:016x}{:016x}",
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .map(|d| d.as_nanos())
            .unwrap_or(0),
        std::process::id() as u128
    );

    // 每家要的表单字段/文件字段/请求头都不一样，集中在这里，别散在调用处。
    // ⚠ r70：Origin **按引擎给**。以前硬编码 `https://graph.baidu.com`——
    //    给 Yandex / SauceNAO 也发一个百度 Origin，对方按来源一拦就是
    //    "看着参数都对、就是传不上去"。Origin 本来就是"这个请求从哪个站发出来"
    //    的意思，没有理由三家共用一个。
    // (上传地址, 文件字段名, 附加表单字段, 附加请求头)
    type UploadSpec<'a> = (
        String,
        &'a str,
        Vec<(&'a str, &'a str)>,
        Vec<(&'a str, &'a str)>,
    );
    let (url, file_field, extra_fields, headers): UploadSpec = match e.upload {
        Upload::Baidu => (
            e.page.to_string(),
            "image",
            vec![("from", "pc")],
            // Acs-Token 就是百度的反爬令牌位；**空串也必须带**
            vec![("Acs-Token", ""), ("Origin", "https://graph.baidu.com")],
        ),
        Upload::SauceNao => (
            e.page.to_string(),
            "file",
            vec![("db", "999"), ("output_type", "0")],
            vec![
                ("Referer", "https://saucenao.com/"),
                ("Origin", "https://saucenao.com"),
            ],
        ),
        Upload::Yandex => {
            // request 参数是个 JSON，必须整体百分号编码
            let req = "{\"blocks\":[{\"block\":\"b-page_type_search-by-image__link\"}]}";
            (
                format!(
                    "{}?rpt=imageview&format=json&request={}",
                    e.page,
                    encode_query(req)
                ),
                "upfile",
                vec![],
                vec![("Origin", "https://yandex.ru")],
            )
        }
        Upload::TraceMoe => (
            // r71：cutBorders=true 让服务端先切黑边再比（截图常带黑边），
            // anilistInfo= 让它把番剧信息（含中文片名）直接塞进响应。
            // 这家不看 Origin/Referer，一个额外的头都不用带。
            format!("{}?cutBorders=true&anilistInfo=", e.page),
            "file",
            vec![],
            vec![],
        ),
        Upload::None => return Err("这家没有上传接口".into()),
    };

    /* 按**字节内容**判真实格式（`ocr_engines::mime_of_bytes` 的注释解释了为什么
     * 不能信调用方声称的格式）。文件名跟着 MIME 走：叫 image.png 却声明
     * image/jpeg，SauceNAO 会按扩展名当 JPEG 解，直接回"不支持的文件类型"。 */
    let mime = crate::ocr_engines::mime_of_bytes(jpeg);
    let filename = if mime == "image/jpeg" {
        "image.jpg"
    } else if mime == "image/png" {
        "image.png"
    } else if mime == "image/webp" {
        "image.webp"
    } else if mime == "image/gif" {
        "image.gif"
    } else {
        "image.bmp"
    };

    // 手拼 multipart：ureq 没有 multipart 封装，而格式很死，拼错了对方直接拒。
    let mut body: Vec<u8> = Vec::with_capacity(jpeg.len() + 1024);
    for (k, v) in &extra_fields {
        body.extend_from_slice(format!("--{boundary}\r\n").as_bytes());
        body.extend_from_slice(
            format!("Content-Disposition: form-data; name=\"{k}\"\r\n\r\n{v}\r\n").as_bytes(),
        );
    }
    body.extend_from_slice(format!("--{boundary}\r\n").as_bytes());
    body.extend_from_slice(
        format!(
            "Content-Disposition: form-data; name=\"{file_field}\"; filename=\"{filename}\"\r\n\
             Content-Type: {mime}\r\n\r\n"
        )
        .as_bytes(),
    );
    body.extend_from_slice(jpeg);
    body.extend_from_slice(format!("\r\n--{boundary}--\r\n").as_bytes());

    let agent = img_agent();
    let mut req = agent
        .post(&url)
        .set("Accept", "application/json, text/plain, */*")
        .set(
            "Content-Type",
            &format!("multipart/form-data; boundary={boundary}"),
        );
    // Origin 走上面的 per-engine 表（r70）：Yandex/SauceNAO 不再被塞一个
    // 百度的 Origin。SauceNAO 回的是 HTML，Accept 里的 application/json
    // 它不在乎（照单全收），留着不影响。
    for (k, v) in &headers {
        req = req.set(k, v);
    }
    let resp = req
        .send_bytes(&body)
        .map_err(|err| match err {
            ureq::Error::Status(code, _) => format!("对方返回 {code}"),
            ureq::Error::Transport(t) => {
                // ⚠ 这条会进结果页的失败提示，也会进 ipqa.log；Transport 的 Display
                // 带完整 URL（部分识图接口把 key 放 query），必须先打码再拼。
                let m = crate::net::redact(&t.to_string());
                if m.contains("timed out") {
                    "网络超时".to_string()
                } else {
                    format!("网络不通（{m}）")
                }
            }
        })?;
    let text = resp.into_string().map_err(|_| "读不出响应".to_string())?;
    /* r71 修一个 r70 留下的隐性 bug：这里原来是**无条件** `serde_json::from_str(&text)?`
     * —— 而 SauceNAO 回的是整页 HTML（实测 21706 字节 text/html），JSON 解析必然
     * 失败、直接 return Err，于是下面 SauceNAO 分支是**永远走不到的死代码**：
     * 用户点了 SauceNAO，实际拿到的是"退回打开上传页"。症状不报错、只是结果页
     * 不对，所以 r70 的实测（curl 直接打）没暴露它。
     * 现在按分支惰性解析：只有真要读 JSON 字段的分支才解析。 */
    let parse_json = || -> Result<serde_json::Value, String> {
        /* ⚠ 截断必须按**字符**取，不能 `&text[..80]`：对方回中文错误页时
         * 第 80 字节很可能落在某个三字节汉字的中间，那一下是
         * "byte index is not a char boundary" —— 直接把识图线程 panic 掉，
         * 这一轮剩下的引擎全丢。 */
        serde_json::from_str(&text).map_err(|_| {
            let head: String = text.chars().take(80).collect();
            format!("对方回的不是 JSON：{head}")
        })
    };

    match e.upload {
        Upload::SauceNao => {
            /* SauceNAO 的响应体**就是结果页本身**（实测 21910 字节、含 similarity）。
             * 它没有可重开的 GET 地址，所以把这份 HTML 存下来再交给浏览器。
             *
             * ⚠ 存进 `<data_dir>/img`（和临时图同一个目录，文件名每次独有，
             *   见 result_page_path），由 img_temp_cleanup 统一清理。 */
            // 粗判是否真的是结果页：出错页通常很短，且没有这些标记。
            // （注意：Rust 没有 JS 那种 /re/i.test —— 上一版我照 JS 写法抄过来，
            //  编译直接报 "expected expression, found `/`"。这里用小写比较即可。）
            let low = text.to_ascii_lowercase();
            let looks_result = text.len() >= 2000
                && (low.contains("similarity")
                    || low.contains("resultcontent")
                    || low.contains("resulttable"));
            if !looks_result {
                return Err("SauceNAO：没拿到结果页".into());
            }
            let f = result_page_path("saucenao-result")?;
            if let Err(err) = std::fs::write(&f, text.as_bytes()) {
                return Err(format!("存结果页失败：{err}"));
            }
            Ok(file_url(&f))
        }
        Upload::Baidu => {
            let json = parse_json()?;
            let u = json
                .get("data")
                .and_then(|d| d.get("url"))
                .and_then(|u| u.as_str())
                .unwrap_or("");
            if u.starts_with("https://") {
                Ok(u.to_string())
            } else {
                // 百度拒绝时是 {"status":1,"msg":"Reject"}
                let msg = json
                    .get("msg")
                    .and_then(|m| m.as_str())
                    .unwrap_or("没给结果地址");
                Err(format!("百度：{msg}"))
            }
        }
        Upload::Yandex => {
            let json = parse_json()?;
            let id = json
                .get("blocks")
                .and_then(|b| b.get(0))
                .and_then(|b| b.get("params"))
                .and_then(|p| p.get("cbirId"))
                .and_then(|v| v.as_str())
                .unwrap_or("");
            if id.is_empty() {
                Err("Yandex：没拿到 cbir_id".into())
            } else {
                Ok(format!(
                    "https://yandex.ru/images/search?rpt=imageview&cbir_id={}",
                    encode_query(id)
                ))
            }
        }
        Upload::TraceMoe => tracemoe_result_page(&text),
        Upload::None => Err("这家没有上传接口".into()),
    }
}

/// 识图上传**共享一个 Agent**（而不是每轮现建），复用 TCP+TLS 连接。
///
/// 为什么值得：`ureq::Agent` 内部带**连接池**。以前每次 `img_upload` 都
/// `AgentBuilder::new()` —— 一次识图要跟 2~4 个 host 说话，每个都从头握手
/// （TLS 建连实测 100~300ms）。用户抱怨的"好几秒"里，这部分是纯浪费。
///
/// ⚠ 超时和 UA 必须**跟着 Agent 一起定**（建好之后改不了）：connect 8s / 整体 12s。
fn img_agent() -> ureq::Agent {
    static POOL: std::sync::OnceLock<ureq::Agent> = std::sync::OnceLock::new();
    POOL.get_or_init(|| {
        ureq::AgentBuilder::new()
            /* ★ r94：**IPv4 优先** —— 这才是用户报"百度识图好慢"的真根因。
             *
             * 本机是「假 IPv6」环境：`graph.baidu.com` 的 getaddrinfo 把
             * 两条 AAAA 排在两条 A 前面，而 IPv6 实测 **6 秒超时**（有地址、
             * 有默认路由，上游却是黑的），IPv4 只要 14~27ms 就通。
             * ureq 按 getaddrinfo 顺序逐个试 → 每个上传请求先白等一次
             * IPv6 超时。日志实证：`baidu 上传完成，开结果页（6613ms）`，
             * 而同一个请求换成 IPv4 只要 0.6~1.0 秒。
             *
             * 详见 crate::net::ipv4_first 的长注释。 */
            .resolver(crate::net::ipv4_first)
            .timeout_connect(Duration::from_secs(8))
            .timeout(Duration::from_secs(12))
            .max_idle_connections(16)
            .max_idle_connections_per_host(8)
            .user_agent(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 \
                 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36",
            )
            .build()
    })
    .clone()
}

/// r71：把秒数格式成 mm:ss（trace.moe 的 from/to 是浮点秒）。
///
/// **截断**而不是四舍五入：它展示的是"这个场景从第几秒开始"，from=1094.511
/// 若四舍五入成 18:15，用户跳过去正好错过开头半秒；截断成 18:14 顶多少看
/// 半秒前置画面，不亏。（`as u64` 是饱和转换：NaN → 0，配合 max 挡负数。）
fn fmt_ts(sec: f64) -> String {
    let s = sec.max(0.0) as u64;
    format!("{}:{:02}", s / 60, s % 60)
}

/// r71：trace.moe 的 JSON → 一张本地结果页，返回 file:// URL。
///
/// 为什么落在本地页而不是像 Yandex 那样开个 URL：trace.moe 只回 JSON，
/// 没有「可重新打开的结果页」。但这份 JSON 里有全部想要的东西 —— 番名
/// （中文/日文/罗马字/英文）、第几集、几分几秒、相似度、预览视频 ——
/// 自己渲染一张页比"打开官网让用户再传一次"体验好得多。
///
/// ⚠ 安全：JSON 里每个字符串都来自对方服务器，一律 **html 转义**后才进
///   页面；外链只放行 https:// 开头（anilist / myanimelist / trace.moe 的
///   预览图与视频），其余一律降级成纯文本 —— 防数据里夹带 javascript: 之类。
fn tracemoe_result_page(text: &str) -> Result<String, String> {
    let json: serde_json::Value =
        serde_json::from_str(text).map_err(|_| "trace.moe：回的不是 JSON".to_string())?;
    if let Some(err) = json.get("error").and_then(|e| e.as_str()) {
        if !err.trim().is_empty() {
            return Err(format!("trace.moe：{err}"));
        }
    }
    let empty: Vec<serde_json::Value> = Vec::new();
    let results = json
        .get("result")
        .and_then(|r| r.as_array())
        .unwrap_or(&empty);
    if results.is_empty() {
        return Err("trace.moe：没有匹配的动漫场景".into());
    }

    let esc = |s: &str| {
        s.replace('&', "&amp;")
            .replace('<', "&lt;")
            .replace('>', "&gt;")
            .replace('"', "&quot;")
            .replace('\'', "&#39;")
    };
    // 只放行 https 外链；不是就当纯文本（防 javascript: 等 scheme）
    let safe_url = |u: &str| -> Option<String> {
        let t = u.trim();
        if t.starts_with("https://") {
            Some(esc(t))
        } else {
            None
        }
    };

    let mut cards = String::new();
    for r in results.iter().take(5) {
        let anilist = r.get("anilist");
        let title = anilist.and_then(|a| a.get("title"));
        // 片名优先中文，没有就罗马字/日文/英文。
        // ⚠ 空串要跳过：trace.moe 对没有中文片名的番剧，chinese 字段给的是
        //   "" 而不是整个字段缺失 —— 不跳过的话，片名整行就空了（测试踩过）。
        let field = |key: &str| {
            title
                .and_then(|t| t.get(key))
                .and_then(|v| v.as_str())
                .filter(|s| !s.trim().is_empty())
        };
        let name = field("chinese")
            .or_else(|| field("romaji"))
            .or_else(|| field("native"))
            .or_else(|| field("english"))
            .unwrap_or("（未知片名）");
        let romaji = field("romaji").unwrap_or("");
        let is_adult = anilist
            .and_then(|a| a.get("isAdult"))
            .and_then(|v| v.as_bool())
            .unwrap_or(false);
        let episode = r.get("episode").and_then(|v| v.as_i64());
        let from = r.get("from").and_then(|v| v.as_f64()).unwrap_or(0.0);
        let to = r.get("to").and_then(|v| v.as_f64()).unwrap_or(0.0);
        let sim = r.get("similarity").and_then(|v| v.as_f64()).unwrap_or(0.0);
        let anilist_url = anilist
            .and_then(|a| a.get("siteUrl"))
            .and_then(|v| v.as_str())
            .and_then(safe_url);
        let mal_id = anilist.and_then(|a| a.get("idMal")).and_then(|v| v.as_i64());
        let mal_url = mal_id
            .map(|id| format!("https://myanimelist.net/anime/{id}"))
            .and_then(|u| safe_url(&u));
        let preview = r.get("image").and_then(|v| v.as_str()).and_then(safe_url);
        let video = r.get("video").and_then(|v| v.as_str()).and_then(safe_url);

        let mut head = format!("<strong>{}</strong>", esc(name));
        if is_adult {
            head.push_str(" <span class=\"r18\">R18</span>");
        }
        let mut meta = Vec::new();
        if let Some(ep) = episode {
            meta.push(format!("第 {ep} 集"));
        }
        meta.push(format!("{} – {}", fmt_ts(from), fmt_ts(to)));
        meta.push(format!("相似度 {:.1}%", sim * 100.0));
        let meta_line = meta.join(" · ");

        let mut sub = String::new();
        if !romaji.is_empty() && romaji != name {
            sub = format!("<div class=\"romaji\">{}</div>", esc(romaji));
        }
        let mut links = String::new();
        if let Some(u) = &anilist_url {
            links.push_str(&format!("<a href=\"{u}\">AniList</a>"));
        }
        if let Some(u) = &mal_url {
            if !links.is_empty() {
                links.push_str(" · ");
            }
            links.push_str(&format!("<a href=\"{u}\">MyAnimeList</a>"));
        }
        let media = match (preview, video) {
            (Some(p), Some(v)) => format!(
                "<video src=\"{v}\" poster=\"{p}\" controls preload=\"none\"></video>"
            ),
            (Some(p), None) => format!("<img src=\"{p}\" alt=\"\">"),
            _ => String::new(),
        };
        cards.push_str(&format!(
            "<section class=\"card\">{media}<div class=\"txt\">{head}{sub}<div class=\"meta\">{meta_line}</div><div class=\"links\">{links}</div></div></section>"
        ));
    }

    let page = format!(
        "<!DOCTYPE html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\">\
<title>识图结果 · trace.moe</title><style>\
body{{font-family:'Microsoft YaHei',system-ui,sans-serif;background:#1b1e24;color:#e8eaf0;margin:0;padding:20px}}\
h1{{font-size:18px;margin:0 0 4px}} .sub{{color:#9aa3b2;font-size:12px;margin-bottom:16px}}\
.card{{display:flex;gap:14px;background:#23272f;border:1px solid #323845;border-radius:10px;padding:12px;margin-bottom:12px;align-items:flex-start}}\
.card img,.card video{{width:200px;border-radius:6px;background:#000;flex:none}}\
.txt{{min-width:0}} .romaji{{color:#9aa3b2;font-size:12px;margin-top:2px}}\
.meta{{color:#c8cfdb;font-size:13px;margin-top:6px}} .links{{font-size:13px;margin-top:6px}}\
.links a{{color:#6cb6ff}} .r18{{background:#c0392b;color:#fff;font-size:11px;border-radius:3px;padding:1px 5px;vertical-align:middle}}\
</style></head><body><h1>识图结果 · trace.moe</h1>\
<div class=\"sub\">动漫场景反查（本页由 InputPlus 用 trace.moe 接口结果生成，关闭即失效）</div>\
{cards}</body></html>"
    );
    let f = result_page_path("tracemoe-result")?;
    if let Err(err) = std::fs::write(&f, page.as_bytes()) {
        return Err(format!("存结果页失败：{err}"));
    }
    Ok(file_url(&f))
}

/// 识图的工作目录：`<data_dir>/img`。
///
/// ⚠ 与 QA 的差异：QA 用 `%TEMP%\QuickAchieve\img`。这里挂到宿主的数据目录下，
///   因为"截图/结果页"属于这个功能的私有产物，宿主卸载时能跟着一起清掉；
///   放 %TEMP% 的话用户永远不知道那些文件是谁的。
pub fn img_dir() -> PathBuf {
    crate::config::data_dir().join("img")
}

/// 给"只吃原生文件框"的那几家留一张**临时**截图，返回它的路径。
///
/// 为什么需要：浏览器**不允许**往 `<input type=file>` 里粘贴，所以 AI 六家
/// 这类站点光有剪贴板没用 —— 用户点开「选择文件」会发现手里没有文件可选。
/// 留一张，用户在文件对话框里选它就行。
///
/// 位置：`<data_dir>/img/shot.<ext>` —— **固定一个名字**。固定名字 = 磁盘上
/// 最多只有一张、每轮自动覆盖，不会攒出 `shot-1.jpg`…`shot-99.jpg` 那种垃圾堆。
pub fn keep_temp_shot(bytes: &[u8]) -> Option<PathBuf> {
    let dir = img_dir();
    if std::fs::create_dir_all(&dir).is_err() {
        crate::win::log("img: 建临时目录失败，这轮不留临时图");
        return None;
    }
    // 先清掉旧的那张（扩展名可能和这次不同，不清就会留下两张）。
    for stale in ["shot.jpg", "shot.png", "shot.webp", "shot.bmp", "shot.gif"] {
        let p = dir.join(stale);
        if p.exists() {
            let _ = std::fs::remove_file(&p);
        }
    }
    let mime = crate::ocr_engines::mime_of_bytes(bytes);
    let ext = if mime == "image/jpeg" {
        "jpg"
    } else if mime == "image/png" {
        "png"
    } else if mime == "image/webp" {
        "webp"
    } else if mime == "image/gif" {
        "gif"
    } else {
        "bmp"
    };
    let p = dir.join(format!("shot.{ext}"));
    if let Err(e) = std::fs::write(&p, bytes) {
        crate::win::log(&format!("img: 写临时图失败（{e}），这轮不留临时图"));
        return None;
    }
    Some(p)
}

/// 结果页落点：`<data_dir>/img/<tag>-<pid>-<n>.html`。
///
/// 每次独有文件名（同一个进程连续搜两次也不会互相覆盖 —— 浏览器可能还开着
/// 上一份），顺手把**一小时前的**旧结果页清掉：那一定是早就关掉的窗口，
/// 留着只会让目录无限长大。
fn result_page_path(tag: &str) -> Result<PathBuf, String> {
    use std::sync::atomic::{AtomicU64, Ordering};
    static SEQ: AtomicU64 = AtomicU64::new(0);
    let n = SEQ.fetch_add(1, Ordering::Relaxed);
    let dir = img_dir();
    if let Err(err) = std::fs::create_dir_all(&dir) {
        return Err(format!("建临时目录失败：{err}"));
    }
    prune_old_result_pages(&dir);
    Ok(dir.join(format!("{tag}-{}-{n}.html", std::process::id())))
}

/// 清掉一小时前的旧结果页（见 `result_page_path`）。
fn prune_old_result_pages(dir: &std::path::Path) {
    const MAX_AGE: Duration = Duration::from_secs(3600);
    let Ok(rd) = std::fs::read_dir(dir) else { return };
    for entry in rd.flatten() {
        let p = entry.path();
        let Some(name) = p.file_name().and_then(|s| s.to_str()) else {
            continue;
        };
        if !name.ends_with(".html") || !name.contains("-result-") {
            continue;
        }
        let old = entry
            .metadata()
            .and_then(|m| m.modified())
            .ok()
            .and_then(|t| t.elapsed().ok())
            .map(|e| e > MAX_AGE)
            .unwrap_or(false);
        if old {
            let _ = std::fs::remove_file(&p);
        }
    }
}

/// 本地文件 → `file:///` URL。浏览器只认正斜杠和三个斜杠的写法。
fn file_url(p: &std::path::Path) -> String {
    let s = p.to_string_lossy().replace('\\', "/");
    if s.starts_with('/') {
        format!("file://{s}")
    } else {
        format!("file:///{s}")
    }
}

/// 百分号编码（空格用 %20，避免污染 path / fragment）。
///
/// 逐字复制自 Quick Achieve `src/engines.rs` 的 `encode_query`（约 336 行）——
/// 那里是给"整段 URL 参数"用的通用工具，本模块只有 Yandex 那两处要用。
fn encode_query(s: &str) -> String {
    let mut out = String::with_capacity(s.len() * 3);
    for b in s.as_bytes() {
        match *b {
            b'A'..=b'Z' | b'a'..=b'z' | b'0'..=b'9' | b'-' | b'_' | b'.' | b'~' => {
                out.push(*b as char)
            }
            _ => out.push_str(&format!("%{:02X}", b)),
        }
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn encode_query_matches_rfc3986_unreserved() {
        assert_eq!(encode_query("aZ0-_.~"), "aZ0-_.~");
        assert_eq!(encode_query("a b"), "a%20b");
        assert_eq!(encode_query("{}"), "%7B%7D");
        // 中文按 UTF-8 字节编码（"中" = E4 B8 AD）
        assert_eq!(encode_query("中"), "%E4%B8%AD");
    }

    #[test]
    fn ts_truncates_not_rounds() {
        assert_eq!(fmt_ts(0.0), "0:00");
        assert_eq!(fmt_ts(9.9), "0:09");
        assert_eq!(fmt_ts(1094.511), "18:14");
        // 负数 / NaN 不能 panic
        assert_eq!(fmt_ts(-5.0), "0:00");
        assert_eq!(fmt_ts(f64::NAN), "0:00");
    }

    #[test]
    fn file_url_uses_three_slashes() {
        let u = file_url(std::path::Path::new(r"C:\Users\a b\x.html"));
        assert_eq!(u, "file:///C:/Users/a b/x.html");
    }

    #[test]
    fn page_mode_returns_registry_page() {
        let e = imgsearch::find("doubao").expect("豆包必须在注册表里");
        let u = search(e, b"not-a-real-png", None).expect("Page 类不需要图");
        assert_eq!(u, e.page);
    }

    #[test]
    fn url_mode_needs_public_url() {
        let e = imgsearch::find("yandex-url").expect("按地址搜的那家必须在注册表里");
        let err = search(e, b"x", None).expect_err("没给公网地址必须报错");
        assert!(err.contains("公网图片地址"), "错误信息要说人话：{err}");
        let u = search(e, b"x", Some("https://example.com/a.png"))
            .expect("给了地址就该拼出来");
        assert!(u.starts_with("https://yandex.ru/images/search?rpt=imageview&url="));
        /* `imgsearch::percent_encode` 只编码真正会坏事的那几个字符（见那里的注释：
         * 图床地址里带 `?` `&` `=` 的签名参数不编码就会被解析成新的查询参数）。
         * 冒号 / 斜杠**故意留着**，日志和界面上还认得出来。 */
        let u = search(e, b"x", Some("https://example.com/a.png?sig=1&x=2"))
            .expect("带查询串的地址也要能拼");
        assert!(
            u.ends_with("a.png%3Fsig%3D1%26x%3D2"),
            "查询串必须整体编码，否则会被当成外层 URL 的参数：{u}"
        );
        // 不是 http(s) 开头的地址要当场拒，别发一个注定被对方拒掉的请求。
        let err = search(e, b"x", Some("ftp://example.com/a.png")).expect_err("非法协议要报错");
        assert!(err.contains("http"), "{err}");
    }

    #[test]
    fn tracemoe_page_escapes_and_rejects() {
        let err = tracemoe_result_page("{\"error\":\"quota\"}").expect_err("错误要透出来");
        assert!(err.contains("quota"));
        let err = tracemoe_result_page("{\"result\":[]}").expect_err("空结果要报没匹配");
        assert!(err.contains("没有匹配"));
        let err = tracemoe_result_page("not json").expect_err("非 JSON 要报错");
        assert!(err.contains("不是 JSON"));
    }
}
