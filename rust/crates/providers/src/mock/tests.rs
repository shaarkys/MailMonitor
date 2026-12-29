//! Port of MockMailProviderTests plus a comparison with data the .NET provider produced.
use super::*;
use base64::{Engine, engine::general_purpose::STANDARD};
use chrono::{DateTime, TimeDelta, TimeZone, Utc};
use mailmonitor_core::accounts::AccessMode;
use mailmonitor_core::messages::{FolderKind, FolderRole, MessageSummary};
use mailmonitor_core::providers::MessageOperationKind as Op;
use sha2::{Digest, Sha256};
use uuid::Uuid;

struct ManualClock(Mutex<DateTime<Utc>>);
impl ManualClock {
    fn new() -> Arc<Self> {
        Arc::new(Self(Mutex::new(start())))
    }
    fn advance(&self, minutes: i64) {
        *self.0.lock().unwrap() += TimeDelta::minutes(minutes);
    }
}
impl Clock for ManualClock {
    fn now_utc(&self) -> DateTime<Utc> {
        *self.0.lock().unwrap()
    }
}

fn start() -> DateTime<Utc> {
    Utc.with_ymd_and_hms(2026, 12, 9, 12, 0, 0).unwrap()
}
fn fixed_id() -> AccountId {
    AccountId(Uuid::parse_str("0f8fad5b-d9cb-469f-a165-70867728950e").unwrap())
}
fn account(preset: Option<&str>) -> AccountSettings {
    let mut account = AccountSettings::new(fixed_id(), "Mock účet", MailProtocol::Mock);
    account.email_address = Some("me@example.test".into());
    account.preset_id = preset.map(str::to_owned);
    account
}
fn create(clock: &Arc<ManualClock>, preset: Option<&str>) -> MockProvider {
    MockProvider::new(&account(preset), clock.clone(), &MockProviderOptions::default()).unwrap()
}
fn provider() -> MockProvider {
    create(&ManualClock::new(), None)
}
fn none() -> CancellationToken {
    CancellationToken::new()
}

async fn sync(provider: &MockProvider, folder: Option<&str>, cursor: Option<&String>, limit: usize) -> SyncResult {
    try_sync(provider, folder, cursor, limit).await.unwrap()
}
async fn try_sync(
    provider: &MockProvider,
    folder: Option<&str>,
    cursor: Option<&String>,
    limit: usize,
) -> ProviderResult<SyncResult> {
    let request = SyncRequest { folder_id: folder.map(str::to_owned), cursor: cursor.cloned(), initial_message_limit: limit };
    provider.synchronize(&request, &none()).await
}
async fn inbox(provider: &MockProvider) -> SyncResult {
    sync(provider, None, None, 500).await
}
async fn since(provider: &MockProvider, folder: Option<&str>, result: &SyncResult) -> SyncResult {
    sync(provider, folder, result.next_cursor.as_ref(), 500).await
}
async fn all(provider: &MockProvider) -> Vec<MessageSummary> {
    let mut messages = vec![];
    for folder in ["inbox", "archive", "trash", "junk"] {
        messages.extend(sync(provider, Some(folder), None, 10_000).await.upserts);
    }
    messages
}
async fn run(provider: &MockProvider, kind: Op, keys: &[&MessageKey], target: Option<&str>) -> MessageOperationResult {
    let request = MessageOperationRequest {
        operation_id: Uuid::new_v4(),
        account_id: fixed_id(),
        kind,
        messages: keys.iter().map(|k| (*k).clone()).collect(),
        target_folder_id: target.map(str::to_owned),
    };
    provider.execute(&request, &none()).await.unwrap()
}
async fn download(provider: &MockProvider, key: &MessageKey) -> String {
    String::from_utf8(provider.download_raw_message(key, 10_000_000, &none()).await.unwrap()).unwrap()
}
fn hex(data: &[u8]) -> String {
    data.iter().map(|b| format!("{b:02x}")).collect()
}

