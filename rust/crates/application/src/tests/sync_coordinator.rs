use crate::{
    error::{ApplicationError, ApplicationResult},
    internal::lock,
    sync::{
        BACKOFF_CAP, INBOX_SCOPE_ID, MAX_PAGES_PER_SCOPE, MAX_SERVER_RETRY_DELAY, MINIMUM_RETRY_DELAY, PUSH_COALESCE_INTERVAL,
        SyncCompleted, SyncCoordinator, SyncCycleProcessor, SyncCycleReport, add_clamped, compute_backoff, format_last_error,
        has_missing_folders, try_parse_last_error,
    },
    testing::*,
};
use async_trait::async_trait;
use mailmonitor_core::{
    accounts::{AccountConnectionState as St, AccountId, AccountRuntimeStatus, AccountSettings, AuthenticationStatus as Auth},
    messages::MessageKey,
    providers::{
        ProviderCapabilities as C, ProviderError, ProviderErrorCategory as E, ProviderResult, SyncRequest, SyncResult,
        SyncResultKind as Kind,
    },
    storage::MailboxCache,
};
use std::{
    sync::{
        Arc, Mutex, Weak,
        atomic::{AtomicBool, AtomicUsize, Ordering::SeqCst},
    },
    time::Duration,
};
use tokio::sync::Semaphore;
use tokio_util::sync::CancellationToken;

struct Fixture {
    w: World,
    coordinator: Arc<SyncCoordinator>,
    completed: Recorder<Arc<SyncCompleted>>,
    statuses: Recorder<AccountRuntimeStatus>,
}
impl Fixture {
    fn new() -> Self {
        let w = World::new(FactoryMode::PerAccount);
        let coordinator = w.coordinator();
        let completed = Recorder::new(w.events.subscribe_sync_completed());
        let statuses = Recorder::new(w.events.subscribe_status_changed());
        Self { w, coordinator, completed, statuses }
    }
    /// A world with one account.
    fn with_account(change: impl FnOnce(&mut AccountSettings)) -> (Self, AccountSettings, Arc<FakeMailProvider>) {
        let f = Self::new();
        let account = f.add_account(change);
        let provider = f.w.provider(account.id);
        (f, account, provider)
    }
    fn add_account(&self, change: impl FnOnce(&mut AccountSettings)) -> AccountSettings {
        let account = with(&mock_account("Mock"), change);
        self.w.store.edit(|c| c.accounts.push(account.clone()));
        account
    }
    async fn refresh(&self, account: AccountId) {
        self.coordinator.refresh(Some(account), &ct()).await.unwrap();
    }
    async fn refresh_all(&self) {
        self.coordinator.refresh(None, &ct()).await.unwrap();
    }
    async fn reload(&self) {
        self.coordinator.reload_accounts(&ct()).await.unwrap();
    }
    fn status(&self, account: AccountId) -> AccountRuntimeStatus {
        self.w.cache.status(account).expect("a status")
    }
    fn single_completed(&self) -> Arc<SyncCompleted> {
        assert_eq!(self.completed.count(), 1);
        self.completed.last()
    }
    fn cursor(&self, account: AccountId, scope: &str) -> Option<String> {
        self.w.cache.peek_cursor(account, scope)
    }
}
fn folders(ids: &[&str]) -> Vec<String> {
    ids.iter().map(|id| id.to_string()).collect()
}
fn network_error(_: SyncRequest) -> ProviderResult<SyncResult> {
    Err(failure(E::Network, "Down."))
}
fn is_released(provider: &FakeMailProvider) -> bool {
    provider.is_disconnected()
}

#[tokio::test(start_paused = true)]
async fn refresh_runs_cycle_persists_status_and_schedules_next_run_after_poll_interval() {
    let (f, account, provider) = Fixture::with_account(|_| {});
    let id = account.id;
    provider.on_sync(move |_| Ok(snapshot(id, "c1", &["m1", "m2"])));
    f.refresh(id).await;

    let completed = f.single_completed();
    assert!(completed.success && completed.was_initial_sync);
    assert_eq!(completed.newly_discovered.len(), 2);
    let start = start_time();
    let expected = AccountRuntimeStatus {
        state: St::Idle,
        authentication: Auth::Valid,
        last_attempt_utc: Some(start),
        last_success_utc: Some(start),
        next_scheduled_utc: Some(start + account.poll_interval),
        ..AccountRuntimeStatus::new(id)
    };
    assert_eq!(f.status(id), expected);
    assert!(f.statuses.all().iter().any(|s| s.state == St::Synchronizing));
    assert_eq!(f.cursor(id, INBOX_SCOPE_ID).as_deref(), Some("c1"));
    assert_eq!(f.w.registry.open_leases(), 0);
    let requests = provider.sync_requests();
    assert_eq!(requests.len(), 1);
    assert_eq!((&requests[0].folder_id, &requests[0].cursor, requests[0].initial_message_limit), (&None, &None, 500));
}

#[tokio::test(start_paused = true)]
async fn second_cycle_is_incremental_and_only_its_unread_discoveries_are_new() {
    let (f, account, provider) = Fixture::with_account(|_| {});
    let id = account.id;
    provider.on_sync(move |_| Ok(snapshot(id, "c1", &["m1"])));
    f.refresh(id).await;
    provider.on_sync(move |_| {
        let mut result = page(Kind::Incremental, id, &["m2", "m3"], Some("c2"), false);
        result.upserts[1].is_read = Some(true);
        Ok(result)
    });
    advance(minutes(5)).await;
    f.refresh(id).await;

    assert_eq!(provider.cursors()[1].as_deref(), Some("c1"));
    let second = f.completed.last();
    assert!(!second.was_initial_sync);
    assert_eq!(second.newly_discovered, [key(id, "m2"), key(id, "m3")]);
    // Neither the initial listing nor a message another client already read is new.
    assert_eq!(["m1", "m2", "m3"].map(|m| f.w.cache.local(&key(id, m)).is_new), [false, true, false]);
}

