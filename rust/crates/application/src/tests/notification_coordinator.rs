use crate::{
    internal::lock,
    notifications::{
        DefaultNotificationTextFormatter, NewMailNotification, NotificationCoordinator, NotificationDependencies,
        NotificationText, NotificationTextFormatter, is_do_not_disturb_active,
    },
    sync::SyncCompleted,
    testing::*,
};
use chrono::{DateTime, NaiveTime, Utc};
use mailmonitor_core::{
    accounts::{AccountId, AccountSettings},
    configuration::GeneralSettings,
    messages::{MailAddress, MessageKey, MessageSummary},
    platform::{MAX_LISTED_MESSAGES, NotificationService},
    storage::MailboxCache,
};
use std::{
    sync::{Arc, Mutex, atomic::Ordering::SeqCst},
    time::Duration,
};

fn time(hour: u32, minute: u32) -> NaiveTime {
    NaiveTime::from_hms_opt(hour, minute, 0).unwrap()
}
/// The test zone is UTC+1, so the start time of the clock is 13:00.
fn test_zone(now: DateTime<Utc>) -> NaiveTime {
    (now + chrono::Duration::hours(1)).time()
}

struct Fixture {
    w: World,
    account: AccountSettings,
    service: Arc<FakeNotificationService>,
}
impl Fixture {
    fn new(change: impl FnOnce(&mut GeneralSettings)) -> Self {
        let w = World::new(FactoryMode::PerAccount);
        let account = mock_account("Work mail");
        w.set_accounts(std::slice::from_ref(&account));
        w.store.edit(|c| change(&mut c.general));
        Self { w, account, service: Default::default() }
    }
    fn create(&self) -> Arc<NotificationCoordinator> {
        self.create_with(Arc::new(DefaultNotificationTextFormatter), Some(self.service.clone()))
    }
    fn create_with(
        &self,
        formatter: Arc<dyn NotificationTextFormatter>,
        notification_service: Option<Arc<dyn NotificationService>>,
    ) -> Arc<NotificationCoordinator> {
        NotificationCoordinator::new(NotificationDependencies {
            events: self.w.events.clone(),
            configuration_store: self.w.store.clone(),
            cache: self.w.cache.clone(),
            formatter,
            notification_service,
            clock: self.w.clock.clone(),
            local_time: test_zone,
            rules: None,
        })
    }
    fn add(&self, messages: &[(&str, Option<bool>, &str, &str)]) -> Vec<MessageKey> {
        let mut keys = vec![];
        for (offset, (id, is_read, sender, subject)) in messages.iter().enumerate() {
            let mut message = MessageSummary::new(key(self.account.id, id));
            message.from = Some(MailAddress { display_name: Some(sender.to_string()), address: "sender@example.com".to_owned() });
            message.subject = subject.to_string();
            message.is_read = *is_read;
            message.received_utc = Some(start_time() - minutes(offset as u64));
            keys.push(message.key.clone());
            self.w.cache.add_message(message);
        }
        keys
    }
    fn completed(&self, keys: &[MessageKey]) -> SyncCompleted {
        SyncCompleted {
            account_id: self.account.id,
            success: true,
            newly_discovered: keys.to_vec(),
            discovered_by_initial_sync: vec![],
            was_initial_sync: false,
            is_listing_after_reset: false,
            error: None,
        }
    }
    fn initial(&self, keys: &[MessageKey], initial: &[MessageKey]) -> SyncCompleted {
        let discovered_by_initial_sync = initial.to_vec();
        SyncCompleted { discovered_by_initial_sync, was_initial_sync: true, ..self.completed(keys) }
    }
    async fn handle(&self, event: SyncCompleted) {
        self.create().handle_sync_completed(&event).await.unwrap();
    }
    async fn unannounced(&self, keys: &[MessageKey]) -> Vec<MessageKey> {
        self.w.cache.mark_notified(keys).await.unwrap()
    }
}
const UNREAD: Option<bool> = Some(false);

