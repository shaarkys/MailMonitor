//! IMAP synchronization, identifiers, retrieval, operations and push.
mod common;

use common::imap::{FakeImap, ImapOptions};
use common::server::TlsMode;
use common::*;
use mailmonitor_core::CancellationToken;
use mailmonitor_core::accounts::*;
use mailmonitor_core::messages::{FolderRole, MessageKey, MessageSummary};
use mailmonitor_core::providers::{
    MailProvider, MailProviderFactory, MessageOperationKind as Kind, MessageOperationResult, OperationState,
    ProviderCapabilities as Caps, ProviderErrorCategory as Category, SyncRequest, SyncResult, SyncResultKind,
};
use mailmonitor_providers::ProviderOptions;
use std::sync::Arc;
use std::time::{Duration, Instant};

struct Fixture {
    server: FakeImap,
    account: AccountSettings,
    provider: Arc<dyn MailProvider>,
    _harness: Harness,
}

impl Fixture {
    async fn new() -> Self {
        Self::with(ImapOptions::default()).await
    }
    async fn with(server: ImapOptions) -> Self {
        Self::configured(server, AccessMode::Manage, options()).await
    }
    async fn configured(server: ImapOptions, mode: AccessMode, options: ProviderOptions) -> Self {
        let harness = Harness::new().await;
        let server = FakeImap::start(TlsMode::Implicit, server, None).await;
        let mut account = harness.account(MailProtocol::Imap, server.port, TransportSecurity::ImplicitTls);
        account.access_mode = mode;
        let provider = harness.factory(options).create(&account).unwrap();
        Self { server, account, provider, _harness: harness }
    }

    async fn sync(&self, folder: Option<&str>, cursor: Option<&String>, limit: usize) -> SyncResult {
        let request = SyncRequest { folder_id: folder.map(str::to_owned), cursor: cursor.cloned(), initial_message_limit: limit };
        self.provider.synchronize(&request, &never()).await.unwrap()
    }
    async fn first(&self) -> SyncResult {
        self.sync(None, None, 500).await
    }
    async fn next(&self, previous: &SyncResult) -> SyncResult {
        self.sync(None, previous.next_cursor.as_ref(), 500).await
    }
    /// The key of the inbox message with this subject.
    async fn key(&self, subject: &str) -> MessageKey {
        find(&self.first().await, subject).key.clone()
    }
    fn key_of(&self, id: String) -> MessageKey {
        MessageKey::new(self.account.id, id)
    }
    async fn run(&self, kind: Kind, keys: &[MessageKey], target: Option<&str>) -> MessageOperationResult {
        self.provider.execute(&operation(&*self.provider, kind, keys, target), &never()).await.unwrap()
    }
    async fn wait(&self, max: Duration) -> Result<bool, mailmonitor_core::providers::ProviderError> {
        let cancel = never();
        let wait = self.provider.wait_for_changes(None, max, &cancel);
        tokio::time::timeout(Duration::from_secs(20), wait).await.expect("the wait does not end")
    }
}

fn find<'a>(result: &'a SyncResult, subject: &str) -> &'a MessageSummary {
    result.upserts.iter().find(|u| u.subject == subject).unwrap()
}
fn subjects(result: &SyncResult) -> Vec<&str> {
    let mut subjects: Vec<_> = result.upserts.iter().map(|u| u.subject.as_str()).collect();
    subjects.sort_unstable();
    subjects
}
fn ids(result: &SyncResult) -> Vec<String> {
    let mut ids: Vec<_> = result.complete_id_set.as_ref().unwrap().iter().cloned().collect();
    ids.sort_unstable();
    ids
}

// ---------------------------------------------------------------- folders and identifiers

#[tokio::test]
async fn folders_have_special_use_roles_and_move_capabilities_are_declared() {
    let f = Fixture::new().await;
    let folders = f.provider.get_folders(&never()).await.unwrap();
    for (id, role) in
        [("INBOX", FolderRole::Inbox), ("Trash", FolderRole::Trash), ("Junk", FolderRole::Junk), ("Archive", FolderRole::Archive)]
    {
        assert!(folders.iter().any(|f| f.id == id && f.role == role), "{id}");
    }
    assert!(f.provider.capabilities().has(
        Caps::MOVE_TO_TRASH
            | Caps::RESTORE_FROM_TRASH
            | Caps::ARCHIVE
            | Caps::REPORT_SPAM
            | Caps::MOVE_TO_FOLDER
            | Caps::PERMANENT_DELETE
            | Caps::PUSH_NOTIFICATIONS
    ));
}

#[tokio::test]
async fn without_special_use_roles_come_from_names() {
    let f = Fixture::with(ImapOptions { special_use: false, ..Default::default() }).await;
    let folders = f.provider.get_folders(&never()).await.unwrap();
    assert!(folders.iter().any(|f| f.id == "Trash" && f.role == FolderRole::Trash));
    assert!(folders.iter().any(|f| f.id == "Junk" && f.role == FolderRole::Junk));
}

#[tokio::test]
async fn a_second_folder_with_a_trash_name_is_recognised_but_not_used_as_the_trash() {
    let f = Fixture::new().await;
    f.server.create("Deleted Items");
    let folders = f.provider.get_folders(&never()).await.unwrap();
    let folder = folders.iter().find(|f| f.id == "Deleted Items").unwrap();
    assert_eq!((folder.role, folder.name_role), (FolderRole::None, FolderRole::Trash));
}

