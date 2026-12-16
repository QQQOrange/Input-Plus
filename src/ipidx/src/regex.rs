//! 自研正则子集（用于 `name_raw` 词条字典的候选匹配）。
//!
//! 只覆盖索引层会下推的那部分语法：字面量、`.`、`*`、`+`、`?`、`{n,m}`、字符类
//! `[...]`/`[^...]`、分组 `(...)`、选择 `|`、`\d \D \w \W \s \S` 与标量转义。
//!
//! 锚点（`^`、`$`）、词边界（`\b`/`\B`）、环视、反向引用、命名分组等**一律拒绝**
//! （返回 `Err`）—— 调用方按原有策略退回「提取全部长度 ≥2 的字面量片段做 AND 预筛」，
//! 那是真结果的超集；真正的锚定/边界语义由 C# 侧的真正则复核补回来。
//!
//! 实现是标准的 Thompson NFA 构造 + 无回溯并行模拟（每字符一趟状态集），
//! 复杂度 O(文本长度 × 状态数)，不存在灾难性回溯。

#[derive(Debug, Clone)]
pub struct Regex {
    prog: Vec<Inst>,
    entry: usize,
}

#[derive(Debug, Clone)]
enum Inst {
    /// 匹配一个字符并把线程交给 `next`（0xFFFF_FFFF = 尚无下一步，编译期回填）
    Char(Matcher, usize),
    /// 空分支到 `a`（优先）或 `b`
    Split(usize, usize),
    /// 无条件跳转
    Jmp(usize),
    /// 接受态
    Match,
}

#[derive(Debug, Clone)]
enum Matcher {
    Any,
    Lit(char),
    Class(ClassSpec),
}

#[derive(Debug, Clone)]
struct ClassSpec {
    neg: bool,
    items: Vec<ClassItem>,
}

#[derive(Debug, Clone)]
enum ClassItem {
    Char(char),
    Range(char, char),
    Digit(bool),
    Word(bool),
    Space(bool),
}

impl Matcher {
    #[inline]
    fn matches(&self, c: char) -> bool {
        match self {
            Matcher::Any => c != '\n',
            Matcher::Lit(x) => c == *x,
            Matcher::Class(spec) => spec.matches(c),
        }
    }
}

impl ClassSpec {
    fn matches(&self, c: char) -> bool {
        let mut hit = false;
        for it in &self.items {
            let m = match it {
                ClassItem::Char(x) => c == *x,
                ClassItem::Range(lo, hi) => c >= *lo && c <= *hi,
                ClassItem::Digit(neg) => c.is_ascii_digit() != *neg,
                ClassItem::Word(neg) => (c.is_ascii_alphanumeric() || c == '_') != *neg,
                ClassItem::Space(neg) => c.is_ascii_whitespace() != *neg,
            };
            if m {
                hit = true;
                break;
            }
        }
        if self.neg {
            !hit
        } else {
            hit
        }
    }
}

// ─────────────────────────── 解析 ───────────────────────────

#[derive(Debug)]
enum Node {
    Empty,
    Lit(char),
    Any,
    Class(ClassSpec),
    Seq(Vec<Node>),
    Alt(Vec<Node>),
    Rep { node: Box<Node>, min: u32, max: Option<u32> },
}

struct Parser {
    cs: Vec<char>,
    i: usize,
}

impl Parser {
    fn peek(&self) -> Option<char> {
        self.cs.get(self.i).copied()
    }

    fn next(&mut self) -> Option<char> {
        let c = self.peek();
        if c.is_some() {
            self.i += 1;
        }
        c
    }

    fn parse_alt(&mut self) -> Result<Node, String> {
        let mut branches = vec![self.parse_seq()?];
        while self.peek() == Some('|') {
            self.i += 1;
            branches.push(self.parse_seq()?);
        }
        if branches.len() == 1 {
            Ok(branches.pop().unwrap())
        } else {
            Ok(Node::Alt(branches))
        }
    }

