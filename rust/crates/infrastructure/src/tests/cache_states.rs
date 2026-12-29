//! Local read state, the "new" flag, marks for deletion and the view filters.
use super::cache::{ARCHIVE, INBOX, Setup, ids, incremental, removal};
use crate::storage::{SqliteMailboxCache, schema};
use chrono::TimeDelta;
use mailmonitor_core::{
    clock::Clock,
    messages::{MessageKey, MessageSummary},
    storage::*,
};

const ALL: MessageQuery = select(false, false, false);
const NEW: MessageQuery = select(true, false, false);
const UNREAD: MessageQuery = select(false, true, false);
const READ: MessageQuery = select(false, false, true);

const fn select(new_only: bool, unread_only: bool, read_messages_only: bool) -> MessageQuery {
    MessageQuery {
        accounts: vec![],
        folder_id: None,
        search_text: None,
        unread_only,
        read_messages_only,
        new_only,
        flagged_only: false,
        sort_by: MessageSortField::ReceivedUtc,
        descending: true,
        offset: 0,
        limit: 1000,
    }
}

fn message(s: &Setup, id: &str, is_read: Option<bool>) -> MessageSummary {
    MessageSummary { is_read, ..s.message(id, &format!("Subject {id}")) }
}
async fn upsert(s: &Setup, cache: &SqliteMailboxCache, messages: &[(&str, Option<bool>)]) {
    let messages = messages.iter().map(|(id, read)| message(s, id, *read)).collect();
    cache.apply_sync_result(s.account, INBOX, incremental(messages, "c1")).await.unwrap();
}
fn keys(s: &Setup, ids: &[&str]) -> Vec<MessageKey> {
    ids.iter().map(|id| s.key(id)).collect()
}
async fn get(s: &Setup, cache: &SqliteMailboxCache, id: &str) -> CachedMessage {
    cache.get(&s.key(id)).await.unwrap().unwrap()
}

#[tokio::test]
async fn version_2_database_is_migrated_with_no_local_read_state_and_nothing_new() {
    let s = Setup::new();
    let a = s.account;
    s.old_database(
        2,
        &format!(
            "INSERT INTO messages (account_id, provider_id, subject, received_utc, first_seen_utc, last_seen_utc, is_read) \
             VALUES ('{a}', 'pop', 'Pop message', 1, 1, 1, NULL), ('{a}', 'seen', 'Seen message', 1, 1, 1, 1);"
        ),
    );
    let cache = s.cache().await;
    assert_eq!(cache.statistics().await.unwrap().schema_version, schema::CURRENT_VERSION);
    let pop = get(&s, &cache, "pop").await;
    assert!(pop.local.local_read.is_none() && !pop.local.is_new && !pop.is_effectively_read());
    assert!(get(&s, &cache, "seen").await.is_effectively_read());
    assert_eq!(cache.count(&NEW).await.unwrap(), 0);
    // The new columns work on the migrated database.
    cache.set_local_read(&keys(&s, &["pop"]), Some(true)).await.unwrap();
    assert!(get(&s, &cache, "pop").await.is_effectively_read());
}

#[tokio::test]
async fn effective_read_state_drives_the_read_filters_and_counts() {
    let s = Setup::new();
    let cache = s.cache().await;
    let states = [
        ("a-pop", None),
        ("b-pop-local", None),
        ("c-unread", Some(false)),
        ("d-read", Some(true)),
        ("e-unread-here", Some(true)),
    ];
    upsert(&s, &cache, &states).await;
    cache.set_local_read(&keys(&s, &["b-pop-local"]), Some(true)).await.unwrap();
    cache.set_local_read(&keys(&s, &["e-unread-here"]), Some(false)).await.unwrap();
    assert_eq!(ids(&cache, UNREAD).await, ["a-pop", "c-unread", "e-unread-here"]);
    assert_eq!(ids(&cache, READ).await, ["b-pop-local", "d-read"]);
    assert_eq!(cache.count(&MessageQuery { accounts: vec![s.account], ..UNREAD }).await.unwrap(), 3);
    let local = get(&s, &cache, "b-pop-local").await;
    assert_eq!((local.local.local_read, local.summary.is_read, local.is_effectively_read()), (Some(true), None, true));
    // Without the override the server state counts (unknown = unread).
    cache.set_local_read(&keys(&s, &["b-pop-local"]), None).await.unwrap();
    assert!(!get(&s, &cache, "b-pop-local").await.is_effectively_read());
}

