//! ipidx —— Qbar 的进程内文件索引内核（原创实现，只依赖 Rust 标准库）。
//!
//! 结构：
//!   · [`index`]  ：段文件格式（`.store` / `.idx` / `.term`）、写入缓冲、段合并；
//!   · [`search`] ：查询规划（gram / 前缀 / 正则 / 范围 / 拼音 / 模糊）与求值、排序、分面；
//!   · [`json`]   ：自研 JSON 解析器（入参协议）；
//!   · [`regex`]  ：自研正则子集（`name_raw` 词条字典候选匹配）；
//!   · [`mmap`]   ：只读文件映射（打开段文件不整份读入内存）。
//!
//! 三条硬约束（违反任何一条都会让 WPF 进程直接消失，或者让「搜不到」变成静默错误）：
//!
//! 一、**每个导出函数的函数体都包在 `catch_unwind` 里**。panic 穿过 FFI 边界是未定义行为，
//!     在 Windows 上表现为整个进程被 abort。所以 `Cargo.toml` 里不写 `panic = "abort"`，
//!     每个 `#[no_mangle]` 入口都走 [`guard`] / [`guard_buf`]。
//!
//! 二、**跨边界的字符串一律 UTF-8 字节 + 显式长度**。出参用 `(ptr, len)` 结构体，
//!     由调用方调 `ipidx_buf_free` 交还所有权。
//!
//! 三、**查询是「宁可多召回，不要漏」**。索引层只负责把候选窗口取出来（谓词全部下推），
//!     真正的语义复核与最终打分在 C# 侧（`QbarSpecFilter` / `QbarNameScore`）。
//!     所以这里允许返回超集（比如 2-gram AND 会命中非连续子串），但不许漏。

pub mod index;
pub mod json;
mod mmap;
mod regex;
pub mod search;

use std::fs::{File, OpenOptions};
use std::io::Write;
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex};

use index::{Builder, Segment};
use search::{
    build_content_query, build_fuzzy_query, build_parts, build_pinyin_query, assemble, execute,
    ContentSpec, HitRow, Q, SearchSpec, SegEntry,
};

/// 落盘 schema 版本。字段布局 / 索引进阶一变就加一，老索引会被整体重建。
///
/// v3（2026-12-03）：ngram 字段从"带词频与位置"降到"仅文档号"，并关掉长度归一化。
pub const SCHEMA_VERSION: u32 = 3;

/// 正文索引的落盘 schema 版本。
pub const CONTENT_SCHEMA_VERSION: u32 = 1;

/// 二进制入参的魔数（"IPDX"）。
const BIN_MAGIC: u32 = 0x4950_4458;

/// 二进制入参里每条文档的定长头宽度。
const BIN_DOC_HEADER: usize = 48;

/// 段数超过这个数才主动合并（低于它合了也没收益）。
const MERGE_COMPACT_ABOVE: usize = 8;
const MERGE_BATCH: usize = 8;
const MERGE_STEP_INTERVAL_MS: u64 = 45_000;
const MERGE_MAX_STEPS_PER_SESSION: usize = 6;

static ENGINE: Mutex<Option<Engine>> = Mutex::new(None);
static CENGINE: Mutex<Option<Engine>> = Mutex::new(None);
static LAST_ERROR: Mutex<Option<String>> = Mutex::new(None);
static SESSION_SEQ: AtomicU64 = AtomicU64::new(1);

// ─────────────────────────── 内存模型 ───────────────────────────

#[derive(Clone, Debug)]
enum PendingDoc {
    Name { p: String, isdir: u8, size: u64, day: i64, depth: u64, py: String, pi: String },
    Content { p: String, ext: String, isdir: u8, size: u64, day: i64, depth: u64, content: String },
}

impl PendingDoc {
    fn path(&self) -> &str {
        match self {
            PendingDoc::Name { p, .. } | PendingDoc::Content { p, .. } => p,
        }
    }
}

#[derive(Clone, Debug)]
enum DeleteOp {
    Exact(String),
    Prefix { lower: String, upper: String },
}

