use async_trait::async_trait;
use mailmonitor_core::{
    CancellationToken,
    accounts::{AccessMode, AccountId, OAuthAccountSettings},
    authentication::{AccessToken, OAuthProviderRegistration, OAuthResource, OAuthSignInResult, TokenError},
};

/// One provider's flow, selected by [`crate::OAuthTokenService`] through [`can_handle`](Self::can_handle).
///
/// The service has already checked the registration, resource and scopes and serializes calls per account.
/// Implementations request exactly the given scopes (plus identity scopes), return tokens bound to the requested
/// resource, never open UI from `get_token_silent`, and reject an interactive result for another identity.
/// Error messages contain no tokens, secrets or e-mail addresses.
#[async_trait]
pub trait OAuthProviderClient: Send + Sync {
    fn can_handle(&self, registration: &OAuthProviderRegistration) -> bool;
    async fn get_token_silent(
        &self,
        registration: &OAuthProviderRegistration,
        account: &OAuthAccountSettings,
        request: &OAuthTokenRequest,
        cancel: &CancellationToken,
    ) -> Result<AccessToken, TokenError>;
    async fn sign_in_interactive(
        &self,
        registration: &OAuthProviderRegistration,
        request: &ProviderSignInRequest,
        cancel: &CancellationToken,
    ) -> Result<OAuthSignInResult, TokenError>;
    async fn sign_out(
        &self,
        registration: &OAuthProviderRegistration,
        account: &OAuthAccountSettings,
        cancel: &CancellationToken,
    ) -> Result<(), TokenError>;
}

#[derive(Clone, Debug)]
pub struct OAuthTokenRequest {
    pub account_id: AccountId,
    pub resource: OAuthResource,
    pub access_mode: AccessMode,
}
impl OAuthTokenRequest {
    pub fn scopes(&self) -> &[String] {
        self.resource.scopes.for_mode(self.access_mode)
    }
}

#[derive(Clone)]
pub struct ProviderSignInRequest {
    pub resource: OAuthResource,
    pub access_mode: AccessMode,
    pub login_hint: Option<String>,
    /// HWND as an integer; 0 when there is none.
    pub parent_window: isize,
    pub expected_provider_account_id: Option<String>,
}
impl ProviderSignInRequest {
    pub fn scopes(&self) -> &[String] {
        self.resource.scopes.for_mode(self.access_mode)
    }
}
impl std::fmt::Debug for ProviderSignInRequest {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("ProviderSignInRequest")
            .field("resource", &self.resource.id)
            .field("access_mode", &self.access_mode)
            .finish_non_exhaustive()
    }
}