#[tokio::test]
async fn local_read_state_survives_a_restart_and_unchanged_server_state() {
    let s = Setup::new();
    let cache = s.cache().await;
    let states = [("pop", None), ("imap", Some(false))];
    upsert(&s, &cache, &states).await;
    assert_eq!(cache.set_local_read(&keys(&s, &["pop", "imap"]), Some(true)).await.unwrap(), 2);
    drop(cache);
    let reopened = s.cache().await;
    upsert(&s, &reopened, &states).await;
    assert_eq!(ids(&reopened, READ).await, ["imap", "pop"]);
    assert_eq!(reopened.count(&UNREAD).await.unwrap(), 0);
}

#[tokio::test]
async fn a_server_read_state_change_clears_the_local_override() {
    // Another client read it, marked it unread again, or the server state became known: the server wins.
    for (before, after) in [(Some(false), true), (Some(true), false), (None, false)] {
        let s = Setup::new();
        let cache = s.cache().await;
        upsert(&s, &cache, &[("m", before)]).await;
        cache.set_local_read(&keys(&s, &["m"]), Some(!after)).await.unwrap();
        upsert(&s, &cache, &[("m", Some(after))]).await;
        let message = get(&s, &cache, "m").await;
        assert_eq!((message.local.local_read, message.is_effectively_read()), (None, after));
    }
}

#[tokio::test]
async fn new_flag_is_set_only_by_mark_new_and_only_for_unread_messages() {
    let s = Setup::new();
    let cache = s.cache().await;
    upsert(&s, &cache, &[("unread", Some(false)), ("read", Some(true)), ("pop", None), ("gone", Some(false))]).await;
    cache.apply_sync_result(s.account, INBOX, removal(&keys(&s, &["gone"]))).await.unwrap();
    // Inserting alone never makes a message new (the synchronization decides about first listings).
    assert_eq!(cache.count(&NEW).await.unwrap(), 0);
    assert_eq!(cache.mark_new(&keys(&s, &["unread", "read", "pop", "gone"])).await.unwrap(), 2);
    assert_eq!(ids(&cache, NEW).await, ["pop", "unread"]);
    assert!(get(&s, &cache, "pop").await.local.is_new);
    assert_eq!(cache.mark_new(&keys(&s, &["pop"])).await.unwrap(), 0);
}

#[tokio::test]
async fn new_flag_is_cleared_by_reading_locally_or_on_the_server_and_by_acknowledging() {
    let s = Setup::new();
    let cache = s.cache().await;
    let names = ["local", "server", "unread-again", "ack-one", "ack-all"];
    upsert(&s, &cache, &names.map(|n| (n, if n == "local" { None } else { Some(false) }))).await;
    cache.mark_new(&keys(&s, &names)).await.unwrap();
    cache.set_local_read(&keys(&s, &["local"]), Some(true)).await.unwrap();
    upsert(&s, &cache, &[("server", Some(true))]).await;
    cache.set_local_read(&keys(&s, &["unread-again"]), Some(false)).await.unwrap();
    assert_eq!(ids(&cache, NEW).await, ["ack-all", "ack-one", "unread-again"]);
    assert_eq!(cache.clear_new(&keys(&s, &["ack-one"])).await.unwrap(), 1);
    assert_eq!(ids(&cache, NEW).await, ["ack-all", "unread-again"]);
    assert!(!get(&s, &cache, "ack-one").await.is_effectively_read());
    assert_eq!(cache.clear_all_new().await.unwrap(), 2);
    assert_eq!(cache.count(&NEW).await.unwrap(), 0);
}

