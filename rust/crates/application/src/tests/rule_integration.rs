//! Rules wired to the real sync coordinator and notification coordinator.
use super::rule_processing_service::{MANAGE, act, highlight, rule, subject_contains};
use crate::{
    error::{ApplicationError, ApplicationResult},
    internal::lock,
    notifications::{DefaultNotificationTextFormatter, NotificationCoordinator, NotificationDependencies},
    rules::{RuleAnnotations, RuleProcessingDependencies, RuleProcessingService, to_operation_kind},
    sync::{SyncCompleted, SyncCompletedHandler, SyncCoordinator, SyncCycleProcessor, SyncCycleReport},
    testing::*,
};
use async_trait::async_trait;
use mailmonitor_core::{
    accounts::{AccountId, AccountSettings},
    messages::MessageKey,
    providers::{MessageOperationKind as K, SyncResult},
    rules::{MailRule, RuleActionKind as A, RuleAnnotation, RuleExecutionMode, evaluator::RuleEvaluator},
    storage::MailboxCache,
};
use std::{
    collections::HashMap,
    sync::{Arc, Mutex, Weak},
};
use tokio_util::sync::CancellationToken;

struct Fixture {
    w: World,
    account: AccountSettings,
    provider: Arc<FakeMailProvider>,
    rule_store: Arc<InMemoryRuleStore>,
    service: Arc<FakeNotificationService>,
    sync: Arc<SyncCoordinator>,
    rules: Arc<RuleProcessingService>,
    notifier: Arc<NotificationCoordinator>,
}
impl Fixture {
    fn new(rules: Vec<MailRule>) -> Self {
        let w = World::new(FactoryMode::PerAccount);
        let account = manage_account("Work");
        w.set_accounts(std::slice::from_ref(&account));
        w.store.edit(|c| (c.general.notify_on_initial_sync, c.rules) = (true, rules));
        let provider = w.provider(account.id);
        provider.set_capabilities(MANAGE);
        let rule_store = InMemoryRuleStore::new(w.cache.clone());
        let sync = w.coordinator();
        let rules = RuleProcessingService::new(RuleProcessingDependencies {
            configuration_store: w.store.clone(),
            cache: w.cache.clone(),
            annotations: rule_store.clone(),
            history: rule_store.clone(),
            ledger: rule_store.clone(),
            operations: Arc::new(w.operations(w.cache.clone())),
            providers: w.registry.clone(),
            evaluator: Arc::new(RuleEvaluator::default()),
            events: w.events.clone(),
            body_extractor: None,
            clock: w.clock.clone(),
            accounts: w.accounts.clone(),
            agents: None,
        });
        let service = Arc::new(FakeNotificationService::default());
        let notifier = notifier(&w, &service, rules.clone());
        Self { w, account, provider, rule_store, service, sync, rules, notifier }
    }
    fn key(&self, id: &str) -> MessageKey {
        key(self.account.id, id)
    }
    /// The server lists these messages; the subject is the id.
    fn list(&self, ids: &'static [&'static str]) {
        let id = self.account.id;
        self.provider.on_sync(move |_| Ok(listing(id, ids)));
    }
    fn start(&self) {
        self.rules.start();
        self.notifier.start();
    }
    async fn stop(&self) {
        self.notifier.stop().await;
        self.rules.stop().await;
        self.sync.stop().await;
    }
    async fn refresh(&self) {
        self.sync.refresh(Some(self.account.id), &ct()).await.unwrap();
    }
    /// A cycle reported the message, but no cycle processor ran (e.g. it was cancelled).
    async fn notify(&self, notifier: &NotificationCoordinator, subject: &str) {
        let message = with(&summary(self.account.id, "m1"), |m| m.subject = subject.to_owned());
        let event = SyncCompleted {
            account_id: self.account.id,
            success: true,
            newly_discovered: vec![message.key.clone()],
            discovered_by_initial_sync: vec![],
            was_initial_sync: false,
            is_listing_after_reset: false,
            error: None,
        };
        self.w.cache.add_message(message);
        notifier.handle_sync_completed(&event).await.unwrap();
    }
    async fn is_announced_or_handled(&self, ids: &[&str]) -> bool {
        let keys: Vec<_> = ids.iter().map(|id| self.key(id)).collect();
        self.w.cache.mark_notified(&keys).await.unwrap().is_empty()
    }
}
fn listing(account: AccountId, ids: &[&str]) -> SyncResult {
    let mut result = snapshot(account, "c1", ids);
    for message in &mut result.upserts {
        message.subject = message.key.provider_message_id.clone();
    }
    result
}
fn notifier(w: &World, service: &Arc<FakeNotificationService>, rules: Arc<dyn RuleAnnotations>) -> Arc<NotificationCoordinator> {
    NotificationCoordinator::new(NotificationDependencies {
        events: w.events.clone(),
        configuration_store: w.store.clone(),
        cache: w.cache.clone(),
        formatter: Arc::new(DefaultNotificationTextFormatter),
        notification_service: Some(service.clone()),
        clock: w.clock.clone(),
        local_time: |now| now.time(),
        rules: Some(rules),
    })
}

