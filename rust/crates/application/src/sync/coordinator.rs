use super::{
    events::{SyncCompleted, SyncCycleReport, SyncEvents},
    gate::{AccountSyncGate, AccountSyncVersion},
    monitored_folder_selection as folder_selection, scope_cursor,
    worker::AccountSyncWorker,
};
use crate::{
    accounts::AccountService,
    error::{ApplicationError, ApplicationResult},
    internal::{LinkedToken, catch_panic, check, lock, or_cancelled, utf16_len, utf16_prefix},
    providers::{MailProviderRegistry, is_same_connection},
};
use chrono::{DateTime, TimeZone, Utc};
use mailmonitor_core::{
    accounts::{
        AccountConnectionState, AccountId, AccountRuntimeStatus, AccountSettings, AuthenticationStatus, MINIMUM_POLL_INTERVAL,
    },
    clock::Clock,
    configuration::{ConfigurationStore, GeneralSettings},
    messages::{MessageKey, MessageSummary},
    providers::{
        MailProvider, ProviderCapabilities, ProviderError, ProviderErrorCategory, ProviderResult, SyncRequest, SyncResultKind,
    },
    storage::MailboxCache,
};
use std::{
    collections::{HashMap, HashSet},
    sync::{
        Arc, Mutex, Weak,
        atomic::{AtomicBool, AtomicUsize, Ordering},
    },
    time::Duration,
};
use tokio::sync::{Mutex as AsyncMutex, Semaphore, broadcast};
use tokio_util::{sync::CancellationToken, task::TaskTracker};

/// Scope identifier used in the cache when the provider's inbox is monitored.
pub const INBOX_SCOPE_ID: &str = "inbox";

pub(crate) const INITIAL_MESSAGE_LIMIT: usize = 500;
/// Upper bound of pages followed per scope and cycle; the cursor persists, so the next cycle continues.
pub(crate) const MAX_PAGES_PER_SCOPE: usize = 100;
pub(crate) const BACKOFF_BASE: Duration = Duration::from_secs(30);
pub(crate) const BACKOFF_CAP: Duration = Duration::from_secs(30 * 60);
pub(crate) const NON_RETRYABLE_FAILURE_DELAY: Duration = Duration::from_secs(30 * 60);
pub(crate) const MINIMUM_RETRY_DELAY: Duration = Duration::from_secs(1);
/// Upper bound for a server-requested Retry-After; larger values are clamped.
pub(crate) const MAX_SERVER_RETRY_DELAY: Duration = Duration::from_secs(6 * 60 * 60);
/// Minimum time between the start of a cycle and a cycle triggered by a push notification.
pub(crate) const PUSH_COALESCE_INTERVAL: Duration = Duration::from_secs(5);
const MAX_LAST_ERROR_LENGTH: usize = 300;
const MAX_SINGLE_WAIT: Duration = Duration::from_secs(12 * 60 * 60);
const LOOP_FAULT_DELAY: Duration = Duration::from_secs(30);
/// Upper bound of changed (re-reported) messages tracked per cycle for the cycle processors.
const MAX_CHANGED_TRACKED: usize = 5000;

/// Background monitoring: one independent worker per enabled account, bounded concurrency, never overlapping cycles of one
/// account, exponential backoff with jitter and Retry-After. An idle worker only sleeps until its next due time or a
/// signal. Call [`Self::stop`] before dropping it.
pub struct SyncCoordinator {
    me: Weak<Self>,
    accounts: Arc<AccountService>,
    configuration_store: Arc<dyn ConfigurationStore>,
    cache: Arc<dyn MailboxCache>,
    providers: Arc<MailProviderRegistry>,
    clock: Arc<dyn Clock>,
    sync_gate: Arc<AccountSyncGate>,
    events: Arc<SyncEvents>,
    /// Uniformly distributed values in [0, 1) for the backoff.
    jitter: Box<dyn Fn() -> f64 + Send + Sync>,
    workers: Mutex<Workers>,
    reload_gate: AsyncMutex<()>,
    lifetime: CancellationToken,
    tasks: TaskTracker,
    limiter: Mutex<Arc<Semaphore>>,
    max_concurrency: AtomicUsize,
    paused: AtomicBool,
    loaded: AtomicBool,
}

#[derive(Default)]
struct Workers {
    running: bool,
    active: HashMap<AccountId, Arc<AccountSyncWorker>>,
    known_disabled: HashSet<AccountId>,
}

impl SyncCoordinator {
    /// Creates the coordinator inside a Tokio runtime. It follows account changes from now on, but monitors nothing in the
    /// background before [`Self::start`]. `sync_gate` must be the account service's instance.
    pub fn new(
        accounts: Arc<AccountService>,
        configuration_store: Arc<dyn ConfigurationStore>,
        cache: Arc<dyn MailboxCache>,
        providers: Arc<MailProviderRegistry>,
        clock: Arc<dyn Clock>,
        sync_gate: Arc<AccountSyncGate>,
        events: Arc<SyncEvents>,
    ) -> Arc<Self> {
        let parts = CoordinatorParts { accounts, configuration_store, cache, providers, clock, sync_gate, events };
        Self::with_jitter(parts, Box::new(random_jitter))
    }

    pub(crate) fn with_jitter(parts: CoordinatorParts, jitter: Box<dyn Fn() -> f64 + Send + Sync>) -> Arc<Self> {
        let limit = effective_concurrency(GeneralSettings::default().max_concurrent_syncs);
        let tasks = TaskTracker::new();
        tasks.close();
        let mut changes = parts.accounts.subscribe_accounts_changed();
        let coordinator = Arc::new_cyclic(|me| Self {
            me: me.clone(),
            accounts: parts.accounts,
            configuration_store: parts.configuration_store,
            cache: parts.cache,
            providers: parts.providers,
            clock: parts.clock,
            sync_gate: parts.sync_gate,
            events: parts.events,
            jitter,
            workers: Default::default(),
            reload_gate: Default::default(),
            lifetime: CancellationToken::new(),
            tasks,
            limiter: Mutex::new(Arc::new(Semaphore::new(limit))),
            max_concurrency: AtomicUsize::new(limit),
            paused: AtomicBool::new(false),
            loaded: AtomicBool::new(false),
        });

        let (me, lifetime) = (Arc::downgrade(&coordinator), coordinator.lifetime.clone());
        tokio::spawn(async move {
            while let Ok(Ok(()) | Err(broadcast::error::RecvError::Lagged(_))) = or_cancelled(&lifetime, changes.recv()).await {
                let Some(coordinator) = me.upgrade() else { return };
                coordinator.reload_logged().await;
            }
        });
        coordinator
    }

