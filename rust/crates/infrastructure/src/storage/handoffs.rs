//! Queue and history of messages handed over to agents (ADR 0023), in the message cache database. The passed data is kept
//! only while a case is open.
use super::{
    SqliteMailboxCache,
    database::{Database, text, time_from_db, time_to_db},
};
use crate::text::truncate_utf16;
use async_trait::async_trait;
use chrono::{DateTime, TimeDelta, Utc};
use mailmonitor_core::{
    accounts::AccountId, agents::*, messages::MessageKey, rules::MAX_HISTORY_RULE_NAME, storage::StorageResult,
};
use rusqlite::{Row, Transaction, params};
use std::sync::Arc;
use tracing::warn;
use uuid::Uuid;

/// Longer than [`MAX_MESSAGE_AGE`], so a forgotten message is too old to be handed over again.
const RETENTION: TimeDelta = TimeDelta::days(30);
const MAX_ENTRIES: i64 = 5000;
const MAX_TEXT: usize = 1000;
const COLUMNS: &str = "case_id, rule_id, rule_name, account_id, target_id, target_name, created_utc, state, reason, attempts, \
                       next_attempt_utc, sender_name, sender_address, subject, received_utc, consent, \
                       announcement";

/// Uses the database (and time source) of the cache it was created from.
#[derive(Clone)]
pub struct SqliteHandoffStore(Arc<Database>);

impl SqliteHandoffStore {
    pub fn new(cache: &SqliteMailboxCache) -> Self {
        Self(cache.0.clone())
    }
}

#[async_trait]
impl HandoffStore for SqliteHandoffStore {
    async fn add(&self, case: HandoffCase, message: MessageKey, content_identity: Option<MessageKey>) -> StorageResult<bool> {
        self.0.write(move |transaction, now| Ok(insert(transaction, now, case, message, content_identity)?)).await
    }

    async fn add_again(
        &self,
        case: HandoffCase,
        message: MessageKey,
        content_identity: Option<MessageKey>,
    ) -> StorageResult<bool> {
        self.0
            .write(move |transaction, now| {
                // The closed case gives up the message, so that the new one can have it. It still counts for the hourly limit.
                transaction
                    .prepare_cached(
                        "UPDATE agent_handoffs SET provider_id = 'repeated:' || case_id, content_id = NULL WHERE rule_id = ?1 \
                         AND account_id = ?2 AND (provider_id = ?3 OR content_id = ?4) AND state NOT IN (0, 1, 8, 9);",
                    )?
                    .execute(params![
                        case.rule_id.to_string(),
                        case.account_id.to_string(),
                        message.provider_message_id,
                        content_identity.as_ref().map(|k| k.provider_message_id.as_str()),
                    ])?;
                Ok(insert(transaction, now, case, message, content_identity)?)
            })
            .await
    }

    async fn seen_before(&self, message: &MessageKey) -> StorageResult<bool> {
        let message = message.clone();
        self.0
            .read(move |connection| {
                // Without a Message-ID the time of receipt and the size must be the same too.
                connection
                    .prepare_cached(
                        "SELECT EXISTS (SELECT 1 FROM messages m JOIN messages o ON o.account_id = m.account_id \
                         AND o.internet_message_id IS m.internet_message_id WHERE m.account_id = ?1 AND m.provider_id = ?2 \
                         AND o.provider_id <> m.provider_id AND o.first_seen_utc < m.first_seen_utc AND o.subject = m.subject \
                         AND o.from_address IS m.from_address AND (trim(coalesce(m.internet_message_id, '')) <> '' \
                         OR (o.received_utc = m.received_utc AND o.size_bytes IS m.size_bytes)));",
                    )?
                    .query_row(params![message.account_id.to_string(), message.provider_message_id], |row| row.get(0))
                    .map_err(Into::into)
            })
            .await
    }

    async fn open_cases(&self) -> StorageResult<Vec<HandoffCase>> {
        self.0
            .read(|connection| {
                let sql = format!("SELECT {COLUMNS} FROM agent_handoffs WHERE state IN (0, 1, 8, 9) ORDER BY rowid;");
                let cases = connection.prepare_cached(&sql)?.query_map([], read_case)?.collect::<Result<Vec<_>, _>>()?;
                Ok(readable(cases))
            })
            .await
    }