#[tokio::test(start_paused = true)]
async fn monitored_folders_are_synchronized_as_separate_scopes() {
    let (f, account, provider) = Fixture::with_account(|a| a.monitored_folders = folders(&["inbox-id", "news", "news"]));
    let id = account.id;
    provider.on_sync(move |r| {
        let folder = r.folder_id.unwrap();
        Ok(snapshot(id, &format!("c-{folder}"), &[&format!("{folder}-1")]))
    });
    f.refresh(id).await;
    assert_eq!(provider.synced_folders(), [Some("inbox-id".to_owned()), Some("news".to_owned())]);
    assert_eq!(f.cursor(id, "news").as_deref(), Some("c-news"));
    assert_eq!(f.single_completed().newly_discovered.len(), 2);
}

#[tokio::test(start_paused = true)]
async fn invalid_cursor_triggers_exactly_one_controlled_full_resync() {
    let (f, account, provider) = Fixture::with_account(|_| {});
    let id = account.id;
    f.w.cache.set_cursor(id, INBOX_SCOPE_ID, "stale");
    provider.on_sync(move |r| match r.cursor.as_deref() {
        Some("stale") => Ok(SyncResult::new(Kind::CursorInvalid)),
        _ => Ok(snapshot(id, "fresh", &["m1"])),
    });
    f.refresh(id).await;
    assert_eq!(provider.cursors(), [Some("stale".to_owned()), None]);
    assert_eq!(f.cursor(id, INBOX_SCOPE_ID).as_deref(), Some("fresh"));
    assert!(f.w.cache.applied().contains(&Kind::CursorInvalid));
    let completed = f.single_completed();
    // Re-keyed messages (e.g. after an IMAP UIDVALIDITY change) must not be announced as new mail.
    assert!(completed.success && completed.was_initial_sync);
    assert_eq!(completed.discovered_by_initial_sync, [key(id, "m1")]);
}

#[tokio::test(start_paused = true)]
async fn invalid_cursor_resync_interrupted_after_first_page_stays_initial_in_the_next_cycle() {
    let (f, account, provider) = Fixture::with_account(|_| {});
    let (id, continued) = (account.id, AtomicUsize::new(0));
    f.w.cache.set_cursor(id, INBOX_SCOPE_ID, "stale");
    provider.on_sync(move |r| match r.cursor.as_deref() {
        Some("stale") => Ok(SyncResult::new(Kind::CursorInvalid)),
        None => Ok(page(Kind::Partial, id, &["m1"], Some("page2"), true)),
        _ if continued.fetch_add(1, SeqCst) == 0 => Err(failure(E::Network, "connection reset")),
        _ => Ok(snapshot(id, "done", &["m2"])),
    });
    f.refresh(id).await;
    f.refresh(id).await;
    let completed = f.completed.all();
    assert_eq!(completed.len(), 2);
    assert!(!completed[0].success && completed[1].success);
    assert_eq!(completed[0].discovered_by_initial_sync, [key(id, "m1")]);
    // The second cycle continues the interrupted resync; its discoveries are still "initial".
    assert_eq!(completed[1].discovered_by_initial_sync, [key(id, "m2")]);
}

#[tokio::test(start_paused = true)]
async fn invalid_cursor_again_after_full_resync_fails_instead_of_looping() {
    let (f, account, provider) = Fixture::with_account(|_| {});
    f.w.cache.set_cursor(account.id, INBOX_SCOPE_ID, "stale");
    provider.on_sync(|_| Ok(SyncResult::new(Kind::CursorInvalid)));
    f.refresh(account.id).await;
    assert_eq!(provider.sync_count(), 2);
    let status = f.status(account.id);
    assert_eq!(status.state, St::Error);
    assert!(status.last_error.unwrap().starts_with("Protocol:"));
    assert!(!f.single_completed().success);
}

#[tokio::test(start_paused = true)]
async fn has_more_follows_next_cursor_until_done() {
    let (f, account, provider) = Fixture::with_account(|_| {});
    let id = account.id;
    provider.on_sync(move |r| {
        Ok(match r.cursor.as_deref() {
            None => page(Kind::Partial, id, &["m1"], Some("p1"), true),
            Some("p1") => page(Kind::Incremental, id, &["m2"], Some("p2"), true),
            _ => page(Kind::Incremental, id, &["m3"], Some("done"), false),
        })
    });
    f.refresh(id).await;
    assert_eq!(provider.cursors(), [None, Some("p1".to_owned()), Some("p2".to_owned())]);
    assert_eq!(f.single_completed().newly_discovered.len(), 3);
    assert_eq!(f.cursor(id, INBOX_SCOPE_ID).as_deref(), Some("done"));
}

#[tokio::test(start_paused = true)]
async fn endless_paging_is_bounded_per_cycle() {
    let (f, account, provider) = Fixture::with_account(|_| {});
    let (id, pages) = (account.id, AtomicUsize::new(0));
    provider.on_sync(move |_| Ok(page(Kind::Incremental, id, &[], Some(&format!("p{}", pages.fetch_add(1, SeqCst))), true)));
    f.refresh(id).await;
    assert_eq!(provider.sync_count(), MAX_PAGES_PER_SCOPE);
    assert!(f.single_completed().success);
}