    /// The hub with the events of this coordinator.
    pub fn events(&self) -> &Arc<SyncEvents> {
        &self.events
    }

    /// True while background synchronization is paused.
    pub fn is_paused(&self) -> bool {
        self.paused.load(Ordering::SeqCst)
    }

    /// Stops scheduled cycles; a running cycle completes and manual refreshes still work.
    pub fn pause(&self) {
        if !self.paused.swap(true, Ordering::SeqCst) {
            tracing::info!("background synchronization paused");
            self.wake_all_workers();
        }
    }

    /// Resumes scheduled cycles.
    pub fn resume(&self) {
        if self.paused.swap(false, Ordering::SeqCst) {
            tracing::info!("background synchronization resumed");
            self.wake_all_workers();
        }
    }

    /// Starts background monitoring of every enabled account.
    pub fn start(&self) {
        lock(&self.workers).running = true;
        let me = self.arc();
        self.tasks.spawn(async move {
            me.reload_logged().await;
            // Also when the reload failed: workers loaded earlier run, and the next account change retries it.
            for worker in me.active_workers() {
                me.start_loop_if_running(&worker);
            }
        });
    }

    /// Cancels every cycle, waits until all workers have ended and closes their connections.
    pub async fn stop(&self) {
        self.lifetime.cancel();
        lock(&self.workers).running = false;
        self.tasks.wait().await;
        let _reload = self.reload_gate.lock().await;
        for worker in self.active_workers() {
            self.stop_worker(&worker).await;
        }
    }

    /// Synchronizes one account now (every enabled account for `None`) and waits for the end. The cycles run to completion
    /// even when the returned future is dropped; cancel the token to stop them.
    pub async fn refresh(&self, account_id: Option<AccountId>, cancel: &CancellationToken) -> ApplicationResult<()> {
        if !self.loaded.load(Ordering::SeqCst) {
            self.reload_accounts(cancel).await?;
        }
        let targets: Vec<Arc<AccountSyncWorker>> =
            self.active_workers().into_iter().filter(|w| account_id.is_none_or(|id| w.account_id == id)).collect();
        if targets.is_empty() {
            tracing::debug!("refresh ignored: no enabled account");
            return Ok(());
        }
        let cycles: Vec<_> = targets
            .into_iter()
            .map(|worker| {
                let (me, cancel) = (self.arc(), cancel.clone());
                tokio::spawn(async move { me.refresh_worker(&worker, &cancel).await })
            })
            .collect();
        let mut result = Ok(());
        for cycle in cycles {
            let outcome = cycle.await.unwrap_or(Err(ApplicationError::Unexpected));
            result = result.and(outcome);
        }
        result
    }

    /// Re-reads the accounts and starts, updates or stops their workers. Happens by itself after account changes.
    pub async fn reload_accounts(&self, cancel: &CancellationToken) -> ApplicationResult<()> {
        let _reload = or_cancelled(cancel, self.reload_gate.lock()).await?;
        // Read before the accounts: settings may be newer than their version (reloaded once more), never older.
        let versions = self.sync_gate.snapshot_versions();
        let version = |id: AccountId| versions.get(&id).copied().unwrap_or_default();
        let accounts = self.accounts.get_accounts().await?;
        let configuration = self.configuration_store.load().await?;
        check(cancel)?;
        self.update_concurrency_limit(configuration.general.max_concurrent_syncs);

        let existing: HashSet<AccountId> = accounts.iter().map(|a| a.id).collect();
        let disabled: Vec<AccountId> = accounts.iter().filter(|a| !a.is_enabled).map(|a| a.id).collect();
        let enabled: HashMap<AccountId, AccountSettings> =
            accounts.into_iter().filter(|a| a.is_enabled).map(|a| (a.id, a)).collect();

        let (removed, changed, added) = {
            let mut workers = lock(&self.workers);
            let removed: Vec<_> = workers.active.values().filter(|w| !enabled.contains_key(&w.account_id)).cloned().collect();
            for worker in &removed {
                workers.active.remove(&worker.account_id);
            }
            let changed: Vec<_> = workers.active.values().cloned().collect();
            let added: Vec<_> = enabled.values().filter(|a| !workers.active.contains_key(&a.id)).cloned().collect();
            (removed, changed, added)
        };

        for worker in &removed {
            self.stop_worker(worker).await;
            if !existing.contains(&worker.account_id) {
                self.delete_removed_account_data(worker.account_id).await;
            }
        }
        for worker in &changed {
            let settings = enabled[&worker.account_id].clone();
            self.apply_settings_change(worker, settings, version(worker.account_id), cancel).await?;
        }
        let (added_count, removed_count) = (added.len(), removed.len());
        for settings in added {
            check(cancel)?;
            let id = settings.id;
            let worker = Arc::new(self.create_worker(settings, version(id)).await);
            {
                let mut workers = lock(&self.workers);
                workers.active.insert(id, worker.clone());
                workers.known_disabled.remove(&id);
            }
            self.events.raise_status_changed(worker.status());
            self.start_loop_if_running(&worker);
        }
        self.publish_disabled_statuses(&disabled).await;
        self.loaded.store(true, Ordering::SeqCst);
        tracing::info!(enabled = enabled.len(), started = added_count, stopped = removed_count, "accounts reloaded");
        Ok(())
    }

    fn arc(&self) -> Arc<Self> {
        self.me.upgrade().expect("called through a live reference")
    }

    fn active_workers(&self) -> Vec<Arc<AccountSyncWorker>> {
        lock(&self.workers).active.values().cloned().collect()
    }

    fn wake_all_workers(&self) {
        for worker in self.active_workers() {
            worker.wake();
        }
    }

    async fn reload_logged(&self) {
        match self.reload_accounts(&self.lifetime).await {
            Err(ApplicationError::Cancelled) | Ok(()) => {}
            Err(error) => tracing::error!(%error, "reloading the account list failed"),
        }
    }

    fn update_concurrency_limit(&self, configured: i32) {
        let limit = effective_concurrency(configured);
        if self.max_concurrency.swap(limit, Ordering::SeqCst) != limit {
            // Running cycles keep the limiter they acquired; new cycles use the new one.
            *lock(&self.limiter) = Arc::new(Semaphore::new(limit));
        }
    }