    async fn update(&self, case: HandoffCase, expected: HandoffState) -> StorageResult<bool> {
        self.0
            .write(move |transaction, _| {
                let changed = transaction
                    .prepare_cached(
                        "UPDATE agent_handoffs SET state = ?2, reason = ?3, attempts = ?4, next_attempt_utc = ?5, announcement = ?7, \
                         sender_name = CASE WHEN ?2 IN (0, 1, 8, 9) THEN sender_name END, \
                         sender_address = CASE WHEN ?2 IN (0, 1, 8, 9) THEN sender_address END, \
                         subject = CASE WHEN ?2 IN (0, 1, 8, 9) THEN subject END, \
                         received_utc = CASE WHEN ?2 IN (0, 1, 8, 9) THEN received_utc END \
                         WHERE case_id = ?1 AND state = ?6;",
                    )?
                    .execute(params![
                        case.id.to_string(),
                        case.state as i32,
                        case.reason,
                        case.attempts,
                        case.next_attempt_utc.timestamp_millis(),
                        expected as i32,
                        case.announcement,
                    ])?;
                Ok(changed == 1)
            })
            .await
    }

    async fn sent_since(&self, target: Uuid, since: DateTime<Utc>) -> StorageResult<usize> {
        self.0
            .read(move |connection| {
                // `next_attempt_utc` is the time of the last attempt once a case is no longer waiting.
                let count: i64 = connection
                    .prepare_cached(
                        "SELECT count(*) FROM agent_handoffs WHERE target_id = ?1 AND state IN (1, 2, 3, 5, 8, 9) AND attempts > 0 \
                         AND next_attempt_utc >= ?2;",
                    )?
                    .query_row(params![target.to_string(), since.timestamp_millis()], |row| row.get(0))?;
                Ok(count as usize)
            })
            .await
    }

    async fn message_places(&self, case: Uuid) -> StorageResult<Vec<MessagePlace>> {
        self.0
            .read(move |connection| {
                let place = |row: &Row<'_>| {
                    let account = text(row, 0)?.as_deref().and_then(AccountId::parse);
                    let Some((account, id)) = account.zip(text(row, 1)?) else { return Ok(None) };
                    Ok(Some(MessagePlace {
                        key: MessageKey::new(account, id),
                        queued_identity: text(row, 2)?,
                        message_id: text(row, 3)?.filter(|id| !id.trim().is_empty()),
                        sender_address: text(row, 4)?,
                        subject: text(row, 5)?.unwrap_or_default(),
                    }))
                };
                let own = "SELECT h.account_id, h.provider_id, h.content_id, m.internet_message_id, m.from_address, m.subject \
                           FROM agent_handoffs h LEFT JOIN messages m \
                           ON m.account_id = h.account_id AND m.provider_id = h.provider_id \
                           WHERE h.case_id = ?1 AND h.state IN (0, 1, 8, 9);";
                // The earlier row stays for some time after the message is gone from its folder.
                let moved = "SELECT o.account_id, o.provider_id, h.content_id, o.internet_message_id, o.from_address, o.subject \
                             FROM agent_handoffs h \
                             JOIN messages m ON m.account_id = h.account_id AND m.provider_id = h.provider_id \
                             JOIN messages o ON o.account_id = m.account_id AND o.internet_message_id = m.internet_message_id \
                             WHERE h.case_id = ?1 AND h.state IN (0, 1, 8, 9) AND trim(m.internet_message_id) <> '' \
                             AND o.provider_id <> m.provider_id AND o.subject = m.subject AND o.from_address IS m.from_address \
                             AND o.removed_utc IS NULL ORDER BY o.first_seen_utc DESC, o.provider_id LIMIT 3;";
                let mut places = vec![];
                for sql in [own, moved] {
                    let mut statement = connection.prepare_cached(sql)?;
                    let found = statement.query_map([case.to_string()], place)?.collect::<Result<Vec<_>, _>>()?;
                    places.extend(found.into_iter().flatten());
                }
                Ok(places)
            })
            .await
    }

    async fn history(&self, limit: usize) -> StorageResult<Vec<HandoffCase>> {
        let limit = limit.min(MAX_ENTRIES as usize) as i64;
        self.0
            .read(move |connection| {
                let sql = format!("SELECT {COLUMNS} FROM agent_handoffs ORDER BY rowid DESC LIMIT ?1;");
                let cases = connection.prepare_cached(&sql)?.query_map([limit], read_case)?.collect::<Result<Vec<_>, _>>()?;
                Ok(readable(cases).into_iter().map(|c| HandoffCase { content: None, ..c }).collect())
            })
            .await
    }
}