#[tokio::test(start_paused = true)]
async fn has_more_without_new_cursor_is_a_protocol_error() {
    let (f, account, provider) = Fixture::with_account(|_| {});
    let id = account.id;
    f.w.cache.set_cursor(id, INBOX_SCOPE_ID, "same");
    provider.on_sync(move |r| Ok(page(Kind::Incremental, id, &[], r.cursor.as_deref(), true)));
    f.refresh(id).await;
    assert_eq!(provider.sync_count(), 1);
    assert!(f.status(id).last_error.unwrap().starts_with("Protocol:"));
}

#[tokio::test(start_paused = true)]
async fn transient_errors_back_off_exponentially_with_jitter_and_honour_retry_after() {
    let (f, account, provider) = Fixture::with_account(|_| {});
    let (id, start) = (account.id, start_time());
    provider.on_sync(|_| Err(failure(E::Network, "Connection reset.")));
    f.refresh(id).await;
    let first = f.status(id);
    f.refresh(id).await;
    let second = f.status(id);
    provider.on_sync(|_| Err(ProviderError { retry_after: Some(minutes(10)), ..failure(E::Throttled, "Too many requests.") }));
    f.refresh(id).await;
    let third = f.status(id);

    // The jitter is fixed at 0.5: 30 s * 2^(n-1) * 0.5.
    assert_eq!((first.state, first.consecutive_failures), (St::Error, 1));
    assert_eq!(first.next_scheduled_utc, Some(start + Duration::from_secs(15)));
    assert_eq!(first.last_error.as_deref(), Some("Network: Connection reset."));
    assert_eq!((second.consecutive_failures, second.next_scheduled_utc), (2, Some(start + Duration::from_secs(30))));
    assert_eq!((third.next_scheduled_utc, third.authentication), (Some(start + minutes(10)), Auth::Unknown));
    assert!(f.completed.all().iter().all(|c| !c.success));
}

#[tokio::test(start_paused = true)]
async fn success_after_failures_resets_failure_counter_and_error() {
    let (f, account, provider) = Fixture::with_account(|_| {});
    let id = account.id;
    provider.on_sync(network_error);
    f.refresh(id).await;
    provider.on_sync(move |_| Ok(snapshot(id, "c1", &[])));
    f.refresh(id).await;
    let status = f.status(id);
    assert_eq!((status.consecutive_failures, status.last_error, status.state), (0, None, St::Idle));
}

#[tokio::test(start_paused = true)]
async fn non_retryable_errors_set_status_and_back_off_for_a_long_time() {
    for (category, expected) in [
        (E::AuthenticationFailed, Auth::InteractionRequired),
        (E::PolicyBlocked, Auth::BlockedByPolicy),
        (E::CredentialStoreUnavailable, Auth::CredentialStoreUnavailable),
        (E::TlsFailure, Auth::Unknown),
        (E::Configuration, Auth::Unknown),
    ] {
        let (f, account, provider) = Fixture::with_account(|_| {});
        provider.on_sync(move |_| Err(failure(category, "Rejected.")));
        f.refresh(account.id).await;
        let status = f.status(account.id);
        assert_eq!((status.state, status.authentication), (St::Error, expected));
        assert_eq!(status.next_scheduled_utc, Some(start_time() + minutes(30)));
        assert!(status.last_error.unwrap().starts_with(&format!("{category:?}:")));
    }
}

#[tokio::test(start_paused = true)]
async fn non_retryable_error_uses_poll_interval_when_longer_than_thirty_minutes() {
    let (f, account, provider) = Fixture::with_account(|a| a.poll_interval = minutes(120));
    provider.on_sync(|_| Err(failure(E::AuthenticationFailed, "Bad password.")));
    f.refresh(account.id).await;
    assert_eq!(f.status(account.id).next_scheduled_utc, Some(start_time() + minutes(120)));
}

#[tokio::test(start_paused = true)]
async fn a_panicking_provider_is_sanitized_and_backs_off() {
    let (f, account, provider) = Fixture::with_account(|_| {});
    provider.on_sync(|_| panic!("server said: password=hunter2"));
    f.refresh(account.id).await;
    let status = f.status(account.id);
    assert_eq!(status.state, St::Error);
    assert_eq!(status.last_error.as_deref(), Some("Unknown: Unexpected error (panic)."));
    assert_eq!(status.next_scheduled_utc, Some(start_time() + Duration::from_secs(15)));
}

#[tokio::test(start_paused = true)]
async fn missing_provider_factory_is_a_configuration_error() {
    let (f, account, _) = Fixture::with_account(|_| {});
    f.w.factory.is_failing.store(true, SeqCst);
    f.refresh(account.id).await;
    assert!(f.status(account.id).last_error.unwrap().starts_with("Configuration:"));
}

#[tokio::test(start_paused = true)]
async fn messages_applied_before_a_failure_are_still_reported_as_initial() {
    let (f, account, provider) = Fixture::with_account(|a| a.monitored_folders = folders(&["a", "b"]));
    let id = account.id;
    provider
        .on_sync(move |r| if r.folder_id.as_deref() == Some("a") { Ok(snapshot(id, "ca", &["m1"])) } else { network_error(r) });
    f.refresh(id).await;
    let completed = f.single_completed();
    assert!(!completed.success && completed.was_initial_sync);
    assert_eq!(completed.newly_discovered, [key(id, "m1")]);
    assert_eq!(completed.discovered_by_initial_sync, [key(id, "m1")]);
    assert_eq!(completed.error.as_deref(), Some("Network: Down."));
}

