use crate::{
    browser::{self, BrowserFlowError, BrowserLauncher},
    cancelled,
    google_consent::GoogleBroadScopeConsent,
    grant_store::{GrantKind, GrantStore},
    http::HttpTransport,
    id_token,
    loopback::RedirectStyle,
    options::BrowserFlowOptions,
    provider::{OAuthProviderClient, OAuthTokenRequest, ProviderSignInRequest},
    token_endpoint::{EndpointError, OAuthClient, TokenEndpoint, oauth_client, sanitize_error_code},
};
use async_trait::async_trait;
use chrono::TimeDelta;
use mailmonitor_core::{
    CancellationToken,
    accounts::{OAuthAccountSettings, OAuthConfigurationMode},
    authentication::{
        AccessToken, OAuthClientKind, OAuthProviderRegistration, OAuthResource, OAuthSignInResult, TokenError, TokenFailureKind,
    },
    clock::Clock,
    secrets::SecretStore,
};
use oauth2::{CsrfToken, PkceCodeChallenge, RedirectUrl, Scope};
use std::{
    borrow::Cow,
    collections::HashMap,
    sync::{Arc, Mutex, PoisonError},
};
use tracing::{debug, error, info, warn};
use url::Url;
use zeroize::Zeroize;

/// ID token issuer and RFC 9207 `iss`.
pub(crate) const ISSUER: &str = "https://accounts.google.com";
const AUTHORIZATION_HOST: &str = "accounts.google.com";
const TOKEN_HOST: &str = "oauth2.googleapis.com";
const IDENTITY_SCOPES: [&str; 2] = ["openid", "email"];

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum GoogleSignOutOutcome {
    Revoked,
    /// Never signed in or already removed.
    NoStoredGrant,
    /// The local token is deleted, but the grant may stay listed in the user's Google account.
    RevocationFailed,
}

/// In-memory access tokens, wiped when removed or replaced.
#[derive(Default)]
pub(crate) struct TokenCache(Mutex<HashMap<String, CachedToken>>);
struct CachedToken(AccessToken);
impl Drop for CachedToken {
    fn drop(&mut self) {
        self.0.value.zeroize();
    }
}
impl TokenCache {
    pub fn key(scope: &str, identity: &str, resource: &str, scopes: &[String]) -> String {
        let mut scopes: Vec<&str> = scopes.iter().map(String::as_str).collect();
        scopes.sort_unstable();
        format!("{}\n{identity}\n{resource}\n{}", scope.to_lowercase(), scopes.join(" "))
    }
    pub fn get(&self, key: &str) -> Option<AccessToken> {
        self.0.lock().unwrap_or_else(PoisonError::into_inner).get(key).map(|t| t.0.clone())
    }
    pub fn put(&self, key: String, token: AccessToken) {
        self.0.lock().unwrap_or_else(PoisonError::into_inner).insert(key, CachedToken(token));
    }
    pub fn remove(&self, key: &str) {
        self.0.lock().unwrap_or_else(PoisonError::into_inner).remove(key);
    }
    pub fn remove_identity(&self, scope: &str, identity: &str) {
        let prefix = format!("{}\n{identity}\n", scope.to_lowercase());
        self.0.lock().unwrap_or_else(PoisonError::into_inner).retain(|k, _| !k.starts_with(&prefix));
    }
}

/// Google installed-app client (docs/authentication/google.md): system browser, loopback redirect, PKCE S256, `state` and
/// `nonce`; refresh tokens only in the secret store, access tokens only in memory.
pub struct GoogleOAuthClient {
    endpoint: TokenEndpoint,
    refresh_tokens: GrantStore,
    browser: Arc<dyn BrowserLauncher>,
    consent: Arc<GoogleBroadScopeConsent>,
    options: BrowserFlowOptions,
    clock: Arc<dyn Clock>,
    access_tokens: TokenCache,
}

fn err(kind: TokenFailureKind, message: &str) -> TokenError {
    TokenError::new(kind, message)
}

impl GoogleOAuthClient {
    /// Access tokens are renewed this long before they expire.
    pub const REFRESH_MARGIN: TimeDelta = TimeDelta::minutes(5);

