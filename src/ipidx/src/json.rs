//! 本库自用的 JSON 解析器：只为本库的入参协议服务，不追求通用性之外的兼容。
//!
//! 只读解析（不提供序列化器：出参由各导出函数按固定字段顺序直接拼字符串），
//! 支持对象、数组、字符串（含 `\uXXXX` 与代理对）、整数/浮点（保留原文，
//! 需要时再按字段类型转换）、布尔、`null`。任何语法/类型错误都返回可读错误串，
//! 由调用方映射成错误码。

#![allow(dead_code)]

#[derive(Debug, Clone, PartialEq)]
pub enum Json {
    Null,
    Bool(bool),
    Num(String),
    Str(String),
    Arr(Vec<Json>),
    Obj(Vec<(String, Json)>),
}

impl Json {
    pub fn get(&self, key: &str) -> Option<&Json> {
        match self {
            Json::Obj(items) => items.iter().rev().find(|(k, _)| k == key).map(|(_, v)| v),
            _ => None,
        }
    }

    pub fn is_null(&self) -> bool {
        matches!(self, Json::Null)
    }

    pub fn as_str(&self) -> Option<&str> {
        match self {
            Json::Str(s) => Some(s),
            _ => None,
        }
    }

    pub fn as_bool(&self) -> Option<bool> {
        match self {
            Json::Bool(b) => Some(*b),
            _ => None,
        }
    }

    /// 按整数取数：整数字面量精确解析；浮点仅在其为整数值时接受。
    fn num_to_i128(&self) -> Option<i128> {
        let raw = match self {
            Json::Num(s) => s,
            _ => return None,
        };
        if let Ok(v) = raw.parse::<i64>() {
            return Some(v as i128);
        }
        if let Ok(v) = raw.parse::<u64>() {
            return Some(v as i128);
        }
        let f: f64 = raw.parse().ok()?;
        if f.is_finite() && f.fract() == 0.0 && f >= i128::MIN as f64 && f <= i128::MAX as f64 {
            Some(f as i128)
        } else {
            None
        }
    }

    pub fn as_i64(&self) -> Option<i64> {
        let v = self.num_to_i128()?;
        if v >= i64::MIN as i128 && v <= i64::MAX as i128 {
            Some(v as i64)
        } else {
            None
        }
    }

    pub fn as_u64(&self) -> Option<u64> {
        let v = self.num_to_i128()?;
        if v >= 0 && v <= u64::MAX as i128 {
            Some(v as u64)
        } else {
            None
        }
    }

    pub fn as_u8(&self) -> Option<u8> {
        let v = self.num_to_i128()?;
        if v >= 0 && v <= 255 {
            Some(v as u8)
        } else {
            None
        }
    }

    pub fn as_f64(&self) -> Option<f64> {
        match self {
            Json::Num(s) => s.parse::<f64>().ok(),
            _ => None,
        }
    }

    pub fn as_arr(&self) -> Option<&Vec<Json>> {
        match self {
            Json::Arr(a) => Some(a),
            _ => None,
        }
    }

    pub fn as_obj(&self) -> Option<&Vec<(String, Json)>> {
        match self {
            Json::Obj(o) => Some(o),
            _ => None,
        }
    }
}

/// 解析整个输入。允许前后有空白；多余字符报错。
pub fn parse(input: &str) -> Result<Json, String> {
    let mut p = Parser { b: input.as_bytes(), i: 0 };
    p.skip_ws();
    let v = p.value(0)?;
    p.skip_ws();
    if p.i != p.b.len() {
        return Err(format!("JSON 末尾有多余内容（位置 {}）", p.i));
    }
    Ok(v)
}

