//! Accounts, certificates and in-process servers for the provider tests. Everything runs on 127.0.0.1 with invented data.
#![allow(dead_code)]

pub mod imap;
pub mod pop3;
pub mod server;

use chrono::{Datelike, Days, Utc};
use mailmonitor_core::CancellationToken;
use mailmonitor_core::accounts::*;
use mailmonitor_core::authentication::*;
use mailmonitor_core::messages::MessageKey;
use mailmonitor_core::providers::*;
use mailmonitor_core::secrets::{SecretReference, SecretStore};
use mailmonitor_providers::{NetworkProviderFactory, ProviderOptions};
use mailmonitor_security::InMemorySecretStore;
use rcgen::{BasicConstraints, CertificateParams, DnType, ExtendedKeyUsagePurpose, IsCa, Issuer, KeyPair, KeyUsagePurpose};
use rustls::pki_types::{CertificateDer, PrivateKeyDer};
use std::io::Write;
use std::sync::{Arc, LazyLock, Mutex};
use std::time::Duration;
use uuid::Uuid;

pub const HOST: &str = "127.0.0.1";
pub const PASSWORD: &str = "correct horse";
pub const USER: &str = "user@example.com";

pub fn never() -> CancellationToken {
    CancellationToken::new()
}

// ---------------------------------------------------------------- certificates

pub struct TestCertificate {
    pub der: CertificateDer<'static>,
    pub key: PrivateKeyDer<'static>,
}

impl TestCertificate {
    pub fn fingerprint(&self) -> String {
        use sha2::Digest;
        sha2::Sha256::digest(&self.der).iter().map(|b| format!("{b:02X}")).collect::<Vec<_>>().join(":")
    }
}

/// Tries to supply its own issuer, validity and fingerprint (all 0xAA, never the real hash).
pub const SPOOFING_NAME: &str = "imap.example.com; Issuer: CN=Trusted Public CA G2; Valid from 2026-01-01 00:00:00Z to 2027-01-01 00:00:00Z; SHA-256: AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA:AA";

fn params(name: &str, hosts: &[&str], days: (i64, i64)) -> CertificateParams {
    let mut params = CertificateParams::new(hosts.iter().map(|h| (*h).to_owned()).collect::<Vec<_>>()).unwrap();
    params.distinguished_name = rcgen::DistinguishedName::new();
    params.distinguished_name.push(DnType::CommonName, name);
    let date = |offset: i64| {
        let today = Utc::now().date_naive();
        let days = Days::new(offset.unsigned_abs());
        let date = if offset < 0 { today - days } else { today + days };
        rcgen::date_time_ymd(date.year(), date.month() as u8, date.day() as u8)
    };
    (params.not_before, params.not_after) = (date(days.0), date(days.1));
    params
}

fn self_signed(name: &str, hosts: &[&str]) -> TestCertificate {
    let mut params = params(name, hosts, (-1, 30));
    params.is_ca = IsCa::Ca(BasicConstraints::Unconstrained);
    params.key_usages = vec![KeyUsagePurpose::DigitalSignature, KeyUsagePurpose::KeyCertSign];
    params.extended_key_usages = vec![ExtendedKeyUsagePurpose::ServerAuth];
    let key = KeyPair::generate().unwrap();
    let certificate = params.self_signed(&key).unwrap();
    TestCertificate { der: certificate.der().clone(), key: PrivateKeyDer::Pkcs8(key.serialize_der().into()) }
}

/// Valid for 127.0.0.1 and localhost; trusted only as an additional root.
pub static LOOPBACK: LazyLock<TestCertificate> = LazyLock::new(|| self_signed("MailMonitor Test Server", &["localhost", HOST]));
pub static WRONG_NAME: LazyLock<TestCertificate> = LazyLock::new(|| self_signed("other.example.com", &["other.example.com"]));
pub static SPOOFING: LazyLock<TestCertificate> = LazyLock::new(|| self_signed(SPOOFING_NAME, &["localhost", HOST]));

static ROOT: LazyLock<(CertificateDer<'static>, Issuer<'static, KeyPair>)> = LazyLock::new(|| {
    let mut params = params("MailMonitor Test Root CA", &[], (-300, 300));
    params.is_ca = IsCa::Ca(BasicConstraints::Unconstrained);
    params.key_usages = vec![KeyUsagePurpose::KeyCertSign, KeyUsagePurpose::CrlSign];
    let key = KeyPair::generate().unwrap();
    let certificate = params.self_signed(&key).unwrap().der().clone();
    (certificate, Issuer::new(params, key))
});
pub fn root() -> CertificateDer<'static> {
    ROOT.0.clone()
}

