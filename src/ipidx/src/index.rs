//! 索引内核的落盘结构与读取端：
//!
//! 每个段（segment）由三个文件组成（同一个 `<id>` 前缀）：
//!   · `<id>.store` ：文档存储（完整路径、是否目录、字节数、修改日、深度），按写入顺序；
//!   · `<id>.idx`   ：文档记录在 `.store` 里的偏移表 + 尾部校验和（也是"缺一不可"的一环）；
//!   · `<id>.term`  ：倒排索引（按字段分组的字典 + 采样表 + delta 变长编码的文档号倒排链）。
//!
//! 三个文件都只追加写、打开后只读映射；删除文档只记墓碑（`meta.json` 里的删除区间），
//! 真正回收由后台段合并完成。段号单调递增，合并产生的新段用新号。

use std::collections::BTreeMap;
use std::path::Path;
use std::sync::Arc;

use crate::mmap::Map;

pub const KIND_NAME: u8 = 0;
pub const KIND_CONTENT: u8 = 1;

/// 「不知道修改时间」的哨兵值，与 C# 的 `QbarSyntaxValues.UnknownDay` 对齐
/// （`ushort.MaxValue` = 65535；ToDay 会把真实日期夹到 65534 以内）。
pub const UNKNOWN_DAY: i64 = 65535;

// 字段编号（同一个编号在文件名索引与正文索引里尽量复用，读取端按 schema 区分含义）
pub const F_PATH: u8 = 0; // ngram 1-2
pub const F_PATHID: u8 = 1; // raw（小写全路径）
pub const F_NAME: u8 = 2; // ngram 1-2
pub const F_NAME_RAW: u8 = 3; // raw（小写文件名）
pub const F_DIR: u8 = 4; // ngram 1-2
pub const F_EXT: u8 = 5; // raw（小写扩展名）
pub const F_ISDIR: u8 = 6; // "0" / "1"
pub const F_PINYIN: u8 = 7; // ngram 1-2
pub const F_PINIT: u8 = 8; // ngram 1-2
pub const F_BODY: u8 = 9; // ngram 2-3

pub const FIELD_COUNT: usize = 10;

// ─────────────────────────── 基础编码 ───────────────────────────

#[inline]
pub fn read_u32(b: &[u8], off: usize) -> u32 {
    u32::from_le_bytes([b[off], b[off + 1], b[off + 2], b[off + 3]])
}

#[inline]
pub fn read_u64(b: &[u8], off: usize) -> u64 {
    u64::from_le_bytes([
        b[off],
        b[off + 1],
        b[off + 2],
        b[off + 3],
        b[off + 4],
        b[off + 5],
        b[off + 6],
        b[off + 7],
    ])
}

#[inline]
pub fn read_i64(b: &[u8], off: usize) -> i64 {
    read_u64(b, off) as i64
}

pub fn push_varint(out: &mut Vec<u8>, mut v: u64) {
    loop {
        let byte = (v & 0x7F) as u8;
        v >>= 7;
        if v == 0 {
            out.push(byte);
            break;
        }
        out.push(byte | 0x80);
    }
}

#[inline]
pub fn read_varint(b: &[u8], pos: &mut usize) -> Option<u64> {
    let mut result = 0u64;
    let mut shift = 0u32;
    loop {
        if *pos >= b.len() {
            return None;
        }
        let byte = b[*pos];
        *pos += 1;
        result |= ((byte & 0x7F) as u64) << shift;
        if byte & 0x80 == 0 {
            return Some(result);
        }
        shift += 7;
        if shift >= 64 {
            return None;
        }
    }
}

/// 64 位 FNV-1a 校验和：段文件损坏/截断时在打开阶段就能发现，而不是搜出垃圾。
pub fn fnv1a64(data: &[u8]) -> u64 {
    let mut h: u64 = 0xcbf2_9ce4_8422_2325;
    for &b in data {
        h ^= b as u64;
        h = h.wrapping_mul(0x0000_0100_0000_01b3);
    }
    h
}

// ─────────────────────────── 路径与分词 ───────────────────────────

