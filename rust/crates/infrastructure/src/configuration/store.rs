//! Atomic, versioned storage of the settings file.
use super::normalize;
use crate::{blocking::blocking, json};
use async_trait::async_trait;
use chrono::{DateTime, Utc};
use mailmonitor_core::{
    agents::remove_outdated_consents,
    clock::Clock,
    configuration::{AppConfiguration, CURRENT_SCHEMA_VERSION, ConfigurationError, ConfigurationStore},
};
use serde_json::{Map, Value};
use std::{
    fs::{self, OpenOptions},
    io::{self, Read, Write},
    path::{Path, PathBuf},
    sync::{Arc, Mutex, PoisonError},
};
use tracing::{error, info, warn};

/// Anything larger is treated as corrupt.
pub const MAX_FILE_SIZE: u64 = 16 * 1024 * 1024;

const SCHEMA_VERSION: &str = "schemaVersion";

/// One forward step of the schema on the raw JSON tree. Performs no I/O.
pub trait ConfigurationMigration: Send + Sync {
    /// The version this step reads; it produces the next one.
    fn source_version(&self) -> i32;
    fn migrate(&self, document: Map<String, Value>) -> Map<String, Value>;
}

/// Version 0 is a file without `schemaVersion`. Its layout equals version 1; sections of a wrong type are removed so they
/// do not fail the whole file.
struct V0ToV1;
impl ConfigurationMigration for V0ToV1 {
    fn source_version(&self) -> i32 {
        0
    }
    fn migrate(&self, mut document: Map<String, Value>) -> Map<String, Value> {
        for name in ["general", "ui"] {
            if document.get(name).is_some_and(|v| !v.is_object()) {
                document.remove(name);
            }
        }
        for name in ["accounts", "rules", "customOAuthRegistrations"] {
            if document.get(name).is_some_and(|v| !v.is_array()) {
                document.remove(name);
            }
        }
        document
    }
}

/// Stores the settings as indented JSON.
///
/// * A save writes `settings.json.tmp`, copies the current file to `settings.json.bak` and renames the temporary file.
/// * A file of a newer schema is never overwritten: loading fails and every later save is refused.
/// * An unreadable file is renamed to `settings.json.corrupt-<UTC time>` and the backup, else the defaults, is used.
/// * Consents to hand messages over to agents are never taken from the backup: they may have been withdrawn since.
/// * Credentials are never written; client secrets of own OAuth registrations belong in the secret store.
#[derive(Clone)]
pub struct JsonConfigurationStore(Arc<Inner>);

struct Inner {
    file: PathBuf,
    migrations: Vec<Box<dyn ConfigurationMigration>>,
    clock: Arc<dyn Clock>,
    /// Serializes access to the files. Holds the version of a newer-schema file once one was seen; then nothing is written.
    newer_version: Mutex<Option<i32>>,
}

enum ReadError {
    /// Not a valid configuration; the reason carries no content.
    Corrupt(String),
    Fatal(ConfigurationError),
}
impl From<io::Error> for ReadError {
    fn from(error: io::Error) -> Self {
        Self::Fatal(io_error("read", &error))
    }
}

fn io_error(action: &str, error: &io::Error) -> ConfigurationError {
    ConfigurationError::Io(format!("The configuration file cannot be {action} ({}).", error.kind()))
}

impl JsonConfigurationStore {
    pub fn new(file: impl Into<PathBuf>, clock: Arc<dyn Clock>) -> Self {
        Self(Arc::new(Inner { file: file.into(), migrations: vec![Box::new(V0ToV1)], clock, newer_version: Mutex::new(None) }))
    }

    /// Own migration steps; they must form a chain without gaps.
    pub fn with_migrations(
        file: impl Into<PathBuf>,
        clock: Arc<dyn Clock>,
        mut migrations: Vec<Box<dyn ConfigurationMigration>>,
    ) -> Result<Self, ConfigurationError> {
        migrations.sort_by_key(|m| m.source_version());
        if migrations.windows(2).any(|w| w[1].source_version() != w[0].source_version() + 1) {
            return Err(ConfigurationError::Invalid("Configuration migrations must form a contiguous chain.".into()));
        }
        Ok(Self(Arc::new(Inner { file: file.into(), migrations, clock, newer_version: Mutex::new(None) })))
    }

