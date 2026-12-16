//! 查询规划与执行：把业务查询规格翻译成倒排/过滤原语，并在段上求值。
//!
//! 口径与原设计保持一致：索引层只负责「宁可多召回、不要漏」的候选窗口，
//! 2-gram AND、去锚去边界后的正则、字面量片段预筛都是超集；精确语义复核与最终打分
//! 在 C# 侧（`QbarSpecFilter` / `QbarNameScore`）。
//!
//! 打分：每个命中的词条按 IDF 累加（字段倒排是 Basic 记录，没有词频/长度归一），
//! `词命中文件名` 的支路整体乘 4.0 —— 与原引擎的 `BoostQuery(4.0)` 口径一致。

#![allow(dead_code)]

use std::collections::HashMap;
use std::sync::Arc;

use crate::index::*;
use crate::regex::Regex;

// ─────────────────────────── 段条目（段 + 墓碑） ───────────────────────────

pub struct SegEntry {
    pub seg: Arc<Segment>,
    pub deleted: Vec<u32>,
    bits: Vec<u64>,
}

impl SegEntry {
    pub fn new(seg: Arc<Segment>, mut deleted: Vec<u32>) -> SegEntry {
        deleted.retain(|&d| d < seg.num_docs);
        deleted.sort_unstable();
        deleted.dedup();
        let n = seg.num_docs as usize;
        let mut bits = vec![0u64; n.div_ceil(64)];
        for &d in &deleted {
            let d = d as usize;
            bits[d / 64] |= 1u64 << (d % 64);
        }
        SegEntry { seg, deleted, bits }
    }

    pub fn live_count(&self) -> u32 {
        self.seg.num_docs.saturating_sub(self.deleted.len() as u32)
    }

    #[inline]
    pub fn is_live(&self, d: u32) -> bool {
        let d = d as usize;
        if d >= self.seg.num_docs as usize {
            return false;
        }
        self.bits[d / 64] & (1u64 << (d % 64)) == 0
    }

    /// 标记一条文档为已删除；返回是否为新标记（原先未删）。
    pub fn mark_deleted(&mut self, d: u32) -> bool {
        if d >= self.seg.num_docs || !self.is_live(d) {
            return false;
        }
        let x = d as usize;
        self.bits[x / 64] |= 1u64 << (x % 64);
        self.deleted.push(d);
        true
    }

    /// 提交前整理删除列表（调用 mark_deleted 之后用）。
    pub fn normalize(&mut self) {
        self.deleted.sort_unstable();
        self.deleted.dedup();
    }
}

// ─────────────────────────── 规格 ───────────────────────────

#[derive(Clone, Debug)]
pub struct SearchSpec {
    pub terms: Vec<String>,
    pub phrases: Vec<String>,
    pub neg: Vec<String>,
    pub ext: Vec<String>,
    pub negext: Vec<String>,
    pub path: Vec<String>,
    pub negpath: Vec<String>,
    pub minsize: i64,
    pub maxsize: i64,
    pub minday: i64,
    pub maxday: i64,
    pub files: bool,
    pub dirs: bool,
    pub glob: String,
    pub regex: String,
    pub freshday: i64,
    pub facets: bool,
    pub sort: String,
    pub desc: bool,
}

impl Default for SearchSpec {
    fn default() -> Self {
        SearchSpec {
            terms: Vec::new(),
            phrases: Vec::new(),
            neg: Vec::new(),
            ext: Vec::new(),
            negext: Vec::new(),
            path: Vec::new(),
            negpath: Vec::new(),
            minsize: -1,
            maxsize: -1,
            minday: -1,
            maxday: -1,
            files: false,
            dirs: false,
            glob: String::new(),
            regex: String::new(),
            freshday: -1,
            facets: true,
            sort: String::new(),
            desc: true,
        }
    }
}

#[derive(Clone, Debug)]
pub struct ContentSpec {
    pub terms: Vec<String>,
    pub phrases: Vec<String>,
    pub ext: Vec<String>,
    pub negext: Vec<String>,
    pub path: Vec<String>,
    pub negpath: Vec<String>,
    pub minsize: i64,
    pub maxsize: i64,
    pub minday: i64,
    pub maxday: i64,
    pub files: bool,
    pub dirs: bool,
    pub sort: String,
    pub desc: bool,
}

