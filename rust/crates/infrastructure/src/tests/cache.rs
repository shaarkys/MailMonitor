use super::{TestClock, files};
use crate::storage::{MAX_ERROR_LENGTH, SqliteMailboxCache, schema};
use chrono::{TimeDelta, Utc};
use mailmonitor_core::{
    accounts::*,
    clock::Clock,
    messages::{MailAddress, MessageKey, MessageSummary},
    providers::{MessageOperationKind, OperationState, SyncResult, SyncResultKind},
    storage::*,
};
use std::{fs, path::PathBuf, sync::Arc, time::Duration};
use tempfile::TempDir;

pub(super) const INBOX: &str = "INBOX";
pub(super) const ARCHIVE: &str = "Archive";
const DAY: Duration = Duration::from_secs(24 * 60 * 60);

pub(super) struct Setup {
    pub temp: TempDir,
    pub clock: Arc<TestClock>,
    pub account: AccountId,
    pub other: AccountId,
}
impl Setup {
    pub fn new() -> Self {
        Self {
            temp: tempfile::tempdir().unwrap(),
            clock: TestClock::at("2026-12-09T08:00:00Z"),
            account: AccountId::new_random(),
            other: AccountId::new_random(),
        }
    }
    pub fn database(&self) -> PathBuf {
        self.temp.path().join("data").join("cache.db")
    }
    pub async fn cache(&self) -> SqliteMailboxCache {
        let cache = SqliteMailboxCache::new(self.database(), self.clock.clone());
        cache.initialize().await.unwrap();
        cache
    }
    pub fn key(&self, id: &str) -> MessageKey {
        MessageKey::new(self.account, id)
    }
    pub fn message(&self, id: &str, subject: &str) -> MessageSummary {
        MessageSummary {
            subject: subject.into(),
            from: Some(MailAddress { display_name: Some("Sender".into()), address: "sender@example.org".into() }),
            to: vec![MailAddress { display_name: Some("Me".into()), address: "me@example.org".into() }],
            received_utc: Some(self.clock.now_utc()),
            size_bytes: Some(100),
            is_read: Some(false),
            has_attachments: Some(true),
            internet_message_id: Some(format!("<{id}@example.org>")),
            folder_ids: vec![INBOX.into()],
            headers: [("x-spam".into(), vec!["no".into()])].into(),
            ..MessageSummary::new(self.key(id))
        }
    }
    pub fn messages(&self, ids: &[&str]) -> Vec<MessageSummary> {
        ids.iter().map(|id| self.message(id, "Subject")).collect()
    }
    fn foreign(&self, id: &str) -> MessageSummary {
        MessageSummary { key: MessageKey::new(self.other, id), ..self.message(id, "Subject") }
    }
    /// A database as an older version left it.
    pub fn old_database(&self, version: i32, further: &str) {
        fs::create_dir_all(self.database().parent().unwrap()).unwrap();
        let connection = rusqlite::Connection::open(self.database()).unwrap();
        connection.execute_batch(schema::CREATE_VERSION_TABLE).unwrap();
        for (_, statements) in schema::MIGRATIONS.iter().filter(|(v, _)| *v <= version) {
            statements.iter().for_each(|sql| connection.execute_batch(sql).unwrap());
        }
        connection.execute("INSERT INTO schema_version (id, version) VALUES (1, ?1);", [version]).unwrap();
        connection.execute_batch(further).unwrap();
    }
}

pub(super) fn incremental(upserts: Vec<MessageSummary>, cursor: &str) -> SyncResult {
    SyncResult { upserts, next_cursor: Some(cursor.into()), ..SyncResult::new(SyncResultKind::Incremental) }
}
pub(super) fn removal(removed: &[MessageKey]) -> SyncResult {
    SyncResult { removed: removed.to_vec(), next_cursor: Some("r".into()), ..SyncResult::new(SyncResultKind::Incremental) }
}
/// Identifiers in ascending order of the subject, then of the identifier.
pub(super) async fn ids(cache: &SqliteMailboxCache, query: MessageQuery) -> Vec<String> {
    let query = MessageQuery { sort_by: MessageSortField::Subject, descending: false, ..query };
    in_order(cache, query).await
}
async fn in_order(cache: &SqliteMailboxCache, query: MessageQuery) -> Vec<String> {
    cache.query(&query).await.unwrap().into_iter().map(|m| m.summary.key.provider_message_id).collect()
}
async fn sorted(cache: &SqliteMailboxCache, query: MessageQuery) -> Vec<String> {
    let mut ids = ids(cache, query).await;
    ids.sort();
    ids
}
fn of(account: AccountId) -> MessageQuery {
    MessageQuery { accounts: vec![account], ..Default::default() }
}
fn folder(id: &str) -> MessageQuery {
    MessageQuery { folder_id: Some(id.into()), ..Default::default() }
}
fn search(text: &str) -> MessageQuery {
    MessageQuery { search_text: Some(text.into()), ..Default::default() }
}

