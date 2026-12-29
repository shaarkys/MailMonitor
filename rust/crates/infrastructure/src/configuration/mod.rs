//! `settings.json`: the same file format as the .NET version.
pub(crate) mod normalize;
mod store;

pub use store::{ConfigurationMigration, JsonConfigurationStore, MAX_FILE_SIZE};