impl Default for ContentSpec {
    fn default() -> Self {
        ContentSpec {
            terms: Vec::new(),
            phrases: Vec::new(),
            ext: Vec::new(),
            negext: Vec::new(),
            path: Vec::new(),
            negpath: Vec::new(),
            minsize: -1,
            maxsize: -1,
            minday: -1,
            maxday: -1,
            files: false,
            dirs: false,
            sort: "score".to_string(),
            desc: true,
        }
    }
}

// ─────────────────────────── 文本工具 ───────────────────────────

/// 查询词拆 gram：整串小写后按字符取 2-gram；单字符退化成 1-gram。
pub fn gram_terms_str(text: &str) -> Vec<String> {
    let lower = text.to_lowercase();
    let chars: Vec<char> = lower.chars().collect();
    if chars.is_empty() {
        return Vec::new();
    }
    if chars.len() == 1 {
        return vec![chars[0].to_string()];
    }
    chars.windows(2).map(|w| w.iter().collect()).collect()
}

/// 去掉一对最外层锚点（只去行首 `^` 与行尾未转义的 `$`）。剩余空串按 `"."` 处理。
pub fn strip_anchors(pat: &str) -> String {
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

/// glob（`*` / `?`）→ 正则源串。
pub fn glob_to_regex(pattern: &str) -> String {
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

/// `*.pdf` / `*.docx` 这种「通配 + 纯扩展名」的 glob → 扩展名；其它形状返回 None。
pub fn literal_ext_of_glob(glob: &str) -> Option<String> {
    let rest = glob.strip_prefix("*.")?;
    if rest.is_empty() || rest.len() > 16 {
        return None;
    }
    if !rest.chars().all(|c| c.is_ascii_alphanumeric()) {
        return None;
    }
    Some(rest.to_string())
}

/// 收集正则里所有长度 ≥2 的字面量片段（按出现顺序）。
/// 遇到 `\d \w \s \b`、字符类 `[...]`、量词 `{n,m}`、分组/选择符就断开当前串。
pub fn literal_fragments(pattern: &str) -> Vec<String> {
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
                        flush(&mut cur, &mut out);
                    }
                    i += 1;
                }
            }
            '[' => {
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

pub fn literal_anchor(pattern: &str) -> Option<String> {
    literal_fragments(pattern).into_iter().max_by_key(|f| f.chars().count())
}

// ─────────────────────────── 查询树 ───────────────────────────

#[derive(Clone)]
pub enum Q {
    All,
    Term { field: u8, term: String },
    Bool { must: Vec<Q>, should: Vec<Q>, must_not: Vec<Q> },
    Boost(Box<Q>, f32),
    SizeRange { lo: u64, hi: u64 },
    MtimeRange { lo: i64, hi: i64 },
    Regex { re: Regex, fragments: Vec<String> },
    Fuzzy1 { term: String },
}

fn term_q(field: u8, term: &str) -> Option<Q> {
    if term.is_empty() {
        None
    } else {
        Some(Q::Term { field, term: term.to_string() })
    }
}

pub fn gram_query(field: u8, text: &str) -> Option<Q> {
    let terms = gram_terms_str(text);
    match terms.len() {
        0 => None,
        1 => Some(Q::Term { field, term: terms.into_iter().next().unwrap() }),
        _ => Some(Q::Bool {
            must: terms.into_iter().map(|t| Q::Term { field, term: t }).collect(),
            should: Vec::new(),
            must_not: Vec::new(),
        }),
    }
}

/// 词命中「文件名 或 目录」。
pub fn name_or_dir(text: &str) -> Option<Q> {
    let a = gram_query(F_NAME, text);
    let b = gram_query(F_DIR, text);
    match (a, b) {
        (None, None) => None,
        (Some(q), None) | (None, Some(q)) => Some(q),
        (Some(a), Some(b)) => Some(Q::Bool {
            must: Vec::new(),
            should: vec![a, b],
            must_not: Vec::new(),
        }),
    }
}

pub struct Parts {
    pub term_clauses: Vec<Q>,
    pub name_clauses: Vec<Q>,
    pub filters: Vec<Q>,
    pub negatives: Vec<Q>,
}

pub fn build_parts(spec: &SearchSpec) -> Result<Parts, String> {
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
        if let Some(q) = name_or_dir(t) {
            parts.term_clauses.push(q);
        }
        if let Some(q) = gram_query(F_NAME, t) {
            parts.name_clauses.push(q);
        }
    }

    for t in &spec.neg {
        let t = t.trim();
        if t.is_empty() {
            continue;
        }
        if let Some(q) = name_or_dir(t) {
            parts.negatives.push(q);
        }
    }

    if !spec.ext.is_empty() {
        let clauses: Vec<Q> = spec
            .ext
            .iter()
            .map(|e| e.trim().to_lowercase())
            .filter(|e| !e.is_empty())
            .filter_map(|e| term_q(F_EXT, &e))
            .collect();
        if !clauses.is_empty() {
            parts.filters.push(Q::Bool { must: Vec::new(), should: clauses, must_not: Vec::new() });
        }
    }

    for e in &spec.negext {
        let e = e.trim().to_lowercase();
        if let Some(q) = term_q(F_EXT, &e) {
            parts.negatives.push(q);
        }
    }

    for p in &spec.path {
        let p = p.trim();
        if p.is_empty() {
            continue;
        }
        if let Some(q) = name_or_dir(p) {
            parts.filters.push(q);
        }
    }

    for p in &spec.negpath {
        let p = p.trim();
        if p.is_empty() {
            continue;
        }
        if let Some(q) = name_or_dir(p) {
            parts.negatives.push(q);
        }
    }

    if spec.minsize >= 0 || spec.maxsize >= 0 {
        let lo = if spec.minsize >= 0 { spec.minsize as u64 } else { u64::MIN };
        let hi = if spec.maxsize >= 0 { spec.maxsize as u64 } else { u64::MAX };
        parts.filters.push(Q::SizeRange { lo, hi });
    }

    if spec.minday >= 0 || spec.maxday >= 0 {
        let lo = if spec.minday >= 0 { spec.minday } else { i64::MIN };
        let hi = if spec.maxday >= 0 { spec.maxday } else { UNKNOWN_DAY - 1 };
        parts.filters.push(Q::MtimeRange { lo, hi });
    }

    if spec.files && !spec.dirs {
        if let Some(q) = term_q(F_ISDIR, "0") {
            parts.filters.push(q);
        }
    } else if spec.dirs && !spec.files {
        if let Some(q) = term_q(F_ISDIR, "1") {
            parts.filters.push(q);
        }
    }

    if !spec.glob.trim().is_empty() {
        let glob = spec.glob.trim().to_lowercase();
        if let Some(ext) = literal_ext_of_glob(&glob) {
            if let Some(q) = term_q(F_EXT, &ext) {
                parts.filters.push(q);
            }
        } else {
            let pat = strip_anchors(&format!("^{}$", glob_to_regex(&glob)));
            match Regex::compile(&pat) {
                Ok(re) => {
                    let fragments = literal_fragments(&pat);
                    parts.filters.push(Q::Regex { re, fragments });
                }
                Err(e) => return Err(format!("wfn 通配无法下推：{e}")),
            }
        }
    }

    if !spec.regex.trim().is_empty() {
        let raw = spec.regex.trim();
        let stripped = strip_anchors(raw);
        match Regex::compile(&stripped) {
            Ok(re) => {
                let fragments = literal_fragments(&stripped);
                parts.filters.push(Q::Regex { re, fragments });
            }
            Err(_) => {
                let fragments = literal_fragments(raw);
                let mut clauses: Vec<Q> = Vec::new();
                for fragment in &fragments {
                    if let Some(q) = name_or_dir(fragment) {
                        clauses.push(q);
                    }
                }
                if clauses.is_empty() {
                    return Err(format!("正则超出索引能力且无字面量可预筛：{raw}"));
                }
                parts.filters.push(Q::Bool { must: clauses, should: Vec::new(), must_not: Vec::new() });
            }
        }
    }

    Ok(parts)
}

