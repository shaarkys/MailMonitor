//! Authority rules, error mapping and account binding above the broker or browser.
use super::*;
use crate::{
    OAuthProviderClient, OAuthTokenRequest, OAuthTokenService, ProviderSignInRequest,
    microsoft::{
        MicrosoftClient, MicrosoftClientKey, MicrosoftError, MicrosoftInteractiveRequest, MicrosoftOAuthClient,
        MicrosoftTokenResult, create_key, resolve_authority,
    },
};
use TokenFailureKind::*;
use mailmonitor_core::CancellationToken;
use std::time::Duration;

fn token_result(home: &str, scopes: &[String]) -> MicrosoftTokenResult {
    MicrosoftTokenResult {
        access_token: Zeroizing::new("msal-token".into()),
        expires_on_utc: now() + TimeDelta::hours(1),
        scopes: scopes.to_vec(),
        home_account_id: Some(home.into()),
        username: Some("user@example.invalid".into()),
    }
}

/// Scopes, login hint, home account ID.
type InteractiveCall = (Vec<String>, Option<String>, Option<String>);

/// Scriptable stand-in for the broker.
#[derive(Default)]
struct FakeClient {
    keys: Mutex<Vec<MicrosoftClientKey>>,
    silent: Mutex<Vec<(Vec<String>, String)>>,
    interactive: Mutex<Vec<InteractiveCall>>,
    removed: Mutex<Vec<String>>,
    error: Option<MicrosoftError>,
    /// Returned instead of the requested identity.
    identity: Option<&'static str>,
    cancel_during_silent: Option<CancellationToken>,
    hang: bool,
}
#[async_trait]
impl MicrosoftClient for FakeClient {
    async fn acquire_silent(
        &self,
        key: &MicrosoftClientKey,
        scopes: &[String],
        home: &str,
        _: &CancellationToken,
    ) -> Result<MicrosoftTokenResult, MicrosoftError> {
        self.keys.lock().unwrap().push(key.clone());
        self.silent.lock().unwrap().push((scopes.to_vec(), home.into()));
        if let Some(cancel) = &self.cancel_during_silent {
            cancel.cancel();
        }
        self.error.clone().map_or_else(|| Ok(token_result(self.identity.unwrap_or(home), scopes)), Err)
    }
    async fn acquire_interactive(
        &self,
        _: &MicrosoftClientKey,
        r: &MicrosoftInteractiveRequest,
        _: &CancellationToken,
    ) -> Result<MicrosoftTokenResult, MicrosoftError> {
        self.interactive.lock().unwrap().push((r.scopes.clone(), r.login_hint.clone(), r.home_account_id.clone()));
        if self.hang {
            std::future::pending::<()>().await;
        }
        self.error.clone().map_or_else(|| Ok(token_result(self.identity.unwrap_or("oid-1.tid-1"), &r.scopes)), Err)
    }
    async fn remove_account(&self, _: &MicrosoftClientKey, home: &str, _: &CancellationToken) -> Result<bool, MicrosoftError> {
        self.removed.lock().unwrap().push(home.into());
        Ok(true)
    }
}

fn client(fake: FakeClient) -> (Arc<FakeClient>, MicrosoftOAuthClient) {
    let fake = Arc::new(fake);
    (fake.clone(), MicrosoftOAuthClient::new(fake, Duration::from_secs(300)))
}
async fn silent(
    client: &MicrosoftOAuthClient,
    home: Option<&str>,
    cancel: &CancellationToken,
) -> Result<AccessToken, TokenError> {
    let registration = microsoft_registration();
    let resource = registration.find_resource(MailProtocol::Imap).unwrap().clone();
    let request = OAuthTokenRequest { account_id: AccountId::new_random(), resource, access_mode: AccessMode::ReadOnly };
    client.get_token_silent(&registration, &bound("microsoft", home), &request, cancel).await
}
async fn sign_in(client: &MicrosoftOAuthClient, expected: Option<&str>) -> Result<OAuthSignInResult, TokenError> {
    let registration = microsoft_registration();
    let request = ProviderSignInRequest {
        resource: registration.find_resource(MailProtocol::Imap).unwrap().clone(),
        access_mode: AccessMode::ReadOnly,
        login_hint: Some("user@example.invalid".into()),
        parent_window: 0,
        expected_provider_account_id: expected.map(str::to_owned),
    };
    client.sign_in_interactive(&registration, &request, &CancellationToken::new()).await
}
fn ui(code: &str, text: &str) -> MicrosoftError {
    MicrosoftError::UiRequired { code: code.into(), description: text.into(), correlation_id: None }
}
fn service(code: &str, text: &str, status: u16) -> MicrosoftError {
    MicrosoftError::Service { code: code.into(), status, description: text.into(), correlation_id: None }
}
fn local(code: &str) -> MicrosoftError {
    MicrosoftError::Client { code: code.into() }
}

