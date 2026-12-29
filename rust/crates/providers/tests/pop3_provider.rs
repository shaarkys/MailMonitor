//! POP3 listing, retrieval and the deletion transaction.
mod common;

use common::pop3::{FakePop3, Pop3Options};
use common::server::TlsMode;
use common::*;
use mailmonitor_core::accounts::*;
use mailmonitor_core::messages::{FolderRole, MessageKey, MessageSummary};
use mailmonitor_core::providers::{
    MailProvider, MailProviderFactory, MessageOperationKind as Kind, MessageOperationResult, OperationState,
    ProviderCapabilities as Caps, ProviderErrorCategory as Category, ProviderResult, SyncRequest, SyncResult, SyncResultKind,
};
use mailmonitor_providers::ProviderOptions;
use std::collections::{HashMap, HashSet};
use std::sync::{Arc, Mutex};

struct Fixture {
    server: FakePop3,
    account: AccountSettings,
    provider: Arc<dyn MailProvider>,
    harness: Harness,
    /// Cursor of the last listing that was stored, as the coordinator passes it back.
    cursor: Mutex<Option<String>>,
}

impl Fixture {
    async fn new() -> Self {
        Self::with(Pop3Options::default()).await
    }
    async fn with(server: Pop3Options) -> Self {
        Self::configured(server, AccessMode::Manage, options()).await
    }
    async fn configured(server: Pop3Options, mode: AccessMode, options: ProviderOptions) -> Self {
        let harness = Harness::new().await;
        let server = FakePop3::start(TlsMode::Implicit, server, None).await;
        let mut account = harness.account(MailProtocol::Pop3, server.port, TransportSecurity::ImplicitTls);
        account.access_mode = mode;
        let provider = harness.factory(options).create(&account).unwrap();
        Self { server, account, provider, harness, cursor: Mutex::default() }
    }

    async fn try_sync(&self, limit: usize, stored: bool) -> ProviderResult<SyncResult> {
        let cursor = self.cursor.lock().unwrap().clone();
        let request = SyncRequest { cursor, initial_message_limit: limit, folder_id: None };
        let result = self.provider.synchronize(&request, &never()).await?;
        if stored {
            self.cursor.lock().unwrap().clone_from(&result.next_cursor);
        }
        Ok(result)
    }
    async fn sync(&self) -> SyncResult {
        self.try_sync(500, true).await.unwrap()
    }
    fn key(&self, uid: &str) -> MessageKey {
        MessageKey::new(self.account.id, uid.to_owned())
    }
    async fn run(&self, kind: Kind, uids: &[&str]) -> MessageOperationResult {
        let keys: Vec<_> = uids.iter().map(|u| self.key(u)).collect();
        self.provider.execute(&operation(&*self.provider, kind, &keys, None), &never()).await.unwrap()
    }
    async fn delete(&self, uids: &[&str]) -> MessageOperationResult {
        self.run(Kind::DeletePermanently, uids).await
    }
    fn logins(&self) -> usize {
        self.server.count("PASS")
    }
}

fn ids(result: &SyncResult) -> Vec<String> {
    let mut ids: Vec<_> = result.complete_id_set.as_ref().unwrap().iter().cloned().collect();
    ids.sort_unstable();
    ids
}
fn subjects(result: &SyncResult) -> Vec<&str> {
    let mut subjects: Vec<_> = result.upserts.iter().map(|u| u.subject.as_str()).collect();
    subjects.sort_unstable();
    subjects
}
fn find<'a>(result: &'a SyncResult, uid: &str) -> &'a MessageSummary {
    result.upserts.iter().find(|u| u.key.provider_message_id == uid).unwrap()
}
fn small_headers() -> ProviderOptions {
    ProviderOptions { pop3_header_max_bytes: 64 * 1024, ..options() }
}
fn small_fallback() -> ProviderOptions {
    ProviderOptions { pop3_header_fallback_max_bytes: 600, ..options() }
}
fn big() -> String {
    message_with("Big", USER, &"x".repeat(4 * 1024 * 1024))
}

