//! JSON as `System.Text.Json` reads and writes it, so both versions of the application produce the same bytes.
use serde::Serialize;
use serde_json::{
    Serializer, Value,
    ser::{CharEscape, Formatter},
};
use std::io::{self, Write};

/// Deepest nesting of arrays and objects that is read.
pub(crate) const MAX_DEPTH: usize = 64;

const NEW_LINE: &[u8] = if cfg!(windows) { b"\r\n" } else { b"\n" };

/// Default encoder of .NET: everything outside plain ASCII and the characters with a meaning in HTML is `\uXXXX`.
struct DotNetFormatter {
    indented: bool,
    depth: usize,
    has_value: bool,
}

impl DotNetFormatter {
    fn line<W: ?Sized + Write>(&self, w: &mut W) -> io::Result<()> {
        if self.indented {
            w.write_all(NEW_LINE)?;
            for _ in 0..self.depth {
                w.write_all(b"  ")?;
            }
        }
        Ok(())
    }
    fn open<W: ?Sized + Write>(&mut self, w: &mut W, bracket: &[u8]) -> io::Result<()> {
        self.depth += 1;
        self.has_value = false;
        w.write_all(bracket)
    }
    fn close<W: ?Sized + Write>(&mut self, w: &mut W, bracket: &[u8]) -> io::Result<()> {
        self.depth -= 1;
        if self.has_value {
            self.line(w)?;
        }
        self.has_value = true;
        w.write_all(bracket)
    }
    fn item<W: ?Sized + Write>(&mut self, w: &mut W, first: bool) -> io::Result<()> {
        if !first {
            w.write_all(b",")?;
        }
        self.line(w)
    }
}

impl Formatter for DotNetFormatter {
    fn write_f64<W: ?Sized + Write>(&mut self, w: &mut W, value: f64) -> io::Result<()> {
        // `Display` is the shortest text that round-trips, without ".0" on whole numbers.
        write!(w, "{value}")
    }
    fn begin_array<W: ?Sized + Write>(&mut self, w: &mut W) -> io::Result<()> {
        self.open(w, b"[")
    }
    fn end_array<W: ?Sized + Write>(&mut self, w: &mut W) -> io::Result<()> {
        self.close(w, b"]")
    }
    fn begin_array_value<W: ?Sized + Write>(&mut self, w: &mut W, first: bool) -> io::Result<()> {
        self.item(w, first)
    }
    fn end_array_value<W: ?Sized + Write>(&mut self, _: &mut W) -> io::Result<()> {
        self.has_value = true;
        Ok(())
    }
    fn begin_object<W: ?Sized + Write>(&mut self, w: &mut W) -> io::Result<()> {
        self.open(w, b"{")
    }
    fn end_object<W: ?Sized + Write>(&mut self, w: &mut W) -> io::Result<()> {
        self.close(w, b"}")
    }
    fn begin_object_key<W: ?Sized + Write>(&mut self, w: &mut W, first: bool) -> io::Result<()> {
        self.item(w, first)
    }
    fn begin_object_value<W: ?Sized + Write>(&mut self, w: &mut W) -> io::Result<()> {
        w.write_all(if self.indented { b": " } else { b":" })
    }
    fn end_object_value<W: ?Sized + Write>(&mut self, _: &mut W) -> io::Result<()> {
        self.has_value = true;
        Ok(())
    }
    fn write_string_fragment<W: ?Sized + Write>(&mut self, w: &mut W, fragment: &str) -> io::Result<()> {
        let mut plain = 0;
        for (i, c) in fragment.char_indices() {
            if c.is_ascii() && !matches!(c, '<' | '>' | '&' | '\'' | '+' | '`' | '\x7f') {
                continue;
            }
            w.write_all(&fragment.as_bytes()[plain..i])?;
            for unit in c.encode_utf16(&mut [0; 2]) {
                write!(w, "\\u{unit:04X}")?;
            }
            plain = i + c.len_utf8();
        }
        w.write_all(&fragment.as_bytes()[plain..])
    }
    fn write_char_escape<W: ?Sized + Write>(&mut self, w: &mut W, escape: CharEscape) -> io::Result<()> {
        match escape {
            CharEscape::Quote => w.write_all(b"\\u0022"),
            CharEscape::ReverseSolidus => w.write_all(b"\\\\"),
            CharEscape::Solidus => w.write_all(b"/"),
            CharEscape::Backspace => w.write_all(b"\\b"),
            CharEscape::FormFeed => w.write_all(b"\\f"),
            CharEscape::LineFeed => w.write_all(b"\\n"),
            CharEscape::CarriageReturn => w.write_all(b"\\r"),
            CharEscape::Tab => w.write_all(b"\\t"),
            CharEscape::AsciiControl(b) => write!(w, "\\u{b:04X}"),
        }
    }
}

