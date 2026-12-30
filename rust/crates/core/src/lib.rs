//! Domain model and contracts of MailMonitor. No UI, database, network or platform code.
//!
//! JSON names and enum spellings are those of the .NET application's `settings.json`.
#![forbid(unsafe_code)]

pub mod account_setup;
pub mod accounts;
pub mod agents;
pub mod authentication;
pub mod clock;
pub mod configuration;
pub mod import;
pub mod messages;
pub mod platform;
pub mod providers;
pub mod rules;
pub mod secrets;
pub mod serde_util;
pub mod storage;
pub mod updates;

/// The product name shown to users and used for the data folder.
pub const PRODUCT_NAME: &str = "MailMonitor";
pub use tokio_util::sync::CancellationToken;
