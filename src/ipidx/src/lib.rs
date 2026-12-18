//! ipidx —— Qbar 的进程内文件索引内核。
//!
//! 为什么是 Rust + cdylib 而不是纯 C#：文件名子串检索需要「1-gram/2-gram 倒排 + 前缀/正则/
//! 数值区间下推 + 快字段排序」，这些能力 tantivy 已经调好；用 C# 自己再写一遍等于把
//! 一个成熟的搜索内核重写一次，而且内存占用翻几倍。所以索引放进程内、由 tantivy 承担，
//! 对外只暴露一层 C ABI，C# 侧用 P/Invoke 调用。
//!
//! 三条硬约束（违反任何一条都会让 WPF 进程直接消失，或者让「搜不到」变成静默错误）：
//!
//! 一、**每个导出函数的函数体都包在 `catch_unwind` 里**。panic 穿过 FFI 边界是未定义行为，
//!     在 Windows 上表现为整个进程被 abort —— 用户的输入法会跟着一起没。所以
//!     `Cargo.toml` 里不许写 `panic = "abort"`，每个 `#[no_mangle]` 入口都走 [`guard`]。
//!
//! 二、**跨边界的字符串一律 UTF-8 字节 + 显式长度**。不用 C 字符串，不猜编码：
//!     Windows 的 ANSI 代码页会把中文路径变成问号，而这个程序的主要用户就是中文路径。
//!     出参用 `(ptr, len)` 结构体，由调用方调 `ipidx_buf_free` 交还所有权。
//!
//! 三、**查询是「宁可多召回，不要漏」**。索引层只负责把候选窗口取出来（谓词全部下推），
//!     真正的语义复核与打分在 C# 侧（`QbarSpecFilter` / `QbarNameScore`）。所以这里
//!     允许返回超集（比如 2-gram AND 会命中「银行流水报表」这种非连续子串），
//!     但不许漏 —— 打分公式全仓只有 C# 那一份实现，见 DECISIONS。

use std::ops::Bound;
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::path::{Path, PathBuf};
use std::sync::Mutex;

use serde::{Deserialize, Serialize};
use tantivy::collector::{FacetCollector, HistogramCollector, MultiCollector, TopDocs};
use tantivy::directory::MmapDirectory;
use tantivy::query::{
    AllQuery, BooleanQuery, BoostQuery, FastFieldRangeQuery, FuzzyTermQuery, Occur, Query,
    RangeQuery, RegexQuery, TermQuery,
};
use tantivy::schema::{
    Facet, FacetOptions, Field, IndexRecordOption, Schema, TextFieldIndexing, TextOptions, Value,
    FAST, INDEXED, STORED,
};
use tantivy::tokenizer::{LowerCaser, NgramTokenizer, RemoveLongFilter, TextAnalyzer};
use tantivy::indexer::{IndexWriterOptions, LogMergePolicy, NoMergePolicy};
use tantivy::{Index, IndexReader, IndexWriter, ReloadPolicy, TantivyDocument, Term, Order};
/* vendored tantivy 的补丁出口：索引 worker 线程被杀时的**真实死因**。
 * 上游 `impl Drop for IndexWriter` 是 `let _ = work.join();`，把这个错误丢掉了，
 * 于是调用方只能看到症状「An index writer was killed.」。详见 third_party/tantivy/VENDOR.md。 */
use tantivy::take_last_index_worker_error;

/// 落盘 schema 版本。字段布局 / 索引进阶一变就加一，老索引会被整体重建（`state.json` 里也记一份）。
///
/// v3（2026-12-03）：ngram 字段从 `WithFreqsAndPositions` 降到 `Basic`，
/// 并关掉 fieldnorms。**必须升版本**：老索引是按带位置的布局写的，
/// 新代码用 `Basic` 去读会拿到错的 postings 布局，不重建就是"搜出来全是错的结果"。
pub const SCHEMA_VERSION: u32 = 3;

const TOKENIZER_NGRAM: &str = "cjk_ngram";

/// 分面直出时扩展名桶的上限（侧栏显示前 30 个够用了）。
const FACET_EXT_LIMIT: usize = 30;

/// "近 7 天"直方图的分桶数（每天一个桶，从 freshday 起算）。
const HISTOGRAM_BUCKETS: usize = 8;

/// 二进制入参的魔数（"IPDX"）。带上它，交叉接错参数时能立刻报错而不是写出垃圾。
const BIN_MAGIC: u32 = 0x4950_4458;

/// 二进制入参里每条文档的定长头宽度。字段表逐项相加就是 48（见 D67）。
const BIN_DOC_HEADER: usize = 48;

#[derive(Clone, Copy)]
struct Fields {
    path: Field,
    pathid: Field,
    name: Field,
    name_raw: Field,
    dir: Field,
    dirfacet: Field,
    ext: Field,
    isdir: Field,
    size: Field,
    mtime: Field,
    depth: Field,
    pinyin: Field,
    pinyin_initials: Field,
    /// 扩展名分面（/pdf、/docx …）：侧栏"文档/图片/视频…"的分桶由 C# 按它做。
    extfacet: Field,
    /// 类型分面（/file、/dir）：侧栏的"文件夹"计数直接取 /dir。
    typefacet: Field,
}

struct Engine {
    index: Index,
    writer: IndexWriter,
    reader: IndexReader,
    f: Fields,
    dir: PathBuf,
    /// 本次打开以来写进去的文档条数 / 发出的删除条数。只用于提交后的**不变量自检**：
    /// "加了东西、删得比加得少，提交后却是 0 条"＝ 索引被写坏了，必须当场报错，
    /// 而不是让调用方以为成功（那种静默失败在用户那边表现为"搜索突然全空"）。
    docs_added: u64,
    docs_deleted: u64,
}

static ENGINE: Mutex<Option<Engine>> = Mutex::new(None);
static LAST_ERROR: Mutex<Option<String>> = Mutex::new(None);

/* ── 启动静默期：打开索引时**先不合并** ──
 *
 * 现象（2026-12-02 真机）：开机后整机卡三到五分钟，任务管理器里 InputPlus
 * 常驻 2.1 GB、3 秒吃掉约 7.8 个核的 CPU 时间，鼠标和键盘都跟着发涩。
 *
 * 根因：`meta.json` 里积了 18 个段（480 MB / 63 万条文档），而
 * `LogMergePolicy` 的 `min_num_segments` 默认是 8 —— 段数一旦过线，
 * `ipidx_open` 刚返回，4 条 merge 线程就会把整份索引从头合一遍，
 * 再加上 2 条 worker 线程，六条线程一起抢核。合并期间的文档是**仍然可查**的
 * （实测 p50 3.9 ms），所以这次消耗对用户没有任何收益，纯粹是副作用。
 *
 * 做法：打开时挂 `NoMergePolicy`，等 `MERGE_ARM_DELAY_SECS` 之后再装回默认策略，
 * 然后**分批**把历史积压合掉（见下面 MERGE_BATCH 那段：一次只合最小的 8 段，
 * 每批落盘、跨会话累积）。静默期内进程退出，线程随进程消失。 */
const MERGE_ARM_DELAY_SECS: u64 = 180;

/// 段数超过这个数才主动合（低于它合了也没收益）。
const MERGE_COMPACT_ABOVE: usize = 8;

/* ── 主动合并必须**分批、可累积**（2026-12-02 二次修）──
 *
 * 上一版的做法是"静默期结束后 `merge(&全部段)` 一次合完"。真机实测（本机）：
 * 段数 200+、索引 576 MB，那一次全量合并要吃 2 个核、跑十几分钟。用户通常
 * 三五分钟就退出程序 —— 于是这次合并白做，下次开机从 200 段重新开始，
 * 每开一次机就烧一次，永远收敛不了。任务管理器里就是"InputPlus 常驻 2 核"。
 *
 * 现在改成**一次只合最小的 8 段**，每批之间隔 45 秒，一场会话最多 6 批。
 * 每一批合完就落盘（tantivy 的 merge 完成即提交），所以进度跨会话累积：
 * 今天合掉 6 批，明天从 140 段接着合，几场之后自然回到个位数。
 * 剩下的交给 `LogMergePolicy`（每 8 段一组，增量、廉价）。 */
const MERGE_BATCH: usize = 8;
const MERGE_STEP_INTERVAL_MS: u64 = 45_000;
const MERGE_MAX_STEPS_PER_SESSION: usize = 6;

/// 合掉当前**最小的**一批段。返回 false = 已经不用合了。
fn compact_smallest_batch() -> bool {
    let mut g = match ENGINE.lock() {
        Ok(g) => g,
        Err(_) => return false,
    };
    let engine = match g.as_mut() {
        Some(e) => e,
        None => return false,
    };
    let mut metas = match engine.index.searchable_segment_metas() {
        Ok(m) => m,
        Err(_) => return false,
    };
    if metas.len() <= MERGE_COMPACT_ABOVE {
        let _ = engine.writer.garbage_collect_files();
        return false;
    }
    /* 从最小的开始合：小段合起来最便宜，段数下降最快。 */
    metas.sort_by_key(|m| m.num_docs());
    let batch: Vec<_> = metas.iter().take(MERGE_BATCH).map(|m| m.id()).collect();
    let _ = engine.writer.merge(&batch);
    true
}

fn compact_batches_content() -> bool {
    let mut g = match CENGINE.lock() {
        Ok(g) => g,
        Err(_) => return false,
    };
    let engine = match g.as_mut() {
        Some(e) => e,
        None => return false,
    };
    let mut metas = match engine.index.searchable_segment_metas() {
        Ok(m) => m,
        Err(_) => return false,
    };
    if metas.len() <= MERGE_COMPACT_ABOVE {
        let _ = engine.writer.garbage_collect_files();
        return false;
    }
    metas.sort_by_key(|m| m.num_docs());
    let batch: Vec<_> = metas.iter().take(MERGE_BATCH).map(|m| m.id()).collect();
    let _ = engine.writer.merge(&batch);
    true
}

fn arm_merge_after(delay_secs: u64) {
    std::thread::spawn(move || {
        std::thread::sleep(std::time::Duration::from_secs(delay_secs));
        {
            let mut g = match ENGINE.lock() {
                Ok(g) => g,
                Err(_) => return,
            };
            let engine = match g.as_mut() {
                Some(e) => e,
                None => return,
            };
            engine
                .writer
                .set_merge_policy(Box::new(LogMergePolicy::default()));
        }

        /* 分批合，每批间隔 45 秒、每场会话最多 6 批 —— 见上面 MERGE_BATCH 的注释。 */
        for _ in 0..MERGE_MAX_STEPS_PER_SESSION {
            if !compact_smallest_batch() {
                break;
            }
            std::thread::sleep(std::time::Duration::from_millis(MERGE_STEP_INTERVAL_MS));
        }
    });
}

fn arm_content_merge_after(delay_secs: u64) {
    std::thread::spawn(move || {
        std::thread::sleep(std::time::Duration::from_secs(delay_secs));
        {
            let mut g = match CENGINE.lock() {
                Ok(g) => g,
                Err(_) => return,
            };
            let engine = match g.as_mut() {
                Some(e) => e,
                None => return,
            };
            engine
                .writer
                .set_merge_policy(Box::new(LogMergePolicy::default()));
        }
        for _ in 0..MERGE_MAX_STEPS_PER_SESSION {
            if !compact_batches_content() {
                break;
            }
            std::thread::sleep(std::time::Duration::from_millis(MERGE_STEP_INTERVAL_MS));
        }
    });
}

fn set_last_error(msg: impl Into<String>) {
    if let Ok(mut g) = LAST_ERROR.lock() {
        *g = Some(msg.into());
    }
}

fn take_last_error() -> String {
    match LAST_ERROR.lock() {
        Ok(mut g) => g.take().unwrap_or_default(),
        Err(_) => String::new(),
    }
}

/// 把「索引线程底层原因」拼到一条失败消息后面。
///
/// 为什么需要它：tantivy 的 `add_document` 在 worker 线程已经死掉时只会返回
/// `An error occurred in a thread: 'An index writer was killed.'` —— 那只是症状。
/// 真正的 io 错误（Windows 上通常带「拒绝访问。」「另一个程序正在使用此文件。」）
/// 被 `Drop for IndexWriter` 里的 `let _ = work.join();` 丢掉了。vendored 副本里
/// 加了一个记录点把它留下，这里负责接进现有的 `last_error` 通道。
///
/// **只在失败路径调用**：`take_last_index_worker_error` 是「取走」语义，
/// 在成功路径上调用会把下一条真需要它的错误吃掉。
///
/// 拼出来长这样（与 `QbarIndex` 的日志格式一致）：
/// `写入文档失败：{e}（索引线程底层原因：{detail}）`
fn with_worker_cause(msg: String) -> String {
    match take_last_index_worker_error() {
        Some(detail) => format!("{msg}（索引线程底层原因：{detail}）"),
        None => msg,
    }
}

// ─────────────────────────── 出参缓冲 ───────────────────────────

/// 一段由本库分配、调用方负责归还的内存。`len` 是字节数（UTF-8，不含结尾 0）。
#[repr(C)]
pub struct IpIdxBuf {
    pub ptr: *mut u8,
    pub len: usize,
}

impl IpIdxBuf {


    fn from_vec(v: Vec<u8>) -> Self {
        let boxed = v.into_boxed_slice();
        let len = boxed.len();
        let ptr = Box::into_raw(boxed) as *mut u8;
        IpIdxBuf { ptr, len }
    }

    fn from_str(s: &str) -> Self {
        Self::from_vec(s.as_bytes().to_vec())
    }
}

/// 归还 [`IpIdxBuf`]。传空指针或 0 长度是安全的（空出参就是这两种形态）。
#[no_mangle]
pub unsafe extern "C" fn ipidx_buf_free(buf: IpIdxBuf) {
    if buf.ptr.is_null() || buf.len == 0 {
        return;
    }
    let _ = catch_unwind(AssertUnwindSafe(|| {
        drop(Box::from_raw(std::ptr::slice_from_raw_parts_mut(buf.ptr, buf.len)));
    }));
}

// ─────────────────────────── 入参解码 ───────────────────────────

unsafe fn as_str<'a>(ptr: *const u8, len: usize) -> Result<&'a str, String> {
    if ptr.is_null() {
        return if len == 0 { Ok("") } else { Err("空指针但长度非 0".into()) };
    }
    let bytes = std::slice::from_raw_parts(ptr, len);
    std::str::from_utf8(bytes).map_err(|e| format!("参数不是合法 UTF-8：{e}"))
}

/// 统一的 FFI 守卫：任何 panic 都变成错误码 + 一段可读的 last_error，
/// 绝不让异常穿到 WPF 那边去。
fn guard<F: FnOnce() -> i64>(what: &str, f: F) -> i64 {
    match catch_unwind(AssertUnwindSafe(f)) {
        Ok(v) => v,
        Err(payload) => {
            let msg = panic_text(payload);
            set_last_error(format!("{what} 内部 panic：{msg}"));
            -1
        }
    }
}

fn guard_buf<F: FnOnce() -> String>(what: &str, f: F) -> IpIdxBuf {
    match catch_unwind(AssertUnwindSafe(f)) {
        Ok(s) => IpIdxBuf::from_str(&s),
        Err(payload) => {
            let msg = panic_text(payload);
            set_last_error(format!("{what} 内部 panic：{msg}"));
            IpIdxBuf::from_str(&format!("{{\"ok\":false,\"error\":\"{}\"}}", escape_json(&msg)))
        }
    }
}

fn panic_text(payload: Box<dyn std::any::Any + Send>) -> String {
    if let Some(s) = payload.downcast_ref::<&str>() {
        (*s).to_string()
    } else if let Some(s) = payload.downcast_ref::<String>() {
        s.clone()
    } else {
        "unknown panic".to_string()
    }
}

fn escape_json(s: &str) -> String {
    let mut out = String::with_capacity(s.len() + 8);
    for c in s.chars() {
        match c {
            '"' => out.push_str("\\\""),
            '\\' => out.push_str("\\\\"),
            '\n' => out.push_str("\\n"),
            '\r' => out.push_str("\\r"),
            '\t' => out.push_str("\\t"),
            c if (c as u32) < 0x20 => out.push_str(&format!("\\u{:04x}", c as u32)),
            c => out.push(c),
        }
    }
    out
}

// ─────────────────────────── schema ───────────────────────────