/// Some servers accept no message in the AUTH command itself; the fake server refuses it as they do.
#[tokio::test]
async fn sasl_plain_waits_for_the_challenge_before_it_sends_the_password() {
    let f = Fixture::with(Pop3Options { sasl_plain: true, ..Default::default() }).await;
    f.server.add("a", message("One"));
    assert_eq!(ids(&f.sync().await), ["a"]);
    let commands = f.server.transcript();
    assert!(commands.iter().any(|c| c.command == "AUTH PLAIN"));
    assert!(!commands.iter().any(|c| c.is("USER") || c.is("PASS")));
}

#[tokio::test]
async fn sync_lists_uidl_values_with_headers_and_unknown_read_state() {
    let f = Fixture::new().await;
    f.server.add("uid-1", message("First"));
    f.server.add("uid-2", message_with_attachment("Second"));

    let result = f.sync().await;

    assert_eq!(result.kind, SyncResultKind::CompleteSnapshot);
    assert!(result.next_cursor.as_ref().unwrap().starts_with("pop3-ack:"));
    assert_eq!(ids(&result), ["uid-1", "uid-2"]);
    let first = find(&result, "uid-1");
    assert_eq!(first.subject, "First");
    assert_eq!(first.from.as_ref().unwrap().address, "alice@example.com");
    assert_eq!((first.is_read, first.is_flagged), (None, None));
    assert!(first.size_bytes.is_some());
    assert_eq!(first.folder_ids, ["INBOX"]);
    assert_eq!(find(&result, "uid-2").has_attachments, None);
    assert_eq!(f.server.count("RETR"), 0);
    assert!(f.server.received("TOP"));
    let caps = f.provider.capabilities();
    assert!(caps.has(Caps::PERMANENT_DELETE | Caps::HEADERS_ONLY_RETRIEVAL | Caps::EXACT_SIZE));
    assert!(!caps.has(Caps::SERVER_READ_STATE) && !caps.has(Caps::MOVE_TO_TRASH) && !caps.has(Caps::FOLDERS));
}

#[tokio::test]
async fn the_second_sync_reads_only_new_headers_and_reflects_removals() {
    let f = Fixture::new().await;
    f.server.add("uid-1", message("First"));
    f.server.add("uid-2", message("Second"));
    f.sync().await;

    f.server.remove("uid-1");
    f.server.add("uid-3", message("Third"));
    let before = f.server.count("TOP");
    let result = f.sync().await;

    assert_eq!(ids(&result), ["uid-2", "uid-3"]);
    assert_eq!(subjects(&result), ["Third"]);
    assert_eq!(f.server.count("TOP"), before + 1);
}

#[tokio::test]
async fn an_initial_sync_over_the_limit_reads_only_the_newest_headers() {
    let f = Fixture::new().await;
    for n in 1..=5 {
        f.server.add(&format!("uid-{n}"), message(&format!("M{n}")));
    }
    let result = f.try_sync(2, true).await.unwrap();
    let next = f.try_sync(2, true).await.unwrap();
    assert_eq!(result.kind, SyncResultKind::CompleteSnapshot);
    assert_eq!(ids(&result).len(), 5);
    assert_eq!(subjects(&result), ["M4", "M5"]);
    assert!(next.upserts.is_empty());
}

#[tokio::test]
async fn without_top_small_messages_are_retrieved_and_large_ones_listed_without_headers() {
    let f = Fixture::configured(Pop3Options { top: false, ..Default::default() }, AccessMode::Manage, small_fallback()).await;
    f.server.add("small", message("Small"));
    f.server.add("large", message_with("Large", USER, &"x".repeat(2000)));

    let result = f.sync().await;

    assert_eq!(result.kind, SyncResultKind::CompleteSnapshot);
    assert_eq!(find(&result, "small").subject, "Small");
    assert_eq!(find(&result, "large").subject, "");
    assert!(find(&result, "large").size_bytes.is_some());
    assert_eq!(f.server.count("RETR"), 1);
    assert!(!f.provider.capabilities().has(Caps::HEADERS_ONLY_RETRIEVAL));
    // Without QUIT a server that deletes retrieved messages cannot do so.
    assert!(!f.server.received("QUIT"));
    let error = f.provider.get_headers(&f.key("large"), &never()).await.unwrap_err();
    assert_eq!(error.category, Category::LimitExceeded);
}