    async fn load_persisted_status(&self, account_id: AccountId) -> Option<AccountRuntimeStatus> {
        self.cache.get_status(account_id).await.unwrap_or_else(|error| {
            tracing::warn!(account = %account_id, %error, "loading the persisted status failed");
            None
        })
    }

    async fn create_worker(&self, settings: AccountSettings, version: AccountSyncVersion) -> AccountSyncWorker {
        let persisted = self.load_persisted_status(settings.id).await;
        let now = self.clock.now_utc();
        let interval = effective_poll_interval(&settings);
        let mut status = persisted.unwrap_or_else(|| AccountRuntimeStatus::new(settings.id));
        let mut next = status.last_attempt_utc.map_or(now, |last| add_clamped(last, interval));
        let mut longest_wait = interval;
        if let (true, Some(retry_at)) = (status.consecutive_failures > 0, status.next_scheduled_utc) {
            // Keep the delay of the last failure across restarts and disable/enable, so the server is not hammered after
            // every start.
            next = next.max(retry_at);
            longest_wait = interval.max(NON_RETRYABLE_FAILURE_DELAY).max(BACKOFF_CAP).max(MAX_SERVER_RETRY_DELAY);
        }
        // Never longer than the longest delay this type schedules, in case the clock moved backwards.
        next = next.min(add_clamped(now, longest_wait)).max(now);

        // The failure count also covers a failed account that was disabled and is now enabled again.
        let failed = status.state == AccountConnectionState::Error || status.consecutive_failures > 0;
        status.state = if failed { AccountConnectionState::Error } else { AccountConnectionState::Idle };
        status.next_scheduled_utc = Some(next);

        let worker = AccountSyncWorker::new(settings, status.clone(), version, &self.lifetime);
        self.persist_status(&worker, status).await;
        worker
    }

    async fn apply_settings_change(
        &self,
        worker: &AccountSyncWorker,
        settings: AccountSettings,
        version: AccountSyncVersion,
        cancel: &CancellationToken,
    ) -> ApplicationResult<()> {
        let previous = worker.settings();
        if !worker.try_update_settings(settings.clone(), version) {
            // The account changed again after this reload read it; the reload for that change follows.
            return Ok(());
        }
        if !is_same_connection(&previous, &settings) {
            let _cycle = worker.enter_cycle_gate(cancel).await?;
            self.providers.release(settings.id).await;
        }
        if version != worker.version() {
            // New server or login name: synchronize now instead of at the old connection's (possibly backed-off) time.
            let _cycle = worker.enter_cycle_gate(cancel).await?;
            if worker.adopt_connection(settings, version, self.is_paused(), self.clock.now_utc()) {
                self.publish_status(worker, worker.status()).await;
            }
        } else if previous.poll_interval != settings.poll_interval {
            let (status, now) = (worker.status(), self.clock.now_utc());
            let next = match status.last_attempt_utc {
                Some(last) if status.consecutive_failures == 0 => add_clamped(last, effective_poll_interval(&settings)),
                _ => status.next_scheduled_utc.unwrap_or(now),
            };
            worker.set_next_scheduled(next.max(now));
        }
        worker.wake();
        Ok(())
    }

    async fn stop_worker(&self, worker: &AccountSyncWorker) {
        worker.cancellation.cancel();
        worker.tasks.wait().await;
        // A manual refresh may still be unwinding; wait for it before closing the connection.
        if let Ok(_cycle) = worker.enter_cycle_gate(&CancellationToken::new()).await {
            self.providers.release(worker.account_id).await;
        }
        tracing::debug!(account = %worker.account_id, "sync worker stopped");
    }

    /// The account service deletes a removed account's data immediately, but a cycle that was already running may have
    /// committed messages, cursors or a status afterwards. No cycle can run any more, so nothing is orphaned now.
    async fn delete_removed_account_data(&self, account_id: AccountId) {
        if let Err(error) = self.cache.delete_account_data(account_id).await {
            tracing::error!(account = %account_id, %error, "deleting the cached data of a removed account failed");
        }
    }

    async fn publish_disabled_statuses(&self, disabled: &[AccountId]) {
        let newly_disabled: Vec<AccountId> = {
            let mut workers = lock(&self.workers);
            workers.known_disabled.retain(|id| disabled.contains(id));
            disabled.iter().copied().filter(|id| workers.known_disabled.insert(*id)).collect()
        };
        for account_id in newly_disabled {
            let mut status =
                self.load_persisted_status(account_id).await.unwrap_or_else(|| AccountRuntimeStatus::new(account_id));
            status.state = AccountConnectionState::Disabled;
            // No schedule, but the retry-not-before time of a failed account is kept for when it is enabled again.
            if status.consecutive_failures <= 0 {
                status.next_scheduled_utc = None;
            }
            self.write_status(&status).await;
            self.events.raise_status_changed(status);
        }
    }

    fn start_loop_if_running(&self, worker: &Arc<AccountSyncWorker>) {
        let running = lock(&self.workers).running;
        if running && !worker.cancellation.is_cancelled() && !worker.loop_started.swap(true, Ordering::SeqCst) {
            let (me, looped) = (self.arc(), worker.clone());
            worker.tasks.spawn(async move { me.run_worker_loop(&looped).await });
        }
    }

    async fn run_worker_loop(&self, worker: &AccountSyncWorker) {
        let cancel = &worker.cancellation;
        while !cancel.is_cancelled() {
            // Provider failures are handled inside a cycle; this protects the loop itself.
            match catch_panic(self.run_worker_step(worker)).await {
                Some(Ok(())) => {}
                Some(Err(error)) if error.is_cancelled() && cancel.is_cancelled() => break,
                fault => {
                    let error = fault.and_then(Result::err).unwrap_or(ApplicationError::Unexpected);
                    tracing::error!(account = %worker.account_id, %error, "sync worker faulted; continuing after a delay");
                    if or_cancelled(cancel, tokio::time::sleep(LOOP_FAULT_DELAY)).await.is_err() {
                        break;
                    }
                }
            }
        }
    }

