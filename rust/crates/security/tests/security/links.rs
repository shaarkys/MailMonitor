use mailmonitor_security::{
    LinkInspection, LinkInspector, LinkRisk, LinkVerdict,
    links::{LONG_URL_THRESHOLD, MAX_URL_LENGTH},
    text::utf16_len,
};

fn inspect(href: &str, text: Option<&str>) -> LinkInspection {
    LinkInspector.inspect(href, text)
}

#[test]
fn a_plain_https_link_is_allowed() {
    let result = inspect("https://example.com/path?q=1", Some("Read more"));
    assert_eq!(result.verdict, LinkVerdict::Allowed);
    assert_eq!(result.risks, LinkRisk::NONE);
    assert!(result.is_openable());
    assert_eq!(result.scheme, "https");
    assert_eq!(result.display_host_ascii, "example.com");
    assert_eq!(result.safe_display_url, "https://example.com/path?q=1");
    assert!(result.url.is_some());
}

#[test]
fn other_schemes_are_blocked() {
    for (href, scheme) in [
        ("javascript:alert(1)", "javascript"),
        ("  JaVaScRiPt:alert(1)", "javascript"),
        ("java\nscript:alert(1)", "javascript"),
        ("\u{1}javascript:alert(1)", "javascript"),
        ("data:text/html;base64,PHNjcmlwdD5hbGVydCgxKTwvc2NyaXB0Pg==", "data"),
        ("file:///C:/Windows/System32/calc.exe", "file"),
        ("vbscript:msgbox(1)", "vbscript"),
        ("ms-settings:privacy", "ms-settings"),
        ("search-ms:query=x", "search-ms"),
        ("ftp://example.com/file", "ftp"),
        ("mailto:someone@example.com", "mailto"),
    ] {
        let result = inspect(href, None);
        assert_eq!(result.verdict, LinkVerdict::Block, "{href:?}");
        assert!(result.has_risk(LinkRisk::DISALLOWED_SCHEME), "{href:?}");
        assert!(!result.is_openable());
        assert!(result.url.is_none());
        assert_eq!(result.scheme, scheme);
    }
}

#[test]
fn malformed_links_are_blocked() {
    for href in ["", "   ", "/relative/path", "example.com", "https://", "http://exa mple.com/"] {
        let result = inspect(href, None);
        assert_eq!(result.verdict, LinkVerdict::Block, "{href:?}");
        assert!(result.has_risk(LinkRisk::MALFORMED), "{href:?}");
        assert!(!result.is_openable());
    }
}

#[test]
fn a_cyrillic_homograph_is_flagged_and_shown_as_punycode() {
    // The first two letters are Cyrillic.
    let result = inspect("https://\u{440}\u{430}ypal.com/login", Some("PayPal"));
    assert_eq!(result.verdict, LinkVerdict::Warn);
    assert!(result.has_risk(LinkRisk::INTERNATIONALIZED_HOST));
    assert!(result.has_risk(LinkRisk::MIXED_SCRIPT_HOST));
    assert!(result.display_host_ascii.starts_with("xn--"));
    assert!(result.safe_display_url.contains(&result.display_host_ascii));
    assert_eq!(result.display_host_unicode, "\u{440}\u{430}ypal.com");
}

#[test]
fn a_punycode_host_is_flagged() {
    let result = inspect("https://xn--pypal-4ve.com/", None);
    assert_eq!(result.verdict, LinkVerdict::Warn);
    assert!(result.has_risk(LinkRisk::PUNYCODE_HOST));
    assert!(result.has_risk(LinkRisk::INTERNATIONALIZED_HOST));
}

#[test]
fn an_all_cyrillic_host_is_internationalized_but_not_mixed() {
    let result = inspect("https://\u{43F}\u{440}\u{438}\u{43C}\u{435}\u{440}.\u{440}\u{444}/", None);
    assert!(result.has_risk(LinkRisk::INTERNATIONALIZED_HOST));
    assert!(!result.has_risk(LinkRisk::MIXED_SCRIPT_HOST));
    assert_eq!(result.verdict, LinkVerdict::Warn);
}