#[tokio::test]
async fn initialize_creates_schema_and_reports_statistics() {
    let s = Setup::new();
    let cache = s.cache().await;
    cache.initialize().await.unwrap();
    let statistics = cache.statistics().await.unwrap();
    assert!(s.database().exists());
    assert_eq!((statistics.schema_version, statistics.message_count), (schema::CURRENT_VERSION, 0));
    assert!(statistics.database_size_bytes > 0);
    let version: Vec<u32> = statistics.sqlite_version.split('.').map(|n| n.parse().unwrap()).collect();
    assert!(version >= vec![3, 50, 2], "{version:?}");
}

#[tokio::test]
async fn upserts_report_new_then_updated_and_removals_soft_delete() {
    let s = Setup::new();
    let cache = s.cache().await;
    let first = cache.apply_sync_result(s.account, INBOX, incremental(s.messages(&["a", "b"]), "c1")).await.unwrap();
    let changed = incremental(vec![s.message("a", "Changed")], "c2");
    let second = cache.apply_sync_result(s.account, INBOX, changed).await.unwrap();
    let third = SyncResult { next_cursor: Some("c3".into()), ..removal(&[s.key("b")]) };
    let third = cache.apply_sync_result(s.account, INBOX, third).await.unwrap();
    assert_eq!(first.newly_discovered, [s.key("a"), s.key("b")]);
    assert!(second.newly_discovered.is_empty());
    assert_eq!((second.updated, third.removed), (1, 1));
    assert_eq!(ids(&cache, Default::default()).await, ["a"]);
    assert_eq!(cache.get(&s.key("b")).await.unwrap(), None);
    assert_eq!(cache.get(&s.key("a")).await.unwrap().unwrap().summary.subject, "Changed");
    assert_eq!(cache.get_cursor(s.account, INBOX).await.unwrap().as_deref(), Some("c3"));
}

#[tokio::test]
async fn stored_summary_round_trips_including_unknown_states() {
    let s = Setup::new();
    let cache = s.cache().await;
    let original = MessageSummary { is_read: None, size_is_approximate: true, ..s.message("a", "Subject") };
    cache.apply_sync_result(s.account, INBOX, incremental(vec![original.clone()], "c")).await.unwrap();
    let loaded = cache.get(&original.key).await.unwrap().unwrap();
    assert_eq!(loaded.summary, original);
    assert_eq!(loaded.local.first_seen_utc, Some(s.clock.now_utc()));
}

#[tokio::test]
async fn reappearing_message_is_not_new_and_keeps_local_state() {
    let s = Setup::new();
    let cache = s.cache().await;
    let key = s.key("a");
    let first_seen = s.clock.now_utc();
    cache.apply_sync_result(s.account, INBOX, incremental(s.messages(&["a"]), "c")).await.unwrap();
    let state =
        LocalMessageState { highlight_color: Some("#FF0000".into()), categories: vec!["work".into()], ..Default::default() };
    cache.set_local_state(&key, &state).await.unwrap();
    cache.apply_sync_result(s.account, INBOX, removal(std::slice::from_ref(&key))).await.unwrap();
    s.clock.advance(TimeDelta::hours(1));
    let result = cache.apply_sync_result(s.account, INBOX, incremental(s.messages(&["a"]), "c")).await.unwrap();
    assert_eq!(result, SyncApplyResult { updated: 1, ..Default::default() });
    let expected = LocalMessageState { first_seen_utc: Some(first_seen), ..state };
    assert_eq!(cache.get(&key).await.unwrap().unwrap().local, expected);
}

