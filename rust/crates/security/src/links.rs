//! Classifies links found in untrusted mail without any network access (threat model T-MAIL-3).
//!
//! Only http and https links can be opened. `mailto:` and every other scheme is blocked: the application never hands such an
//! address to the operating system, because that would start an arbitrary registered handler.
use crate::text::{clean_single_line, contains_bidi_or_invisible, escape_invisible, utf16_len};
use regex::Regex;
use std::{ops, sync::LazyLock};
use url::{Host, Url};

/// Longer addresses are flagged.
pub const LONG_URL_THRESHOLD: usize = 2048;
/// Longer addresses are not parsed at all and are blocked.
pub const MAX_URL_LENGTH: usize = 32768;
const MAX_SAFE_DISPLAY_LENGTH: usize = 2048;
/// Longer display text is not read completely and counts as a mismatch.
pub(crate) const MAX_DISPLAY_TEXT_SCAN_LENGTH: usize = 4096;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum LinkVerdict {
    /// May be opened after the usual question.
    Allowed,
    /// May be opened only after a prominent warning.
    Warn,
    /// Must not be opened; may be shown as escaped text.
    Block,
}

/// Set of risk indicators. The bits are those of the .NET application.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct LinkRisk(pub u32);
impl LinkRisk {
    pub const NONE: Self = Self(0);
    /// Any scheme but http and https.
    pub const DISALLOWED_SCHEME: Self = Self(1);
    /// Empty, relative or unparsable, or an invalid host.
    pub const MALFORMED: Self = Self(1 << 1);
    /// `user:pass@host`, a classic disguise.
    pub const EMBEDDED_CREDENTIALS: Self = Self(1 << 2);
    /// The host contains non-ASCII characters.
    pub const INTERNATIONALIZED_HOST: Self = Self(1 << 3);
    /// A host label mixes Latin with Cyrillic or Greek letters.
    pub const MIXED_SCRIPT_HOST: Self = Self(1 << 4);
    pub const BIDI_OR_INVISIBLE_CHARACTERS: Self = Self(1 << 5);
    /// The display text looks like an address with another host.
    pub const DISPLAY_TEXT_MISMATCH: Self = Self(1 << 6);
    pub const IP_ADDRESS_HOST: Self = Self(1 << 7);
    pub const NON_DEFAULT_PORT: Self = Self(1 << 8);
    /// The address itself spells the host in punycode.
    pub const PUNYCODE_HOST: Self = Self(1 << 9);
    pub const EXCESSIVE_LENGTH: Self = Self(1 << 10);

    const BLOCKING: Self = Self(Self::DISALLOWED_SCHEME.0 | Self::MALFORMED.0 | Self::EMBEDDED_CREDENTIALS.0);