#[tokio::test(start_paused = true)]
async fn new_unread_messages_produce_one_aggregated_notification_per_cycle() {
    let f = Fixture::new(|_| {});
    let keys = f.add(&[("m1", UNREAD, "Alice", "Hello"), ("m2", None, "Bob", "Ahoj"), ("m3", UNREAD, "Carol", "Third")]);
    f.handle(f.completed(&keys)).await;
    let content = f.service.single();
    assert_eq!(content.title, "3 new messages – Work mail");
    assert!(content.body.contains("Alice: Hello") && content.body.contains("Bob: Ahoj"));
    assert!(content.contains_sensitive_content);
    let details = content.new_mail.unwrap();
    assert_eq!((details.account_id, details.account_name.as_str()), (f.account.id, "Work mail"));
    assert_eq!((details.message_count, details.details_hidden), (3, false));
    assert!(details.account_color.is_some());
    assert_eq!(details.messages.iter().map(|m| m.key.clone()).collect::<Vec<_>>(), keys);
    assert_eq!((details.messages[0].sender.as_str(), details.messages[0].subject.as_str()), ("Alice", "Hello"));
}

#[tokio::test(start_paused = true)]
async fn structured_details_are_cleaned_and_capped_but_count_every_message() {
    let f = Fixture::new(|_| {});
    let ids: Vec<String> = (0..25).map(|i| format!("m{i}")).collect();
    let messages: Vec<_> = ids.iter().map(|id| (id.as_str(), UNREAD, "Ali\u{202E}ce", "Line\r\ntwo\u{7}")).collect();
    f.handle(f.completed(&f.add(&messages))).await;
    let details = f.service.single().new_mail.unwrap();
    assert_eq!((details.message_count, details.messages.len()), (25, MAX_LISTED_MESSAGES));
    assert!(details.messages.iter().all(|m| m.sender == "Alice" && m.subject == "Line two"));
}

#[tokio::test(start_paused = true)]
async fn read_messages_are_not_announced() {
    let f = Fixture::new(|_| {});
    let read = f.add(&[("m1", Some(true), "Alice", "Read already")]);
    f.handle(f.completed(&read)).await;
    assert!(f.service.shown().is_empty());

    let keys = f.add(&[("m2", None, "Alice", "Read by a rule"), ("m3", None, "Bob", "Unread")]);
    f.w.cache.set_local_read(&keys[..1], Some(true)).await.unwrap();
    f.handle(f.completed(&keys)).await;
    let body = f.service.single().body;
    assert!(body.contains("Bob: Unread") && !body.contains("Alice"));
}

#[tokio::test(start_paused = true)]
async fn ledger_prevents_duplicates_across_cycles_and_restarts() {
    let f = Fixture::new(|_| {});
    let keys = f.add(&[("m1", UNREAD, "Alice", "One"), ("m2", UNREAD, "Bob", "Two")]);
    f.w.cache.mark_as_notified(&keys[0]);
    f.handle(f.completed(&keys)).await;
    // A "restarted" coordinator sees the same messages reported again.
    f.handle(f.completed(&keys)).await;
    let content = f.service.single();
    assert_eq!((content.title.as_str(), content.body.as_str()), ("New message – Work mail", "Bob: Two"));
}

#[tokio::test(start_paused = true)]
async fn initial_sync_is_suppressed_by_default_and_does_not_consume_the_ledger() {
    let f = Fixture::new(|_| {});
    let keys = f.add(&[("m1", UNREAD, "Alice", "One")]);
    f.handle(f.initial(&keys, &keys)).await;
    assert!(f.service.shown().is_empty());
    assert_eq!(f.unannounced(&keys).await, keys);
}

#[tokio::test(start_paused = true)]
async fn only_messages_of_an_initial_listing_are_suppressed_when_a_cycle_mixes_scopes() {
    let f = Fixture::new(|_| {});
    // Folder A was already synchronized (new arrival), folder B was added later (initial listing).
    let keys = f.add(&[("new", UNREAD, "Alice", "Fresh"), ("old", UNREAD, "Bob", "Existing")]);
    f.handle(SyncCompleted { success: false, ..f.initial(&keys, &keys[1..]) }).await;
    assert_eq!(f.service.single().body, "Alice: Fresh");
    assert_eq!(f.unannounced(&keys[1..]).await, &keys[1..]);
}

