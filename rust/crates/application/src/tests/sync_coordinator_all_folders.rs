//! "Monitor all folders": folders are discovered from the provider on every cycle.
use crate::{
    sync::{INBOX_SCOPE_ID, SyncCoordinator, monitored_folder_selection::MAX_FOLDERS},
    testing::*,
};
use mailmonitor_core::{
    accounts::{AccountConnectionState, AccountId, AccountSettings},
    messages::{FolderRole as R, MailFolder},
    providers::ProviderErrorCategory as E,
    storage::{MailboxCache, MessageQuery},
};
use std::sync::{Arc, atomic::Ordering::SeqCst};

struct Fixture {
    w: World,
    account: AccountSettings,
    provider: Arc<FakeMailProvider>,
    coordinator: Arc<SyncCoordinator>,
}
impl Fixture {
    /// Every folder has the cursor "c-" + folder and one message "m-" + folder.
    fn new(folders: Vec<MailFolder>, monitor_all_folders: bool) -> Self {
        let w = World::new(FactoryMode::PerAccount);
        let account = with(&imap_account("IMAP"), |a| a.monitor_all_folders = monitor_all_folders);
        w.set_accounts(std::slice::from_ref(&account));
        let provider = w.provider(account.id);
        provider.set_folders(folders);
        let coordinator = w.coordinator();
        let f = Self { w, account, provider, coordinator };
        f.fail("", E::Unknown);
        f
    }
    fn fail(&self, failing: &'static str, category: E) {
        let id: AccountId = self.account.id;
        self.provider.on_sync(move |request| {
            let folder = request.folder_id.as_deref().unwrap_or("inbox");
            if folder == failing {
                return Err(failure(category, "no"));
            }
            Ok(snapshot(id, &format!("c-{folder}"), &[&format!("m-{folder}")]))
        });
    }
    async fn refresh(&self) {
        self.coordinator.refresh(Some(self.account.id), &ct()).await.unwrap();
    }
    fn synced(&self) -> Vec<String> {
        self.provider.synced_folders().into_iter().map(|f| f.unwrap_or_else(|| "(inbox)".to_owned())).collect()
    }
    fn cursor(&self, scope: &str) -> Option<String> {
        self.w.cache.peek_cursor(self.account.id, scope)
    }
    fn state(&self) -> AccountConnectionState {
        self.w.cache.status(self.account.id).unwrap().state
    }
    async fn cached(&self) -> Vec<String> {
        let query = MessageQuery { accounts: vec![self.account.id], ..Default::default() };
        let messages = self.w.cache.query(&query).await.unwrap();
        let mut ids: Vec<_> = messages.into_iter().map(|m| m.summary.key.provider_message_id).collect();
        ids.sort();
        ids
    }
}
fn inbox_and(others: &[&str]) -> Vec<MailFolder> {
    std::iter::once(folder("INBOX", R::Inbox)).chain(others.iter().map(|id| folder(id, R::None))).collect()
}

#[tokio::test(start_paused = true)]
async fn all_folders_synchronizes_every_discovered_folder_except_the_excluded_roles() {
    let folders = vec![
        folder("Archive", R::Archive),
        folder("INBOX", R::Inbox),
        folder("Trash", R::Trash),
        folder("Junk", R::Junk),
        folder("Drafts", R::Drafts),
        folder("Sent", R::Sent),
        folder("Projects", R::None),
    ];
    let f = Fixture::new(folders, true);
    f.w.set_accounts(&[with(&f.account, |a| a.all_folders.include_sent = true)]);
    f.refresh().await;
    // The inbox keeps the default scope (no folder id = provider inbox) and comes first.
    assert_eq!(f.synced(), ["(inbox)", "Archive", "Sent", "Projects"]);
    assert_eq!(f.cursor(INBOX_SCOPE_ID).as_deref(), Some("c-inbox"));
    assert_eq!(f.cursor("Projects").as_deref(), Some("c-Projects"));
    assert_eq!(f.cursor("Trash"), None);
    assert_eq!(f.state(), AccountConnectionState::Idle);
}

#[tokio::test(start_paused = true)]
async fn all_folders_is_bounded() {
    let names: Vec<String> = (0..MAX_FOLDERS + 20).map(|i| format!("F{i}")).collect();
    let f = Fixture::new(inbox_and(&names.iter().map(String::as_str).collect::<Vec<_>>()), true);
    f.refresh().await;
    assert_eq!(f.provider.sync_count(), MAX_FOLDERS);
    assert_eq!(f.synced()[0], "(inbox)");
}

#[tokio::test(start_paused = true)]
async fn a_folder_that_cannot_be_selected_is_skipped_without_failing_the_cycle() {
    let f = Fixture::new(inbox_and(&["Parent", "Projects"]), true);
    f.fail("Parent", E::NotFound);
    f.refresh().await;
    assert_eq!(f.synced(), ["(inbox)", "Parent", "Projects"]);
    assert_eq!(f.cursor("Projects").as_deref(), Some("c-Projects"));
    assert_eq!(f.state(), AccountConnectionState::Idle);
}

#[tokio::test(start_paused = true)]
async fn a_connection_failure_in_a_discovered_folder_still_fails_the_cycle() {
    let f = Fixture::new(inbox_and(&["Projects"]), true);
    f.fail("Projects", E::Network);
    f.refresh().await;
    assert_eq!(f.state(), AccountConnectionState::Error);
}

#[tokio::test(start_paused = true)]
async fn turning_all_folders_off_removes_the_messages_and_cursors_of_folders_no_longer_monitored() {
    let f = Fixture::new(inbox_and(&["Archive", "Projects"]), true);
    f.refresh().await;
    assert_eq!(f.cached().await.len(), 3);
    f.w.set_accounts(&[with(&f.account, |a| a.monitor_all_folders = false)]);
    f.coordinator.reload_accounts(&ct()).await.unwrap();
    f.refresh().await;
    assert_eq!(f.cached().await, ["m-inbox"]);
    assert_eq!(f.cursor(INBOX_SCOPE_ID).as_deref(), Some("c-inbox"));
    assert_eq!((f.cursor("Archive"), f.cursor("Projects")), (None, None));
}

#[tokio::test(start_paused = true)]
async fn a_folder_that_disappears_from_the_server_is_removed_from_the_cache() {
    let f = Fixture::new(inbox_and(&["Projects", "Old"]), true);
    f.refresh().await;
    f.provider.set_folders(inbox_and(&["Projects"]));
    f.refresh().await;
    assert_eq!(f.cached().await, ["m-Projects", "m-inbox"]);
    assert_eq!(f.cursor("Old"), None);
}

#[tokio::test(start_paused = true)]
async fn without_monitor_all_folders_the_folder_list_is_not_requested() {
    let f = Fixture::new(inbox_and(&["Projects"]), false);
    f.refresh().await;
    assert_eq!(f.provider.folder_listings.load(SeqCst), 0);
    assert_eq!(f.synced(), ["(inbox)"]);
}
