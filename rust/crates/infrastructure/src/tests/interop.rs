//! Compatibility with files written by the .NET version (tests/fixtures).
//!
//! Set `MAILMONITOR_INTEROP_DIR` to keep the files written here, for reading them back with the .NET version.
use super::{TestClock, configuration::dotnet_configuration, files};
use crate::{configuration::JsonConfigurationStore, rule_transfer::JsonRuleTransferService, storage::*};
use chrono::TimeDelta;
use mailmonitor_core::{
    accounts::{AccountConnectionState, AccountId, AccountRuntimeStatus, AuthenticationStatus},
    clock::Clock,
    configuration::ConfigurationStore,
    messages::{MailAddress, MessageKey, MessageSummary},
    providers::{MessageOperationKind, OperationState, SyncResult, SyncResultKind},
    rules::{transfer::RuleTransferService, *},
    storage::*,
};
use rusqlite::{Connection, types::ValueRef};
use serde_json::{Value, json};
use std::{
    fs,
    path::{Path, PathBuf},
    sync::Arc,
};
use uuid::Uuid;

const NOW: &str = "2026-12-09T08:00:00.123Z";
const A1: &str = "3f2a9c0e6b1d4e7f8a9b0c1d2e3f4a5b";
const A2: &str = "9b8a7c6d5e4f40312a1b0c9d8e7f6a5b";
const RULE: &str = "6f1c2d3e-4b5a-4c6d-8e7f-9a0b1c2d3e4f";
const K1: &str = "INBOX\n1\n1";
const K2: &str = "INBOX\n1\n2";
const K3: &str = "INBOX\n1\n3";

fn fixture(name: &str) -> PathBuf {
    Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures").join(name)
}
/// The .NET version does not escape the '+' of a time zone; both forms are the same JSON text.
fn assert_same_settings(file: &Path) {
    let written = fs::read_to_string(file).unwrap().replace("\\u002B00:00\"", "+00:00\"");
    let expected = fs::read_to_string(fixture("settings.json")).unwrap();
    written.lines().zip(expected.lines()).for_each(|(line, expected)| assert_eq!(line, expected));
    assert!(written == expected);
}
fn account(id: &str) -> AccountId {
    AccountId::parse(id).unwrap()
}
fn content_identity() -> MessageKey {
    MessageKey::new(account(A1), format!("\u{1}content:{}", "a".repeat(64)))
}
fn ledger_key(message: MessageKey, action: RuleActionKind, detail: Option<&str>) -> RuleLedgerKey {
    RuleLedgerKey {
        rule_id: Uuid::parse_str(RULE).unwrap(),
        rule_content_hash: "content-hash".into(),
        message,
        action,
        disposition: if detail.is_some() { RuleLedgerDisposition::Skipped } else { RuleLedgerDisposition::Attempted },
        detail: detail.map(str::to_owned),
    }
}

/// Schema and content of every table, as the .NET generator wrote them to tables.json.
/// Everything the .NET version knows: without the table that later versions add and the version number.
fn tables(database: &Path) -> Value {
    let connection = Connection::open(database).unwrap();
    let rows = |sql: &str| -> Value {
        let mut statement = connection.prepare(sql).unwrap();
        let columns = statement.column_count();
        let rows = statement.query_map([], |row| {
            Ok((0..columns)
                .map(|i| match row.get_ref_unwrap(i) {
                    ValueRef::Null => Value::Null,
                    ValueRef::Integer(value) => value.into(),
                    ValueRef::Text(text) => String::from_utf8(text.to_vec()).unwrap().replace("\r\n", "\n").into(),
                    other => panic!("unexpected {:?}", other.data_type()),
                })
                .collect::<Value>())
        });
        rows.unwrap().map(Result::unwrap).collect()
    };
    let mut root = serde_json::Map::new();
    let schema = "SELECT type, name, tbl_name, sql FROM sqlite_master WHERE name NOT LIKE 'sqlite_%' \
                  AND tbl_name <> 'agent_handoffs' AND name <> 'ix_messages_internet_id' ORDER BY type, name";
    root.insert("schema".into(), rows(schema));
    let names = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' \
                 AND name NOT IN ('agent_handoffs', 'schema_version') ORDER BY name";
    for row in rows(names).as_array().unwrap() {
        let name = row[0].as_str().unwrap();
        root.insert(name.into(), rows(&format!("SELECT * FROM {name} ORDER BY 1, 2")));
    }
    root.into()
}