    pub fn file(&self) -> &Path {
        &self.0.file
    }
    pub fn backup_file(&self) -> PathBuf {
        self.0.sibling(".bak")
    }

    /// Copies the settings file next to it before an import; `None` when there is none yet. The copy contains no secrets.
    pub async fn back_up_for_import(&self, now: DateTime<Utc>) -> Result<Option<PathBuf>, ConfigurationError> {
        let inner = self.0.clone();
        blocking(move || {
            if !inner.file.exists() {
                return Ok(None);
            }
            let copy = inner.sibling(&format!(".before-import-{}", now.format("%Y%m%d-%H%M%S")));
            let mut configuration = inner.load()?;
            // As in the backup file: a permission that was withdrawn later must not come back with it.
            configuration.agents.withdraw_all();
            fs::write(&copy, serialize(&without_client_secrets(&configuration))?).map_err(|e| io_error("copied", &e))?;
            info!("The settings were copied before an import.");
            Ok(Some(copy))
        })
        .await
    }
}

#[async_trait]
impl ConfigurationStore for JsonConfigurationStore {
    async fn load(&self) -> Result<AppConfiguration, ConfigurationError> {
        let inner = self.0.clone();
        blocking(move || inner.load()).await
    }
    async fn save(&self, configuration: &AppConfiguration) -> Result<(), ConfigurationError> {
        let (inner, configuration) = (self.0.clone(), configuration.clone());
        blocking(move || inner.save(&configuration)).await
    }
}

fn without_client_secrets(configuration: &AppConfiguration) -> AppConfiguration {
    let mut copy = configuration.clone();
    copy.schema_version = CURRENT_SCHEMA_VERSION;
    for registration in &mut copy.custom_oauth_registrations {
        registration.client_secret = None;
    }
    copy
}

fn serialize(configuration: &AppConfiguration) -> Result<Vec<u8>, ConfigurationError> {
    json::to_indented(configuration)
        .map_err(|_| ConfigurationError::Invalid("The configuration cannot be written as JSON.".into()))
}

impl Inner {
    fn sibling(&self, suffix: &str) -> PathBuf {
        let mut path = self.file.clone().into_os_string();
        path.push(suffix);
        path.into()
    }

    fn load(&self) -> Result<AppConfiguration, ConfigurationError> {
        let mut newer = self.newer_version.lock().unwrap_or_else(PoisonError::into_inner);
        if !self.file.exists() {
            info!("No configuration file exists yet; using defaults.");
            return Ok(AppConfiguration::default());
        }
        match self.read(&self.file, &mut newer) {
            Ok(configuration) => return Ok(configuration),
            Err(ReadError::Fatal(error)) => return Err(error),
            Err(ReadError::Corrupt(reason)) => warn!("The configuration file is corrupt: {reason}"),
        }
        self.quarantine();

        let backup = self.sibling(".bak");
        if backup.exists() {
            match self.read(&backup, &mut newer) {
                Ok(mut restored) => {
                    warn!("The configuration was restored from the backup file.");
                    let withdrawn = restored.agents.withdraw_all();
                    if withdrawn {
                        warn!("Handing messages over to agents was turned off and must be allowed again.");
                    }
                    // Later loads must see the restored settings, not the defaults of a missing file.
                    match self.reinstate(&backup, withdrawn.then_some(&restored)) {
                        Ok(()) => info!("The configuration file was rewritten from the backup."),
                        Err(e) => {
                            error!(
                                "The configuration file could not be rewritten from the backup ({}); the restored settings are \
                                 kept in memory until the next save.",
                                e.kind()
                            );
                            self.remove_temporary();
                        }
                    }
                    return Ok(restored);
                }
                Err(ReadError::Fatal(error)) => return Err(error),
                Err(ReadError::Corrupt(reason)) => warn!("The configuration backup is also unusable: {reason}"),
            }
        }
        warn!("No usable configuration was found; using defaults.");
        Ok(AppConfiguration::default())
    }