/// 解析成「字符串数组」（文档字段里的 List<string> 类入参）。类型不对给出明确原因。
pub fn parse_str_array(input: &str) -> Result<Vec<String>, String> {
    let v = parse(input)?;
    match v {
        Json::Arr(items) => {
            let mut out = Vec::with_capacity(items.len());
            for it in items {
                match it {
                    Json::Str(s) => out.push(s),
                    _ => return Err("数组元素必须是字符串".to_string()),
                }
            }
            Ok(out)
        }
        _ => Err("期望是字符串数组".to_string()),
    }
}

/// 解析成「文档对象数组」：返回每个对象的 (字段名 → Json) 表，缺字段由调用方按默认值补。
pub fn parse_object_array(input: &str) -> Result<Vec<Vec<(String, Json)>>, String> {
    let v = parse(input)?;
    match v {
        Json::Arr(items) => {
            let mut out = Vec::with_capacity(items.len());
            for it in items {
                match it {
                    Json::Obj(fields) => out.push(fields),
                    _ => return Err("数组元素必须是对象".to_string()),
                }
            }
            Ok(out)
        }
        _ => Err("期望是对象数组".to_string()),
    }
}

/// 对象数组里的字段取值辅助（带类型严格性，模拟强类型反序列化）。
pub fn field_str(fields: &[(String, Json)], key: &str, required: bool, def: &str) -> Result<String, String> {
    match fields.iter().rev().find(|(k, _)| k == key).map(|(_, v)| v) {
        None => {
            if required {
                Err(format!("缺少必需字段 \"{key}\""))
            } else {
                Ok(def.to_string())
            }
        }
        Some(Json::Str(s)) => Ok(s.clone()),
        Some(Json::Null) if !required => Ok(def.to_string()),
        Some(_) => Err(format!("字段 \"{key}\" 类型不对（期望字符串）")),
    }
}

pub fn field_i64(fields: &[(String, Json)], key: &str, def: i64) -> Result<i64, String> {
    match fields.iter().rev().find(|(k, _)| k == key).map(|(_, v)| v) {
        None => Ok(def),
        Some(Json::Null) => Ok(def),
        Some(v) => v.as_i64().ok_or_else(|| format!("字段 \"{key}\" 类型不对（期望整数）")),
    }
}

pub fn field_u64(fields: &[(String, Json)], key: &str, def: u64) -> Result<u64, String> {
    match fields.iter().rev().find(|(k, _)| k == key).map(|(_, v)| v) {
        None => Ok(def),
        Some(Json::Null) => Ok(def),
        Some(v) => v.as_u64().ok_or_else(|| format!("字段 \"{key}\" 类型不对（期望非负整数）")),
    }
}

pub fn field_u8(fields: &[(String, Json)], key: &str, def: u8) -> Result<u8, String> {
    match fields.iter().rev().find(|(k, _)| k == key).map(|(_, v)| v) {
        None => Ok(def),
        Some(Json::Null) => Ok(def),
        Some(v) => v.as_u8().ok_or_else(|| format!("字段 \"{key}\" 类型不对（期望 0..255）")),
    }
}

/// 顶层对象取值辅助（SearchSpec 这类“未知字段忽略、类型必须对”的入参）。
pub fn obj_get<'a>(obj: &'a [(String, Json)], key: &str) -> Option<&'a Json> {
    obj.iter().rev().find(|(k, _)| k == key).map(|(_, v)| v)
}

pub fn obj_str_vec(obj: &[(String, Json)], key: &str) -> Result<Vec<String>, String> {
    match obj_get(obj, key) {
        None | Some(Json::Null) => Ok(Vec::new()),
        Some(Json::Arr(items)) => {
            let mut out = Vec::with_capacity(items.len());
            for it in items {
                match it {
                    Json::Str(s) => out.push(s.clone()),
                    _ => return Err(format!("字段 \"{key}\" 的元素必须是字符串")),
                }
            }
            Ok(out)
        }
        Some(_) => Err(format!("字段 \"{key}\" 类型不对（期望字符串数组）")),
    }
}

