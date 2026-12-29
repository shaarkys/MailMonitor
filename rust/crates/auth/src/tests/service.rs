use super::*;
use crate::{OAuthProviderClient, OAuthTokenRequest, OAuthTokenService, ProviderSignInRequest};
use TokenFailureKind::*;
use mailmonitor_core::CancellationToken;
use std::sync::atomic::AtomicUsize;
use tokio::sync::Semaphore;

type OnSilent = Box<dyn Fn(&OAuthTokenRequest) -> AccessToken + Send + Sync>;

/// Records calls and concurrency. With a gate, each silent call waits for one permit.
struct FakeProvider {
    kind: OAuthClientKind,
    silent: Mutex<Vec<OAuthTokenRequest>>,
    sign_ins: Mutex<Vec<ProviderSignInRequest>>,
    sign_outs: Mutex<Vec<OAuthAccountSettings>>,
    active: AtomicUsize,
    max_active: AtomicUsize,
    gate: Option<Semaphore>,
    on_silent: Option<OnSilent>,
    identity: &'static str,
}
impl FakeProvider {
    fn new(kind: OAuthClientKind) -> Self {
        Self {
            kind,
            silent: Default::default(),
            sign_ins: Default::default(),
            sign_outs: Default::default(),
            active: Default::default(),
            max_active: Default::default(),
            gate: None,
            on_silent: None,
            identity: "oid-1.tid-1",
        }
    }
    fn silent_count(&self) -> usize {
        self.silent.lock().unwrap().len()
    }
}
fn token(resource: &str, scopes: &[String]) -> AccessToken {
    AccessToken {
        value: "token-value".into(),
        expires_on_utc: now() + TimeDelta::hours(1),
        resource_id: resource.into(),
        granted_scopes: scopes.to_vec(),
    }
}
#[async_trait]
impl OAuthProviderClient for FakeProvider {
    fn can_handle(&self, registration: &OAuthProviderRegistration) -> bool {
        registration.client_kind == self.kind
    }
    async fn get_token_silent(
        &self,
        _: &OAuthProviderRegistration,
        _: &OAuthAccountSettings,
        request: &OAuthTokenRequest,
        _: &CancellationToken,
    ) -> Result<AccessToken, TokenError> {
        self.silent.lock().unwrap().push(request.clone());
        self.max_active.fetch_max(self.active.fetch_add(1, SeqCst) + 1, SeqCst);
        if let Some(gate) = &self.gate {
            gate.acquire().await.unwrap().forget();
        }
        self.active.fetch_sub(1, SeqCst);
        Ok(self.on_silent.as_ref().map_or_else(|| token(&request.resource.id, request.scopes()), |f| f(request)))
    }
    async fn sign_in_interactive(
        &self,
        _: &OAuthProviderRegistration,
        request: &ProviderSignInRequest,
        _: &CancellationToken,
    ) -> Result<OAuthSignInResult, TokenError> {
        self.sign_ins.lock().unwrap().push(request.clone());
        self.max_active.fetch_max(self.active.fetch_add(1, SeqCst) + 1, SeqCst);
        tokio::task::yield_now().await;
        self.active.fetch_sub(1, SeqCst);
        Ok(OAuthSignInResult {
            provider_account_id: self.identity.into(),
            email_address: "user@example.invalid".into(),
            granted_scopes: request.scopes().to_vec(),
        })
    }
    async fn sign_out(
        &self,
        _: &OAuthProviderRegistration,
        account: &OAuthAccountSettings,
        _: &CancellationToken,
    ) -> Result<(), TokenError> {
        self.sign_outs.lock().unwrap().push(account.clone());
        Ok(())
    }
}

