use super::{
    cache::{INBOX, Setup, incremental},
    files,
};
use crate::storage::{MAX_HISTORY_ENTRIES, SqliteMailboxCache, SqliteRuleStore, schema};
use chrono::TimeDelta;
use mailmonitor_core::{
    accounts::AccountId,
    clock::Clock,
    messages::{MessageKey, MessageSummary},
    providers::{SyncResult, SyncResultKind},
    rules::*,
    storage::*,
};
use std::time::Duration;
use uuid::Uuid;

async fn create(s: &Setup) -> (SqliteMailboxCache, SqliteRuleStore) {
    let cache = s.cache().await;
    let store = SqliteRuleStore::new(&cache);
    (cache, store)
}
/// Adds messages received one minute after the other.
async fn add(s: &Setup, cache: &SqliteMailboxCache, ids: &[&str]) -> Vec<MessageKey> {
    let time = |i: usize| Some(s.clock.now_utc() + TimeDelta::minutes(i as i64));
    let messages = ids
        .iter()
        .enumerate()
        .map(|(i, id)| MessageSummary { received_utc: time(i), ..MessageSummary::new(s.key(id)) })
        .collect();
    cache.apply_sync_result(s.account, INBOX, incremental(messages, "c1")).await.unwrap();
    ids.iter().map(|id| s.key(id)).collect()
}
fn annotation(s: &Setup, key: &MessageKey, hash: &str) -> RuleAnnotation {
    RuleAnnotation {
        key: key.clone(),
        rule_set_hash: hash.into(),
        evaluated_utc: s.clock.now_utc(),
        highlight_color: None,
        categories: vec![],
        matched_rule_ids: vec![],
        matched_rule_names: vec![],
        suppress_notification: false,
        sound_requested: false,
        sound_name: None,
    }
}
fn entry(s: &Setup, rule_id: Uuid, key: &MessageKey, outcome: RuleHistoryOutcome) -> RuleHistoryEntry {
    RuleHistoryEntry {
        id: 0,
        time_utc: s.clock.now_utc(),
        rule_id,
        rule_name: "Rule".into(),
        message: key.clone(),
        action: RuleActionKind::MoveToTrash,
        action_argument: None,
        outcome,
        reason: None,
        subject: Some("Subject".into()),
    }
}
fn ledger_key(message: MessageKey, action: RuleActionKind) -> RuleLedgerKey {
    RuleLedgerKey {
        rule_id: Uuid::new_v4(),
        rule_content_hash: "hash".into(),
        message,
        action,
        disposition: RuleLedgerDisposition::Attempted,
        detail: None,
    }
}

#[tokio::test]
async fn annotations_round_trip_and_appear_in_cached_messages() {
    let s = Setup::new();
    let (cache, store) = create(&s).await;
    let key = add(&s, &cache, &["m1"]).await.remove(0);
    let annotation = RuleAnnotation {
        highlight_color: Some("#FF8800".into()),
        categories: vec!["Work".into(), "Ahoj ěščř".into()],
        matched_rule_ids: vec![Uuid::new_v4()],
        matched_rule_names: vec!["Boss".into()],
        suppress_notification: true,
        sound_requested: true,
        sound_name: Some("chime".into()),
        ..annotation(&s, &key, "hash1")
    };
    store.save(vec![annotation.clone()]).await.unwrap();
    assert_eq!(store.get(&key).await.unwrap(), Some(annotation.clone()));
    let cached = cache.get(&key).await.unwrap().unwrap();
    assert_eq!(cached.local.highlight_color, annotation.highlight_color);
    assert_eq!((&cached.local.categories, &cached.local.matched_rules), (&annotation.categories, &annotation.matched_rule_names));
    assert_eq!(cache.query(&MessageQuery::default()).await.unwrap(), [cached]);
}

