use super::rule_processing_service::{MANAGE, act, rule, subject_contains};
use crate::{agents::is_queued_message, rules::content_identity};
use crate::{
    agents::{AgentHandoffDependencies, AgentHandoffService, DELIVERY_TIMEOUT},
    rules::{RuleProcessingDependencies, RuleProcessingService, RuleRunRequest},
    sync::{SyncCycleProcessor, SyncCycleReport},
    testing::*,
};
use async_trait::async_trait;
use chrono::{DateTime, TimeDelta, Utc};
use mailmonitor_core::{
    accounts::AccountSettings,
    agents::*,
    authentication::{OAuthProviderRegistration, OAuthProviderRegistry},
    messages::{MailAddress, MessageKey, MessageSummary},
    providers::{ProviderCapabilities, ProviderErrorCategory},
    rules::{MailRule, RuleActionKind, RuleExecutionMode, evaluator::RuleEvaluator},
    storage::StorageResult,
};
use std::{
    collections::{HashSet, VecDeque},
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, Ordering::SeqCst},
    },
};
use tokio_util::sync::CancellationToken;
use uuid::Uuid;

struct NoRegistry;
impl OAuthProviderRegistry for NoRegistry {
    fn registrations(&self) -> Vec<Arc<OAuthProviderRegistration>> {
        vec![]
    }
    fn find(&self, _: &str) -> Option<Arc<OAuthProviderRegistration>> {
        None
    }
    fn find_by_email_domain(&self, _: &str) -> Option<Arc<OAuthProviderRegistration>> {
        None
    }
}

#[derive(Default)]
struct Store(
    Mutex<Vec<(HandoffCase, MessageKey, Option<MessageKey>)>>,
    /// Seen before.
    Mutex<Vec<MessageKey>>,
    /// Other keys of the same message.
    Mutex<Vec<MessageKey>>,
    /// The known Message-ID.
    Mutex<Option<String>>,
);
/// A message without sender and subject that is still the queued one.
fn place(key: MessageKey, message_id: Option<String>) -> MessagePlace {
    let message = MessageSummary { internet_message_id: message_id.clone(), ..MessageSummary::new(key.clone()) };
    let queued_identity = content_identity(&message).map(|key| key.provider_message_id);
    MessagePlace { key, queued_identity, message_id, sender_address: None, subject: String::new() }
}
#[async_trait]
impl HandoffStore for Store {
    async fn add(&self, case: HandoffCase, message: MessageKey, content: Option<MessageKey>) -> StorageResult<bool> {
        let mut cases = self.0.lock().unwrap();
        let known = |c: &(HandoffCase, MessageKey, Option<MessageKey>)| {
            c.0.rule_id == case.rule_id && (c.1 == message || (content.is_some() && c.2 == content))
        };
        let fresh = !cases.iter().any(known);
        if fresh {
            cases.push((case, message, content));
        }
        Ok(fresh)
    }
    async fn add_again(&self, case: HandoffCase, message: MessageKey, content: Option<MessageKey>) -> StorageResult<bool> {
        for earlier in self.0.lock().unwrap().iter_mut().filter(|c| c.1 == message && !c.0.state.is_open()) {
            (earlier.1.provider_message_id, earlier.2) = (earlier.0.id.to_string(), None);
        }
        self.add(case, message, content).await
    }
    async fn seen_before(&self, message: &MessageKey) -> StorageResult<bool> {
        Ok(self.1.lock().unwrap().contains(message))
    }
    async fn open_cases(&self) -> StorageResult<Vec<HandoffCase>> {
        Ok(self.0.lock().unwrap().iter().filter(|c| c.0.state.is_open()).map(|c| c.0.clone()).collect())
    }
    async fn update(&self, mut case: HandoffCase, expected: HandoffState) -> StorageResult<bool> {
        let mut cases = self.0.lock().unwrap();
        let Some(stored) = cases.iter_mut().find(|c| c.0.id == case.id && c.0.state == expected) else { return Ok(false) };
        if !case.state.is_open() {
            case.content = None;
        }
        stored.0 = case;
        Ok(true)
    }
    async fn sent_since(&self, target: Uuid, since: DateTime<Utc>) -> StorageResult<usize> {
        let sent = |c: &HandoffCase| {
            c.target_id == target && c.attempts > 0 && c.state != HandoffState::Waiting && c.next_attempt_utc >= since
        };
        Ok(self.0.lock().unwrap().iter().filter(|c| sent(&c.0)).count())
    }
    async fn message_places(&self, case: Uuid) -> StorageResult<Vec<MessagePlace>> {
        let cases = self.0.lock().unwrap();
        let own = cases.iter().find(|c| c.0.id == case && c.0.state.is_open()).map(|c| c.1.clone());
        let id = self.3.lock().unwrap().clone();
        Ok(own.into_iter().chain(self.2.lock().unwrap().clone()).map(|key| place(key, id.clone())).collect())
    }
    async fn history(&self, limit: usize) -> StorageResult<Vec<HandoffCase>> {
        Ok(self.0.lock().unwrap().iter().rev().take(limit).map(|c| c.0.clone()).collect())
    }
}

