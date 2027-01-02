use crate::{
    error::ApplicationResult,
    operations::{MessageOperations, rejection_codes},
    rules::{
        RuleAnnotations, RuleAnnotationsChanged, RuleProcessingDependencies, RuleProcessingService, RuleRunRequest,
        RuleRunSummary, RuleSimulationRequest, build_annotation, content_identity,
    },
    sync::{SyncCycleProcessor, SyncCycleReport},
    testing::*,
};
use mailmonitor_core::{
    accounts::{AccessMode, AccountId, AccountSettings, MailProtocol},
    messages::{MailAddress, MessageKey, MessageSummary},
    providers::{
        MessageOperationKind as K, MessageOperationOutcome, MessageOperationResult, OperationState, ProviderCapabilities as C,
        ProviderErrorCategory as E, ProviderResult,
    },
    rules::{
        MailRule, MessageBodyTextExtractor, RuleAction, RuleActionKind as A, RuleAnnotation, RuleCondition, RuleConditionGroup,
        RuleEvaluationContext, RuleEvaluationResult, RuleExecutionMode, RuleExecutionSettings, RuleField as F,
        RuleHistoryOutcome as O, RuleMatch, RuleOperator as Op, RuleReach, RuleWarningKind as W,
        evaluator::{RuleEvaluation, RuleEvaluator, RuleEvaluatorOptions},
        history_reasons as reasons,
    },
    storage::MailboxCache,
};
use std::sync::{
    Arc,
    atomic::{AtomicBool, AtomicUsize, Ordering::SeqCst},
};
use uuid::Uuid;

const BATCH_SIZE: usize = 200;
const MAX_REGEX_TIMEOUTS_PER_RULE: usize = 3;
/// Needs a backtracking engine because of the back reference; on [`evil_subject`] it exceeds every sensible limit.
const EVIL_PATTERN: &str = r"^(a+)+\1b$";

pub const MANAGE: C =
    C(C::MARK_READ_UNREAD.0 | C::FLAG_UNFLAG.0 | C::MOVE_TO_TRASH.0 | C::MOVE_TO_FOLDER.0 | C::REPORT_SPAM.0 | C::RAW_MIME.0);

// ----- Rules -----------------------------------------------------------------------------------------------------------

/// An enabled, active rule without authorization for destructive actions.
pub fn rule(name: &str, condition: RuleCondition, actions: Vec<RuleAction>) -> MailRule {
    MailRule {
        mode: RuleExecutionMode::Active,
        conditions: RuleConditionGroup { conditions: vec![condition], ..Default::default() },
        actions,
        ..MailRule::new(Uuid::new_v4(), name)
    }
}
pub fn condition(field: F, operator: Op, value: &str) -> RuleCondition {
    RuleCondition { field, operator, value: value.to_owned(), header_name: None, case_sensitive: false, negate: false }
}
pub fn subject_contains(value: &str) -> RuleCondition {
    condition(F::Subject, Op::Contains, value)
}
fn body_contains(value: &str) -> RuleCondition {
    condition(F::Body, Op::Contains, value)
}
fn sender_is(address: &str) -> RuleCondition {
    condition(F::SenderAddress, Op::Equals, address)
}
fn evil() -> RuleCondition {
    condition(F::Subject, Op::Regex, EVIL_PATTERN)
}
fn evil_subject() -> String {
    format!("{}!", "a".repeat(200))
}
pub fn act(kind: A) -> RuleAction {
    RuleAction { kind, argument: None }
}
fn act_with(kind: A, argument: &str) -> RuleAction {
    RuleAction { kind, argument: Some(argument.to_owned()) }
}
pub fn highlight(color: &str) -> RuleAction {
    act_with(A::Highlight, color)
}
fn category(name: &str) -> RuleAction {
    act_with(A::AssignCategory, name)
}
fn authorized(rule: MailRule) -> MailRule {
    MailRule { destructive_actions_authorized: true, ..rule }
}
fn simulated(rule: MailRule) -> MailRule {
    MailRule { mode: RuleExecutionMode::Simulation, ..rule }
}
fn ordered(order: i32, rule: MailRule) -> MailRule {
    MailRule { order, ..rule }
}
/// Low enough that the evil pattern fails quickly.
fn limited_evaluator() -> RuleEvaluator {
    RuleEvaluator::with_options(RuleEvaluatorOptions { regex_backtrack_limit: 1000, ..Default::default() }).unwrap()
}

// ----- Fixture ---------------------------------------------------------------------------------------------------------

struct Fixture {
    w: World,
    account: AccountSettings,
    provider: Arc<FakeMailProvider>,
    store: Arc<InMemoryRuleStore>,
    extractor: Arc<FakeBodyExtractor>,
    service: Arc<RuleProcessingService>,
    changes: Recorder<RuleAnnotationsChanged>,
}
impl Fixture {
    fn new(rules: Vec<MailRule>) -> Self {
        Self::with_evaluator(rules, Arc::new(RuleEvaluator::default()))
    }
    fn with_evaluator(rules: Vec<MailRule>, evaluator: Arc<dyn RuleEvaluation>) -> Self {
        let w = World::new(FactoryMode::PerAccount);
        let account = manage_account("Work");
        w.set_accounts(std::slice::from_ref(&account));
        w.store.edit(|c| c.rules = rules);
        let provider = w.provider(account.id);
        provider.set_capabilities(MANAGE);
        let store = InMemoryRuleStore::new(w.cache.clone());
        let extractor = Arc::new(FakeBodyExtractor::default());
        let service = create(&w, &store, evaluator, Some(extractor.clone()));
        let changes = Recorder::new(service.subscribe_annotations_changed());
        Self { w, account, provider, store, extractor, service, changes }
    }
    fn set_rules(&self, rules: Vec<MailRule>) {
        self.w.store.edit(|c| c.rules = rules);
    }
    fn set_account(&self, change: impl FnOnce(&mut AccountSettings)) {
        self.w.set_accounts(&[with(&self.account, change)]);
    }
    fn message(&self, id: &str, subject: &str) -> MessageSummary {
        with(&summary(self.account.id, id), |m| {
            m.subject = subject.to_owned();
            m.from = Some(address("sender@example.com"));
            m.size_bytes = Some(500);
        })
    }
    fn add(&self, id: &str, subject: &str) -> MessageKey {
        self.add_with(id, subject, |_| {})
    }
    fn add_with(&self, id: &str, subject: &str, change: impl FnOnce(&mut MessageSummary)) -> MessageKey {
        let message = with(&self.message(id, subject), change);
        self.w.cache.add_message(message.clone());
        message.key
    }
    fn add_many(&self, count: usize, subject: &str) -> Vec<MessageKey> {
        (0..count).map(|i| self.add(&format!("m{i}"), subject)).collect()
    }
    fn report(&self, new: &[MessageKey], changed: &[MessageKey]) -> SyncCycleReport {
        SyncCycleReport {
            account_id: self.account.id,
            success: true,
            newly_discovered: new.to_vec(),
            discovered_by_initial_sync: vec![],
            changed: changed.to_vec(),
        }
    }
    async fn process(&self, report: SyncCycleReport) {
        self.service.process_cycle(&report, &ct()).await.unwrap();
    }
    async fn new_mail(&self, keys: &[MessageKey]) {
        self.process(self.report(keys, &[])).await;
    }
    async fn changed_mail(&self, keys: &[MessageKey]) {
        self.process(self.report(&[], keys)).await;
    }
    async fn failed_cycle(&self, keys: &[MessageKey]) {
        self.process(SyncCycleReport { success: false, ..self.report(keys, &[]) }).await;
    }
    async fn run(&self, keys: &[MessageKey], execute_server_actions: bool) -> RuleRunSummary {
        let request = RuleRunRequest {
            account_id: self.account.id,
            messages: keys.to_vec(),
            execute_server_actions,
            confirmed: None,
            handoffs: Default::default(),
        };
        self.service.run(request, &ct()).await.unwrap()
    }
    async fn recompute(&self) -> RuleRunSummary {
        self.service.recompute_annotations(&ct()).await.unwrap()
    }
    async fn ensure(&self, keys: &[MessageKey]) -> std::collections::HashMap<MessageKey, RuleAnnotation> {
        self.service.ensure_annotations(self.account.id, keys, &ct()).await.unwrap()
    }
    fn categories(&self, key: &MessageKey) -> Vec<String> {
        self.store.peek(key).expect("an annotation").categories
    }
    fn has_matches(&self, key: &MessageKey) -> bool {
        !self.store.peek(key).expect("an annotation").matched_rule_ids.is_empty()
    }
    fn executed(&self) -> Vec<K> {
        self.provider.executed_kinds()
    }
    /// Outcome, action and reason of every history entry.
    fn history(&self) -> Vec<(O, A, Option<String>)> {
        self.store.history().into_iter().map(|e| (e.outcome, e.action, e.reason)).collect()
    }
    fn downloads(&self) -> usize {
        self.provider.raw_downloads.load(SeqCst)
    }
    fn serve_body(&self, body: &'static str) {
        self.provider.on_raw(move |(_, max)| raw(body, max));
    }
}
fn raw(body: &str, max: u64) -> ProviderResult<Vec<u8>> {
    let bytes = format!("Subject: s\r\n\r\n{body}").into_bytes();
    if bytes.len() as u64 > max { Err(failure(E::LimitExceeded, "Too large.")) } else { Ok(bytes) }
}
fn address(address: &str) -> MailAddress {
    MailAddress { display_name: Some("Sender".to_owned()), address: address.to_owned() }
}
fn create(
    w: &World,
    store: &Arc<InMemoryRuleStore>,
    evaluator: Arc<dyn RuleEvaluation>,
    body_extractor: Option<Arc<dyn MessageBodyTextExtractor>>,
) -> Arc<RuleProcessingService> {
    RuleProcessingService::new(RuleProcessingDependencies {
        configuration_store: w.store.clone(),
        cache: w.cache.clone(),
        annotations: store.clone(),
        history: store.clone(),
        ledger: store.clone(),
        operations: Arc::new(w.operations(w.cache.clone())),
        providers: w.registry.clone(),
        evaluator,
        events: w.events.clone(),
        body_extractor,
        clock: w.clock.clone(),
        accounts: w.accounts.clone(),
        agents: None,
    })
}
fn entry(outcome: O, action: A, reason: &str) -> (O, A, Option<String>) {
    (outcome, action, Some(reason.to_owned()))
}
fn has_warning(summary: &RuleRunSummary, kind: W) -> bool {
    summary.warnings.iter().any(|w| w.kind == kind)
}

