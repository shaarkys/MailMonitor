use crate::{
    error::ApplicationResult,
    internal::{HandlerList, HandlerRegistration},
};
use async_trait::async_trait;
use mailmonitor_core::{
    accounts::{AccountId, AccountRuntimeStatus},
    messages::MessageKey,
};
use std::sync::{Arc, Weak};
use tokio::sync::broadcast;
use tokio_util::sync::CancellationToken;

/// A finished synchronization cycle; also raised for a failed or cancelled cycle that had committed new messages.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct SyncCompleted {
    /// The synchronized account.
    pub account_id: AccountId,
    /// The cycle completed.
    pub success: bool,
    /// Messages seen for the first time in this cycle (not necessarily unread).
    pub newly_discovered: Vec<MessageKey>,
    /// The part of `newly_discovered` that came from a scope's initial listing: existing content, not new mail.
    pub discovered_by_initial_sync: Vec<MessageKey>,
    /// At least one scope was in its initial listing during this cycle.
    pub was_initial_sync: bool,
    /// The account was switched to another mailbox, which is being listed; its content is never announced.
    pub is_listing_after_reset: bool,
    /// Sanitized error of a failed cycle; `None` on success and for a cancelled cycle.
    pub error: Option<String>,
}

/// What one finished cycle of one account committed to the cache.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct SyncCycleReport {
    /// The synchronized account.
    pub account_id: AccountId,
    /// False when the cycle failed or was cancelled after committing some changes.
    pub success: bool,
    /// Messages seen for the first time in this cycle.
    pub newly_discovered: Vec<MessageKey>,
    /// The part of `newly_discovered` that came from a scope's initial listing.
    pub discovered_by_initial_sync: Vec<MessageKey>,
    /// Already cached messages whose metadata the server reported again (bounded).
    pub changed: Vec<MessageKey>,
}

/// Work that runs after a cycle's changes are committed and before [`SyncCompleted`] is raised (rules before
/// notifications). It is called without any gate held, so it may execute message operations. Errors are logged. For a
/// cancelled cycle the token is already cancelled: only remember what must be done later.
#[async_trait]
pub trait SyncCycleProcessor: Send + Sync {
    /// Processes one report.
    async fn process_cycle(&self, report: &SyncCycleReport, cancel: &CancellationToken) -> ApplicationResult<()>;
}

/// Called for every [`SyncCompleted`] in order and without loss (unlike the broadcast channel). Must return quickly.
pub trait SyncCompletedHandler: Send + Sync {
    /// Handles one event.
    fn on_sync_completed(&self, event: &Arc<SyncCompleted>);
}

/// Connects the sync coordinator with the services that react to cycles. Share one instance.
pub struct SyncEvents {
    processors: Arc<HandlerList<dyn SyncCycleProcessor>>,
    handlers: Arc<HandlerList<dyn SyncCompletedHandler>>,
    completed: broadcast::Sender<Arc<SyncCompleted>>,
    status: broadcast::Sender<AccountRuntimeStatus>,
}

impl SyncEvents {
    /// Creates a hub without handlers.
    pub fn new() -> Arc<Self> {
        Arc::new(Self {
            processors: HandlerList::new(),
            handlers: HandlerList::new(),
            completed: broadcast::channel(256).0,
            status: broadcast::channel(1024).0,
        })
    }

    /// Adds a processor until the registration is dropped. The processor is held weakly.
    pub fn add_cycle_processor(&self, processor: Weak<dyn SyncCycleProcessor>) -> HandlerRegistration {
        self.processors.add(processor)
    }

    /// Adds a handler until the registration is dropped. The handler is held weakly.
    pub fn add_completed_handler(&self, handler: Weak<dyn SyncCompletedHandler>) -> HandlerRegistration {
        self.handlers.add(handler)
    }

    /// Finished cycles, for the UI. A slow receiver loses events.
    pub fn subscribe_sync_completed(&self) -> broadcast::Receiver<Arc<SyncCompleted>> {
        self.completed.subscribe()
    }

    /// Runtime status changes of every account, for the UI. A slow receiver loses events.
    pub fn subscribe_status_changed(&self) -> broadcast::Receiver<AccountRuntimeStatus> {
        self.status.subscribe()
    }

    pub(crate) fn processors(&self) -> Vec<Arc<dyn SyncCycleProcessor>> {
        self.processors.snapshot()
    }

    pub(crate) fn raise_completed(&self, event: SyncCompleted) {
        let event = Arc::new(event);
        for handler in self.handlers.snapshot() {
            handler.on_sync_completed(&event);
        }
        let _ = self.completed.send(event);
    }

    pub(crate) fn raise_status_changed(&self, status: AccountRuntimeStatus) {
        let _ = self.status.send(status);
    }
}