/// Answers with the prepared results, then with success. `None` never answers.
#[derive(Default)]
struct Adapter {
    results: Mutex<VecDeque<Option<HandoffError>>>,
    received: Mutex<Vec<HandoffContent>>,
    announcements: Mutex<Vec<u32>>,
    /// The agent is only notified and fetches the message.
    notifies: AtomicBool,
    configured: Mutex<Vec<bool>>,
}
#[async_trait]
impl HandoffTargetAdapter for Adapter {
    fn kind(&self) -> &'static str {
        "test"
    }
    async fn deliver(
        &self,
        _: &AgentTarget,
        _: Uuid,
        announcement: u32,
        content: &HandoffContent,
        _: &CancellationToken,
    ) -> Result<Handover, HandoffError> {
        self.received.lock().unwrap().push(content.clone());
        self.announcements.lock().unwrap().push(announcement);
        let result = self.results.lock().unwrap().pop_front();
        match result {
            None if self.notifies.load(SeqCst) => Ok(Handover::Notified),
            None => Ok(Handover::Complete),
            Some(Some(error)) => Err(error),
            Some(None) => std::future::pending().await,
        }
    }
    async fn configure(&self, settings: &AgentSettings) {
        self.configured.lock().unwrap().push(settings.enabled);
    }
}

/// The whole message is its text and also the content of every attachment.
struct Parser;
impl HandoffMessageParser for Parser {
    fn body(&self, raw: &[u8], text: bool, attachments: bool) -> Option<HandoffBody> {
        let content = String::from_utf8(raw.to_vec()).ok()?;
        Some(HandoffBody { text: text.then_some(content), attachments: attachments.then(Vec::new), ..Default::default() })
    }
    fn attachment(&self, raw: &[u8], index: usize) -> Option<AttachmentFile> {
        let data = AttachmentData::Other(raw.to_vec());
        (index < 2).then(|| AttachmentFile { name: index.to_string(), content_type: "x/y".into(), data })
    }
    /// The first line.
    fn message_id(&self, raw: &[u8]) -> Option<String> {
        String::from_utf8_lossy(raw).lines().next().map(str::to_owned)
    }
}

struct Fixture {
    w: World,
    account: AccountSettings,
    store: Arc<Store>,
    adapter: Arc<Adapter>,
    agents: Arc<AgentHandoffService>,
    rules: Arc<RuleProcessingService>,
}
impl Fixture {
    /// One allowed account and one allowed rule for messages whose subject contains "report".
    fn new() -> Self {
        let w = World::new(FactoryMode::PerAccount);
        let account = manage_account("Work");
        w.set_accounts(std::slice::from_ref(&account));
        w.provider(account.id).set_capabilities(MANAGE);
        let target = AgentTarget { id: Uuid::new_v4(), name: "Dot".into(), kind: "test".into() };
        let rule =
            MailRule { agent_handoff: Some(RuleHandoff::new(target.id)), ..rule("Reports", subject_contains("report"), vec![]) };
        w.store.edit(|c| {
            c.agents.set_enabled(true);
            c.agents.targets.push(target);
            c.agents.allow_account(&account, true);
            c.agents.allow_rule(&rule, true);
            c.rules = vec![rule];
        });
        let (store, adapter) = (Arc::new(Store::default()), Arc::new(Adapter::default()));
        let agents = service(&w, &store, &adapter);
        let rule_store = InMemoryRuleStore::new(w.cache.clone());
        let rules = RuleProcessingService::new(RuleProcessingDependencies {
            configuration_store: w.store.clone(),
            cache: w.cache.clone(),
            annotations: rule_store.clone(),
            history: rule_store.clone(),
            ledger: rule_store,
            operations: Arc::new(w.operations(w.cache.clone())),
            providers: w.registry.clone(),
            evaluator: Arc::new(RuleEvaluator::default()),
            events: w.events.clone(),
            body_extractor: None,
            clock: w.clock.clone(),
            accounts: w.accounts.clone(),
            agents: Some(agents.clone()),
        });
        Self { w, account, store, adapter, agents, rules }
    }
    /// Changes the rule and allows the changed one.
    fn change_rule(&self, change: impl FnOnce(&mut MailRule)) {
        self.w.store.edit(|c| {
            change(&mut c.rules[0]);
            c.agents.allow_rule(&c.rules[0], true);
        });
    }
    fn add_with(&self, id: &str, subject: &str, change: impl FnOnce(&mut MessageSummary)) -> MessageKey {
        let key = key(self.account.id, id);
        let mut message = MessageSummary {
            subject: subject.into(),
            from: Some(MailAddress { display_name: Some("Sender".into()), address: "sender@example.com".into() }),
            received_utc: Some(start_time()),
            ..summary(self.account.id, id)
        };
        change(&mut message);
        self.w.cache.add_message(message);
        key
    }
    fn add(&self, id: &str, subject: &str) -> MessageKey {
        self.add_with(id, subject, |_| ())
    }
    async fn cycle(&self, success: bool, new: &[MessageKey], initial: &[MessageKey], changed: &[MessageKey]) {
        let report = SyncCycleReport {
            account_id: self.account.id,
            success,
            newly_discovered: new.to_vec(),
            discovered_by_initial_sync: initial.to_vec(),
            changed: changed.to_vec(),
        };
        self.rules.process_cycle(&report, &ct()).await.unwrap();
        settle().await;
    }
    async fn new_mail(&self, keys: &[MessageKey]) {
        self.cycle(true, keys, &[], &[]).await;
    }
    fn received(&self) -> usize {
        self.adapter.received.lock().unwrap().len()
    }
    fn answer(&self, results: &[Option<HandoffError>]) {
        self.adapter.results.lock().unwrap().extend(results);
    }
    async fn states(&self) -> Vec<(HandoffState, Option<String>)> {
        self.agents.history(1000).await.unwrap().into_iter().rev().map(|c| (c.state, c.reason)).collect()
    }
    async fn single(&self) -> (HandoffState, Option<String>) {
        let states = self.states().await;
        assert_eq!(states.len(), 1, "{states:?}");
        states.into_iter().next().unwrap()
    }
}
fn service(w: &World, store: &Arc<Store>, adapter: &Arc<Adapter>) -> Arc<AgentHandoffService> {
    AgentHandoffService::new(AgentHandoffDependencies {
        configuration_store: w.store.clone(),
        store: store.clone(),
        registry: Arc::new(NoRegistry),
        adapters: vec![adapter.clone()],
        providers: w.registry.clone(),
        parser: Arc::new(Parser),
        clock: w.clock.clone(),
    })
}
fn state(state: HandoffState, reason: &str) -> (HandoffState, Option<String>) {
    (state, Some(reason.to_owned()))
}
use HandoffState::*;

