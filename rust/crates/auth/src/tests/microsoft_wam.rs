//! The WAM client against a fake broker. What the real broker answers is not covered here.
use super::*;
use crate::{
    BrowserFlowOptions,
    microsoft::{
        CONSUMERS_TENANT_ID, MicrosoftBrowserClient, MicrosoftClient, MicrosoftClientKey, MicrosoftClientSelector,
        MicrosoftInteractiveRequest, MicrosoftTokenResult, WamAccount, WamApi, WamClient, WamFailure, WamProvider, WamResponse,
        WamStatus, WamTokenRequest, map_error,
    },
};
use TokenFailureKind::*;
use mailmonitor_core::CancellationToken;

const WORK_HOME: &str = "bbbb0000-0000-0000-0000-00000000000b.aaaa0000-0000-0000-0000-00000000000a";
const WORK_AUTHORITY: &str = "https://login.microsoftonline.com/aaaa0000-0000-0000-0000-00000000000a/";
const PERSONAL_HOME: &str = "00000000-0000-0000-0123-456789abcdef.9188040d-6c67-4c5b-b112-36a304b66dad";
const TOKEN: &str = "CANARY-access-token-9a7c";

fn work_account() -> WamAccount {
    let (oid, tid) = WORK_HOME.split_once('.').unwrap();
    WamAccount {
        id: "wam-work".into(),
        user_name: "alice@contoso.example".into(),
        tenant_id: Some(tid.into()),
        object_id: Some(oid.into()),
        safe_customer_id: None,
    }
}
fn personal_account() -> WamAccount {
    WamAccount {
        id: "wam-personal".into(),
        user_name: "bob@example.com".into(),
        tenant_id: None,
        object_id: None,
        safe_customer_id: Some("0123456789ABCDEF".into()),
    }
}
fn client_info(home: &str) -> String {
    let (uid, utid) = home.split_once('.').unwrap();
    URL_SAFE_NO_PAD.encode(serde_json::json!({"uid": uid, "utid": utid}).to_string())
}
fn response(status: WamStatus) -> WamResponse {
    WamResponse {
        status,
        token: Default::default(),
        properties: Default::default(),
        account: None,
        error_code: 0,
        error_message: String::new(),
    }
}
fn work_response() -> WamResponse {
    let expires = (now() + TimeDelta::hours(1)).timestamp() + 11_644_473_600;
    let mut r = response(WamStatus::Success);
    r.token = Zeroizing::new(TOKEN.into());
    r.properties = [
        ("TokenExpiresOn", expires.to_string()),
        ("wamcompat_client_info", client_info(WORK_HOME)),
        ("wamcompat_id_token", jwt(&serde_json::json!({"preferred_username": "alice@contoso.example"}))),
        ("wamcompat_scopes", format!("{IMAP_SCOPE} openid")),
    ]
    .map(|(k, v)| (k.to_owned(), v))
    .into();
    r.account = Some(work_account());
    r
}
fn personal_response() -> WamResponse {
    let mut r = response(WamStatus::Success);
    r.token = Zeroizing::new(format!(
        "access_token=EwB+a%2Fb&token_type=bearer&expires_in=3600&scope={IMAP_SCOPE}%20openid&client_info={}",
        client_info(PERSONAL_HOME)
    ));
    r.account = Some(personal_account());
    r
}

