use crate::{
    cancelled,
    provider::{OAuthProviderClient, OAuthTokenRequest, ProviderSignInRequest},
    scope_policy::check_scopes,
};
use async_trait::async_trait;
use mailmonitor_core::{
    CancellationToken,
    accounts::{AccessMode, AccountId, AccountSettings, AuthenticationKind, MailProtocol, OAuthAccountSettings},
    authentication::{
        AccessToken, AccessTokenProvider, OAuthProviderRegistration, OAuthProviderRegistry, OAuthResource, OAuthSignInRequest,
        OAuthSignInResult, TokenError, TokenFailureKind,
    },
    clock::Clock,
};
use std::{
    collections::HashMap,
    sync::{Arc, Mutex, PoisonError},
};
use tokio::sync::Mutex as AsyncMutex;
use tracing::{debug, error, info, warn};

pub const DEVELOPER_SETUP_DOCUMENT: &str = "docs/authentication/developer-setup.md";

/// Shown when a registration has no client ID; names both ways to obtain one.
pub fn not_configured_message(display_name: &str) -> String {
    format!(
        "Sign-in with {display_name} is not available in this build because it contains no application registration (client ID). \
         Use a release build that ships the application's own registration, or switch the account to Advanced mode with \
         your own client ID (see {DEVELOPER_SETUP_DOCUMENT})."
    )
}

fn fail<T>(kind: TokenFailureKind, message: impl Into<String>) -> Result<T, TokenError> {
    Err(TokenError::new(kind, message))
}

fn non_blank(value: Option<&str>) -> Option<&str> {
    value.filter(|v| !v.trim().is_empty())
}

type Resolved = (Arc<OAuthProviderRegistration>, OAuthResource, Arc<dyn OAuthProviderClient>);

/// Resolves the registration, resource (by protocol) and scopes (by access mode), dispatches to the provider client and
/// verifies that a returned token belongs to the selected resource. Token operations of one account are serialized, so
/// concurrent pollers never refresh the same grant twice; only one interactive sign-in runs at a time.
pub struct OAuthTokenService {
    registry: Arc<dyn OAuthProviderRegistry>,
    clients: Vec<Arc<dyn OAuthProviderClient>>,
    clock: Arc<dyn Clock>,
    account_gates: Mutex<HashMap<AccountId, Arc<AsyncMutex<()>>>>,
    interactive_gate: AsyncMutex<()>,
}

impl OAuthTokenService {
    pub fn new(
        registry: Arc<dyn OAuthProviderRegistry>,
        clients: Vec<Arc<dyn OAuthProviderClient>>,
        clock: Arc<dyn Clock>,
    ) -> Self {
        Self { registry, clients, clock, account_gates: Default::default(), interactive_gate: Default::default() }
    }

    fn gate(&self, id: AccountId) -> Arc<AsyncMutex<()>> {
        self.account_gates.lock().unwrap_or_else(PoisonError::into_inner).entry(id).or_default().clone()
    }

    fn client_for(&self, registration: &OAuthProviderRegistration) -> Option<Arc<dyn OAuthProviderClient>> {
        self.clients.iter().find(|c| c.can_handle(registration)).cloned()
    }

    fn resolve(&self, registration_id: &str, protocol: MailProtocol, mode: AccessMode) -> Result<Resolved, TokenError> {
        use TokenFailureKind::NotConfigured;
        let Some(registration) = non_blank(Some(registration_id)).and_then(|id| self.registry.find(id)) else {
            return fail(
                NotConfigured,
                "The account's OAuth registration was not found. It may have been removed from the advanced settings or the \
                 developer registry file.",
            );
        };
        let name = &registration.display_name;
        if !registration.is_configured() {
            return fail(NotConfigured, not_configured_message(name));
        }
        let Some(resource) = registration.find_resource(protocol).cloned() else {
            return fail(NotConfigured, format!("The {name} registration has no OAuth resource for {protocol:?}."));
        };
        if let Err(problem) = check_scopes(resource.scopes.for_mode(mode)) {
            warn!(registration = %registration.id, resource = %resource.id, reason = %problem, "OAuth scope set refused");
            return fail(
                NotConfigured,
                format!("The {name} registration requests permissions this application does not use ({problem})."),
            );
        }
        let Some(client) = self.client_for(&registration) else {
            let kind = registration.client_kind;
            return fail(NotConfigured, format!("This build has no sign-in implementation for {name} ({kind:?})."));
        };
        Ok((registration, resource, client))
    }

    fn ensure_token_matches(&self, token: &AccessToken, resource: &OAuthResource) -> Result<(), TokenError> {
        if token.resource_id != resource.id {
            error!(resource = %resource.id, "a token for a different resource was returned and discarded");
            return fail(
                TokenFailureKind::Unknown,
                format!("The token was issued for a different resource than '{}'; it is not used.", resource.id),
            );
        }
        if token.expires_on_utc <= self.clock.now_utc() {
            return fail(TokenFailureKind::Unknown, "The sign-in service returned an expired token.");
        }
        Ok(())
    }
}

