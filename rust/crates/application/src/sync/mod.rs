//! Background monitoring of the accounts.
mod coordinator;
mod events;
pub(crate) mod gate;
pub mod monitored_folder_selection;
pub(crate) mod scope_cursor;
mod worker;

pub use crate::internal::HandlerRegistration;
pub use coordinator::{INBOX_SCOPE_ID, SyncCoordinator, has_missing_folders, try_parse_last_error};
pub use events::{SyncCompleted, SyncCompletedHandler, SyncCycleProcessor, SyncCycleReport, SyncEvents};
pub use gate::AccountSyncGate;

#[cfg(test)]
pub(crate) use coordinator::{
    BACKOFF_CAP, MAX_PAGES_PER_SCOPE, MAX_SERVER_RETRY_DELAY, MINIMUM_RETRY_DELAY, PUSH_COALESCE_INTERVAL, add_clamped,
    compute_backoff, format_last_error,
};

/// A coordinator over the test services with a fixed jitter.
#[cfg(test)]
pub(crate) fn test_coordinator(world: &crate::testing::World) -> std::sync::Arc<SyncCoordinator> {
    let parts = coordinator::CoordinatorParts {
        accounts: world.accounts.clone(),
        configuration_store: world.store.clone(),
        cache: world.cache.clone(),
        providers: world.registry.clone(),
        clock: world.clock.clone(),
        sync_gate: world.gate.clone(),
        events: world.events.clone(),
    };
    SyncCoordinator::with_jitter(parts, Box::new(|| 0.5))
}