#[tokio::test(start_paused = true)]
async fn missing_selected_folder_is_skipped_and_named_until_it_is_back() {
    let (f, account, provider) = Fixture::with_account(|a| a.monitored_folders = folders(&["gone", "a"]));
    let (id, exists) = (account.id, Arc::new(AtomicBool::new(false)));
    let present = exists.clone();
    provider.on_sync(move |r| {
        let folder = r.folder_id.unwrap();
        if folder == "a" || present.load(SeqCst) {
            Ok(snapshot(id, &format!("c-{folder}"), &[&format!("m-{folder}")]))
        } else {
            Err(failure(E::NotFound, "No such folder."))
        }
    });
    f.refresh(id).await;
    let completed = f.single_completed();
    assert!(completed.success);
    assert_eq!(completed.newly_discovered, [key(id, "m-a")]);
    let status = f.status(id);
    assert_eq!((status.state, status.consecutive_failures), (St::Idle, 0));
    assert!(has_missing_folders(&status));

    exists.store(true, SeqCst);
    f.refresh(id).await;
    let status = f.status(id);
    assert_eq!(status.last_error, None);
    assert!(!has_missing_folders(&status));
}

#[tokio::test(start_paused = true)]
async fn other_folder_failures_still_fail_the_check() {
    for (category, second) in [(E::NotFound, "y"), (E::Network, "a"), (E::Protocol, "a"), (E::AuthenticationFailed, "a")] {
        let (f, account, provider) = Fixture::with_account(|a| a.monitored_folders = folders(&["x", second]));
        let id = account.id;
        provider.on_sync(move |r| match r.folder_id.as_deref() {
            Some("a") => Ok(snapshot(id, "ca", &["m1"])),
            _ => Err(failure(category, "No.")),
        });
        f.refresh(id).await;
        assert!(!f.single_completed().success);
        let status = f.status(id);
        assert_eq!(status.state, St::Error);
        assert!(!has_missing_folders(&status));
    }
}

#[tokio::test(start_paused = true)]
async fn push_waits_on_a_folder_that_exists() {
    let (f, account, provider) = Fixture::with_account(|a| a.monitored_folders = folders(&["gone", "a"]));
    let (id, pushed) = (account.id, Arc::new(Mutex::new(None)));
    provider.set_capabilities(C::PUSH_NOTIFICATIONS);
    provider.on_sync(move |r| match r.folder_id.as_deref() {
        Some("a") => Ok(snapshot(id, "ca", &["m1"])),
        _ => Err(failure(E::NotFound, "No such folder.")),
    });
    let seen = pushed.clone();
    provider.on_push(move |(folder, _), cancel| {
        *lock(&seen) = folder;
        async move { or_cancel(&cancel, std::future::pending()).await }
    });
    f.coordinator.start();
    until("the push wait", || lock(&pushed).is_some()).await;
    assert_eq!(lock(&pushed).as_deref(), Some("a"));
    f.coordinator.stop().await;
}

#[tokio::test(start_paused = true)]
async fn paged_initial_listing_stays_initial_across_a_failed_page_and_the_next_cycle() {
    let (f, account, provider) = Fixture::with_account(|_| {});
    let (id, attempts) = (account.id, AtomicUsize::new(0));
    provider.on_sync(move |r| match r.cursor.as_deref() {
        None => Ok(page(Kind::Partial, id, &["m1"], Some("p1"), true)),
        Some("p1") if attempts.fetch_add(1, SeqCst) == 0 => network_error(r),
        Some("p1") => Ok(page(Kind::Partial, id, &["m2"], Some("done"), false)),
        _ => Ok(page(Kind::Incremental, id, &["m3"], Some("later"), false)),
    });
    for _ in 0..3 {
        f.refresh(id).await;
    }
    let cursors: Vec<_> = provider.cursors().into_iter().map(Option::unwrap_or_default).collect();
    assert_eq!(cursors, ["", "p1", "p1", "done"]);
    let completed = f.completed.all();
    assert_eq!(completed[0].discovered_by_initial_sync, [key(id, "m1")]);
    assert!(completed[1].was_initial_sync);
    assert_eq!(completed[1].discovered_by_initial_sync, [key(id, "m2")]);
    assert!(!completed[2].was_initial_sync && completed[2].discovered_by_initial_sync.is_empty());
    assert_eq!(completed[2].newly_discovered, [key(id, "m3")]);
    assert_eq!(f.cursor(id, INBOX_SCOPE_ID).as_deref(), Some("later"));
}

#[tokio::test(start_paused = true)]
async fn folder_added_later_is_initial_while_existing_scopes_report_new_mail() {
    let (f, account, provider) = Fixture::with_account(|a| a.monitored_folders = folders(&["a"]));
    let id = account.id;
    provider.on_sync(move |r| {
        let folder = r.folder_id.unwrap();
        Ok(match r.cursor.as_deref() {
            None => snapshot(id, &format!("c-{folder}"), &[&format!("old-{folder}")]),
            cursor => page(Kind::Incremental, id, &[&format!("new-{folder}")], cursor, false),
        })
    });
    f.refresh(id).await;
    f.w.set_accounts(&[with(&account, |a| a.monitored_folders = folders(&["a", "b"]))]);
    f.reload().await;
    f.refresh(id).await;
    let second = f.completed.last();
    assert!(second.was_initial_sync);
    assert_eq!(second.newly_discovered, [key(id, "new-a"), key(id, "old-b")]);
    assert_eq!(second.discovered_by_initial_sync, [key(id, "old-b")]);
}

