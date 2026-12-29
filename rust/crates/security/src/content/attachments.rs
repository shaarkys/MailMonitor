//! Safe names for attachments and exported messages, and the warning about dangerous types (threat model T-MAIL-5).
use crate::text::{clean_single_line, contains_bidi_or_invisible, is_bidi_or_invisible, truncate_utf16, utf16_len};
use unicode_normalization::UnicodeNormalization;

/// Longest name, extension included (UTF-16 units).
pub const MAX_FILE_NAME_LENGTH: usize = 120;
/// Used when nothing usable remains.
pub const FALLBACK_FILE_NAME: &str = "attachment.bin";
const FALLBACK_EML_NAME: &str = "message.eml";
const MAX_EXTENSION_LENGTH: usize = 16;
const MAX_SUBJECT_STEM_LENGTH: usize = 100;

/// Turns an untrusted name into one safe file-name component: no separators, drive or UNC prefix, "..", alternate data
/// stream, characters invalid on Windows, invisible characters, reserved device name or trailing dots and spaces. The caller
/// still combines it with a folder the user chose and verifies the final path.
pub fn sanitize_file_name(name: &str) -> String {
    sanitize(name).unwrap_or_else(|| FALLBACK_FILE_NAME.to_owned())
}

/// `<subject>.eml`.
pub fn suggest_eml_file_name(subject: &str) -> String {
    let stem = clean_single_line(subject, MAX_SUBJECT_STEM_LENGTH);
    // Separators in a subject are not paths: "Re: a/b" keeps its words.
    let stem = stem.replace(['/', '\\', ':'], "_");
    sanitize(&stem).and_then(|stem| sanitize(&format!("{stem}.eml"))).unwrap_or_else(|| FALLBACK_EML_NAME.to_owned())
}

fn sanitize(name: &str) -> Option<String> {
    let name: String =
        truncate_utf16(name, 4096).nfc().filter(|&c| !is_bidi_or_invisible(c) && !c.is_control()).collect::<String>();
    // Only the last path component, whatever separator the sender used.
    let mut value = name.rsplit(['/', '\\']).next().unwrap_or_default();
    // "C:evil.exe" and "a.txt:stream".
    if let [letter, b':', ..] = value.as_bytes()
        && letter.is_ascii_alphabetic()
    {
        value = &value[2..];
    }
    let value = value.split(':').next().unwrap_or_default().replace(['<', '>', '"', '|', '?', '*'], "_");
    let value = value.split_whitespace().collect::<Vec<_>>().join(" ");
    let value = cap_length(value.trim_matches([' ', '.']));
    let value = value.trim_end_matches([' ', '.']);
    if value.is_empty() {
        return None;
    }
    let base = value.split('.').next().unwrap_or_default().trim_end_matches(' ');
    Some(if is_reserved(base) { format!("_{value}") } else { value.to_owned() })
}

fn is_reserved(base: &str) -> bool {
    let base = base.to_ascii_uppercase();
    if matches!(base.as_str(), "CON" | "PRN" | "AUX" | "NUL" | "CONIN$" | "CONOUT$" | "CLOCK$") {
        return true;
    }
    base.strip_prefix("COM").or_else(|| base.strip_prefix("LPT")).is_some_and(|number| {
        let mut chars = number.chars();
        matches!((chars.next(), chars.next()), (Some('0'..='9' | '\u{B9}' | '\u{B2}' | '\u{B3}'), None))
    })
}

fn cap_length(value: &str) -> String {
    if utf16_len(value) <= MAX_FILE_NAME_LENGTH {
        return value.to_owned();
    }
    let (stem, extension) = match value.rfind('.') {
        Some(dot) if dot > 0 && utf16_len(&value[dot..]) <= MAX_EXTENSION_LENGTH => value.split_at(dot),
        _ => (value, ""),
    };
    let stem = truncate_utf16(stem, MAX_FILE_NAME_LENGTH - utf16_len(extension)).trim_end_matches([' ', '.']);
    format!("{stem}{extension}")
}