struct Engine {
    kind: index::Kind,
    schema_version: u32,
    dir: PathBuf,
    _lock: File,
    session: u64,
    segments: Vec<SegEntry>,
    next_id: u32,
    pending_docs: Vec<PendingDoc>,
    pending_deletes: Vec<DeleteOp>,
    /// 本次打开以来写进去的文档条数 / 发出的删除条数。只用于提交后的不变量自检。
    docs_added: u64,
    docs_deleted: u64,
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

/// 归还 [`IpIdxBuf`]。传空指针或 0 长度是安全的。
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

/// 统一的 FFI 守卫：任何 panic 都变成错误码 + 一段可读的 last_error。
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

// ─────────────────────────── 入参模型 ───────────────────────────

struct DocIn {
    p: String,
    d: u8,
    s: u64,
    t: i64,
    dp: u64,
    py: String,
    pi: String,
}

fn parse_docs_json(text: &str) -> Result<Vec<DocIn>, String> {
    let objs = json::parse_object_array(text)?;
    let mut docs = Vec::with_capacity(objs.len());
    for o in &objs {
        docs.push(DocIn {
            p: json::field_str(o, "p", true, "")?,
            d: json::field_u8(o, "d", 0)?,
            s: json::field_u64(o, "s", 0)?,
            t: json::field_i64(o, "t", -1)?,
            dp: json::field_u64(o, "dp", 0)?,
            py: json::field_str(o, "py", false, "")?,
            pi: json::field_str(o, "pi", false, "")?,
        });
    }
    Ok(docs)
}

fn parse_search_spec(text: &str) -> Result<SearchSpec, String> {
    let v = json::parse(text)?;
    let items = match v {
        json::Json::Obj(items) => items,
        _ => return Err("查询规格必须是 JSON 对象".to_string()),
    };
    let o = items.as_slice();
    Ok(SearchSpec {
        terms: json::obj_str_vec(o, "terms")?,
        phrases: json::obj_str_vec(o, "phrases")?,
        neg: json::obj_str_vec(o, "neg")?,
        ext: json::obj_str_vec(o, "ext")?,
        negext: json::obj_str_vec(o, "negext")?,
        path: json::obj_str_vec(o, "path")?,
        negpath: json::obj_str_vec(o, "negpath")?,
        minsize: json::obj_i64(o, "minsize", -1)?,
        maxsize: json::obj_i64(o, "maxsize", -1)?,
        minday: json::obj_i64(o, "minday", -1)?,
        maxday: json::obj_i64(o, "maxday", -1)?,
        files: json::obj_bool(o, "files", false)?,
        dirs: json::obj_bool(o, "dirs", false)?,
        glob: json::obj_str(o, "glob", "")?,
        regex: json::obj_str(o, "regex", "")?,
        freshday: json::obj_i64(o, "freshday", -1)?,
        facets: json::obj_bool(o, "facets", true)?,
        sort: json::obj_str(o, "sort", "")?,
        desc: json::obj_bool(o, "desc", true)?,
    })
}

fn parse_content_spec(text: &str) -> Result<ContentSpec, String> {
    let v = json::parse(text)?;
    let items = match v {
        json::Json::Obj(items) => items,
        _ => return Err("正文查询规格必须是 JSON 对象".to_string()),
    };
    let o = items.as_slice();
    Ok(ContentSpec {
        terms: json::obj_str_vec(o, "terms")?,
        phrases: json::obj_str_vec(o, "phrases")?,
        ext: json::obj_str_vec(o, "ext")?,
        negext: json::obj_str_vec(o, "negext")?,
        path: json::obj_str_vec(o, "path")?,
        negpath: json::obj_str_vec(o, "negpath")?,
        minsize: json::obj_i64(o, "minsize", -1)?,
        maxsize: json::obj_i64(o, "maxsize", -1)?,
        minday: json::obj_i64(o, "minday", -1)?,
        maxday: json::obj_i64(o, "maxday", -1)?,
        files: json::obj_bool(o, "files", false)?,
        dirs: json::obj_bool(o, "dirs", false)?,
        sort: json::obj_str(o, "sort", "score")?,
        desc: json::obj_bool(o, "desc", true)?,
    })
}

// ─────────────────────────── 元数据（meta.json） ───────────────────────────

struct SegMeta {
    id: String,
    docs: u32,
    deleted: Vec<u32>,
}

struct MetaData {
    schema: u64,
    next_id: u32,
    segments: Vec<SegMeta>,
}

fn meta_path(dir: &Path) -> PathBuf {
    dir.join("meta.json")
}

fn encode_del_ranges(del: &[u32]) -> String {
    let mut out = String::new();
    let mut i = 0usize;
    while i < del.len() {
        let start = del[i];
        let mut j = i + 1;
        while j < del.len() && del[j] == del[j - 1] + 1 {
            j += 1;
        }
        if !out.is_empty() {
            out.push(',');
        }
        out.push('[');
        out.push_str(&start.to_string());
        out.push(',');
        out.push_str(&(j - i).to_string());
        out.push(']');
        i = j;
    }
    out
}

fn write_meta(engine: &Engine) -> Result<(), String> {
    let mut s = String::with_capacity(128 + engine.segments.len() * 64);
    s.push_str("{\"version\":1,\"schema\":");
    s.push_str(&engine.schema_version.to_string());
    s.push_str(",\"next_id\":");
    s.push_str(&engine.next_id.to_string());
    s.push_str(",\"segments\":[");
    for (i, se) in engine.segments.iter().enumerate() {
        if i > 0 {
            s.push(',');
        }
        s.push_str("{\"id\":\"");
        s.push_str(&se.seg.id);
        s.push_str("\",\"docs\":");
        s.push_str(&se.seg.num_docs.to_string());
        s.push_str(",\"del\":[");
        s.push_str(&encode_del_ranges(&se.deleted));
        s.push_str("]}");
    }
    s.push_str("]}");
    let dir = &engine.dir;
    let tmp = dir.join("meta.json.tmp");
    let final_path = meta_path(dir);
    {
        let mut f = File::create(&tmp).map_err(|e| format!("创建 {} 失败：{e}", tmp.display()))?;
        f.write_all(s.as_bytes()).map_err(|e| format!("写入 {} 失败：{e}", tmp.display()))?;
        f.sync_all().ok();
    }
    std::fs::rename(&tmp, &final_path)
        .map_err(|e| format!("替换 {} 失败：{e}", final_path.display()))?;
    Ok(())
}

fn parse_meta_text(text: &str) -> Result<MetaData, String> {
    let v = json::parse(text)?;
    let items = match v {
        json::Json::Obj(items) => items,
        _ => return Err("meta.json 顶层必须是对象".to_string()),
    };
    let o = items.as_slice();
    let schema = json::obj_u64(o, "schema", 0)?;
    let next_id = json::obj_u64(o, "next_id", 1)?;
    let mut segments = Vec::new();
    let mut max_id: u32 = 0;
    if let Some(segs) = json::obj_get(o, "segments") {
        let arr = match segs {
            json::Json::Arr(a) => a,
            _ => return Err("meta.json 的 segments 必须是数组".to_string()),
        };
        for s in arr {
            let sitems = match s {
                json::Json::Obj(x) => x,
                _ => return Err("meta.json 的段条目必须是对象".to_string()),
            };
            let so = sitems.as_slice();
            let id = json::obj_str(so, "id", "")?;
            if id.is_empty() {
                return Err("meta.json 的段缺少 id".to_string());
            }
            let docs = json::obj_u64(so, "docs", 0)? as u32;
            let mut deleted: Vec<u32> = Vec::new();
            if let Some(del) = json::obj_get(so, "del") {
                let da = match del {
                    json::Json::Arr(a) => a,
                    _ => return Err("meta.json 的 del 必须是数组".to_string()),
                };
                for pair in da {
                    let pa = match pair {
                        json::Json::Arr(a) if a.len() == 2 => a,
                        _ => return Err("meta.json 的 del 元素必须是 [start,count]".to_string()),
                    };
                    let start = pa[0].as_u64().ok_or_else(|| "del.start 类型不对".to_string())? as u32;
                    let count = pa[1].as_u64().ok_or_else(|| "del.count 类型不对".to_string())? as u32;
                    for k in 0..count {
                        if let Some(d) = start.checked_add(k) {
                            if d < docs {
                                deleted.push(d);
                            }
                        }
                    }
                }
            }
            deleted.sort_unstable();
            deleted.dedup();
            if let Ok(num) = id.parse::<u32>() {
                max_id = max_id.max(num);
            }
            segments.push(SegMeta { id, docs, deleted });
        }
    }
    let next_id = next_id as u32;
    Ok(MetaData {
        schema,
        next_id: if next_id > 0 { next_id.max(max_id + 1) } else { max_id + 1 },
        segments,
    })
}

// ─────────────────────────── 打开 / 提交 / 关闭 ───────────────────────────

fn write_segment_files(dir: &Path, built: &index::BuiltSegment) -> Result<(), String> {
    let files: [(&str, &[u8]); 3] = [
        ("store", built.store.as_slice()),
        ("idx", built.idx.as_slice()),
        ("term", built.term.as_slice()),
    ];
    let mut tmps: Vec<(PathBuf, PathBuf)> = Vec::new();
    for (ext, bytes) in files {
        let tmp = dir.join(format!("{}.{}.tmp", built.id, ext));
        let fin = dir.join(format!("{}.{}", built.id, ext));
        let write_res = (|| -> Result<(), String> {
            let mut f = File::create(&tmp).map_err(|e| format!("创建 {} 失败：{e}", tmp.display()))?;
            f.write_all(bytes).map_err(|e| format!("写入 {} 失败：{e}", tmp.display()))?;
            f.sync_all().ok();
            Ok(())
        })();
        if let Err(e) = write_res {
            let _ = std::fs::remove_file(&tmp);
            for (t, _) in &tmps {
                let _ = std::fs::remove_file(t);
            }
            return Err(e);
        }
        tmps.push((tmp, fin));
    }
    for (tmp, fin) in &tmps {
        std::fs::rename(tmp, fin).map_err(|e| format!("落盘 {} 失败：{e}", fin.display()))?;
    }
    Ok(())
}

fn open_engine(
    kind: index::Kind,
    schema_version: u32,
    dir_str: &str,
) -> Result<Engine, (i32, String)> {
    let path = PathBuf::from(dir_str);
    if let Err(e) = std::fs::create_dir_all(&path) {
        return Err((-3, format!("创建索引目录失败：{e}")));
    }
    let lock_path = path.join("lock");
    let lock = OpenOptions::new()
        .read(true)
        .write(true)
        .create(true)
        .truncate(false)
        .open(&lock_path)
        .map_err(|e| (-6, format!("打开索引锁文件失败：{e}")))?;
    if lock.try_lock().is_err() {
        return Err((-6, format!("索引目录正被另一个实例占用：{}", path.display())));
    }

    let meta_file = meta_path(&path);
    let meta = if meta_file.exists() {
        let text = std::fs::read_to_string(&meta_file)
            .map_err(|e| (-4, format!("读取 meta.json 失败：{e}")))?;
        let m = parse_meta_text(&text).map_err(|e| (-4, format!("meta.json 损坏：{e}")))?;
        if m.schema != schema_version as u64 {
            return Err((
                -4,
                format!("索引 schema 版本不匹配（磁盘 {}，当前程序需要 {}），需要重建", m.schema, schema_version),
            ));
        }
        Some(m)
    } else {
        // 没有 meta.json：空目录是新建；残留段文件说明目录被破坏过，必须报错让上层走重建
        let mut leftover: Option<String> = None;
        if let Ok(rd) = std::fs::read_dir(&path) {
            for e in rd.flatten() {
                let name = e.file_name().to_string_lossy().to_string();
                let lower = name.to_lowercase();
                if lower.ends_with(".store") || lower.ends_with(".idx") || lower.ends_with(".term") || lower.ends_with(".pos") {
                    leftover = Some(name);
                    break;
                }
            }
        }
        if let Some(name) = leftover {
            return Err((-4, format!("索引目录缺少 meta.json（残留 {name}），可能已损坏，需要重建")));
        }
        None
    };

    let (next_id, seg_metas) = match meta {
        Some(m) => (m.next_id.max(1), m.segments),
        None => (1u32, Vec::new()),
    };
    let mut segments: Vec<SegEntry> = Vec::with_capacity(seg_metas.len());
    for sm in seg_metas {
        let seg = Segment::open(&path, &sm.id, sm.docs)
            .map_err(|e| (-4, format!("索引损坏：{e}")))?;
        segments.push(SegEntry::new(Arc::new(seg), sm.deleted));
    }
    let engine = Engine {
        kind,
        schema_version,
        dir: path,
        _lock: lock,
        session: SESSION_SEQ.fetch_add(1, Ordering::Relaxed),
        segments,
        next_id,
        pending_docs: Vec::new(),
        pending_deletes: Vec::new(),
        docs_added: 0,
        docs_deleted: 0,
    };
    if meta_file.exists() == false {
        write_meta(&engine).map_err(|e| (-3, format!("初始化索引元数据失败：{e}")))?;
    }
    Ok(engine)
}

fn commit_engine(engine: &mut Engine, check_invariant: bool) -> Result<(), (i32, String)> {
    let mut changed = false;
    if !engine.pending_deletes.is_empty() {
        let ops = std::mem::take(&mut engine.pending_deletes);
        for se in &mut engine.segments {
            for op in &ops {
                match op {
                    DeleteOp::Exact(p) => {
                        if p.is_empty() {
                            continue;
                        }
                        for d in se.seg.postings(index::F_PATHID, p) {
                            if se.mark_deleted(d) {
                                changed = true;
                            }
                        }
                    }
                    DeleteOp::Prefix { lower, upper } => {
                        for d in se.seg.postings_in_term_range(index::F_PATHID, lower.as_bytes(), upper.as_bytes()) {
                            if se.mark_deleted(d) {
                                changed = true;
                            }
                        }
                    }
                }
            }
            se.normalize();
        }
    }
    if !engine.pending_docs.is_empty() {
        let mut b = Builder::new(engine.kind);
        for d in &engine.pending_docs {
            match d {
                PendingDoc::Name { p, isdir, size, day, depth, py, pi } => {
                    b.push_name(p, *isdir, *size, *day, *depth, py, pi)
                }
                PendingDoc::Content { p, ext, isdir, size, day, depth, content } => {
                    b.push_content(p, ext, *isdir, *size, *day, *depth, content)
                }
            }
        }
        let id = format!("{:08}", engine.next_id);
        engine.next_id = engine.next_id.wrapping_add(1).max(1);
        let built = b.build_files(&id).map_err(|e| (-3, format!("写入段失败：{e}")))?;
        write_segment_files(&engine.dir, &built).map_err(|e| (-3, e))?;
        let seg = Segment::open(&engine.dir, &id, built.num_docs)
            .map_err(|e| (-4, format!("新段回读失败：{e}")))?;
        engine.segments.push(SegEntry::new(Arc::new(seg), Vec::new()));
        engine.pending_docs.clear();
        changed = true;
    }
    if changed {
        write_meta(engine).map_err(|e| (-3, format!("写入索引元数据失败：{e}")))?;
    }
    if check_invariant {
        let live: u64 = engine.segments.iter().map(|s| s.live_count() as u64).sum();
        if engine.docs_added > engine.docs_deleted && live == 0 {
            return Err((
                -5,
                format!("提交后索引变空（本次写入 {} 条 / 删除 {} 条）", engine.docs_added, engine.docs_deleted),
            ));
        }
    }
    Ok(())
}

// ─────────────────────────── 后台段合并 ───────────────────────────

const WHICH_NAME: u8 = 0;
const WHICH_CONTENT: u8 = 1;

fn engine_mutex(which: u8) -> &'static Mutex<Option<Engine>> {
    if which == WHICH_NAME {
        &ENGINE
    } else {
        &CENGINE
    }
}

