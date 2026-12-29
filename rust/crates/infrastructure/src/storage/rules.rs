//! Rule annotations, rule history and the ledger of executed actions. The tables live in the message cache database, so
//! they are migrated, moved aside and rebuilt with it. Bodies are never stored; history subjects are shortened.
use super::{
    SqliteMailboxCache,
    cache::read_keys,
    database::{Database, DbResult, string_list, text, time_from_db},
};
use crate::{json::to_compact, text::truncate_utf16};
use async_trait::async_trait;
use chrono::{DateTime, TimeDelta, Utc};
use mailmonitor_core::{accounts::AccountId, messages::MessageKey, rules::*, storage::StorageResult};
use rusqlite::{OptionalExtension, Row, Transaction, params, params_from_iter, types::Value};
use std::{
    collections::{HashMap, HashSet},
    sync::Arc,
};
use tracing::warn;
use uuid::Uuid;

/// History entries kept at most; the oldest are deleted first.
pub const MAX_HISTORY_ENTRIES: usize = 5000;
/// Ledger entries kept at most.
pub const MAX_LEDGER_ENTRIES: usize = 200_000;
pub(crate) const HISTORY_RETENTION: TimeDelta = TimeDelta::days(30);
/// Long enough that a message cannot be processed again while it is still cached.
const LEDGER_RETENTION: TimeDelta = TimeDelta::days(400);
const MAX_STORED_TEXT: usize = 4096;
const MAX_STALE_KEYS: usize = 10_000;

/// Uses the database (and time source) of the cache it was created from.
#[derive(Clone)]
pub struct SqliteRuleStore(Arc<Database>);

impl SqliteRuleStore {
    pub fn new(cache: &SqliteMailboxCache) -> Self {
        Self(cache.0.clone())
    }

    pub async fn get(&self, key: &MessageKey) -> StorageResult<Option<RuleAnnotation>> {
        Ok(self.get_many(std::slice::from_ref(key)).await?.remove(key))
    }
}

fn cut(text: Option<&str>, max: usize) -> Option<&str> {
    text.map(|t| truncate_utf16(t, max))
}

fn list<'a>(values: impl Iterator<Item = &'a str>) -> String {
    to_compact(&values.map(|v| truncate_utf16(v, MAX_STORED_TEXT)).collect::<Vec<_>>())
}

#[async_trait]
impl RuleAnnotationStore for SqliteRuleStore {
    async fn get_many(&self, keys: &[MessageKey]) -> StorageResult<HashMap<MessageKey, RuleAnnotation>> {
        if keys.is_empty() {
            return Ok(HashMap::new());
        }
        let keys: HashSet<MessageKey> = keys.iter().cloned().collect();
        self.0
            .read(move |connection| {
                let mut statement = connection.prepare_cached(
                    "SELECT rule_set_hash, highlight_color, categories_json, matched_rule_ids_json, matched_rule_names_json, \
                     suppress_notification, sound_requested, sound_name, evaluated_utc FROM rule_annotations \
                     WHERE account_id = ?1 AND provider_id = ?2;",
                )?;
                let mut found = HashMap::new();
                for key in keys {
                    let values = params![key.account_id.to_string(), key.provider_message_id];
                    if let Some(annotation) = statement.query_row(values, |row| read_annotation(&key, row)).optional()? {
                        found.insert(key, annotation);
                    }
                }
                Ok(found)
            })
            .await
    }

