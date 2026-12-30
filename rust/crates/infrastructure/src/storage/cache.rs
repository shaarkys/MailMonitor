//! The message cache.
use super::database::{Database, DbError, DbResult, schema_version, string_list, text, time_from_db, time_to_db};
use crate::{
    json::to_compact,
    text::{to_lower_invariant, truncate_utf16},
};
use async_trait::async_trait;
use chrono::TimeDelta;
use mailmonitor_core::{
    accounts::{AccountConnectionState, AccountId, AccountRuntimeStatus, AuthenticationStatus},
    clock::Clock,
    messages::{MailAddress, MessageKey, MessageSummary},
    providers::{MessageOperationKind, OperationState, SyncResult, SyncResultKind},
    storage::*,
};
use rusqlite::{Connection, OptionalExtension, Row, Transaction, named_params, params, params_from_iter, types::Value};
use serde::{Deserialize, Serialize};
use std::{
    collections::{BTreeMap, HashSet},
    path::{Path, PathBuf},
    sync::Arc,
    time::Duration,
};
use tracing::{debug, info, warn};

/// Hard upper bound of rows returned by one query.
pub const MAX_QUERY_LIMIT: usize = 10_000;
/// Upper bound of a stored error text (UTF-16 units).
pub const MAX_ERROR_LENGTH: usize = 2_000;
/// The notification ledger outlives cached messages, so one that a misbehaving server lists again never notifies twice.
const MINIMUM_NOTIFIED_RETENTION: TimeDelta = TimeDelta::days(90);

const MESSAGE_COLUMNS: &str = "m.account_id, m.provider_id, m.subject, m.from_name, m.from_address, m.to_json, m.received_utc, \
     m.size_bytes, m.size_approx, m.is_read, m.is_flagged, m.has_attachments, m.internet_message_id, m.headers_json, \
     m.folder_ids_json, m.first_seen_utc, m.local_json, m.last_op_kind, m.last_op_state, ra.rule_set_hash, ra.highlight_color, \
     ra.categories_json, ra.matched_rule_names_json, m.local_read, m.is_new, m.marked_for_delete";

// Rule annotations supply the highlight, categories and matched rules when present.
const MESSAGE_SOURCE: &str =
    "FROM messages m LEFT JOIN rule_annotations ra ON ra.account_id = m.account_id AND ra.provider_id = m.provider_id";

/// The read state the user sees: the local override, else the server state; unknown counts as unread.
const EFFECTIVE_READ: &str = "COALESCE(m.local_read, m.is_read, 0)";

/// A row of the same account with the same Message-ID, first seen before this one: the same message under an earlier key
/// (moved to, or also present in, another monitored folder).
const EARLIER_SIBLING: &str = "o.account_id = messages.account_id AND o.internet_message_id = messages.internet_message_id \
     AND o.provider_id <> messages.provider_id AND o.first_seen_utc < messages.first_seen_utc";

const SOFT_REMOVE_WITHOUT_SCOPE: &str = "AND removed_utc IS NULL AND NOT EXISTS (SELECT 1 FROM message_scopes s \
     WHERE s.account_id = messages.account_id AND s.provider_id = messages.provider_id);";

/// Stored form of a recipient.
#[derive(Serialize, Deserialize)]
struct StoredAddress {
    #[serde(skip_serializing_if = "Option::is_none")]
    name: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    address: Option<String>,
}

/// Stored local annotations; operation state and first-seen time have their own columns.
#[derive(Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
struct StoredLocalState {
    #[serde(skip_serializing_if = "Option::is_none")]
    highlight_color: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    categories: Option<Vec<String>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    matched_rules: Option<Vec<String>>,
}

/// [`MailboxCache`] in a local SQLite file (WAL). Values are always bound as parameters, times are UTC Unix milliseconds.
/// Clones share the database; the file is closed when the last one is dropped.
#[derive(Clone)]
pub struct SqliteMailboxCache(pub(super) Arc<Database>);

impl SqliteMailboxCache {
    pub fn new(file: impl Into<PathBuf>, clock: Arc<dyn Clock>) -> Self {
        Self(Arc::new(Database::new(file.into(), clock)))
    }
    pub fn database_file(&self) -> &Path {
        self.0.file()
    }
    /// Like `cleanup`, and compacts the file afterwards.
    pub async fn cleanup_and_compact(&self, retention: Duration) -> StorageResult<usize> {
        let deleted = self.cleanup(retention).await?;
        self.0.vacuum().await?;
        Ok(deleted)
    }

