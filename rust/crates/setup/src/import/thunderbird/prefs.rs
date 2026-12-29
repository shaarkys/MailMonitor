//! Strict tokenizer for Mozilla preference files: `user_pref|pref|sticky_pref("name", value[, sticky|locked]);`. A data
//! parser only; after a syntax error it continues behind the next `;`, as Mozilla's parser does.
use super::super::limits;
use std::collections::HashMap;

#[derive(Clone, Debug, PartialEq, Eq)]
pub enum PrefValue {
    Text(String),
    Number(i32),
    Flag(bool),
}

#[derive(Debug, Default)]
pub struct Prefs {
    /// The last assignment wins.
    pub values: HashMap<String, PrefValue>,
    /// Skipped statements.
    pub error_count: usize,
    pub truncated_at_limit: bool,
}
impl Prefs {
    pub fn string(&self, name: &str) -> Option<&str> {
        match self.values.get(name) {
            Some(PrefValue::Text(text)) => Some(text),
            _ => None,
        }
    }
    pub fn int(&self, name: &str) -> Option<i32> {
        match self.values.get(name) {
            Some(PrefValue::Number(number)) => Some(*number),
            _ => None,
        }
    }
    pub fn bool(&self, name: &str) -> Option<bool> {
        match self.values.get(name) {
            Some(PrefValue::Flag(flag)) => Some(*flag),
            _ => None,
        }
    }
}

pub fn parse(text: &str) -> Prefs {
    let mut prefs = Prefs::default();
    let mut lexer = Lexer { text, position: 0, last_was_semicolon: false };
    loop {
        let start = lexer.next();
        if matches!(start, Ok(Token::End)) {
            return prefs;
        }
        if start.is_ok() && prefs.values.len() >= limits::MAX_PREFS {
            prefs.truncated_at_limit = true;
            return prefs;
        }
        match start.and_then(|start| statement(start, &mut lexer)) {
            Ok((name, value)) => {
                prefs.values.insert(name, value);
            }
            Err(Invalid) => {
                prefs.error_count += 1;
                lexer.skip_past_semicolon();
            }
        }
    }
}

struct Invalid;

#[derive(PartialEq, Eq)]
enum Token<'a> {
    End,
    Identifier(&'a str),
    Text(String),
    Integer(i32),
    Symbol(u8),
}

fn statement(start: Token, lexer: &mut Lexer) -> Result<(String, PrefValue), Invalid> {
    let Token::Identifier(kind @ ("user_pref" | "pref" | "sticky_pref")) = start else {
        return Err(Invalid);
    };
    lexer.expect(b'(')?;
    let Token::Text(name) = lexer.next()? else {
        return Err(Invalid);
    };
    lexer.expect(b',')?;
    let value = match lexer.next()? {
        Token::Text(text) => PrefValue::Text(text),
        Token::Integer(number) => PrefValue::Number(number),
        Token::Identifier("true") => PrefValue::Flag(true),
        Token::Identifier("false") => PrefValue::Flag(false),
        _ => return Err(Invalid),
    };
    loop {
        match lexer.next()? {
            Token::Symbol(b')') => break,
            // Attributes exist only in files with default preferences.
            Token::Symbol(b',') if kind != "user_pref" => match lexer.next()? {
                Token::Identifier("sticky" | "locked") => {}
                _ => return Err(Invalid),
            },
            _ => return Err(Invalid),
        }
    }
    lexer.expect(b';')?;
    Ok((name, value))
}

/// Works on bytes: everything significant is ASCII, which never occurs inside a multi-byte character.
struct Lexer<'a> {
    text: &'a str,
    position: usize,
    last_was_semicolon: bool,
}

impl<'a> Lexer<'a> {
    fn byte(&self, position: usize) -> Option<u8> {
        self.text.as_bytes().get(position).copied()
    }
    fn current(&self) -> Option<u8> {
        self.byte(self.position)
    }
    fn skip_while(&mut self, condition: impl Fn(u8) -> bool) {
        while self.current().is_some_and(&condition) {
            self.position += 1;
        }
    }

    fn expect(&mut self, symbol: u8) -> Result<(), Invalid> {
        if self.next()? == Token::Symbol(symbol) { Ok(()) } else { Err(Invalid) }
    }

    fn skip_past_semicolon(&mut self) {
        // The failing token was the ';' itself.
        if self.last_was_semicolon {
            return;
        }
        while let Some(c) = self.current() {
            self.position += 1;
            match c {
                b';' => return,
                // A ';' inside a string does not end the statement.
                b'"' | b'\'' if self.string_body(c).is_err() => return,
                _ => {}
            }
        }
    }

