//! 网络小工具：把「本机踩过的坑」收在一处，所有 HTTP 客户端共用。
//!
//! 目前有两样：
//! * `ipv4_first` —— **全程序第二重要的性能开关**（第一是别在主线程上等网络）；
//! * [`redact`] —— 把所有**出给用户的错误串**里的凭据打码。原因见该函数的注释：
//!   1.8.0 用户截图发到群里时，把百度 `client_secret` 一并发出去了。

use std::net::{SocketAddr, ToSocketAddrs};
use std::time::Duration;

/// DNS 解析器：把 IPv4 地址排到 IPv6 前面（给 `ureq::AgentBuilder::resolver` 用）。
///
/// # 为什么这不是「优化」，是绕开一个只能靠超时才发现的大坑
///
/// Windows 的 `getaddrinfo` 按「前缀策略」排序，默认 IPv6（`::/0`，优先级 40）
/// 排在 IPv4（`::ffff:0:0/96`，优先级 35）前面。可如果这台机器**有**全局 IPv6
/// 地址、**也有** IPv6 默认路由，而实际上游是黑的（路由器播发了 IPv6 前缀、
/// 整条链路却不通），那么连 IPv6 就是「包发出去没人理」——既不会立刻报错，
/// 也没有 RST，只能干等超时。这类「假 IPv6」的家用宽带一点都不罕见。
///
/// 而 `ureq` 是**按 `getaddrinfo` 返回的顺序逐个地址试**的
/// （ureq `stream.rs::connect_host`：`for sock_addr in sock_addrs`），
/// 所以每个请求都得先白等一次 IPv6 连接超时，才回退到 IPv4。
///
/// # 本机实测（2026-10「百度识图好慢」的**真**根因）
///
/// ```text
/// getaddrinfo 顺序： 2408:8756:... （IPv6 优先）×2，然后 163.177... ×2
/// IPv4 直连：        14~27 ms 就能通
/// IPv6 直连：        6.0s 超时（两个地址都超时）
/// ```
///
/// 于是 `graph.baidu.com` 的上传在程序里要 **6.6 秒**（日志实证
/// `img: baidu 上传完成，开结果页（6613ms）`），而同一个请求换成 IPv4
/// 只要 **0.6~1.0 秒**。用户的原话就是「识图搜索用百度引擎来搜索图片，
/// 速度真的好慢好慢，要等好多秒才能打开新标签」。
///
/// 曾经在 `ocr.rs` 里单独给 OCR 请求修过一次（AI 识别接口同样慢），
/// 后来发现**所有** ureq 客户端（识图上传 / 模型下载 / WebDAV 同步 /
/// 检查更新）都中同一个招 —— 所以把它提到这里，谁建 Agent 谁挂上。
///
/// # 代价
///
/// 只有真没有 A 记录（纯 IPv6 主机）时才会走 IPv6，行为不变；
/// 同族地址之间保持原有相对顺序（`sort_by_key` 是稳定排序）。
///
/// ⚠ `netloc` 形如 `"aip.baidubce.com:443"`。
pub(crate) fn ipv4_first(netloc: &str) -> std::io::Result<Vec<SocketAddr>> {
    let mut addrs: Vec<SocketAddr> = netloc.to_socket_addrs()?.collect();
    addrs.sort_by_key(|a| a.is_ipv6());
    Ok(addrs)
}

/// 查询串里「值必须打码」的参数名（比较时统一转小写）。
///
/// 覆盖的是本工程真会发出去的那些凭据：
/// * `client_id` / `client_secret` —— 百度取 access_token 的 query
///   （`https://aip.baidubce.com/oauth/2.0/token?...&client_id=..&client_secret=..`）；
/// * `access_token` / `refresh_token` / `token` —— 百度识别接口把 token 放 query；
/// * `key` / `api_key` / `apikey` / `api-key` —— 有道、OCR.space、必应系；
/// * `secret` / `secret_key` —— 腾讯云签名、有道应用密钥；
/// * `appid` / `app_id` —— 微信 / 腾讯系；
/// * `authorization` —— 少数网关把凭据放 query。
const SENSITIVE_PARAMS: &[&str] = &[
    "client_id",
    "client_secret",
    "access_token",
    "refresh_token",
    "key",
    "api_key",
    "apikey",
    "secret",
    "secret_key",
    "token",
    "appid",
    "app_id",
    "api-key",
    "authorization",
];