    /// Runs one keyed UPDATE per distinct message; returns the number of rows changed. `value` is `?3`.
    async fn update(&self, keys: &[MessageKey], sql: String, value: Value) -> StorageResult<usize> {
        if keys.is_empty() {
            return Ok(0);
        }
        let mut seen = HashSet::new();
        let keys: Vec<_> = keys.iter().filter(|k| seen.insert(*k)).cloned().collect();
        self.0
            .write(move |transaction, _| {
                let mut statement = transaction.prepare_cached(&sql)?;
                let mut changed = 0;
                for key in &keys {
                    require_id(&key.provider_message_id)?;
                    changed += statement.execute(params![key.account_id.to_string(), key.provider_message_id, value])?;
                }
                Ok(changed)
            })
            .await
    }
}

fn require_id(id: &str) -> DbResult<()> {
    if id.is_empty() { Err(DbError::Other("A message identifier or scope is empty.")) } else { Ok(()) }
}

fn validate(account: AccountId, result: &SyncResult) -> DbResult<()> {
    if result.upserts.iter().any(|m| m.key.account_id != account) || result.removed.iter().any(|k| k.account_id != account) {
        return Err(DbError::Other("A synchronization result contains a message of another account."));
    }
    if result.kind == SyncResultKind::CompleteSnapshot && result.complete_id_set.is_none() {
        return Err(DbError::Other("A complete snapshot must carry the complete identifier set."));
    }
    Ok(())
}

#[async_trait]
impl MailboxCache for SqliteMailboxCache {
    async fn initialize(&self) -> StorageResult<()> {
        self.0.ensure_ready().await
    }

    async fn get_cursor(&self, account: AccountId, scope: &str) -> StorageResult<Option<String>> {
        let scope = scope.to_owned();
        self.0
            .read(move |connection| {
                require_id(&scope)?;
                let sql = "SELECT cursor FROM cursors WHERE account_id = ?1 AND scope_id = ?2;";
                let mut statement = connection.prepare_cached(sql)?;
                Ok(statement.query_row(params![account.to_string(), scope], |row| text(row, 0)).optional()?.flatten())
            })
            .await
    }

    async fn apply_sync_result(&self, account: AccountId, scope: &str, result: SyncResult) -> StorageResult<SyncApplyResult> {
        let scope = scope.to_owned();
        self.0
            .write(move |transaction, now| {
                require_id(&scope)?;
                validate(account, &result)?;
                apply(transaction, &account.to_string(), &scope, &result, now)
            })
            .await
    }

    async fn query(&self, query: &MessageQuery) -> StorageResult<Vec<CachedMessage>> {
        let limit = query.limit.min(MAX_QUERY_LIMIT);
        if limit == 0 {
            return Ok(vec![]);
        }
        let (filters, mut values) = filters(query);
        let direction = if query.descending { "DESC" } else { "ASC" };
        let sort = match query.sort_by {
            MessageSortField::Sender => "m.from_address COLLATE NOCASE",
            MessageSortField::Subject => "m.subject COLLATE NOCASE",
            MessageSortField::Size => "m.size_bytes",
            MessageSortField::Account => "m.account_id",
            MessageSortField::ReceivedUtc => "m.received_utc",
        };
        // Constant fragments and parameter marks only; the tie-break keeps pages from overlapping.
        let sql = format!(
            "SELECT {MESSAGE_COLUMNS} {MESSAGE_SOURCE}{filters} ORDER BY {sort} {direction}, m.account_id {direction}, \
             m.provider_id {direction} LIMIT ? OFFSET ?;"
        );
        values.push(Value::Integer(limit as i64));
        values.push(Value::Integer(i64::try_from(query.offset).unwrap_or(i64::MAX)));
        self.0
            .read(move |connection| {
                let mut statement = connection.prepare_cached(&sql)?;
                let mut rows = statement.query(params_from_iter(values))?;
                let mut messages = Vec::new();
                while let Some(row) = rows.next()? {
                    messages.extend(read_message(row)?);
                }
                Ok(messages)
            })
            .await
    }

    async fn count(&self, query: &MessageQuery) -> StorageResult<usize> {
        let (filters, values) = filters(query);
        let sql = format!("SELECT COUNT(*) FROM messages m{filters};");
        self.0
            .read(move |connection| {
                let mut statement = connection.prepare_cached(&sql)?;
                let count: i64 = statement.query_row(params_from_iter(values), |row| row.get(0))?;
                Ok(usize::try_from(count).unwrap_or(0))
            })
            .await
    }

