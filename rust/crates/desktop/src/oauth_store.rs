//! User-defined OAuth registrations: kept in the settings without their client secret. A Google desktop "client secret",
//! which Google requires but does not treat as confidential, is kept in the secret store under a reference derived from the
//! registration id and merged into the registry in memory only.

use crate::config_updater::ConfigurationUpdater;
use mailmonitor_core::{
    authentication::OAuthProviderRegistration,
    configuration::{AppConfiguration, ConfigurationError},
    secrets::{SecretReference, SecretStore, SecretStoreError},
};
use mailmonitor_infrastructure::oauth::OAuthRegistry;
use sha2::{Digest, Sha256};
use std::sync::Arc;
use tokio::sync::broadcast;
use uuid::Uuid;
use zeroize::Zeroizing;

#[derive(Debug, thiserror::Error)]
pub enum OAuthStoreError {
    #[error(transparent)]
    Secret(#[from] SecretStoreError),
    #[error(transparent)]
    Configuration(#[from] ConfigurationError),
}

pub struct OAuthRegistrationStore {
    configuration: Arc<ConfigurationUpdater>,
    secrets: Arc<dyn SecretStore>,
    pub registry: Arc<OAuthRegistry>,
    changed: broadcast::Sender<()>,
}

/// Reference of the client secret of a registration; the same as in the .NET version. Not secret.
pub fn client_secret_reference(registration_id: &str) -> SecretReference {
    let hash = Sha256::digest(format!("mailmonitor/oauth-client-secret/v1\n{}", registration_id.to_lowercase()));
    let mut id = [0; 16];
    id.copy_from_slice(&hash[..16]);
    // .NET stores the first three fields of a GUID in little-endian order.
    SecretReference::parse(&format!("secret:{}", Uuid::from_bytes_le(id).simple())).expect("a GUID is a valid reference")
}

fn is_same(registration: &OAuthProviderRegistration, id: &str) -> bool {
    registration.id.eq_ignore_ascii_case(id)
}

impl OAuthRegistrationStore {
    pub fn new(configuration: Arc<ConfigurationUpdater>, secrets: Arc<dyn SecretStore>, registry: Arc<OAuthRegistry>) -> Self {
        Self { configuration, secrets, registry, changed: broadcast::channel(4).0 }
    }

    /// Tells when changed registrations have been loaded into the registry.
    pub fn subscribe_changed(&self) -> broadcast::Receiver<()> {
        self.changed.subscribe()
    }

    /// The user registrations as stored (without client secrets).
    pub async fn user_registrations(&self) -> Result<Vec<OAuthProviderRegistration>, ConfigurationError> {
        Ok(self.configuration.load().await?.custom_oauth_registrations)
    }

    async fn client_secret(&self, id: &str) -> Option<Zeroizing<Vec<u8>>> {
        match self.secrets.read(&client_secret_reference(id)).await {
            Ok(secret) => secret.map(Zeroizing::new),
            Err(error) => {
                tracing::warn!(%error, "The client secret of an advanced OAuth registration could not be read; it is left out");
                None
            }
        }
    }

    /// False also when the store cannot be read.
    pub async fn has_client_secret(&self, id: &str) -> bool {
        self.client_secret(id).await.is_some()
    }

    /// Rebuilds the registry from a configuration. A secret that cannot be read is left out; the registration stays.
    pub async fn reload_registry(&self, configuration: &AppConfiguration) {
        let mut merged = configuration.clone();
        merged.custom_oauth_registrations.retain(|r| !r.id.trim().is_empty());
        for registration in &mut merged.custom_oauth_registrations {
            let secret = self.client_secret(&registration.id).await;
            registration.client_secret =
                secret.and_then(|s| std::str::from_utf8(&s).ok().filter(|s| !s.is_empty()).map(str::to_owned));
        }
        self.registry.reload(&merged);
    }

    /// Adds or replaces a registration. `client_secret`: `None` keeps a stored one, an empty text deletes it. The secret is
    /// written first, so nothing is saved when the secret store fails.
    pub async fn save(
        &self,
        registration: OAuthProviderRegistration,
        client_secret: Option<&str>,
    ) -> Result<OAuthProviderRegistration, OAuthStoreError> {
        let stored = OAuthProviderRegistration { client_secret: None, is_built_in: false, ..registration };
        let reference = client_secret_reference(&stored.id);
        match client_secret {
            Some("") => self.secrets.delete(&reference).await?,
            Some(secret) => self.secrets.update(&reference, secret.as_bytes()).await?,
            None => {}
        }
        let entry = stored.clone();
        self.update(move |registrations| match registrations.iter_mut().find(|r| is_same(r, &entry.id)) {
            Some(existing) => *existing = entry,
            None => registrations.push(entry),
        })
        .await?;
        tracing::info!(registration = stored.id, "Advanced OAuth registration saved");
        Ok(stored)
    }

    /// Removes a registration together with its client secret.
    pub async fn remove(&self, id: &str) -> Result<(), ConfigurationError> {
        self.update(|registrations| registrations.retain(|r| !is_same(r, id))).await?;
        if let Err(error) = self.secrets.delete(&client_secret_reference(id)).await {
            tracing::warn!(%error, "The client secret of a removed OAuth registration could not be deleted");
        }
        tracing::info!(registration = id, "Advanced OAuth registration removed");
        Ok(())
    }

    async fn update(&self, change: impl FnOnce(&mut Vec<OAuthProviderRegistration>)) -> Result<(), ConfigurationError> {
        let saved = self.configuration.update(|c| change(&mut c.custom_oauth_registrations)).await?;
        self.reload_registry(&saved).await;
        let _ = self.changed.send(());
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn references_ignore_case_and_differ_by_registration() {
        assert_eq!(client_secret_reference("My-Google").id(), client_secret_reference("my-google").id());
        assert_ne!(client_secret_reference("a").id(), client_secret_reference("b").id());
    }
}
