//! Write operations on messages, with local safety guards.
mod message_operation_service;
mod pending_deletion_verifier;

pub use message_operation_service::{MessageOperationService, MessageOperations};

use mailmonitor_core::{accounts::AccountId, providers::MessageOperationOutcome};

/// Error codes of locally rejected operations (stable, for UI mapping).
pub mod rejection_codes {
    pub const CROSS_ACCOUNT: &str = "CrossAccount";
    pub const ACCOUNT_NOT_FOUND: &str = "AccountNotFound";
    pub const ACCOUNT_DISABLED: &str = "AccountDisabled";
    pub const READ_ONLY: &str = "ReadOnly";
    pub const CAPABILITY_MISSING: &str = "CapabilityMissing";
    pub const TARGET_FOLDER_REQUIRED: &str = "TargetFolderRequired";
    pub const PROVIDER_UNAVAILABLE: &str = "ProviderUnavailable";
    /// The account was switched to another mailbox and the message belongs to the previous one.
    pub const MAILBOX_CHANGED: &str = "MailboxChanged";
}

/// Error codes of operations that reached the provider but did not complete.
pub mod failure_codes {
    pub const CANCELLED: &str = "Cancelled";
    pub const NO_OUTCOME_REPORTED: &str = "NoOutcomeReported";
    pub const UNEXPECTED: &str = "Unexpected";
    /// A deferred permanent deletion found the message still on the server.
    pub const DELETION_NOT_APPLIED: &str = "DeletionNotApplied";
}

/// A deferred (Pending) deletion was resolved by a later synchronization. The cache already holds the new state.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct PendingOperationResolved {
    /// The account of the message.
    pub account_id: AccountId,
    /// Confirmed, or Failed with [`failure_codes::DELETION_NOT_APPLIED`].
    pub outcome: MessageOperationOutcome,
}
