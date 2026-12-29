//! Editing the server and sign-in details: credentials stay with their server, password and settings change together, the
//! cache of another mailbox is reset, and synchronization never mixes the old and the new connection.
use crate::{
    accounts::AccountValidationError as V,
    error::{ApplicationError, ApplicationResult},
    operations::{MessageOperations, rejection_codes},
    sync::{INBOX_SCOPE_ID, SyncCompleted, SyncCoordinator},
    testing::*,
};
use mailmonitor_core::{
    accounts::{AccessMode, AccountSettings, MailProtocol, TransportSecurity as T},
    messages::MessageKey,
    providers::{
        MessageOperationKind as K, OperationState as S, ProviderCapabilities as C, ProviderErrorCategory, SyncResultKind,
    },
};
use std::sync::{
    Arc,
    atomic::{AtomicBool, AtomicUsize, Ordering::SeqCst},
};
use tokio::sync::Semaphore;

const OLD: &str = "imap.example.com";
const NEW: &str = "imap.example.net";

fn world() -> World {
    World::new(FactoryMode::PerHost)
}
async fn add_imap(w: &World, access_mode: AccessMode) -> AccountSettings {
    let account = w.accounts.add(with(&imap_account("IMAP"), |a| a.access_mode = access_mode), &ct()).await.unwrap();
    w.accounts.set_password(account.id, b"old password", &ct()).await.unwrap()
}
fn stored_password(w: &World) -> Option<String> {
    w.secrets.text(&w.store.only_account().authentication.password_reference.unwrap())
}
fn stored_host(w: &World) -> String {
    w.store.only_account().server.unwrap().host
}
fn with_host(account: &AccountSettings, host: &str) -> AccountSettings {
    with(account, |a| a.server.as_mut().unwrap().host = host.to_owned())
}
fn with_user(account: &AccountSettings, name: &str) -> AccountSettings {
    with(account, |a| a.user_name = Some(name.to_owned()))
}
fn codes(result: ApplicationResult<AccountSettings>) -> Vec<V> {
    match result.unwrap_err() {
        ApplicationError::Validation(failure) => failure.codes,
        other => panic!("{other:?}"),
    }
}
async fn change_host(w: &World, account: &AccountSettings) -> ApplicationResult<AccountSettings> {
    w.accounts.update_with_password(with_host(account, NEW), b"new password", &ct()).await
}

// ----- Credentials stay with their server ------------------------------------------------------------------------------

#[tokio::test(start_paused = true)]
async fn another_host_without_a_new_password_is_rejected_and_nothing_changes() {
    let w = world();
    let account = add_imap(&w, AccessMode::ReadOnly).await;
    w.cache.add_key(&key(account.id, "m1"));
    assert_eq!(codes(w.accounts.update(with_host(&account, NEW), &ct()).await), [V::PasswordRequiredForHostChange]);
    let empty = w.accounts.update_with_password(with_host(&account, NEW), b"", &ct()).await;
    assert_eq!(codes(empty), [V::PasswordEmpty]);
    assert_eq!(stored_host(&w), OLD);
    assert_eq!(w.cache.message_count(), 1);
    assert_eq!(stored_password(&w).as_deref(), Some("old password"));
}

#[tokio::test(start_paused = true)]
async fn port_security_and_user_name_reuse_the_stored_password() {
    let w = world();
    let account = add_imap(&w, AccessMode::ReadOnly).await;
    let edited = with(&with_user(&account, "other"), |a| a.server = Some(endpoint("IMAP.example.com", 143, T::StartTlsRequired)));
    let updated = w.accounts.update(edited, &ct()).await.unwrap();
    assert_eq!(updated.authentication.password_reference, account.authentication.password_reference);
    assert_eq!(stored_password(&w).as_deref(), Some("old password"));
}

#[tokio::test(start_paused = true)]
async fn another_host_with_a_new_password_saves_both_and_deletes_the_old_password() {
    let w = world();
    let account = add_imap(&w, AccessMode::ReadOnly).await;
    let updated = change_host(&w, &account).await.unwrap();
    assert_eq!(stored_host(&w), NEW);
    assert_ne!(updated.authentication.password_reference, account.authentication.password_reference);
    assert_eq!(stored_password(&w).as_deref(), Some("new password"));
    assert_eq!(w.secrets.count(), 1);
}