    fn parse_seq(&mut self) -> Result<Node, String> {
        let mut nodes = Vec::new();
        while let Some(c) = self.peek() {
            if c == '|' || c == ')' {
                break;
            }
            nodes.push(self.parse_atom()?);
        }
        match nodes.len() {
            0 => Ok(Node::Empty),
            1 => Ok(nodes.pop().unwrap()),
            _ => Ok(Node::Seq(nodes)),
        }
    }

    fn parse_atom(&mut self) -> Result<Node, String> {
        let c = self.next().ok_or_else(|| "正则意外结束".to_string())?;
        let atom = match c {
            '(' => {
                if self.peek() == Some('?') {
                    return Err("正则含不支持的分组扩展".to_string());
                }
                let inner = self.parse_alt()?;
                if self.next() != Some(')') {
                    return Err("正则分组未闭合".to_string());
                }
                inner
            }
            '[' => Node::Class(self.parse_class()?),
            '.' => Node::Any,
            '^' | '$' => return Err("正则含锚点（去锚后仍存在）".to_string()),
            '*' | '+' | '?' => return Err("正则量词缺少前导原子".to_string()),
            '\\' => self.parse_escape_node()?,
            '{' => {
                // 原子位置的 `{` 不是量词：按 .NET 的习惯当普通字符
                Node::Lit('{')
            }
            other => Node::Lit(other),
        };
        self.parse_quantifier(atom)
    }

    fn parse_escape_node(&mut self) -> Result<Node, String> {
        let e = self.next().ok_or_else(|| "正则转义不完整".to_string())?;
        match e {
            'd' => Ok(Node::Class(ClassSpec { neg: false, items: vec![ClassItem::Digit(false)] })),
            'D' => Ok(Node::Class(ClassSpec { neg: false, items: vec![ClassItem::Digit(true)] })),
            'w' => Ok(Node::Class(ClassSpec { neg: false, items: vec![ClassItem::Word(false)] })),
            'W' => Ok(Node::Class(ClassSpec { neg: false, items: vec![ClassItem::Word(true)] })),
            's' => Ok(Node::Class(ClassSpec { neg: false, items: vec![ClassItem::Space(false)] })),
            'S' => Ok(Node::Class(ClassSpec { neg: false, items: vec![ClassItem::Space(true)] })),
            c if c.is_ascii_alphanumeric() => {
                // \b \B \1..\9 \p \P \u \x \A \z 等：自动机无法表达，交回上层走片段预筛
                Err(format!("正则含不支持的转义 \\{c}"))
            }
            c => Ok(Node::Lit(c)),
        }
    }

    fn parse_quantifier(&mut self, atom: Node) -> Result<Node, String> {
        let mut result = atom;
        loop {
            let q = match self.peek() {
                Some('*') => {
                    self.i += 1;
                    (0u32, None)
                }
                Some('+') => {
                    self.i += 1;
                    (1u32, None)
                }
                Some('?') => {
                    self.i += 1;
                    (0u32, Some(1u32))
                }
                Some('{') => {
                    let save = self.i;
                    self.i += 1;
                    match self.parse_braces() {
                        Ok(m) => m,
                        Err(_) => {
                            self.i = save;
                            break;
                        }
                    }
                }
                _ => break,
            };
            // 惰性量词后缀 `?`：对“是否匹配”的语义没有影响，直接吃掉
            if self.peek() == Some('?') {
                self.i += 1;
            }
            if q.1.map(|m| m > 1000).unwrap_or(false) || q.0 > 1000 {
                return Err("正则量词次数过大".to_string());
            }
            result = Node::Rep { node: Box::new(result), min: q.0, max: q.1 };
        }
        Ok(result)
    }

