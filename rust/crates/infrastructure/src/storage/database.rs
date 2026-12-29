//! Connections, pragmas, migrations and the handling of unusable database files.
use super::schema;
use crate::{blocking::blocking, paths::create_private_directory};
use chrono::{DateTime, Utc};
use mailmonitor_core::{
    clock::Clock,
    storage::{StorageError, StorageResult},
};
use rusqlite::{Connection, ErrorCode, OpenFlags, Row, Transaction, TransactionBehavior, types::ValueRef};
use std::{
    fs, io,
    path::{Path, PathBuf},
    sync::{Arc, Mutex, MutexGuard, PoisonError},
    time::Duration,
};
use tracing::{error, info, warn};

/// Idle connections kept open. Each costs its page cache, so a burst does not keep more.
const MAX_IDLE: usize = 2;
const BUSY_TIMEOUT: Duration = Duration::from_secs(30);

/// The .NET version's settings plus a small page cache (512 KiB instead of 2 MiB).
const PRAGMAS: &str = "PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL; PRAGMA foreign_keys = ON; \
     PRAGMA secure_delete = ON; PRAGMA cache_size = -512;";

/// The .NET `default` date, stored for a message without a usable receive time.
const NO_TIME: i64 = -62_135_596_800_000;

pub(crate) enum DbError {
    Sql(rusqlite::Error),
    Other(&'static str),
}
impl From<rusqlite::Error> for DbError {
    fn from(error: rusqlite::Error) -> Self {
        Self::Sql(error)
    }
}
impl From<DbError> for StorageError {
    fn from(error: DbError) -> Self {
        match error {
            DbError::Sql(e) => Self(format!("The message cache operation failed: {e}")),
            DbError::Other(message) => Self(message.to_owned()),
        }
    }
}
pub(crate) type DbResult<T> = Result<T, DbError>;

fn io_error(error: &io::Error) -> StorageError {
    StorageError(format!("The message cache file cannot be accessed ({}).", error.kind()))
}

pub(crate) struct Database {
    file: PathBuf,
    clock: Arc<dyn Clock>,
    ready: Mutex<bool>,
    idle: Mutex<Vec<Connection>>,
    /// Writers of this process queue here instead of polling SQLite's lock.
    writer: Mutex<()>,
}

fn lock<T>(mutex: &Mutex<T>) -> MutexGuard<'_, T> {
    mutex.lock().unwrap_or_else(PoisonError::into_inner)
}

enum Opened {
    Ready(Connection),
    Unusable(String),
}

impl Database {
    pub fn new(file: PathBuf, clock: Arc<dyn Clock>) -> Self {
        Self { file, clock, ready: Mutex::new(false), idle: Mutex::default(), writer: Mutex::new(()) }
    }

    pub fn file(&self) -> &Path {
        &self.file
    }
    pub fn now(&self) -> DateTime<Utc> {
        self.clock.now_utc()
    }

