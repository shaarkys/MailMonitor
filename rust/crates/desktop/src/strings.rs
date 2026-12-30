//! Texts of the user interface in all languages; the table is generated from the resource files by `build.rs`.

use std::sync::atomic::{AtomicU8, Ordering};

include!(concat!(env!("OUT_DIR"), "/strings.rs"));

/// The order of the texts in the generated table (`TRANSLATIONS` in `build.rs`).
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Language {
    English,
    Czech,
    German,
    Spanish,
    French,
    Italian,
    Dutch,
    Polish,
    Russian,
}

impl Language {
    pub const ALL: [Self; 9] = [
        Self::English,
        Self::Czech,
        Self::German,
        Self::Spanish,
        Self::French,
        Self::Italian,
        Self::Dutch,
        Self::Polish,
        Self::Russian,
    ];

    /// As stored in the settings.
    pub const fn code(self) -> &'static str {
        match self {
            Self::English => "en",
            Self::Czech => "cs",
            Self::German => "de",
            Self::Spanish => "es",
            Self::French => "fr",
            Self::Italian => "it",
            Self::Dutch => "nl",
            Self::Polish => "pl",
            Self::Russian => "ru",
        }
    }

    /// The language in its own words.
    pub const fn name(self) -> &'static str {
        match self {
            Self::English => "English",
            Self::Czech => "Čeština",
            Self::German => "Deutsch",
            Self::Spanish => "Español",
            Self::French => "Français",
            Self::Italian => "Italiano",
            Self::Dutch => "Nederlands",
            Self::Polish => "Polski",
            Self::Russian => "Русский",
        }
    }

    /// Ending of the key with the right plural form.
    fn plural(self, value: u64) -> &'static str {
        // 2 to 4, 22 to 24 …, but not 12 to 14.
        let few = matches!(value % 10, 2..=4) && !matches!(value % 100, 12..=14);
        match (self, value) {
            (Self::Russian, _) if value % 10 == 1 && value % 100 != 11 => "One",
            (Self::Russian, _) if few => "Few",
            (Self::Russian, _) => "Many",
            (_, 1) | (Self::French, 0) => "One",
            (Self::Czech, 2..=4) => "Few",
            (Self::Polish, _) if few => "Few",
            _ => "Many",
        }
    }
}

static LANGUAGE: AtomicU8 = AtomicU8::new(0);

pub fn set_language(language: Language) {
    LANGUAGE.store(language as u8, Ordering::Relaxed);
}

pub fn language() -> Language {
    Language::ALL.get(usize::from(LANGUAGE.load(Ordering::Relaxed))).copied().unwrap_or(Language::English)
}

/// The configured language, or the system language when none is configured; English when it is not supported.
pub fn resolve_language(configured: Option<&str>, system: &str) -> Language {
    let requested = configured.map(str::trim).filter(|c| !c.is_empty()).unwrap_or(system).to_lowercase();
    let primary = requested.split('-').next().unwrap_or_default();
    Language::ALL.into_iter().find(|l| l.code() == primary).unwrap_or(Language::English)
}

pub fn find(key: &str) -> Option<&'static str> {
    let entry = &STRINGS[STRINGS.binary_search_by(|(name, _)| (*name).cmp(key)).ok()?];
    Some(entry.1[language() as usize])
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
    let form = language().plural(value);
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
            (None, "de-AT", Language::German),
            (None, "sv-SE", Language::English),
            (Some("pt"), "ru", Language::English),
            (Some("NL"), "cs", Language::Dutch),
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
    fn every_language_uses_its_plural_forms() {
        let forms = |language: Language| [0, 1, 2, 5, 11, 12, 21, 22, 25, 101, 112].map(|n| &language.plural(n)[..1]).concat();
        assert_eq!(forms(Language::Russian), "MOFMMMOFMOM");
        assert_eq!(forms(Language::Polish), "MOFMMMMFMMM");
        assert_eq!(forms(Language::Czech), "MOFMMMMMMMM");
        assert_eq!(forms(Language::French), "OOMMMMMMMMM");
        for language in [Language::English, Language::German, Language::Spanish, Language::Italian, Language::Dutch] {
            assert_eq!(forms(language), "MOMMMMMMMMM", "{language:?}");
        }
        // 21 also takes the first form in Russian, so its texts must show the number.
        for (key, texts) in STRINGS.iter().filter(|(key, _)| key.ends_with("_One")) {
            assert!(texts[Language::Russian as usize].contains("{0}"), "{key}");
        }
    }

    #[test]
    fn languages_are_in_the_order_of_the_table() {
        for (index, language) in Language::ALL.into_iter().enumerate() {
            assert_eq!(language as usize, index);
            let _guard = test_language(language);
            assert_eq!(super::language(), language);
        }
        let close = STRINGS.iter().find(|(key, _)| *key == "Common_Close").unwrap().1;
        assert_eq!((close[0], close[1]), ("Close", "Zavřít"));
        assert_eq!((close[2], close[8]), ("Schließen", "Закрыть"));
    }

    #[test]
    fn translations_use_the_same_placeholders() {
        let placeholders = |text: &str| {
            let mut found: Vec<_> = (0..10).filter(|i| text.contains(&format!("{{{i}}}"))).collect();
            found.dedup();
            found
        };
        for (key, texts) in &STRINGS {
            for (language, text) in Language::ALL.iter().zip(texts) {
                assert!(!text.trim().is_empty(), "{key} has no text in {language:?}");
                // The singular may also show its number.
                let mut expected = placeholders(texts[0]);
                if key.ends_with("_One") && !expected.contains(&0) && text.contains("{0}") {
                    expected.insert(0, 0);
                }
                assert_eq!(expected, placeholders(text), "{key} in {language:?}");
            }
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
                    let known = |k: &str| STRINGS.binary_search_by(|(name, _)| (*name).cmp(k)).is_ok();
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