pub fn split_path(path: &str) -> (String, String) {
    match path.rfind(['\\', '/']) {
        Some(i) => (path[..i].to_string(), path[i + 1..].to_string()),
        None => (String::new(), path.to_string()),
    }
}

/// 扩展名（小写、无点；目录、无点、点结尾一律空串）—— 与写入端和查询端的口径一致。
pub fn ext_of(name: &str, is_dir: bool) -> String {
    if is_dir {
        return String::new();
    }
    match name.rfind('.') {
        Some(i) if i + 1 < name.len() => name[i + 1..].to_lowercase(),
        _ => String::new(),
    }
}

/// 文档侧 ngram（闭区间 `min..=max`，按字符窗口），输入应为已小写文本。
pub fn push_grams(lower: &str, min: usize, max: usize, out: &mut Vec<String>) {
    let cs: Vec<char> = lower.chars().collect();
    for i in 0..cs.len() {
        for len in min..=max {
            if i + len > cs.len() {
                break;
            }
            out.push(cs[i..i + len].iter().collect());
        }
    }
}

// ─────────────────────────── 文档与段构建 ───────────────────────────

#[derive(Clone, Debug)]
pub struct DocRec {
    pub path: String,
    pub isdir: u8,
    pub size: u64,
    pub mtime: i64,
    pub depth: u32,
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum Kind {
    Name,
    Content,
}

impl Kind {
    pub fn code(self) -> u8 {
        match self {
            Kind::Name => KIND_NAME,
            Kind::Content => KIND_CONTENT,
        }
    }
}

pub struct Builder {
    pub kind: Kind,
    pub docs: Vec<DocRec>,
    postings: BTreeMap<(u8, String), Vec<u32>>,
}

impl Builder {
    pub fn new(kind: Kind) -> Builder {
        Builder { kind, docs: Vec::new(), postings: BTreeMap::new() }
    }

    pub fn is_empty(&self) -> bool {
        self.docs.is_empty()
    }

    pub fn len(&self) -> usize {
        self.docs.len()
    }

    #[inline]
    fn add_term(&mut self, field: u8, term: String, docid: u32) {
        if term.is_empty() {
            return;
        }
        let v = self.postings.entry((field, term)).or_default();
        if v.last() != Some(&docid) {
            v.push(docid);
        }
    }

    fn add_grams(&mut self, field: u8, lower: &str, min: usize, max: usize, docid: u32) {
        let mut grams = Vec::new();
        push_grams(lower, min, max, &mut grams);
        for g in grams {
            self.add_term(field, g, docid);
        }
    }

    /// 文件名索引的一条文档（`day < 0` 映射到 `UNKNOWN_DAY`）。
    pub fn push_name(&mut self, p: &str, isdir: u8, size: u64, day: i64, depth: u64, py: &str, pi: &str) {
        let docid = self.docs.len() as u32;
        self.docs.push(DocRec {
            path: p.to_string(),
            isdir,
            size,
            mtime: if day < 0 { UNKNOWN_DAY } else { day },
            depth: depth.min(u32::MAX as u64) as u32,
        });
        let (parent, name) = split_path(p);
        let ext = ext_of(&name, isdir == 1);
        let path_lower = p.to_lowercase();
        let name_lower = name.to_lowercase();
        let dir_lower = parent.to_lowercase();
        self.add_grams(F_PATH, &path_lower, 1, 2, docid);
        self.add_term(F_PATHID, path_lower, docid);
        self.add_grams(F_NAME, &name_lower, 1, 2, docid);
        self.add_term(F_NAME_RAW, name_lower, docid);
        self.add_grams(F_DIR, &dir_lower, 1, 2, docid);
        self.add_term(F_EXT, ext, docid);
        self.add_term(F_ISDIR, if isdir == 1 { "1".to_string() } else { "0".to_string() }, docid);
        self.add_grams(F_PINYIN, &py.to_lowercase(), 1, 2, docid);
        self.add_grams(F_PINIT, &pi.to_lowercase(), 1, 2, docid);
    }