    fn save(&self, configuration: &AppConfiguration) -> Result<(), ConfigurationError> {
        let mut newer = self.newer_version.lock().unwrap_or_else(PoisonError::into_inner);
        let refused = |newer: Option<i32>| match newer {
            Some(found) => Err(ConfigurationError::UnsupportedVersion { found: found.into(), supported: CURRENT_SCHEMA_VERSION }),
            None => Ok(()),
        };
        refused(*newer)?;
        let current_is_usable = self.inspect_current(&mut newer)?;
        refused(*newer)?;

        let secrets =
            configuration.custom_oauth_registrations.iter().filter(|r| r.client_secret.as_deref().is_some_and(|s| !s.is_empty()));
        let secrets = secrets.count();
        if secrets > 0 {
            warn!(
                "{secrets} advanced OAuth registration client secret(s) were not written to the configuration; client secrets \
                 belong in the secret store."
            );
        }
        let mut configuration = without_client_secrets(configuration);
        remove_outdated_consents(&mut configuration);
        let content = serialize(&configuration)?;
        let result = self.replace(&content, current_is_usable);
        match &result {
            Ok(()) => info!("Configuration saved ({} bytes).", content.len()),
            Err(_) => self.remove_temporary(),
        }
        result.map_err(|e| io_error("written", &e))
    }

    fn replace(&self, content: &[u8], current_is_usable: bool) -> io::Result<()> {
        if let Some(directory) = self.file.parent() {
            fs::create_dir_all(directory)?;
        }
        let temporary = self.sibling(".tmp");
        write_durable(&temporary, content)?;
        if self.file.exists() {
            if current_is_usable {
                fs::copy(&self.file, self.sibling(".bak"))?;
            } else {
                // Never replace a good backup with an unreadable file; keep the bad file aside instead.
                self.quarantine();
            }
        }
        fs::rename(&temporary, &self.file)
    }

    fn read(&self, path: &Path, newer: &mut Option<i32>) -> Result<AppConfiguration, ReadError> {
        let (mut document, version) = read_document(path)?;
        if version > CURRENT_SCHEMA_VERSION {
            note_newer(newer, version);
            return Err(ReadError::Fatal(ConfigurationError::UnsupportedVersion {
                found: version.into(),
                supported: CURRENT_SCHEMA_VERSION,
            }));
        }
        if version < CURRENT_SCHEMA_VERSION {
            document = self.migrate(document, version).map_err(ReadError::Fatal)?;
        }
        let (mut configuration, discarded) = normalize::read(document).map_err(ReadError::Corrupt)?;
        if discarded.secret_references > 0 {
            warn!(
                "{} account(s) contain an invalid credential reference; the value was discarded and the credential must be \
                 entered again.",
                discarded.secret_references
            );
        }
        if discarded.addresses > 0 {
            warn!("{} unusable address(es) of OAuth registrations were discarded.", discarded.addresses);
        }
        if discarded.agents > 0 {
            warn!("{} unreadable setting(s) of the handover to agents were discarded.", discarded.agents);
        }
        configuration.schema_version = CURRENT_SCHEMA_VERSION;
        Ok(configuration)
    }

    fn migrate(&self, mut document: Map<String, Value>, from: i32) -> Result<Map<String, Value>, ConfigurationError> {
        let mut current = from;
        while current < CURRENT_SCHEMA_VERSION {
            let step = self.migrations.iter().find(|m| m.source_version() == current).ok_or_else(|| {
                ConfigurationError::Invalid(format!("No configuration migration from schema version {current}."))
            })?;
            document = step.migrate(document);
            current += 1;
            document.insert(SCHEMA_VERSION.into(), current.into());
            info!("Configuration migrated from schema version {} to {current}.", current - 1);
        }
        Ok(document)
    }