/// One line per message, as the .NET provider was dumped with the same account and clock.
async fn dump(preset: &str) -> (usize, String, Vec<String>) {
    let clock = ManualClock::new();
    let provider = create(&clock, Some(preset));
    clock.advance(22);
    let flag = |b: Option<bool>| if b == Some(true) { "True" } else { "False" };
    let mut lines = vec![];
    for m in all(&provider).await {
        let raw = provider.download_raw_message(&m.key, 10_000_000, &none()).await.unwrap();
        lines.push(format!(
            "{}|{}|{}|{}|{}|{}|{}|{}|{}|{}\n",
            m.key.provider_message_id,
            m.folder_ids[0],
            m.subject,
            m.from.as_ref().unwrap().address,
            m.received_utc.unwrap().timestamp(),
            flag(m.is_read),
            flag(m.is_flagged),
            m.size_bytes.unwrap(),
            flag(m.has_attachments),
            hex(&Sha256::digest(&raw))
        ));
    }
    (lines.len(), hex(&Sha256::digest(lines.concat())), lines)
}

#[tokio::test]
async fn the_mailbox_equals_the_one_of_the_net_application() {
    assert_eq!(seed(fixed_id()), -934_929_878);
    let (count, hash, lines) = dump("mock").await;
    assert_eq!(count, 63);
    assert_eq!(
        lines[0],
        "a1796818860|inbox|Build succeeded: release #47981|ci@build.example.org|1796818860|False|False|1764|False|e42005f2247a34cfd277a5ab2f901dce7d370087f55f5f86455e03f82bc5f068\n"
    );
    assert_eq!(hash, "527ab27b444eb80d0f03261aa0fee4ee16b835f445055297f8795feb948132bc");
}

#[tokio::test]
async fn the_large_mailbox_equals_the_one_of_the_net_application() {
    let (count, hash, _) = dump("mock-large").await;
    assert_eq!(count, 5003);
    assert_eq!(hash, "4641cbf4dbeb081bd2165a78e099aa04c53633a0937d160e94b9a1c2a4a6621b");
}

#[tokio::test]
async fn same_account_same_mailbox_other_account_other_mailbox() {
    let first = all(&provider()).await;
    assert_eq!(first, all(&provider()).await);
    let mut other = account(None);
    other.id = AccountId::new_random();
    let other = MockProvider::new(&other, ManualClock::new(), &MockProviderOptions::default()).unwrap();
    let subjects = |messages: &[MessageSummary]| messages.iter().map(|m| m.subject.clone()).collect::<Vec<_>>();
    assert_ne!(subjects(&first), subjects(&all(&other).await));
}

#[tokio::test]
async fn initial_mailbox_has_realistic_synthetic_content() {
    let messages = all(&provider()).await;
    assert_eq!(messages.len(), 60);
    for m in &messages {
        assert_eq!(m.key.account_id, fixed_id());
        let domain = m.from.as_ref().unwrap().domain();
        let reserved = ["example.com", "example.org", "example.net"].iter().any(|d| domain == *d)
            || [".example.com", ".example.org", ".test", ".invalid"].iter().any(|d| domain.ends_with(d));
        assert!(reserved, "{domain}");
        let received = m.received_utc.unwrap();
        assert!(received >= start() - TimeDelta::days(31) && received <= start());
        assert!(m.size_bytes.is_some() && !m.size_is_approximate);
    }
    let any = |test: fn(&MessageSummary) -> bool| assert!(messages.iter().any(test));
    any(|m| m.is_read == Some(false));
    any(|m| m.is_read == Some(true));
    any(|m| m.is_flagged == Some(true));
    any(|m| m.has_attachments == Some(true));
    any(|m| m.subject.chars().any(|c| "ěščřžýáíéůúňťď".contains(c)));
    any(|m| m.subject.is_ascii());
    let sizes: std::collections::HashSet<_> = messages.iter().map(|m| m.size_bytes).collect();
    assert!(sizes.len() > 10);
    assert!(messages.iter().filter(|m| m.folder_ids[0] == "inbox").count() > messages.len() / 2);
}

#[tokio::test]
async fn folders_have_roles_and_counts() {
    let folders = provider().get_folders(&none()).await.unwrap();
    let roles: Vec<_> = folders.iter().map(|f| (f.id.as_str(), f.role)).collect();
    assert_eq!(
        roles,
        [
            ("inbox", FolderRole::Inbox),
            ("archive", FolderRole::Archive),
            ("trash", FolderRole::Trash),
            ("junk", FolderRole::Junk)
        ]
    );
    assert!(folders.iter().all(|f| f.kind == FolderKind::Folder));
    assert_eq!(folders.iter().filter_map(|f| f.total_count).sum::<u32>(), 60);
}