    /// 正文索引的一条文档（正文不落 `.store`，只进倒排；空正文也照常建一条记录）。
    pub fn push_content(&mut self, p: &str, ext: &str, isdir: u8, size: u64, day: i64, depth: u64, content: &str) {
        let docid = self.docs.len() as u32;
        self.docs.push(DocRec {
            path: p.to_string(),
            isdir,
            size,
            mtime: if day < 0 { UNKNOWN_DAY } else { day },
            depth: depth.min(u32::MAX as u64) as u32,
        });
        let path_lower = p.to_lowercase();
        self.add_grams(F_PATH, &path_lower, 1, 2, docid);
        self.add_term(F_PATHID, path_lower, docid);
        self.add_term(F_EXT, ext.to_lowercase(), docid);
        self.add_term(F_ISDIR, if isdir == 1 { "1".to_string() } else { "0".to_string() }, docid);
        self.add_grams(F_BODY, &content.to_lowercase(), 2, 3, docid);
    }

    /// 合并段时使用：文档记录与倒排都由调用方（按重映射后的新文档号）直接喂进来。
    pub fn push_preindexed(&mut self, rec: DocRec) -> u32 {
        let id = self.docs.len() as u32;
        self.docs.push(rec);
        id
    }

    pub fn add_preindexed_term(&mut self, field: u8, term: String, docid: u32) {
        if term.is_empty() {
            return;
        }
        self.postings.entry((field, term)).or_default().push(docid);
    }

    /// 把当前缓冲落成一个段的三份字节。
    pub fn build_files(&self, id: &str) -> Result<BuiltSegment, String> {
        let num_docs = self.docs.len() as u32;

        // ── .store 与 .idx ──
        let mut store: Vec<u8> = Vec::with_capacity(12 + self.docs.iter().map(|d| 33 + d.path.len()).sum::<usize>());
        store.extend_from_slice(b"IPSD");
        store.extend_from_slice(&1u32.to_le_bytes());
        store.extend_from_slice(&num_docs.to_le_bytes());
        let mut offsets: Vec<u64> = Vec::with_capacity(self.docs.len());
        for d in &self.docs {
            offsets.push(store.len() as u64);
            store.push(d.isdir);
            store.extend_from_slice(&d.size.to_le_bytes());
            store.extend_from_slice(&d.mtime.to_le_bytes());
            store.extend_from_slice(&d.depth.to_le_bytes());
            let pb = d.path.as_bytes();
            store.extend_from_slice(&(pb.len() as u32).to_le_bytes());
            store.extend_from_slice(pb);
        }
        let mut idx: Vec<u8> = Vec::with_capacity(12 + 8 * self.docs.len() + 8);
        idx.extend_from_slice(b"IPIX");
        idx.extend_from_slice(&1u32.to_le_bytes());
        idx.extend_from_slice(&num_docs.to_le_bytes());
        for off in &offsets {
            idx.extend_from_slice(&off.to_le_bytes());
        }
        let check = fnv1a64(&idx);
        idx.extend_from_slice(&check.to_le_bytes());

        // ── .term ──
        // 先按字段切分（BTreeMap 已按 (field, term) 字节序排好）
        struct FieldGroup<'a> {
            field: u8,
            terms: Vec<(&'a str, &'a Vec<u32>)>,
        }
        let mut groups: Vec<FieldGroup<'_>> = Vec::new();
        for ((field, term), docs) in &self.postings {
            if groups.last().map(|g| g.field) != Some(*field) {
                groups.push(FieldGroup { field: *field, terms: Vec::new() });
            }
            groups.last_mut().unwrap().terms.push((term.as_str(), docs));
        }

        let header_len = 20 + 21 * groups.len();
        let mut out: Vec<u8> = vec![0u8; header_len];
        let mut postings_blob: Vec<u8> = Vec::new();
        let mut descs: Vec<(u8, u32, u64, u64)> = Vec::with_capacity(groups.len());

