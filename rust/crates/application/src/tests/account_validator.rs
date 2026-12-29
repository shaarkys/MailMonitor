use crate::{
    accounts::validator::{AccountValidationError as E, ensure_valid, validate},
    testing::*,
};
use mailmonitor_core::accounts::{
    AccountSettings, AuthenticationKind, MINIMUM_POLL_INTERVAL, MailProtocol, TransportSecurity::ImplicitTls,
};
use std::time::Duration;

fn assert_invalid(account: &AccountSettings, expected: E) {
    assert!(validate(account).contains(&expected), "{:?}", validate(account));
}

#[test]
fn valid_accounts_have_no_errors() {
    for account in [
        mock_account("Mock"),
        imap_account("IMAP"),
        graph_account("Graph"),
        with(&imap_account("POP3"), |a| (a.protocol, a.email_address) = (MailProtocol::Pop3, None)),
    ] {
        assert_eq!(validate(&account), []);
    }
}

#[test]
fn empty_display_name_is_invalid() {
    for name in ["", "   "] {
        assert_invalid(&mock_account(name), E::DisplayNameRequired);
    }
}

#[test]
fn imap_without_server_is_invalid() {
    assert_invalid(&with(&imap_account("a"), |a| a.server = None), E::ServerRequired);
}

#[test]
fn invalid_host_is_rejected() {
    for (host, expected) in [
        ("", E::HostRequired),
        ("imap example.com", E::HostContainsWhitespace),
        ("imaps://imap.example.com", E::HostHasSchemeOrPath),
        ("imap.example.com/path", E::HostHasSchemeOrPath),
    ] {
        assert_invalid(&with(&imap_account("a"), |a| a.server = Some(endpoint(host, 993, ImplicitTls))), expected);
    }
}

#[test]
fn port_out_of_range_is_rejected() {
    for port in [0, 65536, -1] {
        let account = with(&imap_account("a"), |a| a.server = Some(endpoint("imap.example.com", port, ImplicitTls)));
        assert_invalid(&account, E::PortOutOfRange);
    }
}

#[test]
fn api_protocols_require_oauth() {
    for (protocol, kind) in [
        (MailProtocol::MicrosoftGraph, AuthenticationKind::Password),
        (MailProtocol::GmailApi, AuthenticationKind::AppPassword),
        (MailProtocol::GmailApi, AuthenticationKind::None),
    ] {
        let account = with(&graph_account("a"), |a| (a.protocol, a.authentication) = (protocol, authentication(kind)));
        assert_invalid(&account, E::OAuthRequiredForProtocol);
    }
}

#[test]
fn authentication_must_fit_the_protocol() {
    let account = with(&graph_account("a"), |a| a.authentication = authentication(AuthenticationKind::OAuth2));
    assert_invalid(&account, E::OAuthSettingsRequired);
    let account = with(&mock_account("a"), |a| a.authentication = authentication(AuthenticationKind::Password));
    assert_invalid(&account, E::PasswordNotSupportedForProtocol);
    let account = with(&imap_account("a"), |a| a.authentication = authentication(AuthenticationKind::None));
    assert_invalid(&account, E::AuthenticationRequired);
}

#[test]
fn poll_interval_has_a_minimum() {
    assert_invalid(&with(&mock_account("a"), |a| a.poll_interval = Duration::from_secs(59)), E::PollIntervalTooShort);
    assert_eq!(validate(&with(&mock_account("a"), |a| a.poll_interval = MINIMUM_POLL_INTERVAL)), []);
}

#[test]
fn malformed_email_is_rejected() {
    for email in ["no-at-sign", "@example.com", "user@", "a@b@example.com", "user name@example.com"] {
        assert_invalid(&with(&mock_account("a"), |a| a.email_address = Some(email.to_owned())), E::EmailAddressInvalid);
    }
    assert_eq!(validate(&with(&mock_account("a"), |a| a.email_address = None)), []);
}

#[test]
fn invalid_color_is_rejected() {
    for color in ["red", "#12345", "#GGGGGG"] {
        assert_invalid(&with(&mock_account("a"), |a| a.color = Some(color.to_owned())), E::ColorInvalid);
    }
}

#[test]
fn multiple_problems_are_all_reported() {
    let account = with(&imap_account(""), |a| {
        a.server = Some(endpoint("", 0, ImplicitTls));
        a.poll_interval = Duration::ZERO;
    });
    let failure = ensure_valid(&account).unwrap_err();
    for code in [E::DisplayNameRequired, E::HostRequired, E::PortOutOfRange, E::PollIntervalTooShort] {
        assert!(failure.codes.contains(&code));
        assert!(failure.to_string().contains(code.describe()));
    }
}

#[test]
fn every_code_has_a_distinct_description() {
    let all = [
        E::DisplayNameRequired,
        E::ServerRequired,
        E::HostRequired,
        E::HostContainsWhitespace,
        E::HostHasSchemeOrPath,
        E::PortOutOfRange,
        E::AuthenticationRequired,
        E::PasswordNotSupportedForProtocol,
        E::OAuthNotSupportedForMock,
        E::OAuthSettingsRequired,
        E::OAuthRequiredForProtocol,
        E::PollIntervalTooShort,
        E::EmailAddressInvalid,
        E::MonitoredFolderEmpty,
        E::ColorInvalid,
        E::DuplicateAccountId,
        E::PasswordEmpty,
        E::PasswordNotApplicable,
        E::PasswordRequiredForHostChange,
        E::OAuthServerChangeNotAllowed,
        E::ProtocolChangeNotSupported,
    ];
    let distinct: std::collections::HashSet<_> = all.iter().map(|e| e.describe()).collect();
    assert_eq!(distinct.len(), all.len());
}
