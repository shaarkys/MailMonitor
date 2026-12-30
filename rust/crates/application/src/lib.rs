//! Use cases of MailMonitor on top of the core contracts: accounts, synchronization, message operations, rules and
//! notifications. No UI, database, network or platform code.
//!
//! Every service must be created and used inside a Tokio runtime: some of them start background tasks.
#![forbid(unsafe_code)]

pub mod accounts;
pub mod agents;
pub mod configuration;
pub mod error;
pub mod notifications;
pub mod operations;
pub mod providers;
pub mod rules;
pub mod sync;

mod internal;
#[cfg(test)]
mod testing;
#[cfg(test)]
mod tests;

pub use error::{ApplicationError, ApplicationResult};