    pub fn new(
        http: Arc<dyn HttpTransport>,
        secrets: Arc<dyn SecretStore>,
        browser: Arc<dyn BrowserLauncher>,
        consent: Arc<GoogleBroadScopeConsent>,
        options: BrowserFlowOptions,
        clock: Arc<dyn Clock>,
    ) -> Result<Self, String> {
        options.validate()?;
        Ok(Self {
            endpoint: TokenEndpoint::new(http, &options),
            refresh_tokens: GrantStore::new(secrets, GrantKind::GoogleRefreshToken),
            browser,
            consent,
            options,
            clock,
            access_tokens: Default::default(),
        })
    }

    fn client(&self, registration: &OAuthProviderRegistration) -> Result<OAuthClient, TokenError> {
        use TokenFailureKind::NotConfigured;
        let (Some(authorization), Some(token), true) =
            (&registration.authorization_endpoint, &registration.token_endpoint, self.can_handle(registration))
        else {
            return Err(err(NotConfigured, "The registration is not a Google sign-in registration."));
        };
        let Some(client_id) = registration.client_id.as_deref().filter(|_| registration.is_configured()) else {
            let name = &registration.display_name;
            return Err(err(NotConfigured, &format!("Sign-in with {name} has no client ID in this build.")));
        };
        Ok(oauth_client(client_id, registration.client_secret.as_deref(), authorization, token))
    }

    fn ensure_broad_scope_allowed(&self, registration: &str, resource: &OAuthResource) -> Result<(), TokenError> {
        if !GoogleBroadScopeConsent::is_broad(resource) {
            return Ok(());
        }
        let message = match self.consent.try_consume(registration, &resource.id) {
            Some(OAuthConfigurationMode::Advanced) => return Ok(()),
            Some(_) => "Gmail IMAP/POP with Google sign-in is available only in Advanced mode.",
            None => {
                "Gmail IMAP/POP with Google sign-in grants full mailbox access, including permanent deletion. Confirm the \
                 warning before signing in."
            }
        };
        warn!(%registration, resource = %resource.id, "full mailbox scope refused");
        Err(err(TokenFailureKind::ConsentRequired, message))
    }

    /// Revokes the grant (best effort), then deletes the refresh token and cached access tokens. Google revokes the whole
    /// user x project grant, so other accounts with the same identity lose access too; the caller warns before.
    pub async fn sign_out_with_outcome(
        &self,
        registration: &OAuthProviderRegistration,
        account: &OAuthAccountSettings,
        cancel: &CancellationToken,
    ) -> Result<GoogleSignOutOutcome, TokenError> {
        let Some(subject) = account.provider_account_id.as_deref().filter(|s| !s.trim().is_empty()) else {
            return Ok(GoogleSignOutOutcome::NoStoredGrant);
        };
        self.access_tokens.remove_identity(&registration.id, subject);
        let Some(token) = self.refresh_tokens.read(&registration.id, subject).await? else {
            return Ok(GoogleSignOutOutcome::NoStoredGrant);
        };
        let mut outcome = GoogleSignOutOutcome::RevocationFailed;
        if let Some(url) = registration.revocation_endpoint.as_ref().filter(|_| self.can_handle(registration)) {
            match self.endpoint.revoke(url, &token, cancel).await {
                Ok(()) => outcome = GoogleSignOutOutcome::Revoked,
                Err(EndpointError::Cancelled) => return Err(cancelled()),
                Err(error) => {
                    warn!(registration = %registration.id, %error, "revoking the Google grant failed; the local sign-in is removed anyway");
                }
            }
        }
        self.refresh_tokens.delete(&registration.id, subject).await?;
        info!(registration = %registration.id, ?outcome, "Google sign-out");
        Ok(outcome)
    }
}

fn is_google_endpoint(url: Option<&Url>, host: &str) -> bool {
    url.is_some_and(|u| {
        u.scheme() == "https"
            && u.port().is_none()
            && u.username().is_empty()
            && u.password().is_none()
            && u.host_str() == Some(host)
    })
}

fn contains_all(granted: &[String], required: &[String]) -> bool {
    required.iter().all(|r| granted.contains(r))
}