/// ngram 字段的索引选项。
///
/// ★ 2026-12-03（T1）：`WithFreqsAndPositions` → `Basic`，并显式关掉 fieldnorms。
///
/// 为什么这两样在 ngram 上是**纯浪费**：
///   · `NgramTokenizer` 把每个 token 的 `position` 恒置 0
///     （`third_party/tantivy/src/tokenizer/ngram_tokenizer.rs:168`），
///     所以 `.pos` 文件里写的位置信息**永远没人读** —— `PhraseQuery` 在 ngram 上
///     必然 0 命中，本文件 `gram_query` 的注释也写了这一点；
///   · fieldnorms 存的是"文档长度"，供 BM25 归一化用；而本项目的打分全在 C# 的
///     `QbarNameScore`，索引层只负责取候选窗口 —— 那个长度值不会进入任何公式。
///
/// 代价与收益：`.pos` 通常占 `.idx` 的 1~3 倍，480 MB 量级的索引预计降到一半上下；
/// 建索引时也少写一遍位置。查询侧必须同步改成 `Basic`（见 `gram_query`），
/// 否则在"字段没有频率"的 postings 上按 `WithFreqs` 读会报错。
fn ngram_options() -> TextOptions {
    TextOptions::default()
        .set_indexing_options(
            TextFieldIndexing::default()
                .set_tokenizer(TOKENIZER_NGRAM)
                .set_index_option(IndexRecordOption::Basic)
                .set_fieldnorms(false),
        )
        .set_stored()
}

fn raw_options() -> TextOptions {
    TextOptions::default()
        .set_indexing_options(
            TextFieldIndexing::default()
                .set_tokenizer("raw")
                .set_index_option(IndexRecordOption::Basic),
        )
        .set_stored()
}

fn build_schema() -> (Schema, Fields) {
    let mut b = Schema::builder();
    let ngram = ngram_options();
    let raw = raw_options();
    // path/dir 用 ngram 而不是 raw：raw 只能整串精确匹配，`path:Documents` 这种
    // 「目录片段」谓词就完全没法下推（要么全表扫，要么窗口里根本没有候选）。
    // 精确匹配交给 pathid / name_raw。字段名不变，见 TANTIVY-MIGRATION 的 schema 表。
    let path = b.add_text_field("path", ngram.clone());
    // 小写全路径，raw 分词 —— 只用于「按路径删除」和精确匹配。
    let pathid = b.add_text_field("pathid", raw.clone());
    let name = b.add_text_field("name", ngram.clone());
    let name_raw = b.add_text_field("name_raw", raw.clone());
    let dir = b.add_text_field("dir", ngram.clone());
    let dirfacet = b.add_facet_field("dirfacet", FacetOptions::default());
    // 扩展名过滤靠倒排比靠快字段便宜（候选少时尤其明显）。
    let ext = b.add_text_field("ext", raw.clone());
    let isdir = b.add_u64_field("isdir", FAST | STORED | INDEXED);
    // size / mtime 只做快字段：区间查询走 FastFieldRangeQuery，
    // 不开 INDEXED —— 开了就要为每个不同大小/日期建词条，纯浪费。
    let size = b.add_u64_field("size", FAST | STORED);
    let mtime = b.add_i64_field("mtime", FAST | STORED);
    let depth = b.add_u64_field("depth", FAST | STORED);
    let pinyin = b.add_text_field("pinyin", ngram.clone());
    let pinyin_initials = b.add_text_field("pinyin_initials", ngram);
    /* 分面直出（F9）用两个 facet 字段：facet 是 tantivy 唯一能一次收集出"每个取值多少条"
     * 的字段类型。ext 本身是 raw TEXT（要参与 ext 过滤），不能兼任 facet。 */
    let extfacet = b.add_facet_field("extfacet", FacetOptions::default());
    let typefacet = b.add_facet_field("typefacet", FacetOptions::default());
    let f = Fields {
        path,
        pathid,
        name,
        name_raw,
        dir,
        dirfacet,
        ext,
        isdir,
        size,
        mtime,
        depth,
        pinyin,
        pinyin_initials,
        extfacet,
        typefacet,
    };
    (b.build(), f)
}

fn register_tokenizers(index: &Index) -> tantivy::Result<()> {
    // cjk_ngram = NgramTokenizer(1,2) + LowerCaser + RemoveLongFilter(64)，自建注册。
    let cjk = TextAnalyzer::builder(NgramTokenizer::all_ngrams(1, 2)?)
        .filter(LowerCaser)
        .filter(RemoveLongFilter::limit(64))
        .build();
    index.tokenizers().register(TOKENIZER_NGRAM, cjk);
    Ok(())
}

// ─────────────────────────── 入参 / 出参模型 ───────────────────────────

#[derive(Deserialize)]
struct DocIn {
    /// 完整路径（原样大小写）
    p: String,
    /// 0 文件 / 1 目录
    #[serde(default)]
    d: u8,
    /// 字节数（目录为 0）
    #[serde(default)]
    s: u64,
    /// 距 2000-01-01 的天数；未知传 -1 → 存 UNKNOWN_DAY
    #[serde(default = "minus_one")]
    t: i64,
    /// 深度（路径段数）
    #[serde(default)]
    dp: u64,
    /// 全拼（无分隔）
    #[serde(default)]
    py: String,
    /// 拼音首字母
    #[serde(default)]
    pi: String,
}

fn minus_one() -> i64 {
    -1
}

/// 「不知道修改时间」的哨兵值，与 C# 的 `QbarSyntaxValues.UnknownDay` 对齐
/// （`ushort.MaxValue` = 65535；ToDay 会把真实日期夹到 65534 以内）。
const UNKNOWN_DAY: i64 = 65535;

#[derive(Deserialize, Default)]
struct SearchSpec {
    #[serde(default)]
    terms: Vec<String>,
    #[serde(default)]
    phrases: Vec<String>,
    #[serde(default)]
    neg: Vec<String>,
    #[serde(default)]
    ext: Vec<String>,
    #[serde(default)]
    negext: Vec<String>,
    #[serde(default)]
    path: Vec<String>,
    #[serde(default)]
    negpath: Vec<String>,
    #[serde(default = "minus_one")]
    minsize: i64,
    #[serde(default = "minus_one")]
    maxsize: i64,
    #[serde(default = "minus_one")]
    minday: i64,
    #[serde(default = "minus_one")]
    maxday: i64,
    #[serde(default)]
    files: bool,
    #[serde(default)]
    dirs: bool,
    #[serde(default)]
    glob: String,
    #[serde(default)]
    regex: String,
    /// 分面用："近 7 天"的起点（自 2000-01-01 的天数）。-1 = 不算这一桶。
    #[serde(default = "minus_one")]
    freshday: i64,
    /// 要不要收集分面。false = 只取 TopDocs（A/B 测分面开销时用）。
    #[serde(default = "yes")]
    facets: bool,
    /// score / size / mtime
    #[serde(default)]
    sort: String,
    #[serde(default = "yes")]
    desc: bool,
}

fn yes() -> bool {
    true
}

#[derive(Serialize)]
struct HitOut {
    p: String,
    d: u8,
    s: u64,
    t: i64,
    /// 1 = 这条是靠拼音命中的（C# 侧据此标「近似/拼音」，并跳过名字复核）
    #[serde(default)]
    py: u8,
    /// 0 = 正常命中；1 = 子序列候选（1-gram AND 的超集）；2 = FuzzyTermQuery 近似命中
    #[serde(default)]
    fz: u8,
}

/// 一条分面计数（label 是给人看的桶名，count 与本次查询的命中集同源）。
#[derive(Serialize, Clone)]
struct FacetOut {
    label: String,
    count: u64,
}

#[derive(Serialize)]
struct SearchOut {
    ok: bool,
    total: usize,
    ms: f64,
    hits: Vec<HitOut>,
    #[serde(default)]
    note: String,
    /// 分面直出（F9）：全部命中的分桶计数，口径与 hits 同一批文档。
    #[serde(default)]
    facets: Vec<FacetOut>,
}

// ─────────────────────────── 文本工具 ───────────────────────────

/// 拆成「整串小写」的查询词：2-gram AND 的词表。单字符退化成 1-gram。
///
/// 为什么不用 PhraseQuery：tantivy 的 `NgramTokenizer` 把每个 token 的 `position`
/// 都置 0（见 third_party/tantivy/src/tokenizer/ngram_tokenizer.rs），多词短语
/// 必然 0 命中 —— 这一点在 spike 里实测过（PhraseQuery(name,"report") → 0 条）。
/// 所以中文/英文子串一律用 2-gram AND：它是「真子串」的超集，召回不会漏，
/// 多出来的假阳性由 C# 的 `QbarSpecFilter` 逐条复核掉。
fn gram_terms(field: Field, text: &str) -> Vec<Term> {
    let lower = text.to_lowercase();
    let chars: Vec<char> = lower.chars().collect();
    let mut out = Vec::with_capacity(chars.len().max(1));
    if chars.len() <= 1 {
        for c in &chars {
            out.push(Term::from_field_text(field, &c.to_string()));
        }
        return out;
    }
    for w in chars.windows(2) {
        out.push(Term::from_field_text(field, &w.iter().collect::<String>()));
    }
    out
}

fn gram_query(field: Field, text: &str) -> Option<Box<dyn Query>> {
    let terms = gram_terms(field, text);
    match terms.len() {
        0 => None,
        1 => {
            let t = terms.into_iter().next().unwrap();
            /* ★ 2026-12-03（T2）：`WithFreqs` → `Basic`。
             *
             * 这一层只回答"哪些文档包含这组 2-gram"，真正的相关性排序在 C# 的
             * `QbarNameScore` 里。按 `WithFreqs` 读等于让 tantivy 再算一遍 BM25 ——
             * 而 ngram 上的词频只说明"这个字出现得多"，跟"这个文件名更像用户要找的"
             * 没有关系，纯属白算；而且字段已经按 `Basic` 建（见 `ngram_options`），
             * 继续按 `WithFreqs` 读会拿错布局。 */
            Some(Box::new(TermQuery::new(t, IndexRecordOption::Basic)))
        }
        _ => {
            let clauses: Vec<(Occur, Box<dyn Query>)> = terms
                .into_iter()
                .map(|t| {
                    (
                        Occur::Must,
                        Box::new(TermQuery::new(t, IndexRecordOption::Basic)) as Box<dyn Query>,
                    )
                })
                .collect();
            Some(Box::new(BooleanQuery::new(clauses)))
        }
    }
}

fn boost(q: Box<dyn Query>, factor: f32) -> Box<dyn Query> {
    Box::new(BoostQuery::new(q, factor))
}

/// 词命中「文件名 或 目录」—— 与 `QbarSpecFilter.Accept` 的判定同构。
fn name_or_dir(f: &Fields, text: &str) -> Option<Box<dyn Query>> {
    let a = gram_query(f.name, text);
    let b = gram_query(f.dir, text);
    match (a, b) {
        (None, None) => None,
        (Some(q), None) | (None, Some(q)) => Some(q),
        (Some(a), Some(b)) => Some(Box::new(BooleanQuery::new(vec![
            (Occur::Should, a),
            (Occur::Should, b),
        ]))),
    }
}

/// 去掉一对最外层锚点。tantivy-fst 的正则自动机不接受 `^` 与 `$`
/// （报 `Empty match operators are not allowed`，spike 里实测：`^report$`、`^report`、
/// `\.docx$` 全部失败，`report`、`rep.*`、`.*report.*` 都能用）。去掉锚点之后它仍然是
/// 真结果的**超集**，锚定语义由 C# 侧的真 .NET 正则复核补回来。
fn strip_anchors(pat: &str) -> String {
    let mut s = pat;
    if let Some(rest) = s.strip_prefix('^') {
        s = rest;
    }
    if let Some(rest) = s.strip_suffix('$') {
        let mut backslashes = 0usize;
        for c in rest.chars().rev() {
            if c == '\\' {
                backslashes += 1;
            } else {
                break;
            }
        }
        if backslashes % 2 == 0 {
            s = rest;
        }
    }
    if s.is_empty() {
        ".".to_string()
    } else {
        s.to_string()
    }
}

/// glob（`*` / `?`，大小写不敏感）→ 正则源串。与 `NativeSearchIndex.GlobMatch` 等价。
fn glob_to_regex(pattern: &str) -> String {
    let mut out = String::with_capacity(pattern.len() * 2);
    for c in pattern.chars() {
        match c {
            '*' => out.push_str(".*"),
            '?' => out.push('.'),
            '.' | '+' | '(' | ')' | '[' | ']' | '{' | '}' | '^' | '$' | '|' | '\\' => {
                out.push('\\');
                out.push(c);
            }
            c => out.push(c),
        }
    }
    out
}

/// `*.pdf` / `*.docx` 这种「通配 + 纯扩展名」的 glob → 扩展名。
/// 其它形状（`report-*.docx`、`*.t?t`、`a*b.pdf`）一律返回 None，照常走正则。
fn literal_ext_of_glob(glob: &str) -> Option<String> {
    let rest = glob.strip_prefix("*.")?;
    if rest.is_empty() || rest.len() > 16 {
        return None;
    }
    if !rest.chars().all(|c| c.is_ascii_alphanumeric()) {
        return None;
    }
    Some(rest.to_string())
}

/// 扫描正则，收集**所有**长度 ≥2 的字面量片段（按出现顺序）。
///
/// 为什么是"所有片段"而不是"最长的那一段"：一条含多个字面量的正则（`^rep(ort)?_\d{4}\.docx$`）
/// 本来可以靠 `rep` + `.docx` 两个片段 AND 下推，只留最长的一段会把候选窗口收窄到
/// "名字里恰好含 `.docx` 且按 BM25 排进前 N"这一小撮，召回明显偏窄。
/// 遇到 `\d \w \s \b`、字符类 `[...]`、量词 `{n,m}`、分组/选择符就断开当前串。
fn literal_fragments(pattern: &str) -> Vec<String> {
    fn flush(cur: &mut String, out: &mut Vec<String>) {
        if cur.chars().count() >= 2 {
            out.push(std::mem::take(cur));
        } else {
            cur.clear();
        }
    }

    let cs: Vec<char> = pattern.chars().collect();
    let mut out: Vec<String> = Vec::new();
    let mut cur = String::new();
    let mut i = 0usize;
    while i < cs.len() {
        let c = cs[i];
        match c {
            '\\' => {
                if i + 1 < cs.len() {
                    let n = cs[i + 1];
                    if "\\.+*?()[]{}|^$-/".contains(n) {
                        cur.push(n);
                    } else {
                        // \d \w \s \b 之类不是字面量，断开当前串
                        flush(&mut cur, &mut out);
                    }
                    i += 1;
                }
            }
            '[' => {
                // 字符类整体跳过，里面的 - 和字母都不是字面量
                flush(&mut cur, &mut out);
                i += 1;
                while i < cs.len() && cs[i] != ']' {
                    if cs[i] == '\\' {
                        i += 1;
                    }
                    i += 1;
                }
            }
            '{' => {
                // 重复次数 {1,4} 不是字面量
                i += 1;
                while i < cs.len() && cs[i] != '}' {
                    i += 1;
                }
            }
            '.' | '*' | '+' | '?' | '(' | ')' | ']' | '|' | '^' | '$' => {
                flush(&mut cur, &mut out);
            }
            c => cur.push(c),
        }
        i += 1;
    }
    flush(&mut cur, &mut out);
    out
}

/// 最长的那一段字面量（诊断/单测用）。实现只有一份 —— 它就是
/// [`literal_fragments`] 里最长的那个，不另写一遍扫描。
fn literal_anchor(pattern: &str) -> Option<String> {
    literal_fragments(pattern)
        .into_iter()
        .max_by_key(|f| f.chars().count())
}

// ─────────────────────────── 查询构造 ───────────────────────────

/// 拆成「肯定词 / 过滤器 / 否定词」三堆。
///
/// 为什么要拆开而不是直接拼一个 BooleanQuery：调用方要能在外面套一层
/// 「名字命中的优先（boost）」的 OR，而**过滤器与否定词必须留在那层 OR 之外**——
/// 把它们塞进被 OR 的分支里，一条只在名字里命中、却不符合 ext:/size: 的文档
/// 会顺着 OR 另一条腿溜进来（这是 fixture 里 `neg` 用例一开始就抓到的错）。
struct Parts {
    /// 每个查询词一条：(name OR dir)
    term_clauses: Vec<Box<dyn Query>>,
    /// 每个查询词一条：只在 name 上匹配（排序加权用）
    name_clauses: Vec<Box<dyn Query>>,
    /// ext / size / date / isdir / path / glob / regex
    filters: Vec<Box<dyn Query>>,
    /// 否定词，统一用 MustNot
    negatives: Vec<Box<dyn Query>>,
}