    async fn save(&self, annotations: Vec<RuleAnnotation>) -> StorageResult<()> {
        if annotations.is_empty() {
            return Ok(());
        }
        self.0
            .write(move |transaction, _| {
                // INSERT ... SELECT writes annotations of cached messages only; the foreign key would refuse the others.
                let mut statement = transaction.prepare_cached(
                    "INSERT INTO rule_annotations (account_id, provider_id, rule_set_hash, highlight_color, categories_json, \
                     matched_rule_ids_json, matched_rule_names_json, suppress_notification, sound_requested, sound_name, \
                     evaluated_utc) SELECT ?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11 \
                     WHERE EXISTS (SELECT 1 FROM messages WHERE account_id = ?1 AND provider_id = ?2) \
                     ON CONFLICT (account_id, provider_id) DO UPDATE SET rule_set_hash = excluded.rule_set_hash, \
                     highlight_color = excluded.highlight_color, categories_json = excluded.categories_json, \
                     matched_rule_ids_json = excluded.matched_rule_ids_json, \
                     matched_rule_names_json = excluded.matched_rule_names_json, \
                     suppress_notification = excluded.suppress_notification, sound_requested = excluded.sound_requested, \
                     sound_name = excluded.sound_name, evaluated_utc = excluded.evaluated_utc;",
                )?;
                for annotation in &annotations {
                    let ids: Vec<String> = annotation.matched_rule_ids.iter().map(Uuid::to_string).collect();
                    statement.execute(params![
                        annotation.key.account_id.to_string(),
                        annotation.key.provider_message_id,
                        annotation.rule_set_hash,
                        cut(annotation.highlight_color.as_deref(), 16),
                        list(annotation.categories.iter().take(RuleAnnotation::MAX_CATEGORIES).map(String::as_str)),
                        list(ids.iter().take(RuleAnnotation::MAX_MATCHED_RULES).map(String::as_str)),
                        list(annotation.matched_rule_names.iter().take(RuleAnnotation::MAX_MATCHED_RULES).map(String::as_str)),
                        annotation.suppress_notification,
                        annotation.sound_requested,
                        cut(annotation.sound_name.as_deref(), 64),
                        annotation.evaluated_utc.timestamp_millis()
                    ])?;
                }
                Ok(())
            })
            .await
    }

    async fn get_stale_keys(
        &self,
        rule_set_hash: &str,
        account: Option<AccountId>,
        limit: usize,
    ) -> StorageResult<Vec<MessageKey>> {
        let limit = limit.min(MAX_STALE_KEYS);
        if limit == 0 {
            return Ok(vec![]);
        }
        let account_filter = if account.is_some() { "AND m.account_id = ?3 " } else { "" };
        let sql = format!(
            "SELECT m.account_id, m.provider_id FROM messages m \
             LEFT JOIN rule_annotations ra ON ra.account_id = m.account_id AND ra.provider_id = m.provider_id \
             WHERE m.removed_utc IS NULL AND (ra.rule_set_hash IS NULL OR ra.rule_set_hash <> ?1) {account_filter}\
             ORDER BY m.received_utc DESC, m.account_id, m.provider_id LIMIT ?2;"
        );
        let mut values = vec![Value::Text(rule_set_hash.to_owned()), Value::Integer(limit as i64)];
        values.extend(account.map(|a| Value::Text(a.to_string())));
        self.0.read(move |connection| read_keys(&mut *connection.prepare_cached(&sql)?, &values)).await
    }

    async fn clear(&self) -> StorageResult<()> {
        self.0.write(|transaction, _| Ok(transaction.execute_batch("DELETE FROM rule_annotations;")?)).await
    }
}

#[async_trait]
impl RuleHistoryStore for SqliteRuleStore {
    async fn append(&self, entries: Vec<RuleHistoryEntry>) -> StorageResult<()> {
        if entries.is_empty() {
            return Ok(());
        }
        let now = self.0.now();
        self.0
            .write(move |transaction, _| {
                let mut statement = transaction.prepare_cached(
                    "INSERT INTO rule_history (time_utc, rule_id, rule_name, account_id, provider_id, action, action_argument, \
                     outcome, reason, subject) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10);",
                )?;
                for entry in entries.iter().take(MAX_HISTORY_ENTRIES) {
                    statement.execute(params![
                        entry.time_utc.timestamp_millis(),
                        entry.rule_id.to_string(),
                        truncate_utf16(&entry.rule_name, MAX_HISTORY_RULE_NAME),
                        entry.message.account_id.to_string(),
                        truncate_utf16(&entry.message.provider_message_id, MAX_STORED_TEXT),
                        entry.action as i32,
                        cut(entry.action_argument.as_deref(), MAX_HISTORY_REASON),
                        entry.outcome as i32,
                        cut(entry.reason.as_deref(), MAX_HISTORY_REASON),
                        cut(entry.subject.as_deref(), MAX_HISTORY_SUBJECT)
                    ])?;
                }
                prune(transaction, now)
            })
            .await
    }