#[tokio::test]
async fn initial_sync_within_the_limit_has_the_documented_key_and_cursor_formats() {
    let f = Fixture::new().await;
    let one = f.server.add("INBOX", message("First"));
    let two = f.server.add_with("INBOX", message_with_attachment("Second"), &["\\Seen", "\\Flagged"]);

    let result = f.first().await;

    assert_eq!(result.kind, SyncResultKind::CompleteSnapshot);
    let validity = f.server.validity("INBOX");
    assert_eq!(ids(&result), [format!("INBOX\n{validity}\n{one}"), format!("INBOX\n{validity}\n{two}")]);
    assert_eq!(result.next_cursor, Some(format!("{validity}:0:{}", two + 1)));
    let first = find(&result, "First");
    assert_eq!(first.key.account_id, f.account.id);
    assert_eq!((first.is_read, first.is_flagged, first.has_attachments), (Some(false), Some(false), Some(false)));
    let from = first.from.as_ref().unwrap();
    assert_eq!((from.address.as_str(), from.display_name.as_deref()), ("alice@example.com", Some("Alice")));
    assert_eq!(first.folder_ids, ["INBOX"]);
    assert!(first.size_bytes.is_some());
    assert_eq!(first.received_utc.unwrap().to_rfc3339(), "2026-12-01T08:01:00+00:00");
    assert!(first.headers.contains_key("subject"));
    let second = find(&result, "Second");
    assert_eq!((second.is_read, second.is_flagged, second.has_attachments), (Some(true), Some(true), Some(true)));
}

#[tokio::test]
async fn initial_sync_over_the_limit_is_complete_but_lists_only_the_newest() {
    let f = Fixture::new().await;
    for n in 0..5 {
        f.server.add("INBOX", message(&format!("M{n}")));
    }
    let result = f.sync(None, None, 2).await;
    assert_eq!(result.kind, SyncResultKind::CompleteSnapshot);
    assert_eq!(ids(&result).len(), 5);
    assert_eq!(subjects(&result), ["M3", "M4"]);
}

#[tokio::test]
async fn many_new_messages_arrive_page_by_page() {
    for qresync in [false, true] {
        let f = Fixture::with(ImapOptions { qresync, ..Default::default() }).await;
        let mut result = f.sync(None, None, 2).await;
        for n in 0..5 {
            f.server.add("INBOX", message(&format!("M{n}")));
        }
        let mut pages = vec![];
        loop {
            result = f.sync(None, result.next_cursor.as_ref(), 2).await;
            pages.push(subjects(&result).join(","));
            if !result.has_more {
                break;
            }
        }
        assert_eq!(pages, ["M0,M1", "M2,M3", "M4"]);
    }
}

#[tokio::test]
async fn qresync_after_a_new_uidvalidity_the_snapshot_drops_the_old_keys() {
    let f = Fixture::with(ImapOptions { condstore: true, qresync: true, ..Default::default() }).await;
    for n in 0..5 {
        f.server.add("INBOX", message(&format!("M{n}")));
    }
    let initial = f.sync(None, None, 2).await;
    f.server.reset_validity("INBOX", 777_777);

    let invalid = f.sync(None, initial.next_cursor.as_ref(), 2).await;
    let resync = f.sync(None, None, 2).await;
    f.server.add("INBOX", message("After"));
    let next = f.sync(None, resync.next_cursor.as_ref(), 2).await;

    assert_eq!(invalid.kind, SyncResultKind::CursorInvalid);
    assert_eq!(resync.kind, SyncResultKind::CompleteSnapshot);
    assert_eq!(ids(&resync).len(), 5);
    assert!(ids(&resync).iter().all(|id| id.contains("\n777777\n")));
    assert_eq!(next.kind, SyncResultKind::Incremental);
    find(&next, "After");
}

#[tokio::test]
async fn sync_without_condstore_finds_new_changed_and_removed_messages() {
    let f = Fixture::new().await;
    let keep = f.server.add("INBOX", message("Keep"));
    f.server.add("INBOX", message("Same"));
    let gone = f.server.add("INBOX", message("Gone"));
    let initial = f.first().await;

    f.server.expunge("INBOX", gone);
    f.server.set_flags("INBOX", keep, &["\\Seen"]);
    let added = f.server.add("INBOX", message("New"));
    let next = f.next(&initial).await;

    assert_eq!(next.kind, SyncResultKind::CompleteSnapshot);
    let validity = f.server.validity("INBOX");
    assert!(!ids(&next).contains(&format!("INBOX\n{validity}\n{gone}")));
    assert!(ids(&next).contains(&format!("INBOX\n{validity}\n{added}")));
    assert_eq!(subjects(&next), ["Keep", "New"]);
    assert_eq!(find(&next, "Keep").is_read, Some(true));
}

#[tokio::test]
async fn sync_with_condstore_fetches_only_changed_flags() {
    let f = Fixture::with(ImapOptions { condstore: true, ..Default::default() }).await;
    let a = f.server.add("INBOX", message("A"));
    f.server.add("INBOX", message("B"));
    let initial = f.first().await;
    assert_ne!(initial.next_cursor.as_ref().unwrap().split(':').nth(1), Some("0"));
    assert!(f.provider.capabilities().has(Caps::INCREMENTAL_SYNC));

    f.server.set_flags("INBOX", a, &["\\Flagged"]);
    let next = f.next(&initial).await;

    assert_eq!(next.kind, SyncResultKind::CompleteSnapshot);
    assert_eq!(subjects(&next), ["A"]);
    assert_eq!(next.upserts[0].is_flagged, Some(true));
    assert!(f.server.transcript().iter().any(|c| c.command.contains("CHANGEDSINCE")));
}