/// The operations of the .NET generator, in the same order and with the same times.
async fn write_like_dotnet(database: &Path) {
    let clock = TestClock::at(NOW);
    let cache = SqliteMailboxCache::new(database, clock.clone());
    cache.initialize().await.unwrap();
    let rules = SqliteRuleStore::new(&cache);
    let (a1, a2) = (account(A1), account(A2));
    let message = |id: &str, subject: &str, read: Option<bool>| MessageSummary {
        subject: subject.into(),
        from: Some(MailAddress { display_name: Some("Žofie Ω".into()), address: "Boss@Example.COM".into() }),
        to: vec![
            MailAddress { display_name: Some("Me".into()), address: "me@example.org".into() },
            MailAddress { display_name: None, address: "x+y@example.org".into() },
        ],
        received_utc: Some(clock.now_utc() - TimeDelta::minutes(5)),
        size_bytes: Some(100),
        size_is_approximate: true,
        is_read: read,
        is_flagged: Some(true),
        internet_message_id: Some(format!("<{subject}@example.org>")),
        folder_ids: vec!["INBOX".into(), "Důležité".into()],
        headers: [("list-id".into(), vec!["<a>".into(), "b".into()]), ("x-spam".into(), vec!["no".into()])].into(),
        ..MessageSummary::new(MessageKey::new(a1, id))
    };
    let incremental = |upserts, removed, cursor: &str| SyncResult {
        upserts,
        removed,
        next_cursor: Some(cursor.into()),
        ..SyncResult::new(SyncResultKind::Incremental)
    };
    let (k1, k2, k3) = (MessageKey::new(a1, K1), MessageKey::new(a1, K2), MessageKey::new(a1, K3));
    let uidl = MessageKey::new(a2, "uidl");
    let first =
        vec![message(K1, "ŽLUŤOUČKÝ KŮŇ ΟΔΟΣ İ ẞ", Some(false)), message(K2, "Second", Some(true)), message(K3, "Third", None)];
    cache.apply_sync_result(a1, "INBOX", incremental(first, vec![], "cursor-1")).await.unwrap();
    cache.apply_sync_result(a2, "inbox", incremental(vec![MessageSummary::new(uidl.clone())], vec![], "c2")).await.unwrap();
    clock.advance(TimeDelta::minutes(1));
    let now = clock.now_utc();
    cache.apply_sync_result(a1, "INBOX", incremental(vec![], vec![k2], "cursor-2")).await.unwrap();
    cache.mark_new(&[k1.clone(), uidl]).await.unwrap();
    cache.set_local_read(std::slice::from_ref(&k3), Some(true)).await.unwrap();
    cache.set_marked_for_delete(std::slice::from_ref(&k3), true).await.unwrap();
    let local = LocalMessageState {
        highlight_color: Some("#010203".into()),
        categories: vec!["práce".into()],
        last_operation_kind: Some(MessageOperationKind::Flag),
        last_operation_state: Some(OperationState::Ambiguous),
        ..Default::default()
    };
    cache.set_local_state(&k3, &local).await.unwrap();
    cache.mark_notified(std::slice::from_ref(&k1)).await.unwrap();
    let status = AccountRuntimeStatus {
        state: AccountConnectionState::Error,
        authentication: AuthenticationStatus::InteractionRequired,
        last_attempt_utc: Some(now),
        last_error: Some("Chyba sítě".into()),
        consecutive_failures: 2,
        ..AccountRuntimeStatus::new(a1)
    };
    cache.set_status(&status).await.unwrap();
    let rule = Uuid::parse_str(RULE).unwrap();
    let annotation = RuleAnnotation {
        key: k1.clone(),
        rule_set_hash: "hash".into(),
        evaluated_utc: now,
        highlight_color: Some("#FF8800".into()),
        categories: vec!["Work".into(), "Ahoj ěščř".into()],
        matched_rule_ids: vec![rule],
        matched_rule_names: vec!["Boss".into()],
        suppress_notification: true,
        sound_requested: true,
        sound_name: Some("soft".into()),
    };
    rules.save(vec![annotation]).await.unwrap();
    let entry = RuleHistoryEntry {
        id: 0,
        time_utc: now,
        rule_id: rule,
        rule_name: "Boss".into(),
        message: k1.clone(),
        action: RuleActionKind::MoveToTrash,
        action_argument: None,
        outcome: RuleHistoryOutcome::Skipped,
        reason: Some("ReadOnlyAccount".into()),
        subject: Some(format!("{}😀", "s".repeat(119))),
    };
    rules.append(vec![entry]).await.unwrap();
    assert!(rules.try_record(&ledger_key(content_identity(), RuleActionKind::MoveToTrash, None)).await.unwrap());
    assert!(rules.try_record(&ledger_key(k1, RuleActionKind::Flag, Some("ReadOnlyAccount"))).await.unwrap());
}