    pub fn contains(self, risk: Self) -> bool {
        self.0 & risk.0 == risk.0
    }
}
impl ops::BitOr for LinkRisk {
    type Output = Self;
    fn bitor(self, other: Self) -> Self {
        Self(self.0 | other.0)
    }
}
impl ops::BitOrAssign for LinkRisk {
    fn bitor_assign(&mut self, other: Self) {
        self.0 |= other.0;
    }
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct LinkInspection {
    /// `None` when the link must not be opened.
    pub url: Option<Url>,
    pub verdict: LinkVerdict,
    pub risks: LinkRisk,
    /// Lower case; empty when there is none.
    pub scheme: String,
    /// Punycode form; empty without a host.
    pub display_host_ascii: String,
    /// Unicode form with invisible characters escaped.
    pub display_host_unicode: String,
    /// The real target: punycode host, credentials hidden, invisible characters escaped. Shown in the question.
    pub safe_display_url: String,
}
impl LinkInspection {
    pub fn is_openable(&self) -> bool {
        self.url.is_some() && self.verdict != LinkVerdict::Block
    }
    pub fn has_risk(&self, risk: LinkRisk) -> bool {
        self.risks.contains(risk)
    }
}

#[derive(Clone, Copy, Debug, Default)]
pub struct LinkInspector;

impl LinkInspector {
    /// `display_text` is the text the sender showed for the link.
    pub fn inspect(&self, href: &str, display_text: Option<&str>) -> LinkInspection {
        let mut risks = LinkRisk::NONE;
        if contains_bidi_or_invisible(href) || display_text.is_some_and(contains_bidi_or_invisible) {
            risks |= LinkRisk::BIDI_OR_INVISIBLE_CHARACTERS;
        }
        if href.trim().is_empty() {
            return blocked(risks | LinkRisk::MALFORMED, "", href);
        }
        let length = utf16_len(href);
        if length > MAX_URL_LENGTH {
            return blocked(risks | LinkRisk::MALFORMED | LinkRisk::EXCESSIVE_LENGTH, "", href);
        }
        if length > LONG_URL_THRESHOLD {
            risks |= LinkRisk::EXCESSIVE_LENGTH;
        }

        // As browsers do: controls and spaces at both ends, and tabs and line breaks anywhere, do not count ("java\nscript:").
        let href: String = href.chars().filter(|c| !matches!(c, '\t' | '\r' | '\n')).collect();
        let href = href.trim_matches(|c| c <= ' ');
        let Some(scheme) = scheme_of(href) else {
            return blocked(risks | LinkRisk::MALFORMED, "", href);
        };
        if scheme != "http" && scheme != "https" {
            return blocked(risks | LinkRisk::DISALLOWED_SCHEME, &scheme, href);
        }
        // Invisible characters inside the address itself are never legitimate. Browsers also accept addresses without "//";
        // those only serve to disguise a link.
        if contains_bidi_or_invisible(href) || !href[scheme.len() + 1..].starts_with("//") {
            return blocked(risks | LinkRisk::MALFORMED, &scheme, href);
        }
        let authority = authority(href);
        let parsed = Url::parse(href).ok().filter(|_| is_plain_authority(authority));
        let Some((url, host)) = parsed.and_then(|url| host_forms(&url).map(|host| (url, host))) else {
            return blocked(risks | LinkRisk::MALFORMED, &scheme, href);
        };

        // Also when they are empty: "https://:@host/".
        if authority.contains('@') {
            risks |= LinkRisk::EMBEDDED_CREDENTIALS;
        }
        if host.is_ip {
            risks |= LinkRisk::IP_ADDRESS_HOST;
        } else {
            if !host.unicode.is_ascii() {
                risks |= LinkRisk::INTERNATIONALIZED_HOST;
            }
            if authority.split('.').any(|label| label.get(..4).is_some_and(|start| start.eq_ignore_ascii_case("xn--"))) {
                risks |= LinkRisk::PUNYCODE_HOST;
            }
            if has_mixed_script_label(&host.unicode) {
                risks |= LinkRisk::MIXED_SCRIPT_HOST;
            }
        }
        if url.port().is_some() {
            risks |= LinkRisk::NON_DEFAULT_PORT;
        }
        if display_text.is_some_and(|text| display_text_mismatches(text, &host.ascii)) {
            risks |= LinkRisk::DISPLAY_TEXT_MISMATCH;
        }

        let verdict = if risks.0 & LinkRisk::BLOCKING.0 != 0 {
            LinkVerdict::Block
        } else if risks == LinkRisk::NONE {
            LinkVerdict::Allowed
        } else {
            LinkVerdict::Warn
        };
        LinkInspection {
            verdict,
            risks,
            scheme,
            display_host_unicode: escape_invisible(&host.unicode, 255),
            safe_display_url: safe_display_url(&url, &host.ascii),
            display_host_ascii: host.ascii,
            url: (verdict != LinkVerdict::Block).then_some(url),
        }
    }
}

fn blocked(risks: LinkRisk, scheme: &str, href: &str) -> LinkInspection {
    LinkInspection {
        url: None,
        verdict: LinkVerdict::Block,
        risks,
        scheme: scheme.to_owned(),
        display_host_ascii: String::new(),
        display_host_unicode: String::new(),
        safe_display_url: escape_invisible(href, MAX_SAFE_DISPLAY_LENGTH),
    }
}

fn scheme_of(href: &str) -> Option<String> {
    let (scheme, _) = href.split_once(':')?;
    (scheme.starts_with(|c: char| c.is_ascii_alphabetic())
        && scheme.bytes().all(|b| b.is_ascii_alphanumeric() || b"+.-".contains(&b)))
    .then(|| scheme.to_ascii_lowercase())
}

struct HostForms {
    ascii: String,
    unicode: String,
    is_ip: bool,
}

/// `Url` turns every numeric spelling ("3232235777", "0x7f.1") into an IP address.
fn host_forms(url: &Url) -> Option<HostForms> {
    match url.host()? {
        Host::Domain(domain) => {
            let ascii = domain.strip_suffix('.').unwrap_or(domain).to_owned();
            let (unicode, valid) = idna::domain_to_unicode(&ascii);
            (is_dns_name(&ascii) && valid.is_ok()).then_some(HostForms { ascii, unicode, is_ip: false })
        }
        Host::Ipv4(_) | Host::Ipv6(_) => {
            let text = url.host_str()?.to_owned();
            Some(HostForms { ascii: text.clone(), unicode: text, is_ip: true })
        }
    }
}

/// Credentials, host and port as written.
pub(crate) fn authority(href: &str) -> &str {
    href.split_once("//").and_then(|(_, rest)| rest.split(['/', '?', '#']).next()).unwrap_or_default()
}

/// Browsers skip further slashes, read a backslash as a slash and decode "%61" in a host. That only serves to disguise it.
pub(crate) fn is_plain_authority(authority: &str) -> bool {
    let host = authority.rsplit_once('@').map_or(authority, |(_, host)| host);
    !host.is_empty() && !authority.contains('\\') && !host.contains('%')
}

/// Browsers accept more characters, but no such host exists on the internet. An underscore occurs in practice.
pub(crate) fn is_dns_name(ascii: &str) -> bool {
    ascii.len() <= 253
        && ascii.split('.').all(|label| {
            (1..=63).contains(&label.len())
                && label.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'-' || b == b'_')
                && !label.starts_with('-')
                && !label.ends_with('-')
        })
}