#[tokio::test]
async fn sync_with_qresync_reports_vanished_messages_as_removed() {
    let f = Fixture::with(ImapOptions { condstore: true, qresync: true, ..Default::default() }).await;
    let a = f.server.add("INBOX", message("A"));
    let gone = f.server.add("INBOX", message("B"));
    let initial = f.first().await;
    assert!(f.provider.capabilities().has(Caps::REPORTS_DELETIONS));

    f.server.expunge("INBOX", gone);
    f.server.set_flags("INBOX", a, &["\\Seen"]);
    f.server.add("INBOX", message("C"));
    let next = f.next(&initial).await;

    assert_eq!(next.kind, SyncResultKind::Incremental);
    let validity = f.server.validity("INBOX");
    let removed: Vec<_> = next.removed.iter().map(|k| k.provider_message_id.clone()).collect();
    assert_eq!(removed, [format!("INBOX\n{validity}\n{gone}")]);
    assert_eq!(subjects(&next), ["A", "C"]);
}

#[tokio::test]
async fn a_new_uidvalidity_makes_the_cursor_invalid() {
    let f = Fixture::new().await;
    f.server.add("INBOX", message("A"));
    let initial = f.first().await;
    f.server.reset_validity("INBOX", 999_999);
    let next = f.next(&initial).await;
    assert_eq!(next.kind, SyncResultKind::CursorInvalid);
    assert!(next.upserts.is_empty() && next.removed.is_empty());
}

#[tokio::test]
async fn an_unreadable_cursor_is_invalid_without_a_connection() {
    let f = Fixture::new().await;
    for cursor in ["garbage", "1:2", "0:0:0"] {
        let result = f.sync(None, Some(&cursor.to_owned()), 500).await;
        assert_eq!(result.kind, SyncResultKind::CursorInvalid, "{cursor}");
    }
    assert_eq!(f.server.connections(), 0);
}

#[tokio::test]
async fn reading_never_marks_a_message_as_read() {
    let f = Fixture::new().await;
    let raw = message_with("Unread", USER, "Body text");
    let uid = f.server.add("INBOX", raw.clone());
    let key = f.key("Unread").await;

    let headers = f.provider.get_headers(&key, &never()).await.unwrap();
    let downloaded = f.provider.download_raw_message(&key, 1_000_000, &never()).await.unwrap();

    assert!(headers.contains(&("Subject".to_owned(), "Unread".to_owned())));
    assert_eq!(downloaded, raw.as_bytes());
    assert!(f.server.flags("INBOX", uid).is_empty());
    assert!(!f.server.received("SELECT"));
    assert!(!f.server.transcript().iter().any(|c| c.command.to_ascii_uppercase().contains("BODY[")));
}

#[tokio::test]
async fn a_download_over_the_limit_is_refused() {
    let f = Fixture::new().await;
    let raw = message_with("Big", USER, &"x".repeat(5000));
    let length = raw.len() as u64;
    f.server.add("INBOX", raw);
    let key = f.key("Big").await;
    for limit in [100, length - 1] {
        let error = f.provider.download_raw_message(&key, limit, &never()).await.unwrap_err();
        assert_eq!(error.category, Category::LimitExceeded);
    }
    assert_eq!(f.provider.download_raw_message(&key, length, &never()).await.unwrap().len() as u64, length);
}

#[tokio::test]
async fn a_hostile_subject_is_cleaned() {
    use base64::Engine;
    let f = Fixture::new().await;
    let encoded = base64::engine::general_purpose::STANDARD.encode("Pay\u{202e}gpj.exe\u{7}");
    f.server.add("INBOX", message(&format!("=?utf-8?B?{encoded}?=")));
    let result = f.first().await;
    let subject = &result.upserts[0].subject;
    assert!(!subject.contains(['\u{202e}', '\u{7}']));
    assert!(subject.starts_with("Pay"));
}

#[tokio::test]
async fn keys_of_another_account_are_rejected() {
    let f = Fixture::new().await;
    let foreign = MessageKey::new(AccountId(uuid::Uuid::new_v4()), "INBOX\n1000\n1".to_owned());
    let error = f.provider.get_headers(&foreign, &never()).await.unwrap_err();
    assert_eq!(error.category, Category::Configuration);
    let result = f.run(Kind::MarkRead, &[foreign], None).await;
    assert_eq!(states(&result), [OperationState::Rejected]);
    assert_eq!(f.server.connections(), 0);
}

#[tokio::test]
async fn a_folder_with_a_national_name_works_and_an_unknown_one_is_not_found() {
    let f = Fixture::new().await;
    f.server.create("Ko&AWE-");
    f.server.add("INBOX", message("A"));
    let key = f.key("A").await;

    assert!(f.run(Kind::MoveToFolder, &[key], Some("Koš")).await.all_confirmed());
    let result = f.sync(Some("Koš"), None, 500).await;
    assert_eq!(ids(&result), [format!("Koš\n{}\n1", f.server.validity("Ko&AWE-"))]);

    let request = SyncRequest { folder_id: Some("Nothing".into()), ..SyncRequest::default() };
    assert_eq!(f.provider.synchronize(&request, &never()).await.unwrap_err().category, Category::NotFound);
}

#[tokio::test]
async fn an_unreadable_envelope_is_replaced_by_the_headers() {
    let f = Fixture::with(ImapOptions { broken_envelope: Some(2), ..Default::default() }).await;
    for subject in ["A", "B", "C"] {
        f.server.add("INBOX", message(subject));
    }
    let result = f.first().await;
    assert_eq!(subjects(&result), ["A", "B", "C"]);
    let broken = find(&result, "B");
    assert_eq!(broken.from.as_ref().unwrap().address, "alice@example.com");
    assert!(broken.internet_message_id.is_some() && broken.size_bytes.is_some());
}