#[tokio::test]
async fn complete_snapshot_prunes_only_messages_missing_from_the_scope() {
    let s = Setup::new();
    let cache = s.cache().await;
    cache.apply_sync_result(s.account, INBOX, incremental(s.messages(&["a", "b", "c"]), "c")).await.unwrap();
    cache.apply_sync_result(s.account, ARCHIVE, incremental(s.messages(&["c"]), "c")).await.unwrap();
    cache.apply_sync_result(s.other, INBOX, incremental(vec![s.foreign("x")], "c")).await.unwrap();
    let snapshot = SyncResult {
        upserts: s.messages(&["d"]),
        complete_id_set: Some(["a".to_owned()].into()),
        next_cursor: Some("snap".into()),
        ..SyncResult::new(SyncResultKind::CompleteSnapshot)
    };
    let result = cache.apply_sync_result(s.account, INBOX, snapshot).await.unwrap();
    // b is gone everywhere; c left the inbox but is still in the archive scope.
    assert_eq!((result.removed, result.newly_discovered), (1, vec![s.key("d")]));
    assert_eq!(sorted(&cache, Default::default()).await, ["a", "c", "d", "x"]);
    assert_eq!(sorted(&cache, MessageQuery { accounts: vec![s.account], ..folder(INBOX) }).await, ["a", "d"]);
    assert_eq!(ids(&cache, folder(ARCHIVE)).await, ["c"]);
}

#[tokio::test]
async fn retain_scopes_drops_unmonitored_scopes_their_cursors_and_messages_only_in_them() {
    let s = Setup::new();
    let cache = s.cache().await;
    for (scope, names, cursor) in
        [(INBOX, &["a", "shared"][..], "inbox-c"), (ARCHIVE, &["b", "shared"], "archive-c"), ("Projects", &["p"], "projects-c")]
    {
        cache.apply_sync_result(s.account, scope, incremental(s.messages(names), cursor)).await.unwrap();
    }
    cache.apply_sync_result(s.other, ARCHIVE, incremental(vec![s.foreign("x")], "other-c")).await.unwrap();
    let kept = [INBOX.to_owned()];
    // b and p; "shared" is still in the inbox.
    assert_eq!(cache.retain_scopes(s.account, &kept).await.unwrap(), 2);
    assert_eq!(sorted(&cache, of(s.account)).await, ["a", "shared"]);
    assert_eq!(cache.count(&MessageQuery { unread_only: true, ..of(s.account) }).await.unwrap(), 2);
    assert!(ids(&cache, MessageQuery { accounts: vec![s.account], ..folder(ARCHIVE) }).await.is_empty());
    assert_eq!(cache.get_cursor(s.account, INBOX).await.unwrap().as_deref(), Some("inbox-c"));
    assert_eq!(cache.get_cursor(s.account, ARCHIVE).await.unwrap(), None);
    assert_eq!(cache.get_cursor(s.account, "Projects").await.unwrap(), None);
    // Other accounts are untouched, and a repeated call does nothing.
    assert_eq!(ids(&cache, of(s.other)).await, ["x"]);
    assert_eq!(cache.get_cursor(s.other, ARCHIVE).await.unwrap().as_deref(), Some("other-c"));
    assert_eq!(cache.retain_scopes(s.account, &kept).await.unwrap(), 0);
    // A folder monitored again starts a fresh listing and its messages come back.
    cache.apply_sync_result(s.account, ARCHIVE, incremental(s.messages(&["b"]), "archive-2")).await.unwrap();
    assert_eq!(sorted(&cache, of(s.account)).await, ["a", "b", "shared"]);
}

#[tokio::test]
async fn partial_result_never_removes_anything() {
    let s = Setup::new();
    let cache = s.cache().await;
    cache.apply_sync_result(s.account, INBOX, incremental(s.messages(&["a", "b", "c"]), "c")).await.unwrap();
    let partial = SyncResult {
        kind: SyncResultKind::Partial,
        upserts: s.messages(&["a"]),
        complete_id_set: Some(["a".to_owned()].into()),
        next_cursor: Some("page2".into()),
        ..removal(&[s.key("b")])
    };
    assert_eq!(cache.apply_sync_result(s.account, INBOX, partial).await.unwrap().removed, 0);
    assert_eq!(sorted(&cache, Default::default()).await, ["a", "b", "c"]);
    assert_eq!(sorted(&cache, folder(INBOX)).await, ["a", "b", "c"]);
    assert_eq!(cache.get_cursor(s.account, INBOX).await.unwrap().as_deref(), Some("page2"));
}