struct Setup {
    service: Arc<OAuthTokenService>,
    microsoft: Arc<FakeProvider>,
    pkce: Arc<FakeProvider>,
}
fn setup_with(registrations: Vec<OAuthProviderRegistration>, configure: impl FnOnce(&mut FakeProvider)) -> Setup {
    let mut microsoft = FakeProvider::new(OAuthClientKind::Msal);
    configure(&mut microsoft);
    let (microsoft, pkce) = (Arc::new(microsoft), Arc::new(FakeProvider::new(OAuthClientKind::NativeAppPkce)));
    let clients: Vec<Arc<dyn OAuthProviderClient>> = vec![pkce.clone(), microsoft.clone()];
    let service = Arc::new(OAuthTokenService::new(FakeRegistry::new(registrations), clients, FakeClock::new()));
    Setup { service, microsoft, pkce }
}
fn setup() -> Setup {
    setup_with(vec![microsoft_registration(), pkce_registration("example-mail")], |_| {})
}
fn outlook(protocol: MailProtocol) -> AccountSettings {
    account(protocol, "microsoft", Some("oid-1.tid-1"))
}
async fn silent(service: &OAuthTokenService, account: &AccountSettings) -> Result<AccessToken, TokenError> {
    service.get_token_silent(account, &CancellationToken::new()).await
}
fn sign_in_request(protocol: MailProtocol) -> OAuthSignInRequest {
    OAuthSignInRequest {
        registration_id: "microsoft".into(),
        protocol,
        access_mode: AccessMode::ReadOnly,
        login_hint: None,
        parent_window: 0,
        expected_provider_account_id: None,
    }
}

#[tokio::test]
async fn dispatches_to_the_client_that_handles_the_registration() {
    let s = setup();
    assert_eq!(silent(&s.service, &outlook(MailProtocol::Imap)).await.unwrap().resource_id, "outlook-imap");
    let example = account(MailProtocol::Imap, "example-mail", Some("oid-1.tid-1"));
    assert_eq!(silent(&s.service, &example).await.unwrap().resource_id, "example-imap");
    assert_eq!((s.microsoft.silent_count(), s.pkce.silent_count()), (1, 1));
}

#[tokio::test]
async fn selects_the_resource_by_protocol_and_scopes_exactly_from_the_registry() {
    use {AccessMode::*, MailProtocol::*};
    for (protocol, mode, resource, scope) in [
        (Imap, ReadOnly, "outlook-imap", IMAP_SCOPE),
        (Pop3, Manage, "outlook-pop", POP_SCOPE),
        (MicrosoftGraph, ReadOnly, "graph", "https://graph.microsoft.com/Mail.Read"),
        (MicrosoftGraph, Manage, "graph", "https://graph.microsoft.com/Mail.ReadWrite"),
    ] {
        let s = setup();
        silent(&s.service, &AccountSettings { access_mode: mode, ..outlook(protocol) }).await.unwrap();
        let requests = s.microsoft.silent.lock().unwrap();
        assert_eq!(requests.len(), 1);
        assert_eq!(requests[0].resource.id, resource);
        assert_eq!(requests[0].scopes(), [scope]);
    }
}

#[tokio::test]
async fn registration_without_client_id_is_not_configured_and_names_both_fixes() {
    let s = setup_with(vec![OAuthProviderRegistration { client_id: None, ..microsoft_registration() }], |_| {});
    let error = silent(&s.service, &outlook(MailProtocol::Imap)).await.unwrap_err();
    assert_eq!(error.kind, NotConfigured);
    for text in ["release build", "Advanced mode", "developer-setup.md"] {
        assert!(error.message.contains(text), "{text}");
    }
    let sign_in = s.service.sign_in_interactive(&sign_in_request(MailProtocol::Imap), &CancellationToken::new()).await;
    assert_eq!(sign_in.unwrap_err().kind, NotConfigured);
    assert_eq!(s.microsoft.silent_count() + s.microsoft.sign_ins.lock().unwrap().len(), 0);
}