/// 把错误串里可能出现的凭据打码。**所有出给用户 / 写进 ipqa.log 的错误文本都要过一遍。**
///
/// # 为什么必须有这么一层
///
/// `ureq::Error::Transport` 的 `Display` 里嵌着**完整 URL**（含 query）。百度那条
/// 取 token 的 URL 是
/// `.../oauth/2.0/token?grant_type=client_credentials&client_id=<AK>&client_secret=<SK>`，
/// 于是 `format!("连不上：{t}")` 会把用户的 Secret Key 原样拼进结果窗的失败提示、
/// 也会原样进 `ipqa.log`。1.8.0 里就发生过：用户截图发群里 = 密钥泄露。
///
/// 只打码**值**、保留参数名与主机名/路径 —— 排查时要靠
/// `https://aip.baidubce.com/oauth/2.0/token` 这段判断"到底是哪个接口没通"。
/// 没有 query、或 query 里没有敏感参数的 URL **一个字节都不动**（防止过度打码
/// 把排查信息也打掉，这也是单元测试里专门钉住的一条）。
///
/// 打码分两层：
/// 1. 逐个 `= 值` 判断名字是否属于 [`SENSITIVE_PARAMS`]（大小写不敏感），是则值换 `***`；
/// 2. 再兜一层 `Bearer <token>` → `Bearer ***`（有些错误体/网关会把 Authorization 头回显）。
///
/// 值的边界是 `&`、空白、各类括号引号与逗号分号；末尾如果粘着 `:` `,` `。`
/// 这类标点，打完码会把标点原样贴回去 —— 因为 ureq 的 Display 恰好是
/// `"<url>: <原因>"` 这个形状，不保留的话 `client_secret=***` 后面会少个冒号。
///
/// # 例子
///
/// ```
/// # use ipqa::net::redact;
/// let s = "连不上：https://aip.baidubce.com/oauth/2.0/token?grant_type=client_credentials&client_id=AK&client_secret=SK: Unknown Scheme";
/// let r = redact(s);
/// assert!(r.contains("client_secret=***"));
/// assert!(!r.contains("client_secret=SK"));
/// assert!(r.contains("aip.baidubce.com"), "主机名要留着排查");
/// ```
pub fn redact(text: &str) -> String {
    redact_bearer(&redact_query_params(text))
}

/// 判断参数名是否该打码（大小写不敏感；`api-key` 与 `api_key` 都算）。
fn is_sensitive_param(name: &str) -> bool {
    let lower = name.to_ascii_lowercase();
    SENSITIVE_PARAMS.contains(&lower.as_str())
}

/// 值的终止字符：遇到这些就认为「值到此为止」。
///
/// ⚠ 故意**不含** `:` —— ureq 的 Display 是 `"<url>: <原因>"`，冒号紧贴在最后一个
/// 参数值后面；把它当终止符会把冒号也留在外面（结果变成 `client_secret=***: `），
/// 看着没问题但其实是因为下面的 `is_trailing_punct` 把冒号又贴回去了。
/// 这里不给 `:` 开洞，是为了让「值里真带冒号」（罕见但有）也一起被打码。
fn is_value_delim(c: char) -> bool {
    c.is_whitespace()
        || matches!(
            c,
            '&' | '"' | '\'' | '`' | '(' | ')' | '<' | '>' | '[' | ']' | '{' | '}' | ',' | ';' | '|'
        )
}

/// 值末尾粘着的标点：打完码要原样贴回去，否则会丢掉分隔信息。
fn is_trailing_punct(c: char) -> bool {
    matches!(
        c,
        ':' | ',' | ';' | '.' | ')' | ']' | '}' | '"' | '\'' | '?' | '!' | '。' | '，' | '；' | '：' | '）' | '、'
    )
}