fn compact_once(which: u8) -> bool {
    let mu = engine_mutex(which);
    let (dir, kind, session, new_id, batch_ids, inputs, batch_count) = {
        let mut g = match mu.lock() {
            Ok(g) => g,
            Err(_) => return false,
        };
        let engine = match g.as_mut() {
            Some(e) => e,
            None => return false,
        };
        if engine.segments.len() <= MERGE_COMPACT_ABOVE {
            return false;
        }
        let mut order: Vec<usize> = (0..engine.segments.len()).collect();
        order.sort_by_key(|&i| engine.segments[i].seg.num_docs);
        order.truncate(MERGE_BATCH);
        order.sort_unstable();
        let ids: Vec<String> = order.iter().map(|&i| engine.segments[i].seg.id.clone()).collect();
        let ins: Vec<(Arc<Segment>, Vec<u32>)> = order
            .iter()
            .map(|&i| (Arc::clone(&engine.segments[i].seg), engine.segments[i].deleted.clone()))
            .collect();
        let nid = engine.next_id;
        engine.next_id = engine.next_id.wrapping_add(1).max(1);
        (engine.dir.clone(), engine.kind, engine.session, nid, ids, ins, order.len())
    };
    let _ = batch_count;

    let id = format!("{:08}", new_id);
    let built = match index::merge_segments(kind, &id, &inputs) {
        Ok(b) => b,
        Err(_) => {
            return false;
        }
    };

    let mut g = match mu.lock() {
        Ok(g) => g,
        Err(_) => return false,
    };
    let engine = match g.as_mut() {
        Some(e) => e,
        None => return false,
    };
    if engine.session != session || engine.dir != dir {
        return false;
    }
    // 确认这批段在合并期间没有被别的提交改动过（墓碑数量与编号一致）
    for (bid, (_, del_snapshot)) in batch_ids.iter().zip(inputs.iter()) {
        match engine.segments.iter().find(|s| &s.seg.id == bid) {
            Some(se) if se.deleted == *del_snapshot => {}
            _ => return false,
        }
    }
    let mut new_entry: Option<SegEntry> = None;
    if let Some(b) = &built {
        if write_segment_files(&engine.dir, b).is_err() {
            return false;
        }
        match Segment::open(&engine.dir, &id, b.num_docs) {
            Ok(seg) => new_entry = Some(SegEntry::new(Arc::new(seg), Vec::new())),
            Err(_) => {
                let _ = std::fs::remove_file(engine.dir.join(format!("{id}.store")));
                let _ = std::fs::remove_file(engine.dir.join(format!("{id}.idx")));
                let _ = std::fs::remove_file(engine.dir.join(format!("{id}.term")));
                return false;
            }
        }
    }
    engine.segments.retain(|s| !batch_ids.iter().any(|b| *b == s.seg.id));
    if let Some(ne) = new_entry {
        engine.segments.push(ne);
    }
    if write_meta(engine).is_err() {
        return false;
    }
    for bid in &batch_ids {
        let _ = std::fs::remove_file(engine.dir.join(format!("{bid}.store")));
        let _ = std::fs::remove_file(engine.dir.join(format!("{bid}.idx")));
        let _ = std::fs::remove_file(engine.dir.join(format!("{bid}.term")));
    }
    true
}

