//! "Sign in with Microsoft" for registrations of kind `Msal` (Outlook.com and Microsoft 365 mailboxes).
mod authority;
mod browser_client;
mod errors;
mod wam;
#[cfg(windows)]
mod wam_windows;

pub use authority::{CONSUMERS_TENANT_ID, GLOBAL_AUTHORITY_HOST, MicrosoftClientKey, create_key, resolve_authority};
pub use browser_client::MicrosoftBrowserClient;
pub use errors::{MicrosoftError, extract_aadsts_code, map_error};
pub use wam::{WamAccount, WamApi, WamClient, WamFailure, WamProvider, WamResponse, WamStatus, WamTokenRequest};
#[cfg(windows)]
pub use wam_windows::WindowsWam;

use crate::{
    cancelled,
    provider::{OAuthProviderClient, OAuthTokenRequest, ProviderSignInRequest},
};
use async_trait::async_trait;
use base64::{Engine, engine::general_purpose::URL_SAFE_NO_PAD};
use chrono::{DateTime, Utc};
use mailmonitor_core::{
    CancellationToken,
    accounts::OAuthAccountSettings,
    authentication::{
        AccessToken, OAuthClientKind, OAuthProviderRegistration, OAuthResource, OAuthSignInResult, TokenError, TokenFailureKind,
    },
};
use std::{
    fmt,
    sync::{
        Arc,
        atomic::{AtomicBool, Ordering},
    },
    time::Duration,
};
use tracing::{info, warn};
use zeroize::Zeroizing;

/// Added to the resource scopes, as MSAL does.
const RESERVED_SCOPES: [&str; 3] = ["openid", "profile", "offline_access"];

fn with_reserved_scopes(scopes: &[String]) -> Vec<String> {
    let mut result = scopes.to_vec();
    result.extend(RESERVED_SCOPES.iter().filter(|r| !scopes.iter().any(|s| s == *r)).map(|r| (*r).to_owned()));
    result
}

pub struct MicrosoftInteractiveRequest {
    pub scopes: Vec<String>,
    pub login_hint: Option<String>,
    /// Known account for re-authentication; preferred over the login hint.
    pub home_account_id: Option<String>,
    pub parent_window: isize,
}

pub struct MicrosoftTokenResult {
    pub access_token: Zeroizing<String>,
    pub expires_on_utc: DateTime<Utc>,
    pub scopes: Vec<String>,
    /// `{uid}.{utid}`: MSAL's `HomeAccountId.Identifier`, stored as the account's provider account ID.
    pub home_account_id: Option<String>,
    /// `preferred_username`: display and login hint only.
    pub username: Option<String>,
}
impl fmt::Debug for MicrosoftTokenResult {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "MicrosoftTokenResult(expires={}, value=[REDACTED])", self.expires_on_utc)
    }
}

/// Seam below the sign-in logic: the Windows broker, the system browser or a fake.
#[async_trait]
pub trait MicrosoftClient: Send + Sync {
    async fn acquire_silent(
        &self,
        key: &MicrosoftClientKey,
        scopes: &[String],
        home_account_id: &str,
        cancel: &CancellationToken,
    ) -> Result<MicrosoftTokenResult, MicrosoftError>;
    async fn acquire_interactive(
        &self,
        key: &MicrosoftClientKey,
        request: &MicrosoftInteractiveRequest,
        cancel: &CancellationToken,
    ) -> Result<MicrosoftTokenResult, MicrosoftError>;
    /// `false` when the account was not known.
    async fn remove_account(
        &self,
        key: &MicrosoftClientKey,
        home_account_id: &str,
        cancel: &CancellationToken,
    ) -> Result<bool, MicrosoftError>;
}

/// Uses WAM where this Windows supports it, and the system browser otherwise, like MSAL. A WAM error is reported and never
/// turned into a browser sign-in.
pub struct MicrosoftClientSelector {
    wam: Option<WamClient>,
    browser: MicrosoftBrowserClient,
    fallback_logged: AtomicBool,
}
impl MicrosoftClientSelector {
    /// `wam` is `None` when the broker is switched off or the system is not Windows.
    pub fn new(wam: Option<WamClient>, browser: MicrosoftBrowserClient) -> Self {
        Self { wam, browser, fallback_logged: AtomicBool::new(false) }
    }
    fn broker(&self) -> Option<&WamClient> {
        let broker = self.wam.as_ref().filter(|w| w.is_supported());
        if broker.is_none() && !self.fallback_logged.swap(true, Ordering::Relaxed) {
            warn!(enabled = self.wam.is_some(), "the Windows account broker is not available; Microsoft uses the system browser");
        }
        broker
    }
}