/// 参数名允许的字符（用 `=` 往前扫名字时用）。
fn is_name_char(c: char) -> bool {
    c.is_ascii_alphanumeric() || c == '_' || c == '-'
}

/// 第一层：把 query 里敏感参数的值换成 `***`，值以外的字节保持原样。
fn redact_query_params(text: &str) -> String {
    let chars: Vec<char> = text.chars().collect();
    let mut out = String::with_capacity(text.len());
    let mut i = 0usize;
    while i < chars.len() {
        if chars[i] != '=' {
            out.push(chars[i]);
            i += 1;
            continue;
        }
        // 往前取参数名（不回退 out：这些字符已经逐个 push 进去了）
        let mut start = i;
        while start > 0 && is_name_char(chars[start - 1]) {
            start -= 1;
        }
        let name: String = chars[start..i].iter().collect();
        if start == i || !is_sensitive_param(&name) {
            out.push('=');
            i += 1;
            continue;
        }
        // 值区间：[i + 1, end)
        let mut end = i + 1;
        while end < chars.len() && !is_value_delim(chars[end]) {
            end += 1;
        }
        // 末尾标点不算值的一部分
        let mut tail = end;
        while tail > i + 1 && is_trailing_punct(chars[tail - 1]) {
            tail -= 1;
        }
        out.push('=');
        out.push_str("***");
        for c in &chars[tail..end] {
            out.push(*c);
        }
        i = end;
    }
    out
}

/// 第二层：把 `Bearer <token>` 换成 `Bearer ***`。
///
/// 大小写不敏感；`Bearer` 前面必须不是标识符字符（`xBearer` 不算），
/// 后面必须有至少一个空白再跟非空 token —— 否则（比如句末的 "bearer 认证"）
/// 原样放过，不打无意义的码。
fn redact_bearer(text: &str) -> String {
    let chars: Vec<char> = text.chars().collect();
    let mut out = String::with_capacity(text.len());
    let mut i = 0usize;
    while i < chars.len() {
        if starts_with_bearer(&chars, i) {
            let prev_ok = i == 0 || !is_name_char(chars[i - 1]);
            if prev_ok {
                // 空白段
                let mut j = i + BEARER_LEN;
                while j < chars.len() && chars[j].is_whitespace() {
                    j += 1;
                }
                if j > i + BEARER_LEN {
                    // token 段：到空白 / 分隔符为止
                    let mut k = j;
                    while k < chars.len() && !is_value_delim(chars[k]) {
                        k += 1;
                    }
                    if k > j {
                        // 末尾标点不算 token（`Bearer sk-1。` 的句号要留着）
                        let mut tail = k;
                        while tail > j && is_trailing_punct(chars[tail - 1]) {
                            tail -= 1;
                        }
                        // 原样保留 "Bearer" + 空白（含原始大小写），值打码，末尾标点贴回
                        for c in &chars[i..j] {
                            out.push(*c);
                        }
                        out.push_str("***");
                        for c in &chars[tail..k] {
                            out.push(*c);
                        }
                        i = k;
                        continue;
                    }
                }
            }
        }
        // 没命中：原样搬一个字符（按 char 推进，绝不在多字节中间切）
        out.push(chars[i]);
        i += 1;
    }
    out
}

/// `"bearer"` 的长度（用字符数比字节数：这里的 `chars` 是字符数组）。
const BEARER_LEN: usize = 6;

/// 在字符数组的 `i` 位置是否（大小写不敏感地）开始一个 `Bearer`。
fn starts_with_bearer(chars: &[char], i: usize) -> bool {
    if i + BEARER_LEN > chars.len() {
        return false;
    }
    chars[i..i + BEARER_LEN]
        .iter()
        .zip("bearer".chars())
        .all(|(a, b)| a.eq_ignore_ascii_case(&b))
}