// ----- Annotations -----------------------------------------------------------------------------------------------------

#[tokio::test(start_paused = true)]
async fn highlight_and_category_are_persisted_for_new_messages_and_change_is_announced() {
    let actions = vec![highlight("#ff8800"), category("Work"), category("work")];
    let f = Fixture::new(vec![rule("Boss", subject_contains("report"), actions)]);
    let (key, other) = (f.add("m1", "Quarterly report"), f.add("m2", "Lunch"));
    f.new_mail(&[key.clone(), other.clone()]).await;

    let annotation = f.store.peek(&key).unwrap();
    assert_eq!(annotation.highlight_color.as_deref(), Some("#FF8800"));
    assert_eq!((annotation.categories, annotation.matched_rule_names), (vec!["Work".to_owned()], vec!["Boss".to_owned()]));
    assert!(!annotation.suppress_notification);
    assert!(!f.has_matches(&other));
    assert_eq!(f.store.color(&other), None);
    let changes = f.changes.all();
    assert_eq!(changes.len(), 1);
    assert_eq!(changes[0].account_id, Some(f.account.id));
    assert!(changes[0].keys.contains(&key));
    assert!(f.executed().is_empty());
}

#[tokio::test(start_paused = true)]
async fn unchanged_annotations_are_not_rewritten_on_resync() {
    let f = Fixture::new(vec![rule("Boss", subject_contains("report"), vec![highlight("#FF0000")])]);
    let key = f.add("m1", "report");
    f.new_mail(std::slice::from_ref(&key)).await;
    f.changed_mail(&[key]).await;
    assert_eq!((f.store.save_calls.load(SeqCst), f.changes.count()), (1, 1));
}

#[tokio::test(start_paused = true)]
async fn local_actions_of_simulation_rules_are_applied_without_server_calls() {
    let actions = vec![highlight("#00FF00"), act(A::SuppressNotification), act(A::MarkRead)];
    let f = Fixture::new(vec![simulated(rule("Sim", subject_contains("x"), actions))]);
    let key = f.add("m1", "x");
    f.new_mail(std::slice::from_ref(&key)).await;
    assert_eq!(f.store.color(&key).as_deref(), Some("#00FF00"));
    // A rule in simulation never changes what is announced.
    assert!(!f.store.peek(&key).unwrap().suppress_notification);
    assert!(f.executed().is_empty());
}

#[tokio::test(start_paused = true)]
async fn rule_change_recomputes_annotations_of_all_cached_messages_in_the_background() {
    let red = rule("Color", subject_contains("a"), vec![highlight("#FF0000")]);
    let f = Fixture::new(vec![red.clone()]);
    let keys = f.add_many(BATCH_SIZE + 30, "a");
    f.recompute().await;
    assert!(keys.iter().all(|k| f.store.color(k).as_deref() == Some("#FF0000")));
    f.set_rules(vec![MailRule { actions: vec![highlight("#0000FF")], ..red }]);
    f.service.request_recompute();
    f.service.when_recompute_idle().await;
    assert!(keys.iter().all(|k| f.store.color(k).as_deref() == Some("#0000FF")));
    assert!(f.changes.all().iter().any(|c| c.is_bulk_change));
    assert!(f.executed().is_empty());
}

#[tokio::test(start_paused = true)]
async fn rule_change_detected_during_cycle_schedules_recompute_even_without_new_mail() {
    let red = rule("Color", subject_contains("a"), vec![highlight("#FF0000")]);
    let f = Fixture::new(vec![red.clone()]);
    let (old, fresh) = (f.add("old", "a"), f.add("new", "a"));
    f.new_mail(std::slice::from_ref(&old)).await;
    f.set_rules(vec![MailRule { actions: vec![highlight("#00FF00")], ..red.clone() }]);
    f.new_mail(std::slice::from_ref(&fresh)).await;
    f.service.when_recompute_idle().await;
    assert_eq!([&old, &fresh].map(|k| f.store.color(k).unwrap()), ["#00FF00", "#00FF00"]);

    // For example a PopMan import that wrote rules directly to the configuration.
    f.set_rules(vec![MailRule { actions: vec![highlight("#0000FF")], ..red }]);
    f.new_mail(&[]).await;
    f.service.when_recompute_idle().await;
    assert_eq!(f.store.color(&old).as_deref(), Some("#0000FF"));
}

#[tokio::test(start_paused = true)]
async fn recompute_without_enabled_rules_clears_annotations() {
    let color = rule("Color", subject_contains("a"), vec![highlight("#FF0000")]);
    let f = Fixture::new(vec![color.clone()]);
    let key = f.add("m1", "a");
    f.recompute().await;
    assert!(f.store.peek(&key).is_some());
    f.set_rules(vec![MailRule { is_enabled: false, ..color }]);
    f.recompute().await;
    assert_eq!(f.store.peek(&key), None);
    assert!(f.ensure(&[key]).await.is_empty());
}

#[tokio::test(start_paused = true)]
async fn recompute_is_not_stopped_by_many_messages_of_an_account_that_is_no_longer_configured() {
    let f = Fixture::new(vec![rule("Color", subject_contains("a"), vec![highlight("#FF0000")])]);
    let orphan = AccountId::new_random();
    for i in 0..BATCH_SIZE + 20 {
        f.w.cache.add_message(with(&summary(orphan, &format!("o{i}")), |m| m.received_utc = Some(start_time() + minutes(1))));
    }
    let older = f.add_many(5, "a");
    f.recompute().await;
    assert!(older.iter().all(|k| f.store.color(k).as_deref() == Some("#FF0000")));
}

#[tokio::test(start_paused = true)]
async fn account_rename_makes_annotations_outdated_and_accounts_changed_schedules_a_recompute() {
    let f = Fixture::new(vec![rule("Work", condition(F::Account, Op::Contains, "Office"), vec![category("office")])]);
    let key = f.add("m1", "a");
    f.service.start();
    f.service.when_recompute_idle().await;
    assert!(f.categories(&key).is_empty());
    f.set_account(|a| a.display_name = "Office".to_owned());
    f.w.accounts.notify_accounts_changed_externally();
    until("the recomputation", || f.categories(&key) == ["office"]).await;
    f.service.stop().await;
}

#[tokio::test(start_paused = true)]
async fn ensure_annotations_evaluates_missing_ones_without_server_actions() {
    let f = Fixture::new(vec![rule("Quiet", subject_contains("a"), vec![act(A::SuppressNotification), act(A::Flag)])]);
    let (key, foreign) = (f.add("m1", "a"), key(AccountId::new_random(), "x"));
    let annotations = f.ensure(&[key.clone(), foreign.clone()]).await;
    assert!(annotations[&key].suppress_notification);
    assert!(!annotations.contains_key(&foreign));
    assert!(f.executed().is_empty());
}

#[tokio::test(start_paused = true)]
async fn suppressed_notification_clears_the_new_flag_but_only_for_matching_messages() {
    let f = Fixture::new(vec![rule("Quiet", subject_contains("news"), vec![act(A::SuppressNotification)])]);
    let keys = [f.add("m1", "newsletter"), f.add("m2", "hello")];
    f.w.cache.mark_new(&keys).await.unwrap();
    f.new_mail(&keys).await;
    assert_eq!([0, 1].map(|i| f.w.cache.local(&keys[i]).is_new), [false, true]);
    assert!(!f.w.cache.peek(&keys[0]).unwrap().is_effectively_read());
}

#[tokio::test(start_paused = true)]
async fn stop_processing_order_and_account_scope_are_respected() {
    let f = Fixture::new(vec![]);
    let later = rule("Later", subject_contains("a"), vec![highlight("#0000FF"), category("later")]);
    let first = rule("First", subject_contains("a"), vec![highlight("#FF0000")]);
    let elsewhere = rule("Elsewhere", subject_contains("b"), vec![highlight("#00FF00")]);
    let here = rule("Here", subject_contains("b"), vec![category("here")]);
    f.set_rules(vec![
        ordered(2, later),
        MailRule { stop_processing: true, ..ordered(1, first) },
        MailRule { account_scope: vec![AccountId::new_random()], ..elsewhere },
        MailRule { account_scope: vec![f.account.id], ..ordered(3, here) },
    ]);
    let (a, b) = (f.add("m1", "a"), f.add("m2", "b"));
    f.new_mail(&[a.clone(), b.clone()]).await;
    let annotation = f.store.peek(&a).unwrap();
    assert_eq!(annotation.highlight_color.as_deref(), Some("#FF0000"));
    assert_eq!(annotation.matched_rule_names, ["First"]);
    assert!(annotation.categories.is_empty());
    assert_eq!((f.store.color(&b), f.categories(&b)), (None, vec!["here".to_owned()]));
}