pub fn assemble(parts: Parts) -> Q {
    let all_terms: Option<Q> = if parts.term_clauses.is_empty() {
        None
    } else {
        Some(Q::Bool { must: parts.term_clauses, should: Vec::new(), must_not: Vec::new() })
    };

    let gated: Q = if parts.name_clauses.is_empty() {
        all_terms.unwrap_or(Q::All)
    } else {
        let name_only = Q::Bool { must: parts.name_clauses, should: Vec::new(), must_not: Vec::new() };
        let base = all_terms.unwrap_or(Q::All);
        Q::Bool {
            must: Vec::new(),
            should: vec![Q::Boost(Box::new(name_only), 4.0), base],
            must_not: Vec::new(),
        }
    };

    let mut must: Vec<Q> = vec![gated];
    if !parts.filters.is_empty() {
        must.push(Q::Bool { must: parts.filters, should: Vec::new(), must_not: Vec::new() });
    }
    Q::Bool { must, should: Vec::new(), must_not: parts.negatives }
}

/// 拼音检索的查询树：只匹配 `pinyin` / `pinyin_initials`，其余谓词（ext / size / 文件）照旧下推。
pub fn build_pinyin_query(spec: &SearchSpec) -> Q {
    let mut must: Vec<Q> = Vec::new();
    for t in spec.terms.iter().chain(spec.phrases.iter()) {
        let t = t.trim();
        if t.is_empty() {
            continue;
        }
        let a = gram_query(F_PINYIN, t);
        let b = gram_query(F_PINIT, t);
        let q = match (a, b) {
            (None, None) => None,
            (Some(x), None) | (None, Some(x)) => Some(x),
            (Some(x), Some(y)) => Some(Q::Bool {
                must: Vec::new(),
                should: vec![Q::Boost(Box::new(x), 1.0), y],
                must_not: Vec::new(),
            }),
        };
        if let Some(q) = q {
            must.push(q);
        }
    }
    let mut ext_clauses: Vec<Q> = Vec::new();
    for e in &spec.ext {
        let e = e.trim().to_lowercase();
        if let Some(q) = term_q(F_EXT, &e) {
            ext_clauses.push(q);
        }
    }
    if !ext_clauses.is_empty() {
        must.push(Q::Bool { must: Vec::new(), should: ext_clauses, must_not: Vec::new() });
    }
    if spec.minsize >= 0 || spec.maxsize >= 0 {
        let lo = if spec.minsize >= 0 { spec.minsize as u64 } else { u64::MIN };
        let hi = if spec.maxsize >= 0 { spec.maxsize as u64 } else { u64::MAX };
        must.push(Q::SizeRange { lo, hi });
    }
    if spec.files && !spec.dirs {
        if let Some(q) = term_q(F_ISDIR, "0") {
            must.push(q);
        }
    }
    if must.is_empty() {
        Q::All
    } else {
        Q::Bool { must, should: Vec::new(), must_not: Vec::new() }
    }
}