#[tokio::test]
async fn a_header_over_the_parser_limit_does_not_break_the_listing() {
    let f = Fixture::new().await;
    f.server.add("INBOX", message("Good"));
    f.server.add("INBOX", message_with("Huge", &long_address_list(), "x"));
    let result = f.first().await;
    assert_eq!(result.kind, SyncResultKind::CompleteSnapshot);
    assert_eq!(ids(&result).len(), 2);
    assert_eq!(subjects(&result), ["Good", "Huge"]);
}

// ---------------------------------------------------------------- operations

#[tokio::test]
async fn read_and_flag_changes_are_confirmed_and_applied() {
    let f = Fixture::new().await;
    let uid = f.server.add("INBOX", message("A"));
    let keys = [f.key("A").await];
    for (kind, expected) in [
        (Kind::MarkRead, &["\\Seen"][..]),
        (Kind::Flag, &["\\Flagged", "\\Seen"]),
        (Kind::MarkUnread, &["\\Flagged"]),
        (Kind::Unflag, &[]),
    ] {
        assert!(f.run(kind, &keys, None).await.all_confirmed(), "{kind:?}");
        assert_eq!(f.server.flags("INBOX", uid), expected, "{kind:?}");
    }
}

#[tokio::test]
async fn a_read_only_account_is_rejected_without_a_connection() {
    let f = Fixture::configured(ImapOptions::default(), AccessMode::ReadOnly, options()).await;
    let keys = [f.key_of("INBOX\n1000\n1".into())];
    for kind in Kind::ALL {
        let result = f.run(kind, &keys, Some("Archive")).await;
        assert_eq!(states(&result), [OperationState::Rejected]);
        assert_eq!(result.outcomes[0].error_code.as_deref(), Some("ReadOnly"));
    }
    assert_eq!(f.server.connections(), 0);
}

#[tokio::test]
async fn moving_to_trash_keeps_messages_another_client_marked_as_deleted() {
    for with_move in [true, false] {
        let f = Fixture::with(ImapOptions { move_: with_move, ..Default::default() }).await;
        let foreign = f.server.add_with("INBOX", message("Marked by another client"), &["\\Deleted"]);
        let target = f.server.add("INBOX", message("Delete me"));
        let last = f.server.add_with("INBOX", message("Also marked"), &["\\Deleted"]);
        let key = f.key("Delete me").await;

        let result = f.run(Kind::MoveToTrash, &[key], None).await;

        assert!(result.all_confirmed(), "{:?}", result.outcomes);
        if with_move {
            assert_eq!((f.server.count("UID MOVE"), f.server.count("UID EXPUNGE")), (1, 0));
        } else {
            assert_eq!(f.server.count("UID COPY"), 1);
            assert_eq!(f.server.count(&format!("UID EXPUNGE {target}")), 1);
        }
        assert_eq!(f.server.uids("INBOX"), [foreign, last]);
        assert_eq!(f.server.uids("Trash").len(), 1);
        assert_eq!(f.server.plain_expunges(), 0);
    }
}

#[tokio::test]
async fn a_set_never_covers_messages_between_the_selected_ones() {
    let f = Fixture::with(ImapOptions { move_: false, ..Default::default() }).await;
    for n in 0..7 {
        f.server.add_with("INBOX", message(&format!("M{n}")), &["\\Deleted"]);
    }
    let initial = f.first().await;
    let keys: Vec<_> = ["M5", "M0", "M1", "M2"].iter().map(|s| find(&initial, s).key.clone()).collect();
    assert!(f.run(Kind::DeletePermanently, &keys, None).await.all_confirmed());
    assert_eq!(f.server.count("UID EXPUNGE 1:3,6"), 1);
    assert_eq!(f.server.uids("INBOX"), [4, 5, 7]);
}

#[tokio::test]
async fn without_move_and_uidplus_nothing_is_moved_or_expunged() {
    let f = Fixture::with(ImapOptions { move_: false, uid_plus: false, ..Default::default() }).await;
    f.server.add_with("INBOX", message("Marked by another client"), &["\\Deleted"]);
    f.server.add("INBOX", message("Delete me"));
    let key = f.key("Delete me").await;
    assert!(!f.provider.capabilities().has(Caps::MOVE_TO_TRASH));
    assert!(!f.provider.capabilities().has(Caps::PERMANENT_DELETE));

    let result = f.run(Kind::MoveToTrash, &[key], None).await;

    assert_eq!(states(&result), [OperationState::Rejected]);
    assert_eq!(f.server.uids("INBOX").len(), 2);
    assert_eq!(f.server.plain_expunges(), 0);
    assert!(!f.server.transcript().iter().any(|c| c.command.contains("EXPUNGE") || c.is("CLOSE")));
}

#[tokio::test]
async fn a_rejected_move_fails_without_expunge_and_the_capability_is_dropped() {
    let f = Fixture::with(ImapOptions { reject_move: true, uid_plus: false, ..Default::default() }).await;
    f.server.add("INBOX", message("A"));
    let key = f.key("A").await;

    let result = f.run(Kind::MoveToTrash, &[key], None).await;

    assert_eq!(states(&result), [OperationState::Failed]);
    assert_eq!(f.server.plain_expunges(), 0);
    assert_eq!(f.server.uids("INBOX").len(), 1);
    assert!(!f.provider.capabilities().has(Caps::MOVE_TO_TRASH));
}