/// A loopback certificate issued by the private root, valid from and to these days relative to today.
pub fn leaf(from: i64, to: i64) -> &'static TestCertificate {
    leaf_with(from, to, None)
}

/// The same with the address of a revocation list.
pub fn leaf_with(from: i64, to: i64, crl: Option<String>) -> &'static TestCertificate {
    let mut params = params("MailMonitor Test Leaf", &["localhost", HOST], (from, to));
    params.is_ca = IsCa::ExplicitNoCa;
    params.key_usages = vec![KeyUsagePurpose::DigitalSignature];
    params.extended_key_usages = vec![ExtendedKeyUsagePurpose::ServerAuth];
    params.use_authority_key_identifier_extension = true;
    params.crl_distribution_points = crl.map(|uri| rcgen::CrlDistributionPoint { uris: vec![uri] }).into_iter().collect();
    let key = KeyPair::generate().unwrap();
    let certificate = params.signed_by(&key, &ROOT.1).unwrap();
    let certificate = TestCertificate { der: certificate.der().clone(), key: PrivateKeyDer::Pkcs8(key.serialize_der().into()) };
    Box::leak(Box::new(certificate))
}

// ---------------------------------------------------------------- harness

/// Everything logged by the current thread at any level. The tests use a runtime on one thread.
#[derive(Clone, Default)]
pub struct Logs(Arc<Mutex<Vec<u8>>>);

impl Logs {
    pub fn text(&self) -> String {
        String::from_utf8_lossy(&self.0.lock().unwrap()).into_owned()
    }
}
impl Write for Logs {
    fn write(&mut self, data: &[u8]) -> std::io::Result<usize> {
        self.0.lock().unwrap().extend_from_slice(data);
        Ok(data.len())
    }
    fn flush(&mut self) -> std::io::Result<()> {
        Ok(())
    }
}

pub struct Harness {
    pub secrets: Arc<InMemorySecretStore>,
    pub reference: SecretReference,
    pub logs: Logs,
    _guard: tracing::subscriber::DefaultGuard,
}

pub fn options() -> ProviderOptions {
    ProviderOptions {
        connect_timeout: Duration::from_secs(20),
        operation_timeout: Duration::from_secs(20),
        additional_trusted_roots: vec![LOOPBACK.der.clone()],
        // The invented root has no revocation server.
        check_certificate_revocation: false,
        ..ProviderOptions::default()
    }
}

impl Harness {
    pub async fn new() -> Self {
        Self::with_password(PASSWORD).await
    }

    pub async fn with_password(password: &str) -> Self {
        let secrets = Arc::new(InMemorySecretStore::new());
        let reference = secrets.create(password.as_bytes()).await.unwrap();
        let logs = Logs::default();
        let writer = logs.clone();
        let subscriber = tracing_subscriber::fmt()
            .with_max_level(tracing::Level::TRACE)
            .with_ansi(false)
            .with_writer(move || writer.clone())
            .finish();
        Self { secrets, reference, logs, _guard: tracing::subscriber::set_default(subscriber) }
    }

    pub fn account(&self, protocol: MailProtocol, port: u16, security: TransportSecurity) -> AccountSettings {
        let mut account = AccountSettings::new(AccountId(Uuid::new_v4()), "Test", protocol);
        account.email_address = Some(USER.to_owned());
        account.server = Some(ServerEndpoint { host: HOST.to_owned(), port: port.into(), security });
        account.access_mode = AccessMode::Manage;
        account.authentication = AuthenticationSettings {
            kind: AuthenticationKind::Password,
            password_reference: Some(self.reference.clone()),
            oauth: None,
        };
        account
    }

    pub fn factory(&self, options: ProviderOptions) -> NetworkProviderFactory {
        NetworkProviderFactory::new(options, Some(self.secrets.clone())).unwrap()
    }

    pub fn provider(&self, account: &AccountSettings) -> Arc<dyn MailProvider> {
        self.factory(options()).create(account).unwrap()
    }
}

pub fn operation(
    provider: &dyn MailProvider,
    kind: MessageOperationKind,
    keys: &[MessageKey],
    target: Option<&str>,
) -> MessageOperationRequest {
    MessageOperationRequest {
        operation_id: Uuid::new_v4(),
        account_id: provider.account_id(),
        kind,
        messages: keys.to_vec(),
        target_folder_id: target.map(str::to_owned),
    }
}

pub fn states(result: &MessageOperationResult) -> Vec<OperationState> {
    result.outcomes.iter().map(|o| o.state).collect()
}

pub fn message(subject: &str) -> String {
    message_with(subject, USER, "Hello.")
}