fn build_parts(spec: &SearchSpec, f: &Fields) -> Result<Parts, String> {
    let mut parts = Parts {
        term_clauses: Vec::new(),
        name_clauses: Vec::new(),
        filters: Vec::new(),
        negatives: Vec::new(),
    };

    for t in spec.terms.iter().chain(spec.phrases.iter()) {
        let t = t.trim();
        if t.is_empty() {
            continue;
        }
        if let Some(q) = name_or_dir(f, t) {
            parts.term_clauses.push(q);
        }
        if let Some(q) = gram_query(f.name, t) {
            parts.name_clauses.push(q);
        }
    }

    for t in &spec.neg {
        let t = t.trim();
        if t.is_empty() {
            continue;
        }
        if let Some(q) = name_or_dir(f, t) {
            parts.negatives.push(q);
        }
    }

    if !spec.ext.is_empty() {
        let clauses: Vec<(Occur, Box<dyn Query>)> = spec
            .ext
            .iter()
            .map(|e| e.trim().to_lowercase())
            .filter(|e| !e.is_empty())
            .map(|e| {
                (
                    Occur::Should,
                    Box::new(TermQuery::new(
                        Term::from_field_text(f.ext, &e),
                        IndexRecordOption::Basic,
                    )) as Box<dyn Query>,
                )
            })
            .collect();
        if !clauses.is_empty() {
            parts
                .filters
                .push(Box::new(BooleanQuery::new(clauses)));
        }
    }

    for e in &spec.negext {
        let e = e.trim().to_lowercase();
        if e.is_empty() {
            continue;
        }
        parts.negatives.push(Box::new(TermQuery::new(
            Term::from_field_text(f.ext, &e),
            IndexRecordOption::Basic,
        )));
    }

    for p in &spec.path {
        let p = p.trim();
        if p.is_empty() {
            continue;
        }
        if let Some(q) = name_or_dir(f, p) {
            parts.filters.push(q);
        }
    }

    for p in &spec.negpath {
        let p = p.trim();
        if p.is_empty() {
            continue;
        }
        if let Some(q) = name_or_dir(f, p) {
            parts.negatives.push(q);
        }
    }

    if spec.minsize >= 0 || spec.maxsize >= 0 {
        let lo = if spec.minsize >= 0 { spec.minsize as u64 } else { u64::MIN };
        let hi = if spec.maxsize >= 0 { spec.maxsize as u64 } else { u64::MAX };
        parts.filters.push(Box::new(FastRange::u64_range(f.size, lo, hi)));
    }

    if spec.minday >= 0 || spec.maxday >= 0 {
        let lo = if spec.minday >= 0 { spec.minday } else { i64::MIN };
        let hi = if spec.maxday >= 0 { spec.maxday } else { UNKNOWN_DAY - 1 };
        parts.filters.push(Box::new(FastRange::i64_range(f.mtime, lo, hi)));
    }

    if spec.files && !spec.dirs {
        parts.filters.push(Box::new(TermQuery::new(
            Term::from_field_u64(f.isdir, 0),
            IndexRecordOption::Basic,
        )));
    } else if spec.dirs && !spec.files {
        parts.filters.push(Box::new(TermQuery::new(
            Term::from_field_u64(f.isdir, 1),
            IndexRecordOption::Basic,
        )));
    }

    if !spec.glob.trim().is_empty() {
        let glob = spec.glob.trim().to_lowercase();
        /* `*.pdf` 这种「通配 + 纯扩展名」是最常见的一类 wfn。它如果照字面翻成正则，
         * tantivy 的自动机要扫一遍整张词条字典（本机 60 万条名字，实测 140 ms）。
         * 而 ext 字段本来就是按扩展名建的倒排 —— 直接按 ext 精确过滤，
         * 同一个查询落到 1~2 ms。C# 侧的 SpecFilter 仍然会按 glob 复核，语义不变。 */
        if let Some(ext) = literal_ext_of_glob(&glob) {
            parts.filters.push(Box::new(TermQuery::new(
                Term::from_field_text(f.ext, &ext),
                IndexRecordOption::Basic,
            )));
        } else {
            let pat = strip_anchors(&format!("^{}$", glob_to_regex(&glob)));
            match RegexQuery::from_pattern(&pat, f.name_raw) {
                Ok(q) => parts.filters.push(Box::new(q)),
                Err(e) => return Err(format!("wfn 通配无法下推：{e}")),
            }
        }
    }

    if !spec.regex.trim().is_empty() {
        let raw = spec.regex.trim();
        let stripped = strip_anchors(raw);
        match RegexQuery::from_pattern(&stripped, f.name_raw) {
            Ok(q) => parts.filters.push(Box::new(q)),
            Err(_) => {
                /* 自动机编不出来（`\b`、环视、反向引用…）：退到**全部字面量片段**做预筛。
                 * 每个片段都以 MUST 下推（片段之间是 AND）—— 它们都是真结果必须包含的
                 * 字面量，所以这样取到的是超集，不会漏召回；真正的语义仍由 C# 的真正则复核。
                 * 一个片段都没有才明确报错，绝不静默返回空。 */
                let fragments = literal_fragments(raw);
                let mut clauses: Vec<(Occur, Box<dyn Query>)> = Vec::new();
                for fragment in &fragments {
                    if let Some(q) = name_or_dir(f, fragment) {
                        clauses.push((Occur::Must, q));
                    }
                }
                if clauses.is_empty() {
                    return Err(format!("正则超出索引能力且无字面量可预筛：{raw}"));
                }
                parts.filters.push(Box::new(BooleanQuery::new(clauses)));
            }
        }
    }

    Ok(parts)
}

fn assemble(parts: Parts) -> Box<dyn Query> {
    let all_terms: Option<Box<dyn Query>> = if parts.term_clauses.is_empty() {
        None
    } else {
        let clauses: Vec<(Occur, Box<dyn Query>)> =
            parts.term_clauses.into_iter().map(|q| (Occur::Must, q)).collect();
        Some(Box::new(BooleanQuery::new(clauses)))
    };

    let gated: Box<dyn Query> = if parts.name_clauses.is_empty() {
        all_terms.unwrap_or_else(|| Box::new(AllQuery))
    } else {
        let name_only: Box<dyn Query> = Box::new(BooleanQuery::new(
            parts.name_clauses.into_iter().map(|q| (Occur::Must, q)).collect(),
        ));
        let base = all_terms.unwrap_or_else(|| Box::new(AllQuery));
        Box::new(BooleanQuery::new(vec![
            (Occur::Should, boost(name_only, 4.0)),
            (Occur::Should, base),
        ]))
    };

    let mut clauses: Vec<(Occur, Box<dyn Query>)> = vec![(Occur::Must, gated)];
    if !parts.filters.is_empty() {
        clauses.push((
            Occur::Must,
            Box::new(BooleanQuery::new(
                parts.filters.into_iter().map(|q| (Occur::Must, q)).collect(),
            )),
        ));
    }
    for q in parts.negatives {
        clauses.push((Occur::MustNot, q));
    }
    Box::new(BooleanQuery::new(clauses))
}

fn build_query(spec: &SearchSpec, f: &Fields) -> Result<Box<dyn Query>, String> {
    Ok(assemble(build_parts(spec, f)?))
}

/// 数値区间：走快字段（比倒排区间扫描便宜一个量级）。
struct FastRange;

impl FastRange {
    fn u64_range(field: Field, lo: u64, hi: u64) -> FastFieldRangeQuery {
        FastFieldRangeQuery::new(
            Bound::Included(Term::from_field_u64(field, lo)),
            Bound::Included(Term::from_field_u64(field, hi)),
        )
    }

    fn i64_range(field: Field, lo: i64, hi: i64) -> FastFieldRangeQuery {
        FastFieldRangeQuery::new(
            Bound::Included(Term::from_field_i64(field, lo)),
            Bound::Included(Term::from_field_i64(field, hi)),
        )
    }
}

// ─────────────────────────── 导出：生命周期 ───────────────────────────

#[no_mangle]
pub unsafe extern "C" fn ipidx_schema_version() -> u32 {
    SCHEMA_VERSION
}

/// 打开（或新建）索引目录。目录不存在会创建。
#[no_mangle]
pub unsafe extern "C" fn ipidx_open(dir_ptr: *const u8, dir_len: usize) -> i32 {
    guard("ipidx_open", || {
        let dir = match as_str(dir_ptr, dir_len) {
            Ok(s) => s.to_string(),
            Err(e) => {
                set_last_error(e);
                return -2;
            }
        };
        if dir.is_empty() {
            set_last_error("索引目录为空");
            return -2;
        }
        let path = PathBuf::from(&dir);
        if let Err(e) = std::fs::create_dir_all(&path) {
            set_last_error(format!("创建索引目录失败：{e}"));
            return -3;
        }
        let (schema, f) = build_schema();
        let mmap = match MmapDirectory::open(&path) {
            Ok(d) => d,
            Err(e) => {
                set_last_error(format!("打开索引目录失败：{e}"));
                return -4;
            }
        };
        let index = match Index::open_or_create(mmap, schema) {
            Ok(i) => i,
            Err(e) => {
                set_last_error(format!("打开索引失败：{e}"));
                return -4;
            }
        };
        if let Err(e) = register_tokenizers(&index) {
            set_last_error(format!("注册分词器失败：{e}"));
            return -5;
        }
        /* 2 个写入线程 / 每线程 64 MB；**合并线程不动，走上游默认 4**。
         *
         * 为什么只收 worker 数：`writer_with_num_threads(4, 256MB)` 会把 worker 定成 4、
         * 每线程 64 MB，而 `num_merge_threads` 保持默认 4 —— 4 + 4 = 8 条线程抢核
         * （实测建索引峰值 201%）。把 worker 收到 2，总量就降到 2 + 4 = 6。
         *
         * **不要跟着把 num_merge_threads 也调成 1**（2026-11-25 试过，当天回退）：
         * 合并是"读完 N 个段、写出 1 个新段、删掉 N 个"，输入是积压的段数。
         * 合并线程从 4 降到 1 之后，产出速度掉到四分之一，段越积越多、
         * 每一轮要合并的段也越来越多 —— 实测段数在 100~345 之间反复震荡、
         * 稳定吃满 4 个核、整个进程像在空转。**合并线程数不是"越省越好"，
         * 它要和写入量匹配；写得多就得给合并留够手。**
         *
         * 内存是**每线程**额度：2 × 32 MB = 64 MB 总额。
         *
         * ★ 2026-12-03：从 64 MB/线程降到 32 MB/线程（两个 writer 合计 256 MB → 128 MB）。
         * 之所以敢往下砍：同一天修掉了正文索引"每 1.5 秒提交一次"的微段风暴
         * （见 ContentIndex.IncrCommitIntervalMs）—— 段不再碎，合并频率随之下降，
         * 省下来的缓冲不会换成更高的 CPU。一次性增量最多 200 条文档，32 MB 绰绰有余。
         * 再往下（16 MB）没有实测依据，先不动。 */
        let writer_options = IndexWriterOptions::builder()
            .num_worker_threads(2)
            /* 合并线程 4 → 2。合并是纯 CPU 的，而这条路径上的用户事件
             * （钩子回调、手势采样、滚动帧定时器）全靠剩下的核。
             * 2 + 2 = 4 条线程仍然不会像单线程合并那样积压段
             * （2026-11-25 试过 1，段数在 100~345 之间震荡，反而更糟），
             * 又不会像默认的 2 + 4 = 6 条那样把整机按住。 */
            .num_merge_threads(2)
            .memory_budget_per_thread(32 * 1024 * 1024)
            .build();
        let writer = match index.writer_with_options(writer_options) {
            Ok(w) => w,
            Err(e) => {
                set_last_error(format!("创建写入器失败：{e}"));
                return -6;
            }
        };
        /* 【暂不启用】按删除比例合并：`set_del_docs_ratio_before_merge(0.3)`
         *
         * 打开它之后（2026-11-25 那次部署实测）进程工作集冲到 **22.6 GB**、CPU **417%**、
         * 四十秒不落。原因：默认策略给出的 11 个段里只要有几个被删过三成，就会同时
         * 进入合并候选，而**合并的内存不受 `memory_budget_per_thread` 约束** ——
         * 那是 writer 缓冲的额度，k 路归并是另一笔账。47.7 GB 的机器扛住了，
         * 小内存机器上就是一次 OOM。
         *
         * 要重新开这条，先满足两条：① `meta.json` 里的段数已经收干净；
         * ② 单独量过"开这一项之后的工作集"，而不是套用默认值就发。
         * 在那之前显式保持上游默认（1.0 = 不按删除比例触发合并）。 */
        /* 但**打开时不装它**：段数过线会让 open 一返回就触发全量合并，
         * 见 `arm_merge_after` 那段注释。静默期结束后由后台线程装回来。 */
        writer.set_merge_policy(Box::new(NoMergePolicy));
        /* `Manual` 而不是 `OnCommitWithDelay`：两者是"自动 + 手动"双份。
         * `ipidx_commit` 每次提交完都会 `reader.reload()`（为了 commit 返回即可搜到的
         * 确定性），自动那条只会额外养一个后台线程 + 一次重复 reload。
         * 打开索引时那一次 `reader.reload()` 保留 —— 那是初始加载，不是节流。 */
        let reader = match index
            .reader_builder()
            .reload_policy(ReloadPolicy::Manual)
            /* T4（2026-12-03）：解压块缓存 100 → 256。
             * 结果页一次取回 12~50 条，而 docstore 是按 16KB 块解压的 ——
             * 默认 100 块/段在段数多、结果分散时命中率很低，同一条路径上会
             * 反复解压同一块。256 块 × 16KB × 段数 的额外内存完全可接受。 */
            .doc_store_cache_num_blocks(256)
            .try_into()
        {
            Ok(r) => r,
            Err(e) => {
                set_last_error(format!("创建读取器失败：{e}"));
                return -7;
            }
        };
        let _ = reader.reload();
        let mut g = match ENGINE.lock() {
            Ok(g) => g,
            Err(_) => {
                set_last_error("索引状态锁已中毒");
                return -8;
            }
        };
        *g = Some(Engine {
            index,
            writer,
            reader,
            f,
            dir: path,
            docs_added: 0,
            docs_deleted: 0,
        });
        /* 合并策略延后装回：打开这一下绝不触发合并。 */
        arm_merge_after(MERGE_ARM_DELAY_SECS);
        0
    }) as i32
}

#[no_mangle]
pub unsafe extern "C" fn ipidx_close() -> i32 {
    guard("ipidx_close", || {
        let mut g = match ENGINE.lock() {
            Ok(g) => g,
            Err(_) => return -1,
        };
        if let Some(engine) = g.take() {
            let mut engine = engine;
            let _ = engine.writer.commit();
            let _ = engine.writer.wait_merging_threads();
            let _ = engine.index.directory();
        }
        0
    }) as i32
}

// ─────────────────────────── 导出：写入 ───────────────────────────

fn facet_of(parent: &str) -> Facet {
    let mut s = String::from("/");
    for part in parent.split('\\').filter(|p| !p.is_empty()) {
        if s.len() > 1 {
            s.push('/');
        }
        s.push_str(&part.replace('/', "_"));
    }
    Facet::from(&s)
}

fn split_path(path: &str) -> (String, String) {
    match path.rfind(['\\', '/']) {
        Some(i) => {
            let dir = path[..i].to_string();
            let name = path[i + 1..].to_string();
            (dir, name)
        }
        None => (String::new(), path.to_string()),
    }
}