#[tokio::test(start_paused = true)]
async fn a_new_matching_message_is_sent_once_with_little_data() {
    let f = Fixture::new();
    f.agents.start();
    let (report, other) = (f.add("1", "Your report\r\ncode 1234"), f.add("2", "Lunch"));
    f.new_mail(&[report.clone(), other]).await;
    assert_eq!(f.single().await, (Delivered, None));
    let content = f.adapter.received.lock().unwrap()[0].clone();
    assert_eq!((content.sender_name.as_str(), content.sender_address.as_str()), ("Sender", "sender@example.com"));
    assert_eq!((content.subject.as_str(), content.received_utc), ("Your report code […]", Some(start_time())));
    assert!(f.store.0.lock().unwrap()[0].0.content.is_none(), "the data is deleted afterwards");

    f.new_mail(std::slice::from_ref(&report)).await;
    f.cycle(true, &[], &[], &[report]).await;
    assert_eq!(f.received(), 1);
}

#[tokio::test(start_paused = true)]
async fn the_same_content_under_another_key_is_not_sent_again() {
    let f = Fixture::new();
    f.agents.start();
    let with_id = |m: &mut MessageSummary| m.internet_message_id = Some("<1@example.com>".into());
    f.new_mail(&[f.add_with("1", "report", with_id)]).await;
    f.new_mail(&[f.add_with("moved", "report", with_id)]).await;
    assert_eq!((f.received(), f.states().await.len()), (1, 1));
}

#[tokio::test(start_paused = true)]
async fn only_new_mail_is_offered() {
    let f = Fixture::new();
    f.agents.start();
    let key = f.add("1", "report");
    // The first listing of a folder, a changed message, a recomputation and a run on demand.
    f.cycle(true, std::slice::from_ref(&key), std::slice::from_ref(&key), &[]).await;
    f.cycle(true, &[], &[], std::slice::from_ref(&key)).await;
    f.rules.recompute_annotations(&ct()).await.unwrap();
    let request = RuleRunRequest {
        account_id: f.account.id,
        messages: vec![key],
        execute_server_actions: true,
        confirmed: None,
        handoffs: HashSet::new(),
    };
    f.rules.run(request, &ct()).await.unwrap();
    settle().await;
    assert!(f.states().await.is_empty());

    let old = f.add_with("2", "report", |m| m.received_utc = Some(start_time() - TimeDelta::days(8)));
    f.new_mail(&[old]).await;
    assert_eq!(f.single().await, state(Skipped, reasons::TOO_OLD));
    assert_eq!(f.received(), 0);
}