    async fn run_worker_step(&self, worker: &AccountSyncWorker) -> ApplicationResult<()> {
        let cancel = &worker.cancellation;
        if self.is_paused() {
            if !worker.paused_published.swap(true, Ordering::SeqCst) {
                self.publish_status(worker, with_state(worker.status(), AccountConnectionState::Paused)).await;
            }
            return worker.wait(None, cancel).await;
        }
        if worker.paused_published.swap(false, Ordering::SeqCst) {
            let status = worker.status();
            let state = resting_state(&status, false);
            self.publish_status(worker, with_state(status, state)).await;
        }

        let (status, now) = (worker.status(), self.clock.now_utc());
        // `to_std` fails for a time in the past.
        let due = (status.next_scheduled_utc.unwrap_or(now) - now).to_std().unwrap_or_default();
        if due.is_zero() {
            return self.run_cycle(worker, false, cancel).await;
        }
        let wait = due.min(MAX_SINGLE_WAIT);
        if status.consecutive_failures != 0 {
            // Push replaces the plain timer only while the account is healthy; the backoff applies unchanged.
            return worker.wait(Some(wait), cancel).await;
        }
        if self.wait_for_push(worker, wait, cancel).await?
            && self.wait_for_push_coalescing(worker, cancel).await?
            && !self.is_paused()
        {
            self.run_cycle(worker, false, cancel).await?;
        }
        Ok(())
    }

    /// Waits up to `max_wait` for the next scheduled cycle; true as soon as the server reports a change. The wake signal
    /// ends the wait too. After a push failure the remaining time is waited with the timer, so the poll interval stays the
    /// safety net and a broken push connection is retried at most once per cycle.
    async fn wait_for_push(
        &self,
        worker: &AccountSyncWorker,
        max_wait: Duration,
        cancel: &CancellationToken,
    ) -> ApplicationResult<bool> {
        let settings = worker.settings();
        let lease = match self.providers.acquire_provider(&settings) {
            Ok(lease) if lease.provider().capabilities().has(ProviderCapabilities::PUSH_NOTIFICATIONS) => Some(lease),
            Ok(_) => None,
            Err(error) => {
                // The next cycle reports provider problems; here the timer is enough.
                tracing::debug!(account = %settings.id, category = ?error.category, "no provider for push notifications");
                None
            }
        };
        let Some(lease) = lease else {
            worker.wait(Some(max_wait), cancel).await?;
            return Ok(false);
        };

        let folder_id = if folder_selection::uses_all_folders(&settings) {
            None
        } else {
            let folders = &settings.monitored_folders;
            folders.iter().find(|f| !worker.is_folder_missing(f)).or_else(|| folders.first())
        };
        let push_cancel = cancel.child_token();
        let push = catch_panic(lease.provider().wait_for_changes(folder_id.map(String::as_str), max_wait, &push_cancel));
        let timer = worker.wait(Some(max_wait), cancel);
        tokio::pin!(push, timer);
        let log_failure = |result: Option<ProviderResult<bool>>| match result {
            Some(Ok(_)) => {}
            Some(Err(error)) if error.is_cancelled() => {}
            failure => {
                let category = failure.and_then(Result::err).map(|e| e.category);
                tracing::info!(account = %settings.id, ?category, "waiting for push failed; polling continues on schedule");
            }
        };
        tokio::select! {
            biased;
            result = &mut push => {
                if matches!(result, Some(Ok(true))) {
                    check(cancel)?;
                    return Ok(true);
                }
                // Push is not usable right now or its own deadline passed: wait for the schedule as usual.
                log_failure(result);
                timer.await?;
            }
            waited = &mut timer => {
                // The schedule is due or the worker was woken: end the push wait before the lease is released.
                push_cancel.cancel();
                log_failure(push.await);
                waited?;
            }
        }
        Ok(false)
    }

    /// Waits until [`PUSH_COALESCE_INTERVAL`] has passed since the last attempt, so a server that reports changes
    /// continuously cannot cause back-to-back cycles. False when the worker was woken meanwhile.
    async fn wait_for_push_coalescing(&self, worker: &AccountSyncWorker, cancel: &CancellationToken) -> ApplicationResult<bool> {
        let Some(last) = worker.status().last_attempt_utc else { return Ok(true) };
        let target = add_clamped(last, PUSH_COALESCE_INTERVAL);
        let Ok(remaining) = (target - self.clock.now_utc()).to_std() else { return Ok(true) };
        worker.wait(Some(remaining), cancel).await?;
        Ok(self.clock.now_utc() >= target)
    }

    async fn refresh_worker(&self, worker: &AccountSyncWorker, cancel: &CancellationToken) -> ApplicationResult<()> {
        let linked = LinkedToken::new(&[cancel, &worker.cancellation]);
        match self.run_cycle(worker, true, linked.token()).await {
            Err(error) if error.is_cancelled() && !cancel.is_cancelled() && worker.cancellation.is_cancelled() => {
                tracing::debug!(account = %worker.account_id, "refresh ended: the account was removed or disabled");
                Ok(())
            }
            Err(error) => Err(error),
            Ok(()) => {
                // The schedule changed; let the loop re-evaluate it.
                worker.wake();
                Ok(())
            }
        }
    }

    /// Runs one cycle. When the account's connection is changed meanwhile, the cycle is cancelled (it must not write into
    /// the cache of the new mailbox) and started again with the new settings.
    async fn run_cycle(&self, worker: &AccountSyncWorker, manual: bool, cancel: &CancellationToken) -> ApplicationResult<()> {
        while self.run_cycle_once(worker, manual, cancel).await? {
            tracing::info!(account = %worker.account_id, "synchronization restarts: the connection settings changed");
        }
        Ok(())
    }

    /// True when the cycle was superseded by a connection change and must be run again.
    async fn run_cycle_once(
        &self,
        worker: &AccountSyncWorker,
        manual: bool,
        cancel: &CancellationToken,
    ) -> ApplicationResult<bool> {
        let mut progress = CycleProgress::default();
        let ending = self.run_gated_cycle(worker, manual, cancel, &mut progress).await;
        match ending {
            Err(error) => {
                if error.is_cancelled() && !progress.newly_discovered.is_empty() {
                    self.report_cancelled_cycle(worker.account_id, &progress, cancel).await;
                }
                Err(error)
            }
            Ok(CycleEnding::NotRun) => Ok(false),
            Ok(CycleEnding::Void) => Ok(true),
            Ok(CycleEnding::Superseded) => {
                // Same mailbox (port or security changed): the committed pages stay in the cache.
                if !progress.newly_discovered.is_empty() {
                    self.report_cancelled_cycle(worker.account_id, &progress, cancel).await;
                }
                Ok(true)
            }
            Ok(CycleEnding::Finished { status, error }) => {
                // Raised after the gates are released, so handlers may safely trigger new work. Processors (rules) run
                // before SyncCompleted, so notification handlers see their results.
                self.events.raise_status_changed(status);
                let success = error.is_none();
                self.run_cycle_processors(progress.to_report(worker.account_id, success), cancel).await;
                self.events.raise_completed(progress.to_event(worker.account_id, success, error));
                Ok(false)
            }
        }
    }