fn arm_merge_after(which: u8, delay_secs: u64) {
    std::thread::spawn(move || {
        std::thread::sleep(std::time::Duration::from_secs(delay_secs));
        for _ in 0..MERGE_MAX_STEPS_PER_SESSION {
            if !compact_once(which) {
                break;
            }
            std::thread::sleep(std::time::Duration::from_millis(MERGE_STEP_INTERVAL_MS));
        }
    });
}

// ─────────────────────────── 按目录前缀删除（归一化工具） ───────────────────────────

/// 归一化一个「目录前缀」：去空白 → 小写 → 分隔符统一成 `\` → 尾部补恰好一个 `\`。
/// 返回 `None` = 不应删除（空串 / 只有分隔符 / 盘根）。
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
    let b = p.as_bytes();
    if b.len() == 2 && b[0].is_ascii_alphabetic() && b[1] == b':' {
        return None;
    }
    p.push('\\');
    Some(p)
}

/// 紧上界：前缀以 `\`(U+005C) 结尾，最后一个字符加一得到 `]`(U+005D)。
fn prefix_bounds(prefix: &str) -> Option<(String, String)> {
    let last = prefix.chars().next_back()?;
    let head = &prefix[..prefix.len() - last.len_utf8()];
    match char::from_u32(last as u32 + 1) {
        Some(bumped) => Some((prefix.to_string(), format!("{head}{bumped}"))),
        None => Some((prefix.to_string(), format!("{prefix}\u{10FFFF}"))),
    }
}

fn apply_delete_to_pending(pending: &mut Vec<PendingDoc>, op: &DeleteOp) {
    pending.retain(|d| {
        let p = d.path();
        if p.is_empty() {
            return true;
        }
        let pl = p.to_lowercase();
        match op {
            DeleteOp::Exact(target) => &pl != target,
            DeleteOp::Prefix { lower, upper } => {
                !(pl.as_bytes() >= lower.as_bytes() && pl.as_bytes() < upper.as_bytes())
            }
        }
    });
}

// ─────────────────────────── JSON 输出 ───────────────────────────

fn hits_to_json(hits: &[HitRow], pinyin_only: bool, fuzzy_kind: u8) -> String {
    let mut s = String::with_capacity(hits.len() * 96 + 16);
    s.push('[');
    for (i, h) in hits.iter().enumerate() {
        if i > 0 {
            s.push(',');
        }
        s.push_str("{\"p\":\"");
        s.push_str(&escape_json(&h.path));
        s.push_str("\",\"d\":");
        s.push_str(if h.isdir == 1 { "1" } else { "0" });
        s.push_str(",\"s\":");
        s.push_str(&h.size.to_string());
        s.push_str(",\"t\":");
        s.push_str(&h.day.to_string());
        s.push_str(",\"py\":");
        s.push_str(if pinyin_only { "1" } else { "0" });
        s.push_str(",\"fz\":");
        s.push_str(&fuzzy_kind.to_string());
        s.push('}');
    }
    s.push(']');
    s
}

fn facets_to_json(facets: &[(String, u64)]) -> String {
    let mut s = String::with_capacity(facets.len() * 32 + 4);
    s.push('[');
    for (i, (label, count)) in facets.iter().enumerate() {
        if i > 0 {
            s.push(',');
        }
        s.push_str("{\"label\":\"");
        s.push_str(&escape_json(label));
        s.push_str("\",\"count\":");
        s.push_str(&count.to_string());
        s.push('}');
    }
    s.push(']');
    s
}

fn search_out_json(total: usize, ms: f64, hits_json: &str, note: &str, facets_json: &str) -> String {
    format!(
        "{{\"ok\":true,\"total\":{total},\"ms\":{ms},\"hits\":{hits_json},\"note\":\"{}\",\"facets\":{facets_json}}}",
        escape_json(note)
    )
}

fn search_error_json(msg: &str) -> String {
    format!("{{\"ok\":false,\"error\":\"{}\"}}", escape_json(msg))
}

fn run_name_search(engine: &mut Engine, spec: &SearchSpec, limit: usize, pinyin_only: bool) -> String {
    let started = std::time::Instant::now();
    let q: Q = if pinyin_only {
        build_pinyin_query(spec)
    } else {
        let parts = match build_parts(spec) {
            Ok(p) => p,
            Err(e) => {
                set_last_error(e.clone());
                return search_error_json(&e);
            }
        };
        assemble(parts)
    };
    let res = execute(
        &engine.segments,
        &q,
        limit,
        &spec.sort,
        spec.desc,
        spec.facets,
        spec.freshday,
    );
    let ms = started.elapsed().as_secs_f64() * 1000.0;
    let hits_json = hits_to_json(&res.hits, pinyin_only, 0);
    let facets_json = facets_to_json(&res.facets);
    search_out_json(res.hits.len(), ms, &hits_json, "", &facets_json)
}

fn run_fuzzy_search(engine: &mut Engine, spec: &SearchSpec, limit: usize) -> String {
    let started = std::time::Instant::now();
    let mut has_terms = false;
    for t in spec.terms.iter().chain(spec.phrases.iter()) {
        if t.trim().chars().any(|c| !c.is_whitespace()) {
            has_terms = true;
            break;
        }
    }
    let mut hits: Vec<HitRow> = Vec::new();
    let mut kind: u8 = 1;
    if has_terms {
        let q = match build_fuzzy_query(spec) {
            Ok(q) => q,
            Err(e) => {
                set_last_error(e.clone());
                return search_error_json(&e);
            }
        };
        let res = execute(&engine.segments, &q, limit, "score", true, false, -1);
        hits = res.hits;
    }
    if hits.is_empty() {
        let joined = spec.terms.join("").to_lowercase();
        if !joined.is_empty() {
            let q = Q::Bool {
                must: vec![Q::Fuzzy1 { term: joined }],
                should: Vec::new(),
                must_not: Vec::new(),
            };
            let res = execute(&engine.segments, &q, limit, "score", true, false, -1);
            if !res.hits.is_empty() {
                hits = res.hits;
                kind = 2;
            }
        }
    }
    let ms = started.elapsed().as_secs_f64() * 1000.0;
    let hits_json = hits_to_json(&hits, false, kind);
    search_out_json(hits.len(), ms, &hits_json, "", "[]")
}

// ─────────────────────────── 导出：生命周期 ───────────────────────────