#[tokio::test(start_paused = true)]
async fn the_user_can_hand_over_selected_messages_again() {
    let f = Fixture::new();
    f.agents.start();
    let old = f.add_with("1", "report", |m| m.received_utc = Some(start_time() - TimeDelta::days(30)));
    let (other, lunch) = (f.add("2", "report"), f.add("3", "Lunch"));
    f.store.1.lock().unwrap().push(old.clone());
    let rule = mailmonitor_core::configuration::ConfigurationStore::load(&*f.w.store).await.unwrap().rules[0].id;
    let run = async |chosen: &[&MessageKey]| {
        let request = RuleRunRequest {
            account_id: f.account.id,
            messages: vec![old.clone(), other.clone(), lunch.clone()],
            execute_server_actions: true,
            confirmed: Some(HashSet::new()),
            handoffs: chosen.iter().map(|k| ((*k).clone(), rule)).collect(),
        };
        let summary = f.rules.run(request, &ct()).await.unwrap();
        settle().await;
        summary.handed_over
    };
    // Only the confirmed ones, and only those that the rule matches.
    assert_eq!((run(&[&old, &lunch]).await, f.received()), (1, 1));
    assert_eq!(f.single().await, (Delivered, None));
    assert_eq!((run(&[&old]).await, f.received()), (1, 2));
    assert_eq!(f.states().await, [(Delivered, None), (Delivered, None)]);

    // Not while the agent can still read the message.
    f.adapter.notifies.store(true, SeqCst);
    assert_eq!((run(&[&other]).await, f.received()), (1, 3));
    assert_eq!((run(&[&other]).await, f.received()), (0, 3));

    // The consents are needed as for new mail.
    f.w.store.edit(|c| c.agents.allow_account(&f.account, false));
    assert_eq!((run(&[&old]).await, f.received()), (0, 3));
}

#[tokio::test(start_paused = true)]
async fn mail_of_a_failed_cycle_is_offered_after_the_next_successful_one() {
    let f = Fixture::new();
    f.agents.start();
    let (new, first_listing) = (f.add("1", "report"), f.add("2", "report"));
    f.cycle(false, &[new, first_listing.clone()], &[first_listing], &[]).await;
    assert_eq!(f.received(), 0);
    f.new_mail(&[]).await;
    assert_eq!((f.received(), f.states().await.len()), (1, 1));
}

#[tokio::test(start_paused = true)]
async fn nothing_is_stored_or_sent_while_turned_off() {
    let f = Fixture::new();
    f.agents.start();
    f.w.store.edit(|c| c.agents.set_enabled(false));
    f.new_mail(&[f.add("1", "report")]).await;
    assert!(f.states().await.is_empty());
}

#[tokio::test(start_paused = true)]
async fn missing_consents_and_simulation_are_recorded_without_content() {
    let f = Fixture::new();
    f.agents.start();
    f.w.store.edit(|c| c.agents.allowed_accounts.clear());
    f.new_mail(&[f.add("1", "report")]).await;
    f.w.store.edit(|c| c.agents.allow_account(&c.accounts[0], true));
    f.w.store.edit(|c| c.agents.allowed_rules.clear());
    f.new_mail(&[f.add("2", "report")]).await;
    f.change_rule(|r| r.mode = RuleExecutionMode::Simulation);
    f.new_mail(&[f.add("3", "report")]).await;
    let expected = [state(Skipped, reasons::ACCOUNT_NOT_ALLOWED), state(Skipped, reasons::RULE_NOT_ALLOWED), (Simulated, None)];
    assert_eq!(f.states().await, expected);
    assert!(f.store.0.lock().unwrap().iter().all(|c| c.0.content.is_none()));
    assert_eq!(f.received(), 0);
}

#[tokio::test(start_paused = true)]
async fn a_withdrawn_consent_cancels_what_waits() {
    let f = Fixture::new();
    f.new_mail(&[f.add("1", "report")]).await;
    assert_eq!(f.single().await, (Waiting, None));
    f.w.store.edit(|c| c.agents.allowed_rules.clear());
    f.agents.start();
    settle().await;
    assert_eq!(f.single().await, state(Cancelled, reasons::RULE_NOT_ALLOWED));

    // While it waits for another attempt.
    f.change_rule(|_| ());
    f.answer(&[Some(HandoffError::NotSent)]);
    f.new_mail(&[f.add("2", "report")]).await;
    assert_eq!(f.states().await[1], state(Waiting, reasons::RETRY));
    f.w.store.edit(|c| c.agents.set_enabled(false));
    f.agents.refresh();
    settle().await;
    assert_eq!(f.states().await[1], state(Cancelled, reasons::TURNED_OFF));
    assert_eq!(f.received(), 1);
}

#[tokio::test(start_paused = true)]
async fn a_consent_given_again_does_not_cover_what_waits() {
    let f = Fixture::new();
    let changes: [&dyn Fn(&Fixture); 3] = [
        // The rule was changed and the changed one allowed.
        &|f| f.change_rule(|r| r.stop_processing = !r.stop_processing),
        // The main switch was off for a moment.
        &|f| {
            f.w.store.edit(|c| {
                c.agents.set_enabled(false);
                c.agents.set_enabled(true);
            })
        },
        &|f| {
            f.w.store.edit(|c| {
                c.agents.allow_account(&c.accounts[0], false);
                c.agents.allow_account(&c.accounts[0], true);
            })
        },
    ];
    for (i, change) in changes.iter().enumerate() {
        f.new_mail(&[f.add(&i.to_string(), "report")]).await;
        assert_eq!(f.states().await[i], (Waiting, None));
        change(&f);
    }
    f.agents.start();
    settle().await;
    assert_eq!(f.states().await, vec![state(Cancelled, reasons::CONSENT_CHANGED); 3]);
    assert_eq!(f.received(), 0);
}