/// A single label with Latin letters next to Cyrillic or Greek ones. A label completely in another script is only reported as
/// internationalized.
fn has_mixed_script_label(host: &str) -> bool {
    host.split('.').any(|label| {
        let (mut latin, mut other) = (false, false);
        for c in label.chars().filter(|c| c.is_alphabetic()) {
            match c {
                'a'..='z' | 'A'..='Z' | '\u{C0}'..='\u{24F}' | '\u{1E00}'..='\u{1EFF}' => latin = true,
                '\u{400}'..='\u{52F}' | '\u{2DE0}'..='\u{2DFF}' | '\u{A640}'..='\u{A69F}' => other = true,
                '\u{370}'..='\u{3FF}' | '\u{1F00}'..='\u{1FFF}' => other = true,
                _ => {}
            }
        }
        latin && other
    })
}

/// A token that looks like a domain: optional scheme, labels separated by dots, alphabetic top-level domain.
static DISPLAY_DOMAIN: LazyLock<fancy_regex::Regex> = LazyLock::new(|| {
    fancy_regex::Regex::new(concat!(
        r"(?i)(?<![\w.\-])(?:[A-Za-z][A-Za-z0-9+.\-]*://)?",
        r"(?<host>(?:[\p{L}\p{N}](?:[\p{L}\p{N}\-]{0,61}[\p{L}\p{N}])?\.)+(?:[\p{L}]{2,63}|xn--[a-z0-9\-]{1,59}))(?![\w\-])"
    ))
    .expect("valid pattern")
});

fn display_text_mismatches(display_text: &str, real_host: &str) -> bool {
    let text = clean_single_line(display_text, MAX_DISPLAY_TEXT_SCAN_LENGTH + 1);
    if utf16_len(&text) > MAX_DISPLAY_TEXT_SCAN_LENGTH {
        return true;
    }
    DISPLAY_DOMAIN.captures_iter(text.as_str()).any(|found| {
        // Text that cannot be analysed within the limit is suspicious.
        let Ok(found) = found else { return true };
        match idna::domain_to_ascii(&found["host"]) {
            Ok(host) => {
                host != real_host
                    && real_host.strip_prefix("www.") != Some(host.as_str())
                    && host.strip_prefix("www.") != Some(real_host)
            }
            Err(_) => true,
        }
    })
}

/// Start of a web or mail address in plain text.
static PLAIN_TEXT_URL_START: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r"(?i)https?://|mailto:|www\.").expect("valid pattern"));

/// Addresses in plain text, without the punctuation that follows them.
pub(crate) fn plain_text_urls(text: &str) -> impl Iterator<Item = &str> {
    let mut position = 0;
    std::iter::from_fn(move || {
        while let Some(start) = PLAIN_TEXT_URL_START.find_at(text, position) {
            position = start.end();
            let inside_word = |c: char| c.is_alphanumeric() || "_@./-".contains(c);
            if text[..start.start()].chars().next_back().is_some_and(inside_word) {
                continue;
            }
            let rest = &text[start.end()..];
            let length = rest.find(|c: char| c.is_whitespace() || "<>\"'`".contains(c)).unwrap_or(rest.len());
            if length > 0 {
                position += length;
                let found = trim_trailing_punctuation(&text[start.start()..position]);
                if !found.is_empty() {
                    return Some(found);
                }
            }
        }
        None
    })
}

fn trim_trailing_punctuation(value: &str) -> &str {
    let mut unmatched = value.matches(')').count().saturating_sub(value.matches('(').count());
    let mut end = value.len();
    for (index, c) in value.char_indices().rev() {
        match c {
            '.' | ',' | ';' | ':' | '!' | '?' | '\'' | '"' | ']' | '}' | '>' => {}
            ')' if unmatched > 0 => unmatched -= 1,
            _ => break,
        }
        end = index;
    }
    &value[..end]
}

fn safe_display_url(url: &Url, ascii_host: &str) -> String {
    let mut text = format!("{}://", url.scheme());
    if !url.username().is_empty() || url.password().is_some() {
        text += "[credentials]@";
    }
    text += ascii_host;
    if let Some(port) = url.port() {
        text += &format!(":{port}");
    }
    text += url.path();
    for (mark, part) in [('?', url.query()), ('#', url.fragment())] {
        if let Some(part) = part {
            text.push(mark);
            text += part;
        }
    }
    escape_invisible(&text, MAX_SAFE_DISPLAY_LENGTH)
}
