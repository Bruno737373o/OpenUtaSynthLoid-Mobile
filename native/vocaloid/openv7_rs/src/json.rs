//! Owned JSON DOM mirroring the reference parser semantics: duplicate object
//! keys are preserved in insertion order (lookups take the last match), raw
//! number lexemes are kept and parsed only on access.

use crate::error::{fail, Error, Result};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Kind {
    Undefined,
    Object,
    Array,
    String,
    Number,
    True,
    False,
    Null,
}

#[derive(Clone, Debug)]
pub enum Json {
    Null,
    Bool(bool),
    Number(String),
    String(String),
    Array(Vec<Json>),
    Object(Vec<(String, Json)>),
}

impl Json {
    pub fn kind(&self) -> Kind {
        match self {
            Json::Null => Kind::Null,
            Json::Bool(true) => Kind::True,
            Json::Bool(false) => Kind::False,
            Json::Number(_) => Kind::Number,
            Json::String(_) => Kind::String,
            Json::Array(_) => Kind::Array,
            Json::Object(_) => Kind::Object,
        }
    }

    pub fn is_number(&self) -> bool {
        matches!(self, Json::Number(_))
    }

    pub fn is_string(&self) -> bool {
        matches!(self, Json::String(_))
    }

    pub fn is_array(&self) -> bool {
        matches!(self, Json::Array(_))
    }

    pub fn is_object(&self) -> bool {
        matches!(self, Json::Object(_))
    }

    /// Returns the property value; duplicate keys resolve to the last entry,
    /// matching the reference backwards scan.
    pub fn get_property(&self, name: &str) -> Result<&Json> {
        let Json::Object(members) = self else {
            return fail("JSON value is not an object");
        };
        for (key, value) in members.iter().rev() {
            if key == name {
                return Ok(value);
            }
        }
        fail(format!("JSON property not found: {name}"))
    }

    /// Like `get_property` but returns `None` when the key is missing.
    pub fn try_get_property(&self, name: &str) -> Result<Option<&Json>> {
        let Json::Object(members) = self else {
            return fail("JSON value is not an object");
        };
        for (key, value) in members.iter().rev() {
            if key == name {
                return Ok(Some(value));
            }
        }
        Ok(None)
    }

    fn members(&self) -> Result<&[(String, Json)]> {
        match self {
            Json::Object(members) => Ok(members),
            _ => fail("JSON value is not an object"),
        }
    }

    pub fn array_len(&self) -> Result<usize> {
        match self {
            Json::Array(items) => Ok(items.len()),
            _ => fail("JSON value is not an array"),
        }
    }

    pub fn array_items(&self) -> Result<&[Json]> {
        match self {
            Json::Array(items) => Ok(items),
            _ => fail("JSON value is not an array"),
        }
    }

    pub fn object_members(&self) -> Result<&[(String, Json)]> {
        self.members()
    }

    pub fn object_len(&self) -> Result<usize> {
        Ok(self.members()?.len())
    }

    pub fn index(&self, index: usize) -> Result<&Json> {
        let items = self.array_items()?;
        items
            .get(index)
            .ok_or_else(|| Error::new("JSON array index out of range"))
    }

    pub fn get_string(&self) -> Result<&str> {
        match self {
            Json::String(text) => Ok(text),
            _ => fail("JSON value is not a string"),
        }
    }

    pub fn get_boolean(&self) -> Result<bool> {
        match self {
            Json::Bool(value) => Ok(*value),
            _ => fail("JSON value is not a boolean"),
        }
    }

    fn number_text(&self) -> Result<&str> {
        match self {
            Json::Number(text) => Ok(text),
            _ => fail("JSON value is not a number"),
        }
    }

    pub fn get_int32(&self) -> Result<i32> {
        let text = self.number_text()?;
        text.parse::<i32>()
            .map_err(|_| Error::new("JSON value is not a representable number"))
    }

    pub fn get_int64(&self) -> Result<i64> {
        let text = self.number_text()?;
        text.parse::<i64>()
            .map_err(|_| Error::new("JSON value is not a representable number"))
    }

    pub fn get_single(&self) -> Result<f32> {
        let text = self.number_text()?;
        text.parse::<f32>()
            .map_err(|_| Error::new("JSON value is not a representable number"))
    }

    pub fn get_double(&self) -> Result<f64> {
        let text = self.number_text()?;
        text.parse::<f64>()
            .map_err(|_| Error::new("JSON value is not a representable number"))
    }
}