    async fn run_gated_cycle(
        &self,
        worker: &AccountSyncWorker,
        manual: bool,
        cancel: &CancellationToken,
        progress: &mut CycleProgress,
    ) -> ApplicationResult<CycleEnding> {
        let _cycle = worker.enter_cycle_gate(cancel).await?;
        if !manual && self.is_paused() {
            return Ok(CycleEnding::NotRun);
        }
        let limiter = lock(&self.limiter).clone();
        let _slot = or_cancelled(cancel, limiter.acquire()).await?;
        if !manual && self.is_paused() {
            return Ok(CycleEnding::NotRun);
        }

        let entry = self.sync_gate.enter_cycle(worker.account_id, cancel).await?;
        let linked = LinkedToken::new(&[cancel, &entry.superseded]);
        let result = async {
            if !self.ensure_current_settings(worker, entry.version).await? {
                return Ok(CycleEnding::NotRun);
            }
            progress.is_listing_after_reset = entry.is_listing_after_reset();
            let ending = self.execute_cycle(worker, progress, &linked).await?;
            if matches!(ending, CycleEnding::Finished { error: None, .. }) && !progress.has_unfinished_initial_listing {
                entry.complete_listing_after_reset();
            }
            Ok(ending)
        }
        .await;

        if entry.superseded.is_cancelled() && entry.is_mailbox_reset_requested() {
            // Whatever the cycle found belongs to the old mailbox, whose cached data is deleted next.
            check(cancel)?;
            return Ok(CycleEnding::Void);
        }
        match result {
            Err(ApplicationError::Cancelled) if entry.superseded.is_cancelled() && !cancel.is_cancelled() => {
                Ok(CycleEnding::Superseded)
            }
            result => result,
        }
    }

    /// Pages committed before the cancellation are no longer "new" in the next cycle, so they must be reported now or
    /// their notification and their rule actions (deferred by the processors) are lost for good.
    async fn report_cancelled_cycle(&self, account_id: AccountId, progress: &CycleProgress, cancel: &CancellationToken) {
        self.run_cycle_processors(progress.to_report(account_id, false), cancel).await;
        self.events.raise_completed(progress.to_event(account_id, false, None));
    }

    /// The account service changes a connection before this coordinator has reloaded the accounts. A worker with older
    /// settings reads the current ones here, so it never synchronizes the old mailbox into the reset cache. False when the
    /// account is no longer enabled; the pending reload stops the worker.
    async fn ensure_current_settings(&self, worker: &AccountSyncWorker, version: AccountSyncVersion) -> ApplicationResult<bool> {
        if worker.version() == version {
            return Ok(true);
        }
        let accounts = self.accounts.get_accounts().await?;
        let now = self.clock.now_utc();
        match accounts.into_iter().find(|a| a.id == worker.account_id && a.is_enabled) {
            Some(settings) => {
                worker.adopt_connection(settings, version, self.is_paused(), now);
                Ok(true)
            }
            None => {
                worker.set_next_scheduled(add_clamped(now, LOOP_FAULT_DELAY));
                Ok(false)
            }
        }
    }

    async fn run_cycle_processors(&self, report: SyncCycleReport, cancel: &CancellationToken) {
        for processor in self.events.processors() {
            match catch_panic(processor.process_cycle(&report, cancel)).await {
                Some(Ok(())) => {}
                Some(Err(error)) if error.is_cancelled() && cancel.is_cancelled() => {
                    // The cycle's results are still announced; the caller observes the cancellation itself.
                    tracing::debug!(account = %report.account_id, "post-cycle processing was cancelled");
                    return;
                }
                failure => {
                    let error = failure.and_then(Result::err).unwrap_or(ApplicationError::Unexpected);
                    tracing::error!(account = %report.account_id, %error, "post-cycle processing failed");
                }
            }
        }
    }

    async fn execute_cycle(
        &self,
        worker: &AccountSyncWorker,
        progress: &mut CycleProgress,
        cancel: &LinkedToken,
    ) -> ApplicationResult<CycleEnding> {
        let settings = worker.settings();
        let previous = worker.status();
        let started_at = self.clock.now_utc();
        let mut synchronizing = with_state(previous.clone(), AccountConnectionState::Synchronizing);
        synchronizing.last_attempt_utc = Some(started_at);
        self.publish_status(worker, synchronizing).await;

        // A cancellation counts only when this cycle's token was cancelled; otherwise it is a failure like any other.
        let synchronized = catch_panic(self.synchronize_account(&settings, progress, cancel))
            .await
            .unwrap_or_else(|| Err(ProviderError::new(ProviderErrorCategory::Unknown, "Unexpected error (panic).").into()));
        let mut status = previous.clone();
        status.last_attempt_utc = Some(started_at);
        match synchronized {
            Ok(missing) => {
                let completed_at = self.clock.now_utc();
                let next = add_clamped(started_at, effective_poll_interval(&settings));
                status.state = resting_state(&AccountRuntimeStatus::new(settings.id), self.is_paused());
                status.authentication = AuthenticationStatus::Valid;
                status.last_success_utc = Some(completed_at);
                status.next_scheduled_utc = Some(next.max(add_clamped(completed_at, MINIMUM_RETRY_DELAY)));
                status.last_error = (!missing.is_empty()).then(|| missing_folders_notice(missing.len()));
                status.consecutive_failures = 0;
                worker.set_missing_folders(missing);
                self.persist_status(worker, status.clone()).await;
                let new_messages = progress.newly_discovered.len();
                tracing::info!(account = %settings.id, new_messages, "synchronization succeeded");
                Ok(CycleEnding::Finished { status, error: None })
            }
            Err(ApplicationError::Cancelled) if cancel.is_cancelled() => {
                // Shutdown, account removal, a connection change or an aborted manual refresh; not an error. A stopping
                // worker is going away, otherwise the state before the cycle is restored.
                if !worker.cancellation.is_cancelled() {
                    let state = resting_state(&previous, self.is_paused());
                    self.publish_status(worker, with_state(previous, state)).await;
                }
                Err(ApplicationError::Cancelled)
            }
            Err(error) => {
                let failure = self.classify_failure(error, &settings, &previous);
                status.state = AccountConnectionState::Error;
                status.authentication = failure.authentication;
                status.next_scheduled_utc = Some(add_clamped(self.clock.now_utc(), failure.retry_delay));
                status.last_error = Some(failure.last_error.clone());
                status.consecutive_failures = previous.consecutive_failures.saturating_add(1);
                self.persist_status(worker, status.clone()).await;
                tracing::warn!(account = %settings.id, category = ?failure.category, retry_delay = ?failure.retry_delay,
                    failures = status.consecutive_failures, "synchronization failed");
                // Messages applied before the failure are already cached and are still reported.
                Ok(CycleEnding::Finished { status, error: Some(failure.last_error) })
            }
        }
    }

