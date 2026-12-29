//! Texts of the user interface in English and Czech; the table is generated from the .NET resource files by `build.rs`.

use std::sync::atomic::{AtomicU8, Ordering};

include!(concat!(env!("OUT_DIR"), "/strings.rs"));

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Language {
    English = 0,
    Czech = 1,
}

static LANGUAGE: AtomicU8 = AtomicU8::new(0);

pub fn set_language(language: Language) {
    LANGUAGE.store(language as u8, Ordering::Relaxed);
}

pub fn language() -> Language {
    if LANGUAGE.load(Ordering::Relaxed) == 1 { Language::Czech } else { Language::English }
}

/// The configured language, or the system language when none is configured; English when it is not supported.
pub fn resolve_language(configured: Option<&str>, system: &str) -> Language {
    let requested = configured.map(str::trim).filter(|c| !c.is_empty()).unwrap_or(system).to_lowercase();
    if requested == "cs" || requested.starts_with("cs-") { Language::Czech } else { Language::English }
}

pub fn find(key: &str) -> Option<&'static str> {
    let entry = &STRINGS[STRINGS.binary_search_by(|(name, _, _)| (*name).cmp(key)).ok()?];
    Some(if language() == Language::Czech { entry.2 } else { entry.1 })
}

/// The text of a key; an unknown key shows itself so that a mistake is visible (the tests check all keys used in the code).
pub fn tr(key: &str) -> &str {
    match find(key) {
        Some(text) => text,
        None => {
            debug_assert!(false, "missing text {key}");
            key
        }
    }
}

/// Menu titles mark their access key with an underscore; Slint shows no access keys.
pub fn without_access_key(text: &str) -> String {
    let mut result = String::with_capacity(text.len());
    let mut rest = text.chars().peekable();
    while let Some(c) = rest.next() {
        if c != '_' || rest.peek() == Some(&'_') {
            result.push(c);
            if c == '_' {
                rest.next();
            }
        }
    }
    result
}

/// Replaces `{0}`, `{1}` … in a pattern; inserted values are never interpreted as patterns.
pub fn format(pattern: &str, arguments: &[&str]) -> String {
    let mut result = String::with_capacity(pattern.len() + 32);
    let mut rest = pattern;
    while let Some(at) = rest.find(['{', '}']) {
        result.push_str(&rest[..at]);
        let tail = &rest[at..];
        if tail.starts_with("{{") || tail.starts_with("}}") {
            result.push_str(&tail[..1]);
            rest = &tail[2..];
            continue;
        }
        let index = tail.find('}').and_then(|end| Some((end, tail.get(1..end)?.parse::<usize>().ok()?)));
        match index {
            Some((end, index)) => {
                result.push_str(arguments.get(index).copied().unwrap_or_default());
                rest = &tail[end + 1..];
            }
            None => {
                result.push_str(&tail[..1]);
                rest = &tail[1..];
            }
        }
    }
    result.push_str(rest);
    result
}

/// `format` with the text of a key as the pattern.
pub fn trf(key: &str, arguments: &[&str]) -> String {
    format(tr(key), arguments)
}

/// The text `{prefix}_One`, `_Few` or `_Many` for a count, which becomes the first argument.
pub fn count(prefix: &str, value: u64, more: &[&str]) -> String {
    let form = match (value, language()) {
        (1, _) => "One",
        (2..=4, Language::Czech) => "Few",
        _ => "Many",
    };
    let number = value.to_string();
    let mut arguments = vec![number.as_str()];
    arguments.extend_from_slice(more);
    trf(&format!("{prefix}_{form}"), &arguments)
}

/// First letter in upper case, for texts that start a sentence.
pub fn capitalize(text: &str) -> String {
    let mut chars = text.chars();
    chars.next().map(|first| first.to_uppercase().chain(chars).collect()).unwrap_or_default()
}

