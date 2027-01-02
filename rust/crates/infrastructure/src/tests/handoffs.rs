use super::cache::Setup;
use crate::storage::{SqliteHandoffStore, SqliteMailboxCache};
use chrono::{DateTime, TimeDelta};
use mailmonitor_core::{
    agents::*,
    clock::Clock,
    messages::{MailAddress, MessageKey, MessageSummary},
    providers::{SyncResult, SyncResultKind},
    storage::MailboxCache,
};
use rusqlite::Connection;
use uuid::Uuid;

async fn create(s: &Setup) -> (SqliteMailboxCache, SqliteHandoffStore) {
    let cache = s.cache().await;
    let store = SqliteHandoffStore::new(&cache);
    (cache, store)
}
fn case(s: &Setup, rule_id: Uuid, state: HandoffState) -> HandoffCase {
    HandoffCase {
        id: Uuid::new_v4(),
        rule_id,
        rule_name: "Reports".into(),
        account_id: s.account,
        target_id: Uuid::from_u128(7),
        target_name: "Dot".into(),
        created_utc: s.clock.now_utc(),
        state,
        reason: None,
        attempts: 0,
        next_attempt_utc: s.clock.now_utc(),
        announcement: 1,
        consent: "consent".into(),
        content: Some(HandoffContent {
            sender_name: "Žofie".into(),
            sender_address: "sender@example.com".into(),
            subject: "Private subject".into(),
            received_utc: Some(s.clock.now_utc()),
        }),
    }
}
/// Every text stored in the queue table.
fn stored(s: &Setup) -> String {
    let connection = Connection::open(s.database()).unwrap();
    let sql = "SELECT group_concat(coalesce(sender_name, '') || coalesce(sender_address, '') || coalesce(subject, '')) \
               FROM agent_handoffs;";
    connection.query_row(sql, [], |row| row.get::<_, Option<String>>(0)).unwrap().unwrap_or_default()
}

#[tokio::test]
async fn a_case_round_trips_and_its_content_is_deleted_when_it_is_closed() {
    let s = Setup::new();
    let (_, store) = create(&s).await;
    let mut case = case(&s, Uuid::new_v4(), HandoffState::Waiting);
    assert!(store.add(case.clone(), s.key("1"), None).await.unwrap());
    assert_eq!(store.open_cases().await.unwrap(), std::slice::from_ref(&case));
    assert_eq!(store.history(10).await.unwrap(), [HandoffCase { content: None, ..case.clone() }]);

    (case.state, case.attempts) = (HandoffState::Sending, 1);
    assert!(store.update(case.clone(), HandoffState::Waiting).await.unwrap());
    assert!(!store.update(case.clone(), HandoffState::Waiting).await.unwrap(), "another state is stored");
    assert_eq!(store.open_cases().await.unwrap(), std::slice::from_ref(&case));
    let hour = s.clock.now_utc() - TimeDelta::hours(1);
    assert_eq!(store.sent_since(case.target_id, hour).await.unwrap(), 1);
    assert_eq!(store.sent_since(Uuid::new_v4(), hour).await.unwrap(), 0);

    case.state = HandoffState::Delivered;
    assert!(stored(&s).contains("Private"));
    assert!(store.update(case.clone(), HandoffState::Sending).await.unwrap());
    assert_eq!(stored(&s), "");
    assert!(store.open_cases().await.unwrap().is_empty());
    s.clock.advance(TimeDelta::minutes(61));
    assert_eq!(store.sent_since(case.target_id, s.clock.now_utc() - TimeDelta::hours(1)).await.unwrap(), 0);
}