#[tokio::test]
async fn retr_is_never_used_when_the_server_deletes_retrieved_messages() {
    let f = Fixture::with(Pop3Options { top: false, expire_zero: true, ..Default::default() }).await;
    f.server.add("a", message("A"));
    let result = f.sync().await;
    let error = f.provider.download_raw_message(&f.key("a"), 1_000_000, &never()).await.unwrap_err();
    assert_eq!(subjects(&result), [""]);
    assert_eq!(error.category, Category::NotSupported);
    assert_eq!(f.server.count("RETR"), 0);
    assert!(!f.provider.capabilities().has(Caps::RAW_MIME));
}

#[tokio::test]
async fn without_uidl_messages_are_listed_by_header_hash_and_cannot_be_deleted() {
    let f = Fixture::with(Pop3Options { uidl: false, ..Default::default() }).await;
    f.server.add("ignored", message("A"));
    f.server.add("ignored2", message("B"));

    let first = f.sync().await;
    let second = f.sync().await;

    assert_eq!(first.kind, SyncResultKind::CompleteSnapshot);
    assert!(ids(&first).iter().all(|id| id.starts_with("hdr:")));
    assert_eq!(ids(&first), ids(&second));
    assert!(second.upserts.is_empty());
    assert!(!f.provider.capabilities().has(Caps::PERMANENT_DELETE));
    let result = f.delete(&[&first.upserts[0].key.provider_message_id]).await;
    assert_eq!(states(&result), [OperationState::Rejected]);
    assert_eq!(f.server.uids().len(), 2);
}

#[tokio::test]
async fn headers_and_download_by_uidl() {
    let f = Fixture::new().await;
    let raw = message_with("Hello", USER, "Body text\r\n.dot");
    f.server.add("a", raw.clone());
    let headers = f.provider.get_headers(&f.key("a"), &never()).await.unwrap();
    let downloaded = f.provider.download_raw_message(&f.key("a"), 1_000_000, &never()).await.unwrap();
    let error = f.provider.download_raw_message(&f.key("a"), 10, &never()).await.unwrap_err();
    assert!(headers.contains(&("Subject".to_owned(), "Hello".to_owned())));
    assert_eq!(String::from_utf8(downloaded).unwrap(), raw);
    assert_eq!(error.category, Category::LimitExceeded);
    assert_eq!(f.server.uids().len(), 1);
}

#[tokio::test]
async fn deletion_finds_the_number_in_its_own_session() {
    let f = Fixture::new().await;
    for uid in ["a", "b", "c"] {
        f.server.add(uid, message(uid));
    }
    f.sync().await;
    // "c" moves from number 3 to 2.
    f.server.remove("a");
    let result = f.delete(&["c"]).await;
    assert!(result.all_confirmed(), "{:?}", result.outcomes);
    assert_eq!(f.server.uids(), ["b"]);
    assert!(f.server.transcript().iter().any(|c| c.command == "DELE 2"));
}

#[tokio::test]
async fn a_refused_deletion_fails_only_that_message() {
    let f = Fixture::with(Pop3Options { refuse_delete: HashSet::from(["b"]), ..Default::default() }).await;
    for uid in ["a", "b", "c"] {
        f.server.add(uid, message(uid));
    }
    let result = f.delete(&["a", "b", "c"]).await;
    assert_eq!(states(&result), [OperationState::Confirmed, OperationState::Failed, OperationState::Confirmed]);
    assert_eq!(f.server.uids(), ["b"]);
    assert!(!f.server.received("RSET"));
}

