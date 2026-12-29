//! Removes from styles everything that could name another resource or add text to the page.
use regex::{Captures, Regex};
use std::sync::LazyLock;

fn regex(pattern: &str) -> Regex {
    Regex::new(pattern).expect("valid pattern")
}

static COMMENT: LazyLock<Regex> = LazyLock::new(|| regex(r"(?s)/\*.*?(?:\*/|\z)"));
static AT_RULE: LazyLock<Regex> = LazyLock::new(|| regex(r"(?i)@(?:import|charset|namespace)[^;{}]*;?"));
static FONT_FACE: LazyLock<Regex> = LazyLock::new(|| regex(r"(?i)@(?:font-face|counter-style)[^{}]*(?:\{[^{}]*\}?)?"));
static RESOURCE: LazyLock<Regex> =
    LazyLock::new(|| regex(r"(?i)(?:url|src|image|(?:-webkit-)?image-set|element|cross-fade)\s*\([^)]*\)?"));
static GENERATED_TEXT: LazyLock<Regex> = LazyLock::new(|| regex(r"(?i)(?:content|quotes|hyphenate-character)\s*:"));
/// Properties that may hold a text; they are only removed when the value has a quote or a function.
static TEXT_VALUE: LazyLock<Regex> = LazyLock::new(|| regex(r"(?i)(?:list-style-type|list-style|text-overflow)\s*:"));
static FORBIDDEN: LazyLock<Regex> = LazyLock::new(|| regex(r"(?i)url\(|@import|image-set\(|src\("));

/// Controls (except tab and line breaks) and text-direction overrides.
pub(super) fn is_dropped(c: char) -> bool {
    (c.is_control() && !matches!(c, '\t' | '\n' | '\r')) || matches!(c, '\u{202A}'..='\u{202E}' | '\u{2066}'..='\u{2069}')
}

/// Cleans a complete style sheet or style attribute.
pub(super) fn clean_css(css: &str) -> String {
    // Escapes could hide "url(", so backslashes go first. "<" cannot occur in the style sheets kept here.
    let css: String = css.chars().filter(|&c| c != '\\' && !is_dropped(c)).map(|c| if c == '<' { ' ' } else { c }).collect();
    let css = COMMENT.replace_all(&css, " ");
    let css = AT_RULE.replace_all(&css, " ");
    let css = FONT_FACE.replace_all(&css, " ");
    let css = RESOURCE.replace_all(&css, "none");
    // A link could show an address from a style, which the link check does not see.
    let css = GENERATED_TEXT.replace_all(&css, |found: &Captures<'_>| neutral_property(&css, found, |_| true));
    let mut next_delimiter = 0;
    let css = TEXT_VALUE.replace_all(&css, |found: &Captures<'_>| {
        neutral_property(&css, found, |end| {
            // The position is kept, so many properties without a delimiter are not searched to the end every time.
            if next_delimiter < end {
                next_delimiter = css[end..].find([';', '{', '}', '"', '\'', '(']).map_or(css.len(), |offset| end + offset);
            }
            css[next_delimiter..].starts_with(['"', '\'', '('])
        })
    });
    // Must not happen. If it does, the message is shown without its styles.
    if FORBIDDEN.is_match(&css) { String::new() } else { css.trim().to_owned() }
}

/// `none:` for a complete property name for which `applies` (called with the end of the match) is true, else the text as is.
fn neutral_property(css: &str, found: &Captures<'_>, applies: impl FnOnce(usize) -> bool) -> String {
    let whole = found.get(0).expect("group 0 always exists");
    let part_of_name = |c: char| c.is_alphanumeric() || "_.#-".contains(c);
    if css[..whole.start()].chars().next_back().is_some_and(part_of_name) || !applies(whole.end()) {
        whole.as_str().to_owned()
    } else {
        "none:".to_owned()
    }
}

