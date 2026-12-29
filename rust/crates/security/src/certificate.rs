//! Text form of a rejected server certificate, as carried in a TLS failure detail and in the persisted last error.
//!
//! Subject and issuer are chosen by whoever presents the certificate (a man in the middle included), so the format is
//! unambiguous: fingerprint and validity come first in a fixed shape, the names come last and `;` is escaped inside them. A
//! name can never supply, replace or shadow another field, and a shortened copy still yields the fingerprint.
use crate::text::{escape_invisible, utf16_len};
use chrono::{DateTime, Utc};
use regex::Regex;
use std::sync::LazyLock;

/// Longest name before the separator is escaped.
pub const MAX_NAME_LENGTH: usize = 256;
const MAX_TEXT_LENGTH: usize = 4096;

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct CertificateRejection {
    /// Policy and chain errors only; no certificate data.
    pub reason: String,
    /// SHA-256 as 32 colon-separated upper-case hex pairs.
    pub fingerprint: String,
    /// UTC, `yyyy-MM-dd HH:mm:ssZ`.
    pub valid_from: String,
    pub valid_to: String,
    /// Escaped; empty when the stored text was cut.
    pub issuer: String,
    pub subject: String,
}

/// `The server certificate was rejected (reason). SHA-256: ..; Valid from .. to ..; Issuer: ..; Subject: ..`
pub fn format_certificate_rejection(
    reason: &str,
    sha256: &[u8; 32],
    not_before: DateTime<Utc>,
    not_after: DateTime<Utc>,
    issuer: &str,
    subject: &str,
) -> String {
    // The reason must never be able to close the parenthesis early.
    let reason = escape_invisible(reason, 200).replace('(', "[").replace(')', "]").replace(';', ",");
    let name = |text: &str| escape_invisible(text, MAX_NAME_LENGTH).replace(';', "\\u003B");
    let time = |value: DateTime<Utc>| value.format("%Y-%m-%d %H:%M:%SZ");
    format!(
        "The server certificate was rejected ({reason}). SHA-256: {}; Valid from {} to {}; Issuer: {}; Subject: {}",
        format_fingerprint(sha256),
        time(not_before),
        time(not_after),
        name(issuer),
        name(subject)
    )
}

/// Colon-separated upper-case hex pairs.
pub fn format_fingerprint(hash: &[u8]) -> String {
    hash.iter().map(|b| format!("{b:02X}")).collect::<Vec<_>>().join(":")
}

static PATTERN: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(concat!(
        r"\AThe server certificate was rejected \((?<reason>[^()]*)\)\. SHA-256: (?<sha>(?:[0-9A-F]{2}:){31}[0-9A-F]{2})",
        r"; Valid from (?<from>[0-9]{4}-[0-9]{2}-[0-9]{2} [0-9]{2}:[0-9]{2}:[0-9]{2}Z)",
        r" to (?<to>[0-9]{4}-[0-9]{2}-[0-9]{2} [0-9]{2}:[0-9]{2}:[0-9]{2}Z)",
        r"(?:; Issuer: (?<issuer>[^;]*)(?:; Subject: (?<subject>[^;]*)|;[^;]*)?|;[^;]*)?\x{2026}?\z"
    ))
    .expect("valid pattern")
});

/// Reads a text written by [`format_certificate_rejection`]; anything else yields `None`.
pub fn parse_certificate_rejection(text: &str) -> Option<CertificateRejection> {
    if utf16_len(text) > MAX_TEXT_LENGTH {
        return None;
    }
    let found = PATTERN.captures(text)?;
    let group = |name: &str| found.name(name).map_or_else(String::new, |m| m.as_str().to_owned());
    Some(CertificateRejection {
        reason: group("reason"),
        fingerprint: group("sha"),
        valid_from: group("from"),
        valid_to: group("to"),
        issuer: group("issuer"),
        subject: group("subject"),
    })
}