/// 模糊兜底第一段：查询词每个非空白字符做 1-gram AND（只看文件名）。
pub fn build_fuzzy_query(spec: &SearchSpec) -> Result<Q, String> {
    let mut parts = build_parts(spec)?;
    parts.term_clauses.clear();
    parts.name_clauses.clear();
    let mut chars: Vec<Q> = Vec::new();
    for t in spec.terms.iter().chain(spec.phrases.iter()) {
        for c in t.trim().to_lowercase().chars() {
            if c.is_whitespace() {
                continue;
            }
            chars.push(Q::Term { field: F_NAME, term: c.to_string() });
        }
    }
    parts.term_clauses = chars;
    Ok(assemble(parts))
}

/// 正文索引查询树。
pub fn build_content_query(spec: &ContentSpec) -> Q {
    let mut must: Vec<Q> = Vec::new();
    let mut must_not: Vec<Q> = Vec::new();

    for t in spec.terms.iter().chain(spec.phrases.iter()) {
        let t = t.trim();
        if t.is_empty() {
            continue;
        }
        if let Some(q) = gram_query(F_BODY, t) {
            must.push(q);
        }
    }

    if !spec.ext.is_empty() {
        let clauses: Vec<Q> = spec
            .ext
            .iter()
            .map(|e| e.trim().to_lowercase())
            .filter(|e| !e.is_empty())
            .filter_map(|e| term_q(F_EXT, &e))
            .collect();
        if !clauses.is_empty() {
            must.push(Q::Bool { must: Vec::new(), should: clauses, must_not: Vec::new() });
        }
    }

    for e in &spec.negext {
        let e = e.trim().to_lowercase();
        if let Some(q) = term_q(F_EXT, &e) {
            must_not.push(q);
        }
    }

    for p in &spec.path {
        let p = p.trim();
        if p.is_empty() {
            continue;
        }
        if let Some(q) = gram_query(F_PATH, p) {
            must.push(q);
        }
    }

    for p in &spec.negpath {
        let p = p.trim();
        if p.is_empty() {
            continue;
        }
        if let Some(q) = gram_query(F_PATH, p) {
            must_not.push(q);
        }
    }

    if spec.minsize >= 0 || spec.maxsize >= 0 {
        let lo = if spec.minsize < 0 { 0 } else { spec.minsize as u64 };
        let hi = if spec.maxsize < 0 { u64::MAX } else { spec.maxsize as u64 };
        must.push(Q::SizeRange { lo, hi });
    }

    if spec.minday >= 0 || spec.maxday >= 0 {
        let lo = if spec.minday < 0 { 0 } else { spec.minday };
        let hi = if spec.maxday < 0 { 60000 } else { spec.maxday };
        must.push(Q::MtimeRange { lo, hi });
    }

    if spec.files && !spec.dirs {
        if let Some(q) = term_q(F_ISDIR, "0") {
            must.push(q);
        }
    }
    if spec.dirs && !spec.files {
        if let Some(q) = term_q(F_ISDIR, "1") {
            must.push(q);
        }
    }

    if must.is_empty() && must_not.is_empty() {
        return Q::All;
    }
    if must.is_empty() {
        // 只有否定条件：等价于「全量减去被否定的那部分」
        return Q::Bool { must: vec![Q::All], should: Vec::new(), must_not };
    }
    Q::Bool { must, should: Vec::new(), must_not }
}