#[test]
fn resolves_the_effective_authority() {
    use OAuthAccountTypes as T;
    for (authority, types, tenant, expected) in [
        ("common", T::BOTH, None, "common"),
        ("common/", T::PERSONAL, None, "consumers"),
        ("common", T::WORK_OR_SCHOOL, None, "organizations"),
        ("common", T::BOTH, Some("contoso.example"), "contoso.example"),
        ("AAAA0000-0000-0000-0000-000000000000", T::BOTH, None, "aaaa0000-0000-0000-0000-000000000000"),
    ] {
        let registration = OAuthProviderRegistration {
            authority: Some(format!("https://login.microsoftonline.com/{authority}")),
            account_types: types,
            tenant: tenant.map(str::to_owned),
            ..microsoft_registration()
        };
        let expected = format!("https://login.microsoftonline.com/{expected}/");
        assert_eq!(resolve_authority(&registration).unwrap().as_str(), expected);
    }
}

#[test]
fn rejects_authorities_outside_the_entra_global_cloud() {
    for authority in [
        "https://login.example.net/common",
        "http://login.microsoftonline.com/common",
        "https://login.microsoftonline.com:8443/common",
        "https://login.microsoftonline.com/common/v2.0",
        "https://login.microsoftonline.com/",
        "https://user@login.microsoftonline.com/common",
        "https://login.microsoftonline.com/common?x=1",
        "https://login.microsoftonline.com/a%20b",
        "not a uri",
    ] {
        let registration = OAuthProviderRegistration { authority: Some(authority.into()), ..microsoft_registration() };
        assert_eq!(resolve_authority(&registration).unwrap_err().kind, NotConfigured, "{authority}");
    }
}

#[test]
fn missing_client_id_is_not_configured() {
    let registration = OAuthProviderRegistration { client_id: None, ..microsoft_registration() };
    assert_eq!(create_key(&registration).unwrap_err().kind, NotConfigured);
}

#[test]
fn handles_only_msal_registrations() {
    let (_, client) = client(FakeClient::default());
    assert!(client.can_handle(&microsoft_registration()));
    assert!(!client.can_handle(&pkce_registration("example-mail")));
}

#[tokio::test]
async fn silent_acquisition_uses_home_account_id_and_registry_scopes() {
    let (fake, client) = client(FakeClient::default());
    let token = silent(&client, Some("oid-1.tid-1"), &CancellationToken::new()).await.unwrap();
    assert_eq!(*fake.silent.lock().unwrap(), [(strings(&[IMAP_SCOPE]), "oid-1.tid-1".to_owned())]);
    assert_eq!((token.resource_id.as_str(), token.value.as_str()), ("outlook-imap", "msal-token"));
    assert!(!format!("{token:?}").contains("msal-token"));
    let keys = fake.keys.lock().unwrap();
    assert_eq!(keys.len(), 1);
    assert_eq!(keys[0].client_id, MICROSOFT_CLIENT_ID);
    assert_eq!(keys[0].authority().as_str(), "https://login.microsoftonline.com/common/");
}

#[tokio::test]
async fn silent_token_for_a_different_account_is_discarded() {
    let (_, client) = client(FakeClient { identity: Some("someone-else"), ..Default::default() });
    let error = silent(&client, Some("oid-1.tid-1"), &CancellationToken::new()).await.unwrap_err();
    assert_eq!(error.kind, InteractionRequired);
}