#[tokio::test(start_paused = true)]
async fn account_rule_assignment_restricts_the_rules() {
    let assigned = rule("Assigned", subject_contains("a"), vec![category("assigned")]);
    let f = Fixture::new(vec![assigned.clone(), rule("Other", subject_contains("a"), vec![category("other")])]);
    f.set_account(|a| a.rule_ids = vec![assigned.id]);
    let key = f.add("m1", "a");
    f.new_mail(std::slice::from_ref(&key)).await;
    assert_eq!(f.categories(&key), ["assigned"]);
}

// ----- Server actions --------------------------------------------------------------------------------------------------

#[tokio::test(start_paused = true)]
async fn simulation_never_calls_operations_and_records_what_it_would_do_once() {
    let f = Fixture::new(vec![simulated(rule("Spam", subject_contains("win"), vec![act(A::MarkRead), act(A::MoveToTrash)]))]);
    let key = f.add("m1", "You win");
    f.new_mail(std::slice::from_ref(&key)).await;
    f.changed_mail(&[key]).await;
    let summary = f.run(&[], true).await;
    assert!(f.executed().is_empty());
    assert_eq!(summary.actions_executed, 0);
    let history = f.history();
    assert_eq!(history.len(), 2);
    assert!(history.contains(&(O::Simulated, A::MarkRead, None)));
    assert!(history.contains(&entry(O::Simulated, A::MoveToTrash, reasons::NOT_AUTHORIZED)));
    assert!(f.store.history().iter().all(|e| e.subject.as_deref() == Some("You win")));
}

#[tokio::test(start_paused = true)]
async fn active_non_destructive_action_executes_once_and_is_never_repeated() {
    let f = Fixture::new(vec![rule("Flag it", subject_contains("invoice"), vec![act(A::Flag)])]);
    let keys = [f.add("m1", "invoice 42")];
    f.new_mail(&keys).await;
    // The server state did not change in the cache (no sync yet); neither a re-sync, a re-evaluation nor a restart
    // repeats it.
    f.changed_mail(&keys).await;
    f.run(&[], true).await;
    let restarted = create(&f.w, &f.store, Arc::new(RuleEvaluator::default()), None);
    restarted.process_cycle(&f.report(&[], &keys), &ct()).await.unwrap();
    let requests = f.provider.execute_requests();
    assert_eq!(requests.len(), 1);
    assert_eq!((requests[0].kind, requests[0].messages.as_slice()), (K::Flag, &keys[..]));
    assert_eq!(f.history(), [(O::Executed, A::Flag, None)]);
}

#[tokio::test(start_paused = true)]
async fn an_ambiguous_destructive_action_is_never_repeated() {
    let f = Fixture::new(vec![authorized(rule("Trash", subject_contains("spam"), vec![act(A::MoveToTrash)]))]);
    f.provider.on_execute(|_| Err(failure(E::Network, "Connection lost.")));
    let keys = [f.add("m1", "spam")];
    f.new_mail(&keys).await;
    f.changed_mail(&keys).await;
    f.run(&keys, true).await;
    assert_eq!(f.executed(), [K::MoveToTrash]);
    assert_eq!(f.w.cache.recorded_states().last(), Some(&OperationState::Ambiguous));
    assert!(f.w.cache.peek(&keys[0]).is_some());
}

#[tokio::test(start_paused = true)]
async fn edited_rule_is_a_new_definition_and_may_act_again_but_renamed_rule_is_not() {
    let original = rule("Flag", subject_contains("a"), vec![act(A::MarkRead)]);
    let f = Fixture::new(vec![original.clone()]);
    let keys = [f.add("m1", "a")];
    f.new_mail(&keys).await;
    let renamed = MailRule { name: "Renamed".to_owned(), order: 5, ..original };
    f.set_rules(vec![renamed.clone()]);
    f.changed_mail(&keys).await;
    assert_eq!(f.executed(), [K::MarkRead]);
    f.set_rules(vec![MailRule { actions: vec![act(A::MarkRead), act(A::Flag)], ..renamed }]);
    f.changed_mail(&keys).await;
    assert_eq!(f.executed(), [K::MarkRead, K::MarkRead, K::Flag]);
}

#[tokio::test(start_paused = true)]
async fn mark_read_without_server_read_state_marks_the_message_read_locally() {
    let f = Fixture::new(vec![rule("Read", subject_contains("a"), vec![act(A::MarkRead)])]);
    f.provider.set_capabilities(MANAGE.without(C::MARK_READ_UNREAD));
    let keys = [f.add_with("m1", "a", |m| m.is_read = None)];
    f.w.cache.mark_new(&keys).await.unwrap();
    f.new_mail(&keys).await;
    assert!(f.executed().is_empty());
    let local = f.w.cache.local(&keys[0]);
    assert_eq!((local.local_read, local.is_new), (Some(true), false));
    assert_eq!(f.history(), [entry(O::Executed, A::MarkRead, reasons::LOCAL_ONLY)]);
}

#[tokio::test(start_paused = true)]
async fn mark_read_on_read_only_pop3_account_marks_locally_once_without_contacting_the_server() {
    let f = Fixture::new(vec![rule("Read", subject_contains("a"), vec![act(A::MarkRead), act(A::Flag)])]);
    f.set_account(|a| (a.protocol, a.access_mode) = (MailProtocol::Pop3, AccessMode::ReadOnly));
    let keys = [f.add_with("m1", "a", |m| m.is_read = None)];
    f.w.cache.mark_new(&keys).await.unwrap();
    f.new_mail(&keys).await;
    assert!(f.executed().is_empty());
    let local = f.w.cache.local(&keys[0]);
    assert_eq!((local.local_read, local.is_new), (Some(true), false));
    let history = f.history();
    assert_eq!(history.len(), 2);
    assert!(history.contains(&entry(O::Executed, A::MarkRead, reasons::LOCAL_ONLY)));
    assert!(history.contains(&entry(O::Skipped, A::Flag, reasons::READ_ONLY_ACCOUNT)));

    // The user marks it unread again: the rule does not repeat the action.
    f.w.cache.set_local_read(&keys, Some(false)).await.unwrap();
    f.changed_mail(&keys).await;
    assert_eq!(f.w.cache.local(&keys[0]).local_read, Some(false));
}

#[tokio::test(start_paused = true)]
async fn already_applied_state_is_not_sent_and_consumes_the_action() {
    let f = Fixture::new(vec![rule("Read", subject_contains("a"), vec![act(A::MarkRead)])]);
    let keys = [f.add_with("m1", "a", |m| m.is_read = Some(true))];
    f.new_mail(&keys).await;
    assert_eq!(f.history(), [entry(O::Skipped, A::MarkRead, reasons::ALREADY_APPLIED)]);
    // The user marks the message unread in another client; the server reports it as changed.
    f.add("m1", "a");
    f.changed_mail(&keys).await;
    assert!(f.executed().is_empty());
}

#[tokio::test(start_paused = true)]
async fn destructive_action_without_authorization_is_skipped() {
    let f = Fixture::new(vec![rule("Trash", subject_contains("a"), vec![act(A::MoveToTrash)])]);
    let keys = [f.add("m1", "a")];
    f.new_mail(&keys).await;
    f.changed_mail(&keys).await;
    assert!(f.executed().is_empty());
    assert_eq!(f.history(), [entry(O::Skipped, A::MoveToTrash, reasons::NOT_AUTHORIZED)]);
}

#[tokio::test(start_paused = true)]
async fn server_actions_on_read_only_account_are_skipped_even_when_authorized() {
    let f = Fixture::new(vec![authorized(rule("Trash", subject_contains("a"), vec![act(A::MoveToTrash), act(A::Flag)]))]);
    f.set_account(|a| a.access_mode = AccessMode::ReadOnly);
    f.new_mail(&[f.add("m1", "a")]).await;
    assert!(f.executed().is_empty());
    let history = f.history();
    assert_eq!(history.len(), 2);
    assert!(history.iter().all(|e| e.2.as_deref() == Some(reasons::READ_ONLY_ACCOUNT)));
}

#[tokio::test(start_paused = true)]
async fn authorized_active_destructive_action_on_manage_account_moves_to_trash_through_the_operation_service() {
    let actions = vec![act(A::MarkRead), act(A::MoveToTrash)];
    let f = Fixture::new(vec![authorized(rule("Trash", subject_contains("spam"), actions))]);
    f.new_mail(&[f.add("m1", "spam")]).await;
    // Non-destructive first: after a move the key is no longer valid.
    assert_eq!(f.executed(), [K::MarkRead, K::MoveToTrash]);
    assert!(f.history().iter().all(|e| e.0 == O::Executed));
    let records = f.w.cache.operation_records();
    assert!(records.iter().any(|r| r.kind == K::MoveToTrash && r.state == OperationState::Confirmed));
}

#[tokio::test(start_paused = true)]
async fn move_to_folder_uses_the_target_folder_and_missing_capability_is_recorded_as_failure() {
    let f = Fixture::new(vec![
        authorized(rule("Move", subject_contains("news"), vec![act_with(A::MoveToFolder, "Archive/News")])),
        authorized(rule("Spam", subject_contains("junk"), vec![act(A::ReportSpam)])),
    ]);
    f.provider.set_capabilities(MANAGE.without(C::REPORT_SPAM));
    f.new_mail(&[f.add("m1", "news"), f.add("m2", "junk")]).await;
    let requests = f.provider.execute_requests();
    assert_eq!(requests.len(), 1);
    assert_eq!((requests[0].kind, requests[0].target_folder_id.as_deref()), (K::MoveToFolder, Some("Archive/News")));
    let failed: Vec<_> = f.history().into_iter().filter(|e| e.0 == O::Failed).collect();
    assert_eq!(failed, [entry(O::Failed, A::ReportSpam, rejection_codes::CAPABILITY_MISSING)]);
}

