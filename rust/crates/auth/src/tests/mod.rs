//! Ports of MailMonitor.Authentication.Tests and MailMonitor.Authentication.Google.Tests, plus tests of the WAM and
//! Microsoft browser clients that replace MSAL. Synthetic data, fake broker, HTTP, browser and secret store; the only
//! sockets are the loopback listener's own.
mod composition;
mod google_broad_scope;
mod google_components;
mod google_interactive;
mod google_silent;
mod microsoft_browser;
mod microsoft_client;
mod microsoft_wam;
mod service;

use crate::{browser::BrowserLauncher, http::*};
use async_trait::async_trait;
use base64::{Engine, engine::general_purpose::URL_SAFE_NO_PAD};
use chrono::{DateTime, TimeDelta, TimeZone, Utc};
use mailmonitor_core::{accounts::*, authentication::*, clock::Clock, secrets::*};
use std::{
    collections::HashMap,
    io,
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, Ordering::SeqCst},
    },
};
use tokio::{
    io::{AsyncReadExt, AsyncWriteExt},
    net::TcpStream,
    sync::Notify,
    task::JoinHandle,
};
use url::Url;
use zeroize::Zeroizing;

pub type Map = HashMap<String, String>;
pub const MICROSOFT_CLIENT_ID: &str = "11111111-2222-3333-4444-555555555555";
pub const IMAP_SCOPE: &str = "https://outlook.office.com/IMAP.AccessAsUser.All";
pub const POP_SCOPE: &str = "https://outlook.office.com/POP.AccessAsUser.All";

pub fn url(text: &str) -> Url {
    Url::parse(text).unwrap()
}
pub fn strings(values: &[&str]) -> Vec<String> {
    values.iter().map(|v| (*v).to_owned()).collect()
}
pub fn now() -> DateTime<Utc> {
    Utc.with_ymd_and_hms(2026, 12, 13, 10, 0, 0).unwrap()
}

pub struct FakeClock(Mutex<DateTime<Utc>>);
impl FakeClock {
    pub fn new() -> Arc<Self> {
        Arc::new(Self(Mutex::new(now())))
    }
    pub fn advance(&self, by: TimeDelta) {
        *self.0.lock().unwrap() += by;
    }
}
impl Clock for FakeClock {
    fn now_utc(&self) -> DateTime<Utc> {
        *self.0.lock().unwrap()
    }
}

#[derive(Clone)]
pub struct Recorded {
    pub url: Url,
    pub form: Map,
}
type Responder = Box<dyn Fn(&Recorded) -> Result<HttpReply, HttpFailure> + Send>;

/// Answers each request with the responder; no network.
pub struct FakeHttp {
    pub requests: Mutex<Vec<Recorded>>,
    responder: Mutex<Responder>,
}
impl FakeHttp {
    pub fn new() -> Arc<Self> {
        Arc::new(Self { requests: Default::default(), responder: Mutex::new(Box::new(|_| json(500, ""))) })
    }
    pub fn respond(&self, responder: impl Fn(&Recorded) -> Result<HttpReply, HttpFailure> + Send + 'static) {
        *self.responder.lock().unwrap() = Box::new(responder);
    }
    pub fn to(&self, path: &str) -> Vec<Recorded> {
        self.requests.lock().unwrap().iter().filter(|r| r.url.path() == path).cloned().collect()
    }
    pub fn count(&self) -> usize {
        self.requests.lock().unwrap().len()
    }
}
pub fn json(status: u16, body: &str) -> Result<HttpReply, HttpFailure> {
    Ok(HttpReply { status, body: Zeroizing::new(body.as_bytes().to_vec()) })
}
#[async_trait]
impl HttpTransport for FakeHttp {
    async fn post_form(&self, url: &Url, form: Zeroizing<Vec<u8>>, _max: usize) -> Result<HttpReply, HttpFailure> {
        let recorded = Recorded { url: url.clone(), form: url::form_urlencoded::parse(&form).into_owned().collect() };
        self.requests.lock().unwrap().push(recorded.clone());
        (self.responder.lock().unwrap())(&recorded)
    }
}