#[tokio::test]
async fn errors_are_mapped_to_token_failure_kinds() {
    for (error, expected) in [
        (ui("user_null", "No account."), InteractionRequired),
        (ui("invalid_grant", "AADSTS700082: The refresh token has expired due to inactivity."), InteractionRequired),
        (ui("invalid_grant", "AADSTS50173: The provided grant has expired due to it being revoked."), Revoked),
        (ui("invalid_grant", "The grant is invalid."), Revoked),
        (ui("invalid_grant", "AADSTS65001: The user or administrator has not consented."), ConsentRequired),
        (ui("invalid_grant", "AADSTS53003: Access has been blocked by Conditional Access policies."), PolicyBlocked),
        (ui("invalid_grant", "AADSTS50076: Due to a configuration change you must use MFA."), InteractionRequired),
        (service("access_denied", "AADSTS53003: Blocked by Conditional Access.", 0), PolicyBlocked),
        (service("invalid_request", "AADSTS90094: Admin consent required.", 0), ConsentRequired),
        (service("unauthorized_client", "AADSTS700016: Application not found in the directory.", 0), NotConfigured),
        (service("invalid_request", "AADSTS50011: The redirect URI does not match.", 0), NotConfigured),
        (service("invalid_client", "AADSTS7000218: client_assertion or client_secret required.", 0), NotConfigured),
        (service("invalid_grant", "AADSTS50057: The user account is disabled.", 0), PolicyBlocked),
        (service("invalid_grant", "Bad grant.", 0), Revoked),
        (service("temporarily_unavailable", "Try again later.", 503), Network),
        (service("request_throttled", "Slow down.", 429), Network),
        (service("something_else", "Unexpected.", 400), Unknown),
        (local("authentication_canceled"), Cancelled),
        (local("request_timeout"), Network),
        (local("unknown_error"), Unknown),
        (MicrosoftError::Network, Network),
    ] {
        let name = error.to_string();
        let (_, client) = client(FakeClient { error: Some(error), ..Default::default() });
        let result = silent(&client, Some("oid-1.tid-1"), &CancellationToken::new()).await;
        assert_eq!(result.unwrap_err().kind, expected, "{name}");
    }
}

#[tokio::test]
async fn error_messages_and_logs_contain_the_aadsts_code_but_no_user_data() {
    let logs = Logs::capture();
    let error = MicrosoftError::UiRequired {
        code: "invalid_grant".into(),
        description: "AADSTS50173: The grant for user alice@contoso.example was revoked.".into(),
        correlation_id: Some("0A0A0A0A-1111-2222-3333-444444444444".into()),
    };
    assert!(!format!("{error:?}").contains("alice"));
    let (_, client) = client(FakeClient { error: Some(error), ..Default::default() });
    let error = silent(&client, Some("oid-1.tid-1"), &CancellationToken::new()).await.unwrap_err();
    assert!(error.message.contains("AADSTS50173"));
    assert!(error.message.contains("Correlation ID: 0a0a0a0a-1111-2222-3333-444444444444."));
    assert!(!error.message.contains("alice"));
    let text = logs.text();
    assert!(text.contains("AADSTS50173"));
    assert!(!text.contains("alice") && !text.contains("oid-1"));
}

#[tokio::test]
async fn caller_cancellation_of_silent_acquisition_propagates() {
    let cancel = CancellationToken::new();
    let (_, client) = client(FakeClient { cancel_during_silent: Some(cancel.clone()), ..Default::default() });
    assert_eq!(silent(&client, Some("oid-1.tid-1"), &cancel).await.unwrap_err().kind, Cancelled);
}

#[tokio::test]
async fn storage_failure_is_reported_unchanged() {
    let message = "Secure storage for Microsoft sign-in tokens is unavailable.";
    let error = Some(TokenError::new(Unknown, message).into());
    let (_, client) = client(FakeClient { error, ..Default::default() });
    let error = silent(&client, Some("oid-1.tid-1"), &CancellationToken::new()).await.unwrap_err();
    assert_eq!((error.kind, error.message.as_str()), (Unknown, message));
}