    async fn get(&self, key: &MessageKey) -> StorageResult<Option<CachedMessage>> {
        let key = key.clone();
        self.0
            .read(move |connection| {
                let mut statement = connection.prepare_cached(&format!(
                    "SELECT {MESSAGE_COLUMNS} {MESSAGE_SOURCE} \
                     WHERE m.account_id = ?1 AND m.provider_id = ?2 AND m.removed_utc IS NULL;"
                ))?;
                let found =
                    statement.query_row(params![key.account_id.to_string(), key.provider_message_id], read_message).optional()?;
                Ok(found.flatten())
            })
            .await
    }

    async fn set_local_state(&self, key: &MessageKey, state: &LocalMessageState) -> StorageResult<()> {
        let list = |values: &Vec<String>| (!values.is_empty()).then(|| values.clone());
        let stored = to_compact(&StoredLocalState {
            highlight_color: state.highlight_color.clone(),
            categories: list(&state.categories),
            matched_rules: list(&state.matched_rules),
        });
        let (kind, operation) = (state.last_operation_kind.map(|k| k as i32), state.last_operation_state.map(|s| s as i32));
        let key = key.clone();
        self.0
            .write(move |transaction, _| {
                // The first-seen time belongs to the cache and is not overwritten.
                let changed = transaction.execute(
                    "UPDATE messages SET local_json = ?3, last_op_kind = ?4, last_op_state = ?5 \
                     WHERE account_id = ?1 AND provider_id = ?2;",
                    params![key.account_id.to_string(), key.provider_message_id, stored, kind, operation],
                )?;
                if changed == 0 {
                    debug!("set_local_state ignored an unknown message.");
                }
                Ok(())
            })
            .await
    }

    async fn set_local_read(&self, keys: &[MessageKey], read: Option<bool>) -> StorageResult<usize> {
        let sql = "UPDATE messages SET local_read = ?3, is_new = CASE WHEN COALESCE(?3, is_read, 0) = 1 THEN 0 ELSE is_new END \
                   WHERE account_id = ?1 AND provider_id = ?2;";
        self.update(keys, sql.into(), read.map(i64::from).into()).await
    }

    async fn mark_new(&self, keys: &[MessageKey]) -> StorageResult<usize> {
        // A message known before under another key keeps its local read state (unless the server read state differs: the
        // server wins, as in the upsert) and is not new mail. `?3` is unused but bound for every keyed update.
        let inherit = format!(
            "UPDATE messages SET local_read = (SELECT o.local_read FROM messages o WHERE {EARLIER_SIBLING} \
             AND o.local_read IS NOT NULL AND o.is_read IS messages.is_read ORDER BY o.last_seen_utc DESC LIMIT 1) \
             WHERE account_id = ?1 AND provider_id = ?2 AND ?3 IS NULL AND local_read IS NULL \
             AND internet_message_id IS NOT NULL AND internet_message_id <> '' \
             AND EXISTS (SELECT 1 FROM messages o WHERE {EARLIER_SIBLING} AND o.local_read IS NOT NULL \
             AND o.is_read IS messages.is_read);"
        );
        self.update(keys, inherit, Value::Null).await?;
        let mark = format!(
            "UPDATE messages SET is_new = 1 WHERE account_id = ?1 AND provider_id = ?2 AND ?3 IS NULL AND is_new = 0 \
             AND removed_utc IS NULL AND COALESCE(local_read, is_read, 0) = 0 \
             AND (internet_message_id IS NULL OR internet_message_id = '' \
             OR NOT EXISTS (SELECT 1 FROM messages o WHERE {EARLIER_SIBLING}));"
        );
        self.update(keys, mark, Value::Null).await
    }

    async fn clear_new(&self, keys: &[MessageKey]) -> StorageResult<usize> {
        let sql = "UPDATE messages SET is_new = ?3 WHERE account_id = ?1 AND provider_id = ?2 AND is_new = 1;";
        self.update(keys, sql.into(), Value::Integer(0)).await
    }

    async fn clear_all_new(&self) -> StorageResult<usize> {
        self.0.write(|transaction, _| Ok(transaction.execute("UPDATE messages SET is_new = 0 WHERE is_new = 1;", [])?)).await
    }