    /// Synchronizes every scope; returns the selected folders that do not exist on the server.
    async fn synchronize_account(
        &self,
        settings: &AccountSettings,
        progress: &mut CycleProgress,
        cancel: &LinkedToken,
    ) -> ApplicationResult<HashSet<String>> {
        let lease = self.providers.acquire_provider(settings)?;
        let provider = lease.provider();
        let discovered = folder_selection::uses_all_folders(settings);
        let scopes: Vec<Option<String>> = if discovered {
            self.discover_scopes(provider, settings, cancel).await?
        } else if settings.monitored_folders.is_empty() {
            vec![None]
        } else {
            distinct(settings.monitored_folders.iter().cloned().map(Some))
        };

        // The scope list is authoritative now: folders that left the monitored set (settings changed, or a discovered
        // folder vanished) must not keep their cached messages in the account views.
        cancel.check()?;
        let retained = distinct(scopes.iter().map(|s| s.clone().unwrap_or_else(|| INBOX_SCOPE_ID.to_owned())));
        self.cache.retain_scopes(settings.id, &retained).await?;

        let mut missing = HashSet::new();
        for scope in &scopes {
            let result = self.synchronize_scope(provider, settings.id, scope.as_deref(), progress, cancel).await;
            let (Err(ApplicationError::Provider(error)), Some(folder_id)) = (&result, scope) else {
                result?;
                continue;
            };
            use ProviderErrorCategory as C;
            if !discovered && error.category == C::NotFound && missing.len() < scopes.len() - 1 {
                // A folder the user selected no longer exists on the server. The others are still checked and the status
                // names the problem; only when every selected folder is missing does the cycle fail.
                missing.insert(folder_id.clone());
                tracing::warn!(account = %settings.id, "a selected folder does not exist on the server and was skipped");
            } else if discovered && matches!(error.category, C::NotFound | C::Protocol | C::NotSupported) {
                // A discovered folder can be a non-selectable parent or vanish meanwhile. Connection, authentication and
                // throttling failures still end the cycle.
                tracing::info!(account = %settings.id, category = ?error.category, "a discovered folder was skipped");
            } else {
                result?;
            }
        }
        Ok(missing)
    }

    /// "Monitor all folders": the request identifiers of the monitored folders (`None` = inbox), or just the inbox when
    /// nothing qualifies.
    async fn discover_scopes(
        &self,
        provider: &dyn MailProvider,
        settings: &AccountSettings,
        cancel: &LinkedToken,
    ) -> ApplicationResult<Vec<Option<String>>> {
        let folders = cancelled_or(provider.get_folders(cancel.token()).await, cancel)?;
        let selection = folder_selection::select(settings, &folders);
        if selection.truncated {
            tracing::warn!(account = %settings.id, candidates = selection.candidates, limit = folder_selection::MAX_FOLDERS,
                "too many folders qualify for monitoring; only the first ones are monitored");
        }
        let mut scopes =
            distinct(selection.folders.iter().map(|f| folder_selection::request_folder_id(settings, f).map(str::to_owned)));
        if scopes.is_empty() {
            scopes.push(None);
        }
        Ok(scopes)
    }

    /// Synchronizes one scope, following pages and recovering once from an invalid cursor. Whether the scope is still in
    /// its initial listing is read from the stored cursor before the provider is called and written with every page, so
    /// messages of an initial listing are recognized as such even when it spans several pages, cycles or failures.
    async fn synchronize_scope(
        &self,
        provider: &dyn MailProvider,
        account_id: AccountId,
        folder_id: Option<&str>,
        progress: &mut CycleProgress,
        cancel: &LinkedToken,
    ) -> ApplicationResult<()> {
        let scope = folder_id.unwrap_or(INBOX_SCOPE_ID);
        cancel.check()?;
        let (mut cursor, mut listed) = scope_cursor::decode(self.cache.get_cursor(account_id, scope).await?);
        progress.was_initial_sync |= !listed;
        // Constant during the scope except after an invalid cursor.
        let mut initial = !listed;
        let mut restarted = false;
        for _ in 0..MAX_PAGES_PER_SCOPE {
            let request = SyncRequest {
                folder_id: folder_id.map(str::to_owned),
                cursor: cursor.clone(),
                initial_message_limit: INITIAL_MESSAGE_LIMIT,
            };
            let mut result = cancelled_or(provider.synchronize(&request, cancel.token()).await, cancel)?;
            let (kind, has_more, next_cursor) = (result.kind, result.has_more, result.next_cursor.clone());
            if kind != SyncResultKind::CursorInvalid {
                // The last page of an initial listing completes it; the marker is committed with that page.
                result.next_cursor = scope_cursor::encode(next_cursor.as_deref(), listed || !has_more);
            }
            let reported: Vec<MessageKey> = keys_of(&result.upserts, progress.changed_capacity(result.upserts.len()));
            cancel.check()?;
            let applied = self.cache.apply_sync_result(account_id, scope, result).await?;
            progress.add(&applied.newly_discovered, initial);
            progress.add_changed(reported, &applied.newly_discovered);
            if !initial && !applied.newly_discovered.is_empty() {
                // Existing content found by an initial listing or a resynchronization is never new. A failure only loses
                // the marker; the cycle's changes are already committed.
                if let Err(error) = self.cache.mark_new(&applied.newly_discovered).await {
                    tracing::warn!(account = %account_id, %error, "flagging newly discovered messages as new failed");
                }
            }

            if kind == SyncResultKind::CursorInvalid {
                if restarted || cursor.is_none() {
                    return Err(protocol_error(
                        "The server rejected the synchronization state again after a full resynchronization.",
                    ));
                }
                // Controlled full resynchronization: the cache already cleared the cursor together with the "initial
                // listing completed" marker. It is treated as a new initial listing: when the provider re-keys messages
                // (an IMAP UIDVALIDITY change) every message is "newly discovered", and announcing them would flood the
                // user with old mail. Messages arriving exactly during the reset may therefore not be announced.
                tracing::warn!(account = %account_id, "the synchronization cursor is invalid; resynchronizing fully");
                (restarted, cursor, listed, initial) = (true, None, false, true);
                progress.was_initial_sync = true;
                continue;
            }
            if !has_more {
                return Ok(());
            }
            if next_cursor.is_none() || next_cursor == cursor {
                return Err(protocol_error("The server reported more changes without a usable continuation cursor."));
            }
            cursor = next_cursor;
        }
        tracing::warn!(account = %account_id, limit = MAX_PAGES_PER_SCOPE, "page limit reached; continuing in the next cycle");
        progress.has_unfinished_initial_listing |= initial;
        Ok(())
    }