#[tokio::test(start_paused = true)]
async fn provider_without_cursor_is_initial_only_once() {
    let (f, account, provider) = Fixture::with_account(|_| {});
    let (id, calls) = (account.id, AtomicUsize::new(0));
    provider.on_sync(move |_| Ok(page(Kind::Partial, id, &[&format!("m{}", calls.fetch_add(1, SeqCst))], None, false)));
    f.refresh(id).await;
    f.refresh(id).await;
    assert_eq!(provider.cursors(), [None, None]);
    let completed = f.completed.all();
    assert!(completed[0].was_initial_sync && !completed[1].was_initial_sync);
    assert!(completed[1].discovered_by_initial_sync.is_empty());
}

#[derive(Default)]
struct RecordingProcessor {
    reports: Mutex<Vec<SyncCycleReport>>,
}
#[async_trait]
impl SyncCycleProcessor for RecordingProcessor {
    async fn process_cycle(&self, report: &SyncCycleReport, _: &CancellationToken) -> ApplicationResult<()> {
        lock(&self.reports).push(report.clone());
        Ok(())
    }
}

#[tokio::test(start_paused = true)]
async fn cancelled_cycle_reports_messages_committed_before_the_cancellation() {
    let (f, account, provider) = Fixture::with_account(|a| a.monitored_folders = folders(&["a", "b"]));
    let id = account.id;
    f.refresh(id).await;
    let processor = Arc::new(RecordingProcessor::default());
    let weak: Weak<dyn SyncCycleProcessor> = Arc::downgrade(&processor) as Weak<_>;
    let _registration = f.w.events.add_cycle_processor(weak);
    let cancellation = ct();
    let source = cancellation.clone();
    provider.on_sync(move |r| {
        if r.folder_id.as_deref() == Some("a") {
            return Ok(page(Kind::Incremental, id, &["m1"], Some("c2"), false));
        }
        source.cancel();
        Err(ProviderError::cancelled())
    });
    assert!(matches!(f.coordinator.refresh(Some(id), &cancellation).await, Err(ApplicationError::Cancelled)));

    let cancelled = f.completed.last();
    assert_eq!((cancelled.success, &cancelled.error), (false, &None));
    assert_eq!(cancelled.newly_discovered, [key(id, "m1")]);
    assert!(cancelled.discovered_by_initial_sync.is_empty());
    assert_ne!(f.status(id).state, St::Synchronizing);
    // Cycle processors (rules) get the committed messages as a failed report, so they can defer server actions.
    let reports = lock(&processor.reports).clone();
    assert_eq!(reports.len(), 1);
    assert!(!reports[0].success);
    assert_eq!(reports[0].newly_discovered, [key(id, "m1")]);
}

#[tokio::test(start_paused = true)]
async fn huge_retry_after_is_clamped_and_does_not_overflow() {
    let (f, account, provider) = Fixture::with_account(|_| {});
    provider.on_sync(|_| Err(ProviderError { retry_after: Some(Duration::MAX), ..failure(E::Throttled, "Slow down.") }));
    f.refresh(account.id).await;
    let status = f.status(account.id);
    assert_eq!((status.state, status.next_scheduled_utc), (St::Error, Some(start_time() + MAX_SERVER_RETRY_DELAY)));
}

#[test]
fn last_error_can_be_parsed_back_into_category_and_detail() {
    for (text, expected) in [
        (Some("Network: Connection reset."), Some((E::Network, "Connection reset."))),
        (Some("AuthenticationFailed: Bad: password"), Some((E::AuthenticationFailed, "Bad: password"))),
        (Some("5: numeric"), None),
        (Some("NoSuchCategory: x"), None),
        (Some("no separator"), None),
        (Some(""), None),
        (None, None),
    ] {
        assert_eq!(try_parse_last_error(text), expected.map(|(c, d)| (c, d.to_owned())));
    }
    let formatted = format_last_error(E::TlsFailure, "Certificate rejected.");
    assert_eq!(try_parse_last_error(Some(&formatted)), Some((E::TlsFailure, "Certificate rejected.".to_owned())));
}

#[test]
fn last_error_is_sanitized_and_bounded() {
    let formatted = format_last_error(E::Protocol, &format!("line1\r\nline2\0{}", "x".repeat(1000)));
    assert!(formatted.starts_with("Protocol: line1line2"));
    assert!(!formatted.contains('\n'));
    assert!(formatted.len() < 400);
}

#[test]
fn delays_are_bounded() {
    let start = start_time();
    assert_eq!(add_clamped(start, Duration::MAX).format("%Y-%m-%d").to_string(), "9999-12-31");
    assert_eq!(add_clamped(start, minutes(1)), start + minutes(1));
    assert_eq!(compute_backoff(50, 1.0), BACKOFF_CAP);
    assert_eq!(compute_backoff(3, 0.0), MINIMUM_RETRY_DELAY);
    assert_eq!(compute_backoff(1, 1.0), Duration::from_secs(30));
    assert_eq!(compute_backoff(3, 1.0), Duration::from_secs(120));
}

#[tokio::test(start_paused = true)]
async fn persisted_backoff_is_kept_across_restarts() {
    let (f, account, _) = Fixture::with_account(|_| {});
    let retry_at = start_time() + minutes(25);
    let persisted = AccountRuntimeStatus {
        state: St::Error,
        last_attempt_utc: Some(start_time() - minutes(5)),
        next_scheduled_utc: Some(retry_at),
        consecutive_failures: 1,
        last_error: Some("AuthenticationFailed: Rejected.".to_owned()),
        ..AccountRuntimeStatus::new(account.id)
    };
    f.w.cache.set_status(&persisted).await.unwrap();
    f.reload().await;
    let status = f.status(account.id);
    assert_eq!((status.next_scheduled_utc, status.state, status.consecutive_failures), (Some(retry_at), St::Error, 1));
}