// ─────────────────────────── 求值 ───────────────────────────

struct MatchSet {
    ids: Vec<u32>,
    scores: Vec<f32>,
}

impl MatchSet {
    fn empty() -> MatchSet {
        MatchSet { ids: Vec::new(), scores: Vec::new() }
    }
}

pub struct EvalCtx<'a> {
    pub segs: &'a [SegEntry],
    pub total_docs: u64,
    idf: HashMap<(u8, String), f32>,
}

impl<'a> EvalCtx<'a> {
    fn idf(&mut self, field: u8, term: &str) -> f32 {
        let key = (field, term.to_string());
        if let Some(v) = self.idf.get(&key) {
            return *v;
        }
        let total = self.total_docs as f32;
        let mut df: f32 = 0.0;
        for s in self.segs {
            df += s.seg.doc_freq(field, term) as f32;
        }
        let v = if total <= 0.0 {
            0.0
        } else {
            (1.0 + (total - df + 0.5) / (df + 0.5)).ln().max(0.0)
        };
        self.idf.insert(key, v);
        v
    }
}

fn all_live(seg: &SegEntry) -> MatchSet {
    let n = seg.seg.num_docs;
    let mut ids = Vec::with_capacity(seg.live_count() as usize);
    for d in 0..n {
        if seg.is_live(d) {
            ids.push(d);
        }
    }
    let scores = vec![0.0f32; ids.len()];
    MatchSet { ids, scores }
}

fn intersect_add(a: MatchSet, b: MatchSet) -> MatchSet {
    let mut ids = Vec::with_capacity(a.ids.len().min(b.ids.len()));
    let mut scores = Vec::with_capacity(a.ids.len().min(b.ids.len()));
    let (mut i, mut j) = (0usize, 0usize);
    while i < a.ids.len() && j < b.ids.len() {
        let (x, y) = (a.ids[i], b.ids[j]);
        if x < y {
            i += 1;
        } else if x > y {
            j += 1;
        } else {
            ids.push(x);
            scores.push(a.scores[i] + b.scores[j]);
            i += 1;
            j += 1;
        }
    }
    MatchSet { ids, scores }
}

