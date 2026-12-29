use super::{ensure_not_empty, item_name};
use async_trait::async_trait;
use mailmonitor_core::secrets::{SecretReference, SecretStore, SecretStoreAvailability, SecretStoreError, SecretStoreStatus};
use std::{
    collections::HashMap,
    sync::{Mutex, MutexGuard, PoisonError},
};
use zeroize::Zeroizing;

/// VOLATILE store for tests and demo mode: everything is lost when the process ends. Never the production store.
#[derive(Default)]
pub struct InMemorySecretStore {
    secrets: Mutex<HashMap<String, Zeroizing<Vec<u8>>>>,
}

impl InMemorySecretStore {
    pub const BACKEND_NAME: &str = "memory (volatile)";

    pub fn new() -> Self {
        Self::default()
    }
    /// Number of stored secrets (for tests).
    pub fn count(&self) -> usize {
        self.lock().len()
    }
    fn lock(&self) -> MutexGuard<'_, HashMap<String, Zeroizing<Vec<u8>>>> {
        self.secrets.lock().unwrap_or_else(PoisonError::into_inner)
    }
}

#[async_trait]
impl SecretStore for InMemorySecretStore {
    async fn status(&self) -> SecretStoreStatus {
        SecretStoreStatus {
            availability: SecretStoreAvailability::Available,
            backend_name: Self::BACKEND_NAME.to_owned(),
            detail: Some("Secrets are kept in memory only and are lost when the application exits.".to_owned()),
        }
    }

    async fn create(&self, secret: &[u8]) -> Result<SecretReference, SecretStoreError> {
        let reference = SecretReference::new_random();
        self.update(&reference, secret).await?;
        Ok(reference)
    }

    async fn update(&self, reference: &SecretReference, secret: &[u8]) -> Result<(), SecretStoreError> {
        let name = item_name(reference)?;
        ensure_not_empty(secret)?;
        self.lock().insert(name, Zeroizing::new(secret.to_vec()));
        Ok(())
    }

    async fn read(&self, reference: &SecretReference) -> Result<Option<Vec<u8>>, SecretStoreError> {
        let name = item_name(reference)?;
        Ok(self.lock().get(&name).map(|secret| secret.to_vec()))
    }

    async fn delete(&self, reference: &SecretReference) -> Result<(), SecretStoreError> {
        let name = item_name(reference)?;
        self.lock().remove(&name);
        Ok(())
    }
}