#[tokio::test]
async fn a_rejected_uid_expunge_takes_the_deleted_mark_back() {
    let f = Fixture::with(ImapOptions { move_: false, reject_uid_expunge: true, ..Default::default() }).await;
    let uid = f.server.add("INBOX", message("A"));
    let key = f.key("A").await;

    let result = f.run(Kind::MoveToTrash, std::slice::from_ref(&key), None).await;

    assert_eq!(states(&result), [OperationState::Failed]);
    assert!(result.outcomes[0].detail.as_ref().unwrap().starts_with("The message was copied to the target folder but"));
    assert!(f.server.flags("INBOX", uid).is_empty());
    assert_eq!(f.server.plain_expunges(), 0);
    assert!(!f.provider.capabilities().has(Caps::PERMANENT_DELETE));
}

#[tokio::test]
async fn a_copy_the_server_does_not_confirm_is_left_in_place() {
    let f = Fixture::with(ImapOptions { move_: false, omit_from_copyuid: Some(1), ..Default::default() }).await;
    f.server.add("INBOX", message("A"));
    f.server.add("INBOX", message("B"));
    let initial = f.first().await;
    let keys = [find(&initial, "A").key.clone(), find(&initial, "B").key.clone()];

    let result = f.run(Kind::MoveToTrash, &keys, None).await;

    assert_eq!(states(&result), [OperationState::Failed, OperationState::Confirmed]);
    assert_eq!(result.outcomes[0].error_code.as_deref(), Some("NotCopied"));
    assert_eq!(f.server.uids("INBOX"), [1]);
    assert!(f.server.flags("INBOX", 1).is_empty());
}

#[tokio::test]
async fn a_connection_lost_after_a_change_was_sent_is_ambiguous_and_never_repeated() {
    for (command, kind, with_move) in [
        ("UID MOVE", Kind::MoveToTrash, true),
        ("UID COPY", Kind::MoveToTrash, false),
        ("UID STORE", Kind::DeletePermanently, true),
        ("UID EXPUNGE", Kind::DeletePermanently, true),
        ("UID STORE", Kind::MarkRead, true),
    ] {
        for before in [true, false] {
            let options = ImapOptions {
                move_: with_move,
                drop_before: before.then_some(command),
                drop_after: (!before).then_some(command),
                ..Default::default()
            };
            let f = Fixture::with(options).await;
            f.server.add("INBOX", message("A"));
            let key = f.key("A").await;

            let result = f.run(kind, &[key], None).await;

            assert_eq!(states(&result), [OperationState::Ambiguous], "{command} {before}");
            assert_eq!(f.server.count(command), 1);
        }
    }
}

#[tokio::test]
async fn cancelling_a_sent_change_leaves_a_usable_provider() {
    let f = Fixture::with(ImapOptions { hang_after: Some("UID MOVE"), ..Default::default() }).await;
    f.server.add("INBOX", message("A"));
    let request = operation(&*f.provider, Kind::MoveToTrash, &[f.key("A").await], None);
    let cancel = CancellationToken::new();

    let (result, ()) = tokio::join!(f.provider.execute(&request, &cancel), async {
        wait_until(|| f.server.received("UID MOVE")).await;
        cancel.cancel();
    });

    assert!(result.unwrap_err().is_cancelled());
    assert_eq!(f.server.count("UID MOVE"), 1);
    assert!(f.first().await.upserts.is_empty());
}

#[tokio::test]
async fn restore_archive_and_spam_use_their_folders() {
    let f = Fixture::new().await;
    f.server.add("Trash", message("Trashed"));
    f.server.add("INBOX", message("Archive me"));
    f.server.add("INBOX", message("Spam"));
    let trash = f.sync(Some("Trash"), None, 500).await.upserts[0].key.clone();
    let inbox = f.first().await;

    assert!(f.run(Kind::RestoreFromTrash, &[trash], None).await.all_confirmed());
    assert!(f.run(Kind::Archive, &[find(&inbox, "Archive me").key.clone()], None).await.all_confirmed());
    assert!(f.run(Kind::ReportSpam, &[find(&inbox, "Spam").key.clone()], None).await.all_confirmed());

    let counts = ["Trash", "Archive", "Junk", "INBOX"].map(|b| f.server.uids(b).len());
    assert_eq!(counts, [0, 1, 1, 1]);
}

#[tokio::test]
async fn restoring_an_inbox_message_fails() {
    let f = Fixture::new().await;
    f.server.add("INBOX", message("A"));
    let result = f.run(Kind::RestoreFromTrash, &[f.key("A").await], None).await;
    assert_eq!(states(&result), [OperationState::Failed]);
    assert_eq!(f.server.uids("INBOX").len(), 1);
}

#[tokio::test]
async fn keys_of_several_folders_are_handled_and_an_old_uidvalidity_fails_only_its_keys() {
    let f = Fixture::new().await;
    let inbox = f.server.add("INBOX", message("Inbox"));
    let sent = f.server.add("Sent", message("Sent"));
    let keys = [
        f.key("Inbox").await,
        f.sync(Some("Sent"), None, 500).await.upserts[0].key.clone(),
        f.key_of(format!("INBOX\n1\n{inbox}")),
    ];

    let result = f.run(Kind::Flag, &keys, None).await;

    assert_eq!(states(&result), [OperationState::Confirmed, OperationState::Confirmed, OperationState::Failed]);
    assert_eq!(result.outcomes[2].error_code.as_deref(), Some("FolderChanged"));
    assert_eq!(f.server.flags("INBOX", inbox), ["\\Flagged"]);
    assert_eq!(f.server.flags("Sent", sent), ["\\Flagged"]);
}

