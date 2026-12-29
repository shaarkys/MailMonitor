//! The browser client that replaces MSAL's system-browser flow and its token cache.
use super::*;
use crate::{
    BrowserFlowOptions,
    grant_store::{GrantKind, GrantStore},
    microsoft::{
        MicrosoftBrowserClient, MicrosoftClient, MicrosoftClientKey, MicrosoftClientSelector, MicrosoftError,
        MicrosoftInteractiveRequest, MicrosoftTokenResult, create_key, map_error,
    },
};
use TokenFailureKind::*;
use mailmonitor_core::CancellationToken;
use sha2::{Digest, Sha256};

const TENANT: &str = "aaaa0000-0000-0000-0000-00000000000a";
const HOME: &str = "bbbb0000-0000-0000-0000-00000000000b.aaaa0000-0000-0000-0000-00000000000a";
const EMAIL: &str = "alice.fixture@example.com";
const CODE: &str = "CANARY-auth-code-4f1d";
const ACCESS: &str = "CANARY-access-token-9a7c";
const REFRESH: &str = "CANARY-refresh-token-2b8e";

struct Harness {
    clock: Arc<FakeClock>,
    http: Arc<FakeHttp>,
    secrets: Arc<FakeSecrets>,
    browser: Arc<FakeBrowser>,
    client: MicrosoftBrowserClient,
    key: MicrosoftClientKey,
}

fn client_info(home: &str) -> String {
    let (uid, utid) = home.split_once('.').unwrap();
    URL_SAFE_NO_PAD.encode(serde_json::json!({"uid": uid, "utid": utid}).to_string())
}
fn answer(home: &str, refresh: &str, id_token: Option<String>) -> String {
    let mut body = serde_json::json!({
        "access_token": ACCESS, "expires_in": 3600, "token_type": "Bearer", "scope": IMAP_SCOPE,
        "refresh_token": refresh, "client_info": client_info(home),
    });
    if let Some(token) = id_token {
        body["id_token"] = token.into();
    }
    body.to_string()
}

impl Harness {
    fn new() -> Self {
        let (clock, http, secrets) = (FakeClock::new(), FakeHttp::new(), Arc::new(FakeSecrets::default()));
        let browser = FakeBrowser::new(|p| vec![step(callback(&[("code", CODE), ("state", &p["state"])]))]);
        let client = MicrosoftBrowserClient::new(
            http.clone(),
            secrets.clone(),
            browser.clone(),
            BrowserFlowOptions::default(),
            clock.clone(),
        );
        let key = create_key(&microsoft_registration()).unwrap();
        Self { clock, http, secrets, browser, client: client.unwrap(), key }
    }
    fn respond(&self, change: impl Fn(&mut serde_json::Value) + Send + 'static) {
        let browser = self.browser.clone();
        self.http.respond(move |_| {
            let mut claims = serde_json::json!({
                "iss": format!("https://login.microsoftonline.com/{TENANT}/v2.0"), "aud": MICROSOFT_CLIENT_ID, "tid": TENANT,
                "preferred_username": EMAIL, "iat": now().timestamp(), "exp": now().timestamp() + 3600,
                "nonce": browser.parameters()["nonce"],
            });
            change(&mut claims);
            json(200, &answer(HOME, REFRESH, Some(jwt(&claims))))
        });
    }
    async fn sign_in(&self, home: Option<&str>) -> Result<MicrosoftTokenResult, TokenError> {
        let request = MicrosoftInteractiveRequest {
            scopes: strings(&[IMAP_SCOPE]),
            login_hint: Some(EMAIL.into()),
            home_account_id: home.map(str::to_owned),
            parent_window: 0,
        };
        self.client.acquire_interactive(&self.key, &request, &CancellationToken::new()).await.map_err(|e| map_error(&e))
    }
    async fn silent(&self) -> Result<MicrosoftTokenResult, MicrosoftError> {
        self.client.acquire_silent(&self.key, &strings(&[IMAP_SCOPE]), HOME, &CancellationToken::new()).await
    }
    fn stored(&self) -> Option<String> {
        let reference = GrantStore::reference(GrantKind::MicrosoftRefreshToken, MICROSOFT_CLIENT_ID, HOME);
        self.secrets.items.lock().unwrap().get(reference.id()).map(|v| String::from_utf8(v.clone()).unwrap())
    }
}