#[tokio::test]
async fn an_announced_case_keeps_its_content_until_it_is_closed() {
    let s = Setup::new();
    let (_, store) = create(&s).await;
    let mut case = case(&s, Uuid::new_v4(), HandoffState::Sending);
    case.attempts = 1;
    assert!(store.add(case.clone(), s.key("1"), None).await.unwrap());
    let hour = s.clock.now_utc() - TimeDelta::hours(1);
    let mut before = HandoffState::Sending;
    for state in [HandoffState::Notified, HandoffState::Read] {
        (case.state, case.announcement) = (state, case.announcement + 1);
        assert!(store.update(case.clone(), before).await.unwrap());
        assert_eq!(store.open_cases().await.unwrap(), std::slice::from_ref(&case));
        assert_eq!(store.sent_since(case.target_id, hour).await.unwrap(), 1);
        assert!(stored(&s).contains("Private"));
        before = state;
    }
    case.state = HandoffState::Delivered;
    assert!(store.update(case.clone(), before).await.unwrap());
    assert_eq!(stored(&s), "");
}

#[tokio::test]
async fn a_closed_case_can_be_repeated_and_stays_in_the_history() {
    let s = Setup::new();
    let (_, store) = create(&s).await;
    let (rule, other_rule) = (Uuid::new_v4(), Uuid::new_v4());
    let content = || Some(MessageKey::new(s.account, "a"));
    let mut first = HandoffCase { attempts: 1, ..case(&s, rule, HandoffState::Sending) };
    let other = HandoffCase { target_id: first.target_id, ..case(&s, other_rule, HandoffState::Skipped) };
    assert!(store.add(first.clone(), s.key("1"), content()).await.unwrap());
    assert!(store.add(other.clone(), s.key("1"), content()).await.unwrap());
    let repeated = || HandoffCase { target_id: first.target_id, ..case(&s, rule, HandoffState::Waiting) };
    assert!(!store.add_again(repeated(), s.key("1"), content()).await.unwrap(), "the first one is still open");

    first.state = HandoffState::Delivered;
    assert!(store.update(first.clone(), HandoffState::Sending).await.unwrap());
    // Also under another key, for example in another folder.
    let second = repeated();
    assert!(store.add_again(second.clone(), s.key("moved"), content()).await.unwrap());
    let ids: Vec<_> = store.history(10).await.unwrap().into_iter().map(|c| c.id).collect();
    assert_eq!(ids, [second.id, other.id, first.id]);
    let hour = s.clock.now_utc() - TimeDelta::hours(1);
    assert_eq!(store.sent_since(first.target_id, hour).await.unwrap(), 1, "the earlier one still counts");
    assert!(!store.add(repeated(), s.key("moved"), content()).await.unwrap(), "not again without the user");
}

#[tokio::test]
async fn a_message_is_stored_once_per_rule() {
    let s = Setup::new();
    let (_, store) = create(&s).await;
    let (rule, other_rule) = (Uuid::new_v4(), Uuid::new_v4());
    let content = |id: &str| Some(MessageKey::new(s.account, id));
    let add = |rule, id: &str, identity| store.add(case(&s, rule, HandoffState::Skipped), s.key(id), identity);
    assert!(add(rule, "1", content("a")).await.unwrap());
    assert!(!add(rule, "1", content("b")).await.unwrap());
    assert!(!add(rule, "moved", content("a")).await.unwrap());
    assert!(add(other_rule, "1", content("a")).await.unwrap());
    // Messages without a Message-ID have no content identity.
    assert!(add(rule, "2", None).await.unwrap());
    assert!(add(rule, "3", None).await.unwrap());
    assert_eq!(stored(&s), ",,,", "a skipped case has no content");
}