#[tokio::test(start_paused = true)]
async fn saving_an_unchanged_consent_keeps_what_waits() {
    let f = Fixture::new();
    f.new_mail(&[f.add("1", "report")]).await;
    f.change_rule(|r| r.name = "Renamed".into());
    f.agents.start();
    settle().await;
    assert_eq!(f.single().await, (Delivered, None));
}

#[tokio::test(start_paused = true)]
async fn a_moved_message_is_not_new() {
    let f = Fixture::new();
    f.agents.start();
    let moved = f.add("1", "report");
    f.store.1.lock().unwrap().push(moved.clone());
    f.new_mail(&[moved]).await;
    assert!(f.states().await.is_empty());
}

#[tokio::test(start_paused = true)]
async fn mail_whose_rules_failed_is_offered_after_the_next_cycle() {
    let f = Fixture::new();
    f.agents.start();
    let (key, next) = (f.add("1", "report"), f.add("2", "report"));
    let report = |new: &[MessageKey]| SyncCycleReport {
        account_id: f.account.id,
        success: true,
        newly_discovered: new.to_vec(),
        discovered_by_initial_sync: vec![],
        changed: vec![],
    };
    let cancelled = CancellationToken::new();
    cancelled.cancel();
    assert!(f.rules.process_cycle(&report(&[key]), &cancelled).await.is_err());
    settle().await;
    assert!(f.states().await.is_empty());
    // Together with the new mail of the next cycle.
    f.rules.process_cycle(&report(&[next]), &ct()).await.unwrap();
    settle().await;
    assert_eq!(f.states().await, [(Delivered, None), (Delivered, None)]);
}

#[tokio::test(start_paused = true)]
async fn mail_is_offered_later_when_the_settings_could_not_be_read() {
    let f = Fixture::new();
    f.agents.start();
    let report = SyncCycleReport {
        account_id: f.account.id,
        success: true,
        newly_discovered: vec![f.add("1", "report")],
        discovered_by_initial_sync: vec![],
        changed: vec![],
    };
    f.w.store.is_newer_version.store(true, SeqCst);
    assert!(f.rules.process_cycle(&report, &ct()).await.is_err());
    f.w.store.is_newer_version.store(false, SeqCst);
    f.new_mail(&[]).await;
    assert_eq!(f.single().await, (Delivered, None));
}

#[tokio::test(start_paused = true)]
async fn only_a_message_that_was_certainly_not_sent_is_repeated() {
    let f = Fixture::new();
    f.agents.start();
    f.answer(&[Some(HandoffError::NotSent), Some(HandoffError::NotSent)]);
    f.new_mail(&[f.add("1", "report")]).await;
    assert_eq!(f.received(), 1);
    advance(minutes(1)).await;
    assert_eq!(f.received(), 2);
    advance(minutes(4)).await;
    assert_eq!(f.received(), 2);
    advance(minutes(1)).await;
    assert_eq!((f.received(), f.single().await), (3, (Delivered, None)));

    f.answer(&[Some(HandoffError::Refused), None, Some(HandoffError::Unconfirmed)]);
    f.new_mail(&[f.add("2", "report"), f.add("3", "report"), f.add("4", "report")]).await;
    advance(DELIVERY_TIMEOUT).await;
    advance(minutes(300)).await;
    let unconfirmed = state(Unconfirmed, reasons::UNCONFIRMED);
    assert_eq!(f.states().await[1..], [state(Failed, reasons::REFUSED), unconfirmed.clone(), unconfirmed]);
    assert_eq!(f.received(), 6);
}

#[tokio::test(start_paused = true)]
async fn an_unreachable_target_is_given_up_after_a_day() {
    let f = Fixture::new();
    f.agents.start();
    f.answer(&[Some(HandoffError::NotSent); 100]);
    f.new_mail(&[f.add("1", "report")]).await;
    for _ in 0..25 {
        advance(minutes(60)).await;
    }
    assert_eq!(f.single().await, state(Cancelled, reasons::EXPIRED));
    let attempts = f.received();
    assert!((10..=20).contains(&attempts), "{attempts}");
}

#[tokio::test(start_paused = true)]
async fn an_interrupted_delivery_is_not_repeated_after_a_restart() {
    let f = Fixture::new();
    f.agents.start();
    f.answer(&[None]);
    f.new_mail(&[f.add("1", "report")]).await;
    assert_eq!(f.single().await, (Sending, None));
    // The application ends without being able to store the result.
    let crashed =
        Arc::new(Store(Mutex::new(f.store.0.lock().unwrap().clone()), Mutex::default(), Mutex::default(), Mutex::default()));
    f.agents.stop().await;
    assert_eq!(f.single().await, state(Unconfirmed, reasons::UNCONFIRMED));

    let restarted = service(&f.w, &crashed, &f.adapter);
    restarted.start();
    settle().await;
    assert_eq!(crashed.0.lock().unwrap()[0].0.state, Unconfirmed);
    assert_eq!(f.received(), 1);
}