pub fn obj_str(obj: &[(String, Json)], key: &str, def: &str) -> Result<String, String> {
    match obj_get(obj, key) {
        None | Some(Json::Null) => Ok(def.to_string()),
        Some(Json::Str(s)) => Ok(s.clone()),
        Some(_) => Err(format!("字段 \"{key}\" 类型不对（期望字符串）")),
    }
}

pub fn obj_i64(obj: &[(String, Json)], key: &str, def: i64) -> Result<i64, String> {
    match obj_get(obj, key) {
        None | Some(Json::Null) => Ok(def),
        Some(v) => v.as_i64().ok_or_else(|| format!("字段 \"{key}\" 类型不对（期望整数）")),
    }
}

pub fn obj_u64(obj: &[(String, Json)], key: &str, def: u64) -> Result<u64, String> {
    match obj_get(obj, key) {
        None | Some(Json::Null) => Ok(def),
        Some(v) => v.as_u64().ok_or_else(|| format!("字段 \"{key}\" 类型不对（期望非负整数）")),
    }
}

pub fn obj_bool(obj: &[(String, Json)], key: &str, def: bool) -> Result<bool, String> {
    match obj_get(obj, key) {
        None | Some(Json::Null) => Ok(def),
        Some(Json::Bool(b)) => Ok(*b),
        Some(_) => Err(format!("字段 \"{key}\" 类型不对（期望布尔）")),
    }
}

struct Parser<'a> {
    b: &'a [u8],
    i: usize,
}

impl<'a> Parser<'a> {
    fn skip_ws(&mut self) {
        while self.i < self.b.len() && matches!(self.b[self.i], b' ' | b'\t' | b'\r' | b'\n') {
            self.i += 1;
        }
    }

    fn peek(&self) -> Option<u8> {
        self.b.get(self.i).copied()
    }

    fn expect(&mut self, c: u8) -> Result<(), String> {
        if self.peek() == Some(c) {
            self.i += 1;
            Ok(())
        } else {
            Err(format!("JSON 在位置 {} 期望 '{}'", self.i, c as char))
        }
    }

    fn value(&mut self, depth: usize) -> Result<Json, String> {
        if depth > 128 {
            return Err("JSON 嵌套过深".to_string());
        }
        self.skip_ws();
        match self.peek() {
            Some(b'{') => self.object(depth),
            Some(b'[') => self.array(depth),
            Some(b'"') => Ok(Json::Str(self.string()?)),
            Some(b't') => self.literal("true", Json::Bool(true)),
            Some(b'f') => self.literal("false", Json::Bool(false)),
            Some(b'n') => self.literal("null", Json::Null),
            Some(c) if c == b'-' || c.is_ascii_digit() => self.number(),
            Some(c) => Err(format!("JSON 在位置 {} 出现意外字符 '{}'", self.i, c as char)),
            None => Err("JSON 意外结束".to_string()),
        }
    }

    fn literal(&mut self, word: &str, value: Json) -> Result<Json, String> {
        if self.b[self.i..].starts_with(word.as_bytes()) {
            self.i += word.len();
            Ok(value)
        } else {
            Err(format!("JSON 在位置 {} 出现非法字面量", self.i))
        }
    }

    fn object(&mut self, depth: usize) -> Result<Json, String> {
        self.expect(b'{')?;
        let mut items: Vec<(String, Json)> = Vec::new();
        self.skip_ws();
        if self.peek() == Some(b'}') {
            self.i += 1;
            return Ok(Json::Obj(items));
        }
        loop {
            self.skip_ws();
            if self.peek() != Some(b'"') {
                return Err(format!("JSON 在位置 {} 期望对象键（字符串）", self.i));
            }
            let key = self.string()?;
            self.skip_ws();
            self.expect(b':')?;
            let val = self.value(depth + 1)?;
            items.push((key, val));
            self.skip_ws();
            match self.peek() {
                Some(b',') => {
                    self.i += 1;
                }
                Some(b'}') => {
                    self.i += 1;
                    break;
                }
                _ => return Err(format!("JSON 在位置 {} 期望 ',' 或 '}}'", self.i)),
            }
        }
        Ok(Json::Obj(items))
    }