#[tokio::test(start_paused = true)]
async fn initial_sync_is_announced_when_enabled_but_never_after_a_mailbox_reset() {
    let f = Fixture::new(|g| g.notify_on_initial_sync = true);
    let keys = f.add(&[("m1", UNREAD, "Alice", "One")]);
    f.handle(f.initial(&keys, &keys)).await;
    assert_eq!(f.service.shown().len(), 1);

    let f = Fixture::new(|g| g.notify_on_initial_sync = true);
    let keys = f.add(&[("new", UNREAD, "Alice", "Fresh"), ("old", UNREAD, "Bob", "Existing")]);
    f.handle(SyncCompleted { is_listing_after_reset: true, ..f.initial(&keys, &keys[1..]) }).await;
    assert_eq!(f.service.single().body, "Alice: Fresh");
}

#[tokio::test(start_paused = true)]
async fn hidden_details_omit_sender_and_subject() {
    let f = Fixture::new(|g| g.hide_notification_details = true);
    f.handle(f.completed(&f.add(&[("m1", UNREAD, "Alice Secret", "Confidential subject")]))).await;
    let content = f.service.single();
    let text = format!("{}{}", content.title, content.body);
    assert!(!text.contains("Alice") && !text.contains("Confidential"));
    assert!(!content.contains_sensitive_content);
    let details = content.new_mail.unwrap();
    assert!(details.details_hidden && details.messages.is_empty());
    assert_eq!(details.message_count, 1);
}

#[tokio::test(start_paused = true)]
async fn disabled_notifications_are_respected() {
    for (global, account) in [(false, true), (true, false)] {
        let f = Fixture::new(|g| g.notifications_enabled = global);
        f.w.set_accounts(&[with(&f.account, |a| a.notifications.enabled = account)]);
        f.handle(f.completed(&f.add(&[("m1", UNREAD, "Alice", "One")]))).await;
        assert!(f.service.shown().is_empty());
    }
}

#[tokio::test(start_paused = true)]
async fn do_not_disturb_wraps_around_midnight_in_local_time() {
    // Offsets from the start of the clock, 13:00 local time.
    for (hour, minute, suppressed) in
        [(21, 30, false), (22, 0, true), (23, 59, true), (3, 0, true), (6, 59, true), (7, 0, false), (13, 0, false)]
    {
        let f = Fixture::new(|g| {
            g.do_not_disturb_from = Some(time(22, 0));
            g.do_not_disturb_until = Some(time(7, 0));
        });
        let offset = (hour * 60 + minute + 24 * 60 - 13 * 60) % (24 * 60);
        tokio::time::advance(Duration::from_secs(offset * 60)).await;
        f.handle(f.completed(&f.add(&[("m1", UNREAD, "Alice", "One")]))).await;
        assert_eq!(f.service.shown().is_empty(), suppressed, "{hour}:{minute}");
    }
}

#[test]
fn do_not_disturb_window_evaluation() {
    for (from, until, now, expected) in [
        ((9, 0), (17, 0), (12, 0), true),
        ((9, 0), (17, 0), (17, 0), false),
        ((9, 0), (17, 0), (8, 59), false),
        ((22, 0), (7, 0), (0, 0), true),
        ((8, 0), (8, 0), (8, 0), false),
    ] {
        let [from, until, now] = [from, until, now].map(|(h, m)| time(h, m));
        assert_eq!(is_do_not_disturb_active(Some(from), Some(until), now), expected);
    }
    assert!(!is_do_not_disturb_active(None, Some(time(7, 0)), time(3, 0)));
    assert!(!is_do_not_disturb_active(Some(time(22, 0)), None, time(23, 0)));
}

#[tokio::test(start_paused = true)]
async fn foreign_account_keys_are_ignored() {
    let f = Fixture::new(|_| {});
    let foreign = summary(AccountId::new_random(), "x1");
    f.w.cache.add_message(foreign.clone());
    f.handle(f.completed(&[foreign.key])).await;
    assert!(f.service.shown().is_empty());
}

