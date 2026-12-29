//! In-memory fakes and the import stack over them. Synthetic data and reserved domains only.
use super::*;
use crate::discovery::{
    EmbeddedPresetCatalog,
    test_support::{FakeRegistry as FakeOAuthRegistry, google, microsoft},
};
use async_trait::async_trait;
use chrono::{DateTime, TimeZone, Utc};
use mailmonitor_core::{
    configuration::{AppConfiguration, ConfigurationError, ConfigurationStore},
    import::*,
};
use std::{
    collections::{HashMap, HashSet},
    io,
    path::{Path, PathBuf},
    sync::{
        Mutex,
        atomic::{AtomicBool, AtomicUsize, Ordering},
    },
};

/// Stands in for PopMan's obfuscated password; never a real value.
pub const PASS_CANARY: &str = "Q0FOQVJZLU5PVC1BLVJFQUwtUEFTU1dPUkQ=";

/// PopMan writes CRLF.
pub fn crlf(text: &str) -> String {
    text.replace("\r\n", "\n").replace('\n', "\r\n")
}

pub fn path_of(parts: &[&str]) -> PathBuf {
    let root = std::path::absolute(std::env::temp_dir().join("mm-import-fake-root")).unwrap();
    parts.iter().fold(root, |path, part| path.join(part))
}
fn key(path: &Path) -> String {
    std::path::absolute(path).unwrap().to_string_lossy().to_lowercase()
}
pub fn file_names(paths: &[PathBuf]) -> Vec<String> {
    let mut names: Vec<_> = paths.iter().map(|p| p.file_name().unwrap().to_string_lossy().into_owned()).collect();
    names.sort();
    names
}

/// Records every file that is opened, to prove that password stores, caches and logs are never read.
#[derive(Default)]
pub struct MemoryFiles {
    files: Mutex<HashMap<String, Vec<u8>>>,
    directories: Mutex<HashSet<String>>,
    opened: Mutex<Vec<PathBuf>>,
}
impl MemoryFiles {
    pub fn add(&self, path: &Path, content: impl Into<Vec<u8>>) {
        self.files.lock().unwrap().insert(key(path), content.into());
        path.ancestors().skip(1).for_each(|d| self.add_directory(d));
    }
    pub fn add_directory(&self, path: &Path) {
        self.directories.lock().unwrap().insert(key(path));
    }
    pub fn opened(&self) -> Vec<PathBuf> {
        self.opened.lock().unwrap().clone()
    }
}
impl ImportFileSystem for MemoryFiles {
    fn file_exists(&self, path: &Path) -> bool {
        self.files.lock().unwrap().contains_key(&key(path))
    }
    fn directory_exists(&self, path: &Path) -> bool {
        self.directories.lock().unwrap().contains(&key(path))
    }
    fn read(&self, path: &Path, max_bytes: u64) -> Result<Vec<u8>, ImportError> {
        self.opened.lock().unwrap().push(path.to_owned());
        let files = self.files.lock().unwrap();
        let bytes = files.get(&key(path)).ok_or(ImportError::source(ImportNoticeCode::SourceFileMissing, "missing"))?;
        if bytes.len() as u64 > max_bytes {
            return Err(ImportError::source(ImportNoticeCode::SourceFileTooLarge, "too large"));
        }
        Ok(bytes.clone())
    }
}

pub struct FakeEnvironment {
    pub windows: bool,
    pub macos: bool,
    pub pop_man_running: bool,
}
impl ImportEnvironment for FakeEnvironment {
    fn is_windows(&self) -> bool {
        self.windows
    }
    fn is_macos(&self) -> bool {
        self.macos
    }
    fn roaming_app_data_directory(&self) -> Option<PathBuf> {
        Some(path_of(&["AppData", "Roaming"]))
    }
    fn home_directory(&self) -> Option<PathBuf> {
        Some(path_of(&["home", "user"]))
    }
    fn is_pop_man_running(&self) -> bool {
        self.pop_man_running
    }
}

