//! TLS policy, certificate checks, removed STARTTLS and sign-in (provider-contract.md section 8, items 6, 7 and 9).
mod common;

use common::imap::{FakeImap, ImapOptions};
use common::pop3::{FakePop3, Pop3Options};
use common::server::{Core, TlsMode};
use common::*;
use mailmonitor_core::CancellationToken;
use mailmonitor_core::accounts::*;
use mailmonitor_core::providers::{
    ConnectionTestResult, MailProviderFactory, ProviderCapabilities as Caps, ProviderErrorCategory as Category, SyncRequest,
};
use mailmonitor_core::secrets::{SecretReference, SecretStore, SecretStoreError, SecretStoreStatus};
use mailmonitor_providers::{NetworkProviderFactory, ProviderOptions};
use mailmonitor_security::parse_certificate_rejection;
use std::ops::Deref;
use std::sync::Arc;
use std::time::Duration;

const PROTOCOLS: [MailProtocol; 2] = [MailProtocol::Imap, MailProtocol::Pop3];

enum Server {
    Imap(FakeImap),
    Pop3(FakePop3),
}
impl Deref for Server {
    type Target = Core;
    fn deref(&self) -> &Core {
        match self {
            Self::Imap(server) => server,
            Self::Pop3(server) => server,
        }
    }
}

async fn start(protocol: MailProtocol, mode: TlsMode, certificate: Option<&TestCertificate>, sasl: bool) -> Server {
    if protocol == MailProtocol::Imap {
        let options = ImapOptions { sasl_plain: sasl, ..ImapOptions::default() };
        Server::Imap(FakeImap::start(mode, options, certificate).await)
    } else {
        let options = Pop3Options { sasl_plain: sasl, ..Pop3Options::default() };
        Server::Pop3(FakePop3::start(mode, options, certificate).await)
    }
}

/// Connects with implicit TLS and these trusted roots.
async fn connect(
    harness: &Harness,
    protocol: MailProtocol,
    server: &Core,
    roots: Vec<rustls::pki_types::CertificateDer<'static>>,
) -> ConnectionTestResult {
    let options = ProviderOptions { additional_trusted_roots: roots, ..options() };
    let account = harness.account(protocol, server.port, TransportSecurity::ImplicitTls);
    harness.factory(options).create(&account).unwrap().test_connection(&never()).await.unwrap()
}

fn security(mode: TlsMode) -> TransportSecurity {
    if mode == TlsMode::Implicit { TransportSecurity::ImplicitTls } else { TransportSecurity::StartTlsRequired }
}

#[tokio::test]
async fn trusted_server_succeeds() {
    let harness = Harness::new().await;
    for protocol in PROTOCOLS {
        for mode in [TlsMode::Implicit, TlsMode::StartTls] {
            for sasl in [true, false] {
                let server = start(protocol, mode, None, sasl).await;
                let account = harness.account(protocol, server.port, security(mode));

                let result = harness.provider(&account).test_connection(&never()).await.unwrap();

                assert!(result.success, "{protocol:?} {mode:?}: {:?}", result.detail);
                assert_eq!(result.error_category, None);
                assert!(server.got_credentials());
                assert!(server.transcript().iter().filter(|c| c.is_credential()).all(|c| c.over_tls));
            }
        }
    }
    // Neither the password nor the address is logged at any level.
    let logs = harness.logs.text();
    assert!(logs.contains("authenticated"));
    for secret in [PASSWORD, USER, "AHVzZXJAZXhhbXBsZS5jb20A"] {
        assert!(!logs.contains(secret), "{secret} was logged");
    }
}

#[tokio::test]
async fn starttls_not_offered_fails_and_sends_no_credentials() {
    let harness = Harness::new().await;
    for protocol in PROTOCOLS {
        let server = start(protocol, TlsMode::StartTlsNotOffered, None, true).await;
        let account = harness.account(protocol, server.port, TransportSecurity::StartTlsRequired);

        let result = harness.provider(&account).test_connection(&never()).await.unwrap();

        assert!(!result.success);
        assert_eq!(result.error_category, Some(Category::TlsFailure));
        assert!(!server.got_credentials());
    }
}