#[tokio::test]
async fn a_message_moved_to_another_folder_keeps_its_local_read_state_and_is_not_new() {
    let s = Setup::new();
    let cache = s.cache().await;
    let with_id = |id: &str, message_id: &str| MessageSummary {
        internet_message_id: Some(format!("<{message_id}@example.test>")),
        ..message(&s, id, Some(false))
    };
    let first = vec![with_id("inbox-read", "read"), with_id("inbox-seen", "seen")];
    cache.apply_sync_result(s.account, INBOX, incremental(first, "c1")).await.unwrap();
    cache.set_local_read(&keys(&s, &["inbox-read"]), Some(true)).await.unwrap();
    cache.apply_sync_result(s.account, INBOX, removal(&keys(&s, &["inbox-read", "inbox-seen"]))).await.unwrap();
    // Found later in another folder under a new key (IMAP keys include the folder).
    s.clock.advance(TimeDelta::minutes(1));
    let moved = vec![with_id("archive-read", "read"), with_id("archive-seen", "seen")];
    cache.apply_sync_result(s.account, ARCHIVE, incremental(moved, "a1")).await.unwrap();
    assert_eq!(cache.mark_new(&keys(&s, &["archive-read", "archive-seen"])).await.unwrap(), 0);
    let read = get(&s, &cache, "archive-read").await;
    assert!(read.local.local_read == Some(true) && read.is_effectively_read());
    let seen = get(&s, &cache, "archive-seen").await;
    assert!(seen.local.local_read.is_none() && !seen.local.is_new);

    // Two deliveries found at the same time are both new.
    let same = vec![with_id("direct", "same"), with_id("via-list", "same")];
    cache.apply_sync_result(s.account, INBOX, incremental(same, "c3")).await.unwrap();
    assert_eq!(cache.mark_new(&keys(&s, &["direct", "via-list"])).await.unwrap(), 2);
}

#[tokio::test]
async fn version_3_database_is_migrated_with_nothing_marked() {
    let s = Setup::new();
    s.old_database(
        3,
        &format!(
            "INSERT INTO messages (account_id, provider_id, subject, received_utc, first_seen_utc, last_seen_utc, is_read) \
             VALUES ('{}', 'old', 'Old message', 1, 1, 1, 0);",
            s.account
        ),
    );
    let cache = s.cache().await;
    assert_eq!((schema::CURRENT_VERSION, cache.statistics().await.unwrap().schema_version), (4, 4));
    assert!(!get(&s, &cache, "old").await.local.marked_for_delete);
    assert!(cache.get_marked_for_delete().await.unwrap().is_empty());
    let old = keys(&s, &["old"]);
    assert_eq!(cache.set_marked_for_delete(&old, true).await.unwrap(), 1);
    assert!(get(&s, &cache, "old").await.local.marked_for_delete);
    assert_eq!(cache.get_marked_for_delete().await.unwrap(), old);
}