#[no_mangle]
pub unsafe extern "C" fn ipidx_schema_version() -> u32 {
    SCHEMA_VERSION
}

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
        match open_engine(index::Kind::Name, SCHEMA_VERSION, &dir) {
            Ok(engine) => {
                let mut g = match ENGINE.lock() {
                    Ok(g) => g,
                    Err(_) => {
                        set_last_error("索引状态锁已中毒");
                        return -8;
                    }
                };
                *g = Some(engine);
                arm_merge_after(WHICH_NAME, 180);
                0
            }
            Err((code, msg)) => {
                set_last_error(msg);
                code as i64
            }
        }
    }) as i32
}

#[no_mangle]
pub unsafe extern "C" fn ipidx_close() -> i32 {
    guard("ipidx_close", || {
        let mut g = match ENGINE.lock() {
            Ok(g) => g,
            Err(_) => return -1,
        };
        if let Some(mut engine) = g.take() {
            let _ = commit_engine(&mut engine, false);
        }
        0
    }) as i32
}

// ─────────────────────────── 导出：写入 ───────────────────────────

/// 追加一批文档（JSON 数组）。返回实际写入的条数；负数 = 错误。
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
        let docs = match parse_docs_json(text) {
            Ok(d) => d,
            Err(e) => {
                set_last_error(format!("解析文档 JSON 失败：{e}"));
                return -3;
            }
        };
        add_docs_common(&docs)
    })
}

/// 二进制入口：`magic(u32) count(u32)` + count 个 48 字节定长头 + `pool_len(u32)` + 字符串池。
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

unsafe fn parse_bin_docs(buf: &[u8], count: usize, pool: &[u8]) -> Result<Vec<DocIn>, String> {
    let mut docs: Vec<DocIn> = Vec::with_capacity(count);
    for i in 0..count {
        let base = 8 + i * BIN_DOC_HEADER;
        if base + BIN_DOC_HEADER > buf.len() {
            return Err("二进制入参被截断".to_string());
        }
        let h = &buf[base..base + BIN_DOC_HEADER];
        let u32_at = |o: usize| u32::from_le_bytes([h[o], h[o + 1], h[o + 2], h[o + 3]]);
        let path_off = u32_at(0) as usize;
        let path_len = u32_at(4) as usize;
        let is_dir = h[8];
        let size = u64::from_le_bytes([h[12], h[13], h[14], h[15], h[16], h[17], h[18], h[19]]);
        let day = i64::from_le_bytes([h[20], h[21], h[22], h[23], h[24], h[25], h[26], h[27]]);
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
        engine.pending_docs.push(PendingDoc::Name {
            p: d.p.clone(),
            isdir: if d.d == 1 { 1 } else { 0 },
            size: d.s,
            day: d.t,
            depth: d.dp,
            py: d.py.clone(),
            pi: d.pi.clone(),
        });
        engine.docs_added += 1;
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
        let paths = match json::parse_str_array(text) {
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
            let lower = p.to_lowercase();
            let op = DeleteOp::Exact(lower);
            apply_delete_to_pending(&mut engine.pending_docs, &op);
            engine.pending_deletes.push(op);
            engine.docs_deleted += 1;
            n += 1;
        }
        n
    })
}

/// 按目录前缀删除整棵子树。返回被接受的前缀条数；负数 = 错误。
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
        let prefixes = match json::parse_str_array(text) {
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
            let Some(prefix) = prefix_key(raw) else { continue };
            let Some((lower, upper)) = prefix_bounds(&prefix) else { continue };
            let op = DeleteOp::Prefix { lower, upper };
            apply_delete_to_pending(&mut engine.pending_docs, &op);
            engine.pending_deletes.push(op);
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
        match commit_engine(engine, true) {
            Ok(()) => 0,
            Err((code, msg)) => {
                set_last_error(msg);
                code as i64
            }
        }
    }) as i32
}

// ─────────────────────────── 导出：查询 ───────────────────────────

/// 跑一次查询。返回 JSON（`SearchOut`）。
#[no_mangle]
pub unsafe extern "C" fn ipidx_search(spec_ptr: *const u8, spec_len: usize, limit: u32) -> IpIdxBuf {
    guard_buf("ipidx_search", || {
        let text = match as_str(spec_ptr, spec_len) {
            Ok(s) => s,
            Err(e) => {
                set_last_error(e.clone());
                return search_error_json(&e);
            }
        };
        let spec = match parse_search_spec(text) {
            Ok(s) => s,
            Err(e) => {
                let m = format!("解析查询 JSON 失败：{e}");
                set_last_error(m.clone());
                return search_error_json(&m);
            }
        };
        let mut g = match ENGINE.lock() {
            Ok(g) => g,
            Err(_) => return search_error_json("索引状态锁已中毒"),
        };
        let engine = match g.as_mut() {
            Some(e) => e,
            None => return search_error_json("索引未打开"),
        };
        run_name_search(engine, &spec, limit.max(1) as usize, false)
    })
}

/// 拼音检索：只在 `pinyin` / `pinyin_initials` 上匹配，其余谓词照样下推。
#[no_mangle]
pub unsafe extern "C" fn ipidx_pinyin_search(spec_ptr: *const u8, spec_len: usize, limit: u32) -> IpIdxBuf {
    guard_buf("ipidx_pinyin_search", || {
        let text = match as_str(spec_ptr, spec_len) {
            Ok(s) => s,
            Err(e) => {
                set_last_error(e.clone());
                return search_error_json(&e);
            }
        };
        let spec = match parse_search_spec(text) {
            Ok(s) => s,
            Err(e) => {
                let m = format!("解析查询 JSON 失败：{e}");
                set_last_error(m.clone());
                return search_error_json(&m);
            }
        };
        let mut g = match ENGINE.lock() {
            Ok(g) => g,
            Err(_) => return search_error_json("索引状态锁已中毒"),
        };
        let engine = match g.as_mut() {
            Some(e) => e,
            None => return search_error_json("索引未打开"),
        };
        run_name_search(engine, &spec, limit.max(1) as usize, true)
    })
}

/// 模糊兜底：无命中时找「近似」的文件名（子序列候选，再退到编辑距离 1）。
#[no_mangle]
pub unsafe extern "C" fn ipidx_fuzzy_search(spec_ptr: *const u8, spec_len: usize, limit: u32) -> IpIdxBuf {
    guard_buf("ipidx_fuzzy_search", || {
        let text = match as_str(spec_ptr, spec_len) {
            Ok(s) => s,
            Err(e) => {
                set_last_error(e.clone());
                return search_error_json(&e);
            }
        };
        let spec = match parse_search_spec(text) {
            Ok(s) => s,
            Err(e) => {
                let m = format!("解析查询 JSON 失败：{e}");
                set_last_error(m.clone());
                return search_error_json(&m);
            }
        };
        let mut g = match ENGINE.lock() {
            Ok(g) => g,
            Err(_) => return search_error_json("索引状态锁已中毒"),
        };
        let engine = match g.as_mut() {
            Some(e) => e,
            None => return search_error_json("索引未打开"),
        };
        run_fuzzy_search(engine, &spec, limit.max(1) as usize)
    })
}

// ─────────────────────────── 导出：诊断 ───────────────────────────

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