#[tokio::test]
async fn invalid_or_missing_cursors_only_clear_the_scope_cursor() {
    let s = Setup::new();
    let cache = s.cache().await;
    cache.apply_sync_result(s.account, INBOX, incremental(s.messages(&["a"]), "inbox-cursor")).await.unwrap();
    cache.apply_sync_result(s.account, ARCHIVE, incremental(s.messages(&["b"]), "archive-cursor")).await.unwrap();
    let invalid = SyncResult { kind: SyncResultKind::CursorInvalid, upserts: s.messages(&["z"]), ..removal(&[s.key("a")]) };
    assert_eq!(cache.apply_sync_result(s.account, INBOX, invalid).await.unwrap(), SyncApplyResult::default());
    assert_eq!(cache.get_cursor(s.account, INBOX).await.unwrap(), None);
    assert_eq!(cache.get_cursor(s.account, ARCHIVE).await.unwrap().as_deref(), Some("archive-cursor"));
    assert_eq!(sorted(&cache, Default::default()).await, ["a", "b"]);

    let without = SyncResult { next_cursor: None, ..incremental(s.messages(&["c"]), "") };
    cache.apply_sync_result(s.account, ARCHIVE, without).await.unwrap();
    assert_eq!(cache.get_cursor(s.account, ARCHIVE).await.unwrap(), None);
}

#[tokio::test]
async fn failure_mid_apply_rolls_back_messages_and_cursor() {
    let s = Setup::new();
    let cache = s.cache().await;
    cache.apply_sync_result(s.account, INBOX, incremental(s.messages(&["a"]), "old")).await.unwrap();
    // Violates the length check of the identifier.
    let too_long = "x".repeat(5000);
    let failing = SyncResult { upserts: s.messages(&["b", &too_long]), ..removal(&[s.key("a")]) };
    assert!(cache.apply_sync_result(s.account, INBOX, failing).await.is_err());
    assert_eq!(cache.get_cursor(s.account, INBOX).await.unwrap().as_deref(), Some("old"));
    assert_eq!(ids(&cache, Default::default()).await, ["a"]);
}

#[tokio::test]
async fn results_with_keys_of_another_account_are_rejected() {
    let s = Setup::new();
    let cache = s.cache().await;
    for result in [
        incremental(vec![s.foreign("a")], "c"),
        removal(&[MessageKey::new(s.other, "a")]),
        SyncResult::new(SyncResultKind::CompleteSnapshot),
    ] {
        assert!(cache.apply_sync_result(s.account, INBOX, result).await.is_err());
    }
}

#[tokio::test]
async fn query_filters_by_account_folder_and_unread() {
    let s = Setup::new();
    let cache = s.cache().await;
    let read = |id: &str, is_read| MessageSummary { is_read, ..s.message(id, "Subject") };
    let own = vec![read("read", Some(true)), read("unread", Some(false)), read("unknown", None)];
    cache.apply_sync_result(s.account, INBOX, incremental(own, "c")).await.unwrap();
    cache.apply_sync_result(s.other, ARCHIVE, incremental(vec![s.foreign("other")], "c")).await.unwrap();
    let unread = |query| MessageQuery { unread_only: true, ..query };
    assert_eq!(sorted(&cache, of(s.account)).await, ["read", "unknown", "unread"]);
    assert_eq!(ids(&cache, MessageQuery { accounts: vec![s.other, s.other], ..Default::default() }).await, ["other"]);
    assert_eq!(sorted(&cache, unread(of(s.account))).await, ["unknown", "unread"]);
    assert_eq!(ids(&cache, folder(ARCHIVE)).await, ["other"]);
    assert!(ids(&cache, folder("missing")).await.is_empty());
    assert_eq!(cache.count(&MessageQuery::default()).await.unwrap(), 4);
    assert_eq!(cache.count(&unread(MessageQuery::default())).await.unwrap(), 3);
}