    fn classify_failure(
        &self,
        error: ApplicationError,
        settings: &AccountSettings,
        previous: &AccountRuntimeStatus,
    ) -> FailureDecision {
        let (category, message, retry_after) = match error {
            // A cancellation nobody asked for.
            ApplicationError::Provider(e) if e.is_cancelled() => {
                (ProviderErrorCategory::Unknown, "Unexpected error (Cancelled).".to_owned(), None)
            }
            ApplicationError::Provider(e) => (e.category, e.message, e.retry_after),
            ApplicationError::Secret(_) => {
                (ProviderErrorCategory::CredentialStoreUnavailable, "The credential store is unavailable.".to_owned(), None)
            }
            // Other texts may contain local details; only the kind is reported.
            ApplicationError::Storage(_) => (ProviderErrorCategory::Unknown, "Unexpected error (StorageError).".to_owned(), None),
            ApplicationError::Configuration(_) => {
                (ProviderErrorCategory::Unknown, "Unexpected error (ConfigurationError).".to_owned(), None)
            }
            _ => (ProviderErrorCategory::Unknown, "Unexpected error.".to_owned(), None),
        };

        use ProviderErrorCategory as C;
        let (retry_delay, authentication) = match category {
            C::AuthenticationFailed | C::PolicyBlocked | C::CredentialStoreUnavailable | C::TlsFailure | C::Configuration => {
                // Retrying does not help until the user acts; do not hammer the server.
                let authentication = match category {
                    C::AuthenticationFailed => AuthenticationStatus::InteractionRequired,
                    C::PolicyBlocked => AuthenticationStatus::BlockedByPolicy,
                    C::CredentialStoreUnavailable => AuthenticationStatus::CredentialStoreUnavailable,
                    _ => AuthenticationStatus::Unknown,
                };
                (effective_poll_interval(settings).max(NON_RETRYABLE_FAILURE_DELAY), authentication)
            }
            _ => {
                let backoff = compute_backoff(previous.consecutive_failures.saturating_add(1), (self.jitter)());
                // Server values are untrusted: a huge Retry-After must not suspend the account for days.
                let requested = retry_after.unwrap_or_default().min(MAX_SERVER_RETRY_DELAY);
                (backoff.max(requested), previous.authentication)
            }
        };
        FailureDecision { category, retry_delay, authentication, last_error: format_last_error(category, &message) }
    }

    async fn publish_status(&self, worker: &AccountSyncWorker, status: AccountRuntimeStatus) {
        self.persist_status(worker, status.clone()).await;
        self.events.raise_status_changed(status);
    }

    async fn persist_status(&self, worker: &AccountSyncWorker, status: AccountRuntimeStatus) {
        worker.set_status(status.clone());
        self.write_status(&status).await;
    }

    async fn write_status(&self, status: &AccountRuntimeStatus) {
        if let Err(error) = self.cache.set_status(status).await {
            tracing::warn!(account = %status.account_id, %error, "persisting the status failed");
        }
    }
}

impl Drop for SyncCoordinator {
    fn drop(&mut self) {
        self.lifetime.cancel();
    }
}

/// The constructor arguments, grouped for tests that inject the jitter.
pub(crate) struct CoordinatorParts {
    pub accounts: Arc<AccountService>,
    pub configuration_store: Arc<dyn ConfigurationStore>,
    pub cache: Arc<dyn MailboxCache>,
    pub providers: Arc<MailProviderRegistry>,
    pub clock: Arc<dyn Clock>,
    pub sync_gate: Arc<AccountSyncGate>,
    pub events: Arc<SyncEvents>,
}

enum CycleEnding {
    /// Paused, or the account is no longer enabled.
    NotRun,
    /// The connection changed; the results belong to a mailbox whose cached data is deleted.
    Void,
    /// The connection changed, the mailbox is the same.
    Superseded,
    Finished {
        status: AccountRuntimeStatus,
        error: Option<String>,
    },
}

struct FailureDecision {
    category: ProviderErrorCategory,
    retry_delay: Duration,
    authentication: AuthenticationStatus,
    last_error: String,
}

/// What a cycle has committed so far; survives failures and cancellation of the cycle.
#[derive(Default)]
struct CycleProgress {
    newly_discovered: Vec<MessageKey>,
    initial: Vec<MessageKey>,
    changed: Vec<MessageKey>,
    changed_set: HashSet<MessageKey>,
    was_initial_sync: bool,
    /// The account was switched to another mailbox, which this cycle lists for the first time.
    is_listing_after_reset: bool,
    /// An initial listing stopped at the page limit and continues in the next cycle.
    has_unfinished_initial_listing: bool,
}

impl CycleProgress {
    fn add(&mut self, discovered: &[MessageKey], initial_listing: bool) {
        self.newly_discovered.extend_from_slice(discovered);
        if initial_listing {
            self.initial.extend_from_slice(discovered);
        }
    }

    /// Upserts worth remembering: none once the bound is reached.
    fn changed_capacity(&self, upserts: usize) -> usize {
        if self.changed.len() >= MAX_CHANGED_TRACKED { 0 } else { upserts }
    }