fn stats_json(engine: &Engine) -> String {
    let docs: u64 = engine.segments.iter().map(|s| s.live_count() as u64).sum();
    let mut files: u64 = 0;
    for se in &engine.segments {
        for d in 0..se.seg.num_docs {
            if !se.is_live(d) {
                continue;
            }
            if let Some(rec) = se.seg.record(d) {
                if rec.isdir != 1 {
                    files += 1;
                }
            }
        }
    }
    let dirs = docs.saturating_sub(files);
    let deleted: u64 = engine.segments.iter().map(|s| s.deleted.len() as u64).sum();
    let total = docs.saturating_add(deleted);
    let live_percent = if total == 0 { 100 } else { (docs.saturating_mul(100) / total) as u32 };
    let bytes = dir_size(&engine.dir);
    format!(
        "{{\"ok\":true,\"schema_version\":{},\"dir\":\"{}\",\"docs\":{},\"segments\":{},\"files\":{},\"dirs\":{},\"bytes\":{},\"deleted\":{},\"live_percent\":{},\"error\":\"\"}}",
        engine.schema_version,
        escape_json(&engine.dir.to_string_lossy()),
        docs,
        engine.segments.len(),
        files,
        dirs,
        bytes,
        deleted,
        live_percent
    )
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
        stats_json(engine)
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

// ─────────────────────────── 正文索引导出 ───────────────────────────

fn content_pending_docs_json(text: &str) -> Result<Vec<ContentDocIn>, String> {
    let objs = json::parse_object_array(text)?;
    let mut docs = Vec::with_capacity(objs.len());
    for o in &objs {
        docs.push(ContentDocIn {
            p: json::field_str(o, "p", true, "")?,
            x: json::field_str(o, "x", false, "")?,
            d: json::field_u8(o, "d", 0)?,
            s: json::field_u64(o, "s", 0)?,
            t: json::field_i64(o, "t", -1)?,
            dp: json::field_u64(o, "dp", 0)?,
            c: json::field_str(o, "c", false, "")?,
        });
    }
    Ok(docs)
}

struct ContentDocIn {
    p: String,
    x: String,
    d: u8,
    s: u64,
    t: i64,
    dp: u64,
    c: String,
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

#[no_mangle]
pub unsafe extern "C" fn ipidx_content_schema_version() -> u32 {
    CONTENT_SCHEMA_VERSION
}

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
        match open_engine(index::Kind::Content, CONTENT_SCHEMA_VERSION, &dir) {
            Ok(engine) => {
                let mut g = match CENGINE.lock() {
                    Ok(g) => g,
                    Err(_) => {
                        set_last_error("正文索引状态锁已中毒");
                        return -8;
                    }
                };
                *g = Some(engine);
                arm_merge_after(WHICH_CONTENT, 180);
                0
            }
            Err((code, msg)) => {
                set_last_error(msg);
                code as i64
            }
        }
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
        let docs = match content_pending_docs_json(text) {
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
        let mut g = match CENGINE.lock() {
            Ok(g) => g,
            Err(_) => {
                set_last_error("写入正文：索引状态锁已中毒");
                return -8;
            }
        };
        let engine = match g.as_mut() {
            Some(e) => e,
            None => {
                set_last_error("写入正文：正文索引未打开");
                return -1;
            }
        };
        for d in docs {
            engine.pending_docs.push(PendingDoc::Content {
                p: d.p,
                ext: d.x,
                isdir: if d.d == 1 { 1 } else { 0 },
                size: d.s,
                day: d.t,
                depth: d.dp,
                content: d.c,
            });
            engine.docs_added += 1;
        }
        n
    })
}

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
        let paths = match json::parse_str_array(text) {
            Ok(p) => p,
            Err(e) => {
                set_last_error(format!("解析路径 JSON 失败：{e}"));
                return -3;
            }
        };
        let mut g = match CENGINE.lock() {
            Ok(g) => g,
            Err(_) => {
                set_last_error("删除正文：索引状态锁已中毒");
                return -8;
            }
        };
        let engine = match g.as_mut() {
            Some(e) => e,
            None => {
                set_last_error("删除正文：正文索引未打开");
                return -1;
            }
        };
        let n = paths.len() as i64;
        for p in &paths {
            let op = DeleteOp::Exact(p.to_lowercase());
            apply_delete_to_pending(&mut engine.pending_docs, &op);
            engine.pending_deletes.push(op);
            engine.docs_deleted += 1;
        }
        n
    })
}

#[no_mangle]
pub unsafe extern "C" fn ipidx_content_commit() -> i32 {
    guard("ipidx_content_commit", || {
        let mut g = match CENGINE.lock() {
            Ok(g) => g,
            Err(_) => return -8,
        };
        let engine = match g.as_mut() {
            Some(e) => e,
            None => {
                set_last_error("提交正文：正文索引未打开");
                return -1;
            }
        };
        match commit_engine(engine, false) {
            Ok(()) => 0,
            Err((_code, msg)) => {
                set_last_error(msg);
                -1
            }
        }
    }) as i32
}

#[no_mangle]
pub unsafe extern "C" fn ipidx_content_clear() -> i32 {
    guard("ipidx_content_clear", || {
        let mut g = match CENGINE.lock() {
            Ok(g) => g,
            Err(_) => return -8,
        };
        let engine = match g.as_mut() {
            Some(e) => e,
            None => {
                set_last_error("清空正文：正文索引未打开");
                return -1;
            }
        };
        engine.pending_docs.clear();
        engine.pending_deletes.clear();
        for se in &mut engine.segments {
            for d in 0..se.seg.num_docs {
                se.mark_deleted(d);
            }
            se.normalize();
        }
        match write_meta(engine) {
            Ok(()) => 0,
            Err(e) => {
                set_last_error(format!("清空正文索引失败：{e}"));
                -1
            }
        }
    }) as i32
}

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
        let spec = match parse_content_spec(text) {
            Ok(s) => s,
            Err(e) => {
                let m = format!("解析正文查询 JSON 失败：{e}");
                set_last_error(m.clone());
                return content_error_json(&m);
            }
        };
        let limit = if limit == 0 { 200 } else { limit as usize };
        let g = match CENGINE.lock() {
            Ok(g) => g,
            Err(_) => return content_error_json("正文索引状态锁已中毒"),
        };
        let engine = match g.as_ref() {
            Some(e) => e,
            None => return content_error_json("正文索引未打开"),
        };
        let q = build_content_query(&spec);
        let res = execute(&engine.segments, &q, limit, &spec.sort, spec.desc, false, -1);
        let ms = started.elapsed().as_secs_f64() * 1000.0;
        let mut hits_json = String::with_capacity(res.hits.len() * 64 + 4);
        hits_json.push('[');
        for (i, h) in res.hits.iter().enumerate() {
            if i > 0 {
                hits_json.push(',');
            }
            hits_json.push_str("{\"p\":\"");
            hits_json.push_str(&escape_json(&h.path));
            hits_json.push_str("\",\"d\":");
            hits_json.push_str(if h.isdir == 1 { "1" } else { "0" });
            hits_json.push_str(",\"s\":");
            hits_json.push_str(&h.size.to_string());
            hits_json.push_str(",\"t\":");
            hits_json.push_str(&h.day.to_string());
            hits_json.push('}');
        }
        hits_json.push(']');
        format!(
            "{{\"ok\":true,\"total\":{},\"ms\":{},\"hits\":{},\"error\":\"\"}}",
            res.hits.len(),
            ms,
            hits_json
        )
    })
}

#[no_mangle]
pub unsafe extern "C" fn ipidx_content_stats() -> IpIdxBuf {
    guard_buf("ipidx_content_stats", || {
        let g = match CENGINE.lock() {
            Ok(g) => g,
            Err(_) => return content_stats_error_json("正文索引状态锁已中毒"),
        };
        let engine = match g.as_ref() {
            Some(e) => e,
            None => return content_stats_error_json("正文索引未打开"),
        };
        let docs: u64 = engine.segments.iter().map(|s| s.live_count() as u64).sum();
        let bytes = dir_size(&engine.dir);
        format!(
            "{{\"ok\":true,\"schema_version\":{},\"dir\":\"{}\",\"docs\":{},\"segments\":{},\"bytes\":{},\"error\":\"\"}}",
            engine.schema_version,
            escape_json(&engine.dir.to_string_lossy()),
            docs,
            engine.segments.len(),
            bytes
        )
    })
}

