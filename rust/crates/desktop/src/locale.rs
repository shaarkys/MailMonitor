//! Regional formats of the user (dates, times, decimal separator), which may differ from the language of the texts.

use chrono::{DateTime, Datelike, Local, NaiveDateTime, Timelike, Utc};
use std::cmp::Ordering;

pub fn to_local(utc: DateTime<Utc>) -> NaiveDateTime {
    utc.with_timezone(&Local).naive_local()
}

/// Alphabetical order of the user's region (in Czech, "č" follows "c" and "ch" follows "h").
pub fn compare(a: &str, b: &str) -> Ordering {
    #[cfg(windows)]
    if let Some(order) = native::compare(a, b) {
        return order;
    }
    a.to_lowercase().cmp(&b.to_lowercase())
}

/// Short date and time without seconds, as in "28.12.2026 23:58".
pub fn date_time(utc: DateTime<Utc>) -> String {
    local_date_time(to_local(utc))
}

#[cfg(windows)]
mod native {
    use super::*;
    use windows::{
        Win32::{
            Foundation::SYSTEMTIME,
            Globalization::{
                CompareStringEx, DATE_SHORTDATE, GetDateFormatEx, GetLocaleInfoEx, GetTimeFormatEx, GetUserDefaultUILanguage, LCIDToLocaleName, LOCALE_SDECIMAL,
                NORM_LINGUISTIC_CASING, TIME_NOSECONDS,
            },
        },
        core::PCWSTR,
    };

    fn text(buffer: &[u16], length: i32) -> Option<String> {
        (length > 1).then(|| String::from_utf16_lossy(&buffer[..length as usize - 1]))
    }

    pub fn format(value: NaiveDateTime) -> Option<String> {
        let time = SYSTEMTIME {
            wYear: u16::try_from(value.year()).ok()?,
            wMonth: value.month() as u16,
            wDayOfWeek: value.weekday().num_days_from_sunday() as u16,
            wDay: value.day() as u16,
            wHour: value.hour() as u16,
            wMinute: value.minute() as u16,
            wSecond: value.second() as u16,
            wMilliseconds: 0,
        };
        let (mut date, mut clock) = ([0u16; 80], [0u16; 80]);
        // SAFETY: the structure and both buffers live for the duration of the calls; the buffer length is passed as a slice.
        let (d, t) = unsafe {
            (
                GetDateFormatEx(PCWSTR::null(), DATE_SHORTDATE, Some(&time), PCWSTR::null(), Some(&mut date), PCWSTR::null()),
                GetTimeFormatEx(PCWSTR::null(), TIME_NOSECONDS, Some(&time), PCWSTR::null(), Some(&mut clock)),
            )
        };
        Some(format!("{} {}", text(&date, d)?, text(&clock, t)?))
    }

    pub fn compare(a: &str, b: &str) -> Option<Ordering> {
        let (a, b): (Vec<u16>, Vec<u16>) = (a.encode_utf16().collect(), b.encode_utf16().collect());
        // SAFETY: both texts live for the duration of the call and are passed with their lengths.
        let result = unsafe { CompareStringEx(PCWSTR::null(), NORM_LINGUISTIC_CASING, &a, &b, None, None, None) };
        // 0 means an error; 1, 2 and 3 are less, equal and greater.
        (result.0 != 0).then(|| result.0.cmp(&2))
    }

    pub fn decimal_separator() -> Option<String> {
        let mut buffer = [0u16; 8];
        // SAFETY: the buffer lives for the duration of the call and is passed with its length.
        let length = unsafe { GetLocaleInfoEx(PCWSTR::null(), LOCALE_SDECIMAL, Some(&mut buffer)) };
        text(&buffer, length)
    }

    pub fn ui_language() -> Option<String> {
        let mut buffer = [0u16; 85];
        // SAFETY: no pointers in the first call; the buffer of the second one is passed with its length.
        let length = unsafe { LCIDToLocaleName(u32::from(GetUserDefaultUILanguage()), Some(&mut buffer), 0) };
        text(&buffer, length)
    }
}

#[cfg(windows)]
fn local_date_time(value: NaiveDateTime) -> String {
    native::format(value).unwrap_or_else(|| value.format("%Y-%m-%d %H:%M").to_string())
}

#[cfg(not(windows))]
fn local_date_time(value: NaiveDateTime) -> String {
    value.format("%Y-%m-%d %H:%M").to_string()
}

/// Language of the Windows user interface, such as "cs-CZ".
pub fn ui_language() -> String {
    #[cfg(windows)]
    if let Some(name) = native::ui_language() {
        return name;
    }
    std::env::var("LANG").unwrap_or_else(|_| "en".into()).replace('_', "-")
}

pub fn decimal_separator() -> &'static str {
    static SEPARATOR: std::sync::OnceLock<String> = std::sync::OnceLock::new();
    SEPARATOR.get_or_init(|| {
        #[cfg(windows)]
        if let Some(separator) = native::decimal_separator() {
            return separator;
        }
        ".".into()
    })
}

/// A number with at most `decimals` decimal places and no trailing zeros.
pub fn number(value: f64, decimals: usize, separator: &str) -> String {
    let text = format!("{value:.decimals$}");
    let text = if decimals > 0 { text.trim_end_matches('0').trim_end_matches('.') } else { &text };
    text.replace('.', separator)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn numbers_drop_trailing_zeros_and_use_the_separator() {
        assert_eq!(number(1.25, 1, ","), "1,2");
        assert_eq!(number(3.0, 1, ","), "3");
        assert_eq!(number(10.0, 0, ","), "10");
        assert_eq!(number(12.34, 1, "."), "12.3");
    }

    #[test]
    fn dates_contain_day_and_time() {
        let value = NaiveDateTime::parse_from_str("2026-12-28 23:58:07", "%Y-%m-%d %H:%M:%S").unwrap();
        let text = local_date_time(value);
        assert!(text.contains("28") && text.contains("58") && !text.contains("07"), "{text}");
        assert!(!ui_language().is_empty());
    }
}
