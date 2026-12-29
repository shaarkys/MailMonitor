//! Neutralizes characters in untrusted text (mail headers, bodies, file names, URLs) that can disguise what the user sees:
//! bidirectional overrides and isolates, invisible formatting characters and control characters (threat model T-MAIL-3).
//!
//! All lengths are UTF-16 code units, as in the .NET application, so that both cut texts at the same place.

/// Bidi embedding/override/isolate controls, directional and zero-width marks, word joiner and invisible operators,
/// the Mongolian vowel separator and the BOM.
pub fn is_bidi_or_invisible(c: char) -> bool {
    matches!(c,
        '\u{202A}'..='\u{202E}' | '\u{2066}'..='\u{2069}' | '\u{200B}'..='\u{200F}' | '\u{2060}'..='\u{2064}'
        | '\u{061C}' | '\u{180E}' | '\u{FEFF}')
}

pub fn contains_bidi_or_invisible(text: &str) -> bool {
    text.chars().any(is_bidi_or_invisible)
}

pub fn utf16_len(text: &str) -> usize {
    text.chars().map(char::len_utf16).sum()
}

/// The longest prefix of at most `max` UTF-16 units.
pub fn truncate_utf16(text: &str, max: usize) -> &str {
    let mut length = 0;
    for (index, c) in text.char_indices() {
        length += c.len_utf16();
        if length > max {
            return &text[..index];
        }
    }
    text
}

/// Removes invisible and control characters for multi-line display. Tabs and line feeds are kept; CR LF and CR become LF.
pub fn clean_multiline(text: &str, max: usize) -> String {
    clean(text, false, max).0
}

/// Like [`clean_multiline`], and reports whether the text was cut.
pub fn clean_multiline_checked(text: &str, max: usize) -> (String, bool) {
    clean(text, false, max)
}

/// Removes invisible and control characters and turns every run of white space into one space.
pub fn clean_single_line(text: &str, max: usize) -> String {
    clean(text, true, max).0
}

/// Replaces invisible and control characters with visible escapes such as `\u202E`, so that the user can see them.
pub fn escape_invisible(text: &str, max: usize) -> String {
    let mut out = String::with_capacity(text.len().min(max));
    let mut length = 0;
    let mut cut = false;
    for c in text.chars() {
        if length >= max {
            cut = true;
            break;
        }
        if is_bidi_or_invisible(c) || c.is_control() {
            out.push_str(&format!("\\u{:04X}", c as u32));
            length += 6;
        } else {
            out.push(c);
            length += c.len_utf16();
        }
    }
    if cut || length > max { format!("{}\u{2026}", truncate_utf16(&out, max.saturating_sub(1))) } else { out }
}

fn clean(text: &str, single_line: bool, max: usize) -> (String, bool) {
    let mut out = String::with_capacity(text.len().min(max));
    let mut length = 0;
    let mut pending_space = false;
    let mut chars = text.chars().peekable();
    while let Some(mut c) = chars.next() {
        if is_bidi_or_invisible(c) {
            continue;
        }
        if single_line {
            if c.is_whitespace() || c.is_control() {
                pending_space = !out.is_empty();
                continue;
            }
            if pending_space {
                if length >= max {
                    return (out, true);
                }
                out.push(' ');
                length += 1;
                pending_space = false;
            }
        } else if c == '\r' {
            if chars.peek() == Some(&'\n') {
                continue;
            }
            c = '\n';
        } else if c != '\n' && c != '\t' && c.is_control() {
            continue;
        }
        if length + c.len_utf16() > max {
            return (out, true);
        }
        out.push(c);
        length += c.len_utf16();
    }
    (out, false)
}