#[test]
fn capabilities_match_the_specification() {
    let provider = provider();
    let caps = provider.capabilities();
    assert!(!caps.has(Caps::PERMANENT_DELETE) && !caps.has(Caps::LABELS));
    assert!(caps.has(Caps::INCREMENTAL_SYNC | Caps::RAW_MIME | Caps::REPORTS_DELETIONS));
    let factory = MockProviderFactory::new(ManualClock::new(), MockProviderOptions::default());
    assert_eq!(factory.expected_capabilities(&account(None)), caps);
}

#[tokio::test]
async fn no_cursor_gives_a_complete_or_partial_listing() {
    let provider = provider();
    let complete = inbox(&provider).await;
    let partial = sync(&provider, None, None, 5).await;
    assert_eq!(complete.kind, SyncResultKind::CompleteSnapshot);
    assert_eq!(complete.complete_id_set.as_ref().unwrap().len(), complete.upserts.len());
    assert!(complete.upserts.iter().all(|m| m.folder_ids == ["inbox"]));
    assert_eq!(partial.kind, SyncResultKind::Partial);
    assert!(partial.complete_id_set.is_none());
    assert_eq!(partial.upserts, complete.upserts[..5]);
    assert!(complete.next_cursor.unwrap().starts_with("mock:v"));
    assert!(!complete.has_more);
}

#[tokio::test]
async fn new_mail_arrives_every_seven_minutes() {
    let clock = ManualClock::new();
    let provider = create(&clock, None);
    let snapshot = inbox(&provider).await;
    let nothing = since(&provider, None, &snapshot).await;
    clock.advance(6);
    let still_nothing = since(&provider, None, &snapshot).await;
    clock.advance(8);
    let two = since(&provider, None, &snapshot).await;
    assert_eq!(nothing.kind, SyncResultKind::Incremental);
    assert!(nothing.upserts.is_empty() && still_nothing.upserts.is_empty());
    assert_eq!(nothing.next_cursor, snapshot.next_cursor);
    assert_eq!(two.upserts.len(), 2);
    for m in &two.upserts {
        assert_eq!(m.is_read, Some(false));
        assert_eq!(m.folder_ids, ["inbox"]);
        assert!(m.received_utc.unwrap() > start());
    }
    assert!(since(&provider, None, &two).await.upserts.is_empty());
}

#[tokio::test]
async fn arrivals_of_later_instances_have_other_identities() {
    let clock = ManualClock::new();
    let first = create(&clock, None);
    clock.advance(7);
    let first_key = inbox(&first).await.upserts[0].key.clone();
    let second = create(&clock, None);
    clock.advance(7);
    let second_key = inbox(&second).await.upserts[0].key.clone();
    assert!(first_key.provider_message_id.starts_with('a'));
    assert_ne!(first_key, second_key);
}

#[tokio::test]
async fn invalid_cursors_are_reported() {
    let provider = provider();
    for cursor in ["garbage", "mock:v", "mock:v-1", "mock:v1", "mock:v99999999999999999", "mock:vabc"] {
        let result = sync(&provider, None, Some(&cursor.to_owned()), 500).await;
        assert_eq!(result.kind, SyncResultKind::CursorInvalid, "{cursor}");
        assert!(result.upserts.is_empty());
    }
    let clock = ManualClock::new();
    let old = inbox(&create(&clock, None)).await;
    clock.advance(1);
    assert_eq!(since(&create(&clock, None), None, &old).await.kind, SyncResultKind::CursorInvalid);
}

#[tokio::test]
async fn operations_change_the_mailbox_and_appear_in_the_next_synchronization() {
    let mut settings = account(None);
    settings.access_mode = AccessMode::Manage;
    let provider = MockProvider::new(&settings, ManualClock::new(), &MockProviderOptions::default()).unwrap();
    let listing = inbox(&provider).await;
    let trash = sync(&provider, Some("trash"), None, 500).await;
    let target = listing.upserts.iter().find(|m| m.is_read == Some(false)).unwrap().key.clone();
    let other = listing.upserts.iter().find(|m| m.key != target).unwrap().key.clone();
    assert!(run(&provider, Op::MarkRead, &[&target], None).await.all_confirmed());
    assert!(run(&provider, Op::MoveToTrash, &[&other], None).await.all_confirmed());

    let changes = since(&provider, None, &listing).await;
    assert_eq!(changes.upserts.len(), 1);
    assert_eq!(changes.upserts[0].is_read, Some(true));
    assert_eq!(changes.removed, std::slice::from_ref(&other));
    let trash_changes = since(&provider, Some("trash"), &trash).await;
    assert_eq!(trash_changes.upserts.len(), 1);
    assert_eq!(trash_changes.upserts[0].key, other);
    assert!(trash_changes.removed.is_empty());

    assert!(run(&provider, Op::RestoreFromTrash, &[&other], None).await.all_confirmed());
    let back = since(&provider, None, &changes).await;
    assert_eq!(back.upserts.len(), 1);
    assert_eq!(back.upserts[0].key, other);
}