#[tokio::test(start_paused = true)]
async fn destructive_maximum_per_run_is_enforced_and_the_rest_can_run_later() {
    let f = Fixture::new(vec![authorized(rule("Trash", subject_contains("spam"), vec![act(A::MoveToTrash)]))]);
    f.w.store.edit(|c| c.general.max_destructive_rule_actions_per_run = 2);
    let keys = f.add_many(5, "spam");
    let first = f.run(&keys, true).await;
    assert_eq!(f.executed().len(), 2);
    assert!(first.destructive_limit_reached && has_warning(&first, W::DestructiveLimitReached));
    assert_eq!((first.actions_executed, first.actions_skipped), (2, 3));
    let limited = f.history().into_iter().filter(|e| e.2.as_deref() == Some(reasons::DESTRUCTIVE_LIMIT_REACHED)).count();
    assert_eq!(limited, 3);

    let second = f.run(&keys, true).await;
    let targets: std::collections::HashSet<_> = f.provider.execute_requests().into_iter().flat_map(|r| r.messages).collect();
    assert_eq!((f.executed().len(), targets.len(), second.destructive_limit_reached), (4, 4, true));
}

#[tokio::test(start_paused = true)]
async fn zero_maximum_disables_destructive_actions_but_not_others() {
    let actions = vec![act(A::Flag), act(A::MoveToTrash)];
    let f = Fixture::new(vec![authorized(rule("Trash", subject_contains("spam"), actions))]);
    f.w.store.edit(|c| c.general.max_destructive_rule_actions_per_run = 0);
    f.new_mail(&[f.add("m1", "spam")]).await;
    assert_eq!(f.executed(), [K::Flag]);
}

#[tokio::test(start_paused = true)]
async fn protect_from_an_earlier_rule_blocks_destructive_actions() {
    let trash_all = rule("Trash all", subject_contains("offer"), vec![act(A::MoveToTrash), highlight("#123456")]);
    let f = Fixture::new(vec![
        ordered(1, rule("White list", sender_is("friend@example.com"), vec![act(A::Protect)])),
        ordered(2, authorized(trash_all)),
    ]);
    let friend = f.add_with("m1", "offer", |m| m.from = Some(address("friend@example.com")));
    let shop = f.add_with("m2", "offer", |m| m.from = Some(address("shop@example.net")));
    f.new_mail(&[friend.clone(), shop.clone()]).await;
    let requests = f.provider.execute_requests();
    assert_eq!(requests.len(), 1);
    assert_eq!(requests[0].messages, [shop]);
    assert_eq!(f.store.color(&friend).as_deref(), Some("#123456"));
    assert!(f.store.history().iter().any(|e| e.message == friend && e.reason.as_deref() == Some(reasons::PROTECTED)));
}

#[tokio::test(start_paused = true)]
async fn message_restored_from_trash_under_a_new_key_is_not_trashed_again() {
    let f = Fixture::new(vec![authorized(rule("Trash", subject_contains("offer"), vec![act(A::MoveToTrash)]))]);
    let add = |uid: &str, message_id: &str| {
        f.add_with(&format!("INBOX\n1\n{uid}"), "offer", |m| m.internet_message_id = Some(message_id.to_owned()))
    };
    f.new_mail(&[add("10", "<abc@example.com>")]).await;
    assert_eq!(f.executed().len(), 1);

    // Moved back by the user: the server assigns a new UID; a UIDVALIDITY reset looks the same.
    let restored = add("11", "<abc@example.com>");
    f.new_mail(std::slice::from_ref(&restored)).await;
    f.changed_mail(std::slice::from_ref(&restored)).await;
    assert_eq!(f.executed().len(), 1);
    let entries: Vec<_> = f.store.history().into_iter().filter(|e| e.message == restored).collect();
    assert_eq!(entries.len(), 1);
    assert_eq!((entries[0].outcome, entries[0].reason.as_deref()), (O::Skipped, Some(reasons::ALREADY_PROCESSED)));

    // A different message (other Message-ID) is still processed.
    f.new_mail(&[add("12", "<def@example.com>")]).await;
    assert_eq!(f.executed().len(), 2);
}

#[tokio::test(start_paused = true)]
async fn failed_or_cancelled_cycle_annotates_locally_and_defers_server_actions_to_the_next_successful_cycle() {
    for cancelled in [false, true] {
        let f = Fixture::new(vec![rule("Flag", subject_contains("a"), vec![act(A::Flag), highlight("#FF0000")])]);
        let keys = [f.add("m1", "a")];
        if cancelled {
            let cancel = ct();
            cancel.cancel();
            let report = SyncCycleReport { success: false, ..f.report(&keys, &[]) };
            // Either result is fine; the actions must be remembered.
            let _ = f.service.process_cycle(&report, &cancel).await;
        } else {
            f.failed_cycle(&keys).await;
            assert_eq!(f.store.color(&keys[0]).as_deref(), Some("#FF0000"));
        }
        assert!(f.executed().is_empty());
        f.new_mail(&[]).await;
        f.new_mail(&[]).await;
        assert_eq!(f.executed(), [K::Flag]);
    }
}

struct PanicOnce(RuleEvaluator, AtomicBool);
impl RuleEvaluation for PanicOnce {
    fn evaluate(&self, rules: &[Arc<MailRule>], context: &RuleEvaluationContext<'_>) -> RuleEvaluationResult {
        assert!(!self.1.swap(false, SeqCst), "evaluator bug (simulated)");
        self.0.evaluate(rules, context)
    }
}

#[tokio::test(start_paused = true)]
async fn deferred_server_actions_are_restored_when_processing_fails_and_run_once_on_the_next_cycle() {
    let evaluator = Arc::new(PanicOnce(RuleEvaluator::default(), AtomicBool::new(false)));
    let flag = rule("Flag", subject_contains("a"), vec![act(A::Flag)]);
    let f = Fixture::with_evaluator(vec![flag], evaluator.clone());
    let keys = [f.add("m1", "a")];
    f.failed_cycle(&keys).await;
    evaluator.1.store(true, SeqCst);
    let (service, report) = (f.service.clone(), f.report(&[], &[]));
    let failed: Result<ApplicationResult<()>, _> = tokio::spawn(async move { service.process_cycle(&report, &ct()).await }).await;
    assert!(!matches!(failed, Ok(Ok(()))));
    assert!(f.executed().is_empty());
    f.new_mail(&[]).await;
    assert_eq!(f.executed().len(), 1);
    f.new_mail(&[]).await;
    assert_eq!(f.executed().len(), 1);
}

struct PanicOnSubject(RuleEvaluator);
impl RuleEvaluation for PanicOnSubject {
    fn evaluate(&self, rules: &[Arc<MailRule>], context: &RuleEvaluationContext<'_>) -> RuleEvaluationResult {
        assert_ne!(context.message.subject, "a panic", "evaluator bug (simulated)");
        self.0.evaluate(rules, context)
    }
}

#[tokio::test(start_paused = true)]
async fn actions_that_already_happened_stay_in_the_history_when_processing_fails() {
    let flag = rule("Flag", subject_contains("a"), vec![act(A::Flag)]);
    let f = Fixture::with_evaluator(vec![flag], Arc::new(PanicOnSubject(RuleEvaluator::default())));
    let report = f.report(&[f.add("m1", "a"), f.add("m2", "a panic")], &[]);
    assert!(f.service.process_cycle(&report, &ct()).await.is_err());
    assert_eq!(f.executed(), [K::Flag]);
    assert_eq!(f.history(), [(O::Executed, A::Flag, None)]);
}

#[tokio::test(start_paused = true)]
async fn unknown_account_is_ignored() {
    let f = Fixture::new(vec![rule("Flag", subject_contains("a"), vec![act(A::Flag)])]);
    let foreign = with(&summary(AccountId::new_random(), "m1"), |m| m.subject = "a".to_owned());
    f.w.cache.add_message(foreign.clone());
    let account_id = foreign.key.account_id;
    f.process(SyncCycleReport { account_id, ..f.report(std::slice::from_ref(&foreign.key), &[]) }).await;
    assert_eq!(f.store.peek(&foreign.key), None);
    assert!(f.history().is_empty());
}

#[tokio::test(start_paused = true)]
async fn start_registers_as_cycle_processor_and_stop_removes_it() {
    let f = Fixture::new(vec![]);
    assert!(f.w.events.processors().is_empty());
    f.service.start();
    f.service.start();
    assert_eq!(f.w.events.processors().len(), 1);
    f.service.stop().await;
    assert!(f.w.events.processors().is_empty());
}

#[tokio::test(start_paused = true)]
async fn simulate_evaluates_unsaved_rules_and_writes_nothing() {
    let f = Fixture::new(vec![]);
    let key = f.add("m1", "Invoice 1");
    f.add("m2", "Hello");
    let draft = authorized(rule("Draft", subject_contains("invoice"), vec![act(A::MoveToTrash)]));
    let request = RuleSimulationRequest { accounts: vec![f.account.id], ..Default::default() };
    let result = f.service.simulate(&[draft], &request, &ct()).await.unwrap();
    assert_eq!((result.messages_evaluated, result.matches.len()), (2, 1));
    assert_eq!((&result.matches[0].key, result.matches[0].subject.as_str()), (&key, "Invoice 1"));
    assert_eq!(f.store.peek(&key), None);
    assert!(f.history().is_empty() && f.executed().is_empty());
}

// ----- Bodies ----------------------------------------------------------------------------------------------------------