    /// 解析 `{n}` / `{n,}` / `{n,m}`（`{` 已消费）。不合法返回 Err（调用方把 `{` 当字面量）。
    fn parse_braces(&mut self) -> Result<(u32, Option<u32>), String> {
        let mut a = String::new();
        while let Some(c) = self.peek() {
            if c.is_ascii_digit() {
                a.push(c);
                self.i += 1;
            } else {
                break;
            }
        }
        if a.is_empty() {
            return Err("花括号量词缺少数字".to_string());
        }
        let min: u32 = a.parse().map_err(|_| "花括号量词溢出".to_string())?;
        match self.peek() {
            Some('}') => {
                self.i += 1;
                Ok((min, Some(min)))
            }
            Some(',') => {
                self.i += 1;
                if self.peek() == Some('}') {
                    self.i += 1;
                    return Ok((min, None));
                }
                let mut b = String::new();
                while let Some(c) = self.peek() {
                    if c.is_ascii_digit() {
                        b.push(c);
                        self.i += 1;
                    } else {
                        break;
                    }
                }
                if b.is_empty() || self.peek() != Some('}') {
                    return Err("花括号量词格式不对".to_string());
                }
                self.i += 1;
                let max: u32 = b.parse().map_err(|_| "花括号量词溢出".to_string())?;
                if max < min {
                    return Err("花括号量词上限小于下限".to_string());
                }
                Ok((min, Some(max)))
            }
            _ => Err("花括号量词未闭合".to_string()),
        }
    }

    fn parse_class(&mut self) -> Result<ClassSpec, String> {
        let neg = if self.peek() == Some('^') {
            self.i += 1;
            true
        } else {
            false
        };
        let mut items: Vec<ClassItem> = Vec::new();
        loop {
            let c = self.next().ok_or_else(|| "正则字符类未闭合".to_string())?;
            if c == ']' {
                break;
            }
            let single: Option<char> = if c == '\\' {
                let e = self.next().ok_or_else(|| "正则字符类转义不完整".to_string())?;
                match e {
                    'd' => {
                        items.push(ClassItem::Digit(false));
                        None
                    }
                    'D' => {
                        items.push(ClassItem::Digit(true));
                        None
                    }
                    'w' => {
                        items.push(ClassItem::Word(false));
                        None
                    }
                    'W' => {
                        items.push(ClassItem::Word(true));
                        None
                    }
                    's' => {
                        items.push(ClassItem::Space(false));
                        None
                    }
                    'S' => {
                        items.push(ClassItem::Space(true));
                        None
                    }
                    c if c.is_ascii_alphanumeric() => {
                        return Err(format!("正则字符类含不支持的转义 \\{c}"));
                    }
                    c => Some(c),
                }
            } else {
                Some(c)
            };
            let Some(lo) = single else { continue };
            if self.peek() == Some('-') && self.cs.get(self.i + 1).copied().map(|x| x != ']').unwrap_or(false) {
                self.i += 1; // 吃掉 '-'
                let hc = self.next().ok_or_else(|| "正则字符类区间不完整".to_string())?;
                let hi = if hc == '\\' {
                    match self.next() {
                        Some(x) if !x.is_ascii_alphanumeric() => x,
                        _ => return Err("正则字符类区间右端不支持转义".to_string()),
                    }
                } else {
                    hc
                };
                if lo > hi {
                    return Err("正则字符类区间顺序颠倒".to_string());
                }
                items.push(ClassItem::Range(lo, hi));
            } else {
                items.push(ClassItem::Char(lo));
            }
        }
        Ok(ClassSpec { neg, items })
    }
}

// ─────────────────────────── 编译 ───────────────────────────

const NO_NEXT: usize = usize::MAX;

struct Frag {
    start: usize,
    /// (指令下标, 槽位)：槽位 0 = Char.next / Jmp.target，槽位 1 = Split.b
    outs: Vec<(usize, u8)>,
}

struct Compiler {
    prog: Vec<Inst>,
}

impl Compiler {
    fn push(&mut self, inst: Inst) -> usize {
        self.prog.push(inst);
        self.prog.len() - 1
    }