pub struct FakePopManRegistry {
    root: Mutex<Option<PopManKey>>,
    pub supported: AtomicBool,
    pub auto_start_command: Mutex<Option<String>>,
    pub read_count: AtomicUsize,
}
impl FakePopManRegistry {
    pub fn set(&self, key_path: &str, name: &str, data: PopManData) -> &Self {
        let mut root = self.root.lock().unwrap();
        let root = root.get_or_insert_default();
        key_path.split('\\').fold(root, |key, segment| key.get_or_add_child(segment)).set_value(name, data);
        self
    }
    pub fn text(&self, key_path: &str, name: &str, value: &str) -> &Self {
        self.set(key_path, name, PopManData::Text(value.into()))
    }
    pub fn dword(&self, key_path: &str, name: &str, value: u32) -> &Self {
        self.set(key_path, name, PopManData::Dword(value))
    }
}
impl PopManRegistry for FakePopManRegistry {
    fn is_supported(&self) -> bool {
        self.supported.load(Ordering::Relaxed)
    }
    fn settings_key_exists(&self) -> Result<bool, RegistryError> {
        Ok(self.is_supported() && self.root.lock().unwrap().is_some())
    }
    fn read_settings(&self, _: &mut Vec<ImportNotice>) -> Result<Option<PopManKey>, RegistryError> {
        self.read_count.fetch_add(1, Ordering::Relaxed);
        Ok(self.root.lock().unwrap().clone())
    }
    fn read_auto_start_command(&self) -> Result<Option<String>, RegistryError> {
        Ok(self.auto_start_command.lock().unwrap().clone())
    }
}

#[derive(Default)]
pub struct MemoryLedger {
    pub entries: Mutex<Vec<ImportLedgerEntry>>,
    pub fail_writes: AtomicBool,
}
#[async_trait]
impl ImportLedger for MemoryLedger {
    async fn load(&self) -> Vec<ImportLedgerEntry> {
        self.entries.lock().unwrap().clone()
    }
    async fn append(&self, entries: Vec<ImportLedgerEntry>) -> io::Result<()> {
        if self.fail_writes.load(Ordering::Relaxed) {
            return Err(io::Error::other("disk full"));
        }
        self.entries.lock().unwrap().extend(entries);
        Ok(())
    }
}

#[derive(Default)]
pub struct MemoryStore {
    current: Mutex<AppConfiguration>,
    pub save_count: AtomicUsize,
}
impl MemoryStore {
    pub fn current(&self) -> AppConfiguration {
        self.current.lock().unwrap().clone()
    }
    pub fn set(&self, configuration: AppConfiguration) {
        *self.current.lock().unwrap() = configuration;
    }
    pub fn saves(&self) -> usize {
        self.save_count.load(Ordering::Relaxed)
    }
}
#[async_trait]
impl ConfigurationStore for MemoryStore {
    async fn load(&self) -> Result<AppConfiguration, ConfigurationError> {
        Ok(self.current())
    }
    async fn save(&self, configuration: &AppConfiguration) -> Result<(), ConfigurationError> {
        self.save_count.fetch_add(1, Ordering::Relaxed);
        self.set(configuration.clone());
        Ok(())
    }
}

pub struct FixedClock;
impl Clock for FixedClock {
    fn now_utc(&self) -> DateTime<Utc> {
        Utc.with_ymd_and_hms(2026, 12, 13, 10, 0, 0).unwrap()
    }
}