#[tokio::test]
async fn a_missing_message_fails_and_the_others_succeed() {
    let f = Fixture::new().await;
    f.server.add("INBOX", message("A"));
    let missing = f.key_of(format!("INBOX\n{}\n4242", f.server.validity("INBOX")));
    let result = f.run(Kind::MarkRead, &[f.key("A").await, missing, f.key_of("nonsense".into())], None).await;
    assert_eq!(states(&result), [OperationState::Confirmed, OperationState::Failed, OperationState::Failed]);
    assert_eq!(result.outcomes[1].error_code.as_deref(), Some("NotFound"));
    assert_eq!(result.outcomes[2].error_code.as_deref(), Some("InvalidKey"));
}

#[tokio::test]
async fn permanent_deletion_expunges_only_the_selected_message() {
    let f = Fixture::new().await;
    let foreign = f.server.add_with("INBOX", message("Marked by another client"), &["\\Deleted"]);
    f.server.add("INBOX", message("Delete forever"));
    let result = f.run(Kind::DeletePermanently, &[f.key("Delete forever").await], None).await;
    assert!(result.all_confirmed());
    assert_eq!(f.server.uids("INBOX"), [foreign]);
    assert!(f.server.uids("Trash").is_empty());
    assert_eq!(f.server.plain_expunges(), 0);
}

// ----- Gmail: what an expunge does outside the Trash is a setting of the user, so messages are deleted there -----

fn gmail() -> ImapOptions {
    ImapOptions { gmail: true, ..Default::default() }
}

#[tokio::test]
async fn gmail_deletes_permanently_only_in_the_trash() {
    let f = Fixture::with(gmail()).await;
    // Messages other clients left behind in both folders stay.
    for n in 0..3 {
        f.server.add_with("Trash", message(&format!("Old {n}")), &["\\Deleted"]);
    }
    let foreign = f.server.add_with("INBOX", message("Marked by another client"), &["\\Deleted"]);
    f.server.add("INBOX", message("A"));
    f.server.add("INBOX", message("Stays"));
    f.server.add("INBOX", message("B"));
    let keys = [f.key("B").await, f.key("A").await];
    assert!(f.provider.capabilities().has(Caps::PERMANENT_DELETE));

    let result = f.run(Kind::DeletePermanently, &keys, None).await;

    assert!(result.all_confirmed(), "{result:?}");
    assert_eq!(f.server.uids("INBOX"), [foreign, 3]);
    assert_eq!(f.server.uids("Trash"), [1, 2, 3]);
    assert!(f.server.uids("Archive").is_empty());
    assert_eq!((f.server.count("UID MOVE"), f.server.count("UID EXPUNGE 4:5"), f.server.plain_expunges()), (1, 1, 0));
}

#[tokio::test]
async fn gmail_deletes_a_message_of_the_trash_where_it_is() {
    let f = Fixture::with(gmail()).await;
    f.server.add("Trash", message("Kept"));
    let uid = f.server.add("Trash", message("A"));
    let key = f.key_of(format!("Trash\n{}\n{uid}", f.server.validity("Trash")));
    f.first().await;
    assert!(f.run(Kind::DeletePermanently, &[key], None).await.all_confirmed());
    assert_eq!(f.server.uids("Trash"), [1]);
    assert_eq!(f.server.count("UID MOVE"), 0);
}

#[tokio::test]
async fn gmail_never_deletes_when_it_is_not_certain_which_messages_were_moved() {
    // Unreadable, a message that was not selected, too many, twice the same, another UIDVALIDITY of the Trash.
    for copyuid in ["nonsense", "1001 9 1", "1001 1:2 1:2", "1001 1,1 1,2", "7 1 2"] {
        let f = Fixture::with(ImapOptions { copyuid: Some(copyuid), ..gmail() }).await;
        f.server.add("Trash", message("Old"));
        f.server.add("INBOX", message("A"));
        let result = f.run(Kind::DeletePermanently, &[f.key("A").await], None).await;
        assert_eq!(states(&result), [OperationState::Failed], "{copyuid}");
        assert_eq!(result.outcomes[0].error_code.as_deref(), Some("MovedToTrash"), "{copyuid}");
        assert_eq!(f.server.uids("Trash"), [1, 2], "{copyuid}");
        assert!(f.server.flags("Trash", 1).is_empty() && f.server.flags("Trash", 2).is_empty());
        assert_eq!(f.server.count("UID EXPUNGE"), 0);
    }
}

#[tokio::test]
async fn gmail_reports_a_message_that_was_not_moved() {
    let f = Fixture::with(ImapOptions { omit_from_copyuid: Some(1), ..gmail() }).await;
    f.server.add("INBOX", message("A"));
    f.server.add("INBOX", message("B"));
    let result = f.run(Kind::DeletePermanently, &[f.key("A").await, f.key("B").await], None).await;
    assert_eq!(states(&result), [OperationState::Failed, OperationState::Confirmed]);
    assert_eq!(f.server.count("UID EXPUNGE 2"), 1);
}