    fn patch(&mut self, outs: &[(usize, u8)], target: usize) {
        for &(idx, slot) in outs {
            match &mut self.prog[idx] {
                Inst::Char(_, next) => *next = target,
                Inst::Jmp(t) => *t = target,
                Inst::Split(_, b) => {
                    if slot == 1 {
                        *b = target;
                    }
                }
                Inst::Match => {}
            }
        }
    }

    fn compile(&mut self, node: &Node) -> Frag {
        match node {
            Node::Empty => {
                let i = self.push(Inst::Jmp(NO_NEXT));
                Frag { start: i, outs: vec![(i, 0)] }
            }
            Node::Lit(c) => {
                let i = self.push(Inst::Char(Matcher::Lit(*c), NO_NEXT));
                Frag { start: i, outs: vec![(i, 0)] }
            }
            Node::Any => {
                let i = self.push(Inst::Char(Matcher::Any, NO_NEXT));
                Frag { start: i, outs: vec![(i, 0)] }
            }
            Node::Class(spec) => {
                let i = self.push(Inst::Char(Matcher::Class(spec.clone()), NO_NEXT));
                Frag { start: i, outs: vec![(i, 0)] }
            }
            Node::Seq(nodes) => {
                let mut iter = nodes.iter();
                let Some(first) = iter.next() else {
                    return self.compile(&Node::Empty);
                };
                let mut frag = self.compile(first);
                for n in iter {
                    let next = self.compile(n);
                    let target = next.start;
                    self.patch(&frag.outs, target);
                    frag = Frag { start: frag.start, outs: next.outs };
                }
                frag
            }
            Node::Alt(branches) => {
                let mut iter = branches.iter();
                let Some(first) = iter.next() else {
                    return self.compile(&Node::Empty);
                };
                let mut frag = self.compile(first);
                for b in iter {
                    let bf = self.compile(b);
                    let s = self.push(Inst::Split(frag.start, bf.start));
                    let mut outs = frag.outs;
                    outs.extend(bf.outs);
                    frag = Frag { start: s, outs };
                }
                frag
            }
            Node::Rep { node, min, max } => {
                let mut result: Option<Frag> = None;
                let append = |this: &mut Compiler, result: &mut Option<Frag>, f: Frag| {
                    match result {
                        None => *result = Some(f),
                        Some(prev) => {
                            let target = f.start;
                            this.patch(&prev.outs, target);
                            let start = prev.start;
                            let outs = f.outs;
                            *prev = Frag { start, outs };
                        }
                    }
                };
                for _ in 0..*min {
                    let f = self.compile(node);
                    append(self, &mut result, f);
                }
                match max {
                    None => {
                        // 星号：Split(进入, 退出) — 退出槽（slot 1）留作后续拼接的出口
                        let body = self.compile(node);
                        let s = self.push(Inst::Split(body.start, NO_NEXT));
                        self.patch(&body.outs, s);
                        let star = Frag { start: s, outs: vec![(s, 1)] };
                        append(self, &mut result, star);
                    }
                    Some(m) => {
                        for _ in *min..*m {
                            let body = self.compile(node);
                            let s = self.push(Inst::Split(body.start, NO_NEXT));
                            let mut outs = body.outs;
                            outs.push((s, 1));
                            let opt = Frag { start: s, outs };
                            append(self, &mut result, opt);
                        }
                    }
                }
                result.unwrap_or_else(|| self.compile(&Node::Empty))
            }
        }
    }
}

impl Regex {
    pub fn compile(pattern: &str) -> Result<Regex, String> {
        let mut p = Parser { cs: pattern.chars().collect(), i: 0 };
        let node = p.parse_alt()?;
        if p.i != p.cs.len() {
            return Err(format!("正则在位置 {} 有多余字符（如未闭合的 ')'）", p.i));
        }
        let mut c = Compiler { prog: Vec::new() };
        let frag = c.compile(&node);
        let m = c.push(Inst::Match);
        c.patch(&frag.outs, m);
        Ok(Regex { prog: c.prog, entry: frag.start })
    }

