//! The error type of every service in this crate.
use crate::accounts::{AccountCleanupError, AccountValidationFailure};
use mailmonitor_core::{
    accounts::AccountId, configuration::ConfigurationError, providers::ProviderError, secrets::SecretStoreError,
    storage::StorageError,
};

/// Why a service call failed. The texts never contain credentials or message content.
#[derive(Debug, thiserror::Error)]
pub enum ApplicationError {
    /// The caller's token was cancelled; not a failure.
    #[error("The operation was cancelled.")]
    Cancelled,
    /// The settings could not be read or written.
    #[error(transparent)]
    Configuration(#[from] ConfigurationError),
    /// The local database failed.
    #[error(transparent)]
    Storage(#[from] StorageError),
    /// The credential store failed.
    #[error(transparent)]
    Secret(#[from] SecretStoreError),
    /// The mail provider failed.
    #[error(transparent)]
    Provider(#[from] ProviderError),
    /// The account settings were refused; nothing was changed.
    #[error(transparent)]
    Validation(#[from] AccountValidationFailure),
    /// The account is not configured (any more).
    #[error("Account {0} does not exist.")]
    AccountNotFound(AccountId),
    /// The account change was saved, but cleaning up afterwards failed. The user must be told.
    #[error(transparent)]
    Cleanup(#[from] AccountCleanupError),
    /// A defect: a component panicked.
    #[error("Unexpected error.")]
    Unexpected,
}

impl ApplicationError {
    /// True when the caller's token was cancelled.
    pub fn is_cancelled(&self) -> bool {
        matches!(self, Self::Cancelled)
    }
}

/// Result of a service call.
pub type ApplicationResult<T> = Result<T, ApplicationError>;