#[tokio::test]
async fn a_deletion_that_was_not_committed_is_failed() {
    for options in [
        Pop3Options { drop_before_quit_commit: true, ..Default::default() },
        Pop3Options { quit_fails: true, ..Default::default() },
    ] {
        let f = Fixture::with(options).await;
        f.server.add("a", message("A"));
        assert_eq!(states(&f.delete(&["a"]).await), [OperationState::Failed]);
        assert_eq!(f.server.uids(), ["a"]);
        assert_eq!(f.server.count("DELE"), 1);
    }
}

#[tokio::test]
async fn a_lost_quit_answer_is_confirmed_only_when_it_can_be_verified() {
    let f = Fixture::with(Pop3Options { drop_after_quit_commit: true, ..Default::default() }).await;
    f.server.add("a", message("A"));
    assert_eq!(states(&f.delete(&["a"]).await), [OperationState::Confirmed]);
    assert!(f.server.uids().is_empty());

    let options = Pop3Options { drop_after_quit_commit: true, refuse_connections_after_commit: true, ..Default::default() };
    let f = Fixture::with(options).await;
    f.server.add("a", message("A"));
    assert_eq!(states(&f.delete(&["a"]).await), [OperationState::Ambiguous]);
}

#[tokio::test]
async fn a_lost_quit_answer_stays_ambiguous_when_the_new_listing_is_not_complete() {
    let options = Pop3Options { drop_after_quit_commit: true, hide_from_uidl_after_commit: Some("b"), ..Default::default() };
    let f = Fixture::with(options).await;
    for uid in ["a", "b", "c"] {
        f.server.add(uid, message(uid));
    }
    assert_eq!(states(&f.delete(&["a"]).await), [OperationState::Ambiguous]);
    assert_eq!(f.server.uids(), ["b", "c"]);
    assert_eq!(f.server.count("DELE"), 1);
}

#[tokio::test]
async fn a_refused_quit_stays_ambiguous_when_the_new_listing_contradicts_itself() {
    for options in [
        Pop3Options { quit_fails: true, stat_is_zero_after_refused_quit: true, ..Default::default() },
        Pop3Options { quit_fails: true, wrong_uid_after_refused_quit: Some(("a", "b")), ..Default::default() },
    ] {
        let f = Fixture::with(options).await;
        for uid in ["a", "b", "c"] {
            f.server.add(uid, message(uid));
        }
        assert_eq!(states(&f.delete(&["a"]).await), [OperationState::Ambiguous]);
        assert_eq!(f.server.uids(), ["a", "b", "c"]);
        assert_eq!(f.server.count("DELE"), 1);
    }
}

#[tokio::test]
async fn an_unknown_uidl_is_not_found_and_nothing_is_deleted() {
    let f = Fixture::new().await;
    f.server.add("a", message("A"));
    let result = f.delete(&["zzz"]).await;
    assert_eq!(result.outcomes[0].error_code.as_deref(), Some("NotFound"));
    assert!(!f.server.received("DELE"));
}

#[tokio::test]
async fn unsupported_operations_and_read_only_accounts_are_rejected_without_a_connection() {
    let f = Fixture::new().await;
    for kind in [Kind::MoveToTrash, Kind::MarkRead, Kind::Flag] {
        assert_eq!(states(&f.run(kind, &["a"]).await), [OperationState::Rejected]);
    }
    assert_eq!(f.server.connections(), 0);
    let f = Fixture::configured(Pop3Options::default(), AccessMode::ReadOnly, options()).await;
    assert_eq!(states(&f.delete(&["a"]).await), [OperationState::Rejected]);
    assert_eq!(f.server.connections(), 0);
}

#[tokio::test]
async fn the_inbox_is_the_only_folder() {
    let f = Fixture::new().await;
    let folders = f.provider.get_folders(&never()).await.unwrap();
    assert_eq!(folders.iter().map(|f| f.role).collect::<Vec<_>>(), [FolderRole::Inbox]);
    let request = SyncRequest { folder_id: Some("Sent".into()), ..SyncRequest::default() };
    let error = f.provider.synchronize(&request, &never()).await.unwrap_err();
    assert_eq!(error.category, Category::NotFound);
}