/// Serializes tests that depend on the language and restores English afterwards.
#[cfg(test)]
pub fn test_language(language: Language) -> impl Drop {
    static LOCK: std::sync::Mutex<()> = std::sync::Mutex::new(());
    struct Guard(#[allow(dead_code)] std::sync::MutexGuard<'static, ()>);
    impl Drop for Guard {
        fn drop(&mut self) {
            set_language(Language::English);
        }
    }
    let guard = Guard(LOCK.lock().unwrap_or_else(|e| e.into_inner()));
    set_language(language);
    guard
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn language_falls_back_to_the_system_and_then_to_english() {
        for (configured, system, expected) in [
            (None, "cs", Language::Czech),
            (None, "de", Language::English),
            (Some(""), "cs-CZ", Language::Czech),
            (Some("en"), "cs", Language::English),
            (Some(" CS-cz "), "en", Language::Czech),
            (Some("csx"), "cs", Language::English),
        ] {
            assert_eq!(resolve_language(configured, system), expected, "{configured:?} {system}");
        }
    }

    #[test]
    fn arguments_are_inserted_and_never_interpreted() {
        assert_eq!(format("{0} of {1}", &["{1}", "b"]), "{1} of b");
        assert_eq!(format("{{x}} {0} {2}", &["a"]), "{x} a ");
        assert_eq!(format("open { and {name}", &["a"]), "open { and {name}");
        assert_eq!(without_access_key("_File __x"), "File _x");
        assert_eq!(capitalize("žluť"), "Žluť");
    }

    #[test]
    fn czech_has_three_plural_forms() {
        let _guard = test_language(Language::Czech);
        let texts: Vec<_> = [1, 2, 4, 5, 0].map(|n| count("Status_Messages", n, &[])).into();
        assert_eq!(texts[0], format(tr("Status_Messages_One"), &["1"]));
        assert_eq!(texts[1], format(tr("Status_Messages_Few"), &["2"]));
        assert_eq!(texts[2], format(tr("Status_Messages_Few"), &["4"]));
        assert_eq!(texts[3], format(tr("Status_Messages_Many"), &["5"]));
        assert_eq!(texts[4], format(tr("Status_Messages_Many"), &["0"]));
    }

    #[test]
    fn translations_use_the_same_placeholders() {
        let placeholders = |text: &str| {
            let mut found: Vec<_> = (0..10).filter(|i| text.contains(&format!("{{{i}}}"))).collect();
            found.dedup();
            found
        };
        for (key, english, czech) in &STRINGS {
            assert!(!czech.trim().is_empty() || english.trim().is_empty(), "{key} has no Czech text");
            assert_eq!(placeholders(english), placeholders(czech), "{key}");
        }
    }

    /// Every literal text key in the Rust and Slint sources exists.
    #[test]
    fn all_used_keys_exist() {
        fn visit(directory: &std::path::Path, files: &mut Vec<std::path::PathBuf>) {
            for entry in std::fs::read_dir(directory).unwrap().map(|e| e.unwrap().path()) {
                if entry.is_dir() {
                    visit(&entry, files);
                } else if entry.extension().is_some_and(|e| e == "rs" || e == "slint") {
                    files.push(entry);
                }
            }
        }
        let root = std::path::Path::new(env!("CARGO_MANIFEST_DIR"));
        let mut files = vec![];
        visit(&root.join("src"), &mut files);
        visit(&root.join("ui"), &mut files);
        let mut missing = vec![];
        for file in files {
            let source = std::fs::read_to_string(&file).unwrap();
            for start in ["tr(\"", "trf(\"", "Tr.t(\"", "Tr.f(\"", "count(\""] {
                for part in source.split(start).skip(1) {
                    let key = part.split('"').next().unwrap();
                    let known = |k: &str| STRINGS.binary_search_by(|(name, _, _)| (*name).cmp(k)).is_ok();
                    let plural = start.starts_with("count") && known(&format!("{key}_One"));
                    if key.contains('_')
                        && key.chars().next().is_some_and(char::is_uppercase)
                        && !key.contains('{')
                        && !known(key)
                        && !plural
                    {
                        missing.push(format!("{}: {key}", file.display()));
                    }
                }
            }
        }
        assert!(missing.is_empty(), "{missing:#?}");
    }
}
