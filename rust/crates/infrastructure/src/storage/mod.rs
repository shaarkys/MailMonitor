//! The local message cache and the rule stores in one SQLite database, shared with the .NET version.
mod cache;
mod database;
mod handoffs;
mod rules;
pub(crate) mod schema;

pub use cache::{MAX_ERROR_LENGTH, MAX_QUERY_LIMIT, SqliteMailboxCache};
pub use handoffs::SqliteHandoffStore;
pub use rules::{MAX_HISTORY_ENTRIES, MAX_LEDGER_ENTRIES, SqliteRuleStore};