#[tokio::test]
async fn marks_are_set_cleared_counted_and_survive_a_reopen() {
    let s = Setup::new();
    let cache = s.cache().await;
    let at = |id: &str, minutes| MessageSummary {
        received_utc: Some(s.clock.now_utc() - TimeDelta::minutes(minutes)),
        ..message(&s, id, Some(false))
    };
    cache.apply_sync_result(s.account, INBOX, incremental(vec![at("a", 2), at("b", 1), at("c", 0)], "c")).await.unwrap();
    let x = MessageKey::new(s.other, "x");
    cache.apply_sync_result(s.other, INBOX, incremental(vec![MessageSummary::new(x.clone())], "c")).await.unwrap();
    let all = [keys(&s, &["a", "b", "c"]), vec![x.clone()]].concat();
    assert_eq!(cache.set_marked_for_delete(&all, true).await.unwrap(), 4);
    // Already marked messages are not counted again.
    assert_eq!(cache.set_marked_for_delete(&keys(&s, &["a", "b"]), true).await.unwrap(), 0);
    assert_eq!(cache.set_marked_for_delete(&keys(&s, &["c"]), false).await.unwrap(), 1);
    // Unknown messages and an empty list change nothing.
    let unknown = [s.key("missing"), MessageKey::new(s.other, "a")];
    assert_eq!(cache.set_marked_for_delete(&unknown, true).await.unwrap(), 0);
    assert_eq!(cache.set_marked_for_delete(&[], true).await.unwrap(), 0);
    let marked = cache.get_marked_for_delete().await.unwrap();
    assert!(marked.len() == 3 && marked.contains(&x));
    assert_eq!(marked.into_iter().filter(|k| k.account_id == s.account).collect::<Vec<_>>(), keys(&s, &["b", "a"]));
    drop(cache);
    let reopened = s.cache().await;
    assert_eq!(reopened.get_marked_for_delete().await.unwrap().len(), 3);
    assert!(get(&s, &reopened, "a").await.local.marked_for_delete);
    assert!(!get(&s, &reopened, "c").await.local.marked_for_delete);
}

#[tokio::test]
async fn a_mark_goes_away_with_a_message_removed_from_the_server() {
    let s = Setup::new();
    let cache = s.cache().await;
    upsert(&s, &cache, &[("a", Some(false)), ("b", Some(false))]).await;
    let a = keys(&s, &["a"]);
    cache.set_marked_for_delete(&keys(&s, &["a", "b"]), true).await.unwrap();
    // Setting the local state does not change the mark.
    let state = LocalMessageState { marked_for_delete: false, ..get(&s, &cache, "a").await.local };
    cache.set_local_state(&a[0], &state).await.unwrap();
    assert!(get(&s, &cache, "a").await.local.marked_for_delete);

    cache.apply_sync_result(s.account, INBOX, removal(&a)).await.unwrap();
    assert_eq!(cache.get_marked_for_delete().await.unwrap(), keys(&s, &["b"]));
    assert_eq!(cache.set_marked_for_delete(&a, true).await.unwrap(), 0);
    // The same message is not marked any more when it reappears.
    upsert(&s, &cache, &[("a", Some(false))]).await;
    assert!(!get(&s, &cache, "a").await.local.marked_for_delete);
}

#[tokio::test]
async fn view_filters_exclude_unknown_states_and_combine() {
    let s = Setup::new();
    let cache = s.cache().await;
    let message = |id: &str, is_read, is_flagged| MessageSummary { is_read, is_flagged, ..s.message(id, id) };
    let inbox = vec![
        message("read", Some(true), Some(false)),
        message("read-flagged", Some(true), Some(true)),
        message("unread", Some(false), None),
        message("unread-flagged", Some(false), Some(true)),
        message("unknown", None, None),
    ];
    cache.apply_sync_result(s.account, "inbox", incremental(inbox, "c1")).await.unwrap();
    let projects = vec![message("projects-read", Some(true), Some(true))];
    cache.apply_sync_result(s.account, "Projects", incremental(projects, "c1")).await.unwrap();
    let flagged = |query| MessageQuery { flagged_only: true, ..query };
    let folder = |id: &str, query| MessageQuery { folder_id: Some(id.into()), ..query };
    assert_eq!(ids(&cache, READ).await, ["projects-read", "read", "read-flagged"]);
    assert_eq!(cache.count(&READ).await.unwrap(), 3);
    assert_eq!(ids(&cache, flagged(ALL)).await, ["projects-read", "read-flagged", "unread-flagged"]);
    assert_eq!(ids(&cache, flagged(UNREAD)).await, ["unread-flagged"]);
    assert_eq!(ids(&cache, folder("inbox", flagged(READ))).await, ["read-flagged"]);
    assert_eq!(ids(&cache, folder("Projects", READ)).await, ["projects-read"]);
    assert!(ids(&cache, MessageQuery { unread_only: true, ..READ }).await.is_empty());
}