        for g in &groups {
            let mut dict: Vec<u8> = Vec::new();
            let mut samples: Vec<u32> = Vec::new();
            for (i, (term, docs)) in g.terms.iter().enumerate() {
                if i % 64 == 0 {
                    samples.push(dict.len() as u32);
                }
                let post_rel = postings_blob.len();
                if post_rel > u32::MAX as usize {
                    return Err("段倒排体积超过 4GB 上限".to_string());
                }
                let mut prev: u32 = 0;
                for (k, &d) in docs.iter().enumerate() {
                    if k == 0 {
                        push_varint(&mut postings_blob, d as u64);
                    } else {
                        push_varint(&mut postings_blob, (d - prev) as u64);
                    }
                    prev = d;
                }
                let tb = term.as_bytes();
                dict.extend_from_slice(&(tb.len() as u32).to_le_bytes());
                dict.extend_from_slice(tb);
                dict.extend_from_slice(&(post_rel as u32).to_le_bytes());
                dict.extend_from_slice(&(docs.len() as u32).to_le_bytes());
            }
            samples.push(dict.len() as u32);

            let dict_base = out.len() as u64;
            out.extend_from_slice(&dict);
            let samples_off = out.len() as u64;
            for s in &samples {
                out.extend_from_slice(&s.to_le_bytes());
            }
            descs.push((g.field, g.terms.len() as u32, dict_base, samples_off));
        }
        let postings_base = out.len() as u64;
        out.extend_from_slice(&postings_blob);

        // 回填头与描述表
        out[0..4].copy_from_slice(b"IPTR");
        out[4..8].copy_from_slice(&1u32.to_le_bytes());
        out[8..12].copy_from_slice(&(groups.len() as u32).to_le_bytes());
        out[12..20].copy_from_slice(&postings_base.to_le_bytes());
        for (i, (field, count, dict_base, samples_off)) in descs.iter().enumerate() {
            let at = 20 + i * 21;
            out[at] = *field;
            out[at + 1..at + 5].copy_from_slice(&count.to_le_bytes());
            out[at + 5..at + 13].copy_from_slice(&dict_base.to_le_bytes());
            out[at + 13..at + 21].copy_from_slice(&samples_off.to_le_bytes());
        }

        Ok(BuiltSegment { id: id.to_string(), num_docs, store, idx, term: out })
    }
}

pub struct BuiltSegment {
    pub id: String,
    pub num_docs: u32,
    pub store: Vec<u8>,
    pub idx: Vec<u8>,
    pub term: Vec<u8>,
}

// ─────────────────────────── 段读取端 ───────────────────────────

#[derive(Debug, Clone)]
pub struct FieldDict {
    pub field: u8,
    pub count: u32,
    pub dict_start: usize,
    pub dict_end: usize,
    pub samples_start: usize,
}

pub struct Segment {
    pub id: String,
    pub num_docs: u32,
    store: Map,
    idx: Map,
    terms: Map,
    postings_base: usize,
    dicts: Vec<FieldDict>,
}

fn parse_entry(bytes: &[u8], off: usize) -> (&[u8], u32, u32) {
    let len = read_u32(bytes, off) as usize;
    let term = &bytes[off + 4..off + 4 + len];
    let post_rel = read_u32(bytes, off + 4 + len);
    let count = read_u32(bytes, off + 8 + len);
    (term, post_rel, count)
}