struct Parser<'a> {
    bytes: &'a [u8],
    pos: usize,
}

fn bytes_to_string(bytes: &[u8]) -> String {
    String::from_utf8_lossy(bytes).into_owned()
}

impl<'a> Parser<'a> {
    fn new(bytes: &'a [u8]) -> Self {
        Self { bytes, pos: 0 }
    }

    fn fail<T>(&self, what: &str) -> Result<T> {
        fail(format!("JSON: {what} at offset {}", self.pos))
    }

    fn skip_space(&mut self) {
        while self.pos < self.bytes.len()
            && matches!(self.bytes[self.pos], b' ' | b'\n' | b'\r' | b'\t')
        {
            self.pos += 1;
        }
    }

    fn literal(&mut self, word: &[u8]) -> bool {
        if self.bytes.len() - self.pos < word.len() {
            return false;
        }
        if &self.bytes[self.pos..self.pos + word.len()] != word {
            return false;
        }
        self.pos += word.len();
        true
    }

    fn append_utf8(out: &mut Vec<u8>, cp: u32) {
        if cp < 0x80 {
            out.push(cp as u8);
        } else if cp < 0x800 {
            out.push(0xC0 | (cp >> 6) as u8);
            out.push(0x80 | (cp & 0x3F) as u8);
        } else if cp < 0x10000 {
            out.push(0xE0 | (cp >> 12) as u8);
            out.push(0x80 | ((cp >> 6) & 0x3F) as u8);
            out.push(0x80 | (cp & 0x3F) as u8);
        } else {
            out.push(0xF0 | (cp >> 18) as u8);
            out.push(0x80 | ((cp >> 12) & 0x3F) as u8);
            out.push(0x80 | ((cp >> 6) & 0x3F) as u8);
            out.push(0x80 | (cp & 0x3F) as u8);
        }
    }

    fn hex4(&mut self) -> Result<u32> {
        if self.bytes.len() - self.pos < 4 {
            return self.fail("bad \\u escape");
        }
        let mut v = 0u32;
        for _ in 0..4 {
            let c = self.bytes[self.pos];
            self.pos += 1;
            v <<= 4;
            match c {
                b'0'..=b'9' => v |= (c - b'0') as u32,
                b'a'..=b'f' => v |= (c - b'a' + 10) as u32,
                b'A'..=b'F' => v |= (c - b'A' + 10) as u32,
                _ => return self.fail("bad \\u escape"),
            }
        }
        Ok(v)
    }

    fn parse_string(&mut self) -> Result<String> {
        let start = self.pos;
        let i = match self.bytes[self.pos..]
            .iter()
            .position(|&b| b == b'"' || b == b'\\')
        {
            Some(offset) => self.pos + offset,
            None => return self.fail("unterminated string"),
        };
        if self.bytes[i] == b'"' {
            self.pos = i + 1;
            return Ok(bytes_to_string(&self.bytes[start..i]));
        }
        // Slow path with escape sequences.
        let mut out = Vec::new();
        out.extend_from_slice(&self.bytes[start..i]);
        self.pos = i;
        loop {
            if self.pos >= self.bytes.len() {
                return self.fail("unterminated string");
            }
            let c = self.bytes[self.pos];
            self.pos += 1;
            if c == b'"' {
                break;
            }
            if c != b'\\' {
                out.push(c);
                continue;
            }
            if self.pos >= self.bytes.len() {
                return self.fail("unterminated string");
            }
            let escape = self.bytes[self.pos];
            self.pos += 1;
            match escape {
                b'"' => out.push(b'"'),
                b'\\' => out.push(b'\\'),
                b'/' => out.push(b'/'),
                b'b' => out.push(0x08),
                b'f' => out.push(0x0c),
                b'n' => out.push(b'\n'),
                b'r' => out.push(b'\r'),
                b't' => out.push(b'\t'),
                b'u' => {
                    let mut cp = self.hex4()?;
                    if (0xD800..0xDC00).contains(&cp)
                        && self.bytes.len() - self.pos >= 6
                        && self.bytes[self.pos] == b'\\'
                        && self.bytes[self.pos + 1] == b'u'
                    {
                        self.pos += 2;
                        let low = self.hex4()?;
                        if !(0xDC00..=0xDFFF).contains(&low) {
                            return self.fail("bad surrogate pair");
                        }
                        cp = 0x10000 + ((cp - 0xD800) << 10) + (low - 0xDC00);
                    }
                    Self::append_utf8(&mut out, cp);
                }
                _ => return self.fail("bad escape"),
            }
        }
        Ok(bytes_to_string(&out))
    }

