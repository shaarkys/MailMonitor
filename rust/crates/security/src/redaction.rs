//! Removes credentials and personal data from text before it reaches logs, diagnostics or error messages
//! (oauth-security-checklist L1/L2, threat model T-OAUTH-4).
//!
//! The work of every pattern is bounded. When a pattern cannot finish, the whole text is replaced: a secret is never emitted.
use fancy_regex::{Captures, Error, Regex};
use std::sync::LazyLock;

pub const MARKER: &str = "[REDACTED]";
/// Returned when a pattern did not finish within its limit.
pub const REDACTION_FAILED_TEXT: &str = "[REDACTED: text could not be safely redacted]";

#[derive(Clone, Copy, Debug, Default)]
pub struct RedactionOptions {
    /// Leaves e-mail addresses as they are (explicitly enabled verbose diagnostics). Credentials are always redacted.
    pub allow_email_addresses: bool,
}

struct Patterns {
    /// Applied in this order with these replacements, before and after [`Patterns::basic`].
    before_basic: Vec<(Regex, &'static str)>,
    basic: Regex,
    after_basic: Vec<(Regex, &'static str)>,
    email: Regex,
}

fn regex(pattern: &str) -> Regex {
    Regex::new(pattern).expect("valid pattern")
}

static PATTERNS: LazyLock<Patterns> = LazyLock::new(|| {
    // "[_-]?" and ignoring case cover access_token, access-token, accessToken and ACCESSTOKEN alike.
    const COMPOUND: &str =
        "access[_-]?token|refresh[_-]?token|id[_-]?token|client[_-]?secret|code[_-]?verifier|api[_-]?key|session[_-]?id";
    // "code" and "token" match only as whole names (not "error_code") thanks to the boundary before the name.
    let names = format!("{COMPOUND}|assertion|password|passwd|pwd|secret|token|code|session|sid");
    // Header-style names such as "x-api-token" or "x-goog-api-key".
    const HYPHENATED: &str = "[A-Za-z0-9]+(?:-[A-Za-z0-9]+)*-(?:token|api-key|apikey|secret)";
    // Without "code", "token", "session" and "sid": "error code: 42" is common in diagnostics.
    let colon_names = format!("{COMPOUND}|password|passwd|pwd|secret");
    Patterns {
        before_basic: vec![
            (regex(r#"(?i)(?<name>\b(?:proxy-)?authorization)(?<sep>"?\s*[:=]\s*"?)[^\r\n",}]+"#), "${name}${sep}[REDACTED]"),
            // JSON cookie properties: the whole string or array. Runs before the header form, which skips the result.
            (
                regex(r#"(?i)(?<key>"(?:set-)?cookie")(?<sep>\s*:\s*)(?:"(?:[^"\\]|\\.)*"|\[(?:"(?:[^"\\]|\\.)*"|[^\]"])*\])"#),
                "${key}${sep}\"[REDACTED]\"",
            ),
            // The value runs to the end of the line: attributes, quoted values and further cookies belong to it.
            (
                regex(r#"(?i)(?<name>\b(?:set-)?cookie)(?<sep>(?>\\?"?\s*[:=]\s*))(?!\\?"?\[REDACTED\])[^\r\n]+"#),
                "${name}${sep}[REDACTED]",
            ),
            (
                regex(&format!(r#"(?i)(?<key>"(?:{names})")(?<sep>\s*:\s*)(?:"(?:[^"\\]|\\.)*"|[^,}}\]\s]+)"#)),
                "${key}${sep}\"[REDACTED]\"",
            ),
            (
                regex(&format!(
                    r#"(?i)(?<key>(?<![A-Za-z0-9_\-])(?:{names}|{HYPHENATED}))(?<sep>\s*=\s*)(?!\[REDACTED\])(?:"[^"\r\n]*"|'[^'\r\n]*'|[^&\s#;,"'<>]+)"#
                )),
                "${key}${sep}[REDACTED]",
            ),
            (
                regex(&format!(
                    r#"(?i)(?<key>(?<![A-Za-z0-9_\-"])(?:{colon_names}|{HYPHENATED}))(?<sep>\s*:\s*)(?!\[REDACTED\])(?:"[^"\r\n]*"|'[^'\r\n]*'|[^\s,;"'<>}}]+)"#
                )),
                "${key}${sep}[REDACTED]",
            ),
            // A digit, a token symbol or 20 letters are required, so ordinary words after "bearer" are kept.
            (
                regex(r"(?<scheme>\b[Bb]earer)\s+(?!\[REDACTED\])(?=[A-Za-z]*[0-9\-._~+/]|[A-Za-z]{20})[A-Za-z0-9\-._~+/]{8,}=*"),
                "${scheme} [REDACTED]",
            ),
        ],
        basic: regex(r"(?<scheme>\bBasic)\s+(?<value>[A-Za-z0-9+/]{8,}={0,2})(?![A-Za-z0-9+/=])"),
        after_basic: vec![
            // Compact JWS/JWT; the signature may be empty.
            (regex(r"\beyJ[A-Za-z0-9_\-]{4,}\.[A-Za-z0-9_\-]{4,}\.[A-Za-z0-9_\-]*"), "[REDACTED]"),
            (regex(r"(?<scheme>\b[A-Za-z][A-Za-z0-9+.\-]*://)[^/\s@:]+(?::[^/\s@]*)?@"), "${scheme}[REDACTED]@"),
            // Arguments use [ \t] only, so that no pattern spans lines of a protocol log.
            (regex(r"(?m)(?<prefix>(?:^|\s)(?:[A-Za-z0-9.]+[ \t]+)?)LOGIN[ \t]+\S+[ \t]+[^\r\n]+"), "${prefix}LOGIN [REDACTED]"),
            (regex(r"(?m)(?<prefix>(?:^|\s))PASS[ \t]+[^\r\n]+"), "${prefix}PASS [REDACTED]"),
            (regex(r"(?m)(?<prefix>^(?:[CS]:[ \t]*)?)USER[ \t]+[^\r\n]+"), "${prefix}USER [REDACTED]"),
            (regex(r"(?m)(?<prefix>(?:^|\s))APOP[ \t]+[^\r\n]+"), "${prefix}APOP [REDACTED]"),
            // IMAP AUTHENTICATE and POP3/SMTP AUTH with an initial response.
            (
                regex(r"(?<cmd>\b(?:AUTHENTICATE|AUTH))[ \t]+(?<mech>[A-Za-z0-9_\-]+)[ \t]+(?!\[REDACTED\])\S+"),
                "${cmd} ${mech} [REDACTED]",
            ),
            // A line that is only a long base64 text continues a SASL exchange.
            (regex(r"(?m)(?<prefix>^(?:[CS]:[ \t]*)?)[A-Za-z0-9+/]{20,}={0,2}[ \t]*\r?$"), "${prefix}[REDACTED]"),
        ],
        email: regex(r"(?<![\p{L}\p{N}._%+\-])[\p{L}\p{N}._%+\-]+@[\p{L}\p{N}\-]+(?:\.[\p{L}\p{N}\-]+)+"),
    }
});

/// Redacts credentials and masks e-mail addresses.
pub fn redact(text: &str) -> String {
    redact_with(text, RedactionOptions::default())
}

pub fn redact_with(text: &str, options: RedactionOptions) -> String {
    try_redact(text, options).unwrap_or_else(|_| REDACTION_FAILED_TEXT.to_owned())
}

fn try_redact(text: &str, options: RedactionOptions) -> Result<String, Box<Error>> {
    let patterns = &*PATTERNS;
    let mut result = text.to_owned();
    for (pattern, replacement) in &patterns.before_basic {
        result = pattern.try_replacen(&result, 0, *replacement).map_err(Box::new)?.into_owned();
    }
    result = patterns.basic.try_replacen(&result, 0, replace_basic).map_err(Box::new)?.into_owned();
    for (pattern, replacement) in &patterns.after_basic {
        result = pattern.try_replacen(&result, 0, *replacement).map_err(Box::new)?.into_owned();
    }
    if !options.allow_email_addresses {
        result = patterns
            .email
            .try_replacen(&result, 0, |found: &Captures<'_, str>| mask_email_address(&found[0]))
            .map_err(Box::new)?
            .into_owned();
    }
    Ok(result)
}

fn replace_basic(found: &Captures<'_, str>) -> String {
    let value = &found["value"];
    let payload = value.trim_end_matches('=').len();
    let symbol_or_digit = value.bytes().any(|b| b.is_ascii_digit() || b"+/=".contains(&b));
    let mixed_case = value.bytes().any(|b| b.is_ascii_uppercase()) && value.bytes().any(|b| b.is_ascii_lowercase());
    if symbol_or_digit || (mixed_case && value.len().is_multiple_of(4) && payload >= 8) {
        format!("{} {MARKER}", &found["scheme"])
    } else {
        found[0].to_owned()
    }
}

/// `j***@e***.com`: the first characters and the top-level domain are kept. Anything that is no address is masked fully.
pub fn mask_email_address(address: &str) -> String {
    let address = address.trim();
    if address.is_empty() {
        return String::new();
    }
    let (local, domain) = match address.rsplit_once('@') {
        Some((local, domain)) if !local.is_empty() && !domain.is_empty() => (local, domain),
        _ => return "***".to_owned(),
    };
    let top = match domain.rfind('.') {
        Some(dot) if dot > 0 && dot < domain.len() - 1 => &domain[dot..],
        _ => "",
    };
    let first = |text: &str| text.chars().next().filter(|c| c.len_utf16() == 1).unwrap_or('*');
    format!("{}***@{}***{top}", first(local), first(domain))
}