    async fn set_marked_for_delete(&self, keys: &[MessageKey], marked: bool) -> StorageResult<usize> {
        let sql = "UPDATE messages SET marked_for_delete = ?3 WHERE account_id = ?1 AND provider_id = ?2 \
                   AND removed_utc IS NULL AND marked_for_delete <> ?3;";
        self.update(keys, sql.into(), Value::Integer(marked.into())).await
    }

    async fn get_marked_for_delete(&self) -> StorageResult<Vec<MessageKey>> {
        self.0
            .read(|connection| {
                let mut statement = connection.prepare_cached(
                    "SELECT account_id, provider_id FROM messages WHERE marked_for_delete = 1 AND removed_utc IS NULL \
                     ORDER BY account_id, received_utc DESC, provider_id;",
                )?;
                read_keys(&mut statement, &[])
            })
            .await
    }

    async fn record_operation_state(
        &self,
        keys: &[MessageKey],
        kind: MessageOperationKind,
        state: OperationState,
    ) -> StorageResult<()> {
        if keys.is_empty() {
            return Ok(());
        }
        let keys = keys.to_vec();
        self.0
            .write(move |transaction, _| {
                let mut statement = transaction.prepare_cached(
                    "UPDATE messages SET last_op_kind = ?3, last_op_state = ?4 WHERE account_id = ?1 AND provider_id = ?2;",
                )?;
                for key in &keys {
                    statement.execute(params![key.account_id.to_string(), key.provider_message_id, kind as i32, state as i32])?;
                }
                Ok(())
            })
            .await
    }

    async fn mark_notified(&self, keys: &[MessageKey]) -> StorageResult<Vec<MessageKey>> {
        if keys.is_empty() {
            return Ok(vec![]);
        }
        let keys = keys.to_vec();
        self.0
            .write(move |transaction, now| {
                let mut statement = transaction.prepare_cached(
                    "INSERT OR IGNORE INTO notified (account_id, provider_id, notified_utc) VALUES (?1, ?2, ?3);",
                )?;
                let mut inserted = Vec::new();
                for key in keys {
                    require_id(&key.provider_message_id)?;
                    if statement.execute(params![key.account_id.to_string(), key.provider_message_id, now])? == 1 {
                        inserted.push(key);
                    }
                }
                Ok(inserted)
            })
            .await
    }

    async fn get_status(&self, account: AccountId) -> StorageResult<Option<AccountRuntimeStatus>> {
        self.0
            .read(move |connection| {
                let mut statement = connection.prepare_cached(
                    "SELECT state, authentication, last_attempt_utc, last_success_utc, next_scheduled_utc, last_error, \
                     consecutive_failures FROM account_status WHERE account_id = ?1;",
                )?;
                let status = statement.query_row([account.to_string()], |row| {
                    let time = |index| Ok::<_, rusqlite::Error>(row.get::<_, Option<i64>>(index)?.and_then(time_from_db));
                    Ok(AccountRuntimeStatus {
                        account_id: account,
                        state: connection_state(row.get(0)?),
                        authentication: authentication_status(row.get(1)?),
                        last_attempt_utc: time(2)?,
                        last_success_utc: time(3)?,
                        next_scheduled_utc: time(4)?,
                        last_error: text(row, 5)?,
                        consecutive_failures: row.get(6)?,
                    })
                });
                Ok(status.optional()?)
            })
            .await
    }

    async fn set_status(&self, status: &AccountRuntimeStatus) -> StorageResult<()> {
        let status = status.clone();
        self.0
            .write(move |transaction, now| {
                let time = |t: Option<chrono::DateTime<chrono::Utc>>| t.map(|t| t.timestamp_millis());
                transaction.execute(
                    "INSERT INTO account_status (account_id, state, authentication, last_attempt_utc, last_success_utc, \
                     next_scheduled_utc, last_error, consecutive_failures, updated_utc) \
                     VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9) \
                     ON CONFLICT (account_id) DO UPDATE SET state = excluded.state, authentication = excluded.authentication, \
                     last_attempt_utc = excluded.last_attempt_utc, last_success_utc = excluded.last_success_utc, \
                     next_scheduled_utc = excluded.next_scheduled_utc, last_error = excluded.last_error, \
                     consecutive_failures = excluded.consecutive_failures, updated_utc = excluded.updated_utc;",
                    params![
                        status.account_id.to_string(),
                        status.state as i32,
                        status.authentication as i32,
                        time(status.last_attempt_utc),
                        time(status.last_success_utc),
                        time(status.next_scheduled_utc),
                        status.last_error.as_deref().map(|e| truncate_utf16(e, MAX_ERROR_LENGTH)),
                        status.consecutive_failures,
                        now
                    ],
                )?;
                Ok(())
            })
            .await
    }