/// Can simulate an unavailable OS vault.
#[derive(Default)]
pub struct FakeSecrets {
    pub items: Mutex<HashMap<String, Vec<u8>>>,
    pub unavailable: AtomicBool,
}
impl FakeSecrets {
    fn check(&self) -> Result<(), SecretStoreError> {
        if self.unavailable.load(SeqCst) {
            return Err(SecretStoreError("The fake credential vault is unavailable.".into()));
        }
        Ok(())
    }
    pub fn len(&self) -> usize {
        self.items.lock().unwrap().len()
    }
}
#[async_trait]
impl SecretStore for FakeSecrets {
    async fn status(&self) -> SecretStoreStatus {
        SecretStoreStatus { availability: SecretStoreAvailability::Available, backend_name: "fake".into(), detail: None }
    }
    async fn create(&self, secret: &[u8]) -> Result<SecretReference, SecretStoreError> {
        let reference = SecretReference::new_random();
        self.update(&reference, secret).await?;
        Ok(reference)
    }
    async fn update(&self, reference: &SecretReference, secret: &[u8]) -> Result<(), SecretStoreError> {
        self.check()?;
        self.items.lock().unwrap().insert(reference.id().into(), secret.to_vec());
        Ok(())
    }
    async fn read(&self, reference: &SecretReference) -> Result<Option<Vec<u8>>, SecretStoreError> {
        self.check()?;
        Ok(self.items.lock().unwrap().get(reference.id()).cloned())
    }
    async fn delete(&self, reference: &SecretReference) -> Result<(), SecretStoreError> {
        self.check()?;
        self.items.lock().unwrap().remove(reference.id());
        Ok(())
    }
}

/// One redirect request, relative to the redirect URI.
pub struct Step {
    pub method: &'static str,
    pub target: String,
    pub host: Option<&'static str>,
}
pub fn step(target: impl Into<String>) -> Step {
    Step { method: "GET", target: target.into(), host: None }
}
/// `/?name=value&...` with escaped values.
pub fn callback(pairs: &[(&str, &str)]) -> String {
    format!("/?{}", url::form_urlencoded::Serializer::new(String::new()).extend_pairs(pairs).finish())
}

#[derive(Clone)]
pub struct Hit {
    pub status: u16,
    pub headers: String,
    pub body: String,
}

/// Sends one raw request to the loopback listener, as the system browser would after the provider's redirect.
pub async fn hit(redirect: &Url, step: &Step) -> io::Result<Hit> {
    let port = redirect.port().unwrap();
    let mut stream = TcpStream::connect(("127.0.0.1", port)).await?;
    let host = step.host.map_or_else(|| format!("{}:{port}", redirect.host_str().unwrap()), str::to_owned);
    let request = format!("{} {} HTTP/1.1\r\nHost: {host}\r\nUser-Agent: fixture\r\n\r\n", step.method, step.target);
    stream.write_all(request.as_bytes()).await?;
    let mut response = String::new();
    stream.read_to_string(&mut response).await?;
    let (headers, body) = response.split_once("\r\n\r\n").ok_or(io::ErrorKind::InvalidData)?;
    let status = headers.split(' ').nth(1).and_then(|s| s.parse().ok()).ok_or(io::ErrorKind::InvalidData)?;
    Ok(Hit { status, headers: headers.into(), body: body.into() })
}

type Script = Box<dyn Fn(&Map) -> Vec<Step> + Send>;

/// Plays the system browser: records the authorization URL and requests the redirects of the script.
pub struct FakeBrowser {
    script: Mutex<Script>,
    pub refuse: AtomicBool,
    url: Mutex<Option<Url>>,
    redirects: Mutex<Option<JoinHandle<Vec<Hit>>>>,
    pub opened: Notify,
}
impl FakeBrowser {
    pub fn new(script: impl Fn(&Map) -> Vec<Step> + Send + 'static) -> Arc<Self> {
        Arc::new(Self {
            script: Mutex::new(Box::new(script)),
            refuse: Default::default(),
            url: Default::default(),
            redirects: Default::default(),
            opened: Default::default(),
        })
    }
    pub fn script(&self, script: impl Fn(&Map) -> Vec<Step> + Send + 'static) {
        *self.script.lock().unwrap() = Box::new(script);
    }
    pub fn url(&self) -> Option<Url> {
        self.url.lock().unwrap().clone()
    }
    pub fn parameters(&self) -> Map {
        self.url().unwrap().query_pairs().into_owned().collect()
    }
    pub fn scopes(&self) -> Vec<String> {
        self.parameters()["scope"].split(' ').map(str::to_owned).collect()
    }
    pub async fn hits(&self) -> Vec<Hit> {
        let task = self.redirects.lock().unwrap().take().unwrap();
        task.await.unwrap()
    }
}
#[async_trait]
impl BrowserLauncher for FakeBrowser {
    async fn open(&self, url: &Url) -> bool {
        *self.url.lock().unwrap() = Some(url.clone());
        self.opened.notify_one();
        if self.refuse.load(SeqCst) {
            return false;
        }
        let parameters = self.parameters();
        let steps = (self.script.lock().unwrap())(&parameters);
        let redirect = Url::parse(&parameters["redirect_uri"]).unwrap();
        *self.redirects.lock().unwrap() = Some(tokio::spawn(async move {
            let mut hits = vec![];
            for step in &steps {
                hits.extend(hit(&redirect, step).await);
            }
            hits
        }));
        true
    }
}