#[tokio::test]
async fn annotations_of_unknown_messages_are_ignored_and_removed_with_the_message() {
    let s = Setup::new();
    let (cache, store) = create(&s).await;
    let key = add(&s, &cache, &["m1"]).await.remove(0);
    let unknown = s.key("nope");
    store.save(vec![annotation(&s, &key, "h"), annotation(&s, &unknown, "h")]).await.unwrap();
    assert_eq!(store.get(&unknown).await.unwrap(), None);
    assert!(store.get(&key).await.unwrap().is_some());
    // A listing without the message hides it; the cleanup deletes it with its annotation.
    let empty = SyncResult { complete_id_set: Some([].into()), ..SyncResult::new(SyncResultKind::CompleteSnapshot) };
    cache.apply_sync_result(s.account, INBOX, empty).await.unwrap();
    s.clock.advance(TimeDelta::days(2));
    cache.cleanup(Duration::from_secs(24 * 60 * 60)).await.unwrap();
    assert_eq!(store.get(&key).await.unwrap(), None);
}

#[tokio::test]
async fn stale_keys_are_missing_or_outdated_newest_first_and_clear_removes_everything() {
    let s = Setup::new();
    let (cache, store) = create(&s).await;
    let keys = add(&s, &cache, &["old", "mid", "new"]).await;
    store.save(vec![annotation(&s, &keys[1], "current"), annotation(&s, &keys[0], "outdated")]).await.unwrap();
    let stale = |account, limit| store.get_stale_keys("current", account, limit);
    assert_eq!(stale(None, 10).await.unwrap(), [keys[2].clone(), keys[0].clone()]);
    assert_eq!(stale(None, 1).await.unwrap(), [keys[2].clone()]);
    assert!(stale(Some(AccountId::new_random()), 10).await.unwrap().is_empty());
    RuleAnnotationStore::clear(&store).await.unwrap();
    assert_eq!(stale(Some(s.account), 10).await.unwrap().len(), 3);
}

#[tokio::test]
async fn history_is_queryable_per_rule_and_account_newest_first() {
    use RuleHistoryOutcome::*;
    let s = Setup::new();
    let (cache, store) = create(&s).await;
    let key = add(&s, &cache, &["m1"]).await.remove(0);
    let (a, b) = (Uuid::new_v4(), Uuid::new_v4());
    let skipped = RuleHistoryEntry { reason: Some("ReadOnlyAccount".into()), ..entry(&s, b, &key, Skipped) };
    store.append(vec![entry(&s, a, &key, Executed), skipped]).await.unwrap();
    store.append(vec![entry(&s, a, &key, Failed)]).await.unwrap();
    let all = store.query(RuleHistoryQuery::default()).await.unwrap();
    assert_eq!(all.iter().map(|e| e.outcome).collect::<Vec<_>>(), [Failed, Skipped, Executed]);
    assert_eq!(all[1].reason.as_deref(), Some("ReadOnlyAccount"));
    assert_eq!((&all[2].message, all[2].action, all[2].subject.as_deref()), (&key, RuleActionKind::MoveToTrash, Some("Subject")));
    let of_a = store.query(RuleHistoryQuery { rule_id: Some(a), ..Default::default() }).await.unwrap();
    assert_eq!(of_a.len(), 2);
    let foreign = RuleHistoryQuery { account_id: Some(AccountId::new_random()), ..Default::default() };
    assert!(store.query(foreign).await.unwrap().is_empty());
    RuleHistoryStore::clear(&store, Some(a)).await.unwrap();
    assert_eq!(store.query(RuleHistoryQuery::default()).await.unwrap().len(), 1);
    RuleHistoryStore::clear(&store, None).await.unwrap();
    assert!(store.query(RuleHistoryQuery::default()).await.unwrap().is_empty());
}

#[tokio::test]
async fn history_retention_bounds_count_and_age_and_truncates_subjects() {
    let s = Setup::new();
    let (cache, store) = create(&s).await;
    let key = add(&s, &cache, &["m1"]).await.remove(0);
    let new = |outcome| entry(&s, Uuid::nil(), &key, outcome);
    let old = s.clock.now_utc() - TimeDelta::days(31);
    store.append(vec![RuleHistoryEntry { time_utc: old, ..new(RuleHistoryOutcome::Executed) }]).await.unwrap();
    store.append(vec![new(RuleHistoryOutcome::Simulated); MAX_HISTORY_ENTRIES + 10]).await.unwrap();
    let long = RuleHistoryEntry { subject: Some("s".repeat(500)), ..new(RuleHistoryOutcome::Executed) };
    store.append(vec![long]).await.unwrap();
    let entries = store.query(RuleHistoryQuery { limit: MAX_HISTORY_LIMIT + 100, ..Default::default() }).await.unwrap();
    assert_eq!(entries.len(), MAX_HISTORY_ENTRIES);
    assert!(entries.iter().all(|e| e.time_utc > old));
    assert_eq!(entries[0].subject.as_ref().unwrap().len(), MAX_HISTORY_SUBJECT);
}

