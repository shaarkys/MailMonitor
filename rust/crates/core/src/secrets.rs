//! Secret store contract. Implementations fail closed and never fall back to plaintext storage.
use async_trait::async_trait;
use serde::{Deserialize, Deserializer, Serialize};
use std::fmt;
use uuid::Uuid;

const PREFIX: &str = "secret:";

/// Opaque, non-secret handle, e.g. `secret:3f2a...`. Safe to log and persist.
#[derive(Clone, PartialEq, Eq, Hash, Serialize)]
#[serde(transparent)]
pub struct SecretReference(String);

impl SecretReference {
    pub fn new_random() -> Self {
        Self(format!("{PREFIX}{}", Uuid::new_v4().simple()))
    }
    pub fn parse(value: &str) -> Option<Self> {
        let id = value.strip_prefix(PREFIX)?;
        (id.len() == 32 && id.bytes().all(|b| b.is_ascii_hexdigit())).then(|| Self(value.to_owned()))
    }
    pub fn id(&self) -> &str {
        &self.0
    }
}
impl fmt::Display for SecretReference {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(&self.0)
    }
}
impl fmt::Debug for SecretReference {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(&self.0)
    }
}
impl<'de> Deserialize<'de> for SecretReference {
    fn deserialize<D: Deserializer<'de>>(d: D) -> Result<Self, D::Error> {
        Self::parse(&String::deserialize(d)?).ok_or_else(|| serde::de::Error::custom("invalid secret reference"))
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum SecretStoreAvailability {
    Available,
    Unavailable,
    Locked,
}

#[derive(Clone, Debug)]
pub struct SecretStoreStatus {
    pub availability: SecretStoreAvailability,
    pub backend_name: String,
    pub detail: Option<String>,
}

/// Never contains secret material.
#[derive(Clone, Debug, thiserror::Error)]
#[error("{0}")]
pub struct SecretStoreError(pub String);

/// Secret bytes, wiped when dropped by the implementation's callers (`zeroize`).
#[async_trait]
pub trait SecretStore: Send + Sync {
    /// Write-read-delete probe.
    async fn status(&self) -> SecretStoreStatus;
    async fn create(&self, secret: &[u8]) -> Result<SecretReference, SecretStoreError>;
    async fn update(&self, reference: &SecretReference, secret: &[u8]) -> Result<(), SecretStoreError>;
    /// `None` when the reference does not exist. Callers clear the buffer after use.
    async fn read(&self, reference: &SecretReference) -> Result<Option<Vec<u8>>, SecretStoreError>;
    /// Deleting a missing reference is not an error.
    async fn delete(&self, reference: &SecretReference) -> Result<(), SecretStoreError>;
}