fn union_add(a: MatchSet, b: MatchSet) -> MatchSet {
    let mut ids = Vec::with_capacity(a.ids.len() + b.ids.len());
    let mut scores = Vec::with_capacity(a.ids.len() + b.ids.len());
    let (mut i, mut j) = (0usize, 0usize);
    while i < a.ids.len() && j < b.ids.len() {
        let (x, y) = (a.ids[i], b.ids[j]);
        if x < y {
            ids.push(x);
            scores.push(a.scores[i]);
            i += 1;
        } else if x > y {
            ids.push(y);
            scores.push(b.scores[j]);
            j += 1;
        } else {
            ids.push(x);
            scores.push(a.scores[i] + b.scores[j]);
            i += 1;
            j += 1;
        }
    }
    while i < a.ids.len() {
        ids.push(a.ids[i]);
        scores.push(a.scores[i]);
        i += 1;
    }
    while j < b.ids.len() {
        ids.push(b.ids[j]);
        scores.push(b.scores[j]);
        j += 1;
    }
    MatchSet { ids, scores }
}

/// 给 a 里那些也出现在 b 里的文档加分（b 里多出来的文档不进入结果）。
fn add_scores_matching(a: MatchSet, b: MatchSet) -> MatchSet {
    let mut scores = a.scores;
    let (mut i, mut j) = (0usize, 0usize);
    while i < a.ids.len() && j < b.ids.len() {
        let (x, y) = (a.ids[i], b.ids[j]);
        if x < y {
            i += 1;
        } else if x > y {
            j += 1;
        } else {
            scores[i] += b.scores[j];
            i += 1;
            j += 1;
        }
    }
    MatchSet { ids: a.ids, scores }
}

fn subtract(a: MatchSet, b_ids: &[u32]) -> MatchSet {
    let mut ids = Vec::with_capacity(a.ids.len());
    let mut scores = Vec::with_capacity(a.scores.len());
    let mut j = 0usize;
    for (k, &id) in a.ids.iter().enumerate() {
        while j < b_ids.len() && b_ids[j] < id {
            j += 1;
        }
        if j < b_ids.len() && b_ids[j] == id {
            continue;
        }
        ids.push(id);
        scores.push(a.scores[k]);
    }
    MatchSet { ids, scores }
}

/// Damerau-Levenshtein（相邻换位算 1 次编辑）距离 ≤ 1 的判定。
pub fn edit_distance_le1(a: &str, b: &str) -> bool {
    let a: Vec<char> = a.chars().collect();
    let b: Vec<char> = b.chars().collect();
    let (la, lb) = (a.len(), b.len());
    if la.abs_diff(lb) > 1 {
        return false;
    }
    if la == lb {
        let mut diffs: Vec<usize> = Vec::new();
        for i in 0..la {
            if a[i] != b[i] {
                diffs.push(i);
                if diffs.len() > 2 {
                    return false;
                }
            }
        }
        if diffs.is_empty() || diffs.len() == 1 {
            return true;
        }
        // 恰有两处不同：只有相邻换位才算距离 1
        return diffs[1] == diffs[0] + 1 && a[diffs[0]] == b[diffs[1]] && a[diffs[1]] == b[diffs[0]];
    }
    let (short, long) = if la < lb { (&a, &b) } else { (&b, &a) };
    let (mut i, mut j, mut skipped) = (0usize, 0usize, false);
    while i < short.len() && j < long.len() {
        if short[i] == long[j] {
            i += 1;
            j += 1;
        } else {
            if skipped {
                return false;
            }
            skipped = true;
            j += 1;
        }
    }
    true
}