#[tokio::test]
async fn files_written_here_equal_those_of_dotnet() {
    let temp = tempfile::tempdir().unwrap();
    let directory = match std::env::var_os("MAILMONITOR_INTEROP_DIR") {
        Some(directory) => PathBuf::from(directory),
        None => temp.path().to_owned(),
    };
    let clock = TestClock::at(NOW);
    let settings = directory.join("settings.json");
    JsonConfigurationStore::new(&settings, clock.clone()).save(&dotnet_configuration()).await.unwrap();
    assert_same_settings(&settings);

    let export = JsonRuleTransferService::new(clock).export(&dotnet_configuration().rules).unwrap();
    fs::write(directory.join("rules-export.json"), &export).unwrap();
    assert_eq!(String::from_utf8(export).unwrap(), fs::read_to_string(fixture("rules-export.json")).unwrap());

    let database = directory.join("cache.db");
    write_like_dotnet(&database).await;
    let mut expected: Value = serde_json::from_slice(&fs::read(fixture("tables.json")).unwrap()).unwrap();
    // The schema here is newer; `tables` leaves its version out as well.
    expected.as_object_mut().unwrap().remove("schema_version");
    let actual = tables(&database);
    for (name, table) in expected.as_object().unwrap() {
        assert_eq!(&actual[name], table, "{name}");
    }
    assert_eq!(actual, expected);
}

#[tokio::test]
async fn settings_of_dotnet_load_completely_and_are_rewritten_without_a_change() {
    let temp = tempfile::tempdir().unwrap();
    let file = temp.path().join("settings.json");
    fs::copy(fixture("settings.json"), &file).unwrap();
    let log = super::Log::start();
    let store = JsonConfigurationStore::new(&file, TestClock::at(NOW));
    let loaded = store.load().await.unwrap();
    assert_eq!(loaded, dotnet_configuration());
    store.save(&loaded).await.unwrap();
    assert_same_settings(&file);
    assert!(!log.has_warning(), "{}", log.text());
}