    /// Runs `work` with a connection on the blocking pool.
    pub async fn read<T: Send + 'static>(
        self: &Arc<Self>,
        work: impl FnOnce(&Connection) -> DbResult<T> + Send + 'static,
    ) -> StorageResult<T> {
        let database = self.clone();
        blocking(move || database.with_connection(|connection| work(connection))).await
    }

    /// Runs `work` in one transaction that is committed only when it succeeds.
    pub async fn write<T: Send + 'static>(
        self: &Arc<Self>,
        work: impl FnOnce(&Transaction<'_>, i64) -> DbResult<T> + Send + 'static,
    ) -> StorageResult<T> {
        let database = self.clone();
        blocking(move || {
            let now = database.now().timestamp_millis();
            database.initialize()?;
            let _writer = lock(&database.writer);
            database.with_connection(|connection| {
                let transaction = connection.transaction_with_behavior(TransactionBehavior::Immediate)?;
                let result = work(&transaction, now)?;
                transaction.commit()?;
                Ok(result)
            })
        })
        .await
    }

    /// Compacts the file.
    pub async fn vacuum(self: &Arc<Self>) -> StorageResult<()> {
        let database = self.clone();
        blocking(move || {
            let _writer = lock(&database.writer);
            database.with_connection(|connection| Ok(connection.execute_batch("VACUUM;")?))
        })
        .await
    }

    pub async fn ensure_ready(self: &Arc<Self>) -> StorageResult<()> {
        let database = self.clone();
        blocking(move || database.initialize()).await
    }

    fn with_connection<T>(&self, work: impl FnOnce(&mut Connection) -> DbResult<T>) -> StorageResult<T> {
        self.initialize()?;
        let idle = lock(&self.idle).pop();
        let mut connection = match idle {
            Some(connection) => connection,
            None => self.connect().map_err(DbError::from)?,
        };
        let result = work(&mut connection);
        if connection.is_autocommit() {
            let mut idle = lock(&self.idle);
            if idle.len() < MAX_IDLE {
                idle.push(connection);
            }
        }
        Ok(result?)
    }

    fn connect(&self) -> rusqlite::Result<Connection> {
        let flags = OpenFlags::SQLITE_OPEN_READ_WRITE | OpenFlags::SQLITE_OPEN_CREATE | OpenFlags::SQLITE_OPEN_NO_MUTEX;
        let connection = Connection::open_with_flags(&self.file, flags)?;
        connection.busy_timeout(BUSY_TIMEOUT)?;
        connection.execute_batch(PRAGMAS)?;
        Ok(connection)
    }

    /// Opens and migrates the database once. The cache is not authoritative: a damaged file or one of a newer schema is
    /// moved aside and the next synchronization fills a new one.
    fn initialize(&self) -> StorageResult<()> {
        let mut ready = lock(&self.ready);
        if *ready {
            return Ok(());
        }
        if let Some(directory) = self.file.parent() {
            create_private_directory(directory).map_err(|e| io_error(&e))?;
        }
        let connection = match self.open_and_migrate()? {
            Opened::Ready(connection) => connection,
            Opened::Unusable(reason) => {
                let name = self.move_aside(&reason).map_err(|e| io_error(&e))?;
                warn!(
                    "The message cache ({reason}) was moved aside as {name}; a new cache is created and filled by the next \
                     synchronization."
                );
                match self.open_and_migrate()? {
                    Opened::Ready(connection) => connection,
                    Opened::Unusable(_) => return Err(StorageError("The message cache could not be recreated.".into())),
                }
            }
        };
        lock(&self.idle).push(connection);
        *ready = true;
        Ok(())
    }

    fn open_and_migrate(&self) -> StorageResult<Opened> {
        match self.connect().and_then(|mut connection| {
            Ok(match migrate(&mut connection)? {
                None => Opened::Ready(connection),
                Some(reason) => Opened::Unusable(reason),
            })
        }) {
            Ok(opened) => Ok(opened),
            Err(e) => match e.sqlite_error_code() {
                Some(code @ (ErrorCode::DatabaseCorrupt | ErrorCode::NotADatabase)) => {
                    error!("The message cache file is unreadable ({code:?}).");
                    Ok(Opened::Unusable("corrupt".into()))
                }
                _ => Err(DbError::from(e).into()),
            },
        }
    }

    /// Renames the database with its WAL and shared-memory files; the connection that found it unusable is closed.
    fn move_aside(&self, reason: &str) -> io::Result<String> {
        let with = |path: &Path, suffix: &str| {
            let mut path = path.as_os_str().to_owned();
            path.push(suffix);
            PathBuf::from(path)
        };
        let base = with(&self.file, &format!(".{reason}-{}", self.now().format("%Y%m%dT%H%M%S%3fZ")));
        let mut target = base.clone();
        let mut counter = 0;
        while target.exists() {
            counter += 1;
            target = with(&base, &format!("-{counter}"));
        }
        for suffix in ["-wal", "-shm", ""] {
            let source = with(&self.file, suffix);
            if source.exists() {
                fs::rename(source, with(&target, suffix))?;
            }
        }
        Ok(target.file_name().unwrap_or_default().to_string_lossy().into_owned())
    }
}

/// `Some(reason)` when the file must be moved aside.
fn migrate(connection: &mut Connection) -> rusqlite::Result<Option<String>> {
    let check: String = connection.query_row("PRAGMA quick_check;", [], |row| row.get(0))?;
    if check != "ok" {
        error!("The message cache failed its integrity check.");
        return Ok(Some("corrupt".into()));
    }
    connection.execute_batch(schema::CREATE_VERSION_TABLE)?;
    let version = schema_version(connection)?;
    if version > schema::CURRENT_VERSION {
        warn!(
            "The message cache was created by schema version {version}, newer than the supported version {}.",
            schema::CURRENT_VERSION
        );
        return Ok(Some(format!("newer-v{version}")));
    }
    for (target, statements) in schema::MIGRATIONS.into_iter().filter(|(v, _)| *v > version) {
        let transaction = connection.transaction_with_behavior(TransactionBehavior::Immediate)?;
        for statement in statements {
            transaction.execute_batch(statement)?;
        }
        transaction.execute(
            "INSERT INTO schema_version (id, version) VALUES (1, ?1) ON CONFLICT (id) DO UPDATE SET version = excluded.version;",
            [target],
        )?;
        transaction.commit()?;
        info!("Message cache schema migrated to version {target}.");
    }
    Ok(None)
}

pub(crate) fn schema_version(connection: &Connection) -> rusqlite::Result<i32> {
    let version = connection.query_row("SELECT version FROM schema_version WHERE id = 1;", [], |row| row.get(0));
    match version {
        Err(rusqlite::Error::QueryReturnedNoRows) => Ok(0),
        other => other,
    }
}

/// The text of a column; damaged text is repaired rather than failing the whole query.
pub(crate) fn text(row: &Row<'_>, index: usize) -> rusqlite::Result<Option<String>> {
    Ok(match row.get_ref(index)? {
        ValueRef::Text(bytes) | ValueRef::Blob(bytes) => Some(String::from_utf8_lossy(bytes).into_owned()),
        ValueRef::Integer(value) => Some(value.to_string()),
        ValueRef::Real(value) => Some(value.to_string()),
        ValueRef::Null => None,
    })
}

pub(crate) fn time_to_db(time: Option<DateTime<Utc>>) -> i64 {
    time.map_or(NO_TIME, |t| t.timestamp_millis())
}

pub(crate) fn time_from_db(milliseconds: i64) -> Option<DateTime<Utc>> {
    if milliseconds == NO_TIME { None } else { DateTime::from_timestamp_millis(milliseconds) }
}

/// A stored list of texts; `None` when the value is not one.
pub(crate) fn string_list(json: &str) -> Option<Vec<String>> {
    let list: Option<Vec<Option<String>>> = serde_json::from_str(json).ok()?;
    Some(list.unwrap_or_default().into_iter().flatten().collect())
}