#[tokio::test]
async fn gmail_says_when_the_deletion_ended_in_the_trash() {
    for (change, state, code) in [
        (ImapOptions { reject_uid_expunge: true, ..gmail() }, OperationState::Failed, Some("MovedToTrash")),
        (ImapOptions { drop_before: Some("SELECT \"Trash"), ..gmail() }, OperationState::Failed, Some("MovedToTrash")),
        (ImapOptions { drop_before: Some("UID EXPUNGE"), ..gmail() }, OperationState::Ambiguous, None),
        (ImapOptions { drop_after: Some("UID MOVE"), ..gmail() }, OperationState::Ambiguous, None),
    ] {
        let f = Fixture::with(change).await;
        f.server.add("INBOX", message("A"));
        let result = f.run(Kind::DeletePermanently, &[f.key("A").await], None).await;
        assert_eq!(states(&result), [state]);
        assert!(code.is_none() || result.outcomes[0].error_code.as_deref() == code);
        assert_eq!(f.server.uids("Trash"), [1]);
        assert_eq!(f.server.count("UID MOVE"), 1);
    }
}

#[tokio::test]
async fn gmail_without_move_or_trash_does_not_offer_permanent_deletion() {
    let f = Fixture::with(ImapOptions { move_: false, ..gmail() }).await;
    f.server.add("INBOX", message("A"));
    let key = f.key("A").await;
    assert!(!f.provider.capabilities().has(Caps::PERMANENT_DELETE));
    assert_eq!(states(&f.run(Kind::DeletePermanently, &[key], None).await), [OperationState::Rejected]);
    assert_eq!(f.server.uids("INBOX"), [1]);
}

#[tokio::test]
async fn moving_to_an_unknown_folder_fails() {
    let f = Fixture::new().await;
    f.server.add("INBOX", message("A"));
    let key = f.key("A").await;
    let result = f.run(Kind::MoveToFolder, std::slice::from_ref(&key), Some("Does/Not/Exist")).await;
    assert_eq!(states(&result), [OperationState::Failed]);
    let result = f.run(Kind::MoveToFolder, &[key], None).await;
    assert_eq!(states(&result), [OperationState::Rejected]);
    assert_eq!(f.server.uids("INBOX").len(), 1);
}

#[tokio::test]
async fn a_dropped_connection_is_opened_again_for_reading() {
    let f = Fixture::new().await;
    f.server.add("INBOX", message("A"));
    f.first().await;
    f.server.change(|o| (o.drop_only_once, o.drop_before) = (true, Some("EXAMINE")));
    assert_eq!(f.first().await.kind, SyncResultKind::CompleteSnapshot);
    assert_eq!(f.server.connections(), 2);

    // The number of attempts is limited.
    f.server.change(|o| (o.drop_only_once, o.drop_before) = (false, Some("EXAMINE")));
    let error = f.provider.synchronize(&SyncRequest::default(), &never()).await.unwrap_err();
    assert_eq!(error.category, Category::Network);
    assert_eq!(f.server.connections(), 3);
}

#[tokio::test]
async fn the_provider_works_again_after_a_disconnect() {
    let f = Fixture::new().await;
    f.first().await;
    f.provider.disconnect().await;
    assert_eq!(f.server.count("LOGOUT"), 1);
    f.first().await;
    assert_eq!(f.server.connections(), 2);
}

// ---------------------------------------------------------------- push (IDLE)

const LONG: Duration = Duration::from_secs(300);

async fn pushing(options: ImapOptions, provider: ProviderOptions) -> Fixture {
    let f = Fixture::configured(options, AccessMode::Manage, provider).await;
    assert!(f.provider.test_connection(&never()).await.unwrap().success);
    f
}

#[tokio::test]
async fn waiting_ends_when_something_changes_and_never_polls() {
    for change in 0..3 {
        let f = Fixture::new().await;
        let uid = f.server.add("INBOX", message("A"));
        f.server.add("INBOX", message("B"));
        f.provider.test_connection(&never()).await.unwrap();

        let (result, ()) = tokio::join!(f.wait(LONG), async {
            wait_until(|| f.server.received("IDLE")).await;
            let before = f.server.transcript().len();
            tokio::time::sleep(Duration::from_millis(300)).await;
            assert_eq!(f.server.transcript().len(), before);
            match change {
                0 => drop(f.server.add("INBOX", message("Pushed"))),
                1 => f.server.expunge("INBOX", uid),
                _ => f.server.set_flags("INBOX", uid, &["\\Seen"]),
            }
        });

        assert!(result.unwrap(), "{change}");
        assert_eq!(f.server.count("IDLE"), 1);
        // The same connection is used for the next wait, which has nothing new to report.
        let connections = f.server.connections();
        assert!(!f.wait(Duration::from_millis(100)).await.unwrap());
        assert_eq!(f.server.connections(), connections);
    }
}

#[tokio::test]
async fn a_change_between_two_waits_is_reported_at_once() {
    let f = pushing(ImapOptions::default(), options()).await;
    assert!(!f.wait(Duration::from_millis(100)).await.unwrap());
    f.server.add("INBOX", message("In between"));
    assert!(f.wait(LONG).await.unwrap());
    assert_eq!(f.server.count("IDLE"), 1);
}

#[tokio::test]
async fn waiting_ends_after_the_maximum_time() {
    let f = pushing(ImapOptions::default(), options()).await;
    assert!(!f.wait(Duration::from_millis(500)).await.unwrap());
}

#[tokio::test]
async fn without_idle_waiting_returns_at_once() {
    let f = pushing(ImapOptions { idle: false, ..Default::default() }, options()).await;
    assert!(!f.provider.capabilities().has(Caps::PUSH_NOTIFICATIONS));
    let started = Instant::now();
    assert!(!f.wait(LONG).await.unwrap());
    assert!(started.elapsed() < Duration::from_secs(5));
}