pub struct ImportHarness {
    pub files: Arc<MemoryFiles>,
    pub environment: Arc<FakeEnvironment>,
    pub registry: Arc<FakePopManRegistry>,
    pub ledger: Arc<MemoryLedger>,
    pub store: Arc<MemoryStore>,
    pub builder: ImportAccountBuilder,
}
impl ImportHarness {
    pub fn new() -> Self {
        Self::with_environment(FakeEnvironment { windows: true, macos: false, pop_man_running: false })
    }
    pub fn with_environment(environment: FakeEnvironment) -> Self {
        let registry = FakePopManRegistry {
            root: Mutex::default(),
            supported: true.into(),
            auto_start_command: Mutex::default(),
            read_count: 0.into(),
        };
        let oauth = FakeOAuthRegistry::new([microsoft(Some("client-id")), google(Some("client-id"))]);
        let presets = EmbeddedPresetCatalog::new().unwrap();
        Self {
            files: Arc::default(),
            environment: Arc::new(environment),
            registry: Arc::new(registry),
            ledger: Arc::default(),
            store: Arc::default(),
            builder: ImportAccountBuilder::new(Some(Arc::new(presets)), Some(Arc::new(oauth))),
        }
    }
    pub fn pop_man(&self) -> PopManImportSource {
        let builder = self.builder.clone();
        PopManImportSource::new(self.files.clone(), self.environment.clone(), self.registry.clone(), builder)
    }
    pub fn thunderbird(&self) -> ThunderbirdImportSource {
        ThunderbirdImportSource::new(self.files.clone(), self.environment.clone(), self.builder.clone())
    }
    pub fn target(&self) -> ConfigurationImportTarget {
        ConfigurationImportTarget::new(Arc::new(StoreConfigurationEditor::new(self.store.clone())))
    }
    pub fn service(&self) -> DefaultImportService {
        self.service_with(self.target())
    }
    pub fn service_with(&self, target: ConfigurationImportTarget) -> DefaultImportService {
        let sources: Vec<Arc<dyn ImportSource>> = vec![Arc::new(self.pop_man()), Arc::new(self.thunderbird())];
        DefaultImportService::new(sources, Arc::new(target), self.ledger.clone(), Arc::new(FixedClock))
    }
    /// Reads with code page 1252, because the detected one depends on the host.
    pub async fn read_pop_man(&self, location: &ImportSourceLocation) -> Result<ImportSourceReadResult, ImportError> {
        let options = ImportReadOptions { code_page_override: Some(1252) };
        self.pop_man().read(location, &options, &CancellationToken::new()).await
    }
    pub async fn read_thunderbird(&self, profile: &Path) -> Result<ImportSourceReadResult, ImportError> {
        let location = ImportSourceLocation::thunderbird_profile(profile);
        self.thunderbird().read(&location, &ImportReadOptions::default(), &CancellationToken::new()).await
    }
}

pub fn has(notices: &[ImportNotice], code: ImportNoticeCode) -> bool {
    notices.iter().any(|n| n.code == code)
}
pub fn has_arg(notices: &[ImportNotice], code: ImportNoticeCode, argument: &str) -> bool {
    notices.iter().any(|n| n.code == code && n.argument.as_deref() == Some(argument))
}
pub fn account<'a>(accounts: &'a [ImportedAccountDraft], item_id: &str) -> &'a ImportedAccountDraft {
    accounts.iter().find(|a| a.item_id == item_id).unwrap()
}
pub fn error_code(error: &ImportError) -> Option<ImportNoticeCode> {
    match error {
        ImportError::Source { code, .. } => Some(*code),
        _ => None,
    }
}
/// Repeatable noise for robustness tests.
pub struct Noise(pub u64);
impl Noise {
    pub fn below(&mut self, limit: usize) -> usize {
        self.0 = self.0.wrapping_mul(6_364_136_223_846_793_005).wrapping_add(1_442_695_040_888_963_407);
        (self.0 >> 33) as usize % limit
    }
    pub fn text(&mut self, alphabet: &str, max_length: usize) -> String {
        let alphabet: Vec<_> = alphabet.chars().collect();
        (0..self.below(max_length)).map(|_| alphabet[self.below(alphabet.len())]).collect()
    }
}