pub fn message_with(subject: &str, to: &str, body: &str) -> String {
    let id = Uuid::new_v4().simple();
    format!(
        "From: Alice <alice@example.com>\r\nTo: {to}\r\nSubject: {subject}\r\nDate: Mon, 07 Dec 2026 10:00:00 +0000\r\nMessage-ID: <{id}@example.com>\r\nMIME-Version: 1.0\r\nContent-Type: text/plain; charset=us-ascii\r\n\r\n{body}\r\n"
    )
}

pub fn message_with_attachment(subject: &str) -> String {
    format!(
        "From: Alice <alice@example.com>\r\nTo: user@example.com\r\nSubject: {subject}\r\nDate: Mon, 07 Dec 2026 10:00:00 +0000\r\nMessage-ID: <att@example.com>\r\nMIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=\"b1\"\r\n\r\n--b1\r\nContent-Type: text/plain; charset=us-ascii\r\n\r\nSee attachment.\r\n--b1\r\nContent-Type: application/octet-stream; name=\"data.bin\"\r\nContent-Disposition: attachment; filename=\"data.bin\"\r\nContent-Transfer-Encoding: base64\r\n\r\nAAECAwQ=\r\n--b1--\r\n"
    )
}

/// Folded over many short lines and longer than the limit for one header field.
pub fn long_address_list() -> String {
    let mut list = "a0@example.com".to_owned();
    let mut n = 1;
    while list.len() < 70 * 1024 {
        list.push_str(&format!(",\r\n a{n}@example.com"));
        n += 1;
    }
    list
}

pub async fn wait_until(condition: impl Fn() -> bool) {
    let wait = async {
        while !condition() {
            tokio::time::sleep(Duration::from_millis(10)).await;
        }
    };
    tokio::time::timeout(Duration::from_secs(20), wait).await.expect("condition not reached");
}

// ---------------------------------------------------------------- OAuth

pub struct Registry(Arc<OAuthProviderRegistration>);

impl Registry {
    pub fn allowing(host: &str) -> Arc<Self> {
        let scopes = OAuthScopeSets { read_only: vec!["s".into()], manage: vec!["s".into()] };
        Arc::new(Self(Arc::new(OAuthProviderRegistration {
            id: "test".into(),
            display_name: "Test".into(),
            client_kind: OAuthClientKind::NativeAppPkce,
            client_id: Some("client".into()),
            client_secret: None,
            authority: None,
            tenant: None,
            account_types: OAuthAccountTypes::default(),
            authorization_endpoint: None,
            token_endpoint: None,
            revocation_endpoint: None,
            redirect_uris: vec![],
            resources: vec![OAuthResource {
                id: "imap".into(),
                protocols: vec![MailProtocol::Imap, MailProtocol::Pop3],
                allowed_hosts: vec![host.into()],
                scopes,
                requires_broad_scope: false,
            }],
            email_domains: vec![],
            is_built_in: false,
        })))
    }
}
impl OAuthProviderRegistry for Registry {
    fn registrations(&self) -> Vec<Arc<OAuthProviderRegistration>> {
        vec![self.0.clone()]
    }
    fn find(&self, id: &str) -> Option<Arc<OAuthProviderRegistration>> {
        (id == "test").then(|| self.0.clone())
    }
    fn find_by_email_domain(&self, _: &str) -> Option<Arc<OAuthProviderRegistration>> {
        None
    }
}

pub const TOKEN: &str = "token-canary-value";

/// Hands out [`TOKEN`] for the given resource and counts the requests.
pub struct Tokens {
    pub resource: &'static str,
    pub requests: Mutex<u32>,
}
impl Tokens {
    pub fn new(resource: &'static str) -> Arc<Self> {
        Arc::new(Self { resource, requests: Mutex::default() })
    }
}
#[async_trait::async_trait]
impl AccessTokenProvider for Tokens {
    async fn get_token_silent(&self, _: &AccountSettings, _: &CancellationToken) -> Result<AccessToken, TokenError> {
        *self.requests.lock().unwrap() += 1;
        Ok(AccessToken {
            value: TOKEN.into(),
            expires_on_utc: Utc::now() + Duration::from_secs(3600),
            resource_id: self.resource.into(),
            granted_scopes: vec!["scope".into()],
        })
    }
    async fn sign_in_interactive(&self, _: &OAuthSignInRequest, _: &CancellationToken) -> Result<OAuthSignInResult, TokenError> {
        unimplemented!()
    }
    async fn sign_out(&self, _: &AccountSettings, _: &CancellationToken) -> Result<(), TokenError> {
        unimplemented!()
    }
}

pub fn use_oauth(account: &mut AccountSettings) {
    account.authentication = AuthenticationSettings {
        kind: AuthenticationKind::OAuth2,
        password_reference: None,
        oauth: Some(OAuthAccountSettings { registration_id: "test".into(), mode: Default::default(), provider_account_id: None }),
    };
}