#[tokio::test]
async fn an_oversized_header_field_is_listed_as_malformed() {
    let f = Fixture::new().await;
    f.server.add("uid-1", message("Good"));
    f.server.add("uid-2", message_with("Poison", &long_address_list(), "x"));

    let first = f.sync().await;
    let second = f.sync().await;

    assert_eq!(first.kind, SyncResultKind::CompleteSnapshot);
    assert_eq!(first.upserts.len(), 2);
    assert_eq!(find(&first, "uid-1").subject, "Good");
    let poison = find(&first, "uid-2");
    assert!(poison.subject.is_empty() && poison.from.is_none());
    assert!(second.upserts.is_empty());
    let logs = f.harness.logs.text();
    assert!(logs.contains("malformed header block"));
    assert!(!logs.contains("Poison") && !logs.contains("example.com"));
}

#[tokio::test]
async fn a_connection_lost_while_reading_headers_loses_no_message() {
    let f = Fixture::with(Pop3Options { drop_on_top: HashSet::from(["uid-2"]), ..Default::default() }).await;
    f.server.add("uid-1", message("First"));
    f.server.add("uid-2", message("Second"));
    assert!(f.try_sync(500, true).await.is_err());
    f.server.change(|o| o.drop_on_top.clear());
    assert_eq!(subjects(&f.sync().await), ["First", "Second"]);
}

#[tokio::test]
async fn a_listing_that_was_not_stored_is_reported_again_until_its_cursor_comes_back() {
    let f = Fixture::new().await;
    f.server.add("uid-1", message("First"));
    let lost = f.try_sync(500, false).await.unwrap();
    f.server.add("uid-2", message("Second"));
    let replay = f.sync().await;
    let after = f.sync().await;
    assert_eq!(subjects(&lost), ["First"]);
    assert_eq!(subjects(&replay), ["First", "Second"]);
    assert!(after.upserts.is_empty());
    assert_ne!(replay.next_cursor, after.next_cursor);
    // The headers of the first message were not read again.
    assert_eq!(f.server.count("TOP"), 2);

    let f = Fixture::with(Pop3Options { uidl: false, ..Default::default() }).await;
    f.server.add("ignored", message("A"));
    f.try_sync(500, false).await.unwrap();
    assert_eq!(subjects(&f.sync().await), ["A"]);
    assert!(f.sync().await.upserts.is_empty());
}

#[tokio::test]
async fn a_retr_longer_than_announced_is_stopped_and_not_tried_again() {
    let server = Pop3Options { top: false, announced_sizes: HashMap::from([("big", 300)]), ..Default::default() };
    let f = Fixture::configured(server.clone(), AccessMode::Manage, small_fallback()).await;
    f.server.add("big", big());
    // The same call lists again in a new session without RETR.
    assert_eq!(subjects(&f.sync().await), [""]);
    assert_eq!((f.server.count("RETR"), f.logins()), (1, 2));

    // LOGIN-DELAY forbids a second sign-in now.
    let server = Pop3Options { login_delay: Some(300), ..server };
    let f = Fixture::configured(server, AccessMode::Manage, small_fallback()).await;
    f.server.add("big", big());
    let error = f.try_sync(500, true).await.unwrap_err();
    assert_eq!(error.category, Category::LimitExceeded);
    assert!(error.message.contains("more data than the size it announced"), "{}", error.message);
    assert_eq!(subjects(&f.sync().await), [""]);
    assert_eq!(f.server.count("RETR"), 1);
}