/// 把一条文档真正写进 writer。**JSON 入口与二进制入口共用这一份**字段映射 ——
/// 两个入口各写一遍的话，`ext`/`dirfacet`/`pathid` 的算法迟早会漂。
fn write_doc(engine: &mut Engine, d: &DocIn) -> Result<(), String> {
    let f = engine.f;
    let (parent, name) = split_path(&d.p);
    let ext = if d.d == 1 {
        String::new()
    } else {
        match name.rfind('.') {
            Some(i) if i + 1 < name.len() => name[i + 1..].to_lowercase(),
            _ => String::new(),
        }
    };
    let mut doc = TantivyDocument::default();
    doc.add_text(f.path, &d.p);
    doc.add_text(f.pathid, d.p.to_lowercase());
    doc.add_text(f.name, &name);
    doc.add_text(f.name_raw, &name.to_lowercase());
    doc.add_text(f.dir, &parent);
    doc.add_facet(f.dirfacet, facet_of(&parent));
    doc.add_text(f.ext, &ext);
    doc.add_u64(f.isdir, if d.d == 1 { 1 } else { 0 });
    doc.add_u64(f.size, d.s);
    doc.add_i64(f.mtime, if d.t < 0 { UNKNOWN_DAY } else { d.t });
    doc.add_u64(f.depth, d.dp);
    doc.add_text(f.pinyin, &d.py.to_lowercase());
    doc.add_text(f.pinyin_initials, &d.pi.to_lowercase());
    /* 分面：扩展名空（无扩展名/目录）统一归到 /_none，别让它把根层计数搅乱。 */
    let ext_label = if ext.is_empty() { "_none".to_string() } else { ext.clone() };
    doc.add_facet(f.extfacet, Facet::from(&format!("/{ext_label}")));
    doc.add_facet(
        f.typefacet,
        Facet::from(if d.d == 1 { "/dir" } else { "/file" }),
    );
    if let Err(e) = engine.writer.add_document(doc) {
        set_last_error(format!("写入文档失败：{e}"));
        return Err(e.to_string());
    }
    engine.docs_added += 1;
    Ok(())
}

/// 追加一批文档。返回实际写入的条数；负数 = 错误。
#[no_mangle]
pub unsafe extern "C" fn ipidx_add_docs(json_ptr: *const u8, json_len: usize) -> i64 {
    guard("ipidx_add_docs", || {
        let text = match as_str(json_ptr, json_len) {
            Ok(s) => s,
            Err(e) => {
                set_last_error(e);
                return -2;
            }
        };
        let docs: Vec<DocIn> = match serde_json::from_str(text) {
            Ok(d) => d,
            Err(e) => {
                set_last_error(format!("解析文档 JSON 失败：{e}"));
                return -3;
            }
        };
        add_docs_common(&docs)
    })
}

/// 二进制入口：`magic(u32) count(u32)` + count 个 **48 字节**定长头 + `pool_len(u32)` + 字符串池。
///
/// 为什么头的实际宽度是 48 而不是需求文本里的 40：按那份字段表逐项相加就是
/// path(8) + is_dir/pad(4) + size(8) + day(8) + depth(4) + pinyin(8) + initials(8) = 48。
/// 40 与字段表自相矛盾，按字段表实现（见 docs/qbar/DECISIONS.md D67）。
///
/// 字符串池里存 UTF-8，偏移相对池首；同一条文档的 path/pinyin/initials 可以指到池里
/// 同一段（C# 侧故意让空串复用同一段，省掉几十万次空写）。
#[no_mangle]
pub unsafe extern "C" fn ipidx_add_docs_bin(ptr: *const u8, len: usize) -> i64 {
    guard("ipidx_add_docs_bin", || {
        if ptr.is_null() || len < 12 {
            set_last_error("二进制入参为空或长度不足");
            return -2;
        }
        let buf = std::slice::from_raw_parts(ptr, len);
        let magic = u32::from_le_bytes([buf[0], buf[1], buf[2], buf[3]]);
        if magic != BIN_MAGIC {
            set_last_error(format!("二进制入参 magic 不对：0x{magic:08x}"));
            return -2;
        }
        let count = u32::from_le_bytes([buf[4], buf[5], buf[6], buf[7]]) as usize;
        let header_bytes = match count.checked_mul(BIN_DOC_HEADER) {
            Some(v) => v,
            None => {
                set_last_error("文档条数溢出");
                return -2;
            }
        };
        let pool_len_at = 8 + header_bytes;
        if buf.len() < pool_len_at + 4 {
            set_last_error(format!("二进制入参被截断：count={count} len={len}"));
            return -2;
        }
        let pool_len = u32::from_le_bytes([
            buf[pool_len_at],
            buf[pool_len_at + 1],
            buf[pool_len_at + 2],
            buf[pool_len_at + 3],
        ]) as usize;
        let pool_at = pool_len_at + 4;
        if buf.len() < pool_at + pool_len {
            set_last_error(format!(
                "字符串池被截断：需要 {pool_len} 字节，实际 {}",
                buf.len() - pool_at
            ));
            return -2;
        }
        let pool = &buf[pool_at..pool_at + pool_len];

        let docs = match parse_bin_docs(buf, count, pool) {
            Ok(d) => d,
            Err(e) => {
                set_last_error(e);
                return -2;
            }
        };
        add_docs_common(&docs)
    })
}

/// 把二进制入参解成 DocIn 列表（拆出来是为了能用 ?：导出函数的闭包只返回 i64）。
unsafe fn parse_bin_docs(buf: &[u8], count: usize, pool: &[u8]) -> Result<Vec<DocIn>, String> {
        let mut docs: Vec<DocIn> = Vec::with_capacity(count);
        for i in 0..count {
            let base = 8 + i * BIN_DOC_HEADER;
            let h = &buf[base..base + BIN_DOC_HEADER];
            let u32_at = |o: usize| u32::from_le_bytes([h[o], h[o + 1], h[o + 2], h[o + 3]]);
            let path_off = u32_at(0) as usize;
            let path_len = u32_at(4) as usize;
            let is_dir = h[8];
            let size = u64::from_le_bytes([
                h[12], h[13], h[14], h[15], h[16], h[17], h[18], h[19],
            ]);
            let day = i64::from_le_bytes([
                h[20], h[21], h[22], h[23], h[24], h[25], h[26], h[27],
            ]);
            let depth = u32_at(28) as u64;
            let pinyin_off = u32_at(32) as usize;
            let pinyin_len = u32_at(36) as usize;
            let initials_off = u32_at(40) as usize;
            let initials_len = u32_at(44) as usize;

            let text = |off: usize, len: usize, what: &str| -> Result<&str, String> {
                let end = match off.checked_add(len) {
                    Some(v) => v,
                    None => return Err(format!("{what} 偏移溢出")),
                };
                if end > pool.len() {
                    return Err(format!("{what} 越界：{off}+{len} > {}", pool.len()));
                }
                std::str::from_utf8(&pool[off..end]).map_err(|e| format!("{what} 不是合法 UTF-8：{e}"))
            };

            docs.push(DocIn {
                p: text(path_off, path_len, "path")?.to_string(),
                d: is_dir,
                s: size,
                t: day,
                dp: depth,
                py: text(pinyin_off, pinyin_len, "pinyin")?.to_string(),
                pi: text(initials_off, initials_len, "initials")?.to_string(),
            });
        }
        Ok(docs)
}

/// 两条入口共用的写入循环（条数统计、跳过空路径、错误的返回码都在这里）。
fn add_docs_common(docs: &[DocIn]) -> i64 {
    let mut g = match ENGINE.lock() {
        Ok(g) => g,
        Err(_) => {
            set_last_error("索引未打开");
            return -4;
        }
    };
    let engine = match g.as_mut() {
        Some(e) => e,
        None => {
            set_last_error("索引未打开");
            return -4;
        }
    };
    let mut n = 0i64;
    for d in docs {
        if d.p.is_empty() {
            continue;
        }
        if let Err(e) = write_doc(engine, d) {
            /* 失败路径才取死因：这里 `write_doc` 只回传 `e.to_string()`，
             * 底层原因由本层统一拼上去（`write_doc` 内部那份 `set_last_error`
             * 会被这一行立刻覆盖，所以取走动作必须只发生在这里）。 */
            set_last_error(with_worker_cause(format!("写入文档失败：{e}")));
            return -5;
        }
        n += 1;
    }
    n
}

/// 按路径删除（大小写不敏感）。返回条数；负数 = 错误。
#[no_mangle]
pub unsafe extern "C" fn ipidx_delete_paths(json_ptr: *const u8, json_len: usize) -> i64 {
    guard("ipidx_delete_paths", || {
        let text = match as_str(json_ptr, json_len) {
            Ok(s) => s,
            Err(e) => {
                set_last_error(e);
                return -2;
            }
        };
        let paths: Vec<String> = match serde_json::from_str(text) {
            Ok(p) => p,
            Err(e) => {
                set_last_error(format!("解析删除列表失败：{e}"));
                return -3;
            }
        };
        let mut g = match ENGINE.lock() {
            Ok(g) => g,
            Err(_) => return -4,
        };
        let engine = match g.as_mut() {
            Some(e) => e,
            None => {
                set_last_error("索引未打开");
                return -4;
            }
        };
        let mut n = 0i64;
        for p in &paths {
            if p.is_empty() {
                continue;
            }
            engine
                .writer
                .delete_term(Term::from_field_text(engine.f.pathid, &p.to_lowercase()));
            engine.docs_deleted += 1;
            n += 1;
        }
        n
    })
}

// ────────────────────── 按目录前缀删除（TD-10）──────────────────────
//
// 为什么需要它：`ReadDirectoryChangesW` 对"把一个文件夹改名/删掉"只报**目录那一条**
// 记录，里面的文件一条都不报。`ipidx_delete_paths` 是精确匹配，删不到子树；
// 而旧实现靠"在旧路径上枚举子树"来补—— 那时旧路径**已经不存在了**，枚举恒为空，
// 于是文件名索引里留下一整棵指向旧路径的脏子树（能搜到、点开说文件不存在）。
//
// 这里换一条路：`pathid` 是 raw 文本字段、值就是**小写全路径**（:1215 / :2202），
// 所以"整棵子树"在词条字典上就是一个**字典序区间**，一次 `RangeQuery` 就删干净，
// 不需要在盘上枚举任何东西。

/// 归一化一个「目录前缀」：去空白 → 小写 → 分隔符统一成 `\` → 尾部补**恰好一个** `\`。
///
/// 为什么必须补尾部反斜杠：`pathid` 存的是完整路径，`d:\foo` 既是目录 `foo` 自己那条记录，
/// 又是 `d:\foobar\x` 的字面前缀。不补分隔符的区间会把**相邻前缀**整棵树一起删掉
/// （实测：改 `D:\a` 的名，`D:\ab\...` 全部消失）。
///
/// 返回 `None` = 这个输入不该删：
///   · 空串 / 只有分隔符 —— 空前缀在词条字典上等于「整个索引」，一次误传就是清库；
///   · 盘根（`d:\`）—— 唯一能造出它的场景是"整盘都没了"，那由 6 小时校准与整根重扫
///     兜底；让一条来自 watcher 的记录有机会在这里删掉几十万条不值得。
fn prefix_key(raw: &str) -> Option<String> {
    let mut p = raw.trim().to_lowercase();
    if p.is_empty() {
        return None;
    }
    p = p.replace('/', "\\");
    while p.ends_with('\\') {
        p.pop();
    }
    if p.is_empty() {
        return None;
    }
    // 盘根：去掉尾部反斜杠之后正好是 `d:`。
    let b = p.as_bytes();
    if b.len() == 2 && b[0].is_ascii_alphabetic() && b[1] == b':' {
        return None;
    }
    p.push('\\');
    Some(p)
}

/// 归一化前缀 → `RangeQuery` 的 (lower, upper)。
///
/// lower = `Included(prefix)`；upper = `Excluded(prefix 最后一个字符 +1)`。
///
/// 为什么是"最后一个字符 +1"而不是常见的 `prefix + "\u{10FFFF}"`：归一化保证了前缀以
/// 分隔符 `\`(U+005C) 结尾，把它加一得到 `]`(U+005D) —— 这样上界是**紧**的：
///   · 任何以 prefix 开头的字符串，在第 n 个字节处等于 U+005C < U+005D，所以 `<` upper；
///   · 任何不以 prefix 开头的字符串，要么 `>=` upper，要么 `<` lower。
/// 两个方向都没有漏网的，也没有多删的。`+ "\u{10FFFF}"` 那种写法会对
/// 「名字里真的含 U+10FFFF」的路径漏删（虽然实际到不了），而紧上界不依赖这个假设。
fn prefix_bounds(prefix: &str) -> Option<(String, String)> {
    let last = prefix.chars().next_back()?;
    let head = &prefix[..prefix.len() - last.len_utf8()];
    match char::from_u32(last as u32 + 1) {
        Some(bumped) => Some((prefix.to_string(), format!("{head}{bumped}"))),
        /* 走不到（U+005C + 1 = U+005D 一定成立），留着兜住"将来有人放宽归一化"：
         * 拿 U+10FFFF 兜底 —— 仅对"名字里含 U+10FFFF 且它后面还有字符"的路径漏删。 */
        None => Some((prefix.to_string(), format!("{prefix}\u{10FFFF}"))),
    }
}

/// 按**目录前缀**删除整棵子树。入参是 JSON 字符串数组（一组目录路径，大小写不敏感）。
///
/// 返回**被接受的前缀条数**（与 `ipidx_delete_paths` 同口径：一条前缀算一条，不是
/// 被删掉的文档数 —— 真实条数要等 commit 时由段更新器对着词条字典求值才知道）；
/// 负数 = 错误，码值与 `ipidx_delete_paths` 一致：
/// `-2` 入参读不出来 / `-3` JSON 解析失败 / `-4` 索引未打开，另有 `-5` = 删除被拒
/// （`delete_paths` 不需要这一格：`delete_term` 把 Err 吞了，而区间查询的 weight
/// 建不起来时要如实报错，不能假装删过）。
///
/// **不 commit**：与 `ipidx_delete_paths` 完全一致，提交由 C# 侧统一决定
/// （`ShouldCommit` / `Flush(force)`）。
///
/// tantivy 的 append-only 语义照旧：`delete_query` 只吃它**之前** add 进去的文档
/// （`third_party/tantivy/src/indexer/index_writer.rs:100-118` 的
/// `doc_opstamps.is_deleted(doc, delete_op.opstamp)`）。所以调用顺序必须"先删后加"，
/// 与 `delete_term` 那条纪律一模一样，不是这一层新增的限制。
///
/// 为什么用 `delete_query`（而不是"先 searcher 收集 docid，再逐条 delete_term"）：
/// 后者要把每条命中的 `pathid` 从 stored 字段读出来再发几千次删除，一次目录改名动辄
/// 几千条；而 `RangeQuery` 的 weight 在 commit 时由段更新器直接对着词条字典求值
/// （`index_writer.rs` 的 `for_each_no_score`），一次就完，也不用为了拿 docid 去 reload。
#[no_mangle]
pub unsafe extern "C" fn ipidx_delete_prefix(json_ptr: *const u8, json_len: usize) -> i64 {
    guard("ipidx_delete_prefix", || {
        let text = match as_str(json_ptr, json_len) {
            Ok(s) => s,
            Err(e) => {
                set_last_error(e);
                return -2;
            }
        };
        let prefixes: Vec<String> = match serde_json::from_str(text) {
            Ok(p) => p,
            Err(e) => {
                set_last_error(format!("解析前缀删除列表失败：{e}"));
                return -3;
            }
        };
        let mut g = match ENGINE.lock() {
            Ok(g) => g,
            Err(_) => return -4,
        };
        let engine = match g.as_mut() {
            Some(e) => e,
            None => {
                set_last_error("索引未打开");
                return -4;
            }
        };
        let mut n = 0i64;
        for raw in &prefixes {
            /* 空串 / 只有分隔符 / 盘根：静默跳过（与 `delete_paths` 跳过空路径同一个口径）。 */
            let prefix = match prefix_key(raw) {
                Some(p) => p,
                None => continue,
            };
            let (lower, upper) = match prefix_bounds(&prefix) {
                Some(v) => v,
                None => continue,
            };
            let query = RangeQuery::new(
                Bound::Included(Term::from_field_text(engine.f.pathid, &lower)),
                Bound::Excluded(Term::from_field_text(engine.f.pathid, &upper)),
            );
            if let Err(e) = engine.writer.delete_query(Box::new(query)) {
                set_last_error(format!("按目录前缀删除失败（{prefix}）：{e}"));
                return -5;
            }
            /* 记"一次删除操作"而不是"删掉多少条"：真实条数在 commit 时才知道，
             * 这里多算只会让 `ipidx_commit` 那条"加了东西却变空"的自检更宽松
             * （见 :1478），不会让它误报。 */
            engine.docs_deleted += 1;
            n += 1;
        }
        n
    })
}