pub(crate) fn authorization_url(
    client: &OAuthClient,
    redirect_uri: &str,
    scopes: &[String],
    state: &CsrfToken,
    nonce: &CsrfToken,
    challenge: PkceCodeChallenge,
    login_hint: Option<&str>,
) -> Url {
    let redirect = RedirectUrl::new(redirect_uri.to_owned()).expect("the listener produces a valid URL");
    let mut request = client
        .authorize_url(|| CsrfToken::new(state.secret().clone()))
        .set_redirect_uri(Cow::Owned(redirect))
        .add_scopes(scopes.iter().cloned().map(Scope::new))
        .set_pkce_challenge(challenge)
        .add_extra_param("nonce", nonce.secret())
        // Google returns a refresh token reliably only with offline access and consent (google.md section 2.1).
        .add_extra_param("access_type", "offline")
        .add_extra_param("prompt", "select_account consent");
    if let Some(hint) = login_hint.filter(|h| !h.trim().is_empty() && h.len() <= 320) {
        request = request.add_extra_param("login_hint", hint);
    }
    request.url().0
}

#[async_trait]
impl OAuthProviderClient for GoogleOAuthClient {
    /// Native-app registrations whose endpoints are Google's. Others never get Google handling.
    fn can_handle(&self, r: &OAuthProviderRegistration) -> bool {
        r.client_kind == OAuthClientKind::NativeAppPkce
            && is_google_endpoint(r.authorization_endpoint.as_ref(), AUTHORIZATION_HOST)
            && is_google_endpoint(r.token_endpoint.as_ref(), TOKEN_HOST)
            && (r.revocation_endpoint.is_none() || is_google_endpoint(r.revocation_endpoint.as_ref(), TOKEN_HOST))
    }

    async fn get_token_silent(
        &self,
        registration: &OAuthProviderRegistration,
        account: &OAuthAccountSettings,
        request: &OAuthTokenRequest,
        cancel: &CancellationToken,
    ) -> Result<AccessToken, TokenError> {
        use TokenFailureKind::*;
        let client = self.client(registration)?;
        let id = &registration.id;
        let resource = &request.resource;
        let Some(subject) = account.provider_account_id.as_deref().filter(|s| !s.trim().is_empty()) else {
            return Err(err(InteractionRequired, "The Google account has not been signed in yet."));
        };
        if GoogleBroadScopeConsent::is_broad(resource) && account.mode != OAuthConfigurationMode::Advanced {
            warn!(registration = %id, resource = %resource.id, "full mailbox scope refused");
            return Err(err(
                NotConfigured,
                "Gmail IMAP/POP with Google sign-in needs full mailbox access and is available only in Advanced mode.",
            ));
        }
        let scopes = request.scopes();
        let key = TokenCache::key(id, subject, &resource.id, scopes);
        let now = self.clock.now_utc();
        if let Some(token) = self.access_tokens.get(&key).filter(|t| t.expires_on_utc - Self::REFRESH_MARGIN > now) {
            return Ok(token);
        }
        let Some(refresh_token) = self.refresh_tokens.read(id, subject).await? else {
            self.access_tokens.remove(&key);
            return Err(err(InteractionRequired, "No stored Google sign-in was found for this account. Sign in again."));
        };
        let response = match self.endpoint.refresh(&client, &refresh_token, &[], &[], cancel).await {
            Ok(response) => response,
            Err(EndpointError::OAuth { code, .. }) if code == "invalid_grant" => {
                // Revoked or expired: delete the dead token so that nothing retries it (google.md section 10).
                self.access_tokens.remove(&key);
                warn!(registration = %id, "the Google refresh token was rejected; the account needs a new sign-in");
                if self.refresh_tokens.delete(id, subject).await.is_err() {
                    error!(registration = %id, "the rejected Google refresh token could not be deleted");
                }
                return Err(err(
                    Revoked,
                    "Google no longer accepts the stored sign-in (it was revoked or expired). Sign in again.",
                ));
            }
            Err(e) => return Err(map_endpoint_error(&e, id, "refresh")),
        };
        let granted = response.scopes.clone().unwrap_or_else(|| scopes.to_vec());
        if !contains_all(&granted, scopes) {
            warn!(registration = %id, resource = %resource.id, "the Google grant lacks the required scopes");
            return Err(err(
                ConsentRequired,
                "The Google sign-in does not include the permissions this account needs. Sign in again and allow access to Gmail.",
            ));
        }
        if let Some(rotated) = response.refresh_token.as_ref().filter(|t| **t != refresh_token) {
            self.refresh_tokens.save(id, subject, rotated).await?;
        }
        let token = AccessToken {
            value: response.access_token.to_string(),
            expires_on_utc: now + response.expires_in,
            resource_id: resource.id.clone(),
            granted_scopes: granted,
        };
        self.access_tokens.put(key, token.clone());
        debug!(registration = %id, resource = %resource.id, "Google access token refreshed");
        Ok(token)
    }

