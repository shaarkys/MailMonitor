//! Changes parts of the stored configuration; every change reads the current file first, under the shared write gate.

use crate::ui;
use mailmonitor_application::configuration::ConfigurationWriteGate;
use mailmonitor_core::configuration::{
    AppConfiguration, ConfigurationError, ConfigurationStore, GeneralSettings, UiPreferences, UpdateSettings,
};
use std::sync::Arc;
use tokio::sync::broadcast;
use tokio_util::sync::CancellationToken;

pub struct ConfigurationUpdater {
    store: Arc<dyn ConfigurationStore>,
    gate: Arc<ConfigurationWriteGate>,
    general: broadcast::Sender<GeneralSettings>,
}

impl ConfigurationUpdater {
    pub fn new(store: Arc<dyn ConfigurationStore>, gate: Arc<ConfigurationWriteGate>) -> Self {
        Self { store, gate, general: broadcast::channel(16).0 }
    }

    /// Runs an action on the UI thread after the general settings have been saved, until it returns false.
    pub fn on_general_saved(&self, mut action: impl FnMut(GeneralSettings) -> bool + 'static) {
        let mut receiver = self.general.subscribe();
        ui::spawn(async move {
            loop {
                match receiver.recv().await {
                    Ok(general) if !action(general.clone()) => return,
                    Err(broadcast::error::RecvError::Closed) => return,
                    _ => {}
                }
            }
        });
    }

    pub async fn load(&self) -> Result<AppConfiguration, ConfigurationError> {
        self.store.load().await
    }

    pub async fn update(&self, change: impl FnOnce(&mut AppConfiguration)) -> Result<AppConfiguration, ConfigurationError> {
        let _guard = self.gate.wait(&CancellationToken::new()).await.map_err(|e| ConfigurationError::Io(e.to_string()))?;
        let mut configuration = self.store.load().await?;
        change(&mut configuration);
        self.store.save(&configuration).await?;
        Ok(configuration)
    }

    /// Like [`Self::update`], when the general settings change too.
    pub async fn update_everything(
        &self,
        change: impl FnOnce(&mut AppConfiguration),
    ) -> Result<AppConfiguration, ConfigurationError> {
        let saved = self.update(change).await?;
        let _ = self.general.send(saved.general.clone());
        Ok(saved)
    }

    pub async fn update_general(&self, change: impl FnOnce(&mut GeneralSettings)) -> Result<GeneralSettings, ConfigurationError> {
        self.update_general_and_updates(|general, _| change(general)).await.map(|(general, _)| general)
    }

    pub async fn update_general_and_updates(
        &self,
        change: impl FnOnce(&mut GeneralSettings, &mut UpdateSettings),
    ) -> Result<(GeneralSettings, UpdateSettings), ConfigurationError> {
        let saved = self.update(|c| change(&mut c.general, &mut c.updates)).await?;
        let _ = self.general.send(saved.general.clone());
        Ok((saved.general, saved.updates))
    }

    pub async fn update_updates(&self, change: impl FnOnce(&mut UpdateSettings)) -> Result<UpdateSettings, ConfigurationError> {
        Ok(self.update(|c| change(&mut c.updates)).await?.updates)
    }

    pub async fn update_ui(&self, change: impl FnOnce(&mut UiPreferences)) -> Result<UiPreferences, ConfigurationError> {
        Ok(self.update(|c| change(&mut c.ui)).await?.ui)
    }
}
