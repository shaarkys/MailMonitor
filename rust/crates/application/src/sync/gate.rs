use crate::{
    error::ApplicationResult,
    internal::{HandlerList, HandlerRegistration, lock, or_cancelled},
};
use mailmonitor_core::accounts::AccountId;
use std::{
    collections::HashMap,
    sync::{Arc, Mutex, Weak},
};
use tokio::sync::{OwnedSemaphorePermit, Semaphore};
use tokio_util::sync::CancellationToken;

/// How often an account's connection was changed and its cached mailbox was reset in this process. A worker whose version
/// is older than the gate's must reload the account settings before its next cycle.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub(crate) struct AccountSyncVersion {
    pub connection: u32,
    pub mailbox: u32,
}

/// The cached mailbox of an account was reset: message keys known before belong to another mailbox. Called before new
/// cycles start; must be short.
pub(crate) trait MailboxResetHandler: Send + Sync {
    fn on_mailbox_reset(&self, account_id: AccountId);
}

/// Coordinates synchronization cycles with changes of an account's connection. The account service blocks cycles while it
/// resets the cache and saves new connection settings; that cancels a running cycle and waits for its end, so a cycle with
/// the old settings can never write into the reset cache. Share one instance.
pub struct AccountSyncGate {
    states: Mutex<HashMap<AccountId, Arc<AccountState>>>,
    reset_handlers: Arc<HandlerList<dyn MailboxResetHandler>>,
}

struct AccountState {
    semaphore: Arc<Semaphore>,
    data: Mutex<StateData>,
}

#[derive(Default)]
struct StateData {
    running: Option<CancellationToken>,
    blockers: u32,
    reset_requested: bool,
    version: AccountSyncVersion,
    /// The mailbox was reset and has not been listed completely since.
    listing_after_reset: bool,
}

impl Default for AccountSyncGate {
    fn default() -> Self {
        Self::new()
    }
}

impl AccountSyncGate {
    /// Creates an open gate.
    pub fn new() -> Self {
        Self { states: Default::default(), reset_handlers: HandlerList::new() }
    }

    pub(crate) fn add_mailbox_reset_handler(&self, handler: Weak<dyn MailboxResetHandler>) -> HandlerRegistration {
        self.reset_handlers.add(handler)
    }

    /// The current versions; accounts that never changed are missing or have the default version.
    pub(crate) fn snapshot_versions(&self) -> HashMap<AccountId, AccountSyncVersion> {
        lock(&self.states).iter().map(|(id, state)| (*id, lock(&state.data).version)).collect()
    }

    pub(crate) fn version(&self, account_id: AccountId) -> AccountSyncVersion {
        lock(&self.states).get(&account_id).map(|state| lock(&state.data).version).unwrap_or_default()
    }

    fn state(&self, account_id: AccountId) -> Arc<AccountState> {
        lock(&self.states)
            .entry(account_id)
            .or_insert_with(|| Arc::new(AccountState { semaphore: Arc::new(Semaphore::new(1)), data: Default::default() }))
            .clone()
    }

    /// Starts a cycle; waits while the account is blocked. Drop the entry when the cycle has ended.
    pub(crate) async fn enter_cycle(&self, account_id: AccountId, cancel: &CancellationToken) -> ApplicationResult<CycleEntry> {
        let state = self.state(account_id);
        let permit = acquire(&state, cancel).await?;
        let superseded = CancellationToken::new();
        let version = {
            let mut data = lock(&state.data);
            data.running = Some(superseded.clone());
            if data.blockers > 0 {
                // A blocker is already waiting behind this cycle.
                superseded.cancel();
            }
            data.version
        };
        Ok(CycleEntry { superseded, version, state, _permit: permit })
    }

    /// Cancels the running cycle, waits for its end and keeps new cycles from starting until the entry is dropped.
    /// `resets_mailbox`: the cache is about to be reset, so the results of the cancelled cycle are void.
    pub(crate) async fn block(
        &self,
        account_id: AccountId,
        resets_mailbox: bool,
        cancel: &CancellationToken,
    ) -> ApplicationResult<BlockEntry> {
        let state = self.state(account_id);
        let running = {
            let mut data = lock(&state.data);
            data.blockers += 1;
            data.reset_requested |= resets_mailbox;
            data.running.clone()
        };
        // Created before waiting: dropping it ends the block, also when waiting is cancelled.
        let mut entry = BlockEntry {
            account_id,
            state,
            reset_handlers: self.reset_handlers.clone(),
            connection_changed: false,
            mailbox_reset: false,
            permit: None,
        };
        if let Some(running) = running {
            running.cancel();
        }
        entry.permit = Some(acquire(&entry.state, cancel).await?);
        Ok(entry)
    }
}

async fn acquire(state: &AccountState, cancel: &CancellationToken) -> ApplicationResult<OwnedSemaphorePermit> {
    Ok(or_cancelled(cancel, state.semaphore.clone().acquire_owned()).await?.expect("the semaphore is never closed"))
}

/// A running cycle.
pub(crate) struct CycleEntry {
    /// Cancelled when the connection of the account is about to change.
    pub superseded: CancellationToken,
    /// The version the cycle's settings must have.
    pub version: AccountSyncVersion,
    state: Arc<AccountState>,
    _permit: OwnedSemaphorePermit,
}

impl CycleEntry {
    /// The cycle was superseded by a change that resets the cached mailbox.
    pub fn is_mailbox_reset_requested(&self) -> bool {
        lock(&self.state.data).reset_requested
    }

    /// The mailbox was reset because its connection changed, and no cycle has listed it completely since.
    pub fn is_listing_after_reset(&self) -> bool {
        lock(&self.state.data).listing_after_reset
    }

    /// The cycle listed the mailbox completely.
    pub fn complete_listing_after_reset(&self) {
        lock(&self.state.data).listing_after_reset = false;
    }
}

impl Drop for CycleEntry {
    fn drop(&mut self) {
        // The permit is released after this.
        lock(&self.state.data).running = None;
    }
}

/// Holds cycles of the account back. The new versions become visible when it is dropped.
pub(crate) struct BlockEntry {
    account_id: AccountId,
    state: Arc<AccountState>,
    reset_handlers: Arc<HandlerList<dyn MailboxResetHandler>>,
    connection_changed: bool,
    mailbox_reset: bool,
    permit: Option<OwnedSemaphorePermit>,
}

impl BlockEntry {
    /// New connection settings were saved.
    pub fn mark_connection_changed(&mut self) {
        self.connection_changed = true;
    }

    /// The cached mailbox was (or may have been) deleted.
    pub fn mark_mailbox_reset(&mut self) {
        self.mailbox_reset = true;
    }
}

impl Drop for BlockEntry {
    fn drop(&mut self) {
        {
            let mut data = lock(&self.state.data);
            if self.connection_changed || self.mailbox_reset {
                data.version.connection += 1;
                data.version.mailbox += u32::from(self.mailbox_reset);
                data.listing_after_reset |= self.mailbox_reset;
            }
            data.blockers -= 1;
            if data.blockers == 0 {
                data.reset_requested = false;
            }
        }
        if self.mailbox_reset {
            for handler in self.reset_handlers.snapshot() {
                handler.on_mailbox_reset(self.account_id);
            }
        }
        // Cycles may start now.
        self.permit = None;
    }
}
