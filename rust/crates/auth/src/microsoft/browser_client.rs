//! Microsoft through the system browser, where the Windows broker is unavailable. Refresh tokens live only in the
//! [`SecretStore`], access tokens only in memory.
use super::{
    GLOBAL_AUTHORITY_HOST, MicrosoftClient, MicrosoftClientKey, MicrosoftError, MicrosoftInteractiveRequest,
    MicrosoftTokenResult, home_account_id, home_tenant, with_reserved_scopes,
};
use crate::{
    browser::{self, BrowserFlowError, BrowserLauncher},
    google::TokenCache,
    grant_store::{GrantKind, GrantStore},
    http::HttpTransport,
    id_token,
    loopback::{AuthorizationCallback, RedirectStyle},
    options::BrowserFlowOptions,
    token_endpoint::{OAuthClient, TokenEndpoint, Tokens, oauth_client, sanitize_error_code},
};
use async_trait::async_trait;
use chrono::TimeDelta;
use mailmonitor_core::{
    CancellationToken,
    authentication::{AccessToken, TokenError, TokenFailureKind},
    clock::Clock,
    secrets::SecretStore,
};
use oauth2::{CsrfToken, PkceCodeChallenge, RedirectUrl, Scope};
use std::{borrow::Cow, sync::Arc};
use tracing::warn;
use url::Url;
use zeroize::Zeroizing;

/// Tokens are renewed this long before they expire, as in MSAL.
const REFRESH_MARGIN: TimeDelta = TimeDelta::minutes(5);

pub struct MicrosoftBrowserClient {
    endpoint: TokenEndpoint,
    refresh_tokens: GrantStore,
    browser: Arc<dyn BrowserLauncher>,
    options: BrowserFlowOptions,
    clock: Arc<dyn Clock>,
    access_tokens: TokenCache,
}

fn unknown(message: &str) -> MicrosoftError {
    TokenError::new(TokenFailureKind::Unknown, message).into()
}

fn client_for(key: &MicrosoftClientKey, authority: &Url) -> OAuthClient {
    let endpoint = |name: &str| authority.join(&format!("oauth2/v2.0/{name}")).expect("a constant relative path is valid");
    oauth_client(&key.client_id, None, &endpoint("authorize"), &endpoint("token"))
}

/// `access_token` cache scope: tokens differ per resource scope set.
fn cache_key(key: &MicrosoftClientKey, home: &str, scopes: &[String]) -> String {
    TokenCache::key(&key.client_id, home, &key.tenant, scopes)
}

impl MicrosoftBrowserClient {
    pub fn new(
        http: Arc<dyn HttpTransport>,
        secrets: Arc<dyn SecretStore>,
        browser: Arc<dyn BrowserLauncher>,
        options: BrowserFlowOptions,
        clock: Arc<dyn Clock>,
    ) -> Result<Self, String> {
        options.validate()?;
        Ok(Self {
            endpoint: TokenEndpoint::new(http, &options),
            refresh_tokens: GrantStore::new(secrets, GrantKind::MicrosoftRefreshToken),
            browser,
            options,
            clock,
            access_tokens: Default::default(),
        })
    }

    fn result(&self, tokens: &Tokens, scopes: &[String], home: String, username: Option<String>) -> MicrosoftTokenResult {
        MicrosoftTokenResult {
            access_token: tokens.access_token.clone(),
            expires_on_utc: self.clock.now_utc() + tokens.expires_in,
            scopes: tokens.scopes.clone().unwrap_or_else(|| scopes.to_vec()),
            home_account_id: Some(home),
            username,
        }
    }

    fn remember(&self, key: &MicrosoftClientKey, home: &str, scopes: &[String], result: &MicrosoftTokenResult) {
        let token = AccessToken {
            value: result.access_token.to_string(),
            expires_on_utc: result.expires_on_utc,
            resource_id: String::new(),
            granted_scopes: result.scopes.clone(),
        };
        self.access_tokens.put(cache_key(key, home, scopes), token);
    }