#[tokio::test]
async fn moves_change_the_folder() {
    for (kind, folder) in [(Op::Archive, "archive"), (Op::ReportSpam, "junk"), (Op::MoveToTrash, "trash")] {
        let provider = provider();
        let key = inbox(&provider).await.upserts[0].key.clone();
        run(&provider, kind, &[&key], None).await;
        assert!(sync(&provider, Some(folder), None, 500).await.upserts.iter().any(|m| m.key == key));
    }
    let provider = provider();
    let key = inbox(&provider).await.upserts[0].key.clone();
    let invalid = run(&provider, Op::MoveToFolder, &[&key], Some("nope")).await;
    assert_eq!(invalid.outcomes[0].state, OperationState::Failed);
    assert!(run(&provider, Op::MoveToFolder, &[&key], Some("archive")).await.all_confirmed());
}

#[tokio::test]
async fn unsupported_operations_and_unknown_messages_fail_one_by_one() {
    let provider = provider();
    let key = inbox(&provider).await.upserts[0].key.clone();
    let unknown = MessageKey::new(fixed_id(), "does-not-exist");
    let foreign = MessageKey::new(AccountId::new_random(), key.provider_message_id.clone());
    let failed = |r: MessageOperationResult, n: usize| {
        assert_eq!(r.outcomes.len(), n);
        assert!(r.outcomes.iter().all(|o| o.state == OperationState::Failed));
    };
    failed(run(&provider, Op::DeletePermanently, &[&key], None).await, 1);
    failed(run(&provider, Op::Flag, &[&unknown, &foreign], None).await, 2);
    failed(run(&provider, Op::RestoreFromTrash, &[&key], None).await, 1);
    assert!(inbox(&provider).await.upserts.iter().any(|m| m.key == key));
    let error = try_sync(&provider, Some("missing"), None, 500).await.unwrap_err();
    assert_eq!(error.category, Category::NotFound);
}

#[tokio::test]
async fn raw_message_is_valid_mime() {
    let provider = provider();
    let message = all(&provider).await.into_iter().find(|m| !m.subject.is_ascii()).unwrap();
    let text = download(&provider, &message.key).await;
    assert_eq!(message.size_bytes, Some(text.len() as i64));
    assert!(text.is_ascii());
    assert!(!text.replace("\r\n", "").contains('\n'));
    for part in [
        "MIME-Version: 1.0\r\n",
        "multipart/alternative; boundary=",
        "Content-Type: text/plain; charset=utf-8",
        "Content-Type: text/html; charset=utf-8",
        "Subject: =?utf-8?B?",
        "\r\n\r\n",
        &format!("Message-ID: {}", message.internet_message_id.as_ref().unwrap()),
    ] {
        assert!(text.contains(part), "{part}");
    }
    assert!(text.split("\r\n").all(|line| line.len() <= 998));
    let parsed = mail_parser::MessageParser::default().parse(text.as_bytes()).unwrap();
    assert_eq!(parsed.subject(), Some(message.subject.as_str()));
}