    fn next(&mut self) -> Result<Token<'a>, Invalid> {
        self.last_was_semicolon = false;
        let token = self.token()?;
        self.last_was_semicolon = token == Token::Symbol(b';');
        Ok(token)
    }

    fn token(&mut self) -> Result<Token<'a>, Invalid> {
        self.skip_trivia();
        let Some(c) = self.current().filter(|c| *c != 0) else {
            self.position = self.text.len();
            return Ok(Token::End);
        };
        let start = self.position;
        self.position += 1;
        match c {
            b'"' | b'\'' => self.string_body(c).map(Token::Text),
            b'(' | b')' | b',' | b';' => Ok(Token::Symbol(c)),
            b'a'..=b'z' | b'A'..=b'Z' | b'_' => {
                self.skip_while(|c| c.is_ascii_alphanumeric() || c == b'_');
                Ok(Token::Identifier(&self.text[start..self.position]))
            }
            b'0'..=b'9' | b'+' | b'-' if c.is_ascii_digit() || self.current().is_some_and(|c| c.is_ascii_digit()) => {
                self.skip_while(|c| c.is_ascii_digit());
                if self.current().is_some_and(|c| c.is_ascii_alphabetic() || c == b'_') {
                    return Err(Invalid);
                }
                self.text[start..self.position].parse().map(Token::Integer).map_err(|_| Invalid)
            }
            _ => Err(Invalid),
        }
    }

    /// The string behind its opening quote. After an invalid escape the rest of the string is consumed.
    fn string_body(&mut self, quote: u8) -> Result<String, Invalid> {
        let start = self.position;
        self.read_string(quote).inspect_err(|_| {
            self.position = start;
            while let Some(c) = self.current() {
                self.position += 1;
                if c == b'\\' {
                    self.position = (self.position + 1).min(self.text.len());
                } else if c == quote {
                    break;
                }
            }
        })
    }

    fn read_string(&mut self, quote: u8) -> Result<String, Invalid> {
        let mut result = String::new();
        loop {
            let start = self.position;
            self.skip_while(|c| c != quote && c != b'\\' && c != 0);
            result.push_str(&self.text[start..self.position]);
            let end = self.current();
            self.position += 1;
            if end == Some(quote) {
                return Ok(result);
            }
            if end != Some(b'\\') {
                return Err(Invalid);
            }
            let escape = self.current().ok_or(Invalid)?;
            self.position += 1;
            result.push(match escape {
                b'"' | b'\'' | b'\\' => char::from(escape),
                b'n' => '\n',
                b'r' => '\r',
                b'x' => char::from_u32(self.hex(2)?).ok_or(Invalid)?,
                b'u' => self.unicode_escape()?,
                _ => return Err(Invalid),
            });
        }
    }

    /// `\uNNNN`; a character outside the basic plane is an escaped surrogate pair.
    fn unicode_escape(&mut self) -> Result<char, Invalid> {
        let unit = self.hex(4)?;
        if !(0xD800..0xDC00).contains(&unit) {
            // Also refuses a lone low surrogate.
            return char::from_u32(unit).ok_or(Invalid);
        }
        if self.current() != Some(b'\\') || self.byte(self.position + 1) != Some(b'u') {
            return Err(Invalid);
        }
        self.position += 2;
        let low = self.hex(4)?;
        if !(0xDC00..0xE000).contains(&low) {
            return Err(Invalid);
        }
        char::from_u32(0x10000 + ((unit - 0xD800) << 10) + (low - 0xDC00)).ok_or(Invalid)
    }

    /// Zero is refused.
    fn hex(&mut self, digits: usize) -> Result<u32, Invalid> {
        let text = self.text.get(self.position..self.position + digits).ok_or(Invalid)?;
        if !text.bytes().all(|b| b.is_ascii_hexdigit()) {
            return Err(Invalid);
        }
        self.position += digits;
        u32::from_str_radix(text, 16).ok().filter(|v| *v != 0).ok_or(Invalid)
    }

    fn skip_trivia(&mut self) {
        while let Some(c) = self.current() {
            match (c, self.byte(self.position + 1)) {
                (b' ' | b'\t' | 0x0b | 0x0c | b'\r' | b'\n', _) => self.position += 1,
                (b'#', _) | (b'/', Some(b'/')) => self.skip_while(|c| c != b'\n' && c != b'\r'),
                (b'/', Some(b'*')) => {
                    let body = self.position + 2;
                    let end = self.text[body..].find("*/");
                    self.position = end.map_or(self.text.len(), |end| body + end + 2);
                }
                _ => return,
            }
        }
    }
}