#[test]
fn a_direction_override_in_the_text_is_flagged() {
    let result = inspect("https://example.com/invoice", Some("invoice\u{202E}fdp.exe"));
    assert!(result.has_risk(LinkRisk::BIDI_OR_INVISIBLE_CHARACTERS));
    assert_eq!(result.verdict, LinkVerdict::Warn);
}

#[test]
fn invisible_characters_in_the_address_are_blocked_and_escaped() {
    let result = inspect("https://exa\u{200B}mple.com/\u{202E}gpj.exe", None);
    assert_eq!(result.verdict, LinkVerdict::Block);
    assert!(result.has_risk(LinkRisk::BIDI_OR_INVISIBLE_CHARACTERS));
    assert!(!result.safe_display_url.contains(['\u{202E}', '\u{200B}']));
    assert!(result.safe_display_url.contains("\\u202E"));
}

#[test]
fn embedded_credentials_are_blocked_and_hidden() {
    for href in ["https://user:pass@example.com/", "https://www.paypal.com@evil.example/"] {
        let result = inspect(href, None);
        assert_eq!(result.verdict, LinkVerdict::Block);
        assert!(result.has_risk(LinkRisk::EMBEDDED_CREDENTIALS));
        assert!(!result.safe_display_url.contains("pass@"));
        assert!(!result.safe_display_url.contains("paypal"));
    }
}

#[test]
fn ip_hosts_are_warned_about() {
    for href in ["http://192.168.1.1/admin", "http://[::1]/", "http://3232235777/"] {
        let result = inspect(href, None);
        assert!(result.has_risk(LinkRisk::IP_ADDRESS_HOST), "{href}");
        assert_eq!(result.verdict, LinkVerdict::Warn);
    }
}

#[test]
fn another_port_is_warned_about() {
    let result = inspect("https://example.com:8443/", None);
    assert!(result.has_risk(LinkRisk::NON_DEFAULT_PORT));
    assert!(result.safe_display_url.contains(":8443"));
}

#[test]
fn text_that_shows_another_domain_is_a_mismatch() {
    for (href, text) in [
        ("https://evil.example.net/login", "https://www.paypal.com/login"),
        ("https://evil.example.net/login", "paypal.com"),
        ("https://paypal.com.evil.example/", "www.paypal.com"),
    ] {
        let result = inspect(href, Some(text));
        assert!(result.has_risk(LinkRisk::DISPLAY_TEXT_MISMATCH), "{href} {text}");
        assert_eq!(result.verdict, LinkVerdict::Warn);
    }
}

#[test]
fn matching_or_other_text_is_no_mismatch() {
    for (href, text) in [
        ("https://example.com/", "example.com"),
        ("https://www.example.com/a", "https://example.com/a"),
        ("https://example.com/", "Click here"),
        ("https://example.com/", "EXAMPLE.COM"),
        ("https://example.com/", ""),
    ] {
        assert!(!inspect(href, Some(text)).has_risk(LinkRisk::DISPLAY_TEXT_MISMATCH), "{href} {text}");
    }
}

#[test]
fn a_very_long_address_is_flagged_and_an_oversized_one_blocked() {
    let long = inspect(&format!("https://example.com/?q={}", "a".repeat(LONG_URL_THRESHOLD)), None);
    assert!(long.has_risk(LinkRisk::EXCESSIVE_LENGTH));
    assert_eq!(long.verdict, LinkVerdict::Warn);

    let huge = inspect(&format!("https://example.com/?q={}", "a".repeat(MAX_URL_LENGTH)), None);
    assert_eq!(huge.verdict, LinkVerdict::Block);
    assert!(utf16_len(&huge.safe_display_url) <= 2048);
}

/// A browser would open the host after the disguise, or a host that cannot exist.
#[test]
fn addresses_that_only_browsers_understand_are_blocked() {
    for href in [
        "https:evil.example",
        "https:/evil.example/",
        "https:///evil.example/",
        "https:\\\\evil.example\\",
        "\\\\evil.example\\share",
        "https://example.com\\@evil.example/",
        "https://:@evil.example/",
        "https://e%76il.example/",
        "https://a..example/",
        "https://-a.example/",
        "https://a=b.example/",
        "https://ex\u{2100}mple.com/",
        "https://\u{AD}/",
    ] {
        assert_eq!(inspect(href, None).verdict, LinkVerdict::Block, "{href}");
    }
}