    fn parse_value(&mut self, depth: usize) -> Result<Json> {
        if depth > 256 {
            return self.fail("nesting too deep");
        }
        self.skip_space();
        if self.pos >= self.bytes.len() {
            return self.fail("unexpected end");
        }
        match self.bytes[self.pos] {
            b'{' => self.parse_object(depth),
            b'[' => self.parse_array(depth),
            b'"' => {
                self.pos += 1;
                Ok(Json::String(self.parse_string()?))
            }
            b't' => {
                if self.literal(b"true") {
                    Ok(Json::Bool(true))
                } else {
                    self.fail("bad literal")
                }
            }
            b'f' => {
                if self.literal(b"false") {
                    Ok(Json::Bool(false))
                } else {
                    self.fail("bad literal")
                }
            }
            b'n' => {
                if self.literal(b"null") {
                    Ok(Json::Null)
                } else {
                    self.fail("bad literal")
                }
            }
            _ => {
                let start = self.pos;
                if self.bytes[self.pos] == b'-' {
                    self.pos += 1;
                }
                let digits = self.pos;
                while self.pos < self.bytes.len()
                    && matches!(
                        self.bytes[self.pos],
                        b'0'..=b'9' | b'.' | b'e' | b'E' | b'+' | b'-'
                    )
                {
                    self.pos += 1;
                }
                if self.pos == digits {
                    return self.fail("unexpected character");
                }
                Ok(Json::Number(bytes_to_string(&self.bytes[start..self.pos])))
            }
        }
    }

    fn parse_array(&mut self, depth: usize) -> Result<Json> {
        self.pos += 1;
        let mut items = Vec::new();
        self.skip_space();
        if self.pos < self.bytes.len() && self.bytes[self.pos] == b']' {
            self.pos += 1;
        } else {
            loop {
                let value = self.parse_value(depth + 1)?;
                items.push(value);
                self.skip_space();
                if self.pos >= self.bytes.len() {
                    return self.fail("unterminated array");
                }
                match self.bytes[self.pos] {
                    b',' => {
                        self.pos += 1;
                        continue;
                    }
                    b']' => {
                        self.pos += 1;
                        break;
                    }
                    _ => return self.fail("expected , or ]"),
                }
            }
        }
        Ok(Json::Array(items))
    }

    fn parse_object(&mut self, depth: usize) -> Result<Json> {
        self.pos += 1;
        let mut members = Vec::new();
        self.skip_space();
        if self.pos < self.bytes.len() && self.bytes[self.pos] == b'}' {
            self.pos += 1;
        } else {
            loop {
                self.skip_space();
                if self.pos >= self.bytes.len() || self.bytes[self.pos] != b'"' {
                    return self.fail("expected property name");
                }
                self.pos += 1;
                let name = self.parse_string()?;
                self.skip_space();
                if self.pos >= self.bytes.len() || self.bytes[self.pos] != b':' {
                    return self.fail("expected :");
                }
                self.pos += 1;
                let value = self.parse_value(depth + 1)?;
                members.push((name, value));
                self.skip_space();
                if self.pos >= self.bytes.len() {
                    return self.fail("unterminated object");
                }
                match self.bytes[self.pos] {
                    b',' => {
                        self.pos += 1;
                        continue;
                    }
                    b'}' => {
                        self.pos += 1;
                        break;
                    }
                    _ => return self.fail("expected , or }"),
                }
            }
        }
        Ok(Json::Object(members))
    }

    fn run(&mut self) -> Result<Json> {
        let root = self.parse_value(0)?;
        self.skip_space();
        if self.pos != self.bytes.len() {
            return self.fail("trailing characters");
        }
        Ok(root)
    }
}

/// Parses a JSON document from UTF-8 text.
pub fn parse(text: &str) -> Result<Json> {
    parse_bytes(text.as_bytes())
}

/// Parses a JSON document from raw bytes (strings are decoded lossily only
/// when copied, avoiding a whole-document UTF-8 pre-pass).
pub fn parse_bytes(bytes: &[u8]) -> Result<Json> {
    Parser::new(bytes).run()
}