#[tokio::test(start_paused = true)]
async fn the_hourly_limit_delays_and_the_queue_is_bounded() {
    let f = Fixture::new();
    f.agents.start();
    let keys: Vec<_> = (0..MAX_PER_TARGET_AND_HOUR + 5).map(|i| f.add(&i.to_string(), "report")).collect();
    f.new_mail(&keys).await;
    assert_eq!(f.received(), MAX_PER_TARGET_AND_HOUR);
    for _ in 0..13 {
        advance(minutes(5)).await;
    }
    assert_eq!(f.received(), keys.len());

    let f = Fixture::new();
    let keys: Vec<_> = (0..MAX_WAITING + 2).map(|i| f.add(&i.to_string(), "report")).collect();
    f.new_mail(&keys).await;
    let states = f.states().await;
    assert_eq!(states.iter().filter(|s| s.0 == Waiting).count(), MAX_WAITING);
    assert_eq!(states[MAX_WAITING..], [state(Skipped, reasons::QUEUE_FULL), state(Skipped, reasons::QUEUE_FULL)]);
}

#[tokio::test(start_paused = true)]
async fn a_rule_can_hand_over_and_move_the_message() {
    let f = Fixture::new();
    f.agents.start();
    f.change_rule(|r| {
        r.actions = vec![act(RuleActionKind::MoveToTrash)];
        r.destructive_actions_authorized = true;
    });
    f.new_mail(&[f.add("1", "report")]).await;
    assert_eq!(f.single().await, (Delivered, None));
    assert_eq!(f.w.provider(f.account.id).executed_kinds().len(), 1);
}

/// One message whose agent was notified of it.
async fn notified() -> (Fixture, Uuid) {
    let f = Fixture::new();
    f.adapter.notifies.store(true, SeqCst);
    f.agents.start();
    f.new_mail(&[f.add("1", "report")]).await;
    assert_eq!(f.single().await, (Notified, None));
    let id = f.agents.history(1).await.unwrap()[0].id;
    (f, id)
}

#[tokio::test(start_paused = true)]
async fn a_notified_agent_reads_the_message_for_a_short_time() {
    let (f, id) = notified().await;
    let report = f.agents.read("test", id).await.unwrap();
    assert_eq!(report.content.subject, "report");
    assert_eq!(f.single().await, (Read, None));
    advance(minutes(29)).await;
    assert_eq!(f.agents.read("test", id).await, Some(report), "the answer may have got lost");
    advance(minutes(1)).await;
    assert_eq!(f.agents.read("test", id).await, None);
    assert_eq!(f.single().await, (Delivered, None));
    assert!(f.store.0.lock().unwrap()[0].0.content.is_none());
    assert_eq!(f.received(), 1);
}

#[tokio::test(start_paused = true)]
async fn only_a_notified_agent_of_the_kind_can_read() {
    let (f, id) = notified().await;
    assert_eq!(f.agents.read("other", id).await, None);
    assert_eq!(f.agents.read("test", Uuid::new_v4()).await, None);
    assert_eq!(f.single().await, (Notified, None));
    f.answer(&[Some(HandoffError::NotWatched)]);
    f.new_mail(&[f.add("2", "report")]).await;
    let waiting = f.agents.history(1).await.unwrap()[0].id;
    assert_eq!(f.agents.read("test", waiting).await, None, "it was not notified yet");
}

#[tokio::test(start_paused = true)]
async fn an_agent_can_read_before_the_notification_is_confirmed() {
    let f = Fixture::new();
    f.agents.start();
    f.answer(&[None]);
    f.new_mail(&[f.add("1", "report")]).await;
    let id = f.agents.history(1).await.unwrap()[0].id;
    assert!(f.agents.read("test", id).await.is_some());
    advance(DELIVERY_TIMEOUT).await;
    assert_eq!(f.single().await, (Read, None), "the later result does not hide it");
}

#[tokio::test(start_paused = true)]
async fn a_withdrawn_consent_ends_the_access_at_once() {
    let (f, id) = notified().await;
    f.w.store.edit(|c| c.agents.set_enabled(false));
    assert_eq!(f.agents.read("test", id).await, None, "before the queue noticed the change");
    f.agents.refresh();
    settle().await;
    assert_eq!(f.single().await, state(Cancelled, reasons::TURNED_OFF));
    assert!(f.store.0.lock().unwrap()[0].0.content.is_none());
    assert_eq!(f.adapter.configured.lock().unwrap().last(), Some(&false));

    let (f, id) = notified().await;
    f.agents.read("test", id).await.unwrap();
    f.w.store.edit(|c| c.agents.set_enabled(false));
    f.agents.refresh();
    settle().await;
    assert_eq!(f.single().await, (Delivered, None), "what was read is not reported as cancelled");
}

#[tokio::test(start_paused = true)]
async fn an_unread_message_is_reported_and_can_be_announced_again() {
    let (f, id) = notified().await;
    assert!(f.agents.notify_again(id).await.unwrap());
    settle().await;
    assert_eq!((f.received(), f.single().await), (2, (Notified, None)));
    assert_eq!(*f.adapter.announcements.lock().unwrap(), [1, 2]);
    advance(minutes(24 * 60)).await;
    assert_eq!(f.single().await, state(Failed, reasons::NOT_READ));
    assert_eq!(f.agents.read("test", id).await, None);
    assert!(!f.agents.notify_again(id).await.unwrap());
}