#[tokio::test]
async fn sign_in_uses_pkce_the_localhost_redirect_and_the_secret_store() {
    let logs = Logs::capture();
    let h = Harness::new();
    h.respond(|_| {});
    let result = h.sign_in(None).await.unwrap();
    assert_eq!(result.home_account_id.as_deref(), Some(HOME));
    assert_eq!(result.username.as_deref(), Some(EMAIL));
    assert_eq!(result.access_token.as_str(), ACCESS);

    let (address, p) = (h.browser.url().unwrap(), h.browser.parameters());
    assert_eq!(address.host_str(), Some("login.microsoftonline.com"));
    assert_eq!(address.path(), "/common/oauth2/v2.0/authorize");
    for (name, value) in [
        ("response_type", "code"),
        ("response_mode", "query"),
        ("code_challenge_method", "S256"),
        ("prompt", "select_account"),
        ("client_info", "1"),
        ("login_hint", EMAIL),
        ("client_id", MICROSOFT_CLIENT_ID),
    ] {
        assert_eq!(p[name], value, "{name}");
    }
    assert_eq!(h.browser.scopes(), [IMAP_SCOPE, "openid", "profile", "offline_access"]);
    // Entra ignores the port only for the registered `http://localhost`.
    let redirect = url(&p["redirect_uri"]);
    assert_eq!((redirect.scheme(), redirect.host_str()), ("http", Some("localhost")));

    let requests = h.http.to("/common/oauth2/v2.0/token");
    assert_eq!(requests.len(), 1);
    let form = &requests[0].form;
    assert_eq!((form["code"].as_str(), form["redirect_uri"].as_str()), (CODE, p["redirect_uri"].as_str()));
    assert_eq!(p["code_challenge"], URL_SAFE_NO_PAD.encode(Sha256::digest(&form["code_verifier"])));
    assert!(!form.contains_key("client_secret"));
    assert_eq!(h.stored().as_deref(), Some(REFRESH));

    let text = logs.text();
    for secret in [CODE, ACCESS, REFRESH, EMAIL, HOME, &p["state"], &p["nonce"], &form["code_verifier"]] {
        assert!(!text.contains(secret));
    }
}

#[tokio::test]
async fn unverifiable_id_tokens_are_discarded() {
    type Change = fn(&mut serde_json::Value);
    let changes: [Change; 4] = [
        |c| c["nonce"] = "other".into(),
        |c| c["aud"] = "other".into(),
        |c| c["iss"] = "https://evil.example.net/v2.0".into(),
        |c| c["tid"] = serde_json::Value::Null,
    ];
    for change in changes {
        let h = Harness::new();
        h.respond(change);
        assert_eq!(h.sign_in(None).await.unwrap_err().kind, Unknown);
        assert_eq!(h.secrets.len(), 0);
    }
}

#[tokio::test]
async fn another_identity_is_returned_for_refusal_but_nothing_is_kept() {
    let h = Harness::new();
    h.respond(|_| {});
    let result = h.sign_in(Some("someone.else")).await.unwrap();
    assert_eq!(result.home_account_id.as_deref(), Some(HOME));
    assert_eq!(h.secrets.len(), 0);
    assert!(h.silent().await.is_err());
}

#[tokio::test]
async fn callback_errors_and_foreign_issuers_are_mapped_without_token_request() {
    let blocked = "AADSTS53003: blocked for alice.fixture@example.com";
    type Extra = &'static [(&'static str, &'static str)];
    let cases: [(Extra, TokenFailureKind); 4] = [
        (&[("error", "access_denied"), ("error_subcode", "cancel")], Cancelled),
        (&[("error", "access_denied")], ConsentRequired),
        (&[("error", "access_denied"), ("error_description", "AADSTS53003: blocked")], PolicyBlocked),
        (&[("code", CODE), ("iss", "https://evil.example.net/")], Unknown),
    ];
    for (extra, expected) in cases {
        let h = Harness::new();
        h.browser.script(move |p| {
            let mut pairs = vec![("state", p["state"].as_str())];
            pairs.extend(extra);
            vec![step(callback(&pairs))]
        });
        assert_eq!(h.sign_in(None).await.unwrap_err().kind, expected);
        assert_eq!(h.http.count(), 0);
    }
    let h = Harness::new();
    h.browser.script(move |p| {
        vec![step(callback(&[("error", "access_denied"), ("error_description", blocked), ("state", &p["state"])]))]
    });
    let error = h.sign_in(None).await.unwrap_err();
    assert!(error.message.contains("AADSTS53003") && !error.message.contains("alice"));
}