#[tokio::test(start_paused = true)]
async fn when_a_step_of_the_change_fails_the_old_server_and_password_stay() {
    #[derive(PartialEq)]
    enum Step {
        Password,
        Settings,
        Cache,
    }
    for step in [Step::Password, Step::Settings, Step::Cache] {
        let w = world();
        let account = add_imap(&w, AccessMode::ReadOnly).await;
        w.cache.add_key(&key(account.id, "m1"));
        let changed = Recorder::new(w.accounts.subscribe_accounts_changed());
        w.secrets.fail_creates.store(step == Step::Password, SeqCst);
        w.store.fail_saves.store(step == Step::Settings, SeqCst);
        w.cache.fail_delete_account_data.store(step == Step::Cache, SeqCst);
        let error = change_host(&w, &account).await.unwrap_err();
        match step {
            Step::Password => {
                assert!(matches!(error, ApplicationError::Secret(_)));
                assert_eq!(w.cache.message_count(), 1);
            }
            Step::Settings => {
                assert!(matches!(error, ApplicationError::Configuration(_)));
                // The cache was already reset: the old mailbox is listed again.
                assert_eq!(changed.count(), 1);
            }
            Step::Cache => assert!(matches!(error, ApplicationError::Storage(_))),
        }
        assert_eq!(stored_host(&w), OLD);
        assert_eq!(stored_password(&w).as_deref(), Some("old password"));
        assert_eq!(w.secrets.count(), 1);
    }
}

#[tokio::test(start_paused = true)]
async fn the_server_of_an_oauth_account_cannot_be_changed() {
    for server in
        [endpoint(NEW, 993, T::ImplicitTls), endpoint(OLD, 994, T::ImplicitTls), endpoint(OLD, 993, T::StartTlsRequired)]
    {
        let w = world();
        let settings = with(&imap_account("a"), |a| a.authentication = oauth(Some("id")));
        let account = w.accounts.add(settings, &ct()).await.unwrap();
        let result = w.accounts.update(with(&account, |a| a.server = Some(server)), &ct()).await;
        assert_eq!(codes(result), [V::OAuthServerChangeNotAllowed]);
        assert_eq!(w.store.only_account().server, account.server);
    }
}

#[tokio::test(start_paused = true)]
async fn switching_to_oauth_cannot_move_the_account_and_the_protocol_is_fixed() {
    let w = world();
    let account = add_imap(&w, AccessMode::ReadOnly).await;
    let edited = with(&with_host(&account, NEW), |a| a.authentication = oauth(Some("id")));
    assert_eq!(codes(w.accounts.update(edited, &ct()).await), [V::OAuthServerChangeNotAllowed]);
    let edited = with(&account, |a| a.protocol = MailProtocol::Pop3);
    assert_eq!(codes(w.accounts.update(edited, &ct()).await), [V::ProtocolChangeNotSupported]);
}

// ----- Cache -----------------------------------------------------------------------------------------------------------

#[tokio::test(start_paused = true)]
async fn another_user_name_resets_only_the_cache_of_that_account() {
    let w = world();
    let account = add_imap(&w, AccessMode::ReadOnly).await;
    let other = w.accounts.add(imap_account("Other"), &ct()).await.unwrap();
    w.cache.add_key(&key(account.id, "m1"));
    w.cache.add_key(&key(other.id, "m1"));
    w.cache.set_cursor(account.id, INBOX_SCOPE_ID, "c1");
    w.accounts.update(with_user(&account, "other"), &ct()).await.unwrap();
    assert_eq!(w.cache.peek(&key(account.id, "m1")), None);
    assert_eq!(w.cache.peek_cursor(account.id, INBOX_SCOPE_ID), None);
    assert!(w.cache.peek(&key(other.id, "m1")).is_some());
    assert_eq!(w.cache.deleted_accounts(), [account.id]);
}

#[tokio::test(start_paused = true)]
async fn port_security_name_and_case_of_the_host_keep_the_cache() {
    let w = world();
    let account = add_imap(&w, AccessMode::ReadOnly).await;
    w.cache.add_key(&key(account.id, "m1"));
    // The account signs in with its address: storing that as the user name is the same login.
    let edited = with(&account, |a| {
        a.display_name = "Renamed".to_owned();
        a.user_name = a.email_address.clone();
        a.server = Some(endpoint("IMAP.example.com", 143, T::StartTlsRequired));
    });
    w.accounts.update(edited, &ct()).await.unwrap();
    assert_eq!(w.cache.message_count(), 1);
    assert!(w.cache.deleted_accounts().is_empty());
}