    async fn retain_scopes(&self, account: AccountId, scopes: &[String]) -> StorageResult<usize> {
        let retained: HashSet<String> = scopes.iter().filter(|s| !s.is_empty()).cloned().collect();
        self.0
            .write(move |transaction, now| {
                let account = account.to_string();
                let known: Vec<String> = transaction
                    .prepare_cached(
                        "SELECT DISTINCT scope_id FROM message_scopes WHERE account_id = ?1 \
                         UNION SELECT scope_id FROM cursors WHERE account_id = ?1;",
                    )?
                    .query_map([&account], |row| row.get(0))?
                    .collect::<rusqlite::Result<_>>()?;
                let stale: Vec<_> = known.into_iter().filter(|s| !retained.contains(s)).collect();
                if stale.is_empty() {
                    return Ok(0);
                }
                for scope in &stale {
                    transaction
                        .execute("DELETE FROM message_scopes WHERE account_id = ?1 AND scope_id = ?2;", params![account, scope])?;
                    delete_cursor(transaction, &account, scope)?;
                }
                let sql = format!(
                    "UPDATE messages SET removed_utc = ?2, marked_for_delete = 0 WHERE account_id = ?1 {SOFT_REMOVE_WITHOUT_SCOPE}"
                );
                let removed = transaction.execute(&sql, params![account, now])?;
                info!(
                    "Retired {} unmonitored scope(s) of account {account}; {removed} message(s) removed from the cache.",
                    stale.len()
                );
                Ok(removed)
            })
            .await
    }

    async fn delete_account_data(&self, account: AccountId) -> StorageResult<()> {
        self.0
            .write(move |transaction, _| {
                for table in [
                    "message_scopes",
                    "messages",
                    "cursors",
                    "notified",
                    "account_status",
                    "rule_annotations",
                    "rule_history",
                    "rule_action_ledger",
                    "agent_handoffs",
                ] {
                    transaction.execute(&format!("DELETE FROM {table} WHERE account_id = ?1;"), [account.to_string()])?;
                }
                Ok(())
            })
            .await?;
        info!("Deleted all cached data of account {account}.");
        Ok(())
    }

    /// Deletes messages removed longer than `retention` ago, and notification records older than that (at least 90 days)
    /// whose message no longer exists.
    async fn cleanup(&self, retention: Duration) -> StorageResult<usize> {
        // More than a century means "keep".
        let retention = TimeDelta::from_std(retention).unwrap_or(TimeDelta::MAX).min(TimeDelta::days(36_500));
        let now = self.0.now();
        let messages_before = (now - retention).timestamp_millis();
        let ledger_before = (now - retention.max(MINIMUM_NOTIFIED_RETENTION)).timestamp_millis();
        let deleted = self
            .0
            .write(move |transaction, now| {
                super::handoffs::delete_old(transaction, now)?;
                let messages = transaction
                    .execute("DELETE FROM messages WHERE removed_utc IS NOT NULL AND removed_utc < ?1;", [messages_before])?;
                let ledger = transaction.execute(
                    "DELETE FROM notified WHERE notified_utc < ?1 AND NOT EXISTS (SELECT 1 FROM messages m \
                     WHERE m.account_id = notified.account_id AND m.provider_id = notified.provider_id);",
                    [ledger_before],
                )?;
                Ok(messages + ledger)
            })
            .await?;
        info!("Cache cleanup deleted {deleted} row(s).");
        Ok(deleted)
    }

    async fn statistics(&self) -> StorageResult<CacheStatistics> {
        self.0
            .read(|connection| {
                // Unlike the length of the file, the page count includes what is still in the write-ahead log.
                let pragma = |name| connection.pragma_query_value(None, name, |row| row.get::<_, i64>(0));
                let sql = "SELECT COUNT(*) FROM messages WHERE removed_utc IS NULL;";
                Ok(CacheStatistics {
                    message_count: connection.query_row(sql, [], |row| row.get(0))?,
                    database_size_bytes: pragma("page_count")?.saturating_mul(pragma("page_size")?),
                    schema_version: schema_version(connection)?,
                    sqlite_version: rusqlite::version().to_owned(),
                })
            })
            .await
    }
}