impl Segment {
    pub fn open(dir: &Path, id: &str, expected_docs: u32) -> Result<Segment, String> {
        let store = Map::open(&dir.join(format!("{id}.store")))
            .map_err(|e| format!("缺少或无法打开段文件 {id}.store：{e}"))?;
        let idx = Map::open(&dir.join(format!("{id}.idx")))
            .map_err(|e| format!("缺少或无法打开段文件 {id}.idx：{e}"))?;
        let terms = Map::open(&dir.join(format!("{id}.term")))
            .map_err(|e| format!("缺少或无法打开段文件 {id}.term：{e}"))?;

        {
            let sb = store.as_slice();
            if sb.len() < 12 || &sb[0..4] != b"IPSD" || read_u32(sb, 4) != 1 {
                return Err(format!("段文件 {id}.store 头部不合法（可能损坏）"));
            }
            if read_u32(sb, 8) != expected_docs {
                return Err(format!("段文件 {id}.store 文档数与元数据不一致"));
            }
        }
        {
            let ib = idx.as_slice();
            let expect_len = 12usize
                .checked_add((expected_docs as usize).checked_mul(8).unwrap_or(usize::MAX))
                .and_then(|v| v.checked_add(8))
                .ok_or_else(|| format!("段文件 {id}.idx 尺寸溢出"))?;
            if ib.len() != expect_len || ib.len() < 20 || &ib[0..4] != b"IPIX" || read_u32(ib, 4) != 1 {
                return Err(format!("段文件 {id}.idx 头部/长度不合法（可能损坏）"));
            }
            if read_u32(ib, 8) != expected_docs {
                return Err(format!("段文件 {id}.idx 文档数与元数据不一致"));
            }
            let stored = read_u64(ib, ib.len() - 8);
            if stored != fnv1a64(&ib[..ib.len() - 8]) {
                return Err(format!("段文件 {id}.idx 校验和不匹配（可能损坏）"));
            }
            let sl = store.as_slice().len();
            for d in 0..expected_docs as usize {
                let off = read_u64(ib, 12 + d * 8);
                if off > sl as u64 {
                    return Err(format!("段文件 {id}.idx 偏移越界（可能损坏）"));
                }
            }
        }

        let (postings_base, dicts) = {
            let tb = terms.as_slice();
            if tb.len() < 20 || &tb[0..4] != b"IPTR" || read_u32(tb, 4) != 1 {
                return Err(format!("段文件 {id}.term 头部不合法（可能损坏）"));
            }
            let num_fields = read_u32(tb, 8) as usize;
            let postings_base = read_u64(tb, 12) as usize;
            if 20usize.checked_add(num_fields.checked_mul(21).unwrap_or(usize::MAX)).map(|v| v > tb.len()).unwrap_or(true) {
                return Err(format!("段文件 {id}.term 描述表越界（可能损坏）"));
            }
            if postings_base > tb.len() {
                return Err(format!("段文件 {id}.term 倒排区偏移越界（可能损坏）"));
            }
            let mut dicts = Vec::with_capacity(num_fields);
            for i in 0..num_fields {
                let at = 20 + i * 21;
                let field = tb[at];
                let count = read_u32(tb, at + 1);
                let dict_start = read_u64(tb, at + 5) as usize;
                let samples_start = read_u64(tb, at + 13) as usize;
                let blocks = (count as usize).div_ceil(64);
                let samples_len = blocks + 1;
                if dict_start > tb.len() {
                    return Err(format!("段文件 {id}.term 字典偏移越界（可能损坏）"));
                }
                let samples_end = samples_start
                    .checked_add(samples_len * 4)
                    .ok_or_else(|| format!("段文件 {id}.term 采样表越界"))?;
                if samples_end > tb.len() {
                    return Err(format!("段文件 {id}.term 采样表越界（可能损坏）"));
                }
                let dict_end = dict_start + read_u32(tb, samples_start + blocks * 4) as usize;
                if dict_end > tb.len() || dict_end < dict_start {
                    return Err(format!("段文件 {id}.term 字典末端越界（可能损坏）"));
                }
                dicts.push(FieldDict { field, count, dict_start, dict_end, samples_start });
            }
            (postings_base, dicts)
        };

        Ok(Segment {
            id: id.to_string(),
            num_docs: expected_docs,
            store,
            idx,
            terms,
            postings_base,
            dicts,
        })
    }

    #[inline]
    fn sample_off(&self, fd: &FieldDict, block: usize) -> usize {
        let tb = self.terms.as_slice();
        fd.dict_start + read_u32(tb, fd.samples_start + block * 4) as usize
    }

    pub fn dict(&self, field: u8) -> Option<&FieldDict> {
        self.dicts.iter().find(|d| d.field == field)
    }

