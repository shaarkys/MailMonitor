//! PopMan's settings tree, value semantics, text encodings and INI grammar.
use super::super::{limits, text::eq_ignore_case};
use encoding_rs::Encoding;
use mailmonitor_core::import::{ImportError, ImportNotice, ImportNoticeCode, SUPPORTED_LEGACY_CODE_PAGES};

#[derive(Clone, Debug, PartialEq, Eq)]
pub enum PopManData {
    /// INI value or REG_SZ.
    Text(String),
    Dword(u32),
    UnsupportedType,
}

/// A key with values and child keys, from the INI file or the registry.
#[derive(Clone, Debug, Default)]
pub struct PopManKey {
    pub name: String,
    pub values: Vec<(String, PopManData)>,
    pub children: Vec<PopManKey>,
}
impl PopManKey {
    pub fn new(name: impl Into<String>) -> Self {
        Self { name: name.into(), ..Default::default() }
    }
    fn child_index(&self, name: &str) -> Option<usize> {
        self.children.iter().position(|c| eq_ignore_case(&c.name, name))
    }
    pub fn add_child(&mut self, name: &str) -> &mut Self {
        let index = self.children.len();
        self.children.push(Self::new(name));
        &mut self.children[index]
    }
    pub fn get_or_add_child(&mut self, name: &str) -> &mut Self {
        match self.child_index(name) {
            Some(index) => &mut self.children[index],
            None => self.add_child(name),
        }
    }
    /// The last assignment of a name wins.
    pub fn set_value(&mut self, name: &str, data: PopManData) {
        match self.values.iter_mut().find(|(n, _)| n == name) {
            Some((_, value)) => *value = data,
            None => self.values.push((name.to_owned(), data)),
        }
    }
    /// The first match of each path segment, ignoring case, as PopMan looks keys up.
    pub fn find(&self, path: &str) -> Option<&Self> {
        path.split('\\').filter(|s| !s.is_empty()).try_fold(self, |key, name| Some(&key.children[key.child_index(name)?]))
    }
}

pub struct PopManSettings {
    pub root: PopManKey,
    /// True for the INI file, false for the registry.
    pub value_names_case_sensitive: bool,
}
impl PopManSettings {
    pub fn reader(&self, path: &str) -> PopManKeyReader<'_> {
        PopManKeyReader::new(self.root.find(path), self.value_names_case_sensitive)
    }
}

/// Typed reads with PopMan's semantics.
pub struct PopManKeyReader<'a> {
    pub key: Option<&'a PopManKey>,
    case_sensitive: bool,
    /// Requested names that exist only with a different case, which PopMan ignores.
    pub case_mismatches: Vec<&'static str>,
}
impl<'a> PopManKeyReader<'a> {
    pub fn new(key: Option<&'a PopManKey>, case_sensitive: bool) -> Self {
        Self { key, case_sensitive, case_mismatches: vec![] }
    }
    pub fn values(&self) -> &'a [(String, PopManData)] {
        self.key.map_or(&[], |k| &k.values)
    }
    pub fn has(&mut self, name: &'static str) -> bool {
        self.find(name).is_some()
    }
    /// `None` also for unsupported registry types.
    pub fn find(&mut self, name: &'static str) -> Option<&'a PopManData> {
        let matching = |case_sensitive: bool| {
            let same = |n: &str| if case_sensitive { n == name } else { eq_ignore_case(n, name) };
            self.values().iter().rfind(|(n, _)| same(n)).map(|(_, data)| data)
        };
        let value = matching(self.case_sensitive);
        if value.is_none() && matching(false).is_some() && !self.case_mismatches.contains(&name) {
            self.case_mismatches.push(name);
        }
        value.filter(|v| **v != PopManData::UnsupportedType)
    }
    /// True when a non-empty value is present. For secrets, whose value must not be used.
    pub fn is_set(&mut self, name: &'static str) -> Option<bool> {
        self.find(name).map(|v| !matches!(v, PopManData::Text(t) if t.is_empty()))
    }
    pub fn string(&mut self, name: &'static str) -> Option<String> {
        match self.find(name)? {
            PopManData::Text(text) => Some(unescape(text)),
            PopManData::Dword(number) => Some(number.to_string()),
            PopManData::UnsupportedType => None,
        }
    }
    /// `strtol`; PopMan turns a saturated value into -1.
    pub fn int(&mut self, name: &'static str) -> Option<i64> {
        match self.find(name)? {
            PopManData::Dword(number) => Some(i64::from(number.cast_signed())),
            PopManData::Text(text) => {
                let (negative, magnitude) = parse_digits(text);
                let value = if negative { -magnitude } else { magnitude };
                let value = value.clamp(i32::MIN.into(), i32::MAX.into());
                Some(if value == i64::from(i32::MAX) { -1 } else { value })
            }
            PopManData::UnsupportedType => None,
        }
    }
    /// `strtoul`: a minus sign negates modulo 2^32.
    pub fn uint(&mut self, name: &'static str) -> Option<u32> {
        match self.find(name)? {
            PopManData::Dword(number) => Some(*number),
            PopManData::Text(text) => {
                let (negative, magnitude) = parse_digits(text);
                let value = u32::try_from(magnitude);
                Some(value.map_or(u32::MAX, |v| if negative { v.wrapping_neg() } else { v }))
            }
            PopManData::UnsupportedType => None,
        }
    }
    pub fn bool(&mut self, name: &'static str) -> Option<bool> {
        self.int(name).map(|n| n != 0)
    }
}