#[tokio::test(start_paused = true)]
async fn body_is_not_fetched_when_no_rule_needs_it() {
    let f = Fixture::new(vec![rule("Subject", subject_contains("a"), vec![highlight("#FF0000")])]);
    f.serve_body("hello");
    f.new_mail(&[f.add("m1", "a")]).await;
    assert_eq!((f.downloads(), f.extractor.calls.load(SeqCst)), (0, 0));
}

#[tokio::test(start_paused = true)]
async fn body_is_fetched_once_bounded_and_reused_from_memory() {
    let f = Fixture::new(vec![rule("Body", body_contains("unsubscribe"), vec![highlight("#AAAAAA")])]);
    let requested = Arc::new(AtomicUsize::new(0));
    let recorded = requested.clone();
    f.provider.on_raw(move |(_, max)| {
        recorded.store(max as usize, SeqCst);
        raw("Click to UNSUBSCRIBE now", max)
    });
    let keys = [f.add_with("m1", "news", |m| m.size_bytes = Some(1000))];
    f.new_mail(&keys).await;
    f.changed_mail(&keys).await;
    f.set_rules(vec![rule("Body", body_contains("unsubscribe"), vec![highlight("#BBBBBB")])]);
    f.recompute().await;
    assert_eq!(f.downloads(), 1);
    assert_eq!(f.service.cached_body_count(), 1);
    assert_eq!(requested.load(SeqCst), RuleExecutionSettings::default().max_body_fetch_bytes as usize);
    assert_eq!(f.store.color(&keys[0]).as_deref(), Some("#BBBBBB"));
}

#[tokio::test(start_paused = true)]
async fn body_too_large_disabled_or_over_budget_is_not_fetched_and_produces_a_warning() {
    let f = Fixture::new(vec![rule("Body", body_contains("x"), vec![highlight("#AAAAAA")])]);
    f.serve_body("x");
    let large = f.add_with("large", "s", |m| m.size_bytes = Some(10_000_000));
    let summary = f.run(std::slice::from_ref(&large), false).await;
    assert!(has_warning(&summary, W::BodyUnavailable) && !f.has_matches(&large));

    f.w.store.edit(|c| c.rule_execution.allow_body_fetch_for_rules = false);
    let summary = f.run(&[f.add("small", "s")], false).await;
    assert!(has_warning(&summary, W::BodyUnavailable));
    assert_eq!(f.downloads(), 0);

    f.w.store.edit(|c| {
        c.rule_execution = RuleExecutionSettings { max_body_fetches_per_cycle: 2, ..Default::default() };
    });
    let many = f.add_many(5, "s");
    let summary = f.run(&many, false).await;
    assert_eq!((f.downloads(), summary.bodies_fetched), (2, 2));
    assert_eq!(many.iter().filter(|k| f.has_matches(k)).count(), 2);
}

#[tokio::test(start_paused = true)]
async fn body_download_failure_is_a_warning_and_stops_further_downloads_of_the_run() {
    let f = Fixture::new(vec![rule("Body", body_contains("x"), vec![highlight("#AAAAAA")])]);
    f.provider.on_raw(|_| Err(failure(E::Network, "Connection lost.")));
    let keys = f.add_many(5, "s");
    let summary = f.run(&keys, false).await;
    assert_eq!((f.downloads(), summary.messages_evaluated), (1, 5));
    assert!(has_warning(&summary, W::BodyUnavailable));
    assert!(!f.has_matches(&keys[0]));
}

#[tokio::test(start_paused = true)]
async fn body_without_extractor_is_unavailable() {
    let f = Fixture::new(vec![rule("Body", body_contains("x"), vec![highlight("#AAAAAA")])]);
    f.serve_body("x");
    let service = create(&f.w, &f.store, Arc::new(RuleEvaluator::default()), None);
    let messages = vec![f.add("m1", "s")];
    let request = RuleRunRequest {
        account_id: f.account.id,
        messages,
        execute_server_actions: false,
        confirmed: None,
        handoffs: Default::default(),
    };
    let summary = service.run(request, &ct()).await.unwrap();
    assert_eq!(f.downloads(), 0);
    assert!(has_warning(&summary, W::BodyUnavailable));
}

#[tokio::test(start_paused = true)]
async fn recompute_and_failed_cycles_never_download_bodies() {
    let f = Fixture::new(vec![rule("Body", body_contains("x"), vec![highlight("#AAAAAA")])]);
    f.serve_body("x");
    let keys = f.add_many(3, "s");
    assert_eq!(f.recompute().await.messages_evaluated, 3);
    assert!(!f.has_matches(&keys[0]));
    let fresh = [f.add("fresh", "s")];
    f.failed_cycle(&fresh).await;
    assert!(f.store.peek(&fresh[0]).is_some());
    assert_eq!(f.downloads(), 0);
}

#[tokio::test(start_paused = true)]
async fn disabled_account_is_evaluated_locally_without_downloads_or_server_actions() {
    let f = Fixture::new(vec![
        rule("Body", body_contains("x"), vec![highlight("#AAAAAA")]),
        ordered(1, rule("Flag", subject_contains("s"), vec![act(A::Flag), category("seen")])),
    ]);
    f.set_account(|a| a.is_enabled = false);
    f.serve_body("x");
    let keys = [f.add("m1", "s")];
    f.new_mail(&keys).await;
    f.run(&keys, true).await;
    f.ensure(&keys).await;
    assert_eq!(f.downloads(), 0);
    assert!(f.executed().is_empty());
    assert_eq!(f.categories(&keys[0]), ["seen"]);
}

// ----- Regular expression limits ---------------------------------------------------------------------------------------

struct Counting(RuleEvaluator, Uuid, AtomicUsize);
impl RuleEvaluation for Counting {
    fn evaluate(&self, rules: &[Arc<MailRule>], context: &RuleEvaluationContext<'_>) -> RuleEvaluationResult {
        self.2.fetch_add(usize::from(rules.iter().any(|r| r.id == self.1)), SeqCst);
        self.0.evaluate(rules, context)
    }
}

#[tokio::test(start_paused = true)]
async fn repeated_regex_timeouts_are_warnings_and_suspend_the_rule_for_the_rest_of_the_run() {
    let costly = rule("Evil", evil(), vec![highlight("#FF0000")]);
    let counting = Arc::new(Counting(limited_evaluator(), costly.id, AtomicUsize::new(0)));
    let plain = ordered(1, rule("Plain", subject_contains("a"), vec![category("plain")]));
    let f = Fixture::with_evaluator(vec![costly.clone(), plain], counting.clone());
    let keys = f.add_many(8, &evil_subject());
    let summary = f.run(&keys, false).await;
    assert_eq!(counting.2.load(SeqCst), MAX_REGEX_TIMEOUTS_PER_RULE);
    assert!(has_warning(&summary, W::RegexTimeout));
    assert!(summary.warnings.iter().any(|w| w.rule_id == costly.id && w.message.contains("rest of this run")));
    assert!(keys.iter().all(|k| f.categories(k) == ["plain"] && f.store.color(k).is_none()));
    // A new run starts with a fresh breaker.
    f.run(&keys[..1], false).await;
    assert_eq!(counting.2.load(SeqCst), MAX_REGEX_TIMEOUTS_PER_RULE + 1);
}

#[tokio::test(start_paused = true)]
async fn suspended_protect_rule_holds_back_destructive_actions_until_the_rules_change() {
    let protect = rule("Keep", evil(), vec![act(A::Protect)]);
    let trash = ordered(1, authorized(rule("Trash", subject_contains("a"), vec![act(A::MoveToTrash)])));
    let f = Fixture::with_evaluator(vec![protect.clone(), trash.clone()], Arc::new(limited_evaluator()));
    let keys = f.add_many(6, &evil_subject());
    f.new_mail(&keys).await;
    // From the first timeout on it is unknown whether the rule protects the messages.
    // Each message that reached the limit itself is decided; the others, not tried yet, wait without an entry.
    assert!(f.executed().is_empty());
    assert_eq!(f.history().len(), MAX_REGEX_TIMEOUTS_PER_RULE);
    f.new_mail(&[]).await;
    assert!(f.executed().is_empty());
    assert_eq!(f.history().len(), keys.len());
    let conditions = RuleConditionGroup { conditions: vec![subject_contains("zzz")], ..Default::default() };
    f.set_rules(vec![MailRule { conditions, ..protect }, trash]);
    f.new_mail(&keys).await;
    let targets: std::collections::HashSet<_> = f.provider.execute_requests().into_iter().flat_map(|r| r.messages).collect();
    assert_eq!((f.executed().len(), targets.len()), (keys.len(), keys.len()));
    f.service.when_recompute_idle().await;
}

// ----- Marks for deletion ----------------------------------------------------------------------------------------------

fn mark_junk() -> MailRule {
    rule("Junk", subject_contains("win"), vec![act(A::MarkForDeletion)])
}

#[tokio::test(start_paused = true)]
async fn mark_for_deletion_on_read_only_account_without_authorization_marks_locally_once() {
    let f = Fixture::new(vec![mark_junk()]);
    f.set_account(|a| a.access_mode = AccessMode::ReadOnly);
    let keys = [f.add("m1", "You win"), f.add("m2", "Lunch")];
    f.new_mail(&keys).await;
    f.changed_mail(&keys[..1]).await;
    assert!(f.executed().is_empty());
    assert_eq!(f.w.cache.get_marked_for_delete().await.unwrap(), &keys[..1]);
    assert_eq!(f.history(), [entry(O::Executed, A::MarkForDeletion, reasons::LOCAL_ONLY)]);
    // The list is told to refresh so the row appears struck through.
    assert!(f.changes.all().iter().any(|c| c.keys.contains(&keys[0])));
}