    /// 在某个字段的词条字典里精确查词：命中返回 (倒排链在 `.term` 文件里的绝对偏移, 文档数)。
    pub fn lookup(&self, field: u8, term: &str) -> Option<(usize, u32)> {
        let fd = self.dict(field)?;
        if fd.count == 0 {
            return None;
        }
        let tb = self.terms.as_slice();
        let target = term.as_bytes();
        let blocks = (fd.count as usize).div_ceil(64);
        // 二分“最后一个首词 <= target 的块”
        let mut lo = 0usize;
        let mut hi = blocks;
        while lo < hi {
            let mid = (lo + hi) / 2;
            let off = self.sample_off(fd, mid);
            let (t, _, _) = parse_entry(tb, off);
            if t <= target {
                lo = mid + 1;
            } else {
                hi = mid;
            }
        }
        if lo == 0 {
            return None;
        }
        let block = lo - 1;
        let mut off = self.sample_off(fd, block);
        let end = self.sample_off(fd, block + 1);
        while off < end {
            let (t, post_rel, count) = parse_entry(tb, off);
            match t.cmp(target) {
                std::cmp::Ordering::Less => {
                    off += 4 + t.len() + 8;
                }
                std::cmp::Ordering::Equal => {
                    return Some((self.postings_base + post_rel as usize, count));
                }
                std::cmp::Ordering::Greater => return None,
            }
        }
        None
    }

    pub fn decode_postings(&self, post_abs: usize, count: u32) -> Vec<u32> {
        let tb = self.terms.as_slice();
        let mut out = Vec::with_capacity(count as usize);
        let mut pos = post_abs;
        let mut cur = 0u32;
        for i in 0..count {
            let Some(v) = read_varint(tb, &mut pos) else { break };
            if i == 0 {
                cur = v as u32;
            } else {
                cur = cur.wrapping_add(v as u32);
            }
            out.push(cur);
        }
        out
    }

    /// 精确词条的倒排链（含墓碑，调用方负责过滤）。
    pub fn postings(&self, field: u8, term: &str) -> Vec<u32> {
        match self.lookup(field, term) {
            Some((abs, count)) => self.decode_postings(abs, count),
            None => Vec::new(),
        }
    }

    pub fn doc_freq(&self, field: u8, term: &str) -> u32 {
        match self.lookup(field, term) {
            Some((_, count)) => count,
            None => 0,
        }
    }

    /// 遍历某字段的全部词条（按字节序）：(词条, 倒排绝对偏移, 文档数)。
    pub fn iter_terms(&self, field: u8) -> TermIter<'_> {
        match self.dict(field) {
            Some(fd) => TermIter { seg: self, off: fd.dict_start, end: fd.dict_end },
            None => TermIter { seg: self, off: 0, end: 0 },
        }
    }

    /// 词条落在 [lower, upper) 区间内的全部文档号（升序去重）。按目录前缀删除用。
    pub fn postings_in_term_range(&self, field: u8, lower: &[u8], upper: &[u8]) -> Vec<u32> {
        let mut docs: Vec<u32> = Vec::new();
        for (term, post_abs, count) in self.iter_terms(field) {
            if term >= upper {
                break;
            }
            if term < lower {
                continue;
            }
            docs.extend(self.decode_postings(post_abs, count));
        }
        docs.sort_unstable();
        docs.dedup();
        docs
    }

    /// 读取某条文档的记录（借用 `.store` 里的路径切片，不复制）。
    pub fn record(&self, doc: u32) -> Option<DocRecordRef<'_>> {
        if doc >= self.num_docs {
            return None;
        }
        let ib = self.idx.as_slice();
        let off = read_u64(ib, 12 + doc as usize * 8) as usize;
        let sb = self.store.as_slice();
        if off + 25 > sb.len() {
            return None;
        }
        let isdir = sb[off];
        let size = read_u64(sb, off + 1);
        let mtime = read_i64(sb, off + 9);
        let depth = read_u32(sb, off + 17);
        let plen = read_u32(sb, off + 21) as usize;
        let pstart = off + 25;
        if pstart + plen > sb.len() {
            return None;
        }
        let path = std::str::from_utf8(&sb[pstart..pstart + plen]).ok()?;
        Some(DocRecordRef { isdir, size, mtime, depth, path })
    }
}

pub struct DocRecordRef<'a> {
    pub isdir: u8,
    pub size: u64,
    pub mtime: i64,
    pub depth: u32,
    pub path: &'a str,
}