/// Leading whitespace, an optional sign and digits; anything else is 0. Saturates far above `u32::MAX`.
fn parse_digits(text: &str) -> (bool, i64) {
    let text = text.trim_start_matches([' ', '\t', '\n', '\x0b', '\x0c', '\r']);
    let negative = text.starts_with('-');
    let digits = text.strip_prefix(['+', '-']).unwrap_or(text).bytes().take_while(u8::is_ascii_digit);
    let magnitude = digits.fold(0i64, |sum, digit| if sum < 100_000_000_000 { sum * 10 + i64::from(digit - b'0') } else { sum });
    (negative, magnitude)
}

/// `§§` is `§`, `§r` is CR, `§n` is LF; other pairs stay and a trailing `§` is dropped.
pub fn unescape(text: &str) -> String {
    let mut result = String::with_capacity(text.len());
    let mut chars = text.chars();
    while let Some(c) = chars.next() {
        if c != '§' {
            result.push(c);
            continue;
        }
        match chars.next() {
            Some('§') => result.push('§'),
            Some('r') => result.push('\r'),
            Some('n') => result.push('\n'),
            Some(other) => result.extend(['§', other]),
            None => {}
        }
    }
    result
}

pub struct DecodedText {
    pub text: String,
    pub encoding_name: &'static str,
    pub notice: ImportNotice,
}

fn legacy_encoding(code_page: u32) -> Option<(&'static Encoding, &'static str)> {
    use encoding_rs::*;
    Some(match code_page {
        874 => (WINDOWS_874, "windows-874"),
        932 => (SHIFT_JIS, "shift_jis"),
        936 => (GBK, "gb2312"),
        949 => (EUC_KR, "ks_c_5601-1987"),
        950 => (BIG5, "big5"),
        1250 => (WINDOWS_1250, "windows-1250"),
        1251 => (WINDOWS_1251, "windows-1251"),
        1252 => (WINDOWS_1252, "windows-1252"),
        1253 => (WINDOWS_1253, "windows-1253"),
        1254 => (WINDOWS_1254, "windows-1254"),
        1255 => (WINDOWS_1255, "windows-1255"),
        1256 => (WINDOWS_1256, "windows-1256"),
        1257 => (WINDOWS_1257, "windows-1257"),
        1258 => (WINDOWS_1258, "windows-1258"),
        _ => return None,
    })
}

#[cfg(windows)]
fn system_code_page() -> u32 {
    // SAFETY: the function has no parameters and no preconditions.
    unsafe { windows::Win32::Globalization::GetACP() }
}
#[cfg(not(windows))]
fn system_code_page() -> u32 {
    1252
}