#[tokio::test(start_paused = true)]
async fn persisted_schedule_far_in_the_future_is_capped_after_a_clock_jump() {
    let (f, account, _) = Fixture::with_account(|_| {});
    let far = Some(start_time() + minutes(30 * 24 * 60));
    let persisted = AccountRuntimeStatus {
        last_attempt_utc: far,
        next_scheduled_utc: far,
        consecutive_failures: 1,
        ..AccountRuntimeStatus::new(account.id)
    };
    f.w.cache.set_status(&persisted).await.unwrap();
    f.reload().await;
    assert!(f.status(account.id).next_scheduled_utc.unwrap() <= start_time() + MAX_SERVER_RETRY_DELAY);
}

#[tokio::test(start_paused = true)]
async fn removed_account_data_committed_by_a_running_cycle_is_deleted_after_the_worker_stops() {
    let (f, account, provider) = Fixture::with_account(|_| {});
    let (id, release) = (account.id, Arc::new(Semaphore::new(0)));
    let waiting = release.clone();
    // The provider ignores cancellation, like a server round trip that is already in flight.
    provider.on_sync_async(move |_, _| {
        let waiting = waiting.clone();
        async move {
            waiting.acquire().await.unwrap().forget();
            Ok(snapshot(id, "c1", &["m1"]))
        }
    });
    let spawn_refresh = f.coordinator.clone();
    let refresh = tokio::spawn(async move { spawn_refresh.refresh(Some(id), &ct()).await });
    until("the cycle", || provider.sync_count() == 1).await;

    // The account service deleted the account and its data; now the coordinator reloads.
    f.w.set_accounts(&[]);
    f.w.cache.delete_account_data(id).await.unwrap();
    let spawn_reload = f.coordinator.clone();
    let reload = tokio::spawn(async move { spawn_reload.reload_accounts(&ct()).await });
    settle().await;
    release.add_permits(1);
    reload.await.unwrap().unwrap();
    // Acceptable: the cycle may observe the worker's cancellation.
    assert!(matches!(refresh.await.unwrap(), Ok(()) | Err(ApplicationError::Cancelled)));

    assert_eq!(f.w.cache.message_count(), 0);
    assert_eq!(f.cursor(id, INBOX_SCOPE_ID), None);
    assert_eq!(f.w.cache.status(id), None);
    assert!(is_released(&provider));
}

#[tokio::test(start_paused = true)]
async fn concurrent_refreshes_of_one_account_never_overlap() {
    let (f, account, provider) = Fixture::with_account(|_| {});
    let (id, gate) = (account.id, CancellationToken::new());
    let opened = gate.clone();
    provider.on_sync_async(move |_, cancel| {
        let opened = opened.clone();
        async move {
            or_cancel(&cancel, opened.cancelled()).await?;
            Ok(snapshot(id, "c1", &[]))
        }
    });
    let refreshes = [(); 2].map(|()| {
        let coordinator = f.coordinator.clone();
        tokio::spawn(async move { coordinator.refresh(Some(id), &ct()).await })
    });
    until("first cycle started", || provider.sync_count() == 1).await;
    settle().await;
    assert_eq!(provider.sync_count(), 1);
    assert!(!refreshes[1].is_finished());
    gate.cancel();
    for refresh in refreshes {
        refresh.await.unwrap().unwrap();
    }
    assert_eq!((provider.sync_count(), provider.max_concurrent_syncs.load(SeqCst)), (2, 1));
    assert_eq!(f.completed.count(), 2);
}

#[tokio::test(start_paused = true)]
async fn global_concurrency_is_bounded_by_max_concurrent_syncs() {
    let f = Fixture::new();
    f.w.store.edit(|c| c.general.max_concurrent_syncs = 2);
    let gate = CancellationToken::new();
    let (started, active, max_active) = <[Arc<AtomicUsize>; 3]>::default().into();
    for _ in 0..5 {
        let id = f.add_account(|_| {}).id;
        let (opened, started, active, max_active) = (gate.clone(), started.clone(), active.clone(), max_active.clone());
        f.w.provider(id).on_sync_async(move |_, _| {
            let (opened, active) = (opened.clone(), active.clone());
            started.fetch_add(1, SeqCst);
            max_active.fetch_max(active.fetch_add(1, SeqCst) + 1, SeqCst);
            async move {
                opened.cancelled().await;
                active.fetch_sub(1, SeqCst);
                Ok(snapshot(id, "c1", &[]))
            }
        });
    }
    let coordinator = f.coordinator.clone();
    let refresh = tokio::spawn(async move { coordinator.refresh(None, &ct()).await });
    until("two cycles started", || started.load(SeqCst) == 2).await;
    settle().await;
    assert_eq!(started.load(SeqCst), 2);
    gate.cancel();
    refresh.await.unwrap().unwrap();
    assert_eq!((started.load(SeqCst), max_active.load(SeqCst), f.completed.count()), (5, 2, 5));
}

#[tokio::test(start_paused = true)]
async fn refresh_works_while_paused_and_keeps_paused_state() {
    let (f, account, provider) = Fixture::with_account(|_| {});
    f.coordinator.pause();
    f.refresh(account.id).await;
    assert!(f.coordinator.is_paused());
    assert_eq!(provider.sync_count(), 1);
    assert_eq!(f.status(account.id).state, St::Paused);
    assert!(f.single_completed().success);
}