#[tokio::test]
async fn ledger_records_each_key_once_and_survives_reopening() {
    let s = Setup::new();
    let (cache, store) = create(&s).await;
    let key = ledger_key(add(&s, &cache, &["m1"]).await.remove(0), RuleActionKind::Flag);
    assert!(!store.contains(&key).await.unwrap());
    assert!(store.try_record(&key).await.unwrap());
    assert!(!store.try_record(&key).await.unwrap());
    let skipped =
        RuleLedgerKey { disposition: RuleLedgerDisposition::Skipped, detail: Some("ReadOnlyAccount".into()), ..key.clone() };
    assert!(store.try_record(&skipped).await.unwrap());
    assert!(store.try_record(&RuleLedgerKey { rule_content_hash: "other".into(), ..key.clone() }).await.unwrap());
    drop((cache, store));
    let (_cache, reopened) = create(&s).await;
    assert!(reopened.contains(&key).await.unwrap());
    assert!(!reopened.try_record(&key).await.unwrap());
}

#[tokio::test]
async fn deleting_account_data_removes_rule_data() {
    let s = Setup::new();
    let (cache, store) = create(&s).await;
    let key = add(&s, &cache, &["m1"]).await.remove(0);
    // Identities of the content are not cached messages: U+0001 "content:" and a SHA-256.
    let content = ledger_key(s.key(&format!("\u{1}content:{}", "a".repeat(64))), RuleActionKind::MoveToTrash);
    let flag = ledger_key(key.clone(), RuleActionKind::Flag);
    store.save(vec![annotation(&s, &key, "h")]).await.unwrap();
    store.append(vec![entry(&s, Uuid::new_v4(), &key, RuleHistoryOutcome::Executed)]).await.unwrap();
    for ledger in [&content, &flag] {
        assert!(store.try_record(ledger).await.unwrap());
        assert!(store.contains(ledger).await.unwrap());
        assert!(!store.try_record(ledger).await.unwrap());
    }
    cache.delete_account_data(s.account).await.unwrap();
    assert_eq!(store.get(&key).await.unwrap(), None);
    assert!(store.query(RuleHistoryQuery::default()).await.unwrap().is_empty());
    assert!(!store.contains(&content).await.unwrap() && !store.contains(&flag).await.unwrap());
}

#[tokio::test]
async fn version_1_database_is_migrated_keeping_messages_and_cursors() {
    let s = Setup::new();
    let a = s.account;
    s.old_database(
        1,
        &format!(
            "INSERT INTO messages (account_id, provider_id, subject, received_utc, first_seen_utc, last_seen_utc, local_json) \
             VALUES ('{a}', 'legacy', 'Old subject', 1, 1, 1, '{{\"highlightColor\":\"#010203\"}}'); \
             INSERT INTO cursors (account_id, scope_id, cursor, updated_utc) VALUES ('{a}', 'INBOX', 'cur', 1);"
        ),
    );
    let (cache, store) = create(&s).await;
    assert_eq!(cache.statistics().await.unwrap().schema_version, schema::CURRENT_VERSION);
    assert_eq!(cache.get_cursor(a, INBOX).await.unwrap().as_deref(), Some("cur"));
    let key = s.key("legacy");
    let legacy = cache.get(&key).await.unwrap().unwrap();
    assert_eq!(legacy.summary.subject, "Old subject");
    // Without a rule annotation the old local state is still shown; an annotation then takes precedence.
    assert_eq!(legacy.local.highlight_color.as_deref(), Some("#010203"));
    let white = RuleAnnotation { highlight_color: Some("#FFFFFF".into()), ..annotation(&s, &key, "h") };
    store.save(vec![white]).await.unwrap();
    assert_eq!(cache.get(&key).await.unwrap().unwrap().local.highlight_color.as_deref(), Some("#FFFFFF"));
    assert!(files(&s.temp.path().join("data"), "cache.db.").is_empty());
}