#[tokio::test]
async fn a_top_answer_over_the_limit_is_cut_off_and_the_message_listed_without_headers() {
    let server = Pop3Options { top_sends_whole_message: HashSet::from(["big"]), ..Default::default() };
    let f = Fixture::configured(server, AccessMode::Manage, small_headers()).await;
    f.server.add("small", message("Small"));
    f.server.add("big", big());

    let result = f.sync().await;

    assert_eq!(result.kind, SyncResultKind::CompleteSnapshot);
    assert_eq!(ids(&result), ["big", "small"]);
    assert_eq!(find(&result, "small").subject, "Small");
    let message = find(&result, "big");
    assert!(message.subject.is_empty() && message.from.is_none());
    assert!(message.size_bytes.unwrap() > 4 * 1024 * 1024);
    assert_eq!((f.server.count("RETR"), f.logins(), f.server.count("TOP 2 0")), (0, 2, 1));
    f.sync().await;
    assert_eq!(f.server.count("TOP 2 0"), 1);
}

#[tokio::test]
async fn a_top_answer_over_the_limit_with_login_delay_fails_once() {
    let server = Pop3Options { login_delay: Some(300), top_sends_whole_message: HashSet::from(["big"]), ..Default::default() };
    let f = Fixture::configured(server, AccessMode::Manage, small_headers()).await;
    f.server.add("big", big());
    let error = f.try_sync(500, true).await.unwrap_err();
    assert_eq!(error.category, Category::LimitExceeded);
    assert!(error.message.contains("header block larger than the limit"), "{}", error.message);
    assert_eq!(f.logins(), 1);
    assert_eq!(subjects(&f.sync().await), [""]);
    assert_eq!(f.server.count("TOP 1 0"), 1);
}

#[tokio::test]
async fn without_uidl_an_oversized_message_makes_the_listing_partial() {
    let server = Pop3Options { uidl: false, top_sends_whole_message: HashSet::from(["big"]), ..Default::default() };
    let f = Fixture::configured(server, AccessMode::Manage, small_headers()).await;
    f.server.add("small", message("Small"));
    f.server.add("big", big());
    let result = f.sync().await;
    assert_eq!(result.kind, SyncResultKind::Partial);
    assert!(result.complete_id_set.is_none());
    assert_eq!(subjects(&result), ["Small"]);
    assert_eq!(f.server.count("TOP 2 0"), 1);
}

#[tokio::test]
async fn headers_over_the_limit_are_refused_and_within_it_unaffected() {
    let server = Pop3Options { top_sends_whole_message: HashSet::from(["big"]), ..Default::default() };
    let f = Fixture::configured(server, AccessMode::Manage, small_headers()).await;
    f.server.add("big", big());
    let error = f.provider.get_headers(&f.key("big"), &never()).await.unwrap_err();
    assert_eq!(error.category, Category::LimitExceeded);
    assert_eq!(f.server.count("RETR"), 0);

    let f = Fixture::configured(Pop3Options::default(), AccessMode::Manage, small_headers()).await;
    f.server.add("large-body", big());
    assert_eq!(subjects(&f.sync().await), ["Big"]);
    assert_eq!(f.logins(), 1);
}

#[tokio::test]
async fn with_login_delay_a_deletion_stays_pending() {
    let f = Fixture::with(Pop3Options { login_delay: Some(300), ..Default::default() }).await;
    f.server.add("a", message("A"));
    f.sync().await;
    let logins = f.logins();
    let result = f.delete(&["a"]).await;
    assert_eq!(states(&result), [OperationState::Pending]);
    assert_eq!(result.outcomes[0].error_code.as_deref(), Some("VerificationDeferred"));
    assert!(f.server.uids().is_empty());
    assert_eq!(f.logins(), logins + 1);
}

#[tokio::test]
async fn a_download_longer_than_announced_is_stopped_at_the_limit() {
    let f = Fixture::with(Pop3Options { announced_sizes: HashMap::from([("big", 300)]), ..Default::default() }).await;
    f.server.add("big", big());
    let error = f.provider.download_raw_message(&f.key("big"), 10_000, &never()).await.unwrap_err();
    assert_eq!(error.category, Category::LimitExceeded);
    assert!(error.message.contains("more data than the size it announced"));
}
