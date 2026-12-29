//! Record of earlier imports, so that importing again adds nothing.
use async_trait::async_trait;
use chrono::{DateTime, Utc};
use serde::{Deserialize, Serialize};
use std::{
    fs, io,
    path::{Path, PathBuf},
    sync::Arc,
};
use tokio::sync::Mutex;

pub const LEDGER_FILE_NAME: &str = "import-ledger.json";
const SCHEMA_VERSION: i64 = 1;
const MAX_LEDGER_BYTES: u64 = 8 * 1024 * 1024;
const MAX_ENTRIES: usize = 50_000;

/// One imported item. `hash` covers the account identity or the normalized rule text; the ledger never stores host names,
/// user names, addresses or rule text.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ImportLedgerEntry {
    #[serde(default)]
    pub source: String,
    #[serde(default)]
    pub kind: String,
    pub hash: String,
    pub target_id: String,
    #[serde(default)]
    pub imported_utc: DateTime<Utc>,
}

#[async_trait]
pub trait ImportLedger: Send + Sync {
    /// Empty when the ledger is missing or unreadable; accounts are then still recognized by their identity.
    async fn load(&self) -> Vec<ImportLedgerEntry>;
    async fn append(&self, entries: Vec<ImportLedgerEntry>) -> io::Result<()>;
}

/// A JSON file next to the configuration, replaced atomically. A file of a newer version is never overwritten.
pub struct JsonImportLedger {
    path: PathBuf,
    gate: Arc<Mutex<()>>,
}
impl JsonImportLedger {
    pub fn new(path: PathBuf) -> Self {
        Self { path, gate: Default::default() }
    }

    async fn blocking<T: Send + 'static>(&self, work: impl FnOnce(&Path) -> io::Result<T> + Send + 'static) -> io::Result<T> {
        let path = self.path.clone();
        let guard = self.gate.clone().lock_owned().await;
        // The guard moves along, so a dropped future does not let a second access overlap the running one.
        let task = tokio::task::spawn_blocking(move || {
            let _guard = guard;
            work(&path)
        });
        task.await.map_err(io::Error::other)?
    }
}

#[async_trait]
impl ImportLedger for JsonImportLedger {
    async fn load(&self) -> Vec<ImportLedgerEntry> {
        self.blocking(|path| Ok(read(path).unwrap_or_default())).await.unwrap_or_default()
    }

    async fn append(&self, entries: Vec<ImportLedgerEntry>) -> io::Result<()> {
        if entries.is_empty() {
            return Ok(());
        }
        self.blocking(move |path| {
            let mut all = read(path).ok_or_else(|| io::Error::other("The import ledger was written by a newer version."))?;
            all.extend(entries);
            all.drain(..all.len().saturating_sub(MAX_ENTRIES));
            if let Some(directory) = path.parent() {
                fs::create_dir_all(directory)?;
            }
            let json = serde_json::to_vec_pretty(&Document { schema_version: SCHEMA_VERSION, entries: all })?;
            let mut temporary = path.as_os_str().to_owned();
            temporary.push(".tmp");
            fs::write(&temporary, json)?;
            fs::rename(&temporary, path)
        })
        .await
    }
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct Document {
    schema_version: i64,
    entries: Vec<ImportLedgerEntry>,
}

/// `None` for a file of a newer version; empty for a missing, too large or invalid file.
fn read(path: &Path) -> Option<Vec<ImportLedgerEntry>> {
    let unreadable = |reason: &str| {
        tracing::warn!(reason, "The import ledger cannot be read; duplicates are detected by the configured items only");
    };
    let bytes =
        match fs::metadata(path).and_then(|m| if m.len() > MAX_LEDGER_BYTES { Ok(None) } else { fs::read(path).map(Some) }) {
            Ok(Some(bytes)) => bytes,
            Ok(None) => {
                unreadable("too large");
                return Some(vec![]);
            }
            Err(error) => {
                if error.kind() != io::ErrorKind::NotFound {
                    unreadable(&error.kind().to_string());
                }
                return Some(vec![]);
            }
        };
    let Ok(mut document) = serde_json::from_slice::<serde_json::Value>(&bytes) else {
        unreadable("invalid JSON");
        return Some(vec![]);
    };
    if document["schemaVersion"].as_i64().is_some_and(|v| v > SCHEMA_VERSION) {
        unreadable("newer schema version");
        return None;
    }
    // Incomplete entries are dropped.
    let entries = document.get_mut("entries").and_then(|e| e.as_array_mut()).map(std::mem::take).unwrap_or_default();
    Some(entries.into_iter().filter_map(|e| serde_json::from_value(e).ok()).collect())
}

#[cfg(test)]
mod tests {
    use super::*;
    use mailmonitor_core::accounts::AccountId;

    #[tokio::test]
    async fn round_trips_and_tolerates_corruption() {
        let directory = tempfile::tempdir().unwrap();
        let path = directory.path().join("ledger").join(LEDGER_FILE_NAME);
        let ledger = JsonImportLedger::new(path.clone());
        assert!(ledger.load().await.is_empty());

        let entry = ImportLedgerEntry {
            source: "PopMan".into(),
            kind: "account".into(),
            hash: "a".repeat(64),
            target_id: AccountId::new_random().to_string(),
            imported_utc: DateTime::UNIX_EPOCH,
        };
        ledger.append(vec![entry.clone()]).await.unwrap();
        assert_eq!(ledger.load().await, std::slice::from_ref(&entry));

        fs::write(&path, "{ not json").unwrap();
        assert!(ledger.load().await.is_empty());

        fs::write(&path, r#"{"schemaVersion":99,"entries":[]}"#).unwrap();
        assert!(ledger.load().await.is_empty());
        assert!(ledger.append(vec![entry]).await.is_err());
        assert!(fs::read_to_string(&path).unwrap().contains("99"));
    }

    #[tokio::test]
    async fn reads_the_file_of_the_dotnet_application_and_skips_incomplete_entries() {
        let directory = tempfile::tempdir().unwrap();
        let path = directory.path().join(LEDGER_FILE_NAME);
        let json = r#"{ "schemaVersion": 1, "entries": [ null, { "source": "PopMan", "kind": "rule", "hash": null, "targetId": "x" },
            { "source": "Thunderbird", "kind": "account", "hash": "ab", "targetId": "cd", "importedUtc": "2026-12-13T10:00:00.1234567+00:00" } ] }"#;
        fs::write(&path, json).unwrap();
        let entries = JsonImportLedger::new(path).load().await;
        assert_eq!(entries.len(), 1);
        assert_eq!((entries[0].source.as_str(), entries[0].target_id.as_str()), ("Thunderbird", "cd"));
    }
}