    async fn sign_in_interactive(
        &self,
        registration: &OAuthProviderRegistration,
        request: &ProviderSignInRequest,
        cancel: &CancellationToken,
    ) -> Result<OAuthSignInResult, TokenError> {
        use TokenFailureKind::*;
        let client = self.client(registration)?;
        let id = &registration.id;
        let resource = &request.resource;
        self.ensure_broad_scope_allowed(id, resource)?;

        let mut requested: Vec<String> = IDENTITY_SCOPES.map(str::to_owned).to_vec();
        for scope in request.scopes() {
            if !requested.contains(scope) {
                requested.push(scope.clone());
            }
        }
        let (state, nonce) = (browser::random_value(), browser::random_value());
        let (challenge, verifier) = PkceCodeChallenge::new_random_sha256();
        info!(registration = %id, resource = %resource.id, "Google browser authorization started");
        let url = |redirect: &str| {
            authorization_url(&client, redirect, &requested, &state, &nonce, challenge, request.login_hint.as_deref())
        };
        let flow = browser::authorize(self.browser.as_ref(), &self.options, RedirectStyle::Address, &state, url, cancel).await;
        let (callback, redirect_uri) = flow.map_err(|e| match e {
            BrowserFlowError::Cancelled => cancelled(),
            BrowserFlowError::TimedOut => {
                warn!(registration = %id, "the Google sign-in timed out waiting for the browser");
                err(Cancelled, "The Google sign-in was not completed in time.")
            }
            BrowserFlowError::ListenerFailed => {
                err(Unknown, "The sign-in listener could not be started on the loopback interface.")
            }
            BrowserFlowError::BrowserNotOpened => err(Unknown, "The system browser could not be opened for the Google sign-in."),
            BrowserFlowError::TooManyInvalidRequests => {
                err(Unknown, "The Google sign-in was aborted because unexpected requests reached the sign-in listener.")
            }
        })?;

        // RFC 9207: a present `iss` is always compared.
        let issuer_ok = callback.issuer.as_deref().map_or(!self.options.require_issuer_parameter, |i| i == ISSUER);
        if !issuer_ok {
            warn!(registration = %id, missing = callback.issuer.is_none(), "Google authorization response rejected: issuer");
            return Err(err(Unknown, "The sign-in response did not come from Google and was discarded."));
        }
        if let Some(error) = &callback.error {
            return Err(map_authorization_error(error, id));
        }
        let code = callback.code.as_ref().ok_or_else(|| err(Unknown, "The Google sign-in did not complete."))?;
        let response = self
            .endpoint
            .exchange_code(&client, code, verifier, &redirect_uri, &[], cancel)
            .await
            .map_err(|e| map_endpoint_error(&e, id, "code-exchange"))?;

        // From here on, a rejection only discards the tokens. Never revoke: Google would revoke the whole user x project
        // grant, including another account's valid token (google.md section 2.5).
        let skew = TimeDelta::from_std(self.options.clock_skew).unwrap_or_default();
        let id_token = response.id_token.as_ref().map(|t| t.as_str());
        let identity =
            id_token::read_google(id_token, client.client_id(), nonce.secret(), self.clock.now_utc(), skew).map_err(|e| {
                warn!(registration = %id, reason = e.0, "Google ID token rejected");
                err(Unknown, "Google's sign-in response could not be verified and was discarded.")
            })?;
        if request.expected_provider_account_id.as_ref().is_some_and(|e| *e != identity.subject) {
            warn!(registration = %id, "a different Google account was chosen; the result was discarded");
            return Err(err(
                InteractionRequired,
                "You signed in with a different Google account than the one configured here. Sign in again and choose the \
                 configured account.",
            ));
        }
        let granted = response.scopes.clone().unwrap_or(requested);
        if !contains_all(&granted, request.scopes()) {
            warn!(registration = %id, resource = %resource.id, "the Google grant lacks the required scopes");
            return Err(err(
                ConsentRequired,
                "Google did not grant access to Gmail. Sign in again and leave the Gmail permission selected.",
            ));
        }
        let Some(refresh_token) = &response.refresh_token else {
            return Err(err(InteractionRequired, "Google did not return a long-term sign-in. Sign in again."));
        };
        // Fail closed: without the secret store nothing is kept.
        self.refresh_tokens.save(id, &identity.subject, refresh_token).await?;
        self.access_tokens.put(
            TokenCache::key(id, &identity.subject, &resource.id, request.scopes()),
            AccessToken {
                value: response.access_token.to_string(),
                expires_on_utc: self.clock.now_utc() + response.expires_in,
                resource_id: resource.id.clone(),
                granted_scopes: granted.clone(),
            },
        );
        info!(registration = %id, resource = %resource.id, time_limited = response.time_limited, "Google sign-in completed");
        Ok(OAuthSignInResult { provider_account_id: identity.subject, email_address: identity.email, granted_scopes: granted })
    }