/// `false` when the rule already has a case for the message.
fn insert(
    transaction: &Transaction<'_>,
    now: i64,
    case: HandoffCase,
    message: MessageKey,
    content_identity: Option<MessageKey>,
) -> rusqlite::Result<bool> {
    let content = case.content.as_ref().filter(|_| case.state.is_open());
    let cut = |value: &str| truncate_utf16(value, MAX_TEXT).to_owned();
    // Known under the same key or, moved to another folder, with the same content.
    let added = transaction
        .prepare_cached(
            "INSERT INTO agent_handoffs (case_id, rule_id, rule_name, account_id, target_id, target_name, created_utc, \
             state, reason, attempts, next_attempt_utc, sender_name, sender_address, subject, received_utc, \
             provider_id, content_id, consent, announcement) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13, ?14, ?15, ?16, \
             ?17, ?18, ?19) ON CONFLICT DO NOTHING;",
        )?
        .execute(params![
            case.id.to_string(),
            case.rule_id.to_string(),
            truncate_utf16(&case.rule_name, MAX_HISTORY_RULE_NAME),
            case.account_id.to_string(),
            case.target_id.to_string(),
            truncate_utf16(&case.target_name, MAX_HISTORY_RULE_NAME),
            case.created_utc.timestamp_millis(),
            case.state as i32,
            case.reason,
            case.attempts,
            case.next_attempt_utc.timestamp_millis(),
            content.map(|c| cut(&c.sender_name)),
            content.map(|c| cut(&c.sender_address)),
            content.map(|c| cut(&c.subject)),
            content.map(|c| time_to_db(c.received_utc)),
            message.provider_message_id,
            content_identity.map(|k| k.provider_message_id),
            case.consent,
            case.announcement,
        ])?;
    delete_old(transaction, now)?;
    transaction
        .prepare_cached(
            "DELETE FROM agent_handoffs WHERE state NOT IN (0, 1, 8, 9) AND rowid <= (SELECT rowid FROM agent_handoffs \
             ORDER BY rowid DESC LIMIT 1 OFFSET ?1);",
        )?
        .execute([MAX_ENTRIES])?;
    Ok(added == 1)
}

/// Removes closed cases after [`RETENTION`]. Also part of the regular cleanup, because no new case may come.
pub(super) fn delete_old(transaction: &Transaction<'_>, now: i64) -> rusqlite::Result<usize> {
    transaction
        .prepare_cached("DELETE FROM agent_handoffs WHERE state NOT IN (0, 1, 8, 9) AND created_utc < ?1;")?
        .execute([now - RETENTION.num_milliseconds()])
}

fn readable(rows: Vec<Option<HandoffCase>>) -> Vec<HandoffCase> {
    let count = rows.len();
    let cases: Vec<_> = rows.into_iter().flatten().collect();
    if cases.len() < count {
        warn!("Skipped {} unreadable handover row(s).", count - cases.len());
    }
    cases
}

fn read_case(row: &Row<'_>) -> rusqlite::Result<Option<HandoffCase>> {
    let id = |index| Ok::<_, rusqlite::Error>(text(row, index)?.and_then(|v| Uuid::try_parse(&v).ok()));
    let (Some(case), Some(rule_id), Some(account_id), Some(target_id), Some(state)) =
        (id(0)?, id(1)?, text(row, 3)?.as_deref().and_then(AccountId::parse), id(4)?, HandoffState::from_i32(row.get(7)?))
    else {
        return Ok(None);
    };
    let time = |index| Ok::<_, rusqlite::Error>(DateTime::from_timestamp_millis(row.get(index)?).unwrap_or_default());
    let content = match (text(row, 12)?, text(row, 13)?) {
        (Some(sender_address), Some(subject)) => Some(HandoffContent {
            sender_name: text(row, 11)?.unwrap_or_default(),
            sender_address,
            subject,
            received_utc: row.get::<_, Option<i64>>(14)?.and_then(time_from_db),
        }),
        _ => None,
    };
    Ok(Some(HandoffCase {
        id: case,
        rule_id,
        rule_name: text(row, 2)?.unwrap_or_default(),
        account_id,
        target_id,
        target_name: text(row, 5)?.unwrap_or_default(),
        created_utc: time(6)?,
        state,
        reason: text(row, 8)?,
        attempts: row.get(9)?,
        announcement: row.get(16)?,
        next_attempt_utc: time(10)?,
        consent: text(row, 15)?.unwrap_or_default(),
        content,
    }))
}