    async fn query(&self, query: RuleHistoryQuery) -> StorageResult<Vec<RuleHistoryEntry>> {
        let limit = query.limit.min(MAX_HISTORY_LIMIT);
        if limit == 0 {
            return Ok(vec![]);
        }
        let mut filters = Vec::new();
        let mut values = Vec::new();
        if let Some(rule) = query.rule_id {
            filters.push("rule_id = ?");
            values.push(Value::Text(rule.to_string()));
        }
        if let Some(account) = query.account_id {
            filters.push("account_id = ?");
            values.push(Value::Text(account.to_string()));
        }
        values.push(Value::Integer(limit as i64));
        let filters = if filters.is_empty() { String::new() } else { format!(" WHERE {}", filters.join(" AND ")) };
        let sql = format!(
            "SELECT id, time_utc, rule_id, rule_name, account_id, provider_id, action, action_argument, outcome, reason, subject \
             FROM rule_history{filters} ORDER BY id DESC LIMIT ?;"
        );
        self.0
            .read(move |connection| {
                let mut statement = connection.prepare_cached(&sql)?;
                let mut rows = statement.query(params_from_iter(values))?;
                let mut entries = Vec::new();
                while let Some(row) = rows.next()? {
                    match read_history(row)? {
                        Some(entry) => entries.push(entry),
                        None => warn!("Skipped an unreadable rule history row."),
                    }
                }
                Ok(entries)
            })
            .await
    }

    async fn clear(&self, rule_id: Option<Uuid>) -> StorageResult<()> {
        self.0
            .write(move |transaction, _| {
                match rule_id {
                    Some(id) => transaction.execute("DELETE FROM rule_history WHERE rule_id = ?1;", [id.to_string()])?,
                    None => transaction.execute("DELETE FROM rule_history;", [])?,
                };
                Ok(())
            })
            .await
    }
}

#[async_trait]
impl RuleActionLedger for SqliteRuleStore {
    async fn try_record(&self, key: &RuleLedgerKey) -> StorageResult<bool> {
        let mut values = ledger_values(key);
        self.0
            .write(move |transaction, now| {
                values.push(Value::Integer(now));
                let inserted = transaction
                    .prepare_cached(
                        "INSERT INTO rule_action_ledger (rule_id, rule_hash, account_id, provider_id, action, disposition, detail, \
                         recorded_utc) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8) ON CONFLICT DO NOTHING;",
                    )?
                    .execute(params_from_iter(values))?;
                Ok(inserted == 1)
            })
            .await
    }

    async fn contains(&self, key: &RuleLedgerKey) -> StorageResult<bool> {
        let values = ledger_values(key);
        self.0
            .read(move |connection| {
                Ok(connection
                    .prepare_cached(
                        "SELECT 1 FROM rule_action_ledger WHERE rule_id = ?1 AND rule_hash = ?2 AND account_id = ?3 \
                         AND provider_id = ?4 AND action = ?5 AND disposition = ?6 AND detail = ?7;",
                    )?
                    .exists(params_from_iter(values))?)
            })
            .await
    }
}