    fn callback_code(callback: AuthorizationCallback) -> Result<Zeroizing<String>, MicrosoftError> {
        // RFC 9207: a present `iss` must name the authority that was asked.
        let foreign = |i: &str| Url::parse(i).ok().is_none_or(|u| u.host_str() != Some(GLOBAL_AUTHORITY_HOST));
        if callback.issuer.as_deref().is_some_and(foreign) {
            warn!("Microsoft authorization response rejected: issuer mismatch");
            return Err(unknown("The sign-in response did not come from Microsoft and was discarded."));
        }
        if let Some(error) = callback.error {
            if error == "access_denied" && callback.error_subcode.as_deref() == Some("cancel") {
                return Err(MicrosoftError::user_cancelled());
            }
            let code = sanitize_error_code(&error).unwrap_or("unknown").to_owned();
            let description = callback.error_description.unwrap_or_default();
            return Err(MicrosoftError::Service { code, status: 0, description, correlation_id: None });
        }
        callback.code.ok_or_else(|| unknown("Microsoft sign-in did not complete."))
    }
}

fn authorization_url(
    client: &OAuthClient,
    redirect: &str,
    scopes: &[String],
    state: &CsrfToken,
    nonce: &CsrfToken,
    challenge: PkceCodeChallenge,
    login_hint: Option<&str>,
) -> Url {
    let redirect = RedirectUrl::new(redirect.to_owned()).expect("the listener produces a valid URL");
    let mut request = client
        .authorize_url(|| CsrfToken::new(state.secret().clone()))
        .set_redirect_uri(Cow::Owned(redirect))
        .add_scopes(scopes.iter().cloned().map(Scope::new))
        .set_pkce_challenge(challenge)
        .add_extra_param("nonce", nonce.secret())
        .add_extra_param("response_mode", "query")
        // Asks for `client_info`, which holds the home account ID.
        .add_extra_param("client_info", "1")
        .add_extra_param("prompt", "select_account");
    if let Some(hint) = login_hint.filter(|h| !h.trim().is_empty() && h.len() <= 320) {
        request = request.add_extra_param("login_hint", hint);
    }
    request.url().0
}

#[async_trait]
impl MicrosoftClient for MicrosoftBrowserClient {
    async fn acquire_silent(
        &self,
        key: &MicrosoftClientKey,
        scopes: &[String],
        home: &str,
        cancel: &CancellationToken,
    ) -> Result<MicrosoftTokenResult, MicrosoftError> {
        let cached = self.access_tokens.get(&cache_key(key, home, scopes));
        if let Some(token) = cached.filter(|t| t.expires_on_utc - REFRESH_MARGIN > self.clock.now_utc()) {
            return Ok(MicrosoftTokenResult {
                access_token: Zeroizing::new(token.value),
                expires_on_utc: token.expires_on_utc,
                scopes: token.granted_scopes,
                home_account_id: Some(home.to_owned()),
                username: None,
            });
        }
        let Some(refresh_token) = self.refresh_tokens.read(&key.client_id, home).await? else {
            return Err(MicrosoftError::unknown_account());
        };
        let client = client_for(key, &key.authority_for(home_tenant(home)));
        let extra = [("client_info", "1".to_owned())];
        let requested = with_reserved_scopes(scopes);
        let tokens = self.endpoint.refresh(&client, &refresh_token, &requested, &extra, cancel).await?;
        // The refresh token already binds the identity; a differing answer is reported as it is and refused by the caller.
        let returned = tokens.client_info.as_deref().and_then(home_account_id).unwrap_or_else(|| home.to_owned());
        let result = self.result(&tokens, scopes, returned, None);
        if result.home_account_id.as_deref() == Some(home) {
            if let Some(rotated) = tokens.refresh_token.as_ref().filter(|t| **t != refresh_token) {
                self.refresh_tokens.save(&key.client_id, home, rotated).await?;
            }
            self.remember(key, home, scopes, &result);
        }
        Ok(result)
    }