#[tokio::test]
async fn data_injected_before_the_handshake_is_refused() {
    let harness = Harness::new().await;
    let imap = ImapOptions { inject_before_tls: Some("* CAPABILITY IMAP4rev1 AUTH=PLAIN\r\n"), ..ImapOptions::default() };
    let imap = Server::Imap(FakeImap::start(TlsMode::StartTls, imap, None).await);
    let pop3 = Pop3Options { inject_before_tls: Some("+OK injected\r\n"), ..Pop3Options::default() };
    let pop3 = Server::Pop3(FakePop3::start(TlsMode::StartTls, pop3, None).await);
    for (protocol, server) in [(MailProtocol::Imap, imap), (MailProtocol::Pop3, pop3)] {
        let account = harness.account(protocol, server.port, TransportSecurity::StartTlsRequired);

        let result = harness.provider(&account).test_connection(&never()).await.unwrap();

        assert_eq!(result.error_category, Some(Category::TlsFailure), "{protocol:?}");
        assert!(!server.got_credentials());
    }
}

#[tokio::test]
async fn imap_capability_refused_after_starttls_fails_and_sends_no_credentials() {
    let harness = Harness::new().await;
    let options = ImapOptions { reject_capability_after_starttls: true, ..ImapOptions::default() };
    let server = FakeImap::start(TlsMode::StartTls, options, None).await;
    let account = harness.account(MailProtocol::Imap, server.port, TransportSecurity::StartTlsRequired);

    let result = harness.provider(&account).test_connection(&never()).await.unwrap();

    assert!(!result.success);
    assert!(server.transcript().iter().any(|c| c.is("CAPABILITY") && c.over_tls));
    assert!(!server.got_credentials());
}

#[tokio::test]
async fn self_signed_certificate_fails_with_its_fingerprint() {
    let harness = Harness::new().await;
    for protocol in PROTOCOLS {
        let server = start(protocol, TlsMode::Implicit, None, true).await;

        let result = connect(&harness, protocol, &server, vec![]).await;

        assert!(!result.success);
        assert_eq!(result.error_category, Some(Category::TlsFailure));
        let detail = result.detail.unwrap();
        for part in [&LOOPBACK.fingerprint(), "CN=MailMonitor Test Server", "RemoteCertificateChainErrors", "Valid from"] {
            assert!(detail.contains(part), "{part}: {detail}");
        }
        assert!(!server.got_credentials());
    }
}

#[tokio::test]
async fn a_spoofing_subject_cannot_fake_fingerprint_issuer_or_validity() {
    let harness = Harness::new().await;
    for protocol in PROTOCOLS {
        let server = start(protocol, TlsMode::Implicit, Some(&SPOOFING), true).await;

        let result = connect(&harness, protocol, &server, vec![]).await;

        assert_eq!(result.error_category, Some(Category::TlsFailure));
        let rejection = parse_certificate_rejection(result.detail.as_deref().unwrap()).unwrap();
        assert_eq!(rejection.fingerprint, SPOOFING.fingerprint());
        let end = chrono::Utc::now().date_naive() + chrono::Days::new(30);
        assert_eq!(rejection.valid_to, format!("{end} 00:00:00Z"));
        assert!(!rejection.issuer.starts_with("CN=Trusted Public CA"), "{}", rejection.issuer);
        assert!(rejection.subject.contains("imap.example.com\\u003B Issuer: CN=Trusted Public CA G2"), "{}", rejection.subject);
        assert_eq!(rejection.subject, rejection.issuer);
        assert!(!server.got_credentials());
    }
}

#[tokio::test]
async fn a_certificate_outside_its_validity_is_rejected_although_its_root_is_trusted() {
    let harness = Harness::new().await;
    for protocol in PROTOCOLS {
        for certificate in [leaf(-30, -1), leaf(1, 30)] {
            let server = start(protocol, TlsMode::Implicit, Some(certificate), true).await;

            let result = connect(&harness, protocol, &server, vec![root()]).await;

            assert!(!result.success);
            assert_eq!(result.error_category, Some(Category::TlsFailure));
            let detail = result.detail.unwrap();
            assert!(detail.contains("NotTimeValid"), "{detail}");
            assert_eq!(parse_certificate_rejection(&detail).unwrap().fingerprint, certificate.fingerprint());
            assert!(!server.got_credentials());
        }
    }
}

#[tokio::test]
async fn a_valid_certificate_of_a_trusted_additional_root_is_accepted() {
    let harness = Harness::new().await;
    for protocol in PROTOCOLS {
        let server = start(protocol, TlsMode::Implicit, Some(leaf(-1, 30)), true).await;

        let result = connect(&harness, protocol, &server, vec![root()]).await;

        assert!(result.success, "{:?}", result.detail);
    }
}