fn write<T: Serialize + ?Sized>(value: &T, indented: bool) -> serde_json::Result<Vec<u8>> {
    let mut bytes = Vec::with_capacity(256);
    let formatter = DotNetFormatter { indented, depth: 0, has_value: false };
    value.serialize(&mut Serializer::with_formatter(&mut bytes, formatter))?;
    Ok(bytes)
}

pub(crate) fn to_indented<T: Serialize + ?Sized>(value: &T) -> serde_json::Result<Vec<u8>> {
    write(value, true)
}

/// One line, for database columns. The stored types (strings, lists, maps with string keys) cannot fail.
pub(crate) fn to_compact<T: Serialize + ?Sized>(value: &T) -> String {
    write(value, false).ok().and_then(|b| String::from_utf8(b).ok()).unwrap_or_default()
}

pub(crate) fn without_bom(bytes: &[u8]) -> &[u8] {
    bytes.strip_prefix(b"\xEF\xBB\xBF").unwrap_or(bytes)
}

/// Strict JSON (no comments, no trailing commas, bounded nesting). The error names the position, never the content.
pub(crate) fn parse(bytes: &[u8]) -> Result<Value, String> {
    let (mut depth, mut in_string, mut escaped) = (0usize, false, false);
    for (i, b) in bytes.iter().enumerate() {
        match b {
            _ if escaped => escaped = false,
            b'\\' if in_string => escaped = true,
            b'"' => in_string = !in_string,
            _ if in_string => {}
            b'[' | b'{' => {
                depth += 1;
                if depth > MAX_DEPTH {
                    return Err(format!("The JSON is nested too deeply at byte {i}."));
                }
            }
            b']' | b'}' => depth = depth.saturating_sub(1),
            _ => {}
        }
    }
    serde_json::from_slice(bytes).map_err(|e| format!("Invalid JSON at line {}, column {}.", e.line(), e.column()))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn writes_like_dotnet() {
        assert_eq!(
            to_compact("Práce <a> & \"b\" + 'x' ` 😀\\\n\u{1}/"),
            r#""Pr\u00E1ce \u003Ca\u003E \u0026 \u0022b\u0022 \u002B \u0027x\u0027 \u0060 \uD83D\uDE00\\\n\u0001/""#
        );
        assert_eq!(to_compact(&[768.0, 0.1, -10.0]), "[768,0.1,-10]");
        let value = serde_json::json!({ "a": [], "b": {}, "c": [1, { "d": null }] });
        let text = String::from_utf8(to_indented(&value).unwrap()).unwrap().replace("\r\n", "\n");
        assert_eq!(text, "{\n  \"a\": [],\n  \"b\": {},\n  \"c\": [\n    1,\n    {\n      \"d\": null\n    }\n  ]\n}");
    }

    #[test]
    fn nesting_is_bounded_and_errors_carry_no_content() {
        let nested = |n: usize| format!("{}{}", "[".repeat(n), "]".repeat(n));
        assert!(parse(nested(MAX_DEPTH).as_bytes()).is_ok());
        assert!(parse(nested(MAX_DEPTH + 1).as_bytes()).is_err());
        assert!(parse(format!("\"{}\"", "[".repeat(100)).as_bytes()).is_ok());
        for bad in ["{ \"a\": \"hunter2\" ", "[1,]", "[1] /* hunter2 */", ""] {
            assert!(!parse(bad.as_bytes()).unwrap_err().contains("hunter2"));
        }
    }
}