    async fn sign_out(
        &self,
        registration: &OAuthProviderRegistration,
        account: &OAuthAccountSettings,
        cancel: &CancellationToken,
    ) -> Result<(), TokenError> {
        self.sign_out_with_outcome(registration, account, cancel).await.map(drop)
    }
}

/// The message never repeats provider-supplied text.
fn map_authorization_error(error: &str, registration: &str) -> TokenError {
    use TokenFailureKind::*;
    warn!(%registration, error = sanitize_error_code(error).unwrap_or("invalid"), "Google authorization error");
    let (kind, message) = match error {
        "access_denied" => (Cancelled, "The Google sign-in was cancelled or access was denied."),
        "admin_policy_enforced" | "org_internal" | "client_user_mismatch" => {
            (PolicyBlocked, "The Google account's administrator or the app's audience settings do not allow this sign-in.")
        }
        "consent_required" => (ConsentRequired, "Google requires consent for this sign-in."),
        "interaction_required" | "login_required" | "account_selection_required" => {
            (InteractionRequired, "Google requires you to sign in again.")
        }
        "invalid_client"
        | "unauthorized_client"
        | "invalid_scope"
        | "invalid_request"
        | "unsupported_response_type"
        | "redirect_uri_mismatch" => {
            (NotConfigured, "The Google sign-in registration is not set up correctly (it must be a Desktop app client).")
        }
        "temporarily_unavailable" | "server_error" => (Network, "Google sign-in is temporarily unavailable. Try again later."),
        _ => (Unknown, "The Google sign-in did not complete."),
    };
    err(kind, message)
}

fn map_endpoint_error(error: &EndpointError, registration: &str, operation: &str) -> TokenError {
    use TokenFailureKind::*;
    let code = match error {
        EndpointError::Cancelled => return cancelled(),
        EndpointError::Transport(reason) => {
            warn!(%registration, operation, reason, "Google token request failed");
            return err(Network, "Google could not be reached. Check the network connection and try again.");
        }
        EndpointError::OAuth { code, .. } => code.as_str(),
    };
    warn!(%registration, operation, error = code, "Google token request failed");
    let (kind, message) = match code {
        "invalid_grant" => (InteractionRequired, "Google rejected the sign-in code. Sign in again."),
        "access_denied" => (ConsentRequired, "Google denied access. Sign in again and allow access to Gmail."),
        "admin_policy_enforced" | "org_internal" => {
            (PolicyBlocked, "The Google account's administrator does not allow this app to access Gmail.")
        }
        "invalid_client" | "unauthorized_client" | "invalid_scope" | "invalid_request" | "unsupported_grant_type" => {
            (NotConfigured, "The Google sign-in registration is not set up correctly.")
        }
        "temporarily_unavailable" | "server_error" => (Network, "Google sign-in is temporarily unavailable. Try again later."),
        _ => (Unknown, "Google rejected the token request."),
    };
    err(kind, message)
}