struct AnnotatedAtEvent(Arc<InMemoryRuleStore>, Mutex<Vec<bool>>);
impl SyncCompletedHandler for AnnotatedAtEvent {
    fn on_sync_completed(&self, event: &Arc<SyncCompleted>) {
        lock(&self.1).extend(event.newly_discovered.iter().map(|k| self.0.peek(k).is_some()));
    }
}

#[tokio::test(start_paused = true)]
async fn sync_cycle_runs_rules_before_sync_completed_and_suppressed_messages_are_not_announced() {
    let f = Fixture::new(vec![
        rule("Newsletters", subject_contains("newsletter"), vec![act(A::SuppressNotification), highlight("#C0C0C0")]),
        rule("Boss", subject_contains("urgent"), vec![highlight("#FF0000"), act(A::Flag)]),
    ]);
    f.list(&["newsletter", "urgent"]);
    let annotated = Arc::new(AnnotatedAtEvent(f.rule_store.clone(), Mutex::default()));
    let weak: Weak<dyn SyncCompletedHandler> = Arc::downgrade(&annotated) as Weak<_>;
    let _registration = f.w.events.add_completed_handler(weak);
    f.start();
    f.refresh().await;
    until("the notification", || !f.service.shown().is_empty()).await;
    settle().await;

    assert_eq!(*lock(&annotated.1), [true, true]);
    assert_eq!(f.rule_store.color(&f.key("urgent")).as_deref(), Some("#FF0000"));
    assert!(f.rule_store.peek(&f.key("newsletter")).unwrap().suppress_notification);
    let content = f.service.single();
    assert!(content.body.contains("urgent") && !content.body.contains("newsletter"));
    // The suppressed message is recorded as handled and never announced later.
    assert!(f.is_announced_or_handled(&["newsletter", "urgent"]).await);

    // The active Flag action ran through the operation service once.
    let requests = f.provider.execute_requests();
    assert_eq!(requests.len(), 1);
    assert_eq!((requests[0].kind, &requests[0].messages), (K::Flag, &vec![f.key("urgent")]));
    f.refresh().await;
    assert_eq!(f.provider.execute_requests().len(), 1);
    f.stop().await;
}

#[tokio::test(start_paused = true)]
async fn notification_uses_the_rule_sound_and_evaluates_messages_without_annotation() {
    let mut sound = act(A::PlaySound);
    sound.argument = Some("reminder".to_owned());
    let f = Fixture::new(vec![rule("Ding", subject_contains("ding"), vec![sound])]);
    f.notify(&f.notifier, "ding").await;
    assert_eq!(f.service.single().sound_name.as_deref(), Some("reminder"));
    assert!(f.rule_store.peek(&f.key("m1")).is_some());
}