    /// Looks at the file about to be replaced, so one written by a newer build meanwhile is never overwritten.
    /// `false` when it is not a readable configuration document.
    fn inspect_current(&self, newer: &mut Option<i32>) -> Result<bool, ConfigurationError> {
        if !self.file.exists() {
            return Ok(true);
        }
        match read_document(&self.file) {
            Ok((_, version)) => {
                if version > CURRENT_SCHEMA_VERSION {
                    note_newer(newer, version);
                }
                Ok(true)
            }
            Err(ReadError::Corrupt(reason)) => {
                warn!(
                    "The existing configuration file could not be read before saving ({reason}); it is moved aside instead of \
                     becoming the backup."
                );
                Ok(false)
            }
            Err(ReadError::Fatal(error)) => Err(error),
        }
    }

    /// Writes the backup, or the settings `changed` after they were read from it. The backup itself stays untouched.
    fn reinstate(&self, backup: &Path, changed: Option<&AppConfiguration>) -> io::Result<()> {
        let temporary = self.sibling(".tmp");
        let content = match changed {
            Some(configuration) => serialize(&without_client_secrets(configuration)).map_err(io::Error::other)?,
            None => fs::read(backup)?,
        };
        write_durable(&temporary, &content)?;
        if self.file.exists() {
            return Err(io::ErrorKind::AlreadyExists.into());
        }
        fs::rename(&temporary, &self.file)
    }

    fn quarantine(&self) {
        let suffix = format!(".corrupt-{}", self.clock.now_utc().format("%Y%m%dT%H%M%S%3fZ"));
        let target = self.sibling(&suffix);
        let moved = if target.exists() { Err(io::ErrorKind::AlreadyExists.into()) } else { fs::rename(&self.file, &target) };
        match moved {
            Ok(()) => {
                let name = target.file_name().unwrap_or_default().to_string_lossy().into_owned();
                warn!("The corrupt configuration file was preserved as {name}.");
            }
            Err(e) => error!("The corrupt configuration file could not be moved aside ({}).", e.kind()),
        }
    }

    fn remove_temporary(&self) {
        match fs::remove_file(self.sibling(".tmp")) {
            Err(e) if e.kind() != io::ErrorKind::NotFound => {
                warn!("The temporary configuration file could not be deleted ({}).", e.kind());
            }
            _ => {}
        }
    }
}

fn note_newer(newer: &mut Option<i32>, version: i32) {
    *newer = Some(version);
    error!(
        "The configuration was written by schema version {version}, newer than the supported version {CURRENT_SCHEMA_VERSION}; \
         it will not be modified."
    );
}

fn read_document(path: &Path) -> Result<(Map<String, Value>, i32), ReadError> {
    let corrupt = |reason: &str| ReadError::Corrupt(reason.to_owned());
    let mut bytes = Vec::new();
    fs::File::open(path)?.take(MAX_FILE_SIZE + 1).read_to_end(&mut bytes)?;
    if bytes.len() as u64 > MAX_FILE_SIZE {
        return Err(corrupt("The configuration file exceeds the maximum supported size."));
    }
    let Value::Object(document) = json::parse(json::without_bom(&bytes)).map_err(ReadError::Corrupt)? else {
        return Err(corrupt("The configuration root is not a JSON object."));
    };
    let version = match document.get(SCHEMA_VERSION) {
        None | Some(Value::Null) => Some(0),
        Some(value) => value.as_i64().and_then(|v| i32::try_from(v).ok()).filter(|v| *v >= 0),
    };
    match version {
        Some(version) => Ok((document, version)),
        None => Err(corrupt("The configuration schema version is not a non-negative integer.")),
    }
}

/// Writes and flushes to the disk; nobody else can read or write the file meanwhile, on Unix it is private to the user.
fn write_durable(path: &Path, content: &[u8]) -> io::Result<()> {
    let mut options = OpenOptions::new();
    options.write(true).create(true).truncate(true);
    #[cfg(windows)]
    std::os::windows::fs::OpenOptionsExt::share_mode(&mut options, 0);
    #[cfg(unix)]
    std::os::unix::fs::OpenOptionsExt::mode(&mut options, 0o600);
    let mut file = options.open(path)?;
    file.write_all(content)?;
    file.sync_all()
}
