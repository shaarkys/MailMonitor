use super::gate::AccountSyncVersion;
use crate::{
    error::ApplicationResult,
    internal::{lock, or_cancelled},
};
use chrono::{DateTime, Utc};
use mailmonitor_core::accounts::{AccountConnectionState, AccountId, AccountRuntimeStatus, AccountSettings};
use std::{
    collections::HashSet,
    sync::{Mutex, atomic::AtomicBool},
    time::Duration,
};
use tokio::sync::{Notify, Semaphore, SemaphorePermit};
use tokio_util::{sync::CancellationToken, task::TaskTracker};

/// Per-account state of the coordinator: current settings, the gate that prevents overlapping cycles, the background loop
/// and the signal that wakes it for pause, resume and reload.
pub(crate) struct AccountSyncWorker {
    pub account_id: AccountId,
    data: Mutex<WorkerData>,
    wake: Notify,
    /// Held for the whole duration of a cycle.
    cycle_gate: Semaphore,
    /// Cancelled when the worker is stopped (account removed or disabled) or the coordinator shuts down.
    pub cancellation: CancellationToken,
    /// The background loop.
    pub tasks: TaskTracker,
    pub loop_started: AtomicBool,
    /// The loop has published the Paused state and not yet restored it.
    pub paused_published: AtomicBool,
}

struct WorkerData {
    settings: AccountSettings,
    status: AccountRuntimeStatus,
    version: AccountSyncVersion,
    /// Selected folders the last successful cycle did not find on the server.
    missing_folders: HashSet<String>,
}

impl AccountSyncWorker {
    pub fn new(
        settings: AccountSettings,
        status: AccountRuntimeStatus,
        version: AccountSyncVersion,
        lifetime: &CancellationToken,
    ) -> Self {
        let tasks = TaskTracker::new();
        tasks.close();
        Self {
            account_id: settings.id,
            data: Mutex::new(WorkerData { settings, status, version, missing_folders: HashSet::new() }),
            wake: Notify::new(),
            cycle_gate: Semaphore::new(1),
            cancellation: lifetime.child_token(),
            tasks,
            loop_started: AtomicBool::new(false),
            paused_published: AtomicBool::new(false),
        }
    }

    pub fn settings(&self) -> AccountSettings {
        lock(&self.data).settings.clone()
    }

    /// The gate version the settings belong to.
    pub fn version(&self) -> AccountSyncVersion {
        lock(&self.data).version
    }

    pub fn status(&self) -> AccountRuntimeStatus {
        lock(&self.data).status.clone()
    }

    pub fn set_status(&self, status: AccountRuntimeStatus) {
        lock(&self.data).status = status;
    }

    pub fn set_next_scheduled(&self, next: DateTime<Utc>) {
        lock(&self.data).status.next_scheduled_utc = Some(next);
    }

    pub fn set_missing_folders(&self, missing: HashSet<String>) {
        lock(&self.data).missing_folders = missing;
    }

    pub fn is_folder_missing(&self, folder_id: &str) -> bool {
        lock(&self.data).missing_folders.contains(folder_id)
    }

    /// Replaces the settings by ones read at `version` or later; false, without a change, when the worker already has
    /// settings of a newer version.
    pub fn try_update_settings(&self, settings: AccountSettings, version: AccountSyncVersion) -> bool {
        let mut data = lock(&self.data);
        if version.connection < data.version.connection {
            return false;
        }
        data.settings = settings;
        true
    }

    /// Takes over the settings of a newer connection and schedules a cycle now. After a mailbox reset the previous status
    /// belongs to another mailbox and is dropped. Call only while no cycle runs. False when nothing was newer.
    pub fn adopt_connection(
        &self,
        settings: AccountSettings,
        version: AccountSyncVersion,
        paused: bool,
        now: DateTime<Utc>,
    ) -> bool {
        let mut data = lock(&self.data);
        if version.connection <= data.version.connection {
            return false;
        }
        if version.mailbox != data.version.mailbox {
            data.status = AccountRuntimeStatus::new(settings.id);
            data.status.state = if paused { AccountConnectionState::Paused } else { AccountConnectionState::Idle };
        }
        data.status.consecutive_failures = 0;
        data.status.next_scheduled_utc = Some(now);
        data.settings = settings;
        data.version = version;
        true
    }

    /// Waits until no cycle runs and keeps new ones from starting.
    pub async fn enter_cycle_gate(&self, cancel: &CancellationToken) -> ApplicationResult<SemaphorePermit<'_>> {
        Ok(or_cancelled(cancel, self.cycle_gate.acquire()).await?.expect("the semaphore is never closed"))
    }

    /// Makes the loop re-evaluate the pause state and the schedule.
    pub fn wake(&self) {
        self.wake.notify_one();
    }

    /// Waits until the delay elapsed (`None` = for ever) or [`Self::wake`] was called, also when that was before.
    pub async fn wait(&self, delay: Option<Duration>, cancel: &CancellationToken) -> ApplicationResult<()> {
        let elapsed = async {
            match delay {
                Some(delay) => tokio::time::sleep(delay).await,
                None => std::future::pending().await,
            }
        };
        or_cancelled(cancel, async {
            tokio::select! {
                _ = self.wake.notified() => {}
                _ = elapsed => {}
            }
        })
        .await
    }
}