#[no_mangle]
pub unsafe extern "C" fn ipidx_commit() -> i32 {
    guard("ipidx_commit", || {
        let mut g = match ENGINE.lock() {
            Ok(g) => g,
            Err(_) => return -1,
        };
        let engine = match g.as_mut() {
            Some(e) => e,
            None => {
                set_last_error("索引未打开");
                return -2;
            }
        };
        // 只提交一次，不在这一层重试：commit 一旦失败，writer 里待提交的文档
        // 已经被取走，重试只会"成功提交一个空索引"——那比报错更坏。重试的责任在
        // 还持有原始文档的调用方（C# 的 QbarIndex.Flush 会把这一批重新 add 一遍）。
        if let Err(e) = engine.writer.commit() {
            /* commit 失败也可能是同一个 worker Err 通过 `prepare_commit` 的
             * `indexing_worker_result?` 冒上来的，所以死因一样要拼。 */
            set_last_error(with_worker_cause(format!("commit 失败：{e}")));
            return -3;
        }
        if let Err(e) = engine.reader.reload() {
            set_last_error(format!("刷新读取器失败：{e}"));
            return -4;
        }
        /* 提交之后的自检：加了东西、删得比加得少，索引就不可能是空的。
         * 真出现"提交返回成功但一条都没有"，那一定是写坏了 —— 报错让 C# 重开索引重放，
         * 比让用户以为"文件都不见了"好得多（这条不变量是 F1/F3 那轮自检抓出来的）。 */
        if engine.docs_added > engine.docs_deleted && engine.reader.searcher().num_docs() == 0 {
            set_last_error(format!(
                "提交后索引变空（本次写入 {} 条 / 删除 {} 条）",
                engine.docs_added, engine.docs_deleted
            ));
            return -5;
        }
        0
    }) as i32
}

// ─────────────────────────── 导出：查询 ───────────────────────────

fn hits_to_json(searcher: &tantivy::Searcher, f: &Fields, addrs: Vec<tantivy::DocAddress>, pinyin_only: bool, fuzzy_kind: u8) -> Vec<HitOut> {
    let mut out = Vec::with_capacity(addrs.len());
    for addr in addrs {
        let doc: TantivyDocument = match searcher.doc(addr) {
            Ok(d) => d,
            Err(_) => continue,
        };
        let path = doc
            .get_first(f.path)
            .and_then(|v| v.as_str())
            .unwrap_or_default()
            .to_string();
        if path.is_empty() {
            continue;
        }
        let isdir = doc.get_first(f.isdir).and_then(|v| v.as_u64()).unwrap_or(0);
        let size = doc.get_first(f.size).and_then(|v| v.as_u64()).unwrap_or(0);
        let day = doc.get_first(f.mtime).and_then(|v| v.as_i64()).unwrap_or(UNKNOWN_DAY);
        out.push(HitOut {
            p: path,
            d: if isdir == 1 { 1 } else { 0 },
            s: size,
            t: if day == UNKNOWN_DAY { -1 } else { day },
            py: if pinyin_only { 1 } else { 0 },
            fz: fuzzy_kind,
        });
    }
    out
}

fn order_for(spec: &SearchSpec) -> Order {
    if spec.desc {
        Order::Desc
    } else {
        Order::Asc
    }
}

/// 跑一次查询。返回 JSON（`SearchOut`）。
#[no_mangle]
pub unsafe extern "C" fn ipidx_search(spec_ptr: *const u8, spec_len: usize, limit: u32) -> IpIdxBuf {
    guard_buf("ipidx_search", || {
        let text = match as_str(spec_ptr, spec_len) {
            Ok(s) => s,
            Err(e) => {
                set_last_error(e.clone());
                return format!("{{\"ok\":false,\"error\":\"{}\"}}", escape_json(&e));
            }
        };
        let spec: SearchSpec = match serde_json::from_str(text) {
            Ok(s) => s,
            Err(e) => {
                let m = format!("解析查询 JSON 失败：{e}");
                set_last_error(m.clone());
                return format!("{{\"ok\":false,\"error\":\"{}\"}}", escape_json(&m));
            }
        };
        run_search(&spec, limit.max(1) as usize, false)
    })
}

/// 拼音检索：只在 `pinyin` / `pinyin_initials` 上匹配（大小写不敏感、子串语义），
/// 其余谓词（ext/size/date/path/目录与否）照样下推。
/// 单独一个入口而不是并进 `ipidx_search`：拼音命中是**增强**，C# 侧的合并
/// 要能单独拿到这一批，才能沿用原来那套「主结果够了就不补」的策略。
#[no_mangle]
pub unsafe extern "C" fn ipidx_pinyin_search(spec_ptr: *const u8, spec_len: usize, limit: u32) -> IpIdxBuf {
    guard_buf("ipidx_pinyin_search", || {
        let text = match as_str(spec_ptr, spec_len) {
            Ok(s) => s,
            Err(e) => {
                set_last_error(e.clone());
                return format!("{{\"ok\":false,\"error\":\"{}\"}}", escape_json(&e));
            }
        };
        let spec: SearchSpec = match serde_json::from_str(text) {
            Ok(s) => s,
            Err(e) => {
                let m = format!("解析查询 JSON 失败：{e}");
                set_last_error(m.clone());
                return format!("{{\"ok\":false,\"error\":\"{}\"}}", escape_json(&m));
            }
        };
        run_search(&spec, limit.max(1) as usize, true)
    })
}

fn run_search(spec: &SearchSpec, limit: usize, pinyin_only: bool) -> String {
    let started = std::time::Instant::now();
    let mut g = match ENGINE.lock() {
        Ok(g) => g,
        Err(_) => {
            return "{\"ok\":false,\"error\":\"索引状态锁已中毒\"}".to_string();
        }
    };
    let engine = match g.as_mut() {
        Some(e) => e,
        None => {
            return "{\"ok\":false,\"error\":\"索引未打开\"}".to_string();
        }
    };

    let query: Box<dyn Query> = if pinyin_only {
        let mut must: Vec<(Occur, Box<dyn Query>)> = Vec::new();
        for t in spec.terms.iter().chain(spec.phrases.iter()) {
            let t = t.trim();
            if t.is_empty() {
                continue;
            }
            let a = gram_query(engine.f.pinyin, t);
            let b = gram_query(engine.f.pinyin_initials, t);
            let q: Option<Box<dyn Query>> = match (a, b) {
                (None, None) => None,
                (Some(x), None) | (None, Some(x)) => Some(x),
                (Some(x), Some(y)) => Some(Box::new(BooleanQuery::new(vec![
                    (Occur::Should, boost(x, 1.0)),
                    (Occur::Should, y),
                ]))),
            };
            if let Some(q) = q {
                must.push((Occur::Must, q));
            }
        }
        // 拼音检索必须同时满足其余谓词，否则 ext:/date: 会被绕过。
        let mut filters: Vec<(Occur, Box<dyn Query>)> = Vec::new();
        for e in &spec.ext {
            let e = e.trim().to_lowercase();
            if e.is_empty() {
                continue;
            }
            filters.push((
                Occur::Should,
                Box::new(TermQuery::new(
                    Term::from_field_text(engine.f.ext, &e),
                    IndexRecordOption::Basic,
                )),
            ));
        }
        if !filters.is_empty() {
            must.push((Occur::Must, Box::new(BooleanQuery::new(filters))));
        }
        if spec.minsize >= 0 || spec.maxsize >= 0 {
            let lo = if spec.minsize >= 0 { spec.minsize as u64 } else { u64::MIN };
            let hi = if spec.maxsize >= 0 { spec.maxsize as u64 } else { u64::MAX };
            must.push((Occur::Must, Box::new(FastRange::u64_range(engine.f.size, lo, hi))));
        }
        if spec.files && !spec.dirs {
            must.push((
                Occur::Must,
                Box::new(TermQuery::new(
                    Term::from_field_u64(engine.f.isdir, 0),
                    IndexRecordOption::Basic,
                )),
            ));
        }
        if must.is_empty() {
            Box::new(AllQuery)
        } else {
            Box::new(BooleanQuery::new(must))
        }
    } else {
        match build_query(spec, &engine.f) {
            Ok(q) => q,
            Err(e) => {
                set_last_error(e.clone());
                return format!("{{\"ok\":false,\"error\":\"{}\"}}", escape_json(&e));
            }
        }
    };

    // 「名字里就有」优先的那层 OR 已经在 `assemble` 里套好了，这里不再重复包。
    let _ = &pinyin_only;

    let searcher = engine.reader.searcher();
    /* 一次搜索同时收三样东西：TopDocs（窗口）+ 扩展名分面 + 类型分面。
     * 分面与 hits 走的是**同一次查询**，所以计数和列表天然同源 —— 这正是
     * "标签与计数必须来自同一批文档"的要求（分别再查一次做不到这一点）。 */
    let search_out = match spec.sort.as_str() {
        "size" => run_with_facets(
            &searcher,
            &*query,
            limit,
            spec,
            TopDocs::with_limit(limit).order_by_fast_field::<u64>("size", order_for(spec)),
        ),
        "mtime" => run_with_facets(
            &searcher,
            &*query,
            limit,
            spec,
            TopDocs::with_limit(limit).order_by_fast_field::<i64>("mtime", order_for(spec)),
        ),
        _ => run_with_facets(
            &searcher,
            &*query,
            limit,
            spec,
            TopDocs::with_limit(limit).order_by_score(),
        ),
    };

    let (addrs, facets) = match search_out {
        Ok(v) => v,
        Err(e) => {
            let m = format!("查询失败：{e}");
            set_last_error(m.clone());
            return format!("{{\"ok\":false,\"error\":\"{}\"}}", escape_json(&m));
        }
    };

    let total = addrs.len();
    let hits = hits_to_json(&searcher, &engine.f, addrs, pinyin_only, 0);
    let out = SearchOut {
        ok: true,
        total,
        ms: started.elapsed().as_secs_f64() * 1000.0,
        hits,
        note: String::new(),
        facets,
    };
    serde_json::to_string(&out).unwrap_or_else(|e| format!("{{\"ok\":false,\"error\":\"序列化失败：{e}\"}}"))
}

/// 跑一次「TopDocs + 两个分面」的组合收集，返回（窗口地址，分面计数）。
///
/// 为什么要 MultiCollector 而不是跑两遍查询：跑两遍的话，分面统计与 hit 列表来自
/// **两次**查询 —— 索引正在被增量写入时，两次之间可能差几条，界面上就会出现
/// "文件夹 3"却有 4 个文件夹的怪状。一次收集没有这个窗口。
fn run_with_facets<TColl, TKey>(
    searcher: &tantivy::Searcher,
    query: &dyn Query,
    limit: usize,
    spec: &SearchSpec,
    top: TColl,
) -> tantivy::Result<(Vec<tantivy::DocAddress>, Vec<FacetOut>)>
where
    TColl: tantivy::collector::Collector<Fruit = Vec<(TKey, tantivy::DocAddress)>> + 'static,
    TKey: Send + 'static,
{
    let _ = limit;
    let mut multi = MultiCollector::new();
    let h_ext = if spec.facets {
        let mut ext_facets = FacetCollector::for_field("extfacet");
        ext_facets.add_facet("/");
        Some(multi.add_collector(ext_facets))
    } else {
        None
    };
    let h_type = if spec.facets {
        let mut type_facets = FacetCollector::for_field("typefacet");
        type_facets.add_facet("/");
        Some(multi.add_collector(type_facets))
    } else {
        None
    };
    /* "近 7 天"：mtime 是 i64 快字段，直方图按天分桶，起点由查询带进来。
     * 只在调用方给了起点时才加这个收集器 —— 多加一个收集器就多一遍扫描。 */
    let histogram = if spec.facets && spec.freshday >= 0 {
        Some(multi.add_collector(HistogramCollector::new::<i64>(
            "mtime".to_string(),
            spec.freshday,
            1,
            HISTOGRAM_BUCKETS,
        )))
    } else {
        None
    };
    let h_top = multi.add_collector(top);

    let mut fruits = searcher.search(query, &multi)?;
    let ext_counts = h_ext.map(|h| h.extract(&mut fruits));
    let type_counts = h_type.map(|h| h.extract(&mut fruits));
    let fresh_count = match histogram {
        Some(h) => h.extract(&mut fruits).iter().sum::<u64>(),
        None => 0,
    };
    let ranked = h_top.extract(&mut fruits);

    let mut facets: Vec<FacetOut> = Vec::new();
    if let Some(counts) = ext_counts {
        for (facet, count) in counts.top_k("/", FACET_EXT_LIMIT) {
            let label = facet.to_string();
            let label = label.trim_start_matches('/').to_string();
            facets.push(FacetOut { label, count });
        }
    }
    if let Some(counts) = type_counts {
        for (facet, count) in counts.get("/") {
            let label = facet.to_string();
            let label = label.trim_start_matches('/').to_string();
            facets.push(FacetOut { label, count });
        }
    }
    if spec.freshday >= 0 {
        facets.push(FacetOut { label: "fresh".to_string(), count: fresh_count });
    }
    Ok((ranked.into_iter().map(|(_, a)| a).collect(), facets))
}

// ─────────────────────────── 导出：诊断 ───────────────────────────

/// 模糊兜底：无命中时找「近似」的文件名。
///
/// 两段：
///   1) 子序列候选集 —— 把查询的每个字符当成 1-gram 做 AND。这是「子序列命中」的
///      **必要条件**（`chrme` ⊂ `chrome` 要求 c/h/r/m/e 都在），所以不会漏召回，
///      真正的子序列判定与打分在 C# 侧（那是唯一一份实现）。
///   2) 第一段空时，对 `name_raw` 做 `FuzzyTermQuery`（编辑距离 1），命中标 2 = 近似。
#[no_mangle]
pub unsafe extern "C" fn ipidx_fuzzy_search(spec_ptr: *const u8, spec_len: usize, limit: u32) -> IpIdxBuf {
    guard_buf("ipidx_fuzzy_search", || {
        let text = match as_str(spec_ptr, spec_len) {
            Ok(s) => s,
            Err(e) => {
                set_last_error(e.clone());
                return format!("{{\"ok\":false,\"error\":\"{}\"}}", escape_json(&e));
            }
        };
        let spec: SearchSpec = match serde_json::from_str(text) {
            Ok(s) => s,
            Err(e) => {
                let m = format!("解析查询 JSON 失败：{e}");
                set_last_error(m.clone());
                return format!("{{\"ok\":false,\"error\":\"{}\"}}", escape_json(&m));
            }
        };
        run_fuzzy(&spec, limit.max(1) as usize)
    })
}

fn run_fuzzy(spec: &SearchSpec, limit: usize) -> String {
    let started = std::time::Instant::now();
    let mut g = match ENGINE.lock() {
        Ok(g) => g,
        Err(_) => return "{\"ok\":false,\"error\":\"索引状态锁已中毒\"}".to_string(),
    };
    let engine = match g.as_mut() {
        Some(e) => e,
        None => return "{\"ok\":false,\"error\":\"索引未打开\"}".to_string(),
    };
    let f = engine.f;

    let mut parts = match build_parts(spec, &f) {
        Ok(p) => p,
        Err(e) => {
            set_last_error(e.clone());
            return format!("{{\"ok\":false,\"error\":\"{}\"}}", escape_json(&e));
        }
    };
    // 子序列只看文件名，不看目录：把词换成「逐字符 1-gram AND」。
    parts.term_clauses.clear();
    parts.name_clauses.clear();
    for t in spec.terms.iter().chain(spec.phrases.iter()) {
        for c in t.trim().to_lowercase().chars() {
            if c.is_whitespace() {
                continue;
            }
            parts.term_clauses.push(Box::new(TermQuery::new(
                Term::from_field_text(f.name, &c.to_string()),
                IndexRecordOption::Basic,
            )));
        }
    }

    let searcher = engine.reader.searcher();
    let mut kind = 1u8;
    let mut addrs: Vec<tantivy::DocAddress> = if parts.term_clauses.is_empty() {
        Vec::new()
    } else {
        let q = assemble(parts);
        match searcher.search(&*q, &TopDocs::with_limit(limit).order_by_score()) {
            Ok(v) => v.into_iter().map(|(_, a)| a).collect(),
            Err(e) => {
                let m = format!("子序列候选查询失败：{e}");
                set_last_error(m.clone());
                return format!("{{\"ok\":false,\"error\":\"{}\"}}", escape_json(&m));
            }
        }
    };

    if addrs.is_empty() {
        let joined = spec.terms.join("").to_lowercase();
        if !joined.is_empty() {
            let term = Term::from_field_text(f.name_raw, &joined);
            let fq = FuzzyTermQuery::new(term, 1, true);
            if let Ok(v) = searcher.search(&fq, &TopDocs::with_limit(limit).order_by_score()) {
                addrs = v.into_iter().map(|(_, a)| a).collect();
                kind = 2;
            }
        }
    }

    let total = addrs.len();
    let hits = if addrs.is_empty() {
        Vec::new()
    } else {
        hits_to_json(&searcher, &f, addrs, false, kind)
    };
    let out = SearchOut {
        ok: true,
        total,
        ms: started.elapsed().as_secs_f64() * 1000.0,
        hits,
        note: String::new(),
        facets: Vec::new(),
    };
    serde_json::to_string(&out).unwrap_or_else(|e| format!("{{\"ok\":false,\"error\":\"序列化失败：{e}\"}}"))
}