#[tokio::test]
async fn search_escapes_wildcards_ignores_case_and_is_not_sql() {
    let s = Setup::new();
    let cache = s.cache().await;
    let boss = MailAddress { display_name: Some("The Boss".into()), address: "Boss@Example.COM".into() };
    let messages = vec![
        s.message("percent", "100% sure"),
        s.message("digits", "1000 sure"),
        s.message("underscore", "a_b"),
        s.message("plain", "axb"),
        s.message("backslash", r"path\to"),
        s.message("unicode", "ŽLUŤOUČKÝ kůň"),
        MessageSummary { from: Some(boss), ..s.message("sender", "hello") },
    ];
    cache.apply_sync_result(s.account, INBOX, incremental(messages, "c")).await.unwrap();
    for (text, expected) in [
        ("%", "percent"),
        ("_", "underscore"),
        ("\\", "backslash"),
        ("žluťoučký", "unicode"),
        ("boss@example", "sender"),
        ("the BOSS", "sender"),
    ] {
        assert_eq!(ids(&cache, search(text)).await, [expected], "{text}");
    }
    assert_eq!(ids(&cache, search("   ")).await.len(), 7);
    for attack in ["' OR 1=1 --", "\"; DROP TABLE messages; --", "%' OR '1'='1", "$search"] {
        assert!(ids(&cache, search(attack)).await.is_empty(), "{attack}");
    }
    assert_eq!(cache.statistics().await.unwrap().message_count, 7);
}

#[tokio::test]
async fn sorting_paging_and_stable_tiebreak() {
    let s = Setup::new();
    let cache = s.cache().await;
    let message = |id: &str, subject: &str, minutes, size, from: &str| MessageSummary {
        received_utc: Some(s.clock.now_utc() - TimeDelta::minutes(minutes)),
        size_bytes: size,
        from: Some(MailAddress { display_name: None, address: from.into() }),
        ..s.message(id, subject)
    };
    let messages = vec![
        message("m1", "beta", 30, Some(300), "c@x.org"),
        message("m2", "Alpha", 10, None, "a@x.org"),
        message("m3", "gamma", 20, Some(100), "B@x.org"),
        message("m4", "same", 5, Some(50), "s@x.org"),
        message("m5", "same", 5, Some(50), "s@x.org"),
    ];
    cache.apply_sync_result(s.account, INBOX, incremental(messages, "c")).await.unwrap();
    use MessageSortField::*;
    let by = |sort_by, descending| MessageQuery { sort_by, descending, ..Default::default() };
    for (query, expected) in [
        (by(ReceivedUtc, true), ["m5", "m4", "m2", "m3", "m1"]),
        (by(ReceivedUtc, false), ["m1", "m3", "m2", "m4", "m5"]),
        (by(Subject, false), ["m2", "m1", "m3", "m4", "m5"]),
        (by(Sender, false), ["m2", "m3", "m1", "m4", "m5"]),
        (by(Size, false), ["m2", "m4", "m5", "m3", "m1"]),
    ] {
        assert_eq!(in_order(&cache, query).await, expected);
    }
    // Equal keys are ordered by account and identifier, so pages never overlap.
    let page = |offset| in_order(&cache, MessageQuery { offset, limit: 2, ..by(Subject, true) });
    assert_eq!(
        (page(0).await, page(2).await, page(4).await),
        (vec!["m5".into(), "m4".into()], vec!["m3".into(), "m1".into()], vec!["m2".into()])
    );
    assert!(ids(&cache, MessageQuery { limit: 0, ..Default::default() }).await.is_empty());
    assert_eq!(ids(&cache, MessageQuery { limit: usize::MAX, ..Default::default() }).await.len(), 5);
    assert!(ids(&cache, MessageQuery { offset: usize::MAX, ..Default::default() }).await.is_empty());
}

#[tokio::test]
async fn notified_ledger_deduplicates_across_restarts() {
    let s = Setup::new();
    let cache = s.cache().await;
    let (a, b, c) = (s.key("a"), s.key("b"), s.key("c"));
    let foreign = MessageKey::new(s.other, "a");
    assert_eq!(cache.mark_notified(&[a.clone(), b.clone()]).await.unwrap(), [a.clone(), b.clone()]);
    assert_eq!(cache.mark_notified(&[a.clone(), b.clone(), c.clone()]).await.unwrap(), std::slice::from_ref(&c));
    drop(cache);
    let restarted = s.cache().await;
    assert_eq!(restarted.mark_notified(&[a, b, c, foreign.clone()]).await.unwrap(), [foreign]);
    assert!(restarted.mark_notified(&[]).await.unwrap().is_empty());
}

