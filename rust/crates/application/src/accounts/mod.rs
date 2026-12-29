//! Account lifecycle: validation, connection changes, credentials and cleanup.
pub mod connection_policy;
mod service;
pub mod validator;

pub use service::AccountService;
pub use validator::{AccountValidationError, AccountValidationFailure};

use mailmonitor_core::accounts::AccountId;

/// Cleanup steps of an account change that can fail independently (the UI localizes them).
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub enum AccountCleanupStep {
    /// Deleting the account's stored password from the secret store.
    DeleteStoredPassword,
    /// Deleting the previous password after a new one was stored or the authentication method changed.
    DeletePreviousPassword,
    /// Signing out and removing cached tokens.
    SignOut,
    /// Deleting the account's cached messages and synchronization state.
    DeleteCachedData,
}

impl AccountCleanupStep {
    /// Invariant English description (logs and tests; not for display).
    pub fn describe(self) -> &'static str {
        match self {
            Self::DeleteStoredPassword => "The stored password could not be deleted from the secret store",
            Self::DeletePreviousPassword => "The previously stored password could not be deleted from the secret store",
            Self::SignOut => "Signing out and removing cached tokens failed",
            Self::DeleteCachedData => "Cached messages of the account could not be deleted",
        }
    }
}

/// The account change was saved, but cleanup steps failed: for example a password may still be in the secret store.
#[derive(Clone, Debug, thiserror::Error)]
#[error("Account {account_id} was changed, but these cleanup steps failed: {}.", failed_steps(.steps))]
pub struct AccountCleanupError {
    /// The changed account.
    pub account_id: AccountId,
    /// The failed steps, for localized presentation.
    pub steps: Vec<AccountCleanupStep>,
}

fn failed_steps(steps: &[AccountCleanupStep]) -> String {
    steps.iter().map(|s| s.describe()).collect::<Vec<_>>().join("; ")
}