    fn array(&mut self, depth: usize) -> Result<Json, String> {
        self.expect(b'[')?;
        let mut items: Vec<Json> = Vec::new();
        self.skip_ws();
        if self.peek() == Some(b']') {
            self.i += 1;
            return Ok(Json::Arr(items));
        }
        loop {
            let val = self.value(depth + 1)?;
            items.push(val);
            self.skip_ws();
            match self.peek() {
                Some(b',') => {
                    self.i += 1;
                }
                Some(b']') => {
                    self.i += 1;
                    break;
                }
                _ => return Err(format!("JSON 在位置 {} 期望 ',' 或 ']'", self.i)),
            }
        }
        Ok(Json::Arr(items))
    }

    fn hex4(&mut self) -> Result<u32, String> {
        if self.i + 4 > self.b.len() {
            return Err("JSON 字符串的 \\u 转义不完整".to_string());
        }
        let mut v = 0u32;
        for k in 0..4 {
            let c = self.b[self.i + k];
            let d = match c {
                b'0'..=b'9' => (c - b'0') as u32,
                b'a'..=b'f' => (c - b'a') as u32 + 10,
                b'A'..=b'F' => (c - b'A') as u32 + 10,
                _ => return Err("JSON 字符串的 \\u 转义含非法十六进制位".to_string()),
            };
            v = (v << 4) | d;
        }
        self.i += 4;
        Ok(v)
    }

    fn string(&mut self) -> Result<String, String> {
        self.expect(b'"')?;
        let mut out = String::new();
        let mut chunk_start = self.i;
        loop {
            if self.i >= self.b.len() {
                return Err("JSON 字符串未闭合".to_string());
            }
            let c = self.b[self.i];
            if c == b'"' {
                // 把这一段原样 UTF-8 拼上（输入的 &str 本身必然合法 UTF-8，切片边界由字节扫描保证）
                let s = std::str::from_utf8(&self.b[chunk_start..self.i])
                    .map_err(|_| "JSON 字符串不是合法 UTF-8".to_string())?;
                out.push_str(s);
                self.i += 1;
                return Ok(out);
            }
            if c == b'\\' {
                let s = std::str::from_utf8(&self.b[chunk_start..self.i])
                    .map_err(|_| "JSON 字符串不是合法 UTF-8".to_string())?;
                out.push_str(s);
                self.i += 1;
                if self.i >= self.b.len() {
                    return Err("JSON 字符串的转义不完整".to_string());
                }
                let esc = self.b[self.i];
                self.i += 1;
                match esc {
                    b'"' => out.push('"'),
                    b'\\' => out.push('\\'),
                    b'/' => out.push('/'),
                    b'b' => out.push('\u{0008}'),
                    b'f' => out.push('\u{000C}'),
                    b'n' => out.push('\n'),
                    b'r' => out.push('\r'),
                    b't' => out.push('\t'),
                    b'u' => {
                        let hi = self.hex4()?;
                        let code = if (0xD800..=0xDBFF).contains(&hi) {
                            // 代理对：后面必须紧跟 \uXXXX 的低位
                            if self.i + 2 > self.b.len()
                                || self.b[self.i] != b'\\'
                                || self.b[self.i + 1] != b'u'
                            {
                                return Err("JSON 字符串含孤立的高位代理项".to_string());
                            }
                            self.i += 2;
                            let lo = self.hex4()?;
                            if !(0xDC00..=0xDFFF).contains(&lo) {
                                return Err("JSON 字符串含非法的代理对".to_string());
                            }
                            0x10000 + ((hi - 0xD800) << 10) + (lo - 0xDC00)
                        } else if (0xDC00..=0xDFFF).contains(&hi) {
                            return Err("JSON 字符串含孤立的低位代理项".to_string());
                        } else {
                            hi
                        };
                        match char::from_u32(code) {
                            Some(ch) => out.push(ch),
                            None => return Err("JSON 字符串含非法码点".to_string()),
                        }
                    }
                    _ => return Err(format!("JSON 字符串含未知转义 \\{}", esc as char)),
                }
                chunk_start = self.i;
                continue;
            }
            if c < 0x20 {
                return Err("JSON 字符串含未转义的控制字符".to_string());
            }
            self.i += 1;
        }
    }