/// Not shown at all, or at most 3 pixels in one direction.
static HIDDEN: LazyLock<fancy_regex::Regex> = LazyLock::new(|| {
    fancy_regex::Regex::new(
        r"(?i)(?:^|[;\s])(?:display\s*:\s*none|visibility\s*:\s*hidden|opacity\s*:\s*0+(?:\.0*)?(?![\d.])|(?:max-)?(?:width|height)\s*:\s*\+?(?:0+(?:\.0*)?(?![\d.])|0*[0-3]?(?:\.\d+)?\s*p[xt]))",
    )
    .expect("valid pattern")
});

pub(super) fn is_hidden_by_style(style: &str) -> bool {
    // A style that cannot be analysed within the limit counts as hidden.
    !style.is_empty() && HIDDEN.is_match(&clean_css(style)).unwrap_or(true)
}

/// Number of remote resources a style refers to.
pub(super) fn count_remote_references(css: &str) -> usize {
    static URL: LazyLock<Regex> = LazyLock::new(|| regex(r#"(?i)url\(\s*['"]?([^'")\s]*)"#));
    static IMPORT: LazyLock<Regex> = LazyLock::new(|| regex(r#"(?i)@import\s+['"]([^'"]*)['"]"#));
    [&URL, &IMPORT]
        .into_iter()
        .flat_map(|pattern| pattern.captures_iter(css))
        .filter(|found| is_remote_reference(&found[1]))
        .count()
}

pub(super) fn is_remote_reference(value: &str) -> bool {
    let value = value.trim();
    let local = ["#", "cid:", "mid:", "data:", "about:blank"];
    !value.is_empty() && !local.iter().any(|start| value.get(..start.len()).is_some_and(|v| v.eq_ignore_ascii_case(start)))
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Escapes and comments that would hide "url(" leave a value the browser does not know.
    #[test]
    fn hidden_addresses_in_styles_do_not_become_valid() {
        for (css, start) in [
            ("u\\72l(https://evil.example/x.png)", "u72l("),
            ("ur/**/l(https://evil.example/x.png)", "ur l("),
            ("u\\rl(https://evil.example/x.png)", "none"),
        ] {
            let clean = clean_css(css);
            assert!(clean.starts_with(start), "{clean}");
            assert!(!clean.to_lowercase().contains("url("));
            assert!(!clean.contains('\\'));
        }
    }

    #[test]
    fn styles_cannot_add_text() {
        for css in [
            ".x::before{content:'www.bank.example'}",
            "q{quotes:'www.bank.example' ''}",
            "li{list-style:inside 'www.bank.example'}",
            "li{--x:'www.bank.example';list-style:inside var(--x)}",
            "p{hyphenate-character:'www.bank.example'}",
            "li{List-Style-Type : \"www.bank.example\"}",
            "a{}content:content:'x'",
            "li{list-style:none;list-style:'x'}",
        ] {
            assert!(clean_css(css).contains("none:"), "{css}");
        }
        assert_eq!(clean_css("content:content:'x'"), "none:none:'x'");
        assert_eq!(clean_css("li{list-style:none;list-style:'x'}"), "li{list-style:none;none:'x'}");
    }

    #[test]
    fn other_styles_are_kept() {
        for css in [".content:hover{align-content:center}", "ul{list-style:none;font-family:'Segoe UI'}"] {
            assert_eq!(clean_css(css), css);
        }
    }

    /// Every pattern stays linear in the length of the style.
    #[test]
    fn hostile_styles_are_cleaned_quickly() {
        let started = std::time::Instant::now();
        for piece in
            ["list-style:", "url(", "url ", "/*", "@import '", "@font-face", "@font-face{", "content", "src\t", "0px;width:"]
        {
            let css = piece.repeat(1_000_000 / piece.len());
            assert!(!clean_css(&css).to_lowercase().contains("url("), "{piece}");
            is_hidden_by_style(&css);
            count_remote_references(&css);
        }
        assert!(started.elapsed().as_secs() < 30, "{:?}", started.elapsed());
    }
}