/// The check is on by default and an unknown answer is an error.
#[cfg(windows)]
#[tokio::test]
async fn a_certificate_with_unknown_revocation_status_is_rejected_although_its_root_is_trusted() {
    let harness = Harness::new().await;
    for protocol in PROTOCOLS {
        let server = start(protocol, TlsMode::Implicit, Some(leaf(-1, 30)), true).await;
        let options = ProviderOptions { additional_trusted_roots: vec![root()], ..ProviderOptions::default() };
        let account = harness.account(protocol, server.port, TransportSecurity::ImplicitTls);

        let result = harness.factory(options).create(&account).unwrap().test_connection(&never()).await.unwrap();

        assert_eq!(result.error_category, Some(Category::TlsFailure));
        let reason = parse_certificate_rejection(result.detail.as_deref().unwrap()).unwrap().reason;
        assert!(reason.contains("RevocationStatusUnknown"), "{reason}");
        assert!(reason.contains("It could not be checked online whether a certificate was revoked"), "{reason}");
        assert!(!server.got_credentials());
    }
}

/// The revocation server is local, accepts the connection and stays silent.
#[cfg(windows)]
#[tokio::test]
async fn cancelling_does_not_wait_for_the_revocation_check() {
    let harness = Harness::new().await;
    let silent = tokio::net::TcpListener::bind((HOST, 0)).await.unwrap();
    let address = format!("http://{}/{}.crl", silent.local_addr().unwrap(), uuid::Uuid::new_v4());
    let server = start(MailProtocol::Imap, TlsMode::Implicit, Some(leaf_with(-1, 30, Some(address))), true).await;
    let options = ProviderOptions { additional_trusted_roots: vec![root()], ..ProviderOptions::default() };
    let account = harness.account(MailProtocol::Imap, server.port, TransportSecurity::ImplicitTls);
    let provider = harness.factory(options).create(&account).unwrap();
    let cancel = never();

    let (result, waited) = tokio::join!(provider.test_connection(&cancel), async {
        // The check is running and holds this connection.
        let connection = tokio::time::timeout(Duration::from_secs(10), silent.accept()).await.expect("no revocation request");
        let started = std::time::Instant::now();
        cancel.cancel();
        (connection, started)
    });

    assert!(result.unwrap_err().is_cancelled());
    assert!(waited.1.elapsed() < Duration::from_secs(1), "{:?}", waited.1.elapsed());
    assert!(!server.got_credentials());
}

#[tokio::test]
async fn a_wrong_host_name_fails_even_when_the_root_is_trusted() {
    let harness = Harness::new().await;
    for protocol in PROTOCOLS {
        let server = start(protocol, TlsMode::Implicit, Some(&WRONG_NAME), true).await;

        let result = connect(&harness, protocol, &server, vec![WRONG_NAME.der.clone()]).await;

        assert!(!result.success);
        assert_eq!(result.error_category, Some(Category::TlsFailure));
        let detail = result.detail.unwrap();
        assert!(detail.contains("RemoteCertificateNameMismatch"), "{detail}");
        assert!(!server.got_credentials());
    }
}

#[tokio::test]
async fn a_wrong_password_is_reported_without_showing_it() {
    const WRONG: &str = "Wrong-Secret-Canary-42";
    let harness = Harness::with_password(WRONG).await;
    for protocol in PROTOCOLS {
        for sasl in [true, false] {
            let server = start(protocol, TlsMode::Implicit, None, sasl).await;

            let result = connect(&harness, protocol, &server, options().additional_trusted_roots).await;

            assert!(!result.success);
            assert_eq!(result.error_category, Some(Category::AuthenticationFailed), "{protocol:?} {sasl}");
            assert!(!result.detail.unwrap_or_default().contains(WRONG));
        }
    }
    assert!(!harness.logs.text().contains(WRONG));
}

#[tokio::test]
async fn an_imap_policy_answer_is_reported_as_blocked() {
    let harness = Harness::with_password("wrong").await;
    let options = ImapOptions { authentication_failure: "[ALERT] IMAP is disabled for this account", ..ImapOptions::default() };
    let server = FakeImap::start(TlsMode::Implicit, options, None).await;
    let account = harness.account(MailProtocol::Imap, server.port, TransportSecurity::ImplicitTls);

    let result = harness.provider(&account).test_connection(&never()).await.unwrap();

    assert_eq!(result.error_category, Some(Category::PolicyBlocked));
}

