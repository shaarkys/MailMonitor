//! OAuth registry model and access token contract.
use crate::accounts::{AccessMode, AccountSettings, MailProtocol};
use async_trait::async_trait;
use chrono::{DateTime, Utc};
use serde::{Deserialize, Deserializer, Serialize, Serializer};
use std::{fmt, sync::Arc};
use tokio_util::sync::CancellationToken;
use url::Url;

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub enum OAuthClientKind {
    /// Microsoft identity platform (the JSON name is kept from the .NET version).
    Msal = 0,
    /// RFC 8252: system browser, loopback redirect, PKCE S256.
    NativeAppPkce = 1,
}

/// Flags, written like .NET does: `None`, `Personal`, `WorkOrSchool`, `Both`.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct OAuthAccountTypes(pub u8);
impl OAuthAccountTypes {
    pub const NONE: Self = Self(0);
    pub const PERSONAL: Self = Self(1);
    pub const WORK_OR_SCHOOL: Self = Self(2);
    pub const BOTH: Self = Self(3);
}
impl Default for OAuthAccountTypes {
    fn default() -> Self {
        Self::BOTH
    }
}
impl Serialize for OAuthAccountTypes {
    fn serialize<S: Serializer>(&self, s: S) -> Result<S::Ok, S::Error> {
        s.serialize_str(["None", "Personal", "WorkOrSchool", "Both"][(self.0 & 3) as usize])
    }
}
impl<'de> Deserialize<'de> for OAuthAccountTypes {
    fn deserialize<D: Deserializer<'de>>(d: D) -> Result<Self, D::Error> {
        String::deserialize(d)?.split(',').try_fold(Self(0), |acc, part| {
            Ok(Self(
                acc.0
                    | match part.trim() {
                        "None" => 0,
                        "Personal" => 1,
                        "WorkOrSchool" => 2,
                        "Both" => 3,
                        _ => return Err(serde::de::Error::custom("unknown account type")),
                    },
            ))
        })
    }
}

#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct OAuthScopeSets {
    pub read_only: Vec<String>,
    pub manage: Vec<String>,
}
impl OAuthScopeSets {
    pub fn for_mode(&self, mode: AccessMode) -> &[String] {
        if mode == AccessMode::Manage { &self.manage } else { &self.read_only }
    }
}

/// One token audience. A token is only ever sent to `allowed_hosts` and only for `protocols`.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct OAuthResource {
    pub id: String,
    pub protocols: Vec<MailProtocol>,
    /// Exact lower-case host names.
    pub allowed_hosts: Vec<String>,
    pub scopes: OAuthScopeSets,
    /// The UI must warn; restricted to advanced mode.
    #[serde(default)]
    pub requires_broad_scope: bool,
}

/// Client IDs are public identifiers. `client_secret` exists only for Google-style installed apps.
#[derive(Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct OAuthProviderRegistration {
    pub id: String,
    pub display_name: String,
    pub client_kind: OAuthClientKind,
    #[serde(default)]
    pub client_id: Option<String>,
    #[serde(default)]
    pub client_secret: Option<String>,
    #[serde(default)]
    pub authority: Option<String>,
    #[serde(default)]
    pub tenant: Option<String>,
    #[serde(default)]
    pub account_types: OAuthAccountTypes,
    #[serde(default)]
    pub authorization_endpoint: Option<Url>,
    #[serde(default)]
    pub token_endpoint: Option<Url>,
    #[serde(default)]
    pub revocation_endpoint: Option<Url>,
    #[serde(default)]
    pub redirect_uris: Vec<Url>,
    pub resources: Vec<OAuthResource>,
    #[serde(default)]
    pub email_domains: Vec<String>,
    #[serde(default)]
    pub is_built_in: bool,
}
impl OAuthProviderRegistration {
    pub fn is_configured(&self) -> bool {
        self.client_id.as_deref().is_some_and(|c| !c.trim().is_empty())
    }
    pub fn find_resource(&self, protocol: MailProtocol) -> Option<&OAuthResource> {
        self.resources.iter().find(|r| r.protocols.contains(&protocol))
    }
}
impl fmt::Debug for OAuthProviderRegistration {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("OAuthProviderRegistration")
            .field("id", &self.id)
            .field("configured", &self.is_configured())
            .finish_non_exhaustive()
    }
}

/// The merged registry (built-in, release file, developer file, user entries).
pub trait OAuthProviderRegistry: Send + Sync {
    fn registrations(&self) -> Vec<Arc<OAuthProviderRegistration>>;
    fn find(&self, id: &str) -> Option<Arc<OAuthProviderRegistration>>;
    fn find_by_email_domain(&self, email: &str) -> Option<Arc<OAuthProviderRegistration>>;
}

/// Bearer token bound to one resource; `Debug` is redacted and the value is wiped on drop by its owner crate.
#[derive(Clone)]
pub struct AccessToken {
    pub value: String,
    pub expires_on_utc: DateTime<Utc>,
    pub resource_id: String,
    pub granted_scopes: Vec<String>,
}
impl fmt::Debug for AccessToken {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "AccessToken(resource={}, expires={}, value=[REDACTED])", self.resource_id, self.expires_on_utc)
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum TokenFailureKind {
    InteractionRequired,
    ConsentRequired,
    PolicyBlocked,
    Revoked,
    NotConfigured,
    Network,
    Cancelled,
    Unknown,
}

#[derive(Clone, Debug, thiserror::Error)]
#[error("{message}")]
pub struct TokenError {
    pub kind: TokenFailureKind,
    pub message: String,
}
impl TokenError {
    pub fn new(kind: TokenFailureKind, message: impl Into<String>) -> Self {
        Self { kind, message: message.into() }
    }
}

#[derive(Clone, Debug)]
pub struct OAuthSignInRequest {
    pub registration_id: String,
    pub protocol: MailProtocol,
    pub access_mode: AccessMode,
    pub login_hint: Option<String>,
    /// HWND as an integer; 0 when there is none.
    pub parent_window: isize,
    /// Re-authentication: a different returned identity is rejected and no token is attached.
    pub expected_provider_account_id: Option<String>,
}

#[derive(Clone, Debug)]
pub struct OAuthSignInResult {
    pub provider_account_id: String,
    pub email_address: String,
    pub granted_scopes: Vec<String>,
}

#[async_trait]
pub trait AccessTokenProvider: Send + Sync {
    async fn get_token_silent(&self, account: &AccountSettings, cancel: &CancellationToken) -> Result<AccessToken, TokenError>;
    async fn sign_in_interactive(
        &self,
        request: &OAuthSignInRequest,
        cancel: &CancellationToken,
    ) -> Result<OAuthSignInResult, TokenError>;
    /// Removes cached tokens and revokes the grant where supported.
    async fn sign_out(&self, account: &AccountSettings, cancel: &CancellationToken) -> Result<(), TokenError>;
}