fn apply(transaction: &Transaction<'_>, account: &str, scope: &str, result: &SyncResult, now: i64) -> DbResult<SyncApplyResult> {
    if result.kind == SyncResultKind::CursorInvalid {
        delete_cursor(transaction, account, scope)?;
        info!("The sync cursor of account {account} was invalidated; a full resynchronization follows.");
        return Ok(SyncApplyResult::default());
    }

    let mut applied = SyncApplyResult::default();
    {
        let sql = "INSERT OR IGNORE INTO message_scopes (account_id, scope_id, provider_id) VALUES (?1, ?2, ?3);";
        let mut add_to_scope = transaction.prepare_cached(sql)?;
        for summary in &result.upserts {
            let inserted = upsert(transaction, account, summary, now)?;
            add_to_scope.execute(params![account, scope, summary.key.provider_message_id])?;
            if inserted {
                applied.newly_discovered.push(summary.key.clone());
            } else {
                applied.updated += 1;
            }
        }
    }

    match result.kind {
        SyncResultKind::Incremental => {
            for key in &result.removed {
                applied.removed += remove_from_scope(transaction, account, scope, &key.provider_message_id, now)?;
            }
        }
        SyncResultKind::CompleteSnapshot => {
            let listed = result.complete_id_set.iter().flatten().map(String::as_str);
            let upserted = result.upserts.iter().map(|m| m.key.provider_message_id.as_str());
            let present: HashSet<&str> = listed.chain(upserted).collect();
            let members: Vec<String> = transaction
                .prepare_cached("SELECT provider_id FROM message_scopes WHERE account_id = ?1 AND scope_id = ?2;")?
                .query_map(params![account, scope], |row| row.get(0))?
                .collect::<rusqlite::Result<_>>()?;
            for id in members.iter().filter(|id| !present.contains(id.as_str())) {
                applied.removed += remove_from_scope(transaction, account, scope, id, now)?;
            }
        }
        // A partial listing never implies deletion, not even for explicitly reported keys.
        SyncResultKind::Partial if !result.removed.is_empty() => {
            warn!("Ignored {} removal(s) reported in a partial sync result.", result.removed.len());
        }
        SyncResultKind::Partial | SyncResultKind::CursorInvalid => {}
    }

    match &result.next_cursor {
        None => delete_cursor(transaction, account, scope)?,
        Some(cursor) => {
            transaction.execute(
                "INSERT INTO cursors (account_id, scope_id, cursor, updated_utc) VALUES (?1, ?2, ?3, ?4) \
                 ON CONFLICT (account_id, scope_id) DO UPDATE SET cursor = excluded.cursor, updated_utc = excluded.updated_utc;",
                params![account, scope, cursor, now],
            )?;
        }
    }
    debug!(
        "Applied {:?} sync result for account {account}: {} new, {} updated, {} removed.",
        result.kind,
        applied.newly_discovered.len(),
        applied.updated,
        applied.removed
    );
    Ok(applied)
}

/// `true` for a message not known before. A message that was removed and appears again is updated, so it keeps its local
/// state and first-seen time and is not reported as new. When the server reports a different read state than stored, the
/// local override is dropped: the server wins. SET expressions see the old row.
fn upsert(transaction: &Transaction<'_>, account: &str, summary: &MessageSummary, now: i64) -> DbResult<bool> {
    let id = &summary.key.provider_message_id;
    let exists = transaction
        .prepare_cached("SELECT 1 FROM messages WHERE account_id = ?1 AND provider_id = ?2;")?
        .exists(params![account, id])?;
    let sql = if exists {
        "UPDATE messages SET subject = :subject, from_name = :from_name, from_address = :from_address, to_json = :to, \
         local_read = CASE WHEN is_read IS :is_read THEN local_read ELSE NULL END, \
         is_new = CASE WHEN COALESCE(CASE WHEN is_read IS :is_read THEN local_read ELSE NULL END, :is_read, 0) = 1 \
         THEN 0 ELSE is_new END, \
         received_utc = :received, size_bytes = :size, size_approx = :size_approx, is_read = :is_read, is_flagged = :is_flagged, \
         has_attachments = :has_attachments, internet_message_id = :message_id, headers_json = :headers, \
         folder_ids_json = :folders, search_text = :search, last_seen_utc = :now, removed_utc = NULL \
         WHERE account_id = :account AND provider_id = :provider;"
    } else {
        "INSERT INTO messages (account_id, provider_id, subject, from_name, from_address, to_json, received_utc, size_bytes, \
         size_approx, is_read, is_flagged, has_attachments, internet_message_id, headers_json, folder_ids_json, search_text, \
         first_seen_utc, last_seen_utc) VALUES (:account, :provider, :subject, :from_name, :from_address, :to, :received, :size, \
         :size_approx, :is_read, :is_flagged, :has_attachments, :message_id, :headers, :folders, :search, :now, :now);"
    };
    let from_name = summary.from.as_ref().and_then(|f| f.display_name.as_deref());
    let from_address = summary.from.as_ref().map(|f| f.address.as_str());
    let to: Vec<_> =
        summary.to.iter().map(|a| StoredAddress { name: a.display_name.clone(), address: Some(a.address.clone()) }).collect();
    let search = [summary.subject.as_str(), from_name.unwrap_or_default(), from_address.unwrap_or_default()].join("\n");
    transaction.prepare_cached(sql)?.execute(named_params! {
        ":account": account,
        ":provider": id,
        ":subject": summary.subject,
        ":from_name": from_name,
        ":from_address": from_address,
        ":to": to_compact(&to),
        ":received": time_to_db(summary.received_utc),
        ":size": summary.size_bytes,
        ":size_approx": summary.size_is_approximate,
        ":is_read": summary.is_read,
        ":is_flagged": summary.is_flagged,
        ":has_attachments": summary.has_attachments,
        ":message_id": summary.internet_message_id,
        ":headers": to_compact(&summary.headers),
        ":folders": to_compact(&summary.folder_ids),
        ":search": to_lower_invariant(&search),
        ":now": now,
    })?;
    Ok(!exists)
}

