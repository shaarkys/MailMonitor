//! Wires the services that only need the paths and a clock.
use crate::{
    SafeReaderBodyTextExtractor,
    configuration::JsonConfigurationStore,
    oauth::{OAuthRegistry, OAuthRegistryLoader},
    paths::AppPaths,
    rule_transfer::JsonRuleTransferService,
    storage::{SqliteHandoffStore, SqliteMailboxCache, SqliteRuleStore},
};
use mailmonitor_core::clock::Clock;
use std::sync::Arc;

/// Nothing is opened or created except that the OAuth registry reads its small files. The registry starts with the built-in
/// and file layers; call [`OAuthRegistry::reload`] once the configuration is loaded and after every saved change.
pub struct Infrastructure {
    pub paths: Arc<AppPaths>,
    pub configuration: Arc<JsonConfigurationStore>,
    pub cache: Arc<SqliteMailboxCache>,
    /// Annotations, history and ledger in the cache database.
    pub rules: Arc<SqliteRuleStore>,
    /// Messages handed over to agents, in the cache database.
    pub handoffs: Arc<SqliteHandoffStore>,
    pub rule_transfer: Arc<JsonRuleTransferService>,
    pub body_text: Arc<SafeReaderBodyTextExtractor>,
    pub oauth: Arc<OAuthRegistry>,
}

impl Infrastructure {
    pub fn new(paths: AppPaths, clock: Arc<dyn Clock>) -> Self {
        let cache = SqliteMailboxCache::new(paths.database_file(), clock.clone());
        Self {
            configuration: Arc::new(JsonConfigurationStore::new(paths.config_file(), clock.clone())),
            rules: Arc::new(SqliteRuleStore::new(&cache)),
            handoffs: Arc::new(SqliteHandoffStore::new(&cache)),
            cache: Arc::new(cache),
            rule_transfer: Arc::new(JsonRuleTransferService::new(clock)),
            body_text: Arc::default(),
            oauth: Arc::new(OAuthRegistry::new(OAuthRegistryLoader::new(&paths), None)),
            paths: Arc::new(paths),
        }
    }
}