#[tokio::test(start_paused = true)]
async fn background_loop_runs_on_schedule_pauses_and_resumes() {
    let (f, account, provider) = Fixture::with_account(|_| {});
    f.coordinator.start();
    until("first scheduled cycle", || f.completed.count() == 1).await;
    settle().await;
    advance(account.poll_interval - Duration::from_secs(1)).await;
    assert_eq!(f.completed.count(), 1);
    advance(Duration::from_secs(1)).await;
    until("cycle after poll interval", || f.completed.count() == 2).await;

    f.coordinator.pause();
    until("paused status", || f.statuses.all().iter().any(|s| s.state == St::Paused)).await;
    advance(minutes(20)).await;
    assert_eq!(provider.sync_count(), 2);
    f.coordinator.resume();
    until("cycle after resume", || f.completed.count() == 3).await;
    assert!(!f.coordinator.is_paused());
    f.coordinator.stop().await;
}

/// The paused clock jumps to the next timer whenever every task is idle, so a hidden polling timer would be visible as
/// time that passes without a cycle.
#[tokio::test(start_paused = true)]
async fn an_idle_worker_sleeps_until_the_next_due_time() {
    let (f, account, provider) = Fixture::with_account(|a| a.poll_interval = minutes(60));
    let wakeups = Arc::new(AtomicUsize::new(0));
    let id = account.id;
    provider.on_sync(move |_| Ok(snapshot(id, "c1", &[])));
    f.coordinator.start();
    until("first scheduled cycle", || f.completed.count() == 1).await;
    settle().await;
    let mut events = f.w.events.subscribe_sync_completed();
    let counter = wakeups.clone();
    let start = tokio::time::Instant::now();
    events.recv().await.unwrap();
    counter.fetch_add(1, SeqCst);
    assert_eq!((start.elapsed(), wakeups.load(SeqCst)), (minutes(60), 1));
    f.coordinator.stop().await;
}

#[tokio::test(start_paused = true)]
async fn background_loop_retries_after_backoff_and_uses_push_again_only_after_success() {
    let (f, account, provider) = Fixture::with_account(|_| {});
    let (id, calls) = (account.id, AtomicUsize::new(0));
    provider.push_forever();
    provider.on_sync(move |r| if calls.fetch_add(1, SeqCst) == 0 { network_error(r) } else { Ok(snapshot(id, "c1", &[])) });
    f.coordinator.start();
    until("failed cycle", || f.completed.count() == 1).await;
    settle().await;
    advance(Duration::from_secs(14)).await;
    assert_eq!((provider.sync_count(), provider.push_waits.load(SeqCst)), (1, 0));
    advance(Duration::from_secs(1)).await;
    until("retry after backoff", || f.completed.count() == 2).await;
    assert!(f.completed.last().success);
    until("push used again after success", || provider.push_waits.load(SeqCst) == 1).await;
    f.coordinator.stop().await;
}

#[tokio::test(start_paused = true)]
async fn background_loop_with_push_runs_cycle_as_soon_as_the_server_reports_changes() {
    let (f, account, provider) = Fixture::with_account(|_| {});
    let (changed, waits) = (CancellationToken::new(), Arc::new(Mutex::new(vec![])));
    provider.set_capabilities(C::PUSH_NOTIFICATIONS);
    let (signal, recorded) = (changed.clone(), waits.clone());
    provider.on_push(move |(_, max_wait), cancel| {
        let first = {
            let mut waits = lock(&recorded);
            waits.push(max_wait);
            waits.len() == 1
        };
        let signal = signal.clone();
        async move {
            if first {
                or_cancel(&cancel, signal.cancelled()).await.map(|()| true)
            } else {
                or_cancel(&cancel, std::future::pending()).await
            }
        }
    });
    f.coordinator.start();
    until("worker waiting for push", || lock(&waits).len() == 1).await;
    assert_eq!(f.completed.count(), 1);
    assert_eq!(lock(&waits)[0], account.poll_interval);

    changed.cancel();
    // Push-triggered cycles are coalesced: at least the interval after the previous attempt.
    settle().await;
    assert_eq!(provider.sync_count(), 1);
    advance(PUSH_COALESCE_INTERVAL).await;
    until("cycle triggered by push", || f.completed.count() == 2).await;
    until("worker waiting for push again", || provider.push_waits.load(SeqCst) == 2).await;
    f.coordinator.stop().await;
}

#[tokio::test(start_paused = true)]
async fn background_loop_without_working_push_falls_back_to_the_poll_timer() {
    for fails in [false, true] {
        let (f, account, provider) = Fixture::with_account(|_| {});
        provider.set_capabilities(C::PUSH_NOTIFICATIONS);
        provider.on_push(move |_, _| async move { if fails { Err(failure(E::Network, "Push lost.")) } else { Ok(false) } });
        f.coordinator.start();
        until("first scheduled cycle", || f.completed.count() == 1).await;
        settle().await;
        assert_eq!((provider.sync_count(), provider.push_waits.load(SeqCst)), (1, 1));
        advance(account.poll_interval).await;
        until("cycle after poll interval", || f.completed.count() == 2).await;
        assert!(f.completed.all().iter().all(|c| c.success));
        assert_eq!(f.status(account.id).consecutive_failures, 0);
        f.coordinator.stop().await;
    }
}

#[tokio::test(start_paused = true)]
async fn background_loop_pause_ends_the_push_wait_and_releases_the_provider() {
    let (f, _, provider) = Fixture::with_account(|_| {});
    provider.push_forever();
    f.coordinator.start();
    until("worker waiting for push", || provider.push_waits.load(SeqCst) == 1).await;
    assert_eq!(f.w.registry.open_leases(), 1);
    f.coordinator.pause();
    until("paused status", || f.statuses.all().iter().any(|s| s.state == St::Paused)).await;
    until("lease released", || f.w.registry.open_leases() == 0).await;
    f.coordinator.stop().await;
}