pub fn jwt(claims: &serde_json::Value) -> String {
    let encode = |v: &serde_json::Value| URL_SAFE_NO_PAD.encode(v.to_string());
    format!("{}.{}.c2lnbmF0dXJl", encode(&serde_json::json!({"alg": "RS256", "kid": "fixture", "typ": "JWT"})), encode(claims))
}

thread_local! {
    static LOG: std::cell::RefCell<Option<Vec<u8>>> = const { std::cell::RefCell::new(None) };
}
struct LogWriter;
impl io::Write for LogWriter {
    fn write(&mut self, data: &[u8]) -> io::Result<usize> {
        LOG.with_borrow_mut(|log| log.iter_mut().for_each(|l| l.extend_from_slice(data)));
        Ok(data.len())
    }
    fn flush(&mut self) -> io::Result<()> {
        Ok(())
    }
}
/// Everything logged on this thread from `capture` on, at every level. The subscriber is process-wide because `tracing`
/// caches per call site whether anybody listens, which makes scoped subscribers unreliable in parallel tests.
pub struct Logs;
impl Logs {
    pub fn capture() -> Self {
        static INSTALLED: std::sync::Once = std::sync::Once::new();
        INSTALLED.call_once(|| {
            let subscriber = tracing_subscriber::fmt().with_max_level(tracing::Level::TRACE).with_ansi(false);
            tracing::subscriber::set_global_default(subscriber.with_writer(|| LogWriter).finish()).unwrap();
        });
        LOG.set(Some(vec![]));
        Self
    }
    pub fn text(&self) -> String {
        String::from_utf8(LOG.with_borrow(|log| log.clone().unwrap())).unwrap()
    }
}

fn resource(id: &str, protocol: MailProtocol, host: &str, read_only: &str, manage: &str) -> OAuthResource {
    OAuthResource {
        id: id.into(),
        protocols: vec![protocol],
        allowed_hosts: strings(&[host]),
        scopes: OAuthScopeSets { read_only: strings(&[read_only]), manage: strings(&[manage]) },
        requires_broad_scope: false,
    }
}

pub fn microsoft_registration() -> OAuthProviderRegistration {
    OAuthProviderRegistration {
        id: "microsoft".into(),
        display_name: "Microsoft (Outlook.com, Microsoft 365)".into(),
        client_kind: OAuthClientKind::Msal,
        client_id: Some(MICROSOFT_CLIENT_ID.into()),
        client_secret: None,
        authority: Some("https://login.microsoftonline.com/common".into()),
        tenant: None,
        account_types: OAuthAccountTypes::BOTH,
        authorization_endpoint: None,
        token_endpoint: None,
        revocation_endpoint: None,
        redirect_uris: vec![url("http://localhost")],
        resources: vec![
            resource(
                "graph",
                MailProtocol::MicrosoftGraph,
                "graph.microsoft.com",
                "https://graph.microsoft.com/Mail.Read",
                "https://graph.microsoft.com/Mail.ReadWrite",
            ),
            resource("outlook-imap", MailProtocol::Imap, "outlook.office365.com", IMAP_SCOPE, IMAP_SCOPE),
            resource("outlook-pop", MailProtocol::Pop3, "outlook.office365.com", POP_SCOPE, POP_SCOPE),
        ],
        email_domains: strings(&["outlook.com", "hotmail.com", "live.com", "msn.com"]),
        is_built_in: true,
    }
}