struct LockedStore;
#[async_trait::async_trait]
impl SecretStore for LockedStore {
    async fn status(&self) -> SecretStoreStatus {
        unimplemented!()
    }
    async fn create(&self, _: &[u8]) -> Result<SecretReference, SecretStoreError> {
        unimplemented!()
    }
    async fn update(&self, _: &SecretReference, _: &[u8]) -> Result<(), SecretStoreError> {
        unimplemented!()
    }
    async fn read(&self, _: &SecretReference) -> Result<Option<Vec<u8>>, SecretStoreError> {
        Err(SecretStoreError("locked".into()))
    }
    async fn delete(&self, _: &SecretReference) -> Result<(), SecretStoreError> {
        unimplemented!()
    }
}

#[tokio::test]
async fn a_failing_secret_store_is_reported_and_nothing_is_sent() {
    let harness = Harness::new().await;
    let server = FakeImap::start(TlsMode::Implicit, ImapOptions::default(), None).await;
    let account = harness.account(MailProtocol::Imap, server.port, TransportSecurity::ImplicitTls);
    let factory = NetworkProviderFactory::new(options(), Some(Arc::new(LockedStore))).unwrap();

    let result = factory.create(&account).unwrap().test_connection(&never()).await.unwrap();

    assert_eq!(result.error_category, Some(Category::CredentialStoreUnavailable));
    assert!(!server.got_credentials());
}

/// Signs in with OAuth at `server`; the resource allows only `allowed_host`.
async fn oauth(
    harness: &Harness,
    protocol: MailProtocol,
    server: &Core,
    host: &str,
    tokens: &Arc<Tokens>,
) -> ConnectionTestResult {
    let mut account = harness.account(protocol, server.port, TransportSecurity::ImplicitTls);
    use_oauth(&mut account);
    let factory = harness.factory(options()).with_oauth(tokens.clone(), Registry::allowing(host));
    factory.create(&account).unwrap().test_connection(&never()).await.unwrap()
}

#[tokio::test]
async fn oauth_without_token_provider_is_a_configuration_error() {
    let harness = Harness::new().await;
    let server = start(MailProtocol::Imap, TlsMode::Implicit, None, true).await;
    let mut account = harness.account(MailProtocol::Imap, server.port, TransportSecurity::ImplicitTls);
    use_oauth(&mut account);

    let result = harness.provider(&account).test_connection(&never()).await.unwrap();

    assert_eq!(result.error_category, Some(Category::Configuration));
    assert!(result.detail.unwrap().contains("later phase"));
    assert_eq!(server.connections(), 0);
}

#[tokio::test]
async fn an_oauth_token_for_a_foreign_host_is_neither_requested_nor_sent() {
    let harness = Harness::new().await;
    let server = start(MailProtocol::Imap, TlsMode::Implicit, None, true).await;
    let tokens = Tokens::new("imap");

    let result = oauth(&harness, MailProtocol::Imap, &server, "imap.example.com", &tokens).await;

    assert_eq!(result.error_category, Some(Category::Configuration));
    assert_eq!(*tokens.requests.lock().unwrap(), 0);
    assert_eq!(server.connections(), 0);
}

#[tokio::test]
async fn without_xoauth2_on_the_server_no_token_is_sent() {
    let harness = Harness::new().await;
    let server = start(MailProtocol::Imap, TlsMode::Implicit, None, true).await;

    let result = oauth(&harness, MailProtocol::Imap, &server, HOST, &Tokens::new("imap")).await;

    assert_eq!(result.error_category, Some(Category::Configuration));
    assert!(!server.transcript().iter().any(|c| c.command.contains(TOKEN) || c.is("AUTHENTICATE")));
}

#[tokio::test]
async fn xoauth2_signs_in_and_a_token_of_another_resource_is_refused() {
    let harness = Harness::new().await;
    let imap = ImapOptions { xoauth2: true, ..ImapOptions::default() };
    let imap = Server::Imap(FakeImap::start(TlsMode::Implicit, imap, None).await);
    let pop3 = Pop3Options { xoauth2: true, ..Pop3Options::default() };
    let pop3 = Server::Pop3(FakePop3::start(TlsMode::Implicit, pop3, None).await);
    for (protocol, server) in [(MailProtocol::Imap, imap), (MailProtocol::Pop3, pop3)] {
        let foreign = oauth(&harness, protocol, &server, HOST, &Tokens::new("graph")).await;
        assert!(!foreign.success);
        assert!(!server.got_credentials());

        let result = oauth(&harness, protocol, &server, HOST, &Tokens::new("imap")).await;
        assert!(result.success, "{protocol:?}: {:?}", result.detail);
        assert!(server.transcript().iter().filter(|c| c.is_credential()).all(|c| c.over_tls));
    }
    assert!(!harness.logs.text().contains(TOKEN));
}