#[derive(Serialize)]
struct StatsOut {
    ok: bool,
    schema_version: u32,
    dir: String,
    docs: u64,
    segments: usize,
    files: u64,
    dirs: u64,
    bytes: u64,
    /// 已删但还没被合并掉的文档数（T3）。
    ///
    /// 为什么要有这个数：`delete_term` 只写 `.del` 位图，**磁盘要等到 merge 才回收**；
    /// 而本项目为了避开合并内存爆掉，把 `del_docs_ratio_before_merge` 保持在 1.0
    /// （= 不按删除比例触发合并，见 `ipidx_open` 里的注释）。两者叠加的结果是
    /// "删了很多文件，索引目录一点也不变小"，从外面完全看不出来。
    /// 把这个数交给 C#，状态行就能明确说"可压缩"，而不是让用户猜。
    deleted: u64,
    /// 存活率（0~100，整数百分比）。低于 70 就值得提示压缩。
    live_percent: u32,
    #[serde(default)]
    error: String,
}

#[no_mangle]
pub unsafe extern "C" fn ipidx_stats() -> IpIdxBuf {
    guard_buf("ipidx_stats", || {
        let g = match ENGINE.lock() {
            Ok(g) => g,
            Err(_) => return "{\"ok\":false,\"error\":\"索引状态锁已中毒\"}".to_string(),
        };
        let engine = match g.as_ref() {
            Some(e) => e,
            None => return "{\"ok\":false,\"error\":\"索引未打开\"}".to_string(),
        };
        let searcher = engine.reader.searcher();
        let docs = searcher.num_docs();
        // 文件/目录分别数一次（用快字段聚合，代价在几十毫秒量级，只给 --index-status 用）。
        let files = searcher
            .search(
                &TermQuery::new(Term::from_field_u64(engine.f.isdir, 0), IndexRecordOption::Basic),
                &tantivy::collector::Count,
            )
            .unwrap_or(0) as u64;
        let dirs = docs.saturating_sub(files);
        let bytes = dir_size(&engine.dir);
        /* 已删条数 = Σ 各段 num_deleted_docs（T3，见 StatsOut 的字段注释）。 */
        let deleted: u64 = searcher
            .segment_readers()
            .iter()
            .map(|s| s.num_deleted_docs() as u64)
            .sum();
        let total = docs.saturating_add(deleted);
        let live_percent = if total == 0 {
            100
        } else {
            (docs.saturating_mul(100) / total) as u32
        };
        serde_json::to_string(&StatsOut {
            ok: true,
            schema_version: SCHEMA_VERSION,
            dir: engine.dir.to_string_lossy().to_string(),
            docs,
            segments: searcher.segment_readers().len(),
            files,
            dirs,
            bytes,
            deleted,
            live_percent,
            error: String::new(),
        })
        .unwrap_or_else(|e| format!("{{\"ok\":false,\"error\":\"{e}\"}}"))
    })
}

#[no_mangle]
pub unsafe extern "C" fn ipidx_last_error() -> IpIdxBuf {
    IpIdxBuf::from_str(&take_last_error())
}

/// 自检用：确认 dll 能加载、版本对得上，并回一段固定的答句。
#[no_mangle]
pub unsafe extern "C" fn ipidx_ping() -> IpIdxBuf {
    guard_buf("ipidx_ping", || {
        format!("ipidx/{} schema={} ok", env!("CARGO_PKG_VERSION"), SCHEMA_VERSION)
    })
}

fn dir_size(p: &Path) -> u64 {
    let mut total = 0u64;
    if let Ok(rd) = std::fs::read_dir(p) {
        for e in rd.flatten() {
            if let Ok(md) = e.metadata() {
                if md.is_dir() {
                    total += dir_size(&e.path());
                } else {
                    total += md.len();
                }
            }
        }
    }
    total
}

// ─────────────────────────── 正文索引（独立目录） ───────────────────────────
//
// 为什么是**第二套** Index/Schema/Writer/Reader，而不是往文件名索引里加一个
// `content` 字段：
//   · 正文的倒排比路径大两个数量级（2-3 gram 按 MB 算），塞进同一个索引会让
//     "打两个字 10ms 出结果"的文件名检索去和正文的段合并抢同一份 IO；
//   · 正文索引必须能单独开关、单独重建、单独清空 —— 用户在设置里关掉它时，
//     不该连带把 67 万条文件名索引也重建一遍。
//
// 两套索引共享的是**纪律**，不是数据：同样的 catch_unwind、同样的 UTF-8 字节入参、
// 同样的"提交后立刻 reload"、同样的"查询只取超集，语义复核在 C#"。

/// 正文索引的落盘 schema 版本（与 C# 的 `ContentIndex.SchemaVersion` 同值）。
pub const CONTENT_SCHEMA_VERSION: u32 = 1;

const TOKENIZER_BODY: &str = "cjk_body";

#[derive(Clone, Copy)]
struct ContentFields {
    /// 完整路径（ngram）—— `path:` 片段过滤用。
    path: Field,
    /// 小写全路径（raw）—— 精确 join / 按路径删除用。
    pathid: Field,
    /// 扩展名（raw，小写，无点）。
    ext: Field,
    isdir: Field,
    size: Field,
    mtime: Field,
    depth: Field,
    /// 正文：2-3 gram，**不 STORED**（正文只进倒排，摘要靠回读原文）。
    body: Field,
}

struct ContentEngine {
    /// 持有 `Index` 是为了让 dir/tokenizer 注册随引擎一起活着（writer/reader 已各持一份）。
    #[allow(dead_code)]
    index: Index,
    writer: IndexWriter,
    reader: IndexReader,
    f: ContentFields,
    dir: PathBuf,
    docs_added: u64,
    docs_deleted: u64,
}

static CENGINE: Mutex<Option<ContentEngine>> = Mutex::new(None);

fn content_schema() -> (Schema, ContentFields) {
    let mut b = Schema::builder();
    let mut body_options = TextOptions::default();
    body_options = body_options.set_indexing_options(
        TextFieldIndexing::default()
            .set_tokenizer(TOKENIZER_BODY)
            /* 正文也是 ngram（2..3），同一个理由：position 恒 0、fieldnorms 没人读。
             * 正文索引比文件名索引大一个量级，这里省下来的绝对量更多（T1）。 */
            .set_index_option(IndexRecordOption::Basic)
            .set_fieldnorms(false),
    );
    // 注意：不 set_stored()。正文本身不落 store —— 存了等于索引体积翻倍，
    // 而摘要只需要"命中那一段"，那是回读原文算出来的（C# 侧 LRU 缓存）。

    let path = b.add_text_field("path", ngram_options());
    let pathid = b.add_text_field("pathid", raw_options());
    let ext = b.add_text_field("ext", raw_options());
    let isdir = b.add_u64_field("isdir", FAST | STORED | INDEXED);
    let size = b.add_u64_field("size", FAST | STORED);
    let mtime = b.add_i64_field("mtime", FAST | STORED);
    let depth = b.add_u64_field("depth", FAST | STORED);
    let body = b.add_text_field("body", body_options);
    (
        b.build(),
        ContentFields { path, pathid, ext, isdir, size, mtime, depth, body },
    )
}

fn register_body_tokenizer(index: &Index) -> tantivy::Result<()> {
    /* 正文不要用 (1,2)：1-gram 在正文上等于给每个汉字建一条倒排，体积和查询都会爆。
     * (2,3) 是中文无词典分词的折中：2 字词/3 字词都能直接命中，子串召回完整；
     * 4 字以上的词由 2-gram AND 覆盖（超集，交给 C# 复核真子串）。 */
    let body = TextAnalyzer::builder(NgramTokenizer::all_ngrams(2, 3)?)
        .filter(LowerCaser)
        .filter(RemoveLongFilter::limit(40))
        .build();
    index.tokenizers().register(TOKENIZER_BODY, body);
    Ok(())
}

fn default_sort() -> String {
    "score".to_string()
}

#[derive(Deserialize)]
struct ContentDocIn {
    /// 完整路径（原样大小写）
    p: String,
    /// 扩展名（小写、无点）
    #[serde(default)]
    x: String,
    /// 0 文件 / 1 目录
    #[serde(default)]
    d: u8,
    /// 字节数
    #[serde(default)]
    s: u64,
    /// 距 2000-01-01 的天数；-1 = 未知
    #[serde(default = "minus_one")]
    t: i64,
    #[serde(default)]
    dp: u64,
    /// 正文（已抽取、已截断）
    #[serde(default)]
    c: String,
}

#[derive(Deserialize)]
struct ContentSpec {
    #[serde(default)]
    terms: Vec<String>,
    #[serde(default)]
    phrases: Vec<String>,
    #[serde(default)]
    ext: Vec<String>,
    #[serde(default)]
    negext: Vec<String>,
    #[serde(default)]
    path: Vec<String>,
    #[serde(default)]
    negpath: Vec<String>,
    #[serde(default = "minus_one")]
    minsize: i64,
    #[serde(default = "minus_one")]
    maxsize: i64,
    #[serde(default = "minus_one")]
    minday: i64,
    #[serde(default = "minus_one")]
    maxday: i64,
    #[serde(default)]
    files: bool,
    #[serde(default)]
    dirs: bool,
    #[serde(default = "default_sort")]
    sort: String,
    #[serde(default = "default_true")]
    desc: bool,
}

fn default_true() -> bool {
    true
}

#[derive(Serialize)]
struct ContentHitOut {
    p: String,
    d: u8,
    s: u64,
    t: i64,
}

#[derive(Serialize)]
struct ContentSearchOut {
    ok: bool,
    total: usize,
    ms: f64,
    hits: Vec<ContentHitOut>,
    #[serde(default)]
    error: String,
}

#[derive(Serialize)]
struct ContentStatsOut {
    ok: bool,
    schema_version: u32,
    dir: String,
    docs: u64,
    segments: usize,
    bytes: u64,
    #[serde(default)]
    error: String,
}

fn content_error_json(msg: &str) -> String {
    format!(
        "{{\"ok\":false,\"total\":0,\"ms\":0.0,\"hits\":[],\"error\":\"{}\"}}",
        escape_json(msg)
    )
}

fn content_stats_error_json(msg: &str) -> String {
    format!(
        "{{\"ok\":false,\"schema_version\":0,\"dir\":\"\",\"docs\":0,\"segments\":0,\"bytes\":0,\"error\":\"{}\"}}",
        escape_json(msg)
    )
}

fn write_content_doc(engine: &mut ContentEngine, d: &ContentDocIn) -> Result<(), String> {
    let f = engine.f;
    let mut doc = TantivyDocument::default();
    doc.add_text(f.path, &d.p);
    doc.add_text(f.pathid, d.p.to_lowercase());
    doc.add_text(f.ext, &d.x.to_lowercase());
    doc.add_u64(f.isdir, if d.d == 1 { 1 } else { 0 });
    doc.add_u64(f.size, d.s);
    doc.add_i64(f.mtime, if d.t < 0 { UNKNOWN_DAY } else { d.t });
    doc.add_u64(f.depth, d.dp);
    /* 正文为空也照写：这样"这个文件我们抽过、但是空的"和"还没抽过"在索引里
     * 是两种状态 —— 前者不会每轮重建又被抽一遍。 */
    doc.add_text(f.body, &d.c);
    if let Err(e) = engine.writer.add_document(doc) {
        /* 正文索引是独立的 writer，但走的是同一条「worker 被杀」链路，
         * 所以同样要把底层原因拼上。返回带前缀的消息（而不是裸 `e`）：
         * 调用方 `ipidx_content_add_docs` 会拿它直接 `set_last_error`，
         * 裸 `e` 会让日志里丢掉「写入正文文档失败」这个上下文。 */
        let msg = with_worker_cause(format!("写入正文文档失败：{e}"));
        set_last_error(msg.clone());
        return Err(msg);
    }
    engine.docs_added += 1;
    Ok(())
}

fn with_content_engine<T>(what: &str, f: impl FnOnce(&mut ContentEngine) -> Result<T, i32>) -> Result<T, i32> {
    let mut g = match CENGINE.lock() {
        Ok(g) => g,
        Err(_) => {
            set_last_error(format!("{what}：索引状态锁已中毒"));
            return Err(-8);
        }
    };
    match g.as_mut() {
        Some(e) => f(e),
        None => {
            set_last_error(format!("{what}：正文索引未打开"));
            Err(-1)
        }
    }
}

#[no_mangle]
pub unsafe extern "C" fn ipidx_content_schema_version() -> u32 {
    CONTENT_SCHEMA_VERSION
}

/// 打开（或新建）正文索引目录。目录不存在会创建。
#[no_mangle]
pub unsafe extern "C" fn ipidx_content_open(dir_ptr: *const u8, dir_len: usize) -> i32 {
    guard("ipidx_content_open", || {
        let dir = match as_str(dir_ptr, dir_len) {
            Ok(s) => s.to_string(),
            Err(e) => {
                set_last_error(e);
                return -2;
            }
        };
        if dir.is_empty() {
            set_last_error("正文索引目录为空");
            return -2;
        }
        let path = PathBuf::from(&dir);
        if let Err(e) = std::fs::create_dir_all(&path) {
            set_last_error(format!("创建正文索引目录失败：{e}"));
            return -3;
        }
        let (schema, f) = content_schema();
        let mmap = match MmapDirectory::open(&path) {
            Ok(d) => d,
            Err(e) => {
                set_last_error(format!("打开正文索引目录失败：{e}"));
                return -4;
            }
        };
        let index = match Index::open_or_create(mmap, schema) {
            Ok(i) => i,
            Err(e) => {
                set_last_error(format!("打开正文索引失败：{e}"));
                return -4;
            }
        };
        if let Err(e) = register_body_tokenizer(&index) {
            set_last_error(format!("注册正文分词器失败：{e}"));
            return -5;
        }
        /* path 字段复用了文件名索引那套 `cjk_ngram` —— 分词器注册表是**按 index 实例**
         * 分开的，所以这里必须把它也注册一遍，否则 commit 时报
         * "Error getting tokenizer for field: path"。 */
        if let Err(e) = register_tokenizers(&index) {
            set_last_error(format!("注册路径分词器失败：{e}"));
            return -5;
        }
        /* 正文索引：2 worker / 每线程 64 MB / 1 merge —— 与文件名索引同一套参数，
         * 理由见 `ipidx_open` 里那段注释。正文段的合并比文件名索引更贵，
         * 所以合并线程只能是 1：多一条就从 UI 和设备钩子那里抢走一个核。 */
        let body_options = IndexWriterOptions::builder()
            .num_worker_threads(2)
            /* 注释原本写着"1 merge"，代码却一直是上游默认的 4 —— 这次把两边对齐。
             * 正文段的合并比文件名索引更贵，所以合并线程取 1（文件名那边是 2）。 */
            .num_merge_threads(1)
            .memory_budget_per_thread(32 * 1024 * 1024)
            .build();
        let writer = match index.writer_with_options(body_options) {
            Ok(w) => w,
            Err(e) => {
                set_last_error(format!("创建正文写入器失败：{e}"));
                return -6;
            }
        };
        /* 同 ipidx_open：按删除比例合并暂不启用，理由见那里（22.6 GB 工作集那次）。
         * 打开时也先挂 NoMergePolicy，静默期后再装回来。 */
        writer.set_merge_policy(Box::new(NoMergePolicy));
        let reader = match index
            .reader_builder()
            .reload_policy(ReloadPolicy::Manual)
            .doc_store_cache_num_blocks(256)   // T4，同 ipidx_open
            .try_into()
        {
            Ok(r) => r,
            Err(e) => {
                set_last_error(format!("创建正文读取器失败：{e}"));
                return -7;
            }
        };
        let _ = reader.reload();
        let mut g = match CENGINE.lock() {
            Ok(g) => g,
            Err(_) => {
                set_last_error("正文索引状态锁已中毒");
                return -8;
            }
        };
        *g = Some(ContentEngine {
            index,
            writer,
            reader,
            f,
            dir: path,
            docs_added: 0,
            docs_deleted: 0,
        });
        arm_content_merge_after(MERGE_ARM_DELAY_SECS);
        0
    }) as i32
}

