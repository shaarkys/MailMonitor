//! Looks for new versions once a day when the user has allowed it. It never downloads or installs anything.

use crate::config_updater::ConfigurationUpdater;
use chrono::{DateTime, TimeDelta, Utc};
use mailmonitor_core::{
    clock::Clock,
    configuration::{ConfigurationError, UpdateSettings},
    updates::{AvailableUpdate, UpdateCheckResult, UpdateCheckStatus, UpdateChecker},
};
use std::{
    sync::{Arc, Mutex, PoisonError},
    time::Duration,
};
use tokio::sync::broadcast;
use tokio_util::sync::CancellationToken;

const START_DELAY: Duration = Duration::from_secs(60);
const SCHEDULE_INTERVAL: Duration = Duration::from_secs(60 * 60);
const CHECK_INTERVAL: TimeDelta = TimeDelta::days(1);

pub struct UpdateMonitor {
    checker: Arc<dyn UpdateChecker>,
    configuration: Arc<ConfigurationUpdater>,
    clock: Arc<dyn Clock>,
    available: Mutex<Option<AvailableUpdate>>,
    checked: broadcast::Sender<()>,
}

/// A last check in the future (the clock was changed) counts as due.
fn is_due(settings: &UpdateSettings, now: DateTime<Utc>) -> bool {
    settings.check_automatically
        && settings.last_automatic_check_utc.is_none_or(|last| last > now || now - last >= CHECK_INTERVAL)
}

impl UpdateMonitor {
    pub fn new(checker: Arc<dyn UpdateChecker>, configuration: Arc<ConfigurationUpdater>, clock: Arc<dyn Clock>) -> Self {
        Self { checker, configuration, clock, available: Mutex::default(), checked: broadcast::channel(4).0 }
    }

    pub fn available(&self) -> Option<AvailableUpdate> {
        self.available.lock().unwrap_or_else(PoisonError::into_inner).clone()
    }

    /// Tells when a check has finished; `available` has the result.
    pub fn subscribe_checked(&self) -> broadcast::Receiver<()> {
        self.checked.subscribe()
    }

    pub async fn check(&self) -> Result<UpdateCheckResult, ConfigurationError> {
        let settings = self.configuration.load().await?.updates;
        let result = self.checker.check(settings.include_prereleases).await;
        if matches!(result.status, UpdateCheckStatus::UpToDate | UpdateCheckStatus::UpdateAvailable) {
            *self.available.lock().unwrap_or_else(PoisonError::into_inner) = result.update.clone();
            let _ = self.checked.send(());
        }
        Ok(result)
    }

    async fn check_if_due(&self) -> Result<bool, ConfigurationError> {
        let now = self.clock.now_utc();
        if !is_due(&self.configuration.load().await?.updates, now) {
            return Ok(false);
        }
        if self.check().await?.status != UpdateCheckStatus::NetworkError {
            self.configuration.update_updates(|u| u.last_automatic_check_utc = Some(now)).await?;
        }
        Ok(true)
    }

    /// Runs the schedule until the token is cancelled.
    pub async fn run(&self, cancel: CancellationToken) {
        let mut delay = START_DELAY;
        loop {
            tokio::select! {
                () = cancel.cancelled() => return,
                () = tokio::time::sleep(delay) => {}
            }
            delay = SCHEDULE_INTERVAL;
            tokio::select! {
                () = cancel.cancelled() => return,
                result = self.check_if_due() => {
                    if let Err(error) = result {
                        tracing::warn!(%error, "The automatic update check failed");
                    }
                }
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn automatic_checks_are_opt_in_and_daily() {
        let now = Utc::now();
        let settings = |on, last: Option<TimeDelta>| UpdateSettings {
            check_automatically: on,
            last_automatic_check_utc: last.map(|l| now - l),
            ..Default::default()
        };
        assert!(!is_due(&settings(false, None), now));
        assert!(is_due(&settings(true, None), now));
        assert!(!is_due(&settings(true, Some(TimeDelta::hours(23))), now));
        assert!(is_due(&settings(true, Some(TimeDelta::hours(24))), now));
        assert!(is_due(&settings(true, Some(TimeDelta::hours(-5))), now));
    }
}
