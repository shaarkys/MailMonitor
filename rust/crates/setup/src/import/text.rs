//! Text helpers for untrusted import data.
use mailmonitor_core::account_setup::email;

/// Upper case per character, for case-insensitive map keys.
pub fn fold(text: &str) -> String {
    text.chars().map(fold_char).collect()
}
fn fold_char(c: char) -> char {
    let mut upper = c.to_uppercase();
    match (upper.next(), upper.next()) {
        (Some(single), None) => single,
        _ => c,
    }
}
pub fn eq_ignore_case(a: &str, b: &str) -> bool {
    a.chars().map(fold_char).eq(b.chars().map(fold_char))
}
pub fn contains_ignore_case(list: &[&str], value: &str) -> bool {
    list.iter().any(|v| v.eq_ignore_ascii_case(value))
}
/// For an ASCII suffix.
pub fn strip_suffix_ignore_case<'a>(text: &'a str, suffix: &str) -> Option<&'a str> {
    let (rest, end) = text.split_at_checked(text.len().checked_sub(suffix.len())?)?;
    end.eq_ignore_ascii_case(suffix).then_some(rest)
}

pub fn truncate(text: &str, max_chars: usize) -> &str {
    text.char_indices().nth(max_chars).map_or(text, |(end, _)| &text[..end])
}

/// Without control and formatting (for example bidirectional) characters, trimmed and bounded; `None` when nothing remains.
pub fn clean(value: &str, max_chars: usize) -> Option<String> {
    let cleaned: String = value.chars().filter(|c| !c.is_control() && !is_format(*c)).take(max_chars).collect();
    let cleaned = cleaned.trim();
    (!cleaned.is_empty()).then(|| cleaned.to_owned())
}
/// [`clean`] for display names.
pub fn clean_name(value: &str) -> Option<String> {
    clean(value, 200)
}

/// Unicode general category Cf.
fn is_format(c: char) -> bool {
    matches!(u32::from(c),
        0xAD | 0x600..=0x605 | 0x61C | 0x6DD | 0x70F | 0x890..=0x891 | 0x8E2 | 0x180E | 0x200B..=0x200F
        | 0x202A..=0x202E | 0x2060..=0x2064 | 0x2066..=0x206F | 0xFEFF | 0xFFF9..=0xFFFB | 0x110BD | 0x110CD
        | 0x13430..=0x1343F | 0x1BCA0..=0x1BCA3 | 0x1D173..=0x1D17A | 0xE0001 | 0xE0020..=0xE007F)
}

/// The normalized address when `value` is a valid one.
pub fn as_email_address(value: Option<&str>) -> Option<String> {
    email::normalize(value?).map(|a| a.address())
}

pub fn is_unc(path: &str) -> bool {
    path.starts_with(r"\\") || path.starts_with("//")
}
pub fn path_segments(path: &str) -> impl Iterator<Item = &str> {
    path.split(['\\', '/'])
}
pub fn has_parent_segment(path: &str) -> bool {
    path_segments(path).any(|s| s == "..")
}
