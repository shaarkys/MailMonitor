//! Serializes read-modify-write sequences on the settings file.
use crate::{error::ApplicationResult, internal::or_cancelled};
use tokio::sync::{Mutex, MutexGuard};
use tokio_util::sync::CancellationToken;

/// One gate for every component that loads, changes and saves the configuration. Share a single instance.
#[derive(Default)]
pub struct ConfigurationWriteGate(Mutex<()>);

impl ConfigurationWriteGate {
    /// Creates an open gate.
    pub fn new() -> Self {
        Self::default()
    }

    /// Waits for exclusive access; hold the guard from the load until the save has finished.
    pub async fn wait(&self, cancel: &CancellationToken) -> ApplicationResult<MutexGuard<'_, ()>> {
        or_cancelled(cancel, self.0.lock()).await
    }
}