fn eval(q: &Q, seg: &SegEntry, ctx: &mut EvalCtx) -> MatchSet {
    match q {
        Q::All => all_live(seg),
        Q::Term { field, term } => {
            let idf = ctx.idf(*field, term);
            let postings = seg.seg.postings(*field, term);
            let mut ids = Vec::with_capacity(postings.len());
            for d in postings {
                if seg.is_live(d) {
                    ids.push(d);
                }
            }
            let scores = vec![idf; ids.len()];
            MatchSet { ids, scores }
        }
        Q::Boost(inner, factor) => {
            let mut m = eval(inner, seg, ctx);
            for s in &mut m.scores {
                *s *= *factor;
            }
            m
        }
        Q::Bool { must, should, must_not } => {
            let mut acc: Option<MatchSet> = None;
            if !must.is_empty() {
                for child in must {
                    let m = eval(child, seg, ctx);
                    acc = Some(match acc {
                        None => m,
                        Some(a) => intersect_add(a, m),
                    });
                }
                for child in should {
                    let m = eval(child, seg, ctx);
                    let a = acc.take().unwrap_or_else(MatchSet::empty);
                    acc = Some(add_scores_matching(a, m));
                }
            } else if !should.is_empty() {
                for child in should {
                    let m = eval(child, seg, ctx);
                    acc = Some(match acc {
                        None => m,
                        Some(a) => union_add(a, m),
                    });
                }
            } else {
                acc = Some(all_live(seg));
            }
            let mut out = acc.unwrap_or_else(MatchSet::empty);
            for child in must_not {
                let m = eval(child, seg, ctx);
                if !m.ids.is_empty() {
                    out = subtract(out, &m.ids);
                }
            }
            out
        }
        Q::SizeRange { lo, hi } => range_match(seg, |rec| rec.size >= *lo && rec.size <= *hi),
        Q::MtimeRange { lo, hi } => range_match(seg, |rec| rec.mtime >= *lo && rec.mtime <= *hi),
        Q::Regex { re, fragments } => {
            let mut ids: Vec<u32> = Vec::new();
            for (term, post_abs, count) in seg.seg.iter_terms(F_NAME_RAW) {
                if !fragments.is_empty() {
                    let mut all_in = true;
                    for frag in fragments {
                        if !contains_bytes(term, frag.as_bytes()) {
                            all_in = false;
                            break;
                        }
                    }
                    if !all_in {
                        continue;
                    }
                }
                let Ok(text) = std::str::from_utf8(term) else { continue };
                if !re.is_match(text) {
                    continue;
                }
                for d in seg.seg.decode_postings(post_abs, count) {
                    if seg.is_live(d) {
                        ids.push(d);
                    }
                }
            }
            ids.sort_unstable();
            ids.dedup();
            let scores = vec![1.0f32; ids.len()];
            MatchSet { ids, scores }
        }
        Q::Fuzzy1 { term } => {
            let mut ids: Vec<u32> = Vec::new();
            for (cand, post_abs, count) in seg.seg.iter_terms(F_NAME_RAW) {
                let Ok(text) = std::str::from_utf8(cand) else { continue };
                if !edit_distance_le1(text, term) {
                    continue;
                }
                for d in seg.seg.decode_postings(post_abs, count) {
                    if seg.is_live(d) {
                        ids.push(d);
                    }
                }
            }
            ids.sort_unstable();
            ids.dedup();
            let scores = vec![1.0f32; ids.len()];
            MatchSet { ids, scores }
        }
    }
}

fn contains_bytes(hay: &[u8], needle: &[u8]) -> bool {
    if needle.is_empty() {
        return true;
    }
    if needle.len() > hay.len() {
        return false;
    }
    hay.windows(needle.len()).any(|w| w == needle)
}

