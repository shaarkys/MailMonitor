use mailmonitor_core::authentication::{OAuthResource, OAuthScopeSets};
use mailmonitor_security::{ensure_host_allowed, is_host_allowed};

fn resource(hosts: &[&str]) -> OAuthResource {
    OAuthResource {
        id: "outlook-imap".to_owned(),
        protocols: Vec::new(),
        allowed_hosts: hosts.iter().map(|host| (*host).to_owned()).collect(),
        scopes: OAuthScopeSets { read_only: vec!["scope".to_owned()], manage: vec!["scope".to_owned()] },
        requires_broad_scope: false,
    }
}

#[test]
fn the_exact_host_is_allowed() {
    for host in ["outlook.office365.com", "OUTLOOK.Office365.COM", "outlook.office365.com.", "  outlook.office365.com "] {
        assert!(is_host_allowed(&resource(&["outlook.office365.com"]), host), "{host}");
        ensure_host_allowed(&resource(&["outlook.office365.com"]), host).unwrap();
    }
}

#[test]
fn other_hosts_are_rejected() {
    // One of them starts with a Cyrillic letter.
    for host in [
        "evil-outlook.office365.com",
        "sub.outlook.office365.com",
        "outlook.office365.com.evil.example",
        "office365.com",
        "outlook.office365.com:993",
        "outlook.office365.com..",
        "оutlook.office365.com",
        "",
        "   ",
        "52.97.1.1",
        "user@outlook.office365.com",
    ] {
        let resource = resource(&["outlook.office365.com"]);
        assert!(!is_host_allowed(&resource, host), "{host}");
        assert_eq!(ensure_host_allowed(&resource, host).unwrap_err().resource_id, "outlook-imap");
    }
}

#[test]
fn wildcard_entries_never_match() {
    let resource = resource(&["*.office365.com", ".office365.com"]);
    assert!(!is_host_allowed(&resource, "outlook.office365.com"));
    assert!(!is_host_allowed(&resource, "*.office365.com"));
}

#[test]
fn international_hosts_match_in_both_forms() {
    let unicode = resource(&["bücher.example"]);
    assert!(is_host_allowed(&unicode, "xn--bcher-kva.example"));
    assert!(is_host_allowed(&unicode, "BÜCHER.example"));
    assert!(is_host_allowed(&resource(&["xn--bcher-kva.example"]), "bücher.example"));
    assert!(!is_host_allowed(&unicode, "bucher.example"));
}

#[test]
fn ip_addresses_are_allowed_only_when_listed() {
    let listed = resource(&["10.0.0.1", "::1"]);
    assert!(is_host_allowed(&listed, "10.0.0.1"));
    assert!(is_host_allowed(&listed, "[::1]"));
    assert!(is_host_allowed(&listed, "0:0:0:0:0:0:0:1"));
    assert!(!is_host_allowed(&listed, "10.0.0.2"));
    // 10.0.0.1 as a single number.
    assert!(!is_host_allowed(&listed, "167772161"));
    assert!(!is_host_allowed(&resource(&["localhost"]), "127.0.0.1"));
}

#[test]
fn the_message_escapes_a_hostile_host() {
    let error = ensure_host_allowed(&resource(&["a.example"]), "evil\u{202E}.example\r\nInjected: header").unwrap_err();
    assert!(!error.to_string().contains(['\u{202E}', '\n']));
}