type Answer = Box<dyn Fn() -> Result<WamResponse, WamFailure> + Send + Sync>;
struct FakeWam {
    supported: bool,
    known: Vec<(WamProvider, WamAccount)>,
    default_consumer: bool,
    picked: Option<WamProvider>,
    answer: Answer,
    calls: Mutex<Vec<String>>,
    requests: Mutex<Vec<(WamTokenRequest, Option<String>)>>,
}
impl FakeWam {
    fn new(answer: impl Fn() -> Result<WamResponse, WamFailure> + Send + Sync + 'static) -> Self {
        Self {
            supported: true,
            known: vec![],
            default_consumer: false,
            picked: None,
            answer: Box::new(answer),
            calls: Default::default(),
            requests: Default::default(),
        }
    }
    fn log(&self, call: impl Into<String>) {
        self.calls.lock().unwrap().push(call.into());
    }
    fn called(&self, prefix: &str) -> usize {
        self.calls.lock().unwrap().iter().filter(|c| c.starts_with(prefix)).count()
    }
    fn property(&self, name: &str) -> Option<String> {
        let requests = self.requests.lock().unwrap();
        requests.last().unwrap().0.properties.iter().find(|(k, _)| *k == name).map(|(_, v)| v.clone())
    }
}
fn same_plugin(a: &WamProvider, b: &WamProvider) -> bool {
    matches!(a, WamProvider::Consumers) == matches!(b, WamProvider::Consumers)
}
#[async_trait]
impl WamApi for FakeWam {
    fn is_supported(&self) -> bool {
        self.supported
    }
    async fn find_account(
        &self,
        provider: &WamProvider,
        id: &str,
        _: &CancellationToken,
    ) -> Result<Option<WamAccount>, WamFailure> {
        self.log(format!("find:{id}"));
        Ok(self.known.iter().find(|(p, a)| same_plugin(p, provider) && a.id == id).map(|(_, a)| a.clone()))
    }
    async fn find_all_accounts(
        &self,
        provider: &WamProvider,
        _: &str,
        _: &CancellationToken,
    ) -> Result<Vec<WamAccount>, WamFailure> {
        self.log("find_all");
        if *provider == WamProvider::Consumers {
            return Ok(vec![]); // As the real provider.
        }
        Ok(self.known.iter().filter(|(p, _)| same_plugin(p, provider)).map(|(_, a)| a.clone()).collect())
    }
    async fn is_default_account_consumer(&self, _: &CancellationToken) -> Result<bool, WamFailure> {
        Ok(self.default_consumer)
    }
    async fn token_silent(
        &self,
        request: &WamTokenRequest,
        account: &str,
        _: &CancellationToken,
    ) -> Result<WamResponse, WamFailure> {
        self.log("silent");
        self.requests.lock().unwrap().push((request.clone(), Some(account.into())));
        (self.answer)()
    }
    async fn pick_provider(
        &self,
        _: isize,
        choices: &[WamProvider],
        _: &CancellationToken,
    ) -> Result<Option<WamProvider>, WamFailure> {
        self.log("pick");
        assert_eq!(choices, [WamProvider::Entra("organizations".into()), WamProvider::Consumers]);
        Ok(self.picked.clone())
    }
    async fn token_interactive(
        &self,
        parent: isize,
        request: &WamTokenRequest,
        account: Option<&str>,
        _: &CancellationToken,
    ) -> Result<WamResponse, WamFailure> {
        assert_eq!(parent, 42);
        self.log("interactive");
        self.requests.lock().unwrap().push((request.clone(), account.map(str::to_owned)));
        (self.answer)()
    }
    async fn sign_out(&self, _: &WamProvider, id: &str, _: &CancellationToken) -> Result<(), WamFailure> {
        self.log(format!("sign_out:{id}"));
        Ok(())
    }
}

struct Setup {
    wam: Arc<FakeWam>,
    secrets: Arc<FakeSecrets>,
    client: WamClient,
    key: MicrosoftClientKey,
}
fn setup(wam: FakeWam) -> Setup {
    let (wam, secrets) = (Arc::new(wam), Arc::new(FakeSecrets::default()));
    let client = WamClient::new(wam.clone(), secrets.clone(), FakeClock::new());
    Setup { wam, secrets, client, key: key("common") }
}
fn key(tenant: &str) -> MicrosoftClientKey {
    MicrosoftClientKey { client_id: MICROSOFT_CLIENT_ID.into(), tenant: tenant.into() }
}
fn work() -> WamProvider {
    WamProvider::Entra("organizations".into())
}
impl Setup {
    async fn silent(&self, home: &str) -> Result<MicrosoftTokenResult, TokenError> {
        let result = self.client.acquire_silent(&self.key, &strings(&[IMAP_SCOPE]), home, &CancellationToken::new()).await;
        result.map_err(|e| map_error(&e))
    }
    async fn interactive(&self, hint: Option<&str>, home: Option<&str>) -> Result<MicrosoftTokenResult, TokenError> {
        let request = MicrosoftInteractiveRequest {
            scopes: strings(&[IMAP_SCOPE]),
            login_hint: hint.map(str::to_owned),
            home_account_id: home.map(str::to_owned),
            parent_window: 42,
        };
        let result = self.client.acquire_interactive(&self.key, &request, &CancellationToken::new()).await;
        result.map_err(|e| map_error(&e))
    }
}