fn range_match(seg: &SegEntry, pred: impl Fn(&DocRecordRef<'_>) -> bool) -> MatchSet {
    let mut ids = Vec::new();
    for d in 0..seg.seg.num_docs {
        if !seg.is_live(d) {
            continue;
        }
        let Some(rec) = seg.seg.record(d) else { continue };
        if pred(&rec) {
            ids.push(d);
        }
    }
    let scores = vec![0.0f32; ids.len()];
    MatchSet { ids, scores }
}

// ─────────────────────────── 汇总：排序 / 窗口 / 分面 ───────────────────────────

pub struct HitRow {
    pub path: String,
    pub isdir: u8,
    pub size: u64,
    pub day: i64,
}

struct Cand {
    key: f64,
    si: u32,
    doc: u32,
}

pub struct QueryResult {
    pub hits: Vec<HitRow>,
    pub facets: Vec<(String, u64)>,
}

const FACET_EXT_LIMIT: usize = 30;
const HISTOGRAM_BUCKETS: i64 = 8;

type FacetMaps = (HashMap<String, u64>, u64, u64, u64); // 扩展名计数、dir、file、fresh

fn collect_facets(
    seg: &SegEntry,
    ids: &[u32],
    freshday: i64,
    maps: &mut FacetMaps,
) {
    let (ext_map, dirs, files, fresh) = maps;
    let fresh_hi = freshday + HISTOGRAM_BUCKETS;
    for &d in ids {
        let Some(rec) = seg.seg.record(d) else { continue };
        if rec.isdir == 1 {
            *dirs += 1;
            *ext_map.entry("_none".to_string()).or_insert(0) += 1;
        } else {
            *files += 1;
            let (_, name) = split_path(rec.path);
            let ext = ext_of(&name, false);
            let label = if ext.is_empty() { "_none".to_string() } else { ext };
            *ext_map.entry(label).or_insert(0) += 1;
        }
        if freshday >= 0 && rec.mtime >= freshday && rec.mtime < fresh_hi {
            *fresh += 1;
        }
    }
}

#[allow(clippy::too_many_arguments)]
pub fn execute(
    segs: &[SegEntry],
    q: &Q,
    limit: usize,
    sort: &str,
    desc: bool,
    facets_enabled: bool,
    freshday: i64,
) -> QueryResult {
    let total_docs: u64 = segs.iter().map(|s| s.live_count() as u64).sum();
    let mut ctx = EvalCtx { segs, total_docs, idf: HashMap::new() };

    let need_facets = facets_enabled;
    let mut facet_maps: FacetMaps = (HashMap::new(), 0, 0, 0);
    let mut cands: Vec<Cand> = Vec::new();

    for (si, seg) in segs.iter().enumerate() {
        let m = eval(q, seg, &mut ctx);
        if m.ids.is_empty() {
            continue;
        }
        if need_facets {
            collect_facets(seg, &m.ids, freshday, &mut facet_maps);
        }
        match sort {
            "size" => {
                for (k, &d) in m.ids.iter().enumerate() {
                    let size = seg.seg.record(d).map(|r| r.size).unwrap_or(0);
                    cands.push(Cand { key: size as f64, si: si as u32, doc: d });
                    let _ = k;
                }
            }
            "mtime" => {
                for &d in &m.ids {
                    let mtime = seg.seg.record(d).map(|r| r.mtime).unwrap_or(UNKNOWN_DAY);
                    cands.push(Cand { key: mtime as f64, si: si as u32, doc: d });
                }
            }
            _ => {
                for (k, &d) in m.ids.iter().enumerate() {
                    cands.push(Cand { key: m.scores[k] as f64, si: si as u32, doc: d });
                }
            }
        }
    }

    let score_order = !(sort == "size" || sort == "mtime");
    let cmp = move |a: &Cand, b: &Cand| -> std::cmp::Ordering {
        let base = if score_order || desc {
            b.key.partial_cmp(&a.key).unwrap_or(std::cmp::Ordering::Equal)
        } else {
            a.key.partial_cmp(&b.key).unwrap_or(std::cmp::Ordering::Equal)
        };
        base.then_with(|| (a.si, a.doc).cmp(&(b.si, b.doc)))
    };

    let take = limit.min(cands.len());
    if cands.len() > take {
        if take > 0 {
            cands.select_nth_unstable_by(take, &cmp);
            cands[..take].sort_unstable_by(&cmp);
        }
        cands.truncate(take);
    } else {
        cands.sort_unstable_by(&cmp);
    }

    let mut hits: Vec<HitRow> = Vec::with_capacity(cands.len());
    for c in &cands {
        let seg = &segs[c.si as usize];
        let Some(rec) = seg.seg.record(c.doc) else { continue };
        if rec.path.is_empty() {
            continue;
        }
        hits.push(HitRow {
            path: rec.path.to_string(),
            isdir: if rec.isdir == 1 { 1 } else { 0 },
            size: rec.size,
            day: if rec.mtime == UNKNOWN_DAY { -1 } else { rec.mtime },
        });
    }

    let mut facets: Vec<(String, u64)> = Vec::new();
    if facets_enabled {
        let (ext_map, dirs, files, _fresh) = &facet_maps;
        let mut ext_list: Vec<(String, u64)> = ext_map.iter().map(|(k, v)| (k.clone(), *v)).collect();
        ext_list.sort_by(|a, b| b.1.cmp(&a.1).then_with(|| a.0.cmp(&b.0)));
        ext_list.truncate(FACET_EXT_LIMIT);
        for (label, count) in ext_list {
            facets.push((label, count));
        }
        if *dirs > 0 {
            facets.push(("dir".to_string(), *dirs));
        }
        if *files > 0 {
            facets.push(("file".to_string(), *files));
        }
    }
    if freshday >= 0 {
        let fresh_count = if facets_enabled { facet_maps.3 } else { 0 };
        facets.push(("fresh".to_string(), fresh_count));
    }

    QueryResult { hits, facets }
}