#[tokio::test]
async fn interactive_sign_in_returns_the_home_account_identity() {
    let (fake, client) = client(FakeClient { identity: Some("oid-9.tid-9"), ..Default::default() });
    let result = sign_in(&client, None).await.unwrap();
    let expected = (strings(&[IMAP_SCOPE]), Some("user@example.invalid".to_owned()), None);
    assert_eq!(*fake.interactive.lock().unwrap(), [expected]);
    assert_eq!(result.provider_account_id, "oid-9.tid-9");
    assert_eq!(result.email_address, "user@example.invalid");
    assert_eq!(result.granted_scopes, [IMAP_SCOPE]);
}

#[tokio::test]
async fn interactive_reauthentication_rejects_another_account() {
    let (fake, client) = client(FakeClient { identity: Some("someone-else"), ..Default::default() });
    assert_eq!(sign_in(&client, Some("oid-1.tid-1")).await.unwrap_err().kind, InteractionRequired);
    assert_eq!(fake.interactive.lock().unwrap()[0].2.as_deref(), Some("oid-1.tid-1"));
    assert!(fake.removed.lock().unwrap().is_empty());
}

#[tokio::test(start_paused = true)]
async fn interactive_sign_in_times_out_as_cancelled() {
    let (_, client) = client(FakeClient { hang: true, ..Default::default() });
    let error = sign_in(&client, None).await.unwrap_err();
    assert_eq!(error.kind, Cancelled);
    assert!(error.message.contains("not completed in time"));
}

#[tokio::test]
async fn user_cancel_in_the_broker_or_browser_is_cancelled() {
    let error = Some(local("authentication_canceled"));
    let (_, client) = client(FakeClient { error, ..Default::default() });
    assert_eq!(sign_in(&client, None).await.unwrap_err().kind, Cancelled);
}

#[tokio::test]
async fn sign_out_removes_the_cached_account() {
    let (fake, client) = client(FakeClient::default());
    let registration = microsoft_registration();
    for home in [Some("oid-1.tid-1"), None] {
        client.sign_out(&registration, &bound("microsoft", home), &CancellationToken::new()).await.unwrap();
    }
    assert_eq!(*fake.removed.lock().unwrap(), ["oid-1.tid-1"]);
}

#[tokio::test]
async fn each_account_uses_its_own_home_account_id() {
    let (fake, client) = client(FakeClient::default());
    for home in ["a.t", "b.t"] {
        silent(&client, Some(home), &CancellationToken::new()).await.unwrap();
    }
    let homes: Vec<String> = fake.silent.lock().unwrap().iter().map(|c| c.1.clone()).collect();
    assert_eq!(homes, ["a.t", "b.t"]);
}

#[tokio::test]
async fn advanced_registration_with_own_client_id_works_end_to_end() {
    const OWN_CLIENT_ID: &str = "00000000-1111-2222-3333-444444444444";
    let custom = OAuthProviderRegistration {
        id: "my-entra-app".into(),
        client_id: Some(OWN_CLIENT_ID.into()),
        is_built_in: false,
        ..microsoft_registration()
    };
    let (fake, client) = client(FakeClient::default());
    let registry = FakeRegistry::new(vec![microsoft_registration(), custom]);
    let service = OAuthTokenService::new(registry, vec![Arc::new(client)], FakeClock::new());
    let mut account = account(MailProtocol::Pop3, "my-entra-app", Some("oid-1.tid-1"));
    account.authentication.oauth.as_mut().unwrap().mode = OAuthConfigurationMode::Advanced;
    let token = service.get_token_silent(&account, &CancellationToken::new()).await.unwrap();
    assert_eq!(token.resource_id, "outlook-pop");
    assert_eq!(fake.keys.lock().unwrap()[0].client_id, OWN_CLIENT_ID);
    assert_eq!(fake.silent.lock().unwrap()[0].0, [POP_SCOPE]);
}