#[async_trait]
impl MicrosoftClient for MicrosoftClientSelector {
    async fn acquire_silent(
        &self,
        key: &MicrosoftClientKey,
        scopes: &[String],
        home_account_id: &str,
        cancel: &CancellationToken,
    ) -> Result<MicrosoftTokenResult, MicrosoftError> {
        match self.broker() {
            Some(wam) => wam.acquire_silent(key, scopes, home_account_id, cancel).await,
            None => self.browser.acquire_silent(key, scopes, home_account_id, cancel).await,
        }
    }
    async fn acquire_interactive(
        &self,
        key: &MicrosoftClientKey,
        request: &MicrosoftInteractiveRequest,
        cancel: &CancellationToken,
    ) -> Result<MicrosoftTokenResult, MicrosoftError> {
        match self.broker() {
            Some(wam) => wam.acquire_interactive(key, request, cancel).await,
            None => self.browser.acquire_interactive(key, request, cancel).await,
        }
    }
    async fn remove_account(
        &self,
        key: &MicrosoftClientKey,
        home_account_id: &str,
        cancel: &CancellationToken,
    ) -> Result<bool, MicrosoftError> {
        // A refresh token from an earlier browser sign-in must not stay behind.
        let removed = self.browser.remove_account(key, home_account_id, cancel).await?;
        match self.broker() {
            Some(wam) => Ok(wam.remove_account(key, home_account_id, cancel).await? || removed),
            None => Ok(removed),
        }
    }
}

/// Binds each MailMonitor account to its own Microsoft account (home account ID) and rejects any other identity.
pub struct MicrosoftOAuthClient {
    client: Arc<dyn MicrosoftClient>,
    interactive_timeout: Duration,
}

impl MicrosoftOAuthClient {
    pub fn new(client: Arc<dyn MicrosoftClient>, interactive_timeout: Duration) -> Self {
        Self { client, interactive_timeout }
    }
}

fn log_and_map(error: MicrosoftError, context: &str, resource: &str, interactive: bool) -> TokenError {
    let mapped = map_error(&error);
    if mapped.kind != TokenFailureKind::Cancelled {
        warn!(context, resource, interactive, kind = ?mapped.kind, %error, "Microsoft token operation failed");
    }
    mapped
}

fn create_token(result: &MicrosoftTokenResult, resource: &OAuthResource) -> Result<AccessToken, TokenError> {
    if result.access_token.is_empty() {
        return Err(TokenError::new(TokenFailureKind::Unknown, "Microsoft returned an empty access token."));
    }
    Ok(AccessToken {
        value: result.access_token.to_string(),
        expires_on_utc: result.expires_on_utc,
        resource_id: resource.id.clone(),
        granted_scopes: result.scopes.clone(),
    })
}

#[async_trait]
impl OAuthProviderClient for MicrosoftOAuthClient {
    fn can_handle(&self, registration: &OAuthProviderRegistration) -> bool {
        registration.client_kind == OAuthClientKind::Msal
    }

    async fn get_token_silent(
        &self,
        registration: &OAuthProviderRegistration,
        account: &OAuthAccountSettings,
        request: &OAuthTokenRequest,
        cancel: &CancellationToken,
    ) -> Result<AccessToken, TokenError> {
        let resource = &request.resource;
        let Some(home) = account.provider_account_id.as_deref().filter(|h| !h.trim().is_empty()) else {
            return Err(TokenError::new(
                TokenFailureKind::InteractionRequired,
                "The account has not been signed in with Microsoft yet.",
            ));
        };
        let key = create_key(registration)?;
        let result = tokio::select! {
            biased;
            () = cancel.cancelled() => return Err(cancelled()),
            result = self.client.acquire_silent(&key, request.scopes(), home, cancel) => result,
        };
        if cancel.is_cancelled() {
            return Err(cancelled());
        }
        let result = result.map_err(|e| log_and_map(e, &request.account_id.to_string(), &resource.id, false))?;
        if result.home_account_id.as_deref() != Some(home) {
            warn!(resource = %resource.id, "Microsoft returned a different account than the one bound to the mailbox");
            return Err(TokenError::new(
                TokenFailureKind::InteractionRequired,
                "Microsoft returned a token for a different account; it is not used. Sign in again.",
            ));
        }
        create_token(&result, resource)
    }