// ----- Synchronization -------------------------------------------------------------------------------------------------

struct Synced {
    w: World,
    account: AccountSettings,
    old: Arc<FakeMailProvider>,
    new: Arc<FakeMailProvider>,
    coordinator: Arc<SyncCoordinator>,
    completed: Recorder<Arc<SyncCompleted>>,
}
impl Synced {
    async fn new() -> Self {
        let w = world();
        let account = add_imap(&w, AccessMode::ReadOnly).await;
        let coordinator = w.coordinator();
        let completed = Recorder::new(w.events.subscribe_sync_completed());
        let (old, new, id) = (w.factory.for_host(OLD), w.factory.for_host(NEW), account.id);
        old.on_sync(move |_| Ok(snapshot(id, "old", &["m1"])));
        new.on_sync(move |_| Ok(snapshot(id, "new", &["n1", "n2"])));
        Self { w, account, old, new, coordinator, completed }
    }
    async fn refresh(&self) -> Arc<SyncCompleted> {
        self.coordinator.refresh(Some(self.account.id), &ct()).await.unwrap();
        self.completed.last()
    }
    fn key(&self, id: &str) -> MessageKey {
        key(self.account.id, id)
    }
}

#[tokio::test(start_paused = true)]
async fn after_a_host_change_the_new_mailbox_is_listed_as_an_initial_sync_without_new_messages() {
    let s = Synced::new().await;
    s.refresh().await;
    change_host(&s.w, &s.account).await.unwrap();
    s.refresh().await;
    until("sync of the new server", || s.new.sync_count() >= 1).await;

    assert_eq!(s.new.cursors()[0], None);
    assert_eq!(s.old.sync_count(), 1);
    let last = s.completed.last();
    assert!(last.was_initial_sync);
    assert_eq!(last.discovered_by_initial_sync, last.newly_discovered);
    assert_eq!(s.w.cache.peek(&s.key("m1")), None);
    assert!(!s.w.cache.local(&s.key("n1")).is_new);
    s.coordinator.stop().await;
}

#[tokio::test(start_paused = true)]
async fn the_listing_after_a_reset_is_flagged_until_a_cycle_completes_it() {
    let s = Synced::new().await;
    assert!(!s.refresh().await.is_listing_after_reset); // an ordinary first listing

    let (pages, id) = (AtomicUsize::new(0), s.account.id);
    s.new.on_sync(move |_| match pages.fetch_add(1, SeqCst) {
        0 => Ok(page(SyncResultKind::Partial, id, &["n1"], Some("p1"), true)),
        1 => Err(failure(ProviderErrorCategory::Network, "offline")),
        2 => Ok(snapshot(id, "done", &["n1", "n2"])),
        _ => Ok(snapshot(id, "later", &["n1", "n2", "n3"])),
    });
    change_host(&s.w, &s.account).await.unwrap();

    let interrupted = s.refresh().await;
    assert!(!interrupted.success && interrupted.is_listing_after_reset);
    assert_eq!(interrupted.discovered_by_initial_sync, [s.key("n1")]);
    let finished = s.refresh().await;
    assert!(finished.is_listing_after_reset);
    assert_eq!(finished.discovered_by_initial_sync, [s.key("n2")]);
    let ordinary = s.refresh().await;
    assert!(!ordinary.is_listing_after_reset);
    assert_eq!(ordinary.newly_discovered, [s.key("n3")]);
    assert!(ordinary.discovered_by_initial_sync.is_empty());
    s.coordinator.stop().await;
}

#[tokio::test(start_paused = true)]
async fn a_running_sync_with_the_old_settings_never_writes_into_the_reset_cache() {
    let s = Synced::new().await;
    let release = Arc::new(Semaphore::new(0));
    let (waiting, id) = (release.clone(), s.account.id);
    // A provider that does not react to the cancellation and delivers its result late.
    s.old.on_sync_async(move |_, _| {
        let waiting = waiting.clone();
        async move {
            waiting.acquire().await.unwrap().forget();
            Ok(snapshot(id, "old", &["m1"]))
        }
    });
    let refresh = tokio::spawn({
        let coordinator = s.coordinator.clone();
        async move { coordinator.refresh(Some(id), &ct()).await }
    });
    until("the old cycle", || s.old.sync_count() == 1).await;
    let update = tokio::spawn({
        let (accounts, edited) = (s.w.accounts.clone(), with_host(&s.account, NEW));
        async move { accounts.update_with_password(edited, b"new password", &ct()).await }
    });
    settle().await;
    assert!(!update.is_finished()); // the change waits until the old cycle has ended
    assert_eq!(stored_host(&s.w), OLD);

    release.add_permits(1);
    update.await.unwrap().unwrap();
    refresh.await.unwrap().unwrap();
    assert_eq!(s.w.cache.peek(&s.key("m1")), None);
    assert!(s.w.cache.peek(&s.key("n1")).is_some());
    assert!(s.w.cache.peek_cursor(id, INBOX_SCOPE_ID).unwrap().starts_with("new"));
    assert!(s.completed.all().iter().all(|c| !c.newly_discovered.contains(&s.key("m1"))));
    assert_eq!(s.old.sync_count(), 1);
    s.coordinator.stop().await;
}