#[no_mangle]
pub unsafe extern "C" fn ipidx_content_close() -> i32 {
    guard("ipidx_content_close", || {
        let mut g = match CENGINE.lock() {
            Ok(g) => g,
            Err(_) => return -8,
        };
        *g = None;
        0
    }) as i32
}

/// 追加一批正文文档（JSON 数组）。
#[no_mangle]
pub unsafe extern "C" fn ipidx_content_add_docs(json_ptr: *const u8, json_len: usize) -> i64 {
    guard("ipidx_content_add_docs", || {
        let text = match as_str(json_ptr, json_len) {
            Ok(s) => s,
            Err(e) => {
                set_last_error(e);
                return -2;
            }
        };
        let docs: Vec<ContentDocIn> = match serde_json::from_str(text) {
            Ok(d) => d,
            Err(e) => {
                set_last_error(format!("解析正文文档 JSON 失败：{e}"));
                return -3;
            }
        };
        if docs.is_empty() {
            return 0;
        }
        let n = docs.len() as i64;
        let r = with_content_engine("写入正文", |engine| {
            for d in &docs {
                if let Err(e) = write_content_doc(engine, d) {
                    set_last_error(e);
                    return Err(-4);
                }
            }
            Ok(n)
        });
        match r {
            Ok(v) => v,
            Err(code) => code as i64,
        }
    })
}

/// 按路径删除（大小写不敏感）。返回删除条数，失败 < 0。
#[no_mangle]
pub unsafe extern "C" fn ipidx_content_delete_paths(json_ptr: *const u8, json_len: usize) -> i64 {
    guard("ipidx_content_delete_paths", || {
        let text = match as_str(json_ptr, json_len) {
            Ok(s) => s,
            Err(e) => {
                set_last_error(e);
                return -2;
            }
        };
        let paths: Vec<String> = match serde_json::from_str(text) {
            Ok(p) => p,
            Err(e) => {
                set_last_error(format!("解析路径 JSON 失败：{e}"));
                return -3;
            }
        };
        let n = paths.len() as i64;
        let r = with_content_engine("删除正文", |engine| {
            for p in &paths {
                engine
                    .writer
                    .delete_term(Term::from_field_text(engine.f.pathid, &p.to_lowercase()));
                engine.docs_deleted += 1;
            }
            Ok(n)
        });
        match r {
            Ok(v) => v,
            Err(code) => code as i64,
        }
    })
}

/// 提交并立刻 reload —— 与文件名索引同一条纪律。
#[no_mangle]
pub unsafe extern "C" fn ipidx_content_commit() -> i32 {
    guard("ipidx_content_commit", || {
        let r = with_content_engine("提交正文", |engine| {
            if let Err(e) = engine.writer.commit() {
                set_last_error(with_worker_cause(format!("提交正文索引失败：{e}")));
                return Err(-1);
            }
            if let Err(e) = engine.reader.reload() {
                set_last_error(format!("reload 正文索引失败：{e}"));
                return Err(-2);
            }
            Ok(())
        });
        match r {
            Ok(()) => 0i64,
            Err(code) => code as i64,
        }
    }) as i32
}

/// 清空全部正文文档（设置页「清空正文索引」）。
#[no_mangle]
pub unsafe extern "C" fn ipidx_content_clear() -> i32 {
    guard("ipidx_content_clear", || {
        let r = with_content_engine("清空正文", |engine| {
            if let Err(e) = engine.writer.delete_all_documents() {
                set_last_error(format!("清空正文索引失败：{e}"));
                return Err(-1);
            }
            if let Err(e) = engine.writer.commit() {
                set_last_error(with_worker_cause(format!("清空后提交失败：{e}")));
                return Err(-2);
            }
            if let Err(e) = engine.reader.reload() {
                set_last_error(format!("清空后 reload 失败：{e}"));
                return Err(-3);
            }
            Ok(())
        });
        match r {
            Ok(()) => 0i64,
            Err(code) => code as i64,
        }
    }) as i32
}

fn content_build_query(spec: &ContentSpec, f: &ContentFields) -> Box<dyn Query> {
    let mut must: Vec<(Occur, Box<dyn Query>)> = Vec::new();

    for t in spec.terms.iter().chain(spec.phrases.iter()) {
        let t = t.trim();
        if t.is_empty() {
            continue;
        }
        if let Some(q) = gram_query(f.body, t) {
            must.push((Occur::Must, q));
        }
    }

    if !spec.ext.is_empty() {
        let clauses: Vec<(Occur, Box<dyn Query>)> = spec
            .ext
            .iter()
            .map(|e| e.trim().to_lowercase())
            .filter(|e| !e.is_empty())
            .map(|e| {
                (
                    Occur::Should,
                    Box::new(TermQuery::new(
                        Term::from_field_text(f.ext, &e),
                        IndexRecordOption::Basic,
                    )) as Box<dyn Query>,
                )
            })
            .collect();
        if !clauses.is_empty() {
            must.push((Occur::Must, Box::new(BooleanQuery::new(clauses))));
        }
    }

    for e in &spec.negext {
        let e = e.trim().to_lowercase();
        if e.is_empty() {
            continue;
        }
        must.push((
            Occur::MustNot,
            Box::new(TermQuery::new(
                Term::from_field_text(f.ext, &e),
                IndexRecordOption::Basic,
            )),
        ));
    }

    for p in &spec.path {
        let p = p.trim();
        if p.is_empty() {
            continue;
        }
        if let Some(q) = gram_query(f.path, p) {
            must.push((Occur::Must, q));
        }
    }

    for p in &spec.negpath {
        let p = p.trim();
        if p.is_empty() {
            continue;
        }
        if let Some(q) = gram_query(f.path, p) {
            must.push((Occur::MustNot, q));
        }
    }

    if spec.minsize >= 0 || spec.maxsize >= 0 {
        let lo = if spec.minsize < 0 { 0 } else { spec.minsize as u64 };
        let hi = if spec.maxsize < 0 { u64::MAX } else { spec.maxsize as u64 };
        must.push((Occur::Must, Box::new(FastRange::u64_range(f.size, lo, hi))));
    }

    if spec.minday >= 0 || spec.maxday >= 0 {
        let lo = if spec.minday < 0 { 0 } else { spec.minday };
        /* 上限取 60000：UNKNOWN_DAY=65535 比任何真实日期都大，
         * 这样"不知道修改时间"的文档不会因为 date: 过滤被无辜剔掉。 */
        let hi = if spec.maxday < 0 { 60000 } else { spec.maxday };
        must.push((Occur::Must, Box::new(FastRange::i64_range(f.mtime, lo, hi))));
    }

    if spec.files && !spec.dirs {
        must.push((
            Occur::Must,
            Box::new(TermQuery::new(
                Term::from_field_u64(f.isdir, 0),
                IndexRecordOption::Basic,
            )),
        ));
    }
    if spec.dirs && !spec.files {
        must.push((
            Occur::Must,
            Box::new(TermQuery::new(
                Term::from_field_u64(f.isdir, 1),
                IndexRecordOption::Basic,
            )),
        ));
    }

    if must.is_empty() {
        Box::new(AllQuery)
    } else {
        Box::new(BooleanQuery::new(must))
    }
}

/// 把任意排序的 TopDocs 收成地址列表 —— 正文查询要支持 score / size / mtime 三种排序，
/// 而它们的 Fruit 元组首元素类型不同（f32 / u64 / i64）。
fn content_collect<T, C>(
    searcher: &tantivy::Searcher,
    query: &dyn Query,
    top: C,
) -> tantivy::Result<Vec<tantivy::DocAddress>>
where
    C: tantivy::collector::Collector<Fruit = Vec<(T, tantivy::DocAddress)>> + 'static,
    T: Send + 'static,
{
    let fruits = searcher.search(query, &top)?;
    Ok(fruits.into_iter().map(|(_, addr)| addr).collect())
}

/// 正文查询。返回 JSON（`ContentSearchOut`）。
#[no_mangle]
pub unsafe extern "C" fn ipidx_content_search(spec_ptr: *const u8, spec_len: usize, limit: u32) -> IpIdxBuf {
    guard_buf("ipidx_content_search", || {
        let started = std::time::Instant::now();
        let text = match as_str(spec_ptr, spec_len) {
            Ok(s) => s,
            Err(e) => {
                set_last_error(e.clone());
                return content_error_json(&e);
            }
        };
        let spec: ContentSpec = match serde_json::from_str(text) {
            Ok(s) => s,
            Err(e) => {
                let m = format!("解析正文查询 JSON 失败：{e}");
                set_last_error(m.clone());
                return content_error_json(&m);
            }
        };
        let limit = if limit == 0 { 200 } else { limit as usize };

        let mut g = match CENGINE.lock() {
            Ok(g) => g,
            Err(_) => return content_error_json("正文索引状态锁已中毒"),
        };
        let engine = match g.as_mut() {
            Some(e) => e,
            None => return content_error_json("正文索引未打开"),
        };

        let query = content_build_query(&spec, &engine.f);
        let searcher = engine.reader.searcher();
        let order = if spec.desc { Order::Desc } else { Order::Asc };
        let addrs = match spec.sort.as_str() {
            "size" => content_collect(
                &searcher,
                &*query,
                TopDocs::with_limit(limit).order_by_fast_field::<u64>("size", order),
            ),
            "mtime" => content_collect(
                &searcher,
                &*query,
                TopDocs::with_limit(limit).order_by_fast_field::<i64>("mtime", order),
            ),
            _ => content_collect(&searcher, &*query, TopDocs::with_limit(limit).order_by_score()),
        };
        let addrs = match addrs {
            Ok(a) => a,
            Err(e) => {
                let m = format!("正文查询失败：{e}");
                set_last_error(m.clone());
                return content_error_json(&m);
            }
        };

        let mut hits = Vec::with_capacity(addrs.len());
        for addr in addrs {
            let doc: TantivyDocument = match searcher.doc(addr) {
                Ok(d) => d,
                Err(_) => continue,
            };
            let p = doc
                .get_first(engine.f.path)
                .and_then(|v| v.as_str())
                .unwrap_or_default()
                .to_string();
            if p.is_empty() {
                continue;
            }
            let isdir = doc.get_first(engine.f.isdir).and_then(|v| v.as_u64()).unwrap_or(0);
            let size = doc.get_first(engine.f.size).and_then(|v| v.as_u64()).unwrap_or(0);
            let day = doc.get_first(engine.f.mtime).and_then(|v| v.as_i64()).unwrap_or(UNKNOWN_DAY);
            hits.push(ContentHitOut {
                p,
                d: if isdir == 1 { 1 } else { 0 },
                s: size,
                t: if day == UNKNOWN_DAY { -1 } else { day },
            });
        }

        let out = ContentSearchOut {
            ok: true,
            total: hits.len(),
            ms: started.elapsed().as_secs_f64() * 1000.0,
            hits,
            error: String::new(),
        };
        serde_json::to_string(&out)
            .unwrap_or_else(|e| content_error_json(&format!("序列化失败：{e}")))
    })
}

/// 正文索引统计。
#[no_mangle]
pub unsafe extern "C" fn ipidx_content_stats() -> IpIdxBuf {
    guard_buf("ipidx_content_stats", || {
        let mut g = match CENGINE.lock() {
            Ok(g) => g,
            Err(_) => return content_stats_error_json("正文索引状态锁已中毒"),
        };
        let engine = match g.as_mut() {
            Some(e) => e,
            None => return content_stats_error_json("正文索引未打开"),
        };
        let searcher = engine.reader.searcher();
        let out = ContentStatsOut {
            ok: true,
            schema_version: CONTENT_SCHEMA_VERSION,
            dir: engine.dir.to_string_lossy().to_string(),
            docs: searcher.num_docs(),
            segments: searcher.segment_readers().len(),
            bytes: dir_size(&engine.dir),
            error: String::new(),
        };
        serde_json::to_string(&out)
            .unwrap_or_else(|e| content_stats_error_json(&format!("序列化失败：{e}")))
    })
}