#[tokio::test]
async fn silent_work_request_finds_a_listed_account_and_uses_its_home_tenant() {
    let s = setup(FakeWam { known: vec![(work(), work_account())], ..FakeWam::new(|| Ok(work_response())) });
    let result = s.silent(WORK_HOME).await.unwrap();
    assert_eq!(result.access_token.as_str(), TOKEN);
    assert_eq!(result.expires_on_utc, now() + TimeDelta::hours(1));
    assert_eq!(result.home_account_id.as_deref(), Some(WORK_HOME));
    assert_eq!(result.username.as_deref(), Some("alice@contoso.example"));
    assert_eq!(result.scopes, [IMAP_SCOPE, "openid"]);
    assert!(!format!("{result:?}").contains(TOKEN));

    let (request, account) = s.wam.requests.lock().unwrap()[0].clone();
    assert_eq!(account.as_deref(), Some("wam-work"));
    assert_eq!(request.provider, WamProvider::Entra(WORK_AUTHORITY.into()));
    assert_eq!(request.scope, format!("{IMAP_SCOPE} openid profile offline_access"));
    assert_eq!(request.client_id, MICROSOFT_CLIENT_ID);
    assert!(!request.force_authentication);
    let expected = [("wam_compat", "2.0"), ("authority", WORK_AUTHORITY), ("validateAuthority", "yes")];
    assert_eq!(request.properties, expected.map(|(k, v)| (k, v.to_owned())));
    // WAM keeps the tokens; nothing is persisted by a silent call.
    assert_eq!(s.secrets.len(), 0);
}

#[tokio::test]
async fn unknown_account_requires_interaction_without_a_token_request() {
    let other = WamAccount { object_id: Some("someone-else".into()), ..work_account() };
    let s = setup(FakeWam { known: vec![(work(), other)], ..FakeWam::new(|| Ok(work_response())) });
    // The same user name does not count as the same identity.
    assert_eq!(s.silent(WORK_HOME).await.unwrap_err().kind, InteractionRequired);
    assert_eq!(s.wam.called("silent"), 0);
}

#[tokio::test]
async fn personal_account_is_picked_then_renewed_through_the_stored_account_id() {
    let mut wam = FakeWam::new(|| Ok(personal_response()));
    wam.picked = Some(WamProvider::Consumers);
    wam.known = vec![(WamProvider::Consumers, personal_account())];
    let s = setup(wam);
    let result = s.interactive(None, None).await.unwrap();
    assert_eq!(result.home_account_id.as_deref(), Some(PERSONAL_HOME));
    assert_eq!(result.access_token.as_str(), "EwB+a/b");
    assert_eq!(result.scopes, [IMAP_SCOPE, "openid"]);
    assert_eq!(result.expires_on_utc, now() + TimeDelta::hours(1));
    assert_eq!(result.username.as_deref(), Some("bob@example.com"));
    for (name, value) in [
        ("api-version", "2.0"),
        ("oauth2_batch", "1"),
        ("x-client-info", "1"),
        ("Client_uiflow", "new_account"),
        ("authority", "https://login.microsoftonline.com/common/"),
    ] {
        assert_eq!(s.wam.property(name).as_deref(), Some(value), "{name}");
    }
    assert!(s.wam.property("wam_compat").is_none());
    // Only the opaque account ID is stored, never a token.
    let stored: Vec<Vec<u8>> = s.secrets.items.lock().unwrap().values().cloned().collect();
    assert_eq!(stored, [b"wam-personal"]);

    s.silent(PERSONAL_HOME).await.unwrap();
    assert_eq!((s.wam.called("find:wam-personal"), s.wam.called("find_all")), (1, 0));
    let requests = s.wam.requests.lock().unwrap();
    assert_eq!(requests[1].0.provider, WamProvider::Consumers);
    let authority = format!("https://login.microsoftonline.com/{CONSUMERS_TENANT_ID}/");
    assert!(requests[1].0.properties.contains(&("authority", authority)));
}