#[tokio::test(start_paused = true)]
async fn an_unwatched_target_is_tried_again_soon() {
    let f = Fixture::new();
    f.adapter.notifies.store(true, SeqCst);
    f.agents.start();
    f.answer(&[Some(HandoffError::NotWatched), Some(HandoffError::NotWatched)]);
    f.new_mail(&[f.add("1", "report")]).await;
    assert_eq!(f.single().await, state(Waiting, reasons::NOT_WATCHED));
    advance(minutes(5)).await;
    advance(minutes(5)).await;
    assert_eq!((f.received(), f.single().await), (3, (Notified, None)));
}

#[tokio::test(start_paused = true)]
async fn attempts_without_a_watcher_do_not_lengthen_the_pause_after_a_failure() {
    let f = Fixture::new();
    f.adapter.notifies.store(true, SeqCst);
    f.agents.start();
    let unwatched = Some(HandoffError::NotWatched);
    f.answer(&[unwatched, unwatched, unwatched, Some(HandoffError::NotSent)]);
    f.new_mail(&[f.add("1", "report")]).await;
    for _ in 0..3 {
        advance(minutes(5)).await;
    }
    assert_eq!((f.received(), f.single().await), (4, state(Waiting, reasons::RETRY)));
    advance(minutes(1)).await;
    assert_eq!((f.received(), f.single().await), (5, (Notified, None)));
}

#[tokio::test(start_paused = true)]
async fn an_agent_can_read_after_an_attempt_whose_answer_was_lost() {
    let f = Fixture::new();
    f.adapter.notifies.store(true, SeqCst);
    f.agents.start();
    f.answer(&[Some(HandoffError::NotSent)]);
    f.new_mail(&[f.add("1", "report")]).await;
    let id = f.agents.history(1).await.unwrap()[0].id;
    assert_eq!(f.single().await, state(Waiting, reasons::RETRY));
    assert!(f.agents.read("test", id).await.is_some());
    advance(minutes(5)).await;
    assert_eq!((f.received(), f.single().await), (1, (Read, None)), "not announced again");
}

#[tokio::test(start_paused = true)]
async fn changed_settings_apply_while_a_message_is_being_sent() {
    let f = Fixture::new();
    f.agents.start();
    f.answer(&[None]);
    f.new_mail(&[f.add("1", "report")]).await;
    assert_eq!(f.single().await, (Sending, None));
    f.w.store.edit(|c| c.agents.set_enabled(false));
    f.agents.refresh();
    for _ in 0..20 {
        tokio::task::yield_now().await;
    }
    assert_eq!(f.adapter.configured.lock().unwrap().last(), Some(&false));
    assert_eq!(f.single().await, (Sending, None), "no time has passed");
}

/// An agent that was notified of a message whose rule passes text and attachments as chosen.
async fn released(text: bool, attachments: bool) -> (Fixture, Uuid) {
    let f = Fixture::new();
    f.w.provider(f.account.id).set_capabilities(MANAGE | ProviderCapabilities::RAW_MIME);
    f.w.provider(f.account.id).on_raw(|_| Ok(b"Crash\nPassword: hunter".to_vec()));
    f.change_rule(|r| {
        let handoff = r.agent_handoff.as_mut().unwrap();
        (handoff.include_text, handoff.include_attachments) = (text, attachments);
    });
    f.adapter.notifies.store(true, SeqCst);
    f.agents.start();
    f.new_mail(&[f.add("1", "report")]).await;
    let id = f.agents.history(1).await.unwrap()[0].id;
    (f, id)
}
fn text_of(report: Option<HandoffReport>) -> Option<String> {
    match report.unwrap().details {
        HandoffDetails::Released(body) => body.text,
        _ => None,
    }
}
fn downloads(f: &Fixture) -> usize {
    f.w.provider(f.account.id).raw_downloads.load(SeqCst)
}

#[tokio::test(start_paused = true)]
async fn text_and_attachments_are_fetched_only_when_the_rule_passes_them() {
    let (f, id) = released(false, false).await;
    assert_eq!(f.agents.read("test", id).await.unwrap().details, HandoffDetails::NotReleased);
    assert_eq!(f.agents.read_attachment("test", id, 0).await, None);
    assert_eq!(downloads(&f), 0);

    let (f, id) = released(true, false).await;
    assert_eq!(downloads(&f), 0, "not before the agent reads it");
    let report = f.agents.read("test", id).await.unwrap();
    let HandoffDetails::Released(body) = report.details else { panic!() };
    assert_eq!((body.text.as_deref(), body.attachments), (Some("Crash\nPassword: […]"), None));
    assert_eq!(f.agents.read_attachment("test", id, 0).await, None);
    assert_eq!(downloads(&f), 1);

    let (f, id) = released(false, true).await;
    assert_eq!(f.agents.read_attachment("test", id, 0).await, None, "the message was not read yet");
    let HandoffDetails::Released(body) = f.agents.read("test", id).await.unwrap().details else { panic!() };
    assert_eq!((body.text, body.attachments), (None, Some(vec![])));
    assert_eq!(f.agents.read_attachment("test", id, 1).await.unwrap().name, "1");
    assert_eq!(f.agents.read_attachment("test", id, 2).await, None);
    assert_eq!(f.agents.read_attachment("other", id, 1).await, None);
    advance(minutes(30)).await;
    assert_eq!(f.agents.read_attachment("test", id, 1).await, None, "too late");
    assert_eq!(f.single().await, (Delivered, None));
}