#[tokio::test(start_paused = true)]
async fn notification_when_all_messages_are_suppressed_shows_nothing_except_in_simulation() {
    for mode in [RuleExecutionMode::Active, RuleExecutionMode::Simulation] {
        let mut sound = act(A::PlaySound);
        sound.argument = Some("reminder".to_owned());
        let quiet = rule("Quiet", subject_contains("a"), vec![act(A::SuppressNotification), sound]);
        let f = Fixture::new(vec![MailRule { mode, ..quiet }]);
        f.notify(&f.notifier, "a").await;
        if mode == RuleExecutionMode::Active {
            assert!(f.service.shown().is_empty());
        } else {
            assert_ne!(f.service.single().sound_name.as_deref(), Some("reminder"));
        }
        assert!(f.is_announced_or_handled(&["m1"]).await);
    }
}

#[tokio::test(start_paused = true)]
async fn messages_a_rule_moved_or_marked_read_in_the_cycle_are_not_announced() {
    for kind in [A::MoveToTrash, A::ReportSpam, A::MarkRead] {
        let phishing = rule("Phishing", subject_contains("phish"), vec![act(kind)]);
        let f = Fixture::new(vec![MailRule { destructive_actions_authorized: true, ..phishing }]);
        f.list(&["phish", "hello"]);
        f.start();
        f.refresh().await;
        until("the notification", || !f.service.shown().is_empty()).await;
        settle().await;
        assert_eq!(f.provider.executed_kinds(), [to_operation_kind(kind).unwrap()]);
        let body = f.service.single().body;
        assert!(body.contains("hello") && !body.contains("phish"));
        assert!(f.is_announced_or_handled(&["phish"]).await);
        f.stop().await;
    }
}

struct FailingAnnotations;
#[async_trait]
impl RuleAnnotations for FailingAnnotations {
    async fn ensure_annotations(
        &self,
        _: AccountId,
        _: &[MessageKey],
        _: &CancellationToken,
    ) -> ApplicationResult<HashMap<MessageKey, RuleAnnotation>> {
        Err(ApplicationError::Unexpected)
    }
}

#[tokio::test(start_paused = true)]
async fn notification_when_rule_lookup_fails_is_shown_without_suppression() {
    let f = Fixture::new(vec![]);
    f.notify(&notifier(&f.w, &f.service, Arc::new(FailingAnnotations)), "a").await;
    f.service.single();
}

#[derive(Default)]
struct Processor {
    reports: Mutex<Vec<SyncCycleReport>>,
    fails: bool,
}
#[async_trait]
impl SyncCycleProcessor for Processor {
    async fn process_cycle(&self, report: &SyncCycleReport, _: &CancellationToken) -> ApplicationResult<()> {
        lock(&self.reports).push(report.clone());
        if self.fails {
            panic!("boom (simulated)")
        }
        Ok(())
    }
}

#[tokio::test(start_paused = true)]
async fn cycle_processor_failure_does_not_prevent_sync_completed() {
    let f = Fixture::new(vec![]);
    let processor = Arc::new(Processor { fails: true, ..Default::default() });
    let weak: Weak<dyn SyncCycleProcessor> = Arc::downgrade(&processor) as Weak<_>;
    let registration = f.w.events.add_cycle_processor(weak);
    let completed = Recorder::new(f.w.events.subscribe_sync_completed());
    f.list(&["m1"]);
    f.refresh().await;
    assert_eq!(completed.count(), 1);
    let reports = lock(&processor.reports).clone();
    assert_eq!(reports.len(), 1);
    assert!(reports[0].success && reports[0].newly_discovered.len() == 1);

    drop(registration);
    f.refresh().await;
    assert_eq!(lock(&processor.reports).len(), 1);
}

#[tokio::test(start_paused = true)]
async fn cycle_report_lists_changed_messages_separately_from_new_ones() {
    let f = Fixture::new(vec![]);
    let processor = Arc::new(Processor::default());
    let weak: Weak<dyn SyncCycleProcessor> = Arc::downgrade(&processor) as Weak<_>;
    let _registration = f.w.events.add_cycle_processor(weak);
    f.list(&["m1"]);
    f.refresh().await;
    f.list(&["m1", "m2"]);
    f.refresh().await;
    let reports = lock(&processor.reports).clone();
    assert_eq!(reports.len(), 2);
    assert_eq!((&reports[1].newly_discovered, &reports[1].changed), (&vec![f.key("m2")], &vec![f.key("m1")]));
}