#[tokio::test]
async fn personal_windows_account_is_offered_unless_a_hint_names_an_account() {
    let wam =
        || FakeWam { default_consumer: true, picked: Some(WamProvider::Consumers), ..FakeWam::new(|| Ok(personal_response())) };
    let s = setup(wam());
    s.interactive(None, None).await.unwrap();
    assert!(!s.wam.requests.lock().unwrap()[0].0.force_authentication);
    let s = setup(wam());
    s.interactive(Some("bob@example.com"), None).await.unwrap();
    assert!(s.wam.requests.lock().unwrap()[0].0.force_authentication);
    assert_eq!(s.wam.property("LoginHint").as_deref(), Some("bob@example.com"));
}

#[tokio::test]
async fn new_work_account_forces_the_account_selection() {
    let s = setup(FakeWam { picked: Some(work()), ..FakeWam::new(|| Ok(work_response())) });
    s.interactive(Some("alice@contoso.example"), None).await.unwrap();
    let (request, account) = s.wam.requests.lock().unwrap()[0].clone();
    assert!(request.force_authentication && account.is_none());
    assert_eq!(s.wam.property("prompt").as_deref(), Some("select_account"));
    assert_eq!(s.wam.property("LoginHint").as_deref(), Some("alice@contoso.example"));
    assert!(s.wam.property("claims").is_none());
    assert_eq!(s.secrets.len(), 1);
}

#[tokio::test]
async fn single_provider_authorities_skip_the_picker() {
    for (tenant, provider, authority) in [
        ("organizations", work(), "common"),
        ("consumers", WamProvider::Consumers, "consumers"),
        ("contoso.example", WamProvider::Entra("contoso.example".into()), "contoso.example"),
    ] {
        let consumer = provider == WamProvider::Consumers;
        let mut s = setup(FakeWam::new(move || Ok(if consumer { personal_response() } else { work_response() })));
        s.key = key(tenant);
        s.interactive(None, None).await.unwrap();
        assert_eq!(s.wam.called("pick"), 0);
        assert_eq!(s.wam.requests.lock().unwrap()[0].0.provider, provider);
        let expected = format!("https://login.microsoftonline.com/{authority}/");
        assert_eq!(s.wam.property("authority"), Some(expected), "{tenant}");
    }
}

#[tokio::test]
async fn reauthentication_uses_the_known_account_without_picker() {
    let s = setup(FakeWam { known: vec![(work(), work_account())], ..FakeWam::new(|| Ok(work_response())) });
    s.interactive(Some("alice@contoso.example"), Some(WORK_HOME)).await.unwrap();
    assert_eq!(s.wam.called("pick"), 0);
    let (request, account) = s.wam.requests.lock().unwrap()[0].clone();
    assert_eq!(account.as_deref(), Some("wam-work"));
    assert!(!request.force_authentication);
    assert!(s.wam.property("prompt").is_none() && s.wam.property("LoginHint").is_none());
}

#[tokio::test]
async fn another_identity_after_reauthentication_is_not_remembered() {
    let s = setup(FakeWam::new(|| Ok(work_response())));
    let result = s.interactive(None, Some("someone.else")).await.unwrap();
    assert_eq!(result.home_account_id.as_deref(), Some(WORK_HOME));
    assert_eq!(s.secrets.len(), 0);
}