    async fn sign_in_interactive(
        &self,
        registration: &OAuthProviderRegistration,
        request: &ProviderSignInRequest,
        cancel: &CancellationToken,
    ) -> Result<OAuthSignInResult, TokenError> {
        let resource = &request.resource;
        let key = create_key(registration)?;
        let interactive = MicrosoftInteractiveRequest {
            scopes: request.scopes().to_vec(),
            login_hint: request.login_hint.clone(),
            home_account_id: request.expected_provider_account_id.clone(),
            parent_window: request.parent_window,
        };
        // Also ends the broker's own thread when this future is dropped.
        let flow = cancel.child_token();
        let _stop = flow.clone().drop_guard();
        let result = tokio::select! {
            biased;
            () = cancel.cancelled() => {
                info!(resource = %resource.id, "Microsoft interactive sign-in cancelled");
                return Err(TokenError::new(TokenFailureKind::Cancelled, "The sign-in was cancelled."));
            }
            result = self.client.acquire_interactive(&key, &interactive, &flow) => result,
            () = tokio::time::sleep(self.interactive_timeout) => {
                info!(resource = %resource.id, "Microsoft interactive sign-in timed out");
                return Err(TokenError::new(
                    TokenFailureKind::Cancelled,
                    "The Microsoft sign-in was not completed in time and was cancelled.",
                ));
            }
        };
        let result = result.map_err(|e| log_and_map(e, "interactive", &resource.id, true))?;
        let Some(home) = result.home_account_id.clone().filter(|h| !h.trim().is_empty()) else {
            return Err(TokenError::new(TokenFailureKind::Unknown, "Microsoft did not return an account identifier."));
        };
        if request.expected_provider_account_id.as_ref().is_some_and(|e| *e != home) {
            // The other account is left alone: it may belong to another configured MailMonitor account.
            warn!(resource = %resource.id, "Microsoft returned a different account than the one bound to the mailbox");
            return Err(TokenError::new(
                TokenFailureKind::InteractionRequired,
                "You signed in with a different Microsoft account than the one configured for this mailbox. Sign in again and \
                 choose the configured account.",
            ));
        }
        if result.access_token.is_empty() {
            return Err(TokenError::new(TokenFailureKind::Unknown, "Microsoft returned an empty access token."));
        }
        info!(resource = %resource.id, scopes = result.scopes.len(), "Microsoft interactive sign-in completed");
        Ok(OAuthSignInResult {
            provider_account_id: home,
            email_address: result.username.clone().or_else(|| request.login_hint.clone()).unwrap_or_default(),
            granted_scopes: result.scopes.clone(),
        })
    }

    /// Microsoft has no revocation endpoint for public clients; the user revokes the consent in the account portal.
    async fn sign_out(
        &self,
        registration: &OAuthProviderRegistration,
        account: &OAuthAccountSettings,
        cancel: &CancellationToken,
    ) -> Result<(), TokenError> {
        let Some(home) = account.provider_account_id.as_deref().filter(|h| !h.trim().is_empty()) else { return Ok(()) };
        let key = create_key(registration)?;
        let removed = self
            .client
            .remove_account(&key, home, cancel)
            .await
            .map_err(|e| log_and_map(e, "sign-out", &registration.id, false))?;
        info!(removed, "Microsoft sign-out");
        Ok(())
    }
}

/// `{uid}.{utid}` from the identity platform's base64url JSON `client_info`.
fn home_account_id(client_info: &str) -> Option<String> {
    let json = URL_SAFE_NO_PAD.decode(client_info.trim_end_matches('=')).ok()?;
    let json: serde_json::Value = serde_json::from_slice(&json).ok()?;
    let part = |name: &str| {
        json.get(name)?
            .as_str()
            .filter(|v| (1..=128).contains(&v.len()) && v.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'-' || b == b'_'))
    };
    Some(format!("{}.{}", part("uid")?, part("utid")?))
}

/// Tenant part of a home account ID.
fn home_tenant(home_account_id: &str) -> Option<&str> {
    home_account_id.rsplit_once('.').map(|(_, tenant)| tenant).filter(|t| !t.is_empty())
}