#[tokio::test]
async fn silent_refresh_uses_the_home_tenant_stores_rotation_and_caches() {
    let h = Harness::new();
    h.respond(|_| {});
    h.sign_in(None).await.unwrap();
    h.http.respond(|_| json(200, &answer(HOME, "CANARY-rotated", None)));
    h.silent().await.unwrap();
    assert_eq!(h.http.count(), 1); // Cached by the sign-in.
    h.clock.advance(TimeDelta::minutes(55));
    h.silent().await.unwrap();
    let refresh = h.http.to(&format!("/{TENANT}/oauth2/v2.0/token"));
    assert_eq!(refresh.len(), 1);
    assert_eq!(refresh[0].form["refresh_token"], REFRESH);
    assert_eq!(refresh[0].form["scope"], format!("{IMAP_SCOPE} openid profile offline_access"));
    assert_eq!(h.stored().as_deref(), Some("CANARY-rotated"));
}

#[tokio::test]
async fn silent_errors_are_classified() {
    for (status, body, expected) in [
        (400, r#"{"error":"invalid_grant","error_description":"AADSTS50076: MFA"}"#, InteractionRequired),
        (400, r#"{"error":"invalid_grant","error_description":"AADSTS50173: revoked"}"#, Revoked),
        (400, r#"{"error":"invalid_grant","suberror":"consent_required"}"#, ConsentRequired),
        (400, r#"{"error":"unauthorized_client","error_description":"AADSTS700016: x"}"#, NotConfigured),
        (503, "", Network),
        (302, "", Network),
    ] {
        let h = Harness::new();
        h.respond(|_| {});
        h.sign_in(None).await.unwrap();
        h.clock.advance(TimeDelta::hours(1));
        h.http.respond(move |_| json(status, body));
        assert_eq!(map_error(&h.silent().await.unwrap_err()).kind, expected, "{status} {body}");
    }
}

#[tokio::test]
async fn storage_failure_fails_closed() {
    let h = Harness::new();
    h.respond(|_| {});
    h.secrets.unavailable.store(true, SeqCst);
    let error = h.sign_in(None).await.unwrap_err();
    assert_eq!(error.kind, Unknown);
    assert!(error.message.contains("never stored unprotected") && !error.message.contains(MICROSOFT_CLIENT_ID));
    h.secrets.unavailable.store(false, SeqCst);
    assert_eq!(h.secrets.len(), 0);
    assert_eq!(map_error(&h.silent().await.unwrap_err()).kind, InteractionRequired);
}

#[tokio::test]
async fn without_broker_the_selector_uses_the_browser_logs_it_and_removes_accounts() {
    let logs = Logs::capture();
    let h = Harness::new();
    h.respond(|_| {});
    let (http, secrets, key) = (h.http.clone(), h.secrets.clone(), h.key.clone());
    let selector = MicrosoftClientSelector::new(None, h.client);
    let request =
        MicrosoftInteractiveRequest { scopes: strings(&[IMAP_SCOPE]), login_hint: None, home_account_id: None, parent_window: 0 };
    let cancel = CancellationToken::new();
    selector.acquire_interactive(&key, &request, &cancel).await.unwrap();
    assert_eq!((http.count(), secrets.len()), (1, 1));
    assert!(logs.text().contains("uses the system browser"));
    assert!(selector.remove_account(&key, HOME, &cancel).await.unwrap());
    assert!(!selector.remove_account(&key, HOME, &cancel).await.unwrap());
    assert_eq!(secrets.len(), 0);
    assert!(selector.acquire_silent(&key, &request.scopes, HOME, &cancel).await.is_err());
}