/// Removes the scope membership, and the message when no scope contains it any more.
fn remove_from_scope(transaction: &Transaction<'_>, account: &str, scope: &str, id: &str, now: i64) -> DbResult<usize> {
    transaction
        .prepare_cached("DELETE FROM message_scopes WHERE account_id = ?1 AND scope_id = ?2 AND provider_id = ?3;")?
        .execute(params![account, scope, id])?;
    let sql = format!(
        "UPDATE messages SET removed_utc = ?3, marked_for_delete = 0 WHERE account_id = ?1 AND provider_id = ?2 \
         {SOFT_REMOVE_WITHOUT_SCOPE}"
    );
    Ok(transaction.prepare_cached(&sql)?.execute(params![account, id, now])?)
}

fn delete_cursor(connection: &Connection, account: &str, scope: &str) -> DbResult<()> {
    connection.execute("DELETE FROM cursors WHERE account_id = ?1 AND scope_id = ?2;", params![account, scope])?;
    Ok(())
}

/// The WHERE clause (constant fragments and parameter marks) and its values in order.
fn filters(query: &MessageQuery) -> (String, Vec<Value>) {
    let mut sql = String::from(" WHERE m.removed_utc IS NULL");
    let mut values = Vec::new();
    let accounts: HashSet<_> = query.accounts.iter().collect();
    if !accounts.is_empty() {
        sql += &format!(" AND m.account_id IN ({})", vec!["?"; accounts.len()].join(", "));
        values.extend(accounts.into_iter().map(|a| Value::Text(a.to_string())));
    }
    if let Some(folder) = query.folder_id.as_deref().filter(|f| !f.is_empty()) {
        sql += " AND EXISTS (SELECT 1 FROM message_scopes s WHERE s.account_id = m.account_id \
                AND s.provider_id = m.provider_id AND s.scope_id = ?)";
        values.push(Value::Text(folder.to_owned()));
    }
    if let Some(search) = query.search_text.as_deref().map(str::trim).filter(|s| !s.is_empty()) {
        sql += " AND m.search_text LIKE ? ESCAPE '\\'";
        let escaped = to_lower_invariant(search).replace('\\', "\\\\").replace('%', "\\%").replace('_', "\\_");
        values.push(Value::Text(format!("%{escaped}%")));
    }
    if query.unread_only {
        sql += &format!(" AND {EFFECTIVE_READ} = 0");
    }
    if query.read_messages_only {
        sql += &format!(" AND {EFFECTIVE_READ} = 1");
    }
    if query.new_only {
        sql += " AND m.is_new = 1";
    }
    if query.flagged_only {
        sql += " AND m.is_flagged = 1";
    }
    (sql, values)
}