#[tokio::test]
async fn status_round_trips_and_truncates_long_errors() {
    let s = Setup::new();
    let cache = s.cache().await;
    let mut status = AccountRuntimeStatus {
        state: AccountConnectionState::Error,
        authentication: AuthenticationStatus::InteractionRequired,
        last_attempt_utc: Some(s.clock.now_utc()),
        last_success_utc: Some(s.clock.now_utc() - TimeDelta::hours(1)),
        last_error: Some("e".repeat(5000)),
        consecutive_failures: 3,
        ..AccountRuntimeStatus::new(s.account)
    };
    assert_eq!(cache.get_status(s.account).await.unwrap(), None);
    cache.set_status(&status).await.unwrap();
    status.consecutive_failures = 4;
    cache.set_status(&status).await.unwrap();
    status.last_error = Some("e".repeat(MAX_ERROR_LENGTH));
    assert_eq!(cache.get_status(s.account).await.unwrap(), Some(status));
    assert_eq!(cache.get_status(s.other).await.unwrap(), None);
}

#[tokio::test]
async fn operation_state_is_recorded_without_removing_messages() {
    let s = Setup::new();
    let cache = s.cache().await;
    cache.apply_sync_result(s.account, INBOX, incremental(s.messages(&["a", "b"]), "c")).await.unwrap();
    let kind = MessageOperationKind::MoveToTrash;
    cache.record_operation_state(&[s.key("a"), s.key("unknown")], kind, OperationState::Ambiguous).await.unwrap();
    cache.record_operation_state(&[], kind, OperationState::Confirmed).await.unwrap();
    let a = cache.get(&s.key("a")).await.unwrap().unwrap().local;
    assert_eq!((a.last_operation_kind, a.last_operation_state), (Some(kind), Some(OperationState::Ambiguous)));
    assert_eq!(cache.get(&s.key("b")).await.unwrap().unwrap().local.last_operation_state, None);
    assert_eq!(cache.count(&MessageQuery::default()).await.unwrap(), 2);
}

#[tokio::test]
async fn local_state_round_trips() {
    let s = Setup::new();
    let cache = s.cache().await;
    cache.apply_sync_result(s.account, INBOX, incremental(s.messages(&["a"]), "c")).await.unwrap();
    let state = LocalMessageState {
        highlight_color: Some("#00FF00".into()),
        categories: vec!["x".into(), "y".into()],
        matched_rules: vec!["rule 1".into()],
        last_operation_kind: Some(MessageOperationKind::Flag),
        last_operation_state: Some(OperationState::Confirmed),
        first_seen_utc: Some(chrono::DateTime::<Utc>::UNIX_EPOCH), // owned by the cache; must be ignored
        ..Default::default()
    };
    cache.set_local_state(&s.key("a"), &state).await.unwrap();
    cache.set_local_state(&s.key("missing"), &LocalMessageState::default()).await.unwrap();
    let expected = LocalMessageState { first_seen_utc: Some(s.clock.now_utc()), ..state };
    assert_eq!(cache.get(&s.key("a")).await.unwrap().unwrap().local, expected);
}

#[tokio::test]
async fn delete_account_data_removes_only_that_account() {
    let s = Setup::new();
    let cache = s.cache().await;
    cache.apply_sync_result(s.account, INBOX, incremental(s.messages(&["a"]), "c")).await.unwrap();
    cache.apply_sync_result(s.other, INBOX, incremental(vec![s.foreign("a")], "c")).await.unwrap();
    let keys = [s.key("a"), MessageKey::new(s.other, "a")];
    cache.mark_notified(&keys).await.unwrap();
    for account in [s.account, s.other] {
        cache.set_status(&AccountRuntimeStatus::new(account)).await.unwrap();
    }
    cache.delete_account_data(s.account).await.unwrap();
    assert_eq!(cache.count(&of(s.account)).await.unwrap(), 0);
    assert_eq!(cache.count(&of(s.other)).await.unwrap(), 1);
    assert_eq!(cache.get_cursor(s.account, INBOX).await.unwrap(), None);
    assert_eq!(cache.get_cursor(s.other, INBOX).await.unwrap().as_deref(), Some("c"));
    assert!(cache.get_status(s.account).await.unwrap().is_none());
    assert!(cache.get_status(s.other).await.unwrap().is_some());
    assert_eq!(cache.mark_notified(&keys).await.unwrap(), [s.key("a")]);
}