    fn add_changed(&mut self, reported: Vec<MessageKey>, discovered: &[MessageKey]) {
        let discovered: HashSet<&MessageKey> = discovered.iter().collect();
        for key in reported {
            if self.changed.len() >= MAX_CHANGED_TRACKED {
                break;
            }
            if !discovered.contains(&key) && self.changed_set.insert(key.clone()) {
                self.changed.push(key);
            }
        }
    }

    fn to_report(&self, account_id: AccountId, success: bool) -> SyncCycleReport {
        let discovered: HashSet<&MessageKey> = self.newly_discovered.iter().collect();
        SyncCycleReport {
            account_id,
            success,
            newly_discovered: self.newly_discovered.clone(),
            discovered_by_initial_sync: self.initial.clone(),
            changed: self.changed.iter().filter(|k| !discovered.contains(k)).cloned().collect(),
        }
    }

    fn to_event(&self, account_id: AccountId, success: bool, error: Option<String>) -> SyncCompleted {
        SyncCompleted {
            account_id,
            success,
            newly_discovered: self.newly_discovered.clone(),
            discovered_by_initial_sync: self.initial.clone(),
            was_initial_sync: self.was_initial_sync,
            is_listing_after_reset: self.is_listing_after_reset,
            error,
        }
    }
}

/// Maps a provider's "cancelled" to this crate's only when the token really was cancelled.
fn cancelled_or<T>(result: ProviderResult<T>, cancel: &LinkedToken) -> ApplicationResult<T> {
    result.map_err(|error| if error.is_cancelled() && cancel.is_cancelled() { ApplicationError::Cancelled } else { error.into() })
}

fn protocol_error(message: &str) -> ApplicationError {
    ProviderError::new(ProviderErrorCategory::Protocol, message).into()
}

fn keys_of(summaries: &[MessageSummary], limit: usize) -> Vec<MessageKey> {
    summaries.iter().take(limit).map(|s| s.key.clone()).collect()
}

/// Removes duplicates and keeps the order.
fn distinct<T: Clone + Eq + std::hash::Hash>(items: impl Iterator<Item = T>) -> Vec<T> {
    let mut seen = HashSet::new();
    items.filter(|item| seen.insert(item.clone())).collect()
}

fn with_state(mut status: AccountRuntimeStatus, state: AccountConnectionState) -> AccountRuntimeStatus {
    status.state = state;
    status
}

/// The state of an account while no cycle runs.
fn resting_state(status: &AccountRuntimeStatus, paused: bool) -> AccountConnectionState {
    if paused {
        AccountConnectionState::Paused
    } else if status.consecutive_failures > 0 {
        AccountConnectionState::Error
    } else {
        AccountConnectionState::Idle
    }
}

fn effective_poll_interval(settings: &AccountSettings) -> Duration {
    settings.poll_interval.max(MINIMUM_POLL_INTERVAL)
}

fn effective_concurrency(configured: i32) -> usize {
    configured.clamp(1, 64) as usize
}

/// Jitter only spreads retries over time; it has no security purpose.
fn random_jitter() -> f64 {
    // The low 32 bits of a version 4 UUID are random.
    f64::from(uuid::Uuid::new_v4().as_u128() as u32) / (f64::from(u32::MAX) + 1.0)
}

/// Exponential backoff with full jitter: uniform in [0, min(cap, base * 2^(n-1))], at least one second.
pub(crate) fn compute_backoff(consecutive_failures: i32, jitter: f64) -> Duration {
    let exponent = consecutive_failures.saturating_sub(1).clamp(0, 20) as u32;
    let ceiling = BACKOFF_BASE.saturating_mul(1 << exponent).min(BACKOFF_CAP);
    ceiling.mul_f64(jitter.clamp(0.0, 1.0)).max(MINIMUM_RETRY_DELAY)
}

/// Adds without overflowing; saturates at the last time the .NET application and the database can represent.
pub(crate) fn add_clamped(value: DateTime<Utc>, delay: Duration) -> DateTime<Utc> {
    let last = Utc.with_ymd_and_hms(9999, 12, 31, 23, 59, 59).unwrap();
    chrono::Duration::from_std(delay).ok().and_then(|d| value.checked_add_signed(d)).map_or(last, |sum| sum.min(last))
}

fn missing_folders_notice(count: usize) -> String {
    format!("{:?}: {count} selected folder(s) do not exist on the server.", ProviderErrorCategory::NotFound)
}

/// "Category: detail", without control characters and bounded.
pub(crate) fn format_last_error(category: ProviderErrorCategory, message: &str) -> String {
    let cleaned: String = message.chars().filter(|c| !c.is_control()).collect();
    let cleaned = cleaned.trim();
    let ellipsis = if utf16_len(cleaned) > MAX_LAST_ERROR_LENGTH { "…" } else { "" };
    format!("{category:?}: {}{ellipsis}", utf16_prefix(cleaned, MAX_LAST_ERROR_LENGTH))
}

/// Splits a [`AccountRuntimeStatus::last_error`] into its category, which the UI localizes, and the untranslated detail.
/// `None` when the text does not start with a known category name.
pub fn try_parse_last_error(last_error: Option<&str>) -> Option<(ProviderErrorCategory, String)> {
    use ProviderErrorCategory as C;
    const CATEGORIES: [ProviderErrorCategory; 12] = [
        C::Unknown,
        C::Network,
        C::TlsFailure,
        C::AuthenticationFailed,
        C::PolicyBlocked,
        C::Throttled,
        C::Protocol,
        C::NotFound,
        C::NotSupported,
        C::LimitExceeded,
        C::CredentialStoreUnavailable,
        C::Configuration,
    ];
    let (name, detail) = last_error?.split_once(':')?;
    let category = CATEGORIES.into_iter().find(|c| format!("{c:?}") == name)?;
    Some((category, detail.trim().to_owned()))
}

/// True when the last check succeeded, but a folder the user selected does not exist on the server
/// ([`AccountRuntimeStatus::last_error`] then holds a notice instead of a failure).
pub fn has_missing_folders(status: &AccountRuntimeStatus) -> bool {
    status.consecutive_failures == 0
        && status.state != AccountConnectionState::Error
        && matches!(try_parse_last_error(status.last_error.as_deref()), Some((ProviderErrorCategory::NotFound, _)))
}