/// `None` (and a log entry) for a row without a usable account id.
fn read_message(row: &Row<'_>) -> rusqlite::Result<Option<CachedMessage>> {
    let Some(account) = text(row, 0)?.as_deref().and_then(AccountId::parse) else {
        invalid("account_id");
        return Ok(None);
    };
    let required = |index| Ok::<_, rusqlite::Error>(text(row, index)?.unwrap_or_default());
    let flag = |index| Ok::<_, rusqlite::Error>(row.get::<_, Option<i64>>(index)?.map(|v| v != 0));
    let list = |index| {
        let stored = text(row, index)?;
        Ok::<_, rusqlite::Error>(stored.map_or_else(Vec::new, |json| or_default(string_list(&json), "list")))
    };

    let (from_name, from_address) = (text(row, 3)?, text(row, 4)?);
    let to: Option<Vec<StoredAddress>> = serde_json::from_str(&required(5)?).ok();
    let stored_headers: Option<BTreeMap<String, Option<Vec<Option<String>>>>> = serde_json::from_str(&required(13)?).ok();
    let mut headers = BTreeMap::<String, Vec<String>>::new();
    for (name, values) in or_default(stored_headers, "headers") {
        headers.entry(to_lower_invariant(&name)).or_default().extend(values.into_iter().flatten().flatten());
    }
    let summary = MessageSummary {
        key: MessageKey::new(account, required(1)?),
        folder_ids: list(14)?,
        subject: required(2)?,
        from: (from_name.is_some() || from_address.is_some())
            .then(|| MailAddress { display_name: from_name, address: from_address.unwrap_or_default() }),
        to: or_default(to, "recipients")
            .into_iter()
            .map(|a| MailAddress { display_name: a.name, address: a.address.unwrap_or_default() })
            .collect(),
        received_utc: time_from_db(row.get(6)?),
        size_bytes: row.get(7)?,
        size_is_approximate: flag(8)?.unwrap_or(false),
        is_read: flag(9)?,
        is_flagged: flag(10)?,
        has_attachments: flag(11)?,
        internet_message_id: text(row, 12)?,
        headers,
    };

    let (highlight_color, categories, matched_rules) = if text(row, 19)?.is_some() {
        (text(row, 20)?, list(21)?, list(22)?)
    } else {
        let stored = match text(row, 16)? {
            Some(json) => or_default(serde_json::from_str::<Option<StoredLocalState>>(&json).ok(), "local state"),
            None => None,
        };
        let stored = stored.unwrap_or_default();
        (stored.highlight_color, stored.categories.unwrap_or_default(), stored.matched_rules.unwrap_or_default())
    };
    let local = LocalMessageState {
        highlight_color,
        categories,
        matched_rules,
        last_operation_kind: row.get::<_, Option<i32>>(17)?.and_then(MessageOperationKind::from_i32),
        last_operation_state: row.get::<_, Option<i32>>(18)?.and_then(OperationState::from_i32),
        first_seen_utc: time_from_db(row.get(15)?),
        local_read: flag(23)?,
        is_new: flag(24)?.unwrap_or(false),
        marked_for_delete: flag(25)?.unwrap_or(false),
    };
    Ok(Some(CachedMessage { summary, local }))
}

/// Message keys from the first two columns; unreadable rows are skipped.
pub(super) fn read_keys(statement: &mut rusqlite::Statement<'_>, values: &[Value]) -> DbResult<Vec<MessageKey>> {
    let mut rows = statement.query(params_from_iter(values))?;
    let mut keys = Vec::new();
    while let Some(row) = rows.next()? {
        match (text(row, 0)?.as_deref().and_then(AccountId::parse), text(row, 1)?) {
            (Some(account), Some(id)) => keys.push(MessageKey::new(account, id)),
            _ => invalid("account_id"),
        }
    }
    Ok(keys)
}

fn or_default<T: Default>(value: Option<T>, item: &str) -> T {
    value.unwrap_or_else(|| {
        invalid(item);
        T::default()
    })
}

fn invalid(item: &str) {
    warn!("Skipped an unreadable cached value ({item}).");
}

fn connection_state(value: i32) -> AccountConnectionState {
    use AccountConnectionState::*;
    [Unknown, Idle, Synchronizing, Error, Paused, Disabled].into_iter().find(|s| *s as i32 == value).unwrap_or(Unknown)
}

fn authentication_status(value: i32) -> AuthenticationStatus {
    use AuthenticationStatus::*;
    [Unknown, Valid, InteractionRequired, BlockedByPolicy, CredentialStoreUnavailable]
        .into_iter()
        .find(|s| *s as i32 == value)
        .unwrap_or(Unknown)
}
