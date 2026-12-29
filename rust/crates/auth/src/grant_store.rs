//! Per-grant secrets in the [`SecretStore`] only. One secret per (scope, provider identity) under a reference derived
//! from both, so nothing has to be persisted in the configuration and accounts never share a secret.
use mailmonitor_core::{
    authentication::{TokenError, TokenFailureKind},
    secrets::{SecretReference, SecretStore, SecretStoreError},
};
use sha2::{Digest, Sha256};
use std::sync::Arc;
use uuid::Uuid;
use zeroize::Zeroizing;

#[derive(Clone, Copy)]
pub(crate) enum GrantKind {
    GoogleRefreshToken,
    MicrosoftRefreshToken,
    /// The opaque WAM account ID, not a token.
    MicrosoftWamAccount,
}
impl GrantKind {
    fn prefix(self) -> &'static str {
        match self {
            // Same derivation as the .NET application, so stored Google sign-ins keep working.
            Self::GoogleRefreshToken => "mailmonitor/google-refresh-token/v1",
            Self::MicrosoftRefreshToken => "mailmonitor/microsoft-refresh-token/v1",
            Self::MicrosoftWamAccount => "mailmonitor/microsoft-wam-account/v1",
        }
    }
}

#[derive(Clone)]
pub(crate) struct GrantStore {
    secrets: Arc<dyn SecretStore>,
    kind: GrantKind,
}

impl GrantStore {
    pub fn new(secrets: Arc<dyn SecretStore>, kind: GrantKind) -> Self {
        Self { secrets, kind }
    }

    /// `scope` (registration or client ID) is case-insensitive, `identity` is not.
    pub fn reference(kind: GrantKind, scope: &str, identity: &str) -> SecretReference {
        let hash = Sha256::digest(format!("{}\n{}\n{identity}", kind.prefix(), scope.to_lowercase()));
        let mut id = [0u8; 16];
        id.copy_from_slice(&hash[..16]);
        // .NET's Guid(byte[]) reads the first three fields little-endian.
        SecretReference::parse(&format!("secret:{}", Uuid::from_bytes_le(id).simple())).expect("a formatted UUID is valid")
    }

    pub async fn save(&self, scope: &str, identity: &str, value: &str) -> Result<(), TokenError> {
        self.secrets.update(&Self::reference(self.kind, scope, identity), value.as_bytes()).await.map_err(unavailable)
    }

    pub async fn read(&self, scope: &str, identity: &str) -> Result<Option<Zeroizing<String>>, TokenError> {
        let bytes = self.secrets.read(&Self::reference(self.kind, scope, identity)).await.map_err(unavailable)?;
        let Some(bytes) = bytes.map(Zeroizing::new) else { return Ok(None) };
        Ok(std::str::from_utf8(&bytes).ok().filter(|v| !v.is_empty()).map(|v| Zeroizing::new(v.to_owned())))
    }

    pub async fn delete(&self, scope: &str, identity: &str) -> Result<(), TokenError> {
        self.secrets.delete(&Self::reference(self.kind, scope, identity)).await.map_err(unavailable)
    }
}

fn unavailable(error: SecretStoreError) -> TokenError {
    TokenError::new(
        TokenFailureKind::Unknown,
        format!("Secure storage for sign-in tokens is unavailable; tokens are never stored unprotected. {error}"),
    )
}