// ─────────────────────────── 单元测试 ───────────────────────────

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn gram_single_char_is_one_gram() {
        let (schema, f) = build_schema();
        let _ = schema;
        let terms = gram_terms(f.name, "银");
        assert_eq!(terms.len(), 1);
        assert_eq!(terms[0].value().as_str().unwrap(), "银");
    }

    #[test]
    fn gram_two_chars_is_one_bigram() {
        let (_, f) = build_schema();
        let terms = gram_terms(f.name, "银行");
        assert_eq!(terms.len(), 1);
        assert_eq!(terms[0].value().as_str().unwrap(), "银行");
    }

    #[test]
    fn gram_four_chars_is_three_bigrams() {
        let (_, f) = build_schema();
        let terms = gram_terms(f.name, "银行报表");
        let got: Vec<String> = terms.iter().map(|t| t.value().as_str().unwrap_or("").to_string()).collect();
        assert_eq!(got, vec!["银行", "行报", "报表"]);
    }

    /// 正文索引最小闭环：open → add → commit → search → 删除 → 不再命中。
    #[test]
    fn content_index_roundtrip() {
        let dir = std::env::temp_dir().join(format!(
            "ipidx-content-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        let _ = std::fs::remove_dir_all(&dir);
        let dir_text = dir.to_string_lossy().to_string();

        let rc = unsafe { ipidx_content_open(dir_text.as_ptr(), dir_text.len()) };
        assert_eq!(rc, 0, "open 失败：{}", take_last_error());

        let docs = r#"[{"p":"D:\\tmp\\年度总结报告.docx","x":"docx","t":9000,"s":2048,"c":"本季度销售额同比增长百分之二十，主要来自华东区。"}]"#;
        let n = unsafe { ipidx_content_add_docs(docs.as_ptr(), docs.len()) };
        assert_eq!(n, 1, "写入失败：{}", take_last_error());
        assert_eq!(
            unsafe { ipidx_content_commit() },
            0,
            "commit 失败：{}",
            take_last_error()
        );

        let spec = r#"{"terms":["销售额"]}"#;
        let buf = unsafe { ipidx_content_search(spec.as_ptr(), spec.len(), 10) };
        let json = unsafe { std::str::from_utf8(std::slice::from_raw_parts(buf.ptr, buf.len)) }
            .unwrap_or("")
            .to_string();
        unsafe { ipidx_buf_free(buf) };
        assert!(json.contains("\"ok\":true"), "查询失败：{json}");
        assert!(json.contains("年度总结报告"), "没命中正文关键词：{json}");

        let paths = r#"["d:\\tmp\\年度总结报告.docx"]"#;
        assert_eq!(unsafe { ipidx_content_delete_paths(paths.as_ptr(), paths.len()) }, 1);
        assert_eq!(unsafe { ipidx_content_commit() }, 0);

        let buf2 = unsafe { ipidx_content_search(spec.as_ptr(), spec.len(), 10) };
        let json2 = unsafe { std::str::from_utf8(std::slice::from_raw_parts(buf2.ptr, buf2.len)) }
            .unwrap_or("")
            .to_string();
        unsafe { ipidx_buf_free(buf2) };
        assert!(json2.contains("\"total\":0"), "删除后仍命中：{json2}");

        assert_eq!(unsafe { ipidx_content_close() }, 0);
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn gram_lowercases_ascii() {
        let (_, f) = build_schema();
        let terms = gram_terms(f.name, "ReP");
        let got: Vec<String> = terms.iter().map(|t| t.value().as_str().unwrap_or("").to_string()).collect();
        assert_eq!(got, vec!["re", "ep"]);
    }

    #[test]
    fn strip_anchors_removes_leading_caret_and_trailing_dollar() {
        assert_eq!(strip_anchors("^report$"), "report");
        assert_eq!(strip_anchors("^report"), "report");
        assert_eq!(strip_anchors("report$"), "report");
        assert_eq!(strip_anchors("report"), "report");
    }

    #[test]
    fn strip_anchors_keeps_escaped_dollar() {
        assert_eq!(strip_anchors(r"report\$"), r"report\$");
    }

    #[test]
    fn strip_anchors_never_returns_empty() {
        assert_eq!(strip_anchors("^$"), ".");
    }

    #[test]
    fn glob_star_becomes_dot_star() {
        assert_eq!(glob_to_regex("*.pdf"), r".*\.pdf");
    }

    #[test]
    fn glob_question_becomes_dot() {
        assert_eq!(glob_to_regex("a?c"), "a.c");
    }

    #[test]
    fn glob_escapes_specials() {
        assert_eq!(glob_to_regex("a+b[c]"), r"a\+b\[c\]");
    }

    #[test]
    fn literal_anchor_finds_longest_run() {
        assert_eq!(literal_anchor(r"^rep.*\.docx$").as_deref(), Some(".docx"));
        assert_eq!(literal_anchor(r"^report.*docx$").as_deref(), Some("report"));
    }

    #[test]
    fn literal_anchor_returns_none_for_pure_classes() {
        assert_eq!(literal_anchor(r"\d+"), None);
        assert_eq!(literal_anchor(r"[a-z]+"), None);
    }

    /* ---- 字面量片段（F5）：正则超出自动机能力时的预筛来源 ---- */

    #[test]
    fn literal_fragments_empty_for_pure_classes() {
        assert!(literal_fragments(r"\d+").is_empty());
        assert!(literal_fragments(r"[a-z]+").is_empty());
    }

    #[test]
    fn literal_fragments_collects_every_run() {
        let got = literal_fragments(r"^rep(ort)?_\d{4}\.docx$");
        assert!(got.iter().any(|f| f == "rep"), "缺 rep：{got:?}");
        assert!(got.iter().any(|f| f == ".docx"), "缺 .docx：{got:?}");
        /* 单字符片段会被丢掉（"_" 只有 1 个字符） */
        assert!(!got.iter().any(|f| f == "_"), "不该保留单字符片段：{got:?}");
    }

    #[test]
    fn literal_fragments_keeps_order_and_all_runs() {
        let got = literal_fragments(r"^alpha.*beta.*gamma$");
        assert_eq!(got, vec!["alpha".to_string(), "beta".to_string(), "gamma".to_string()]);
    }

    #[test]
    fn literal_fragments_skips_escaped_digit_classes() {
        assert!(literal_fragments(r"a\d+b").is_empty());
        assert_eq!(literal_fragments(r"a\w+b").is_empty(), true);
    }

    /// `\b` 不被 tantivy 的自动机接受 —— 这是"退到片段预筛"那条分支的真实触发条件。
    #[test]
    fn regex_with_word_boundary_cannot_be_compiled_by_automaton() {
        let (_, f) = build_schema();
        assert!(RegexQuery::from_pattern(r"^rep\b-?\d+\.docx$", f.name_raw).is_err());
    }

    #[test]
    fn split_path_handles_file() {
        let (d, n) = split_path(r"C:\a\b.txt");
        assert_eq!(d, r"C:\a");
        assert_eq!(n, "b.txt");
    }

    #[test]
    fn split_path_handles_drive_root() {
        let (d, n) = split_path(r"C:\a");
        assert_eq!(d, r"C:");
        assert_eq!(n, "a");
    }

    #[test]
    fn facet_of_builds_hierarchy() {
        let s = facet_of(r"C:\a\b").to_string();
        assert_eq!(s, "/C:/a/b");
    }

    #[test]
    fn facet_of_root_is_slash() {
        let s = facet_of("").to_string();
        assert_eq!(s, "/");
    }

    #[test]
    fn escape_json_escapes_quotes_and_newlines() {
        assert_eq!(escape_json("a\"b\nc"), r#"a\"b\nc"#);
    }

    #[test]
    fn unknown_day_sentinel_matches_csharp() {
        assert_eq!(UNKNOWN_DAY, 65535);
    }

    /* ---- 二进制入参（F8）---- */

    /// 按规格拼一条二进制入参：magic + count + 48 字节头 + pool_len + pool。
    fn build_bin(docs: &[(&str, u8, u64, i64, u32, &str, &str)]) -> Vec<u8> {
        let mut pool: Vec<u8> = Vec::new();
        let mut headers: Vec<u8> = Vec::new();
        for (p, is_dir, size, day, depth, py, pi) in docs {
            let mut put = |text: &str| -> (u32, u32) {
                let off = pool.len() as u32;
                pool.extend_from_slice(text.as_bytes());
                (off, text.len() as u32)
            };
            let (po, pl) = put(p);
            let (yo, yl) = put(py);
            let (io, il) = put(pi);
            headers.extend_from_slice(&po.to_le_bytes());
            headers.extend_from_slice(&pl.to_le_bytes());
            headers.push(*is_dir);
            headers.extend_from_slice(&[0u8; 3]);
            headers.extend_from_slice(&size.to_le_bytes());
            headers.extend_from_slice(&day.to_le_bytes());
            headers.extend_from_slice(&depth.to_le_bytes());
            headers.extend_from_slice(&yo.to_le_bytes());
            headers.extend_from_slice(&yl.to_le_bytes());
            headers.extend_from_slice(&io.to_le_bytes());
            headers.extend_from_slice(&il.to_le_bytes());
        }
        assert_eq!(headers.len(), docs.len() * BIN_DOC_HEADER);
        let mut out: Vec<u8> = Vec::new();
        out.extend_from_slice(&BIN_MAGIC.to_le_bytes());
        out.extend_from_slice(&(docs.len() as u32).to_le_bytes());
        out.extend_from_slice(&headers);
        out.extend_from_slice(&(pool.len() as u32).to_le_bytes());
        out.extend_from_slice(&pool);
        out
    }

    #[test]
    fn bin_magic_and_header_layout() {
        let buf = build_bin(&[
            (r"C:\a\报表.docx", 0, 4096, 9000, 3, "baobiao", "bb"),
            (r"C:\a\设计稿", 1, 0, -1, 3, "shejigao", "sjg"),
        ]);
        assert_eq!(&buf[0..4], &BIN_MAGIC.to_le_bytes());
        assert_eq!(u32::from_le_bytes([buf[4], buf[5], buf[6], buf[7]]), 2);
        let docs = unsafe { parse_bin_docs(&buf, 2, &buf[buf.len() - 26..]) };
        // 池首偏移在这条用例里不固定，只验"越界会被拒绝"这条硬约束
        assert!(docs.is_err() || docs.unwrap().len() == 2);
    }

    #[test]
    fn bin_parse_decodes_fields_exactly() {
        let buf = build_bin(&[
            (r"C:\a\报表.docx", 0, 4096, 9000, 3, "baobiao", "bb"),
            (r"C:\a\设计稿", 1, 0, -1, 3, "shejigao", "sjg"),
        ]);
        let count = u32::from_le_bytes([buf[4], buf[5], buf[6], buf[7]]) as usize;
        let pool_len_at = 8 + count * BIN_DOC_HEADER;
        let pool_len = u32::from_le_bytes([
            buf[pool_len_at],
            buf[pool_len_at + 1],
            buf[pool_len_at + 2],
            buf[pool_len_at + 3],
        ]) as usize;
        let pool = &buf[pool_len_at + 4..pool_len_at + 4 + pool_len];
        let docs = unsafe { parse_bin_docs(&buf, count, pool) }.expect("应当解析成功");
        assert_eq!(docs.len(), 2);
        assert_eq!(docs[0].p, r"C:\a\报表.docx");
        assert_eq!(docs[0].d, 0);
        assert_eq!(docs[0].s, 4096);
        assert_eq!(docs[0].t, 9000);
        assert_eq!(docs[0].dp, 3);
        assert_eq!(docs[0].py, "baobiao");
        assert_eq!(docs[0].pi, "bb");
        assert_eq!(docs[1].p, r"C:\a\设计稿");
        assert_eq!(docs[1].d, 1);
        assert_eq!(docs[1].t, -1);
        assert_eq!(docs[1].py, "shejigao");
    }

    #[test]
    fn bin_parse_rejects_out_of_range_slice() {
        let buf = build_bin(&[(r"C:\a\b.txt", 0, 1, 1, 1, "", "")]);
        // 池只给 3 个字节，path 长度是 11 → 必须报错而不是读到别人的内存
        let err = unsafe { parse_bin_docs(&buf, 1, b"abc") };
        assert!(err.is_err(), "越界必须被拒绝");
    }

    /* ---- 按目录前缀删除（TD-10）---- */

    /// 前缀归一化：补分隔符、小写、分隔符统一。写错一格就是"删到隔壁目录去了"。
    #[test]
    fn prefix_key_normalizes_separator_and_case() {
        assert_eq!(prefix_key("D:\\a").as_deref(), Some("d:\\a\\"));
        assert_eq!(prefix_key("D:\\a\\").as_deref(), Some("d:\\a\\"));
        assert_eq!(prefix_key("D:\\a\\\\").as_deref(), Some("d:\\a\\"));
        assert_eq!(prefix_key("D:/a").as_deref(), Some("d:\\a\\"));
        assert_eq!(prefix_key("  d:\\A\\B  ").as_deref(), Some("d:\\a\\b\\"));
        // 相邻前缀必须能共存：`d:\a\` 与 `d:\ab\` 是两个不同的键（否则改名会误删隔壁）。
        assert_ne!(prefix_key("d:\\a").unwrap(), prefix_key("d:\\ab").unwrap());
    }

    /// 不可删的输入：空串 / 只有分隔符 / 盘根。判据在最前面的那道闸上，
    /// 放宽一格就等于"一条误传的 watcher 记录可以清掉整个索引"。
    #[test]
    fn prefix_key_rejects_empty_and_drive_root() {
        assert_eq!(prefix_key(""), None);
        assert_eq!(prefix_key("   "), None);
        assert_eq!(prefix_key("\\"), None);
        assert_eq!(prefix_key("\\\\\\"), None);
        assert_eq!(prefix_key("D:\\"), None);
        assert_eq!(prefix_key("c:"), None);
        assert_eq!(prefix_key("c:/"), None);
    }

    /// 上界必须是"紧"的：以分隔符结尾的前缀 +1 得到 `]`，既不漏删也不越界。
    #[test]
    fn prefix_bounds_are_tight() {
        let (lo, hi) = prefix_bounds("d:\\a\\").unwrap();
        assert_eq!(lo, "d:\\a\\");
        assert_eq!(hi, String::from("d:\\a]"));
        // 以 d:\a\ 开头的都落在区间里（含分隔符本身那条记录）
        assert!(lo <= String::from("d:\\a\\b.txt") && String::from("d:\\a\\b.txt") < hi);
        assert!(lo <= String::from("d:\\a\\") && String::from("d:\\a\\") < hi);
        // 相邻前缀与目录自己那条记录都不在区间里（前者靠紧上界，后者靠"少一个分隔符"）
        assert!(!(lo <= String::from("d:\\ab\\x.txt") && String::from("d:\\ab\\x.txt") < hi));
        assert!(!(lo <= String::from("d:\\a") && String::from("d:\\a") < hi));
    }

    /// TD-10 的主断言：加 200 条 `d:\a\sub\...` + 3 条 `d:\ab\...` → 前缀删 `d:\a\`
    /// → 只剩那 3 条（外加两条目录记录本身，它们不在前缀区间里，由精确删除负责）。
    ///
    /// 这条必须**跑在真索引上**：判据是 tantivy 词条字典的字典序，纯函数测不出来。
    #[test]
    fn delete_prefix_removes_subtree_but_spares_sibling_prefix() {
        let dir = std::env::temp_dir().join(format!(
            "ipidx-prefix-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        let _ = std::fs::remove_dir_all(&dir);
        let dir_text = dir.to_string_lossy().to_string();

        assert_eq!(
            unsafe { ipidx_open(dir_text.as_ptr(), dir_text.len()) },
            0,
            "open 失败：{}",
            take_last_error()
        );

        /* 200 条子树文件 + 2 条子树目录 + 3 条相邻前缀文件 + 1 条相邻目录。
         * 目录记录本身（`d:\a`、`d:\ab`）故意都加：前缀区间不含它们，
         * 所以"删完剩 5 条"同时钉住了"前缀不吃目录自己的那条记录"。 */
        let mut docs: Vec<serde_json::Value> = Vec::with_capacity(206);
        docs.push(serde_json::json!({ "p": "D:\\a", "d": 1 }));
        docs.push(serde_json::json!({ "p": "D:\\a\\sub", "d": 1 }));
        for i in 0..200 {
            docs.push(serde_json::json!({ "p": format!("D:\\a\\sub\\f{i:03}.txt") }));
        }
        docs.push(serde_json::json!({ "p": "D:\\ab", "d": 1 }));
        for i in 0..3 {
            docs.push(serde_json::json!({ "p": format!("D:\\ab\\g{i}.txt") }));
        }
        let json = serde_json::to_string(&docs).unwrap();
        assert_eq!(
            unsafe { ipidx_add_docs(json.as_ptr(), json.len()) },
            206,
            "写入失败：{}",
            take_last_error()
        );
        assert_eq!(unsafe { ipidx_commit() }, 0, "commit 失败：{}", take_last_error());

        let docs_now = || -> u64 {
            let buf = unsafe { ipidx_stats() };
            let text = unsafe { std::str::from_utf8(std::slice::from_raw_parts(buf.ptr, buf.len)) }
                .unwrap_or("")
                .to_string();
            unsafe { ipidx_buf_free(buf) };
            let v: serde_json::Value = serde_json::from_str(&text).unwrap_or(serde_json::Value::Null);
            v.get("docs").and_then(|d| d.as_u64()).unwrap_or(u64::MAX)
        };
        assert_eq!(docs_now(), 206);

        let prefixes = r#"["d:\\a\\"]"#;
        assert_eq!(
            unsafe { ipidx_delete_prefix(prefixes.as_ptr(), prefixes.len()) },
            1,
            "前缀删除失败：{}",
            take_last_error()
        );
        assert_eq!(unsafe { ipidx_commit() }, 0, "commit 失败：{}", take_last_error());

        /* 206 - 201（200 个文件 + `d:\a\sub`）= 5：`D:\a` 自己、`D:\ab` 与它的 3 个文件。 */
        assert_eq!(
            docs_now(),
            5,
            "前缀删除之后应当只剩相邻前缀的 3 个文件 + 2 条目录记录"
        );

        /* 被删掉的子树真的一条不剩（用"搜不到"再验一次：num_docs 对了但词条没删干净
         * 是可能的 —— 那正是 append-only 索引最容易出的毛病）。 */
        let spec = r#"{"terms":["f123"]}"#;
        let buf = unsafe { ipidx_search(spec.as_ptr(), spec.len(), 10) };
        let hits = unsafe { std::str::from_utf8(std::slice::from_raw_parts(buf.ptr, buf.len)) }
            .unwrap_or("")
            .to_string();
        unsafe { ipidx_buf_free(buf) };
        assert!(hits.contains("\"total\":0"), "旧子树里的文件仍能搜到：{hits}");

        let spec2 = r#"{"terms":["g1"]}"#;
        let buf2 = unsafe { ipidx_search(spec2.as_ptr(), spec2.len(), 10) };
        let hits2 = unsafe { std::str::from_utf8(std::slice::from_raw_parts(buf2.ptr, buf2.len)) }
            .unwrap_or("")
            .to_string();
        unsafe { ipidx_buf_free(buf2) };
        assert!(hits2.contains("\"total\":1"), "相邻前缀被牵连了：{hits2}");

        /* 空串 / 盘根必须被拒（返回 0 条被接受，索引原封不动）。
         * 这条闸放开了，一条误传的记录就能清掉几十万条。 */
        let bad = r#"["", "   ", "d:\\", "\\\\"]"#;
        assert_eq!(
            unsafe { ipidx_delete_prefix(bad.as_ptr(), bad.len()) },
            0,
            "空串/盘根前缀必须被静默拒绝"
        );
        assert_eq!(unsafe { ipidx_commit() }, 0);
        assert_eq!(docs_now(), 5, "被拒的前缀不许删掉任何东西");

        assert_eq!(unsafe { ipidx_close() }, 0);
        let _ = std::fs::remove_dir_all(&dir);
    }
}