    #[inline]
    fn add(
        &self,
        pc: usize,
        marks: &mut [u32],
        gen: u32,
        out: &mut Vec<usize>,
        matched: &mut bool,
        stack: &mut Vec<usize>,
    ) {
        stack.push(pc);
        while let Some(s) = stack.pop() {
            if s >= self.prog.len() || marks[s] == gen {
                continue;
            }
            marks[s] = gen;
            match &self.prog[s] {
                Inst::Jmp(t) => stack.push(*t),
                Inst::Split(a, b) => {
                    stack.push(*b);
                    stack.push(*a);
                }
                Inst::Match => *matched = true,
                Inst::Char(_, _) => out.push(s),
            }
        }
    }

    /// 是否在文本的任意位置匹配（未锚定语义）。
    pub fn is_match(&self, text: &str) -> bool {
        let chars: Vec<char> = text.chars().collect();
        let n = self.prog.len();
        let mut marks = vec![0u32; n];
        let mut gen: u32 = 0;
        let mut cur: Vec<usize> = Vec::with_capacity(16);
        let mut stack: Vec<usize> = Vec::with_capacity(32);
        for pos in 0..=chars.len() {
            gen += 1;
            let mut merged: Vec<usize> = Vec::with_capacity(cur.len() + 4);
            for &pc in &cur {
                marks[pc] = gen;
                merged.push(pc);
            }
            let mut matched = false;
            let e = self.entry;
            self.add(e, &mut marks, gen, &mut merged, &mut matched, &mut stack);
            if matched {
                return true;
            }
            if pos == chars.len() {
                break;
            }
            let c = chars[pos];
            gen += 1;
            let mut next: Vec<usize> = Vec::with_capacity(16);
            for &pc in &merged {
                if let Inst::Char(m, nxt) = &self.prog[pc] {
                    if m.matches(c) {
                        let mut m2 = false;
                        self.add(*nxt, &mut marks, gen, &mut next, &mut m2, &mut stack);
                        if m2 {
                            return true;
                        }
                    }
                }
            }
            cur = next;
        }
        false
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn m(p: &str, t: &str) -> bool {
        Regex::compile(p).unwrap_or_else(|e| panic!("编译 {p} 失败：{e}")).is_match(t)
    }

    #[test]
    fn literals_and_wildcards() {
        assert!(m("报告.*\\.docx", "报告-2026.docx"));
        assert!(m("报告.*\\.docx", "x报告-y.docx"));
        assert!(!m("报告.*\\.docx", "年度总结.docx"));
        assert!(m("rep.*", "report_out.rs"));
    }

    #[test]
    fn classes_and_alternation() {
        assert!(m("filler-00[12]\\.txt", "filler-001.txt"));
        assert!(!m("filler-00[12]\\.txt", "filler-003.txt"));
        assert!(m("(ab|cd)+e", "xababcdcdey"));
        assert!(m("a{2,3}b", "xaab"));
        assert!(!m("a{2,3}b", "xab"));
    }

    #[test]
    fn escapes_and_globs() {
        assert!(m("\\d+\\.txt", "报告123.txt"));
        assert!(m("a.c", "a-c"));
        assert!(!m("a\\.c", "a-c"));
        assert!(m("[^a-z]+", "123 中文"));
        assert!(m("\\w+", "abc_1"));
    }

    #[test]
    fn rejects_unsupported_constructs() {
        assert!(Regex::compile("^report$").is_err());
        assert!(Regex::compile("^rep\\b-?\\d+\\.docx$").is_err());
        assert!(Regex::compile("(?=a)b").is_err());
        assert!(Regex::compile("(a)\\1").is_err());
        assert!(Regex::compile("[a-").is_err());
    }

    #[test]
    fn anchored_like_prefix_after_strip() {
        // 去锚后的 `x.d.l` 能匹配 x.dll（超集），但不能匹配更长的无关名字
        assert!(m("x.d.l", "x.dll"));
        assert!(!m("x.d.l", "kernel32.dll"));
    }
}