fn ledger_values(key: &RuleLedgerKey) -> Vec<Value> {
    vec![
        Value::Text(key.rule_id.to_string()),
        Value::Text(key.rule_content_hash.clone()),
        Value::Text(key.message.account_id.to_string()),
        Value::Text(key.message.provider_message_id.clone()),
        Value::Integer(key.action as i64),
        Value::Integer(key.disposition as i64),
        Value::Text(cut(key.detail.as_deref(), MAX_HISTORY_REASON).unwrap_or_default().to_owned()),
    ]
}

/// Applies the retention (count and age) of history and ledger.
fn prune(transaction: &Transaction<'_>, now: DateTime<Utc>) -> DbResult<()> {
    for (sql, value) in [
        ("DELETE FROM rule_history WHERE time_utc < ?1;", (now - HISTORY_RETENTION).timestamp_millis()),
        (
            "DELETE FROM rule_history WHERE id <= (SELECT id FROM rule_history ORDER BY id DESC LIMIT 1 OFFSET ?1);",
            MAX_HISTORY_ENTRIES as i64,
        ),
        ("DELETE FROM rule_action_ledger WHERE recorded_utc < ?1;", (now - LEDGER_RETENTION).timestamp_millis()),
        (
            "DELETE FROM rule_action_ledger WHERE rowid IN \
             (SELECT rowid FROM rule_action_ledger ORDER BY recorded_utc DESC LIMIT -1 OFFSET ?1);",
            MAX_LEDGER_ENTRIES as i64,
        ),
    ] {
        transaction.prepare_cached(sql)?.execute([value])?;
    }
    Ok(())
}

fn read_annotation(key: &MessageKey, row: &Row<'_>) -> rusqlite::Result<RuleAnnotation> {
    let list = |index| {
        Ok::<_, rusqlite::Error>(match text(row, index)? {
            Some(json) => string_list(&json).unwrap_or_else(|| {
                warn!("Skipped an unreadable rule annotation value.");
                vec![]
            }),
            None => vec![],
        })
    };
    let ids: Vec<String> = list(3)?;
    Ok(RuleAnnotation {
        key: key.clone(),
        rule_set_hash: text(row, 0)?.unwrap_or_default(),
        evaluated_utc: DateTime::from_timestamp_millis(row.get(8)?).unwrap_or_default(),
        highlight_color: text(row, 1)?,
        categories: list(2)?,
        matched_rule_ids: ids.iter().filter_map(|id| Uuid::try_parse(id).ok()).filter(|id| !id.is_nil()).collect(),
        matched_rule_names: list(4)?,
        suppress_notification: row.get::<_, i64>(5)? != 0,
        sound_requested: row.get::<_, i64>(6)? != 0,
        sound_name: text(row, 7)?,
    })
}

fn read_history(row: &Row<'_>) -> rusqlite::Result<Option<RuleHistoryEntry>> {
    let outcome: i32 = row.get(8)?;
    let outcomes =
        [RuleHistoryOutcome::Simulated, RuleHistoryOutcome::Executed, RuleHistoryOutcome::Skipped, RuleHistoryOutcome::Failed];
    let (Some(time_utc), Some(rule_id), Some(account), Some(action), Some(outcome)) = (
        time_from_db(row.get(1)?),
        text(row, 2)?.and_then(|id| Uuid::try_parse(&id).ok()),
        text(row, 4)?.as_deref().and_then(AccountId::parse),
        RuleActionKind::from_i32(row.get(6)?),
        outcomes.into_iter().find(|o| *o as i32 == outcome),
    ) else {
        return Ok(None);
    };
    Ok(Some(RuleHistoryEntry {
        id: row.get(0)?,
        time_utc,
        rule_id,
        rule_name: text(row, 3)?.unwrap_or_default(),
        message: MessageKey::new(account, text(row, 5)?.unwrap_or_default()),
        action,
        action_argument: text(row, 7)?,
        outcome,
        reason: text(row, 9)?,
        subject: text(row, 10)?,
    }))
}