const DANGEROUS_EXTENSIONS: &[&str] = &[
    // Windows executables, libraries and control-panel items
    "exe",
    "com",
    "scr",
    "pif",
    "cpl",
    "dll",
    "sys",
    "ocx",
    "drv",
    "msc",
    "gadget",
    "application",
    // Scripts
    "js",
    "jse",
    "vbs",
    "vbe",
    "wsf",
    "wsh",
    "ws",
    "wsc",
    "ps1",
    "psm1",
    "psd1",
    "ps1xml",
    "ps2",
    "psc1",
    "bat",
    "cmd",
    "sct",
    "hta",
    "jar",
    "py",
    "pyw",
    "pl",
    "rb",
    "sh",
    "bash",
    "zsh",
    "csh",
    "ksh",
    "command",
    "run",
    "applescript",
    "scpt",
    // Installers and packages
    "msi",
    "msp",
    "mst",
    "msix",
    "msixbundle",
    "appx",
    "appxbundle",
    "appinstaller",
    "apk",
    "app",
    "dmg",
    "pkg",
    "deb",
    "rpm",
    "xll",
    "vsto",
    "reg",
    "inf",
    "ins",
    "isp",
    // Shortcuts and shell links
    "lnk",
    "url",
    "scf",
    "website",
    "settingcontent-ms",
    "library-ms",
    "searchconnector-ms",
    "search-ms",
    "desktop",
    "diagcab",
    "shb",
    "shs",
    // Disk images and containers often used to get around the Mark of the Web
    "iso",
    "img",
    "vhd",
    "vhdx",
    "udf",
    "cab",
    "one",
    "onepkg",
    // Office documents with macros, and add-ins
    "docm",
    "dotm",
    "xlsm",
    "xltm",
    "xlam",
    "xlsb",
    "pptm",
    "potm",
    "ppam",
    "ppsm",
    "sldm",
    // Active content that opens in a browser or help viewer
    "htm",
    "html",
    "xhtml",
    "xht",
    "mht",
    "mhtml",
    "svg",
    "chm",
    "hlp",
];

/// Placed before the real extension to look harmless.
const DECOY_EXTENSIONS: &[&str] = &[
    "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "odt", "ods", "rtf", "txt", "csv", "jpg", "jpeg", "png", "gif", "bmp",
    "tif", "tiff", "heic", "mp3", "mp4", "wav", "mov", "avi",
];

/// Legitimate after one of the above ("report.pdf.p7m").
const BENIGN_SECOND_EXTENSIONS: &[&str] = &["pdf", "txt", "p7m", "p7s", "asc", "sig", "gpg", "pgp", "bak", "old"];

fn listed(list: &[&str], extension: &str) -> bool {
    list.iter().any(|entry| entry.eq_ignore_ascii_case(extension))
}

pub fn has_dangerous_extension(file_name: &str) -> bool {
    file_name.trim_end_matches([' ', '.']).rsplit_once('.').is_some_and(|(_, extension)| listed(DANGEROUS_EXTENSIONS, extension))
}

/// "invoice.pdf.exe" or "scan.jpg.zip".
pub fn has_decoy_double_extension(file_name: &str) -> bool {
    let Some((rest, last)) = file_name.trim_end_matches([' ', '.']).rsplit_once('.') else {
        return false;
    };
    let Some((_, previous)) = rest.trim_end_matches([' ', '_']).rsplit_once('.') else {
        return false;
    };
    let previous = previous.trim();
    listed(DECOY_EXTENSIONS, previous) && !previous.eq_ignore_ascii_case(last) && !listed(BENIGN_SECOND_EXTENSIONS, last)
}

/// A help for warnings only; it makes no other file safe. Invisible characters in the original name are a signal themselves.
pub fn is_potentially_dangerous(sanitized_name: &str, original_name: &str) -> bool {
    has_dangerous_extension(sanitized_name)
        || has_decoy_double_extension(sanitized_name)
        || contains_bidi_or_invisible(original_name)
}