// ─────────────────────────── 单元测试 ───────────────────────────

#[cfg(test)]
mod tests {
    use super::*;

    /// 引擎句柄是进程级全局的，测试默认并行跑，这里把碰引擎的用例串行化。
    static TEST_SERIAL: Mutex<()> = Mutex::new(());

    fn serial() -> std::sync::MutexGuard<'static, ()> {
        TEST_SERIAL.lock().unwrap_or_else(|e| e.into_inner())
    }

    fn call_buf(buf: IpIdxBuf) -> String {
        if buf.ptr.is_null() || buf.len == 0 {
            return String::new();
        }
        let slice = unsafe { std::slice::from_raw_parts(buf.ptr, buf.len) };
        let text = String::from_utf8_lossy(slice).to_string();
        unsafe { ipidx_buf_free(buf) };
        text
    }

    fn open_tmp(tag: &str) -> String {
        let dir = std::env::temp_dir().join(format!(
            "ipidx-{tag}-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        let _ = std::fs::remove_dir_all(&dir);
        dir.to_string_lossy().to_string()
    }

    // ── 文本工具 ──

    #[test]
    fn gram_single_char_is_one_gram() {
        let terms = search::gram_terms_str("银");
        assert_eq!(terms, vec!["银".to_string()]);
    }

    #[test]
    fn gram_two_chars_is_one_bigram() {
        let terms = search::gram_terms_str("银行");
        assert_eq!(terms, vec!["银行".to_string()]);
    }

    #[test]
    fn gram_four_chars_is_three_bigrams() {
        let terms = search::gram_terms_str("银行报表");
        assert_eq!(terms, vec!["银行", "行报", "报表"]);
    }

    #[test]
    fn gram_lowercases_ascii() {
        let terms = search::gram_terms_str("ReP");
        assert_eq!(terms, vec!["re", "ep"]);
    }

    #[test]
    fn strip_anchors_removes_leading_caret_and_trailing_dollar() {
        assert_eq!(search::strip_anchors("^report$"), "report");
        assert_eq!(search::strip_anchors("^report"), "report");
        assert_eq!(search::strip_anchors("report$"), "report");
        assert_eq!(search::strip_anchors("report"), "report");
    }

    #[test]
    fn strip_anchors_keeps_escaped_dollar() {
        assert_eq!(search::strip_anchors(r"report\$"), r"report\$");
    }

    #[test]
    fn strip_anchors_never_returns_empty() {
        assert_eq!(search::strip_anchors("^$"), ".");
    }

    #[test]
    fn glob_star_becomes_dot_star() {
        assert_eq!(search::glob_to_regex("*.pdf"), r".*\.pdf");
        assert_eq!(search::glob_to_regex("a?c"), "a.c");
        assert_eq!(search::glob_to_regex("a+b[c]"), r"a\+b\[c\]");
    }

    #[test]
    fn literal_anchor_finds_longest_run() {
        assert_eq!(search::literal_anchor(r"^rep.*\.docx$").as_deref(), Some(".docx"));
        assert_eq!(search::literal_anchor(r"^report.*docx$").as_deref(), Some("report"));
        assert_eq!(search::literal_anchor(r"\d+"), None);
        assert_eq!(search::literal_anchor(r"[a-z]+"), None);
    }

    #[test]
    fn literal_fragments_collects_runs() {
        let got = search::literal_fragments(r"^rep(ort)?_\d{4}\.docx$");
        assert!(got.iter().any(|f| f == "rep"), "缺 rep：{got:?}");
        assert!(got.iter().any(|f| f == ".docx"), "缺 .docx：{got:?}");
        assert!(!got.iter().any(|f| f == "_"), "不该保留单字符片段：{got:?}");
        let got2 = search::literal_fragments(r"^alpha.*beta.*gamma$");
        assert_eq!(got2, vec!["alpha".to_string(), "beta".to_string(), "gamma".to_string()]);
        assert!(search::literal_fragments(r"\d+").is_empty());
        assert!(search::literal_fragments(r"[a-z]+").is_empty());
        assert!(search::literal_fragments(r"a\d+b").is_empty());
        assert!(search::literal_fragments(r"a\w+b").is_empty());
    }

    #[test]
    fn regex_with_word_boundary_cannot_be_compiled() {
        assert!(regex::Regex::compile(r"^rep\b-?\d+\.docx$").is_err());
    }

    #[test]
    fn split_path_handles_file_and_drive_root() {
        let (d, n) = index::split_path(r"C:\a\b.txt");
        assert_eq!(d, r"C:\a");
        assert_eq!(n, "b.txt");
        let (d2, n2) = index::split_path(r"C:\a");
        assert_eq!(d2, r"C:");
        assert_eq!(n2, "a");
    }

    #[test]
    fn escape_json_escapes_quotes_and_newlines() {
        assert_eq!(escape_json("a\"b\nc"), r#"a\"b\nc"#);
    }

    #[test]
    fn unknown_day_sentinel_matches_csharp() {
        assert_eq!(index::UNKNOWN_DAY, 65535);
    }

    #[test]
    fn edit_distance_rules() {
        assert!(search::edit_distance_le1("chrome", "chrome"));
        assert!(search::edit_distance_le1("chrme", "chrome"));
        assert!(search::edit_distance_le1("chorme", "chrome")); // 相邻换位
        assert!(search::edit_distance_le1("crome", "chrome"));
        assert!(!search::edit_distance_le1("abc", "xyz"));
        assert!(!search::edit_distance_le1("abcd", "xyz"));
    }

    // ── 二进制入参 ──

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
        let err = unsafe { parse_bin_docs(&buf, 1, b"abc") };
        assert!(err.is_err(), "越界必须被拒绝");
    }

    // ── 前缀删除工具 ──

    #[test]
    fn prefix_key_normalizes_separator_and_case() {
        assert_eq!(prefix_key("D:\\a").as_deref(), Some("d:\\a\\"));
        assert_eq!(prefix_key("D:\\a\\").as_deref(), Some("d:\\a\\"));
        assert_eq!(prefix_key("D:\\a\\\\").as_deref(), Some("d:\\a\\"));
        assert_eq!(prefix_key("D:/a").as_deref(), Some("d:\\a\\"));
        assert_eq!(prefix_key("  d:\\A\\B  ").as_deref(), Some("d:\\a\\b\\"));
        assert_ne!(prefix_key("d:\\a").unwrap(), prefix_key("d:\\ab").unwrap());
    }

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

    #[test]
    fn prefix_bounds_are_tight() {
        let (lo, hi) = prefix_bounds("d:\\a\\").unwrap();
        assert_eq!(lo, "d:\\a\\");
        assert_eq!(hi, String::from("d:\\a]"));
        assert!(lo <= String::from("d:\\a\\b.txt") && String::from("d:\\a\\b.txt") < hi);
        assert!(lo <= String::from("d:\\a\\") && String::from("d:\\a\\") < hi);
        assert!(!(lo <= String::from("d:\\ab\\x.txt") && String::from("d:\\ab\\x.txt") < hi));
        assert!(!(lo <= String::from("d:\\a") && String::from("d:\\a") < hi));
    }

    // ── 真索引闭环 ──

    fn stats_docs() -> u64 {
        let text = call_buf(unsafe { ipidx_stats() });
        let v = json::parse(&text).unwrap();
        v.get("docs").and_then(|x| x.as_u64()).unwrap_or(u64::MAX)
    }

    #[test]
    fn prefix_delete_removes_subtree_but_spares_sibling_prefix() {
        let _serial = serial();
        let dir = open_tmp("prefix");
        let rc = unsafe { ipidx_open(dir.as_ptr(), dir.len()) };
        assert_eq!(rc, 0, "open 失败：{}", call_buf(unsafe { ipidx_last_error() }));

        let mut json_docs = String::from("[");
        json_docs.push_str(r#"{"p":"D:\\a","d":1}"#);
        json_docs.push_str(r#",{"p":"D:\\a\\sub","d":1}"#);
        for i in 0..200 {
            json_docs.push_str(&format!(r#",{{"p":"D:\\a\\sub\\f{i:03}.txt"}}"#));
        }
        json_docs.push_str(r#",{"p":"D:\\ab","d":1}"#);
        for i in 0..3 {
            json_docs.push_str(&format!(r#",{{"p":"D:\\ab\\g{i}.txt"}}"#));
        }
        json_docs.push(']');
        let n = unsafe { ipidx_add_docs(json_docs.as_ptr(), json_docs.len()) };
        assert_eq!(n, 206, "写入失败：{}", call_buf(unsafe { ipidx_last_error() }));
        assert_eq!(unsafe { ipidx_commit() }, 0, "commit 失败：{}", call_buf(unsafe { ipidx_last_error() }));
        assert_eq!(stats_docs(), 206);

        let prefixes = r#"["d:\\a\\"]"#;
        assert_eq!(
            unsafe { ipidx_delete_prefix(prefixes.as_ptr(), prefixes.len()) },
            1,
            "前缀删除失败：{}",
            call_buf(unsafe { ipidx_last_error() })
        );
        assert_eq!(unsafe { ipidx_commit() }, 0);
        assert_eq!(stats_docs(), 5, "前缀删除之后应当只剩相邻前缀的 3 个文件 + 2 条目录记录");

        let spec = r#"{"terms":["f123"]}"#;
        let hits = call_buf(unsafe { ipidx_search(spec.as_ptr(), spec.len(), 10) });
        assert!(hits.contains("\"total\":0"), "旧子树里的文件仍能搜到：{hits}");
        let spec2 = r#"{"terms":["g1"]}"#;
        let hits2 = call_buf(unsafe { ipidx_search(spec2.as_ptr(), spec2.len(), 10) });
        assert!(hits2.contains("\"total\":1"), "相邻前缀被牵连了：{hits2}");

        let bad = r#"["", "   ", "d:\\", "\\\\"]"#;
        assert_eq!(unsafe { ipidx_delete_prefix(bad.as_ptr(), bad.len()) }, 0);
        assert_eq!(unsafe { ipidx_commit() }, 0);
        assert_eq!(stats_docs(), 5);

        assert_eq!(unsafe { ipidx_close() }, 0);
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn content_index_roundtrip() {
        let _serial = serial();
        let dir = open_tmp("content");
        let dir_text = dir.clone();
        let rc = unsafe { ipidx_content_open(dir_text.as_ptr(), dir_text.len()) };
        assert_eq!(rc, 0, "open 失败：{}", call_buf(unsafe { ipidx_last_error() }));

        let docs = r#"[{"p":"D:\\tmp\\年度总结报告.docx","x":"docx","t":9000,"s":2048,"c":"本季度销售额同比增长百分之二十，主要来自华东区。"}]"#;
        let n = unsafe { ipidx_content_add_docs(docs.as_ptr(), docs.len()) };
        assert_eq!(n, 1, "写入失败：{}", call_buf(unsafe { ipidx_last_error() }));
        assert_eq!(unsafe { ipidx_content_commit() }, 0, "commit 失败：{}", call_buf(unsafe { ipidx_last_error() }));

        let spec = r#"{"terms":["销售额"]}"#;
        let json = call_buf(unsafe { ipidx_content_search(spec.as_ptr(), spec.len(), 10) });
        assert!(json.contains("\"ok\":true"), "查询失败：{json}");
        assert!(json.contains("年度总结报告"), "没命中正文关键词：{json}");

        let paths = r#"["d:\\tmp\\年度总结报告.docx"]"#;
        assert_eq!(unsafe { ipidx_content_delete_paths(paths.as_ptr(), paths.len()) }, 1);
        assert_eq!(unsafe { ipidx_content_commit() }, 0);
        let json2 = call_buf(unsafe { ipidx_content_search(spec.as_ptr(), spec.len(), 10) });
        assert!(json2.contains("\"total\":0"), "删除后仍命中：{json2}");

        assert_eq!(unsafe { ipidx_content_close() }, 0);
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn open_same_dir_twice_returns_minus_six() {
        let _serial = serial();
        let dir = open_tmp("reopen");
        let rc = unsafe { ipidx_open(dir.as_ptr(), dir.len()) };
        assert_eq!(rc, 0);
        let rc2 = unsafe { ipidx_open(dir.as_ptr(), dir.len()) };
        assert_eq!(rc2, -6, "同目录未关闭再开必须 -6：{}", call_buf(unsafe { ipidx_last_error() }));
        assert_eq!(unsafe { ipidx_close() }, 0);
        let rc3 = unsafe { ipidx_open(dir.as_ptr(), dir.len()) };
        assert_eq!(rc3, 0);
        assert_eq!(unsafe { ipidx_close() }, 0);
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn damaged_segment_fails_open_and_reopen_after_repair() {
        let _serial = serial();
        let dir = open_tmp("heal");
        assert_eq!(unsafe { ipidx_open(dir.as_ptr(), dir.len()) }, 0);
        let docs = r#"[{"p":"C:\\a\\one.txt","d":0,"s":10,"t":8000,"dp":2}]"#;
        assert_eq!(unsafe { ipidx_add_docs(docs.as_ptr(), docs.len()) }, 1);
        assert_eq!(unsafe { ipidx_commit() }, 0);
        assert_eq!(unsafe { ipidx_close() }, 0);

        // 删掉任意一个段文件后打开必须失败（自愈逻辑据此判定"索引损坏"）
        let mut victim: Option<PathBuf> = None;
        for e in std::fs::read_dir(&dir).unwrap().flatten() {
            let p = e.path();
            let ext = p.extension().and_then(|x| x.to_str()).unwrap_or("");
            if ext == "term" || ext == "store" || ext == "idx" {
                victim = Some(p);
                break;
            }
        }
        let victim = victim.expect("应当生成了段文件");
        std::fs::remove_file(&victim).unwrap();
        let broken = unsafe { ipidx_open(dir.as_ptr(), dir.len()) };
        assert_ne!(broken, 0, "缺段文件时打开必须失败");
        let _ = call_buf(unsafe { ipidx_last_error() });

        // 清空目录后可以重新打开（自愈路径）
        for e in std::fs::read_dir(&dir).unwrap().flatten() {
            let _ = std::fs::remove_file(e.path());
        }
        let rc = unsafe { ipidx_open(dir.as_ptr(), dir.len()) };
        assert_eq!(rc, 0);
        assert_eq!(unsafe { ipidx_close() }, 0);
        let _ = std::fs::remove_dir_all(&dir);
    }
}