pub struct TermIter<'a> {
    seg: &'a Segment,
    off: usize,
    end: usize,
}

impl<'a> Iterator for TermIter<'a> {
    type Item = (&'a [u8], usize, u32);

    fn next(&mut self) -> Option<Self::Item> {
        if self.off >= self.end {
            return None;
        }
        let tb = self.seg.terms.as_slice();
        let (term, post_rel, count) = parse_entry(tb, self.off);
        self.off += 4 + term.len() + 8;
        Some((term, self.seg.postings_base + post_rel as usize, count))
    }
}

/// 段合并：把若干段里的存活文档按「文档号重映射」重排进一个新段（墓碑全部丢弃）。
/// 返回 `None` = 这批段里一条存活文档都没有（合并结果就是"全部删掉"）。
pub fn merge_segments(
    kind: Kind,
    id: &str,
    inputs: &[(Arc<Segment>, Vec<u32>)],
) -> Result<Option<BuiltSegment>, String> {
    let mut b = Builder::new(kind);
    for (seg, deleted) in inputs {
        let n = seg.num_docs as usize;
        let mut bits = vec![0u64; n.div_ceil(64)];
        for &d in deleted {
            if (d as usize) < n {
                bits[d as usize / 64] |= 1u64 << (d % 64);
            }
        }
        let mut remap: Vec<u32> = vec![u32::MAX; n];
        for d in 0..n {
            let dead = bits[d / 64] & (1u64 << (d % 64)) != 0;
            if dead {
                continue;
            }
            let Some(rec) = seg.record(d as u32) else { continue };
            let new_id = b.push_preindexed(DocRec {
                path: rec.path.to_string(),
                isdir: rec.isdir,
                size: rec.size,
                mtime: rec.mtime,
                depth: rec.depth,
            });
            remap[d] = new_id;
        }
        for field in 0..FIELD_COUNT as u8 {
            for (term, post_abs, count) in seg.iter_terms(field) {
                let docs = seg.decode_postings(post_abs, count);
                let mut term_str: Option<String> = None;
                for d in docs {
                    let nd = remap[d as usize];
                    if nd == u32::MAX {
                        continue;
                    }
                    let t = term_str
                        .get_or_insert_with(|| {
                            std::str::from_utf8(term).unwrap_or("").to_string()
                        })
                        .clone();
                    b.add_preindexed_term(field, t, nd);
                }
            }
        }
    }
    if b.is_empty() {
        return Ok(None);
    }
    b.build_files(id).map(Some)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn ext_and_split_rules() {
        assert_eq!(ext_of("报表.DOCX", false), "docx");
        assert_eq!(ext_of("报表", false), "");
        assert_eq!(ext_of("报表.", false), "");
        assert_eq!(ext_of("报表.docx", true), "");
        let (d, n) = split_path(r"C:\a\b.txt");
        assert_eq!(d, r"C:\a");
        assert_eq!(n, "b.txt");
        let (d2, n2) = split_path(r"C:\a");
        assert_eq!(d2, r"C:");
        assert_eq!(n2, "a");
    }

    #[test]
    fn grams_cover_all_windows() {
        let mut g = Vec::new();
        push_grams("abcd", 1, 2, &mut g);
        assert_eq!(g, vec!["a", "ab", "b", "bc", "c", "cd", "d"]);
        let mut b = Vec::new();
        push_grams("abcd", 2, 3, &mut b);
        assert_eq!(b, vec!["ab", "abc", "bc", "bcd", "cd"]);
    }

    #[test]
    fn varint_roundtrip() {
        for v in [0u64, 1, 127, 128, 300, 16_384, 1 << 40, u64::MAX] {
            let mut b = Vec::new();
            push_varint(&mut b, v);
            let mut pos = 0;
            assert_eq!(read_varint(&b, &mut pos), Some(v));
            assert_eq!(pos, b.len());
        }
    }

    #[test]
    fn fnv_changes_with_content() {
        assert_ne!(fnv1a64(b"abc"), fnv1a64(b"abd"));
        assert_eq!(fnv1a64(b""), 0xcbf2_9ce4_8422_2325);
    }
}
