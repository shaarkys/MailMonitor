use chrono::{DateTime, TimeZone, Utc};
use mailmonitor_security::{format_certificate_rejection, format_fingerprint, parse_certificate_rejection};

fn hash() -> [u8; 32] {
    std::array::from_fn(|i| 0x12 + i as u8)
}

fn format(reason: &str, issuer: &str, subject: &str) -> String {
    let time = |month| -> DateTime<Utc> { Utc.with_ymd_and_hms(2026, month, 1, 8, 30, 0).unwrap() };
    format_certificate_rejection(reason, &hash(), time(3), time(9), issuer, subject)
}

#[test]
fn round_trips_all_fields() {
    let text = format("RemoteCertificateChainErrors: UntrustedRoot", "CN=Some CA", "CN=mail.example.com");
    let parsed = parse_certificate_rejection(&text).unwrap();
    assert_eq!(parsed.reason, "RemoteCertificateChainErrors: UntrustedRoot");
    assert_eq!(parsed.fingerprint, format_fingerprint(&hash()));
    assert_eq!(parsed.valid_from, "2026-03-01 08:30:00Z");
    assert_eq!(parsed.valid_to, "2026-09-01 08:30:00Z");
    assert_eq!(parsed.issuer, "CN=Some CA");
    assert_eq!(parsed.subject, "CN=mail.example.com");
}

#[test]
fn a_subject_that_imitates_the_separators_cannot_replace_issuer_validity_or_fingerprint() {
    let fake = vec!["AA"; 32].join(":");
    let spoof = format!(
        "CN=imap.example.com; Issuer: CN=Public CA; Valid from 2020-01-01 00:00:00Z to 2030-01-01 00:00:00Z; SHA-256: {fake}"
    );
    let parsed = parse_certificate_rejection(&format("RemoteCertificateChainErrors", &spoof, &spoof)).unwrap();
    assert_eq!(parsed.fingerprint, format_fingerprint(&hash()));
    assert_eq!(parsed.valid_from, "2026-03-01 08:30:00Z");
    assert_eq!(parsed.valid_to, "2026-09-01 08:30:00Z");
    assert!(parsed.issuer.starts_with("CN=imap.example.com\\u003B Issuer: CN=Public CA"));
    assert_eq!(parsed.subject, parsed.issuer);
    assert!(!parsed.subject.contains(';'));
}

#[test]
fn a_reason_cannot_close_the_parenthesis_early() {
    let parsed = parse_certificate_rejection(&format("x). SHA-256: 00", "CN=a", "CN=b")).unwrap();
    assert_eq!(parsed.fingerprint, format_fingerprint(&hash()));
}

#[test]
fn control_and_bidi_characters_in_names_are_escaped() {
    let parsed = parse_certificate_rejection(&format("r", "CN=a\u{202E}b", "CN=c\r\nd")).unwrap();
    assert_eq!(parsed.issuer, "CN=a\\u202Eb");
    assert_eq!(parsed.subject, "CN=c\\u000D\\u000Ad");
}

#[test]
fn a_truncated_copy_still_yields_the_fingerprint_and_validity() {
    let text = format("RemoteCertificateChainErrors", &format!("CN={}", "i".repeat(100)), &format!("CN={}", "s".repeat(100)));
    let fixed = text.find("; Issuer: ").unwrap();
    // After the validity, inside "; Issuer: ", the issuer, "; Subject: " and the subject.
    for names_kept in [0, 4, 40, 117, 150] {
        let truncated = format!("{}…", &text[..text.len().min(fixed + names_kept)]);
        let parsed = parse_certificate_rejection(&truncated).unwrap_or_else(|| panic!("{truncated}"));
        assert_eq!(parsed.fingerprint, format_fingerprint(&hash()));
        assert_eq!(parsed.valid_to, "2026-09-01 08:30:00Z");
    }
}

#[test]
fn other_or_malformed_text_is_not_parsed() {
    let aa = vec!["AA"; 32].join(":");
    let dates = "Valid from 2026-01-01 00:00:00Z to 2027-01-01 00:00:00Z";
    for text in [
        String::new(),
        "The server does not offer STARTTLS.".to_owned(),
        format!("The server certificate was rejected (x). Subject: CN=a; Issuer: CN=b; {dates}; SHA-256: AB:CD"),
        format!("prefix The server certificate was rejected (x). SHA-256: {aa}; {dates}"),
        format!("The server certificate was rejected (x). SHA-256: AA:AA; {dates}"),
        "a".repeat(5000),
    ] {
        assert_eq!(parse_certificate_rejection(&text), None, "{text}");
    }
}