#[tokio::test]
async fn client_capabilities_are_declared_only_when_configured() {
    let mut s = setup(FakeWam { known: vec![(work(), work_account())], ..FakeWam::new(|| Ok(work_response())) });
    s.client = s.client.with_client_capabilities(strings(&["cp1"]));
    s.silent(WORK_HOME).await.unwrap();
    assert_eq!(s.wam.property("claims").as_deref(), Some(r#"{"access_token":{"xms_cc":{"values":["cp1"]}}}"#));
}

#[tokio::test]
async fn closing_the_picker_or_the_dialog_is_cancelled() {
    let s = setup(FakeWam::new(|| Ok(work_response())));
    assert_eq!(s.interactive(None, None).await.unwrap_err().kind, Cancelled);
    assert_eq!(s.wam.called("interactive"), 0);
    let s = setup(FakeWam { picked: Some(work()), ..FakeWam::new(|| Ok(response(WamStatus::UserCancel))) });
    assert_eq!(s.interactive(None, None).await.unwrap_err().kind, Cancelled);
}

#[tokio::test]
async fn broker_errors_are_mapped() {
    use WamStatus::*;
    let interaction = TokenFailureKind::InteractionRequired;
    for (status, code, message, expected) in [
        (UserInteractionRequired, 0, "", interaction),
        (UserInteractionRequired, 0, "AADSTS65001: no consent for alice", ConsentRequired),
        (UserInteractionRequired, 0, "AADSTS53003: blocked", PolicyBlocked),
        (UserInteractionRequired, 0, "AADSTS50173: revoked", Revoked),
        (ProviderError, 0xcaa2_0005, "", Network),
        (ProviderError, 0xcaa7_0004, "", Network),
        (ProviderError, 0xcaa8_2ee2, "", Network),
        (ProviderError, 0x8007_04c7, "", Cancelled),
        (ProviderError, 0xcaa1_0001, "AADSTS50011: redirect URI", NotConfigured),
        (ProviderError, 0xcaa1_0001, "", Unknown),
        (AccountProviderNotAvailable, 0, "", Unknown),
    ] {
        let answer = move || {
            let mut r = response(status);
            r.error_code = code;
            r.error_message = message.into();
            Ok(r)
        };
        let s = setup(FakeWam { known: vec![(work(), work_account())], ..FakeWam::new(answer) });
        let error = s.silent(WORK_HOME).await.unwrap_err();
        assert_eq!(error.kind, expected, "{status:?} 0x{code:08x} {message}");
        assert!(!error.message.contains("alice"));
    }
    let s = setup(FakeWam { known: vec![(work(), work_account())], ..FakeWam::new(|| Err(WamFailure::Os(-1))) });
    assert_eq!(s.silent(WORK_HOME).await.unwrap_err().kind, Unknown);
}

#[tokio::test]
async fn response_without_valid_expiry_counts_as_expired() {
    let answer = || {
        let mut r = work_response();
        r.properties.insert("TokenExpiresOn".into(), "0".into());
        Ok(r)
    };
    let s = setup(FakeWam { known: vec![(work(), work_account())], ..FakeWam::new(answer) });
    assert_eq!(s.silent(WORK_HOME).await.unwrap().expires_on_utc, now());
}

#[tokio::test]
async fn unavailable_secret_store_fails_the_sign_in() {
    let s = setup(FakeWam { picked: Some(work()), ..FakeWam::new(|| Ok(work_response())) });
    s.secrets.unavailable.store(true, SeqCst);
    assert!(s.interactive(None, None).await.unwrap_err().message.contains("never stored unprotected"));
}

#[tokio::test]
async fn removing_an_account_signs_it_out_and_forgets_its_id() {
    let wam = FakeWam { known: vec![(work(), work_account())], picked: Some(work()), ..FakeWam::new(|| Ok(work_response())) };
    let s = setup(wam);
    s.interactive(None, None).await.unwrap();
    assert_eq!(s.secrets.len(), 1);
    assert!(s.client.remove_account(&s.key, WORK_HOME, &CancellationToken::new()).await.unwrap());
    assert_eq!(s.wam.called("sign_out:wam-work"), 1);
    assert_eq!(s.secrets.len(), 0);
}

#[tokio::test]
async fn selector_uses_the_browser_only_when_the_broker_is_unsupported() {
    for supported in [true, false] {
        let s = setup(FakeWam { supported, picked: Some(work()), ..FakeWam::new(|| Err(WamFailure::Os(-1))) });
        let browser = FakeBrowser::new(|_| vec![]);
        browser.refuse.store(true, SeqCst);
        let options = BrowserFlowOptions::default();
        let fallback =
            MicrosoftBrowserClient::new(FakeHttp::new(), s.secrets.clone(), browser.clone(), options, FakeClock::new());
        let selector = MicrosoftClientSelector::new(Some(s.client), fallback.unwrap());
        let request = MicrosoftInteractiveRequest {
            scopes: strings(&[IMAP_SCOPE]),
            login_hint: None,
            home_account_id: None,
            parent_window: 42,
        };
        assert!(selector.acquire_interactive(&s.key, &request, &CancellationToken::new()).await.is_err());
        // A broker error is not turned into a browser sign-in.
        assert_eq!(browser.url().is_some(), !supported);
        assert_eq!(s.wam.called("interactive"), usize::from(supported));
    }
}