fn oauth_settings(account: &AccountSettings) -> Option<&OAuthAccountSettings> {
    account.authentication.oauth.as_ref().filter(|_| account.authentication.kind == AuthenticationKind::OAuth2)
}

#[async_trait]
impl AccessTokenProvider for OAuthTokenService {
    async fn get_token_silent(&self, account: &AccountSettings, cancel: &CancellationToken) -> Result<AccessToken, TokenError> {
        let Some(oauth) = oauth_settings(account).filter(|o| !o.registration_id.trim().is_empty()) else {
            return fail(TokenFailureKind::NotConfigured, "The account does not use OAuth sign-in.");
        };
        let (registration, resource, client) = self.resolve(&oauth.registration_id, account.protocol, account.access_mode)?;
        if non_blank(oauth.provider_account_id.as_deref()).is_none() {
            return fail(
                TokenFailureKind::InteractionRequired,
                format!("The account has not been signed in with {} yet.", registration.display_name),
            );
        }
        let request = OAuthTokenRequest { account_id: account.id, resource, access_mode: account.access_mode };
        let gate = self.gate(account.id);
        let result = {
            let _guard = tokio::select! {
                biased;
                () = cancel.cancelled() => return Err(cancelled()),
                guard = gate.lock() => guard,
            };
            client.get_token_silent(&registration, oauth, &request, cancel).await
        };
        let resource = &request.resource;
        let token = result.inspect_err(|e| {
            if e.kind != TokenFailureKind::Cancelled {
                warn!(account = %account.id, registration = %registration.id, resource = %resource.id, kind = ?e.kind,
                    "silent token acquisition failed");
            }
        })?;
        self.ensure_token_matches(&token, resource)?;
        debug!(account = %account.id, registration = %registration.id, resource = %resource.id,
            expires = %token.expires_on_utc, "token obtained");
        Ok(token)
    }

    async fn sign_in_interactive(
        &self,
        request: &OAuthSignInRequest,
        cancel: &CancellationToken,
    ) -> Result<OAuthSignInResult, TokenError> {
        let (registration, resource, client) = self.resolve(&request.registration_id, request.protocol, request.access_mode)?;
        let provider_request = ProviderSignInRequest {
            resource,
            access_mode: request.access_mode,
            login_hint: non_blank(request.login_hint.as_deref()).map(|h| h.trim().to_owned()),
            parent_window: request.parent_window,
            expected_provider_account_id: non_blank(request.expected_provider_account_id.as_deref()).map(str::to_owned),
        };
        let resource = &provider_request.resource.id;
        let result = {
            let _guard = tokio::select! {
                biased;
                () = cancel.cancelled() => return Err(cancelled()),
                guard = self.interactive_gate.lock() => guard,
            };
            info!(registration = %registration.id, %resource, "interactive sign-in started");
            client.sign_in_interactive(&registration, &provider_request, cancel).await
        }
        .inspect_err(|e| {
            warn!(registration = %registration.id, %resource, kind = ?e.kind, "interactive sign-in failed");
        })?;
        if result.provider_account_id.trim().is_empty() {
            return fail(TokenFailureKind::Unknown, "The sign-in did not return an account identity.");
        }
        // Defence in depth: clients check this themselves.
        if provider_request.expected_provider_account_id.as_ref().is_some_and(|e| *e != result.provider_account_id) {
            return fail(
                TokenFailureKind::InteractionRequired,
                "You signed in with a different account than the one configured here. Sign in again and choose the configured \
                 account.",
            );
        }
        info!(registration = %registration.id, %resource, "interactive sign-in succeeded");
        Ok(result)
    }

    async fn sign_out(&self, account: &AccountSettings, cancel: &CancellationToken) -> Result<(), TokenError> {
        // An account that never signed in has nothing cached.
        let Some(oauth) = oauth_settings(account).filter(|o| non_blank(o.provider_account_id.as_deref()).is_some()) else {
            return Ok(());
        };
        let registration = self.registry.find(&oauth.registration_id);
        let Some((registration, client)) = registration.and_then(|r| self.client_for(&r).map(|c| (r, c))) else {
            warn!(account = %account.id, "sign-out skipped: the OAuth registration or its client is unavailable");
            return fail(
                TokenFailureKind::NotConfigured,
                "The account's OAuth registration is no longer available, so its cached sign-in could not be removed.",
            );
        };
        let gate = self.gate(account.id);
        let _guard = tokio::select! {
            biased;
            () = cancel.cancelled() => return Err(cancelled()),
            guard = gate.lock() => guard,
        };
        client.sign_out(&registration, oauth, cancel).await?;
        info!(account = %account.id, registration = %registration.id, "signed out");
        Ok(())
    }
}