    async fn acquire_interactive(
        &self,
        key: &MicrosoftClientKey,
        request: &MicrosoftInteractiveRequest,
        cancel: &CancellationToken,
    ) -> Result<MicrosoftTokenResult, MicrosoftError> {
        let client = client_for(key, &key.authority());
        let scopes = with_reserved_scopes(&request.scopes);
        let (state, nonce) = (browser::random_value(), browser::random_value());
        let (challenge, verifier) = PkceCodeChallenge::new_random_sha256();
        let hint = request.login_hint.as_deref();
        let url = |redirect: &str| authorization_url(&client, redirect, &scopes, &state, &nonce, challenge, hint);
        let flow = browser::authorize(self.browser.as_ref(), &self.options, RedirectStyle::Localhost, &state, url, cancel).await;
        let (callback, redirect_uri) = flow.map_err(|e| match e {
            BrowserFlowError::Cancelled => MicrosoftError::Cancelled,
            BrowserFlowError::TimedOut => {
                TokenError::new(TokenFailureKind::Cancelled, "The Microsoft sign-in was not completed in time and was cancelled.")
                    .into()
            }
            BrowserFlowError::ListenerFailed => unknown("The sign-in listener could not be started on the loopback interface."),
            BrowserFlowError::BrowserNotOpened => unknown("The system browser could not be opened for the Microsoft sign-in."),
            BrowserFlowError::TooManyInvalidRequests => {
                unknown("The Microsoft sign-in was aborted because unexpected requests reached the sign-in listener.")
            }
        })?;
        let code = Self::callback_code(callback)?;
        let extra = [("client_info", "1".to_owned()), ("scope", scopes.join(" "))];
        let tokens = self.endpoint.exchange_code(&client, &code, verifier, &redirect_uri, &extra, cancel).await?;

        let rejected = || unknown("Microsoft's sign-in response could not be verified and was discarded.");
        let skew = TimeDelta::from_std(self.options.clock_skew).unwrap_or_default();
        let id_token = tokens.id_token.as_ref().map(|t| t.as_str());
        let claims = id_token::read(id_token, &key.client_id, nonce.secret(), self.clock.now_utc(), skew).map_err(|e| {
            warn!(reason = e.0, "Microsoft ID token rejected");
            rejected()
        })?;
        let expected_issuer = claims.text("tid").map(|tid| format!("https://{GLOBAL_AUTHORITY_HOST}/{tid}/v2.0"));
        if expected_issuer.is_none() || claims.text("iss") != expected_issuer.as_deref() {
            warn!("Microsoft ID token rejected: unexpected issuer");
            return Err(rejected());
        }
        let home = tokens.client_info.as_deref().and_then(home_account_id).ok_or_else(|| {
            warn!("the Microsoft token response has no usable client_info");
            rejected()
        })?;
        let username = claims.text("preferred_username").map(str::to_owned);
        let result = self.result(&tokens, &request.scopes, home.clone(), username);
        // Another identity than the expected one is refused by the caller; nothing of it is kept.
        if request.home_account_id.as_ref().is_none_or(|expected| *expected == home) {
            let refresh_token =
                tokens.refresh_token.as_ref().ok_or_else(|| unknown("Microsoft did not return a long-term sign-in."))?;
            self.refresh_tokens.save(&key.client_id, &home, refresh_token).await?;
            self.remember(key, &home, &request.scopes, &result);
        }
        Ok(result)
    }

    async fn remove_account(
        &self,
        key: &MicrosoftClientKey,
        home: &str,
        _cancel: &CancellationToken,
    ) -> Result<bool, MicrosoftError> {
        self.access_tokens.remove_identity(&key.client_id, home);
        let known = self.refresh_tokens.read(&key.client_id, home).await?.is_some();
        if known {
            self.refresh_tokens.delete(&key.client_id, home).await?;
        }
        Ok(known)
    }
}