    fn number(&mut self) -> Result<Json, String> {
        let start = self.i;
        if self.peek() == Some(b'-') {
            self.i += 1;
        }
        let digits_start = self.i;
        while let Some(c) = self.peek() {
            if c.is_ascii_digit() {
                self.i += 1;
            } else {
                break;
            }
        }
        if self.i == digits_start {
            return Err(format!("JSON 在位置 {} 数值缺少数字", start));
        }
        // 拒绝前导零形式（如 01），与标准 JSON 一致
        if self.b[digits_start] == b'0' && self.i - digits_start > 1 {
            return Err(format!("JSON 在位置 {} 数值含前导零", start));
        }
        if self.peek() == Some(b'.') {
            self.i += 1;
            let f_start = self.i;
            while let Some(c) = self.peek() {
                if c.is_ascii_digit() {
                    self.i += 1;
                } else {
                    break;
                }
            }
            if self.i == f_start {
                return Err(format!("JSON 在位置 {} 数值小数部分缺少数字", start));
            }
        }
        if matches!(self.peek(), Some(b'e') | Some(b'E')) {
            self.i += 1;
            if matches!(self.peek(), Some(b'+') | Some(b'-')) {
                self.i += 1;
            }
            let e_start = self.i;
            while let Some(c) = self.peek() {
                if c.is_ascii_digit() {
                    self.i += 1;
                } else {
                    break;
                }
            }
            if self.i == e_start {
                return Err(format!("JSON 在位置 {} 数值指数部分缺少数字", start));
            }
        }
        let raw = std::str::from_utf8(&self.b[start..self.i])
            .map_err(|_| "JSON 数值不是合法 UTF-8".to_string())?
            .to_string();
        Ok(Json::Num(raw))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_scalars_and_nesting() {
        let v = parse(r#"{"a":[1,-2,3.5,true,false,null,"x"],"b":{"c":"\u4e2d\u6587"}}"#).unwrap();
        assert_eq!(v.get("a").unwrap().as_arr().map(|a| a.len()), Some(7));
        assert_eq!(v.get("b").unwrap().get("c").unwrap().as_str(), Some("中文"));
        assert_eq!(v.get("a").unwrap().as_arr().unwrap()[1].as_i64(), Some(-2));
    }

    #[test]
    fn decodes_surrogate_pair() {
        let v = parse(r#""\ud83d\ude00""#).unwrap();
        assert_eq!(v.as_str(), Some("\u{1F600}"));
    }

    #[test]
    fn rejects_trailing_and_malformed() {
        assert!(parse("{} x").is_err());
        assert!(parse(r#"{"a":}"#).is_err());
        assert!(parse(r#""\ud800""#).is_err());
        assert!(parse("01").is_err());
    }

    #[test]
    fn string_array_and_objects() {
        let arr = parse_str_array(r#"["a","b"]"#).unwrap();
        assert_eq!(arr, vec!["a".to_string(), "b".to_string()]);
        let objs = parse_object_array(r#"[{"p":"a","d":1},{"p":"b"}]"#).unwrap();
        assert_eq!(objs.len(), 2);
        assert_eq!(field_str(&objs[0], "p", true, "").unwrap(), "a");
        assert_eq!(field_u8(&objs[0], "d", 0).unwrap(), 1);
        assert_eq!(field_u8(&objs[1], "d", 0).unwrap(), 0);
        assert!(parse_object_array(r#"[1]"#).is_err());
    }
}