#[tokio::test(start_paused = true)]
async fn the_push_wait_of_the_old_server_ends_and_the_new_server_is_synchronized_at_once() {
    let s = Synced::new().await;
    let push_ended = Arc::new(AtomicBool::new(false));
    s.old.set_capabilities(C::PUSH_NOTIFICATIONS);
    let ended = push_ended.clone();
    s.old.on_push(move |_, cancel| {
        let ended = ended.clone();
        async move {
            let result = or_cancel(&cancel, std::future::pending()).await;
            ended.store(true, SeqCst);
            result
        }
    });
    s.coordinator.start();
    until("push wait on the old server", || s.old.push_waits.load(SeqCst) >= 1).await;
    change_host(&s.w, &s.account).await.unwrap();
    until("the push wait ended", || push_ended.load(SeqCst)).await;
    until("sync of the new server", || s.new.sync_count() == 1).await;
    until("old connection closed", || s.old.is_disconnected()).await;
    assert_eq!(s.old.sync_count(), 1);
    s.coordinator.stop().await;
}

#[tokio::test(start_paused = true)]
async fn a_port_change_restarts_at_once_and_keeps_the_cursor() {
    let s = Synced::new().await;
    s.coordinator.start();
    until("first sync", || s.completed.count() == 1).await;
    let edited = with(&s.account, |a| a.server = Some(endpoint(OLD, 143, T::StartTlsRequired)));
    s.w.accounts.update(edited, &ct()).await.unwrap();
    until("sync with the new port", || s.completed.count() == 2).await;
    assert_eq!(s.old.cursors()[1].as_deref(), Some("old"));
    assert!(!s.completed.last().was_initial_sync);
    assert_eq!(s.w.cache.message_count(), 1);
    s.coordinator.stop().await;
}

// ----- Operations ------------------------------------------------------------------------------------------------------

#[tokio::test(start_paused = true)]
async fn an_operation_on_a_message_of_the_previous_mailbox_is_rejected() {
    let w = world();
    let account = add_imap(&w, AccessMode::Manage).await;
    let message = key(account.id, "m1");
    w.cache.add_key(&message);
    let operations = w.operations(w.cache.clone());
    w.factory.for_host(OLD).set_capabilities(C::PERMANENT_DELETE);
    w.accounts.update(with_user(&account, "other"), &ct()).await.unwrap();
    let result = operations.execute(operation(K::DeletePermanently, account.id, &[message]), &ct()).await.unwrap();
    assert_eq!(result.outcomes.len(), 1);
    assert_eq!(result.outcomes[0].state, S::Rejected);
    assert_eq!(result.outcomes[0].error_code.as_deref(), Some(rejection_codes::MAILBOX_CHANGED));
    assert!(w.factory.for_host(OLD).execute_requests().is_empty());
}

#[tokio::test(start_paused = true)]
async fn pending_deletions_of_the_previous_mailbox_are_forgotten_not_confirmed() {
    let w = world();
    let account = add_imap(&w, AccessMode::Manage).await;
    let message = key(account.id, "m1");
    w.cache.add_key(&message);
    let server = w.factory.for_host(OLD);
    server.set_capabilities(C::PERMANENT_DELETE);
    server.on_execute(|request| Ok(outcomes(&request, S::Pending)));
    let operations = w.operations(w.cache.clone());
    operations.execute(operation(K::DeletePermanently, account.id, &[message]), &ct()).await.unwrap();
    assert_eq!(operations.pending_verification_count(), 1);
    w.accounts.update(with_user(&account, "other"), &ct()).await.unwrap();
    assert_eq!(operations.pending_verification_count(), 0);
    assert!(!w.cache.recorded_states().contains(&S::Confirmed));
}