#[tokio::test(start_paused = true)]
async fn mark_for_deletion_is_not_repeated_after_the_user_unmarked() {
    let f = Fixture::new(vec![mark_junk()]);
    let keys = [f.add("m1", "You win")];
    f.new_mail(&keys).await;
    f.w.cache.set_marked_for_delete(&keys, false).await.unwrap();
    f.changed_mail(&keys).await;
    f.run(&[], true).await;
    assert!(!f.w.cache.local(&keys[0]).marked_for_delete);
    assert_eq!(f.history().iter().filter(|e| e.0 == O::Executed).count(), 1);
}

#[tokio::test(start_paused = true)]
async fn mark_for_deletion_on_a_message_the_user_already_marked_is_already_applied() {
    let f = Fixture::new(vec![mark_junk()]);
    let keys = [f.add("m1", "You win")];
    f.w.cache.set_marked_for_delete(&keys, true).await.unwrap();
    f.new_mail(&keys).await;
    f.changed_mail(&keys).await;
    assert_eq!(f.history(), [entry(O::Skipped, A::MarkForDeletion, reasons::ALREADY_APPLIED)]);
    assert!(f.w.cache.local(&keys[0]).marked_for_delete);
}

#[tokio::test(start_paused = true)]
async fn mark_for_deletion_in_simulation_is_only_recorded() {
    let f = Fixture::new(vec![simulated(mark_junk())]);
    let key = f.add("m1", "You win");
    f.new_mail(std::slice::from_ref(&key)).await;
    assert!(!f.w.cache.local(&key).marked_for_delete);
    assert_eq!(f.history(), [(O::Simulated, A::MarkForDeletion, None)]);
}

#[tokio::test(start_paused = true)]
async fn mark_for_deletion_is_blocked_by_protect() {
    let f = Fixture::new(vec![
        ordered(1, rule("White list", sender_is("friend@example.com"), vec![act(A::Protect)])),
        ordered(2, mark_junk()),
    ]);
    let friend = f.add_with("m1", "win", |m| m.from = Some(address("friend@example.com")));
    let shop = f.add("m2", "win");
    f.new_mail(&[friend.clone(), shop.clone()]).await;
    assert_eq!(f.w.cache.get_marked_for_delete().await.unwrap(), [shop]);
    assert!(f.store.history().iter().any(|e| e.message == friend && e.reason.as_deref() == Some(reasons::PROTECTED)));
}

// ----- Helpers ---------------------------------------------------------------------------------------------------------

// ----- Reach: messages that are listed already -------------------------------------------------------------------------

fn reaching(reach: RuleReach, rule: MailRule) -> MailRule {
    MailRule { applies_to: reach, ..rule }
}
fn trash_rule(reach: RuleReach, subject: &str) -> MailRule {
    reaching(reach, authorized(rule(subject, subject_contains(subject), vec![act(A::MoveToTrash)])))
}
impl Fixture {
    async fn quiet_cycle(&self) {
        self.new_mail(&[]).await;
    }
    fn touched(&self) -> Vec<String> {
        let mut ids: Vec<_> = self.store.history().into_iter().map(|e| e.message.provider_message_id).collect();
        ids.sort();
        ids
    }
}

#[tokio::test(start_paused = true)]
async fn only_a_wider_reach_acts_on_listed_messages() {
    for (reach, expected) in
        [(RuleReach::New, vec![]), (RuleReach::Unread, vec!["unread"]), (RuleReach::All, vec!["read", "read-here", "unread"])]
    {
        let f = Fixture::new(vec![trash_rule(reach, "x")]);
        f.add("unread", "x");
        f.add_with("read", "x", |m| m.is_read = Some(true));
        let local = f.add("read-here", "x");
        f.w.cache.set_local_read(&[local], Some(true)).await.unwrap();
        f.add("other", "y");
        f.quiet_cycle().await;
        f.quiet_cycle().await;
        assert_eq!(f.touched(), expected, "{reach:?}");
        assert_eq!(f.executed().len(), expected.len());
    }
}

#[tokio::test(start_paused = true)]
async fn a_rule_for_new_messages_does_not_act_on_listed_ones_but_keeps_its_place() {
    let first = ordered(1, authorized(rule("New", subject_contains("x"), vec![act(A::ReportSpam), act(A::Flag), category("N")])));
    let f = Fixture::new(vec![first, ordered(2, trash_rule(RuleReach::All, "x"))]);
    let key = f.add("m1", "x");
    f.quiet_cycle().await;
    assert!(f.executed().is_empty());
    assert_eq!(f.history(), [entry(O::Skipped, A::MoveToTrash, reasons::CONFLICTING_DESTRUCTIVE_ACTION)]);
    assert_eq!(f.categories(&key), ["N"]);

    // A new message belongs to the first rule.
    let f2 = Fixture::new(f.w.store.current().rules);
    f2.new_mail(&[f2.add("m2", "x")]).await;
    f2.quiet_cycle().await;
    assert_eq!(f2.executed(), [K::Flag, K::ReportSpam]);
}

#[tokio::test(start_paused = true)]
async fn a_listed_message_that_was_moved_or_may_have_been_is_left_alone() {
    for state in [OperationState::Confirmed, OperationState::Ambiguous] {
        let f = Fixture::new(vec![trash_rule(RuleReach::All, "x")]);
        if state == OperationState::Ambiguous {
            f.provider.on_execute(|_| Err(failure(E::Network, "Connection lost.")));
        }
        let moved = operation(K::MoveToTrash, f.account.id, &[f.add("m1", "x")]);
        f.w.operations(f.w.cache.clone()).execute(moved, &ct()).await.unwrap();
        assert_eq!(f.w.cache.recorded_states().last(), Some(&state));
        f.quiet_cycle().await;
        assert_eq!(f.executed(), [K::MoveToTrash], "{state:?}");
    }
}

#[tokio::test(start_paused = true)]
async fn listed_messages_stay_protected_and_simulation_only_records() {
    let protect = ordered(1, rule("Protect", subject_contains("keep"), vec![act(A::Protect)]));
    let f = Fixture::new(vec![protect, ordered(2, trash_rule(RuleReach::All, "x"))]);
    f.add("m1", "x keep");
    f.quiet_cycle().await;
    assert!(f.executed().is_empty());
    assert_eq!(f.history(), [entry(O::Skipped, A::MoveToTrash, reasons::PROTECTED)]);

    for changed in [
        simulated(trash_rule(RuleReach::All, "x")),
        MailRule { destructive_actions_authorized: false, ..trash_rule(RuleReach::All, "x") },
        MailRule { is_enabled: false, ..trash_rule(RuleReach::All, "x") },
    ] {
        let f = Fixture::new(vec![changed]);
        f.add("m1", "x");
        f.quiet_cycle().await;
        assert!(f.executed().is_empty());
    }
}

#[tokio::test(start_paused = true)]
async fn listed_messages_over_the_maximum_follow_after_the_next_cycles_without_noise() {
    let f = Fixture::new(vec![trash_rule(RuleReach::All, "x")]);
    f.w.store.edit(|c| c.general.max_destructive_rule_actions_per_run = 2);
    f.add_many(5, "x");
    for expected in [2, 4, 5, 5] {
        f.quiet_cycle().await;
        assert_eq!(f.executed().len(), expected);
        assert_eq!(f.history().len(), expected);
    }
    // No actions at all when the maximum is zero, and the pass still ends.
    let f = Fixture::new(vec![trash_rule(RuleReach::All, "x")]);
    f.w.store.edit(|c| c.general.max_destructive_rule_actions_per_run = 0);
    f.add_many(3, "x");
    f.quiet_cycle().await;
    assert!(f.executed().is_empty() && f.history().is_empty());
}

#[tokio::test(start_paused = true)]
async fn listed_messages_are_looked_at_again_after_a_change_of_the_rules_or_an_hour() {
    let f = Fixture::new(vec![trash_rule(RuleReach::New, "x")]);
    f.add("m1", "x");
    f.quiet_cycle().await;
    assert!(f.executed().is_empty());
    f.w.store.edit(|c| c.rules[0].applies_to = RuleReach::Unread);
    f.quiet_cycle().await;
    assert_eq!(f.executed().len(), 1);

    let key = f.add_with("m2", "x", |m| m.is_read = Some(true));
    f.quiet_cycle().await;
    f.w.cache.set_local_read(std::slice::from_ref(&key), Some(false)).await.unwrap();
    advance(minutes(59)).await;
    f.quiet_cycle().await;
    assert_eq!(f.executed().len(), 1);
    advance(minutes(2)).await;
    f.quiet_cycle().await;
    assert_eq!(f.executed().len(), 2);
}

#[tokio::test(start_paused = true)]
async fn a_failed_cycle_a_read_only_or_a_disabled_account_leaves_listed_messages_alone() {
    let f = Fixture::new(vec![trash_rule(RuleReach::All, "x")]);
    f.add("m1", "x");
    f.failed_cycle(&[]).await;
    assert!(f.executed().is_empty() && f.history().is_empty());
    f.set_account(|a| a.is_enabled = false);
    f.quiet_cycle().await;
    assert!(f.executed().is_empty() && f.history().is_empty());
    f.set_account(|a| a.access_mode = AccessMode::ReadOnly);
    f.quiet_cycle().await;
    assert!(f.executed().is_empty());
    assert_eq!(f.history(), [entry(O::Skipped, A::MoveToTrash, reasons::READ_ONLY_ACCOUNT)]);
}

#[tokio::test(start_paused = true)]
async fn texts_of_listed_messages_are_downloaded_once_and_within_the_limit_of_each_cycle() {
    let body = reaching(RuleReach::All, authorized(rule("Body", body_contains("win"), vec![act(A::MoveToTrash)])));
    let f = Fixture::new(vec![body]);
    f.w.store.edit(|c| c.rule_execution.max_body_fetches_per_cycle = 2);
    f.serve_body("you win");
    f.add_many(5, "x");
    for expected in [2, 4, 5, 5] {
        f.quiet_cycle().await;
        assert_eq!((f.downloads(), f.executed().len()), (expected, expected));
    }
    advance(minutes(61)).await;
    f.quiet_cycle().await;
    assert_eq!(f.downloads(), 5);
}