#[tokio::test]
async fn old_history_and_the_data_of_a_deleted_account_are_removed() {
    let s = Setup::new();
    let (cache, store) = create(&s).await;
    store.add(case(&s, Uuid::new_v4(), HandoffState::Skipped), s.key("1"), None).await.unwrap();
    s.clock.advance(TimeDelta::days(31));
    store.add(case(&s, Uuid::new_v4(), HandoffState::Waiting), s.key("2"), None).await.unwrap();
    assert_eq!(store.history(10).await.unwrap().len(), 1);
    cache.delete_account_data(s.account).await.unwrap();
    assert!(store.history(10).await.unwrap().is_empty());

    // Also without a new case; a waiting one stays.
    store.add(case(&s, Uuid::new_v4(), HandoffState::Skipped), s.key("3"), None).await.unwrap();
    store.add(case(&s, Uuid::new_v4(), HandoffState::Waiting), s.key("4"), None).await.unwrap();
    s.clock.advance(TimeDelta::days(31));
    cache.cleanup(std::time::Duration::from_secs(24 * 60 * 60)).await.unwrap();
    assert_eq!(store.history(10).await.unwrap().iter().map(|c| c.state).collect::<Vec<_>>(), [HandoffState::Waiting]);
}

#[tokio::test]
async fn a_message_known_under_another_key_was_seen_before() {
    let s = Setup::new();
    let (cache, store) = create(&s).await;
    let message = |id: &str, message_id: Option<&str>, size: i64| MessageSummary {
        subject: "Report".into(),
        from: Some(MailAddress { display_name: None, address: "sender@example.com".into() }),
        received_utc: Some(DateTime::UNIX_EPOCH),
        size_bytes: Some(size),
        internet_message_id: message_id.map(str::to_owned),
        ..MessageSummary::new(s.key(id))
    };
    let add = async |scope: &str, messages: Vec<MessageSummary>, removed: Vec<MessageKey>| {
        s.clock.advance(TimeDelta::minutes(1));
        let result = SyncResult { upserts: messages, removed, ..SyncResult::new(SyncResultKind::Incremental) };
        cache.apply_sync_result(s.account, scope, result).await.unwrap();
    };
    add("inbox", vec![message("1", Some("<a@x>"), 1), message("2", None, 1)], vec![]).await;
    for id in ["1", "2", "unknown"] {
        assert!(!store.seen_before(&s.key(id)).await.unwrap(), "{id}");
    }
    // Moved, so gone from the first folder.
    add("inbox", vec![], vec![s.key("1"), s.key("2")]).await;
    let other_subject = MessageSummary { subject: "Other".into(), ..message("5", Some("<a@x>"), 1) };
    let moved = vec![
        message("3", Some("<a@x>"), 1),
        message("4", None, 1),
        other_subject,
        message("6", None, 2),
        message("7", Some("<b@x>"), 1),
    ];
    add("archive", moved, vec![]).await;
    for (id, expected) in [("3", true), ("4", true), ("5", false), ("6", false), ("7", false), ("1", false)] {
        assert_eq!(store.seen_before(&s.key(id)).await.unwrap(), expected, "{id}");
    }
    // Where the message of an open case is now.
    let mut open = case(&s, Uuid::new_v4(), HandoffState::Notified);
    assert!(store.add(open.clone(), s.key("1"), None).await.unwrap());
    assert_eq!(keys_of(&store, open.id).await, [s.key("1"), s.key("3")]);
    let mut without_id = case(&s, Uuid::new_v4(), HandoffState::Notified);
    without_id.rule_id = Uuid::new_v4();
    assert!(store.add(without_id.clone(), s.key("2"), None).await.unwrap());
    assert_eq!(keys_of(&store, without_id.id).await, [s.key("2")], "not certain without a Message-ID");
    add("archive", vec![], vec![s.key("3")]).await;
    assert_eq!(keys_of(&store, open.id).await, [s.key("1")], "only what is still on the server");
    assert_eq!(keys_of(&store, Uuid::new_v4()).await, []);
    open.state = HandoffState::Delivered;
    assert!(store.update(open.clone(), HandoffState::Notified).await.unwrap());
    assert_eq!(keys_of(&store, open.id).await, []);
}

async fn keys_of(store: &impl HandoffStore, case: Uuid) -> Vec<MessageKey> {
    store.message_places(case).await.unwrap().into_iter().map(|place| place.key).collect()
}