#[tokio::test]
async fn cancelling_ends_the_wait_and_operations_work_meanwhile() {
    let f = pushing(ImapOptions::default(), options()).await;
    f.server.add("INBOX", message("A"));
    let cancel = CancellationToken::new();
    let (result, ()) = tokio::join!(f.provider.wait_for_changes(None, LONG, &cancel), async {
        wait_until(|| f.server.received("IDLE")).await;
        assert_eq!(f.first().await.upserts.len(), 1);
        cancel.cancel();
    });
    assert!(result.unwrap_err().is_cancelled());
    assert_eq!(f.server.count("DONE"), 1);
}

#[tokio::test]
async fn a_disconnect_ends_the_wait() {
    let f = pushing(ImapOptions::default(), options()).await;
    let (result, ()) = tokio::join!(f.wait(LONG), async {
        wait_until(|| f.server.received("IDLE")).await;
        f.provider.disconnect().await;
    });
    assert!(result.unwrap_err().is_cancelled());
    assert!(!f.wait(Duration::from_millis(100)).await.unwrap());
}

#[tokio::test]
async fn idle_is_sent_again_after_every_refresh_interval() {
    let interval = ProviderOptions { idle_refresh_interval: Duration::from_millis(300), ..options() };
    let f = pushing(ImapOptions::default(), interval).await;
    assert!(!f.wait(Duration::from_millis(1200)).await.unwrap());
    assert!(f.server.count("IDLE") >= 3);
}

#[tokio::test]
async fn a_dead_connection_is_noticed_within_one_refresh_interval() {
    let provider = ProviderOptions {
        idle_refresh_interval: Duration::from_millis(300),
        idle_watchdog_grace: Duration::from_millis(700),
        ..options()
    };
    let f = pushing(ImapOptions { ignore_done: true, ..Default::default() }, provider).await;
    let started = Instant::now();

    let error = f.wait(2 * LONG).await.unwrap_err();

    assert_eq!(error.category, Category::Network);
    assert!(started.elapsed() < Duration::from_secs(10));
    // The next wait opens a new connection.
    f.server.change(|o| o.ignore_done = false);
    let connections = f.server.connections();
    assert!(!f.wait(Duration::from_millis(200)).await.unwrap());
    assert_eq!(f.server.connections(), connections + 1);
}

#[tokio::test]
async fn cancelling_a_dead_wait_ends_after_the_grace() {
    let f = pushing(ImapOptions { ignore_done: true, ..Default::default() }, options()).await;
    let cancel = CancellationToken::new();
    let started = Instant::now();
    let (result, ()) = tokio::join!(f.provider.wait_for_changes(None, LONG, &cancel), async {
        wait_until(|| f.server.received("IDLE")).await;
        cancel.cancel();
    });
    assert!(result.unwrap_err().is_cancelled());
    assert!(started.elapsed() < Duration::from_secs(30));
}

#[tokio::test]
async fn a_server_that_ends_idle_at_once_is_not_polled() {
    let f = pushing(ImapOptions { end_idle: true, ..Default::default() }, options()).await;
    assert_eq!(f.wait(LONG).await.unwrap_err().category, Category::Protocol);
    assert_eq!(f.server.count("IDLE"), 1);
}

// ---------------------------------------------------------------- hostile servers

const NOISE: &str = "* OK";

async fn assert_flood_is_refused(server: ImapOptions, password: &str) {
    let harness = Harness::with_password(password).await;
    let server = FakeImap::start(TlsMode::Implicit, server, None).await;
    let account = harness.account(MailProtocol::Imap, server.port, TransportSecurity::ImplicitTls);
    let provider = harness.provider(&account);
    let result = tokio::time::timeout(Duration::from_secs(10), async { provider.test_connection(&never()).await }).await;
    let result = result.expect("the client reads without end").unwrap();
    assert_eq!(result.error_category, Some(Category::LimitExceeded), "{:?}", result.detail);
}

#[tokio::test]
async fn endless_lines_before_and_during_the_sign_in_are_refused() {
    for command in ["CAPABILITY", "AUTHENTICATE"] {
        assert_flood_is_refused(ImapOptions { flood: Some((command, NOISE)), ..Default::default() }, PASSWORD).await;
    }
    let login = ImapOptions { flood: Some(("LOGIN", NOISE)), sasl_plain: false, ..Default::default() };
    assert_flood_is_refused(login, PASSWORD).await;
}

#[tokio::test]
async fn endless_lines_instead_of_the_agreement_to_a_literal_are_refused() {
    // Cannot be quoted, so it is sent as a literal.
    let literal = ImapOptions { flood_literal: Some(NOISE), sasl_plain: false, ..Default::default() };
    assert_flood_is_refused(literal, "p\u{e4}ssword").await;
}

#[tokio::test]
async fn endless_lines_instead_of_the_agreement_to_idle_are_refused() {
    let f = pushing(ImapOptions::default(), options()).await;
    f.server.change(|o| o.flood = Some(("IDLE", NOISE)));
    assert_eq!(f.wait(LONG).await.unwrap_err().category, Category::LimitExceeded);
    assert_eq!(f.server.count("IDLE"), 1);
}

#[tokio::test]
async fn endless_lines_with_a_response_code_are_refused() {
    let f = Fixture::with(ImapOptions { flood: Some(("LIST", "* OK [X] y")), ..Default::default() }).await;
    let request = SyncRequest { folder_id: None, cursor: None, initial_message_limit: 10 };
    let error = f.provider.synchronize(&request, &never()).await.unwrap_err();
    assert_eq!(error.category, Category::LimitExceeded);
}