#[tokio::test]
async fn hostile_message_has_pixel_deceptive_link_and_path_in_the_file_name() {
    let provider = provider();
    let messages = all(&provider).await;
    let hostile = messages.iter().find(|m| m.from.as_ref().unwrap().address.starts_with("security-alert@")).unwrap();
    let text = download(&provider, &hostile.key).await;
    assert_eq!(hostile.has_attachments, Some(true));
    assert!(text.contains("multipart/mixed"));
    assert!(text.contains(r#"filename="..\\..\\evil.exe""#));
    let part = &text[text.find("Content-Type: text/html; charset=utf-8").unwrap()..];
    let body = part.split("\r\n\r\n").nth(1).unwrap().split("\r\n--").next().unwrap();
    let html = String::from_utf8(STANDARD.decode(body.replace("\r\n", "")).unwrap()).unwrap();
    assert!(html.contains("<img src=\"https://tracker.example.invalid/pixel.gif"));
    assert!(html.contains("<a href=\"https://login.example-bank.invalid/verify\">https://www.example.com/account</a>"));
}

#[tokio::test]
async fn headers_and_download_limits() {
    let provider = provider();
    let message = all(&provider).await.remove(0);
    let headers = provider.get_headers(&message.key, &none()).await.unwrap();
    assert!(headers.iter().any(|(n, v)| n == "Message-ID" && Some(v) == message.internet_message_id.as_ref()));
    assert!(headers.iter().any(|(n, _)| n == "From"));
    assert!(!headers.iter().any(|(n, _)| n == "Content-Transfer-Encoding"));

    let limit = message.size_bytes.unwrap() as u64 - 1;
    let error = provider.download_raw_message(&message.key, limit, &none()).await.unwrap_err();
    assert_eq!(error.category, Category::LimitExceeded);
    let missing = MessageKey::new(fixed_id(), "zzz");
    let error = provider.download_raw_message(&missing, 1_000_000, &none()).await.unwrap_err();
    assert_eq!(error.category, Category::NotFound);
}

#[tokio::test]
async fn presets_select_the_behaviour() {
    let clock = ManualClock::new();
    let flaky = create(&clock, Some("mock-flaky"));
    let mut outcomes = vec![];
    for _ in 0..6 {
        outcomes.push(match try_sync(&flaky, None, None, 500).await {
            Ok(_) => true,
            Err(error) => {
                assert_eq!(error.category, Category::Network);
                false
            }
        });
    }
    assert_eq!(outcomes, [true, true, false, true, true, false]);

    let refused = create(&clock, Some("mock-auth-error"));
    assert_eq!(try_sync(&refused, None, None, 500).await.unwrap_err().category, Category::AuthenticationFailed);
    let test = refused.test_connection(&none()).await.unwrap();
    assert!(!test.success);
    assert_eq!(test.error_category, Some(Category::AuthenticationFailed));

    let large = create(&clock, Some("mock-large"));
    let folders = large.get_folders(&none()).await.unwrap();
    assert_eq!(folders.iter().filter_map(|f| f.total_count).sum::<u32>(), 5000);
    let listing = inbox(&large).await;
    assert_eq!((listing.kind, listing.upserts.len()), (SyncResultKind::Partial, 500));
}

#[tokio::test]
async fn many_changes_are_paged() {
    let provider = create(&ManualClock::new(), Some("mock-large"));
    let mut page = sync(&provider, None, None, 5000).await;
    let keys: Vec<_> = page.upserts.iter().take(450).map(|m| m.key.clone()).collect();
    run(&provider, Op::Flag, &keys.iter().collect::<Vec<_>>(), None).await;
    let (mut pages, mut changed) = (0, 0);
    loop {
        let next = since(&provider, None, &page).await;
        assert_ne!(next.next_cursor, page.next_cursor);
        pages += 1;
        changed += next.upserts.len();
        page = next;
        if !page.has_more {
            break;
        }
    }
    assert_eq!((pages, changed), (3, 450));
}

#[test]
fn factory_supports_only_the_mock_protocol() {
    let factory = MockProviderFactory::new(ManualClock::new(), MockProviderOptions::default());
    assert!(factory.supports(MailProtocol::Mock) && !factory.supports(MailProtocol::Imap));
    let mut imap = account(None);
    imap.protocol = MailProtocol::Imap;
    assert_eq!(factory.create(&imap).err().unwrap().category, Category::Configuration);
}

#[tokio::test(start_paused = true)]
async fn simulated_latency_and_cancellation() {
    let options = MockProviderOptions { simulated_latency: Duration::from_secs(2) };
    let provider = MockProvider::new(&account(None), ManualClock::new(), &options).unwrap();
    let begin = tokio::time::Instant::now();
    assert_eq!(inbox(&provider).await.kind, SyncResultKind::CompleteSnapshot);
    assert_eq!(begin.elapsed(), Duration::from_secs(2));
    let cancelled = none();
    cancelled.cancel();
    assert!(provider.synchronize(&SyncRequest::default(), &cancelled).await.unwrap_err().is_cancelled());
}