#[tokio::test]
async fn a_password_is_never_sent_to_microsoft() {
    let harness = Harness::new().await;
    for (protocol, host) in [(MailProtocol::Imap, "outlook.office365.com"), (MailProtocol::Pop3, "Outlook.Office365.com.")] {
        let mut account = harness.account(protocol, 1, TransportSecurity::ImplicitTls);
        account.server.as_mut().unwrap().host = host.to_owned();

        // Refused before any connection, so this test needs no network.
        let result = harness.provider(&account).test_connection(&never()).await.unwrap();

        assert_eq!(result.error_category, Some(Category::PolicyBlocked), "{host}");
    }
}

#[tokio::test]
async fn cancellation_while_connecting_is_reported_as_cancelled() {
    let harness = Harness::new().await;
    for protocol in PROTOCOLS {
        let server = start(protocol, TlsMode::Implicit, None, true).await;
        let account = harness.account(protocol, server.port, TransportSecurity::ImplicitTls);
        let cancel = CancellationToken::new();
        cancel.cancel();

        let error = harness.provider(&account).synchronize(&SyncRequest::default(), &cancel).await.unwrap_err();

        assert!(error.is_cancelled());
    }
}

#[tokio::test]
async fn a_connect_timeout_is_a_network_error() {
    // Accepts TCP but never answers.
    let listener = tokio::net::TcpListener::bind((HOST, 0)).await.unwrap();
    let port = listener.local_addr().unwrap().port();
    let harness = Harness::new().await;
    let options = ProviderOptions { connect_timeout: Duration::from_secs(1), ..options() };
    for protocol in PROTOCOLS {
        let account = harness.account(protocol, port, TransportSecurity::ImplicitTls);

        let result = harness.factory(options.clone()).create(&account).unwrap().test_connection(&never()).await.unwrap();

        assert!(!result.success);
        assert_eq!(result.error_category, Some(Category::Network));
    }
}

#[test]
fn factory_supports_imap_and_pop3_with_the_documented_capabilities() {
    let factory = NetworkProviderFactory::new(ProviderOptions::default(), None).unwrap();
    assert!(factory.supports(MailProtocol::Imap) && factory.supports(MailProtocol::Pop3));
    assert!(!factory.supports(MailProtocol::MicrosoftGraph));

    let account = |protocol, host: &str| {
        let mut account = AccountSettings::new(AccountId(uuid::Uuid::new_v4()), "x", protocol);
        account.server = Some(ServerEndpoint { host: host.into(), port: 995, security: TransportSecurity::ImplicitTls });
        account
    };
    let imap = factory.expected_capabilities(&account(MailProtocol::Imap, "imap.example.com"));
    assert!(imap.has(Caps::FOLDERS | Caps::SERVER_READ_STATE | Caps::MARK_READ_UNREAD));
    assert!(!imap.has(Caps::MOVE_TO_TRASH) && !imap.has(Caps::PERMANENT_DELETE));
    let pop3 = factory.expected_capabilities(&account(MailProtocol::Pop3, "pop.example.com"));
    assert!(pop3.has(Caps::PERMANENT_DELETE));
    assert!(!pop3.has(Caps::SERVER_READ_STATE) && !pop3.has(Caps::MOVE_TO_TRASH) && !pop3.has(Caps::FOLDERS));
    let gmail = factory.expected_capabilities(&account(MailProtocol::Pop3, "pop.gmail.com"));
    assert!(!gmail.has(Caps::PERMANENT_DELETE));
}

#[test]
fn options_out_of_range_are_rejected() {
    let zero = Duration::ZERO;
    for options in [
        ProviderOptions { connect_timeout: zero, ..ProviderOptions::default() },
        ProviderOptions { operation_timeout: zero, ..ProviderOptions::default() },
        ProviderOptions { idle_refresh_interval: zero, ..ProviderOptions::default() },
        ProviderOptions { pop3_header_max_bytes: 0, ..ProviderOptions::default() },
        ProviderOptions { fetch_batch_size: 0, ..ProviderOptions::default() },
        ProviderOptions { max_reconnect_attempts: 6, ..ProviderOptions::default() },
        ProviderOptions { rule_header_names: vec!["X)\r\nA1 LOGOUT".into()], ..ProviderOptions::default() },
    ] {
        assert!(NetworkProviderFactory::new(options, None).is_err());
    }
}