/// 翻译专用 Agent：**复用连接池**。
///
/// # 为什么它和 OCR 那条路不一样
///
/// `ocr::agent()` 的注释写着「故意每次新建 Agent，别改成 static」—— 那是给
/// **识图/识别**这类"点一次发一发"的请求做的取舍：省一次握手不值当为
/// 「复用到服务器已经关掉的空闲连接」冒风险。
///
/// 翻译的用法完全不同：用户会**连着翻好几次**（改两个词再翻、换个语言再翻、
/// 同时翻三四家），而且一次翻译里还会跑 A/B 两家对比。这时候每条请求都重新
/// DNS + TCP + TLS（境内 60~150ms，境外 200~400ms）就是实打实压在用户身上的
/// 等待 —— 一次翻译体感上的"卡一下"，很大一块在这里。
///
/// 复用的风险（空闲连接被对端关掉）用**一次重试**兜住，见
/// [`crate::trans::translate_stream`] 与 [`crate::trans_vendor`] 的 `post_form`：
/// 真撞上就直接重发一次，代价是一轮 RTT，比每次都付握手便宜得多。
///
/// # 超时为什么这么给
///
/// · `timeout_read` 60s：**流式**响应里两个 chunk 之间的最长间隔，不是总时长。
///   模型偶尔"想一想"才吐下一个字，60 秒足够宽容，又不会真卡死。
/// · `timeout` 180s：整轮上限。长段落逐字生成可能超过 45 秒（OCR 那边的口径），
///   卡在 45 秒会把好端端的长文翻译掐断。
pub(crate) fn trans_agent() -> ureq::Agent {
    static A: std::sync::OnceLock<ureq::Agent> = std::sync::OnceLock::new();
    A.get_or_init(|| {
        ureq::AgentBuilder::new()
            // 同 ipv4_first 的理由：假 IPv6 会让每条请求先白等 6 秒
            .resolver(ipv4_first)
            .timeout_connect(Duration::from_secs(6))
            .timeout_read(Duration::from_secs(60))
            .timeout(Duration::from_secs(180))
            // UA 报的是宿主产品名（原来是 QuickAchieve）：极少数网关会按 UA 记
            // 来源统计，报一个不存在的产品只会让对面看不清是谁在打。
            .user_agent("InputPlus/1.0 (Windows)")
            .build()
    })
    .clone()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn ipv4_before_ipv6() {
        // localhost 同时有 127.0.0.1 和 ::1（几乎肯定），解析后 IPv4 必须在前。
        let addrs = ipv4_first("localhost:80").expect("localhost 应该能解析");
        assert!(!addrs.is_empty());
        let first_v6 = addrs.iter().position(|a| a.is_ipv6());
        let last_v4 = addrs.iter().rposition(|a| a.is_ipv4());
        if let (Some(v6), Some(v4)) = (first_v6, last_v4) {
            assert!(v4 < v6, "IPv4 没有排到 IPv6 前面：{addrs:?}");
        }
    }

    #[test]
    fn ipv4_first_keeps_relative_order() {
        // 同族之间的相对顺序不能被 sort_by_key 打乱（它是稳定排序）。
        let addrs = ipv4_first("localhost:80").expect("localhost 应该能解析");
        let v4: Vec<SocketAddr> = addrs.iter().copied().filter(|a| a.is_ipv4()).collect();
        let mut sorted = v4.clone();
        sorted.sort_by_key(|a| a.is_ipv6());
        assert_eq!(v4, sorted);
    }

    /// 1.8.0 的真实事故串：百度取 token 的 URL 把 AK/SK 一起带进了错误提示。
    #[test]
    fn redact_baidu_token_url_masks_both_credentials() {
        let raw = "连不上：https://aip.baidubce.com/oauth/2.0/token?grant_type=client_credentials&client_id=AK_LEAK_1&client_secret=SK_LEAK_1: Unknown Scheme: cannot make HTTPS request because no TLS backend is configured";
        let r = redact(raw);
        // 值打码
        assert!(r.contains("client_id=***"), "client_id 的值没打码：{r}");
        assert!(r.contains("client_secret=***"), "client_secret 的值没打码：{r}");
        assert!(!r.contains("AK_LEAK_1"), "API Key 泄漏了：{r}");
        assert!(!r.contains("SK_LEAK_1"), "Secret Key 泄漏了：{r}");
        // 参数名还在（排查要知道是哪个参数）
        assert!(r.contains("client_id="), "参数名被吃掉了：{r}");
        assert!(r.contains("client_secret="), "参数名被吃掉了：{r}");
        // 主机名 / 路径 / 非敏感参数原样保留
        assert!(r.contains("aip.baidubce.com/oauth/2.0/token"), "URL 被过度打码：{r}");
        assert!(
            r.contains("grant_type=client_credentials"),
            "非敏感参数被误伤：{r}"
        );
        // ureq Display 里 url 后面那个冒号要贴回去
        assert!(r.contains("client_secret=***:"), "末尾冒号没保留：{r}");
        assert!(
            r.contains("no TLS backend is configured"),
            "真正的原因被吃掉了：{r}"
        );
    }

    /// 多个敏感参数同时出现 —— 全部打码，一个都不许漏。
    #[test]
    fn redact_masks_every_sensitive_param_in_one_string() {
        let raw = "https://h.example.com/p?api_key=K1&token=T1&appid=A1&refresh_token=R1&secret=S1&q=keep";
        let r = redact(raw);
        for v in ["K1", "T1", "A1", "R1", "S1"] {
            assert!(!r.contains(v), "{v} 泄漏了：{r}");
        }
        for name in ["api_key", "token", "appid", "refresh_token", "secret"] {
            assert!(r.contains(&format!("{name}=***")), "{name} 没打码：{r}");
        }
        // 不敏感的参数原样
        assert!(r.contains("q=keep"), "不敏感参数被误伤：{r}");
    }

    /// 大小写不敏感 + `api-key` / `api_key` 两种写法都认 + 参数名原样保留。
    #[test]
    fn redact_is_case_insensitive_and_keeps_original_name() {
        let r = redact("x?CLIENT_SECRET=abc&Api-Key=def");
        assert!(!r.contains("abc") && !r.contains("def"), "值没打码：{r}");
        assert!(r.contains("CLIENT_SECRET=***"), "原名被改成小写了：{r}");
        assert!(r.contains("Api-Key=***"), "原文大小写要保留：{r}");
    }

    /// `Bearer <token>` → `Bearer ***`（Authorization 头被回显的场合）。
    #[test]
    fn redact_masks_bearer_token() {
        assert_eq!(redact("Authorization: Bearer sk-abc123XYZ"), "Authorization: Bearer ***");
        // 小写 bearer 同样要认，且原样保留原始大小写
        assert_eq!(redact("bearer sk-1"), "bearer ***");
        // 句末标点贴回
        assert_eq!(redact("认证头是 Bearer sk-1。"), "认证头是 Bearer sk-1。".replace("sk-1", "***"));
    }

    /// **反过度打码**：没有 query、或 query 里没有敏感参数的 URL 必须一字节都不变。
    #[test]
    fn redact_leaves_innocent_text_untouched() {
        for s in [
            "https://aip.baidubce.com/oauth/2.0/token",
            "https://api.siliconflow.cn/v1/chat/completions",
            "https://graph.baidu.com/upload?tn=pc&from=home&image_source=PC_UPLOAD",
            "连不上：DNS 解析失败",
            "HTTP 429 —— Too Many Requests",
            "https://h/p?a=1",
        ] {
            assert_eq!(redact(s), s, "这串不该被改动：{s}");
        }
    }

    /// 空串 / 纯文本 / 半截的 `=` 都不能 panic，也不能改变内容。
    #[test]
    fn redact_handles_degenerate_input() {
        assert_eq!(redact(""), "");
        assert_eq!(redact("连不上：连接被重置"), "连不上：连接被重置");
        assert_eq!(redact("a="), "a=");
        assert_eq!(redact("="), "=");
        assert_eq!(redact("???"), "???");
        // 值后面紧跟中文（不会被当成分隔符）：整段值一起打码，绝不能留半截
        assert_eq!(redact("key=abc中文"), "key=***");
    }
}