#[tokio::test]
async fn unknown_registration_missing_resource_and_missing_client_are_not_configured() {
    let pkce = Arc::new(FakeProvider::new(OAuthClientKind::NativeAppPkce));
    let other = OAuthProviderRegistration { client_kind: OAuthClientKind::Msal, ..pkce_registration("other") };
    let registry = FakeRegistry::new(vec![pkce_registration("example-mail"), other]);
    let service = OAuthTokenService::new(registry, vec![pkce.clone()], FakeClock::new());
    let mut password = outlook(MailProtocol::Imap);
    password.authentication.kind = AuthenticationKind::Password;
    for (case, account) in [
        ("unknown", account(MailProtocol::Imap, "nope", Some("x"))),
        ("no resource", account(MailProtocol::Pop3, "example-mail", Some("x"))),
        ("no client", account(MailProtocol::Imap, "other", Some("x"))),
        ("not OAuth", password),
    ] {
        assert_eq!(silent(&service, &account).await.unwrap_err().kind, NotConfigured, "{case}");
    }
    assert_eq!(pkce.silent_count(), 0);
}

#[tokio::test]
async fn account_that_never_signed_in_requires_interaction() {
    let s = setup();
    let error = silent(&s.service, &account(MailProtocol::Imap, "microsoft", None)).await.unwrap_err();
    assert_eq!(error.kind, InteractionRequired);
    assert_eq!(s.microsoft.silent_count(), 0);
}

#[tokio::test]
async fn token_for_another_resource_is_rejected() {
    let s = setup_with(vec![microsoft_registration()], |c| c.on_silent = Some(Box::new(|_| token("graph", &[]))));
    let error = silent(&s.service, &outlook(MailProtocol::Imap)).await.unwrap_err();
    assert_eq!(error.kind, Unknown);
    assert!(error.message.contains("different resource"));
}

#[tokio::test]
async fn expired_token_is_rejected() {
    let s = setup_with(vec![microsoft_registration()], |c| {
        c.on_silent =
            Some(Box::new(|r| AccessToken { expires_on_utc: now() - TimeDelta::seconds(1), ..token(&r.resource.id, &[]) }));
    });
    assert_eq!(silent(&s.service, &outlook(MailProtocol::Imap)).await.unwrap_err().kind, Unknown);
}

#[tokio::test]
async fn scope_sets_broader_than_needed_are_refused_before_any_request() {
    for scope in [
        "https://graph.microsoft.com/Mail.Send",
        "https://outlook.office.com/SMTP.Send",
        "https://graph.microsoft.com/.default",
        "offline_access",
    ] {
        let resources = vec![resource("outlook-imap", MailProtocol::Imap, "outlook.office365.com", scope, scope)];
        let s = setup_with(vec![OAuthProviderRegistration { resources, ..microsoft_registration() }], |_| {});
        assert_eq!(silent(&s.service, &outlook(MailProtocol::Imap)).await.unwrap_err().kind, NotConfigured, "{scope}");
        assert_eq!(s.microsoft.silent_count(), 0);
    }
}

async fn settle() {
    for _ in 0..20 {
        tokio::task::yield_now().await;
    }
}

#[tokio::test]
async fn refreshes_are_serialized_per_account_but_not_across_accounts() {
    let s = setup_with(vec![microsoft_registration()], |c| c.gate = Some(Semaphore::new(0)));
    let (a, b) = (outlook(MailProtocol::Imap), outlook(MailProtocol::Imap));
    let start = |account: &AccountSettings| {
        let (service, account) = (s.service.clone(), account.clone());
        tokio::spawn(async move { silent(&service, &account).await })
    };
    let tasks = [start(&a), start(&a), start(&b)];
    // A's second call must wait for the first; B runs in parallel with A's first.
    settle().await;
    assert_eq!(s.microsoft.silent_count(), 2);
    assert!(!tasks[1].is_finished());
    s.microsoft.gate.as_ref().unwrap().add_permits(3);
    for task in tasks {
        task.await.unwrap().unwrap();
    }
    assert_eq!(s.microsoft.silent_count(), 3);
    assert_eq!(s.microsoft.max_active.load(SeqCst), 2);
}