#[tokio::test(start_paused = true)]
async fn shutdown_cancels_running_cycle_without_reporting_an_error() {
    let (f, account, provider) = Fixture::with_account(|_| {});
    provider.on_sync_async(|_, cancel| async move { or_cancel(&cancel, std::future::pending()).await });
    f.coordinator.start();
    until("cycle started", || provider.sync_count() == 1).await;
    f.coordinator.stop().await;
    assert_eq!(f.completed.count(), 0);
    assert!(f.w.cache.status_history().iter().all(|s| s.state != St::Error));
    assert_eq!(f.status(account.id).consecutive_failures, 0);
    assert!(is_released(&provider));
}

#[tokio::test(start_paused = true)]
async fn reload_stops_removed_and_disabled_accounts_and_starts_new_ones() {
    let (f, a, provider_a) = Fixture::with_account(|_| {});
    f.refresh_all().await;
    let b = mock_account("B");
    f.w.set_accounts(&[with(&a, |a| a.is_enabled = false), b.clone()]);
    f.reload().await;
    f.refresh_all().await;
    assert_eq!((provider_a.sync_count(), f.w.provider(b.id).sync_count()), (1, 1));
    assert!(is_released(&provider_a));
    assert_eq!(f.status(a.id).state, St::Disabled);
    assert!(f.statuses.all().iter().any(|s| s.account_id == a.id && s.state == St::Disabled));
}

#[tokio::test(start_paused = true)]
async fn disable_and_enable_keeps_the_retry_not_before_time_of_the_last_failure() {
    let (f, failing, provider) = Fixture::with_account(|_| {});
    let healthy = f.add_account(|_| {});
    provider.on_sync(|_| Err(ProviderError { retry_after: Some(minutes(20)), ..failure(E::Throttled, "Too many requests.") }));
    f.refresh_all().await;
    let retry_at = Some(start_time() + minutes(20));
    assert_eq!(f.status(failing.id).next_scheduled_utc, retry_at);

    f.w.set_accounts(&[&failing, &healthy].map(|a| with(a, |a| a.is_enabled = false)));
    f.reload().await;
    let disabled = f.status(failing.id);
    assert_eq!((disabled.state, disabled.next_scheduled_utc, disabled.consecutive_failures), (St::Disabled, retry_at, 1));
    assert_eq!(f.status(healthy.id).next_scheduled_utc, None);

    // Re-enabled after the poll interval but before Retry-After: the server's delay still applies.
    advance(minutes(6)).await;
    f.w.set_accounts(&[failing.clone(), healthy.clone()]);
    f.reload().await;
    let enabled = f.status(failing.id);
    assert_eq!((enabled.next_scheduled_utc, enabled.state), (retry_at, St::Error));
    assert_eq!(f.status(healthy.id).next_scheduled_utc, Some(start_time() + minutes(6)));
}

#[tokio::test(start_paused = true)]
async fn reload_releases_provider_only_when_connection_settings_changed() {
    let (f, account, provider) = Fixture::with_account(|_| {});
    f.refresh_all().await;
    f.w.set_accounts(&[with(&account, |a| {
        a.display_name = "Renamed".to_owned();
        a.poll_interval = minutes(10);
    })]);
    f.reload().await;
    assert!(!is_released(&provider));
    f.w.set_accounts(&[with(&account, |a| a.preset_id = Some("other".to_owned()))]);
    f.reload().await;
    assert_eq!(provider.disconnects.load(SeqCst), 1);
}

#[tokio::test(start_paused = true)]
async fn accounts_changed_event_reloads_automatically() {
    let f = Fixture::new();
    f.reload().await;
    let account = f.add_account(|_| {});
    f.w.accounts.notify_accounts_changed_externally();
    until("worker for the new account", || f.statuses.all().iter().any(|s| s.account_id == account.id)).await;
    f.refresh(account.id).await;
    assert_eq!(f.w.provider(account.id).sync_count(), 1);
}

#[tokio::test(start_paused = true)]
async fn refresh_unknown_or_disabled_account_does_nothing() {
    let (f, disabled, _) = Fixture::with_account(|a| a.is_enabled = false);
    f.refresh(disabled.id).await;
    f.refresh(AccountId::new_random()).await;
    assert!(f.w.factory.created().is_empty());
    assert_eq!(f.completed.count(), 0);
}

#[tokio::test(start_paused = true)]
async fn cache_failure_is_reported_as_cycle_error() {
    let (f, account, _) = Fixture::with_account(|_| {});
    f.w.cache.fail_apply.store(true, SeqCst);
    f.refresh(account.id).await;
    let status = f.status(account.id);
    assert_eq!(status.state, St::Error);
    assert_eq!(status.last_error.as_deref(), Some("Unknown: Unexpected error (StorageError)."));
}

/// A partial result (interrupted or limited listing) never deletes cached messages.
#[tokio::test(start_paused = true)]
async fn partial_results_never_remove_messages() {
    let (f, account, provider) = Fixture::with_account(|_| {});
    let id = account.id;
    provider.on_sync(move |_| Ok(snapshot(id, "c1", &["m1", "m2"])));
    f.refresh(id).await;
    provider.on_sync(move |_| Ok(page(Kind::Partial, id, &["m3"], Some("c2"), false)));
    f.refresh(id).await;
    let cached = |m: &str| f.w.cache.peek(&MessageKey::new(id, m)).is_some();
    assert!(cached("m1") && cached("m2") && cached("m3"));
}