#[tokio::test]
async fn a_database_of_dotnet_is_used_unchanged() {
    let temp = tempfile::tempdir().unwrap();
    let database = temp.path().join("cache.db");
    fs::copy(fixture("cache.db"), &database).unwrap();
    let before = tables(&database);
    let cache = SqliteMailboxCache::new(&database, TestClock::at("2026-12-09T09:00:00Z"));
    cache.initialize().await.unwrap();
    assert_eq!(tables(&database), before);
    assert!(files(temp.path(), "cache.db.").is_empty());

    let (a1, a2) = (account(A1), account(A2));
    let (k1, k3) = (MessageKey::new(a1, K1), MessageKey::new(a1, K3));
    let statistics = cache.statistics().await.unwrap();
    assert_eq!((statistics.schema_version, statistics.message_count), (5, 3));
    let search = MessageQuery { search_text: Some("kůň οδοσ".into()), ..Default::default() };
    let found = cache.query(&search).await.unwrap();
    assert_eq!(found.len(), 1);
    let CachedMessage { summary, local } = &found[0];
    assert_eq!((&summary.key, summary.subject.as_str()), (&k1, "ŽLUŤOUČKÝ KŮŇ ΟΔΟΣ İ ẞ"));
    assert_eq!(summary.from.as_ref().unwrap().to_string(), "Žofie Ω <Boss@Example.COM>");
    assert_eq!(summary.to[1], MailAddress { display_name: None, address: "x+y@example.org".into() });
    assert_eq!(summary.received_utc.unwrap().to_rfc3339(), "2026-12-09T07:55:00.123+00:00");
    assert_eq!((summary.is_read, summary.is_flagged, summary.has_attachments), (Some(false), Some(true), None));
    assert_eq!(summary.folder_ids, ["INBOX", "Důležité"]);
    assert_eq!(summary.headers["list-id"], ["<a>", "b"]);
    assert_eq!(local.highlight_color.as_deref(), Some("#FF8800"));
    assert_eq!(local.categories, ["Work", "Ahoj ěščř"]);
    assert_eq!(local.matched_rules, ["Boss"]);
    assert!(local.is_new && !local.marked_for_delete);
    assert_eq!(local.first_seen_utc.unwrap().to_rfc3339(), "2026-12-09T08:00:00.123+00:00");

    let third = cache.get(&k3).await.unwrap().unwrap();
    assert_eq!((third.local.local_read, third.summary.is_read), (Some(true), None));
    assert_eq!(third.local.last_operation_kind, Some(MessageOperationKind::Flag));
    assert_eq!(third.local.last_operation_state, Some(OperationState::Ambiguous));
    assert_eq!(third.local.highlight_color.as_deref(), Some("#010203"));
    assert_eq!(cache.get_marked_for_delete().await.unwrap(), [k3]);
    assert_eq!(cache.get(&MessageKey::new(a1, K2)).await.unwrap(), None);
    assert_eq!(cache.get(&MessageKey::new(a2, "uidl")).await.unwrap().unwrap().summary.received_utc, None);
    assert_eq!(cache.get_cursor(a1, "INBOX").await.unwrap().as_deref(), Some("cursor-2"));
    let status = cache.get_status(a1).await.unwrap().unwrap();
    assert_eq!((status.last_error.as_deref(), status.consecutive_failures), (Some("Chyba sítě"), 2));
    // Already announced by the .NET version.
    assert!(cache.mark_notified(std::slice::from_ref(&k1)).await.unwrap().is_empty());

    let rules = Arc::new(SqliteRuleStore::new(&cache));
    let annotation = rules.get(&k1).await.unwrap().unwrap();
    assert_eq!(annotation.matched_rule_ids, [Uuid::parse_str(RULE).unwrap()]);
    assert!(annotation.suppress_notification && annotation.sound_requested);
    let history = rules.query(RuleHistoryQuery::default()).await.unwrap();
    assert_eq!((history.len(), history[0].outcome), (1, RuleHistoryOutcome::Skipped));
    // Destructive actions the .NET version attempted are never repeated.
    assert!(!rules.try_record(&ledger_key(content_identity(), RuleActionKind::MoveToTrash, None)).await.unwrap());
}

#[test]
fn rules_exported_by_dotnet_are_imported() {
    use mailmonitor_core::{accounts::*, rules::fingerprint::compute_rule};
    let accounts = [AccountSettings::new(account(A1), "x", MailProtocol::Imap)];
    let service = JsonRuleTransferService::new(TestClock::at(NOW));
    let result = service.import(&fs::read(fixture("rules-export.json")).unwrap(), &[], &accounts);
    let expected = dotnet_configuration().rules[0].as_imported_safe();
    assert_eq!(result.rules, std::slice::from_ref(&expected));
    assert_eq!(compute_rule(&result.rules[0]), compute_rule(&expected));
    assert_eq!(json!(result.notices.iter().map(|n| n.code.as_str()).collect::<Vec<_>>()), json!(["RuleSetToSimulation"]));
}