/// `PopMan.ini` and the sender lists: the chosen code page, else UTF-8 when marked or valid, else the system's code page.
pub fn decode_ansi_file(bytes: &[u8], code_page_override: Option<u32>) -> Result<DecodedText, ImportError> {
    let utf8 = |text: &str, notice| DecodedText { text: text.to_owned(), encoding_name: "utf-8", notice };
    if code_page_override.is_none() {
        if let Some(rest) = bytes.strip_prefix(b"\xEF\xBB\xBF") {
            return Ok(utf8(&String::from_utf8_lossy(rest), ImportNotice::info(ImportNoticeCode::SourceEncodingUtf8)));
        }
        if let Some(text) = std::str::from_utf8(bytes).ok().filter(|t| !t.is_ascii()) {
            return Ok(utf8(text, ImportNotice::warning(ImportNoticeCode::SourceEncodingUtf8Detected)));
        }
    }
    let (code_page, (encoding, encoding_name)) = match code_page_override {
        Some(chosen) => {
            let encoding = legacy_encoding(chosen).filter(|_| SUPPORTED_LEGACY_CODE_PAGES.contains(&chosen));
            let error = "The selected code page is not supported for import.";
            (chosen, encoding.ok_or(ImportError::source(ImportNoticeCode::SourceEncodingCodePage, error))?)
        }
        None => {
            let system = system_code_page();
            let fallback = (1252, (encoding_rs::WINDOWS_1252, "windows-1252"));
            legacy_encoding(system).map_or(fallback, |encoding| (system, encoding))
        }
    };
    Ok(DecodedText {
        text: encoding.decode_without_bom_handling(bytes).0.into_owned(),
        encoding_name,
        notice: ImportNotice::info(ImportNoticeCode::SourceEncodingCodePage).arg(code_page.to_string()),
    })
}

/// The rules file is UTF-8 with a byte order mark, otherwise one byte per character, as PopMan 1.3.18 reads it.
pub fn decode_rules_file(bytes: &[u8]) -> String {
    match bytes.strip_prefix(b"\xEF\xBB\xBF") {
        Some(rest) => String::from_utf8_lossy(rest).into_owned(),
        None => bytes.iter().copied().map(char::from).collect(),
    }
}

/// Every section header creates a new node for its last path segment; values are verbatim; there are no comments.
pub fn parse_ini(text: &str, notices: &mut Vec<ImportNotice>) -> PopManSettings {
    let mut root = PopManKey::default();
    // Indexes of the current section from the root.
    let mut current: Vec<usize> = vec![];
    let mut values = 0;
    // PopMan writes CRLF only.
    let mut rest = text;
    let mut other_line_ending = false;
    while !rest.is_empty() {
        let end = rest.find(['\r', '\n']).unwrap_or(rest.len());
        let (line, after) = rest.split_at(end);
        rest = match after.strip_prefix("\r\n") {
            Some(next) => next,
            None if after.is_empty() => after,
            None => {
                other_line_ending = true;
                &after[1..]
            }
        };
        let content = line.trim_start_matches([' ', '\t']);
        if let Some(header) = content.strip_prefix('[') {
            let name = header.split_once(']').map_or(header, |(name, _)| name);
            if !name.is_empty() {
                current = create_section(&mut root, name);
            }
            continue;
        }
        let Some((name, value)) = content.split_once('=').filter(|(name, _)| !name.is_empty()) else {
            continue;
        };
        values += 1;
        if values > limits::MAX_SETTINGS_KEYS {
            if values == limits::MAX_SETTINGS_KEYS + 1 {
                notices.push(ImportNotice::warning(ImportNoticeCode::SourceLimitExceeded).arg("values"));
            }
            continue;
        }
        let section = current.iter().fold(&mut root, |key, index| &mut key.children[*index]);
        section.set_value(name, PopManData::Text(value.to_owned()));
    }
    if other_line_ending {
        notices.push(ImportNotice::info(ImportNoticeCode::SourceLineEndingsNotCrlf));
    }
    PopManSettings { root, value_names_case_sensitive: true }
}

fn create_section(root: &mut PopManKey, path: &str) -> Vec<usize> {
    let segments: Vec<_> = path.split('\\').filter(|s| !s.is_empty()).collect();
    let mut indexes = vec![];
    let mut key = root;
    for (position, name) in segments.iter().enumerate() {
        let existing = if position + 1 < segments.len() { key.child_index(name) } else { None };
        let index = existing.unwrap_or_else(|| {
            key.add_child(name);
            key.children.len() - 1
        });
        indexes.push(index);
        key = &mut key.children[index];
    }
    indexes
}
