//! One-way, read-only import from PopMan and Thunderbird (ADR 0012, docs/migration).
//!
//! Sources are untrusted: every read is bounded and only the documented files are opened. Passwords are never decoded,
//! plaintext connections become TLS, and rules arrive in simulation mode without authorization.
mod account_builder;
mod files;
mod ledger;
mod popman;
mod service;
mod target;
#[cfg(test)]
mod test_support;
#[cfg(test)]
mod tests;
mod text;
mod thunderbird;

pub use account_builder::ImportAccountBuilder;
pub use files::{ImportEnvironment, ImportFileSystem, PhysicalImportFileSystem, SystemImportEnvironment};
pub use ledger::{ImportLedger, ImportLedgerEntry, JsonImportLedger, LEDGER_FILE_NAME};
pub use popman::{
    MAX_RULE_TEXT_LENGTH, PopManImportSource, PopManRuleTextConverter,
    registry::{PopManRegistry, RegistryError, SystemPopManRegistry},
    settings::{PopManData, PopManKey},
};
pub use service::DefaultImportService;
pub use target::{AccountValidator, CommitObserver, ConfigurationEditor, ConfigurationImportTarget, StoreConfigurationEditor};
pub use thunderbird::ThunderbirdImportSource;

use mailmonitor_core::{
    CancellationToken,
    account_setup::ProviderPresetCatalog,
    authentication::OAuthProviderRegistry,
    clock::Clock,
    import::{ImportError, ImportNoticeCode, ImportSourceFingerprint, ImportTarget},
};
use sha2::{Digest, Sha256};
use std::{path::Path, sync::Arc};

/// The import service over the real file system and registry; the ledger lies next to the configuration.
pub fn system_import_service(
    config_directory: &Path,
    target: Arc<dyn ImportTarget>,
    presets: Arc<dyn ProviderPresetCatalog>,
    oauth_registry: Arc<dyn OAuthProviderRegistry>,
    clock: Arc<dyn Clock>,
) -> DefaultImportService {
    let files = Arc::new(PhysicalImportFileSystem);
    let environment = Arc::new(SystemImportEnvironment);
    let builder = ImportAccountBuilder::new(Some(presets), Some(oauth_registry));
    let pop_man = PopManImportSource::new(files.clone(), environment.clone(), Arc::new(SystemPopManRegistry), builder.clone());
    let thunderbird = ThunderbirdImportSource::new(files, environment, builder);
    let ledger = Arc::new(JsonImportLedger::new(config_directory.join(LEDGER_FILE_NAME)));
    DefaultImportService::new(vec![Arc::new(pop_man), Arc::new(thunderbird)], target, ledger, clock)
}

/// Hard limits for untrusted input.
mod limits {
    pub const MAX_INI_BYTES: u64 = 4 * 1024 * 1024;
    pub const MAX_RULES_BYTES: u64 = 2 * 1024 * 1024;
    pub const MAX_ADDRESS_LIST_BYTES: u64 = 2 * 1024 * 1024;
    pub const MAX_PROFILES_INI_BYTES: u64 = 256 * 1024;
    pub const MAX_PREFS_BYTES: u64 = 16 * 1024 * 1024;
    pub const MAX_ACCOUNTS: usize = 500;
    pub const MAX_RULES: usize = 2000;
    pub const MAX_RULE_ITEM_CHARS: usize = 64 * 1024;
    pub const MAX_RULE_TOKENS: usize = 20_000;
    pub const MAX_LIST_ENTRIES: usize = 10_000;
    pub const MAX_DEFINITION_VALUES: usize = 5_000;
    pub const MAX_SETTINGS_KEYS: usize = 20_000;
    #[cfg(windows)]
    pub const MAX_REGISTRY_DEPTH: usize = 8;
    #[cfg(windows)]
    pub const MAX_REGISTRY_VALUES_PER_KEY: usize = 2_000;
    #[cfg(windows)]
    pub const MAX_REGISTRY_STRING_CHARS: usize = 64 * 1024;
    pub const MAX_NOTICES: usize = 2_000;
    pub const MAX_PREFS: usize = 200_000;
    pub const MAX_THUNDERBIRD_PROFILES: usize = 100;
    /// One text value such as a name, host or user name.
    pub const MAX_FIELD_CHARS: usize = 1024;
    pub const MAX_ORIGINAL_TEXT_CHARS: usize = 8 * 1024;
}

fn sha256_hex(bytes: &[u8]) -> String {
    Sha256::digest(bytes).iter().map(|b| format!("{b:02x}")).collect()
}

fn fingerprint(logical_name: &str, bytes: &[u8]) -> ImportSourceFingerprint {
    let logical_name = logical_name.to_owned();
    ImportSourceFingerprint { logical_name, sha256_hex: sha256_hex(bytes), length: bytes.len() as u64 }
}

fn check(cancel: &CancellationToken) -> Result<(), ImportError> {
    if cancel.is_cancelled() { Err(ImportError::Cancelled) } else { Ok(()) }
}

/// Runs file and registry access on a blocking thread. The work checks the token between its reads.
async fn blocking<T: Send + 'static>(
    cancel: &CancellationToken,
    work: impl FnOnce(&CancellationToken) -> Result<T, ImportError> + Send + 'static,
) -> Result<T, ImportError> {
    check(cancel)?;
    let token = cancel.clone();
    let failed = ImportError::source(ImportNoticeCode::SourceFileUnreadable, "The import reader failed.");
    tokio::task::spawn_blocking(move || work(&token)).await.unwrap_or(Err(failed))
}