#[tokio::test(start_paused = true)]
async fn a_moved_message_is_found_and_a_missing_one_still_reported() {
    let (f, id) = released(true, true).await;
    let provider = f.w.provider(f.account.id);
    let found = b"Moved".to_vec();
    provider.on_raw(move |(key, _)| match key.provider_message_id.as_str() {
        "moved" => Ok(found.clone()),
        _ => Err(failure(ProviderErrorCategory::NotFound, "gone")),
    });
    let report = f.agents.read("test", id).await.unwrap();
    assert_eq!((report.content.subject.as_str(), report.details), ("report", HandoffDetails::Unavailable));
    f.store.2.lock().unwrap().push(key(f.account.id, "moved"));
    assert_eq!(text_of(f.agents.read("test", id).await).as_deref(), Some("Moved"));
    // Another account's key is never used.
    *f.store.2.lock().unwrap() = vec![key(mailmonitor_core::accounts::AccountId::new_random(), "moved")];
    assert_eq!(f.agents.read("test", id).await.unwrap().details, HandoffDetails::Unavailable);
    // Other failures do not lead to further attempts.
    let before = downloads(&f);
    provider.on_raw(|_| Err(failure(ProviderErrorCategory::Network, "offline")));
    f.store.2.lock().unwrap().push(key(f.account.id, "moved"));
    assert_eq!(f.agents.read("test", id).await.unwrap().details, HandoffDetails::Unavailable);
    assert_eq!(downloads(&f), before + 1);
}

#[tokio::test(start_paused = true)]
async fn nothing_leaves_when_the_consent_is_withdrawn_during_the_download() {
    for attachment in [false, true] {
        let (f, id) = released(true, true).await;
        if attachment {
            f.agents.read("test", id).await.unwrap();
        }
        let store = f.w.store.clone();
        f.w.provider(f.account.id).on_raw(move |_| {
            store.edit(|c| c.agents.allowed_rules.clear());
            Ok(b"Crash".to_vec())
        });
        let got = if attachment {
            f.agents.read_attachment("test", id, 0).await.is_some()
        } else {
            f.agents.read("test", id).await.is_some()
        };
        assert!(!got);
    }
}

#[tokio::test(start_paused = true)]
async fn a_message_is_fetched_a_limited_number_of_times() {
    let (f, id) = released(true, true).await;
    for _ in 0..MAX_FETCHES_PER_CASE {
        assert!(text_of(f.agents.read("test", id).await).is_some());
    }
    assert_eq!(f.agents.read("test", id).await.unwrap().details, HandoffDetails::Unavailable);
    assert_eq!(f.agents.read_attachment("test", id, 0).await, None);
    assert_eq!(downloads(&f), MAX_FETCHES_PER_CASE as usize);
    // Another message has its own limit.
    f.new_mail(&[f.add("2", "report")]).await;
    let other = f.agents.history(1).await.unwrap()[0].id;
    assert!(text_of(f.agents.read("test", other).await).is_some());
}

#[tokio::test(start_paused = true)]
async fn another_message_under_the_same_key_is_not_passed_on() {
    let (f, id) = released(true, true).await;
    let provider = f.w.provider(f.account.id);
    provider.on_raw(|_| Ok(b"<other@x>\nprivate".to_vec()));
    *f.store.3.lock().unwrap() = Some("mine@x".into());
    assert_eq!(f.agents.read("test", id).await.unwrap().details, HandoffDetails::Unavailable);
    assert_eq!(f.agents.read_attachment("test", id, 0).await, None);
    provider.on_raw(|_| Ok(b"<mine@x>\ntext".to_vec()));
    assert_eq!(text_of(f.agents.read("test", id).await).as_deref(), Some("<mine@x>\ntext"));
}

#[test]
fn a_place_taken_by_another_message_is_recognized() {
    let key = key(mailmonitor_core::accounts::AccountId::new_random(), "1");
    let queued = place(key.clone(), Some("<a@x>".into()));
    assert!(is_queued_message(&queued) && is_queued_message(&place(key, None)));
    for other in [
        MessagePlace { message_id: Some("<b@x>".into()), ..queued.clone() },
        MessagePlace { message_id: None, ..queued.clone() },
        MessagePlace { sender_address: Some("b@x".into()), ..queued.clone() },
        MessagePlace { queued_identity: None, ..queued },
    ] {
        assert!(!is_queued_message(&other));
    }
}