#[tokio::test(start_paused = true)]
async fn nothing_is_deleted_while_it_is_unknown_whether_a_rule_above_protects_the_message() {
    let guard = |order| ordered(order, rule("Guard", body_contains("keep"), vec![act(A::Protect)]));
    let delete = authorized(rule("Delete", subject_contains("x"), vec![act(A::DeletePermanently), act(A::Flag)]));
    for (rules, expected) in [
        (vec![guard(1), ordered(2, delete.clone())], vec![K::Flag]),
        (vec![ordered(1, delete.clone()), guard(2)], vec![K::Flag, K::DeletePermanently]),
    ] {
        let f = Fixture::new(rules);
        f.provider.set_capabilities(C(MANAGE.0 | C::PERMANENT_DELETE.0));
        f.provider.on_raw(|_| Err(failure(E::NotFound, "gone")));
        f.new_mail(&[f.add("m1", "x")]).await;
        assert_eq!(f.executed(), expected);
        if expected.len() == 1 {
            assert!(f.history().contains(&entry(O::Skipped, A::DeletePermanently, reasons::PROTECTION_UNKNOWN)));
        }
    }
}

#[tokio::test(start_paused = true)]
async fn a_rule_above_that_would_move_the_message_keeps_its_place_without_its_text() {
    let invoices = ordered(1, authorized(rule("Invoices", body_contains("invoice"), vec![act(A::MoveToTrash)])));
    let delete = authorized(rule("Delete", subject_contains("x"), vec![act(A::DeletePermanently)]));
    let f = Fixture::new(vec![invoices, ordered(2, reaching(RuleReach::All, delete))]);
    f.provider.set_capabilities(C(MANAGE.0 | C::PERMANENT_DELETE.0));
    f.serve_body("your invoice");
    f.add("m1", "x");
    f.quiet_cycle().await;
    assert!(f.executed().is_empty());
    // An hour later the text is no longer in memory and is not downloaded again.
    f.service.forget_bodies();
    advance(minutes(61)).await;
    f.quiet_cycle().await;
    assert!(f.executed().is_empty());
    assert!(f.history().contains(&entry(O::Skipped, A::DeletePermanently, reasons::PROTECTION_UNKNOWN)));
}

#[tokio::test(start_paused = true)]
async fn a_new_message_waits_until_the_text_for_the_rule_above_can_be_read() {
    let keep = ordered(1, rule("Keep", body_contains("keep"), vec![act(A::Protect)]));
    let f = Fixture::new(vec![keep, ordered(2, authorized(rule("Trash", subject_contains("x"), vec![act(A::MoveToTrash)])))]);
    f.w.store.edit(|c| c.rule_execution.max_body_fetches_per_cycle = 2);
    f.serve_body("other");
    f.new_mail(&f.add_many(5, "x")).await;
    for expected in [2, 4, 5] {
        assert_eq!(f.executed().len(), expected);
        f.new_mail(&[]).await;
    }
    // The text of a message that is too large never comes.
    f.new_mail(&[f.add_with("large", "x", |m| m.size_bytes = Some(10_000_000))]).await;
    assert_eq!(f.executed().len(), 5);
    assert!(f.history().contains(&entry(O::Skipped, A::MoveToTrash, reasons::PROTECTION_UNKNOWN)));
}

#[tokio::test(start_paused = true)]
async fn a_rule_that_stops_the_processing_holds_back_deletion_when_it_times_out_but_only_below_it() {
    let stop = MailRule { stop_processing: true, ..ordered(2, rule("Stop", evil(), vec![category("a")])) };
    let trash = |order| ordered(order, authorized(rule("Trash", subject_contains("a"), vec![act(A::MoveToTrash)])));
    for (order, expected) in [(3, 0), (1, 5)] {
        let f = Fixture::with_evaluator(vec![stop.clone(), trash(order)], Arc::new(limited_evaluator()));
        f.new_mail(&f.add_many(5, &evil_subject())).await;
        assert_eq!(f.executed().len(), expected);
        // A confirmed run decides now and leaves nothing for later.
        if expected == 0 {
            let g = Fixture::with_evaluator(vec![stop.clone(), trash(order)], Arc::new(limited_evaluator()));
            let keys = g.add_many(1, &evil_subject());
            let confirmed = Some([(keys[0].clone(), A::MoveToTrash)].into());
            let request = RuleRunRequest {
                account_id: g.account.id,
                messages: keys,
                execute_server_actions: true,
                confirmed,
                handoffs: Default::default(),
            };
            assert_eq!(g.service.run(request, &ct()).await.unwrap().actions_skipped, 1);
            g.set_rules(vec![trash(order)]);
            g.new_mail(&[]).await;
            assert!(g.executed().is_empty());
        }
    }
}

#[tokio::test(start_paused = true)]
async fn one_message_whose_text_cannot_be_read_does_not_hold_up_the_listed_ones() {
    for category in [E::NotFound, E::Network] {
        let body = reaching(RuleReach::All, authorized(rule("Body", body_contains("win"), vec![act(A::MoveToTrash)])));
        let f = Fixture::new(vec![body]);
        f.w.store.edit(|c| c.rule_execution.max_body_fetches_per_cycle = 1);
        let keys = f.add_many(3, "x");
        f.provider.on_raw(
            move |(key, max)| {
                if key == keys[1] { Err(failure(category, "not this one")) } else { raw("you win", max) }
            },
        );
        for _ in 0..4 {
            f.quiet_cycle().await;
        }
        assert_eq!(f.executed().len(), 2, "{category:?}");
    }
}

// ----- Permanent deletion and runs on demand ---------------------------------------------------------------------------

#[tokio::test(start_paused = true)]
async fn permanent_deletion_needs_the_authorization_manage_access_and_the_capability() {
    let delete = |allowed| MailRule {
        destructive_actions_authorized: allowed,
        ..rule("Delete", subject_contains("x"), vec![act(A::DeletePermanently)])
    };
    let run = |allowed, mode, capable: bool| async move {
        let f = Fixture::new(vec![delete(allowed)]);
        f.set_account(|a| a.access_mode = mode);
        f.provider.set_capabilities(if capable { C(MANAGE.0 | C::PERMANENT_DELETE.0) } else { MANAGE });
        let key = f.add("m1", "x");
        f.new_mail(std::slice::from_ref(&key)).await;
        f.changed_mail(&[key]).await;
        (f.executed(), f.history())
    };
    let (executed, history) = run(true, AccessMode::Manage, true).await;
    assert_eq!((executed, history), (vec![K::DeletePermanently], vec![(O::Executed, A::DeletePermanently, None)]));
    for (allowed, mode, capable, expected) in [
        (false, AccessMode::Manage, true, entry(O::Skipped, A::DeletePermanently, reasons::NOT_AUTHORIZED)),
        (true, AccessMode::ReadOnly, true, entry(O::Skipped, A::DeletePermanently, reasons::READ_ONLY_ACCOUNT)),
        // It never falls back to another action.
        (true, AccessMode::Manage, false, entry(O::Failed, A::DeletePermanently, rejection_codes::CAPABILITY_MISSING)),
    ] {
        assert_eq!(run(allowed, mode, capable).await, (vec![], vec![expected]));
    }
}

#[tokio::test(start_paused = true)]
async fn a_run_on_demand_acts_again_but_only_as_confirmed() {
    let f = Fixture::new(vec![authorized(rule("Junk", subject_contains("x"), vec![act(A::MoveToTrash), act(A::Flag)]))]);
    f.provider.set_capabilities(MANAGE);
    let keys = f.add_many(3, "x");
    let run = |confirmed: &[(usize, A)]| {
        let confirmed = confirmed.iter().map(|(i, kind)| (keys[*i].clone(), *kind)).collect();
        let (account_id, messages) = (f.account.id, keys.clone());
        RuleRunRequest {
            account_id,
            messages,
            execute_server_actions: true,
            confirmed: Some(confirmed),
            handoffs: Default::default(),
        }
    };
    f.service.run(run(&[(0, A::MoveToTrash), (1, A::DeletePermanently), (2, A::Flag)]), &ct()).await.unwrap();
    assert_eq!(f.executed().iter().filter(|k| **k == K::MoveToTrash).count(), 1);
    assert_eq!(f.executed().iter().filter(|k| **k == K::Flag).count(), 1);

    // The user wants it although the rule has handled the message before, for example when it was moved back.
    let request = RuleSimulationRequest { messages: vec![keys[1].clone()], ..Default::default() };
    let dry = f.service.simulate(&f.w.store.current().rules, &request, &ct()).await.unwrap();
    assert_eq!((dry.messages_evaluated, dry.matches.len()), (1, 1));
    f.service.run(run(&[(1, A::MoveToTrash)]), &ct()).await.unwrap();
    f.w.cache.add_message(f.message("m1", "x"));
    f.service.run(run(&[(1, A::MoveToTrash)]), &ct()).await.unwrap();
    assert_eq!(f.executed().iter().filter(|k| **k == K::MoveToTrash).count(), 3);
}