#[tokio::test(start_paused = true)]
async fn missing_or_unsupported_notification_service_is_tolerated() {
    let f = Fixture::new(|_| {});
    let event = f.completed(&f.add(&[("m1", UNREAD, "Alice", "One")]));
    f.service.is_unsupported.store(true, SeqCst);
    f.handle(event.clone()).await;
    assert!(f.service.shown().is_empty());
    let without = f.create_with(Arc::new(DefaultNotificationTextFormatter), None);
    without.handle_sync_completed(&event).await.unwrap();
}

#[derive(Default)]
struct CzechFormatter(Mutex<Vec<NewMailNotification>>);
impl NotificationTextFormatter for CzechFormatter {
    fn format(&self, notification: &NewMailNotification) -> NotificationText {
        lock(&self.0).push(notification.clone());
        NotificationText { title: "Nová pošta".to_owned(), body: "Tělo".to_owned() }
    }
}

#[tokio::test(start_paused = true)]
async fn custom_formatter_is_used() {
    let f = Fixture::new(|_| {});
    let formatter = Arc::new(CzechFormatter::default());
    let event = f.completed(&f.add(&[("m1", UNREAD, "Alice", "One"), ("m2", UNREAD, "Bob", "Two")]));
    let coordinator = f.create_with(formatter.clone(), Some(f.service.clone()));
    coordinator.handle_sync_completed(&event).await.unwrap();
    assert_eq!(f.service.single().title, "Nová pošta");
    let calls = lock(&formatter.0);
    assert_eq!(calls.len(), 1);
    assert_eq!((calls[0].messages.len(), calls[0].account_id, calls[0].hide_details), (2, f.account.id, false));
}

#[tokio::test(start_paused = true)]
async fn sync_completed_event_is_handled_after_start_and_failures_are_contained() {
    let f = Fixture::new(|_| {});
    let coordinator = f.create();
    coordinator.start();
    f.w.events.raise_completed(f.completed(&f.add(&[("m1", UNREAD, "Alice", "One")])));
    until("notification shown", || f.service.shown().len() == 1).await;

    f.service.is_failing.store(true, SeqCst);
    f.w.events.raise_completed(f.completed(&f.add(&[("m2", UNREAD, "Bob", "Two")])));
    coordinator.stop().await;
    f.w.events.raise_completed(f.completed(&f.add(&[("m3", UNREAD, "Carol", "Three")])));
    settle().await;
    // The second attempt failed and was contained; nothing happens after the stop.
    let bodies: Vec<_> = f.service.shown().into_iter().map(|c| c.body).collect();
    assert_eq!(bodies, ["Alice: One", "Bob: Two"]);
}

fn format(messages: Vec<MessageSummary>) -> NotificationText {
    DefaultNotificationTextFormatter.format(&NewMailNotification {
        account_id: AccountId::new_random(),
        account_display_name: "Acct".to_owned(),
        messages,
        hide_details: false,
    })
}

#[test]
fn formatter_sanitizes_untrusted_text_and_limits_the_list() {
    let messages = (0..5).map(|i| {
        with(&summary(AccountId::new_random(), &format!("m{i}")), |m| {
            m.from = Some(MailAddress {
                display_name: Some("Evil\u{202E}gnp.exe\r\nInjected".to_owned()),
                address: "evil@example.test".to_owned(),
            });
            m.subject = "Line1\nLine2\u{7}".to_owned();
        })
    });
    let text = format(messages.collect());
    assert_eq!(text.title, "5 new messages – Acct");
    assert!(!text.body.contains(['\u{202E}', '\u{7}']));
    assert!(text.body.contains("Evilgnp.exe Injected: Line1 Line2"));
    assert!(text.body.ends_with("…and 2 more"));
}

#[test]
fn formatter_uses_placeholders_for_missing_sender_and_subject() {
    let text = format(vec![MessageSummary::new(key(AccountId::new_random(), "m1"))]);
    assert_eq!(text.body, "(unknown sender): (no subject)");
}