#[tokio::test]
async fn waiting_for_the_account_gate_can_be_cancelled() {
    let s = setup_with(vec![microsoft_registration()], |c| c.gate = Some(Semaphore::new(0)));
    let account = outlook(MailProtocol::Imap);
    let (service, first) = (s.service.clone(), account.clone());
    let running = tokio::spawn(async move { silent(&service, &first).await });
    settle().await;
    let cancel = CancellationToken::new();
    let (waiting, ()) = tokio::join!(s.service.get_token_silent(&account, &cancel), async {
        settle().await;
        cancel.cancel();
    });
    assert_eq!(waiting.unwrap_err().kind, Cancelled);
    s.microsoft.gate.as_ref().unwrap().add_permits(1);
    running.await.unwrap().unwrap();
    assert_eq!(s.microsoft.silent_count(), 1);
}

#[tokio::test]
async fn interactive_sign_in_passes_hint_handle_scopes_and_expected_identity() {
    let s = setup();
    let request = OAuthSignInRequest {
        login_hint: Some("  user@example.invalid ".into()),
        parent_window: 42,
        expected_provider_account_id: Some("oid-1.tid-1".into()),
        ..sign_in_request(MailProtocol::Pop3)
    };
    let result = s.service.sign_in_interactive(&request, &CancellationToken::new()).await.unwrap();
    let sent = s.microsoft.sign_ins.lock().unwrap();
    assert_eq!(sent.len(), 1);
    assert_eq!(sent[0].resource.id, "outlook-pop");
    assert_eq!(sent[0].scopes(), [POP_SCOPE]);
    assert_eq!(sent[0].login_hint.as_deref(), Some("user@example.invalid"));
    assert_eq!(sent[0].parent_window, 42);
    assert_eq!(sent[0].expected_provider_account_id.as_deref(), Some("oid-1.tid-1"));
    assert_eq!(result.provider_account_id, "oid-1.tid-1");
}

#[tokio::test]
async fn only_one_interactive_sign_in_runs_at_a_time() {
    let s = setup();
    let request = sign_in_request(MailProtocol::Imap);
    let cancel = CancellationToken::new();
    let (first, second) =
        tokio::join!(s.service.sign_in_interactive(&request, &cancel), s.service.sign_in_interactive(&request, &cancel));
    assert!(first.is_ok() && second.is_ok());
    assert_eq!(s.microsoft.max_active.load(SeqCst), 1);
}

#[tokio::test]
async fn interactive_result_for_another_identity_is_rejected() {
    let s = setup_with(vec![microsoft_registration()], |c| c.identity = "someone-else");
    let request =
        OAuthSignInRequest { expected_provider_account_id: Some("oid-1.tid-1".into()), ..sign_in_request(MailProtocol::Imap) };
    let error = s.service.sign_in_interactive(&request, &CancellationToken::new()).await.unwrap_err();
    assert_eq!(error.kind, InteractionRequired);
}

#[tokio::test]
async fn sign_out_dispatches_to_the_client_and_skips_accounts_that_never_signed_in() {
    let s = setup();
    let cancel = CancellationToken::new();
    let mut password = outlook(MailProtocol::Imap);
    password.authentication = AuthenticationSettings { kind: AuthenticationKind::Password, ..Default::default() };
    for account in [outlook(MailProtocol::Imap), account(MailProtocol::Imap, "microsoft", None), password] {
        s.service.sign_out(&account, &cancel).await.unwrap();
    }
    let signed_out = s.microsoft.sign_outs.lock().unwrap();
    assert_eq!(signed_out.len(), 1);
    assert_eq!(signed_out[0].provider_account_id.as_deref(), Some("oid-1.tid-1"));
}

#[tokio::test]
async fn sign_out_with_a_removed_registration_reports_not_configured() {
    let s = setup_with(vec![], |_| {});
    let error = s.service.sign_out(&outlook(MailProtocol::Imap), &CancellationToken::new()).await.unwrap_err();
    assert_eq!(error.kind, NotConfigured);
}