#[tokio::test(start_paused = true)]
async fn costly_messages_do_not_hold_up_the_others() {
    let stop = MailRule { stop_processing: true, ..rule("Stop", evil(), vec![category("a")]) };
    for reach in [RuleReach::New, RuleReach::All] {
        let trash = reaching(reach, authorized(rule("Trash", subject_contains("a"), vec![act(A::MoveToTrash)])));
        let f = Fixture::with_evaluator(vec![stop.clone(), ordered(1, trash)], Arc::new(limited_evaluator()));
        let mut keys = f.add_many(4, &evil_subject());
        keys.push(f.add("plain", "a plain one"));
        f.new_mail(if reach == RuleReach::New { &keys } else { &[] }).await;
        for _ in 0..3 {
            f.quiet_cycle().await;
        }
        assert_eq!(f.executed(), [K::MoveToTrash], "{reach:?}");
        // The others are left alone for good and the history says why.
        let held_back = entry(O::Skipped, A::MoveToTrash, reasons::PROTECTION_UNKNOWN);
        assert_eq!(f.history().iter().filter(|e| **e == held_back).count(), 4);
    }
}

#[tokio::test(start_paused = true)]
async fn a_text_that_never_arrives_does_not_hold_up_new_messages() {
    let keep = rule("Keep", body_contains("keep"), vec![act(A::Protect)]);
    let trash = ordered(1, authorized(rule("Trash", subject_contains("x"), vec![act(A::MoveToTrash)])));
    let f = Fixture::new(vec![keep, trash]);
    let keys = f.add_many(4, "x");
    let broken = keys[0].clone();
    f.provider.on_raw(
        move |(key, max)| {
            if key == broken { Err(failure(E::Network, "the connection was closed")) } else { raw("other", max) }
        },
    );
    f.new_mail(&keys).await;
    assert!(f.executed().is_empty() && f.history().is_empty());
    f.quiet_cycle().await;
    assert_eq!(f.executed().len(), 3);
    for _ in 0..6 {
        f.quiet_cycle().await;
    }
    let attempts = f.downloads();
    f.quiet_cycle().await;
    assert_eq!((f.executed().len(), f.downloads()), (3, attempts));
    assert!(f.history().contains(&entry(O::Skipped, A::MoveToTrash, reasons::PROTECTION_UNKNOWN)));
}

#[tokio::test(start_paused = true)]
async fn actions_for_listed_messages_are_sent_in_parts_and_stop_when_the_connection_is_lost() {
    let read = reaching(RuleReach::All, rule("Read", subject_contains("x"), vec![act(A::MarkRead)]));
    let f = Fixture::new(vec![read.clone()]);
    f.add_many(250, "x");
    for expected in [100, 200, 250, 250] {
        f.quiet_cycle().await;
        assert_eq!(f.executed().len(), expected);
    }

    let f = Fixture::new(vec![read]);
    f.add_many(5, "x");
    f.provider.on_execute(|_| Err(failure(E::Network, "gone")));
    f.quiet_cycle().await;
    assert_eq!(f.history().len(), 1);
    f.quiet_cycle().await;
    assert_eq!(f.history().len(), 2);
}

#[tokio::test(start_paused = true)]
async fn a_failure_of_one_message_or_rule_does_not_stop_the_other_rules() {
    for (code, attempts) in [("AlreadyInTarget", 20), ("CapabilityMissing", 1)] {
        let flag = ordered(2, reaching(RuleReach::All, rule("Flag", subject_contains("y"), vec![act(A::Flag)])));
        let f = Fixture::new(vec![ordered(1, trash_rule(RuleReach::All, "x")), flag]);
        f.add_many(20, "x");
        for i in 0..20 {
            f.add(&format!("y{i}"), "y");
        }
        f.provider.on_execute(move |request| {
            let failed = request.kind == K::MoveToTrash;
            let outcome = |key: &MessageKey| MessageOperationOutcome {
                key: key.clone(),
                state: if failed { OperationState::Failed } else { OperationState::Confirmed },
                error_code: failed.then(|| code.to_owned()),
                detail: None,
            };
            let outcomes = request.messages.iter().map(outcome).collect();
            Ok(MessageOperationResult { operation_id: request.operation_id, outcomes })
        });
        f.quiet_cycle().await;
        let count = |kind| f.executed().iter().filter(|k| **k == kind).count();
        assert_eq!((count(K::MoveToTrash), count(K::Flag)), (attempts, 20), "{code}");
    }
}

#[tokio::test(start_paused = true)]
async fn an_impossible_action_does_not_disable_the_other_actions_of_the_rule() {
    let both = authorized(rule("Both", subject_contains("x"), vec![act(A::Flag), act(A::MoveToTrash)]));
    let f = Fixture::new(vec![reaching(RuleReach::All, both)]);
    f.provider.set_capabilities(C(MANAGE.0 & !C::FLAG_UNFLAG.0));
    f.add_many(10, "x");
    f.quiet_cycle().await;
    assert_eq!(f.executed(), [K::MoveToTrash; 10]);
    assert_eq!(f.history().iter().filter(|e| e.1 == A::Flag).count(), 1);
}

#[tokio::test(start_paused = true)]
async fn a_maximum_of_zero_does_not_end_the_pass_for_other_actions() {
    let flag = ordered(1, reaching(RuleReach::All, rule("Flag", subject_contains("x"), vec![act(A::Flag)])));
    let f = Fixture::new(vec![flag, ordered(2, trash_rule(RuleReach::All, "x"))]);
    f.w.store.edit(|c| c.general.max_destructive_rule_actions_per_run = 0);
    f.add_many(150, "x");
    f.quiet_cycle().await;
    f.quiet_cycle().await;
    assert_eq!(f.executed().len(), 150);
}

#[tokio::test(start_paused = true)]
async fn the_user_can_have_a_text_downloaded_again_after_repeated_failures() {
    let f = Fixture::new(vec![rule("Body", body_contains("win"), vec![category("won")])]);
    f.provider.on_raw(|_| Err(failure(E::Network, "gone")));
    let keys = [f.add("m1", "x")];
    for _ in 0..5 {
        f.run(&keys, false).await;
    }
    f.serve_body("you win");
    f.new_mail(&keys).await;
    assert!(f.categories(&keys[0]).is_empty());
    f.run(&keys, false).await;
    assert_eq!(f.categories(&keys[0]), ["won"]);
}

#[tokio::test(start_paused = true)]
async fn notes_about_listed_messages_do_not_fill_the_history() {
    let f = Fixture::new(vec![simulated(trash_rule(RuleReach::All, "x"))]);
    f.add_many(450, "x");
    f.quiet_cycle().await;
    assert_eq!(f.history().len(), 200);
}

#[tokio::test(start_paused = true)]
async fn a_dry_run_says_what_a_rule_above_may_protect() {
    let keep = ordered(1, rule("Keep", body_contains("keep"), vec![act(A::Protect)]));
    let trash = ordered(2, authorized(rule("Trash", subject_contains("x"), vec![act(A::MoveToTrash)])));
    let position = Some((1, keep.id));
    let f = Fixture::new(vec![keep, trash]);
    f.serve_body("other");
    let keys = vec![f.add("m1", "x")];
    let request = RuleSimulationRequest { messages: keys.clone(), ..Default::default() };
    for expected in [position, None] {
        let dry = f.service.simulate(&f.w.store.current().rules, &request, &ct()).await.unwrap();
        assert_eq!(dry.matches[0].held_back_below, expected);
        f.run(&keys, false).await;
    }
}

fn matched(rule: MailRule, is_simulation: bool) -> RuleMatch {
    let actions = rule.actions.clone();
    RuleMatch { rule: Arc::new(rule), actions, is_simulation }
}
fn annotation(matches: Vec<RuleMatch>) -> RuleAnnotation {
    let result = RuleEvaluationResult { matches, ..Default::default() };
    build_annotation(&key(AccountId::new_random(), "m"), &result, "h", start_time())
}

#[test]
fn annotation_takes_first_colour_and_bounds_categories_and_sound_names() {
    let first = vec![highlight("bad"), highlight("#111111"), act_with(A::PlaySound, "..\\evil.wav")];
    let mut second = vec![highlight("#222222"), act_with(A::PlaySound, "chime")];
    second.extend((0..40).map(|i| category(&format!("c{i}"))));
    let matches =
        vec![matched(rule("A", subject_contains("a"), first), false), matched(rule("B", subject_contains("a"), second), false)];
    let annotation = annotation(matches);
    assert_eq!(annotation.highlight_color.as_deref(), Some("#111111"));
    assert_eq!(annotation.categories.len(), RuleAnnotation::MAX_CATEGORIES);
    assert_eq!((annotation.sound_requested, annotation.sound_name.as_deref()), (true, Some("chime")));
    assert_eq!(annotation.matched_rule_names, ["A", "B"]);
}

#[test]
fn simulation_matches_do_not_suppress_or_select_the_sound() {
    let actions = vec![act(A::SuppressNotification), act_with(A::PlaySound, "chime"), highlight("#123456")];
    let annotation = annotation(vec![matched(simulated(rule("Sim", subject_contains("a"), actions)), true)]);
    assert!(!annotation.suppress_notification && !annotation.sound_requested);
    assert_eq!(annotation.highlight_color.as_deref(), Some("#123456"));
}

#[test]
fn content_identity_depends_on_message_id_sender_and_subject() {
    let account = AccountId::new_random();
    let identity = |id: &str, sender: &str, subject: &str| {
        content_identity(&with(&summary(account, id), |m| {
            m.internet_message_id = Some("<id@x>".to_owned());
            m.from = Some(address(sender));
            m.subject = subject.to_owned();
        }))
        .unwrap()
    };
    let expected = identity("1", "A@x.org", "s");
    assert!(expected.provider_message_id.starts_with("\u{1}content:"));
    assert_eq!(identity("2", "a@x.org", "s"), expected);
    assert_ne!(identity("1", "A@x.org", "t"), expected);
    assert_ne!(identity("1", "b@x.org", "s"), expected);
}