pub fn pkce_registration(id: &str) -> OAuthProviderRegistration {
    OAuthProviderRegistration {
        id: id.into(),
        display_name: "Example Mail".into(),
        client_kind: OAuthClientKind::NativeAppPkce,
        client_id: Some("example-client".into()),
        authority: None,
        authorization_endpoint: Some(url("https://auth.example.net/authorize")),
        token_endpoint: Some(url("https://auth.example.net/token")),
        redirect_uris: vec![url("http://127.0.0.1")],
        resources: vec![resource("example-imap", MailProtocol::Imap, "imap.example.net", "mail.read", "mail.modify")],
        email_domains: vec![],
        is_built_in: false,
        ..microsoft_registration()
    }
}

pub fn account(protocol: MailProtocol, registration: &str, provider_account_id: Option<&str>) -> AccountSettings {
    let mut account = AccountSettings::new(AccountId::new_random(), "Test", protocol);
    account.email_address = Some("user@example.invalid".into());
    account.authentication = AuthenticationSettings {
        kind: AuthenticationKind::OAuth2,
        password_reference: None,
        oauth: Some(bound(registration, provider_account_id)),
    };
    account
}
pub fn bound(registration: &str, provider_account_id: Option<&str>) -> OAuthAccountSettings {
    OAuthAccountSettings {
        registration_id: registration.into(),
        mode: OAuthConfigurationMode::Standard,
        provider_account_id: provider_account_id.map(str::to_owned),
    }
}

pub struct FakeRegistry(pub Vec<Arc<OAuthProviderRegistration>>);
impl FakeRegistry {
    pub fn new(registrations: Vec<OAuthProviderRegistration>) -> Arc<Self> {
        Arc::new(Self(registrations.into_iter().map(Arc::new).collect()))
    }
}
impl OAuthProviderRegistry for FakeRegistry {
    fn registrations(&self) -> Vec<Arc<OAuthProviderRegistration>> {
        self.0.clone()
    }
    fn find(&self, id: &str) -> Option<Arc<OAuthProviderRegistration>> {
        self.0.iter().find(|r| r.id.eq_ignore_ascii_case(id)).cloned()
    }
    fn find_by_email_domain(&self, _: &str) -> Option<Arc<OAuthProviderRegistration>> {
        None
    }
}

/// Google client with fakes for every dependency.
pub mod google {
    use super::*;
    use crate::{
        BrowserFlowOptions, GoogleBroadScopeConsent, GoogleOAuthClient, OAuthTokenRequest, ProviderSignInRequest,
        grant_store::{GrantKind, GrantStore},
    };

    pub const CLIENT_ID: &str = "123456789012-fixture.apps.googleusercontent.com";
    pub const CLIENT_SECRET: &str = "fixture-desktop-secret-not-confidential";
    pub const SUBJECT: &str = "109876543210987654321";
    pub const EMAIL: &str = "alice.fixture@example.com";
    pub const CODE: &str = "CANARY-auth-code-4f1d";
    pub const ACCESS_TOKEN: &str = "CANARY-access-token-9a7c";
    pub const REFRESH_TOKEN: &str = "CANARY-refresh-token-2b8e";
    pub const READ_ONLY: &str = "https://www.googleapis.com/auth/gmail.readonly";
    pub const MODIFY: &str = "https://www.googleapis.com/auth/gmail.modify";
    pub const EMAIL_SCOPE: &str = "openid https://www.googleapis.com/auth/userinfo.email";

