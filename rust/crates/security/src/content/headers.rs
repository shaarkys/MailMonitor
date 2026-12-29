//! Formats raw header fields for the "view headers" dialog: unfolded, invisible characters shown as escapes, and bounded, so
//! that a hostile message cannot flood the dialog.
use crate::text::{escape_invisible, truncate_utf16, utf16_len};

/// Longest output line (RFC 5322).
pub const MAX_LINE_LENGTH: usize = 998;
pub const MAX_HEADERS: usize = 1000;
/// Longest block, apart from the final notice.
pub const MAX_TOTAL_LENGTH: usize = 512 * 1024;
const MAX_FIELD_NAME_LENGTH: usize = 128;
const OMITTED: &str = "[further headers omitted]\n";

pub fn format_headers<'a>(headers: impl IntoIterator<Item = (&'a str, &'a str)>) -> String {
    let mut out = String::new();
    let mut length = 0;
    for (count, (field, value)) in headers.into_iter().enumerate() {
        let field = if field.is_empty() { "(empty)" } else { field };
        // Unfolding only shortens a value, so a bounded part of it is enough for one line.
        let value = unfold(truncate_utf16(value, MAX_LINE_LENGTH * 4));
        let mut line = format!(
            "{}: {}",
            escape_invisible(field, MAX_FIELD_NAME_LENGTH),
            if value.is_empty() { value } else { escape_invisible(&value, MAX_LINE_LENGTH) }
        );
        if utf16_len(&line) > MAX_LINE_LENGTH {
            line = format!("{}\u{2026}", truncate_utf16(&line, MAX_LINE_LENGTH - 1));
        }
        length += utf16_len(&line) + 1;
        if count == MAX_HEADERS || length > MAX_TOTAL_LENGTH {
            out.push_str(OMITTED);
            break;
        }
        out.push_str(&line);
        out.push('\n');
    }
    out
}

/// RFC 5322: a line break followed by white space becomes the white space. Any other line break stays and is shown escaped.
fn unfold(value: &str) -> String {
    let mut out = String::with_capacity(value.len());
    let mut chars = value.chars().peekable();
    while let Some(c) = chars.next() {
        let next = chars.peek();
        if (c == '\r' && next == Some(&'\n')) || (matches!(c, '\r' | '\n') && matches!(next, Some(' ' | '\t'))) {
            continue;
        }
        out.push(c);
    }
    out.trim().to_owned()
}