#[tokio::test]
async fn cleanup_respects_retention_for_removed_messages_and_ledger() {
    let s = Setup::new();
    let cache = s.cache().await;
    let a = [s.key("a")];
    cache.apply_sync_result(s.account, INBOX, incremental(s.messages(&["a", "b"]), "c")).await.unwrap();
    cache.mark_notified(&a).await.unwrap();
    cache.apply_sync_result(s.account, INBOX, removal(&a)).await.unwrap();
    s.clock.advance(TimeDelta::days(10));
    assert_eq!(cache.cleanup(30 * DAY).await.unwrap(), 0);
    s.clock.advance(TimeDelta::days(21));
    // Only the message; the ledger is kept for 90 days.
    assert_eq!(cache.cleanup(30 * DAY).await.unwrap(), 1);
    assert!(cache.mark_notified(&a).await.unwrap().is_empty());
    s.clock.advance(TimeDelta::days(60));
    assert_eq!(cache.cleanup_and_compact(30 * DAY).await.unwrap(), 1);
    assert_eq!(cache.mark_notified(&a).await.unwrap(), a);
    assert_eq!(cache.count(&MessageQuery::default()).await.unwrap(), 1);
}

#[tokio::test]
async fn garbage_database_file_is_moved_aside_and_recreated() {
    let s = Setup::new();
    let garbage: Vec<u8> = (0..8192u32).map(|i| (i.wrapping_mul(2_654_435_761) >> 13) as u8).collect();
    fs::create_dir_all(s.database().parent().unwrap()).unwrap();
    fs::write(s.database(), &garbage).unwrap();
    let cache = s.cache().await;
    cache.apply_sync_result(s.account, INBOX, incremental(s.messages(&["a"]), "c")).await.unwrap();
    let directory = s.temp.path().join("data");
    let aside = files(&directory, "cache.db.corrupt-");
    assert_eq!(aside, ["cache.db.corrupt-20261209T080000000Z"]);
    assert_eq!(fs::read(directory.join(&aside[0])).unwrap(), garbage);
    assert_eq!(cache.count(&MessageQuery::default()).await.unwrap(), 1);
}

#[tokio::test]
async fn database_from_a_newer_schema_is_moved_aside() {
    let s = Setup::new();
    let cache = s.cache().await;
    cache.apply_sync_result(s.account, INBOX, incremental(s.messages(&["a"]), "c")).await.unwrap();
    drop(cache);
    let connection = rusqlite::Connection::open(s.database()).unwrap();
    connection.execute_batch("UPDATE schema_version SET version = 7;").unwrap();
    drop(connection);
    let reopened = s.cache().await;
    assert_eq!(files(&s.temp.path().join("data"), "cache.db.newer-v7-").len(), 1);
    assert_eq!(reopened.count(&MessageQuery::default()).await.unwrap(), 0);
    assert_eq!(reopened.statistics().await.unwrap().schema_version, schema::CURRENT_VERSION);
}

#[tokio::test]
async fn methods_initialize_lazily() {
    let s = Setup::new();
    let cache = SqliteMailboxCache::new(s.database(), s.clock.clone());
    assert!(!s.database().exists());
    assert_eq!(cache.get_cursor(s.account, INBOX).await.unwrap(), None);
    assert!(s.database().exists());
}

#[tokio::test(flavor = "multi_thread")]
async fn concurrent_writers_do_not_conflict() {
    let s = Setup::new();
    // Also between instances, which stand for two processes.
    let caches = [s.cache().await, s.cache().await];
    let mut writers = tokio::task::JoinSet::new();
    for i in 0..8 {
        let (cache, account) = (caches[i % 2].clone(), s.account);
        let messages = (0..25).map(|j| s.message(&format!("{i}-{j}"), "Subject")).collect();
        writers.spawn(async move { cache.apply_sync_result(account, &format!("scope{i}"), incremental(messages, "c")).await });
    }
    writers.join_all().await.into_iter().for_each(|result| assert_eq!(result.unwrap().newly_discovered.len(), 25));
    assert_eq!(caches[0].count(&MessageQuery::default()).await.unwrap(), 200);
}