    pub fn gmail_api() -> OAuthResource {
        resource("gmail-api", MailProtocol::GmailApi, "gmail.googleapis.com", READ_ONLY, MODIFY)
    }
    pub fn gmail_imap_pop() -> OAuthResource {
        OAuthResource {
            protocols: vec![MailProtocol::Imap, MailProtocol::Pop3],
            allowed_hosts: strings(&["imap.gmail.com", "pop.gmail.com"]),
            requires_broad_scope: true,
            ..resource("gmail-imap-pop", MailProtocol::Imap, "", "https://mail.google.com/", "https://mail.google.com/")
        }
    }
    pub fn registration() -> OAuthProviderRegistration {
        OAuthProviderRegistration {
            display_name: "Google (Gmail, Google Workspace)".into(),
            client_id: Some(CLIENT_ID.into()),
            client_secret: Some(CLIENT_SECRET.into()),
            authorization_endpoint: Some(url("https://accounts.google.com/o/oauth2/v2/auth")),
            token_endpoint: Some(url("https://oauth2.googleapis.com/token")),
            revocation_endpoint: Some(url("https://oauth2.googleapis.com/revoke")),
            resources: vec![gmail_api(), gmail_imap_pop()],
            email_domains: strings(&["gmail.com", "googlemail.com"]),
            is_built_in: true,
            ..pkce_registration("google")
        }
    }
    pub fn token_request(resource: OAuthResource, access_mode: AccessMode) -> OAuthTokenRequest {
        OAuthTokenRequest { account_id: AccountId::new_random(), resource, access_mode }
    }
    pub fn sign_in_request(resource: OAuthResource) -> ProviderSignInRequest {
        ProviderSignInRequest {
            resource,
            access_mode: AccessMode::ReadOnly,
            login_hint: Some(EMAIL.into()),
            parent_window: 0,
            expected_provider_account_id: None,
        }
    }
    pub fn claims(nonce: &str, now: DateTime<Utc>) -> serde_json::Value {
        serde_json::json!({
            "iss": "https://accounts.google.com", "aud": CLIENT_ID, "azp": CLIENT_ID, "sub": SUBJECT, "email": EMAIL,
            "email_verified": true, "iat": now.timestamp(), "exp": now.timestamp() + 3600, "nonce": nonce,
        })
    }
    pub fn token_json(id_token: Option<&str>, scope: &str, include_refresh: bool) -> String {
        let mut body =
            serde_json::json!({"access_token": ACCESS_TOKEN, "expires_in": 3599, "token_type": "Bearer", "scope": scope});
        if include_refresh {
            body["refresh_token"] = REFRESH_TOKEN.into();
        }
        if let Some(token) = id_token {
            body["id_token"] = token.into();
        }
        body.to_string()
    }
    pub fn read_only_grant() -> String {
        format!("{EMAIL_SCOPE} {READ_ONLY}")
    }

    pub struct Harness {
        pub clock: Arc<FakeClock>,
        pub http: Arc<FakeHttp>,
        pub secrets: Arc<FakeSecrets>,
        pub browser: Arc<FakeBrowser>,
        pub consent: Arc<GoogleBroadScopeConsent>,
        pub client: Arc<GoogleOAuthClient>,
        pub registration: OAuthProviderRegistration,
    }

    impl Harness {
        pub fn new() -> Self {
            Self::with(|_| {})
        }
        pub fn with(configure: impl FnOnce(&mut BrowserFlowOptions)) -> Self {
            let (clock, http, secrets) = (FakeClock::new(), FakeHttp::new(), Arc::new(FakeSecrets::default()));
            let browser = FakeBrowser::new(|p| {
                vec![step(callback(&[("code", CODE), ("state", &p["state"]), ("iss", "https://accounts.google.com")]))]
            });
            let consent = Arc::new(GoogleBroadScopeConsent::new(clock.clone()));
            let mut options = BrowserFlowOptions::default();
            configure(&mut options);
            let client =
                GoogleOAuthClient::new(http.clone(), secrets.clone(), browser.clone(), consent.clone(), options, clock.clone());
            let client = Arc::new(client.unwrap());
            Self { clock, http, secrets, browser, consent, client, registration: registration() }
        }

        /// The token endpoint returns a valid answer with the nonce of the last authorization request.
        pub fn respond_with_tokens(&self, scope: &str, subject: &str, include_refresh: bool) {
            let (browser, clock) = (self.browser.clone(), self.clock.clone());
            let (scope, subject) = (scope.to_owned(), subject.to_owned());
            self.http.respond(move |request| {
                if request.url.path() != "/token" {
                    return json(404, "");
                }
                let mut claims = claims(&browser.parameters()["nonce"], clock.now_utc());
                claims["sub"] = subject.as_str().into();
                json(200, &token_json(Some(&jwt(&claims)), &scope, include_refresh))
            });
        }
        pub fn respond_normally(&self) {
            self.respond_with_tokens(&read_only_grant(), SUBJECT, true);
        }
        pub async fn store_refresh_token(&self) {
            GrantStore::new(self.secrets.clone(), GrantKind::GoogleRefreshToken)
                .save("google", SUBJECT, REFRESH_TOKEN)
                .await
                .unwrap();
        }
        pub fn stored(&self, subject: &str) -> Option<String> {
            let reference = GrantStore::reference(GrantKind::GoogleRefreshToken, "google", subject);
            let items = self.secrets.items.lock().unwrap();
            items.get(reference.id()).map(|v| String::from_utf8(v.clone()).unwrap())
        }
    }
}
