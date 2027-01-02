use super::{
    RuleAnnotations, RuleAnnotationsChanged, RuleRunRequest, RuleRunSummary, RuleSimulationItem, RuleSimulationRequest,
    RuleSimulationResult,
    body_cache::RuleBodyCache,
    helpers::{build_annotation_with, clean_text, content_identity, to_operation_kind, warning},
    run_state::{RunState, TimeoutBreaker, WarningCollector},
};
use crate::{
    accounts::AccountService,
    agents::AgentHandoffService,
    error::{ApplicationError, ApplicationResult},
    internal::{HandlerRegistration, catch_panic, check, lock, or_cancelled, utf16_prefix},
    operations::{MessageOperations, failure_codes, rejection_codes},
    providers::MailProviderRegistry,
    sync::{SyncCycleProcessor, SyncCycleReport, SyncEvents},
};
use async_trait::async_trait;
use chrono::{DateTime, Duration, Utc};
use mailmonitor_core::{
    accounts::{AccessMode, AccountId, AccountSettings, MailProtocol},
    clock::Clock,
    configuration::{AppConfiguration, ConfigurationStore},
    messages::{MessageKey, MessageSummary},
    providers::{MessageOperationRequest, OperationState, ProviderCapabilities, ProviderErrorCategory as Category},
    rules::{
        MAX_HISTORY_SUBJECT, MailRule, MessageBodyTextExtractor, RuleAction, RuleActionKind, RuleActionLedger, RuleAnnotation,
        RuleAnnotationStore, RuleCondition, RuleConditionGroup, RuleEvaluationContext, RuleEvaluationResult, RuleExecutionMode,
        RuleHistoryOutcome, RuleHistoryStore, RuleLedgerDisposition, RuleLedgerKey, RuleOperator, RuleReach, RuleWarningKind,
        evaluator::{RuleEvaluation, applicable_rules, needs_body},
        fingerprint, history_reasons as reasons,
    },
    storage::{CachedMessage, LocalMessageState, MailboxCache, MessageQuery, StorageResult},
};
use std::{
    collections::{HashMap, HashSet},
    sync::{Arc, Mutex, Weak},
};
use tokio::sync::broadcast;
use tokio_util::{sync::CancellationToken, task::TaskTracker};
use uuid::Uuid;

/// Messages evaluated per batch (annotation reads and writes are batched).
pub(crate) const BATCH_SIZE: usize = 200;
/// Upper bound of messages per cycle report or ensure request.
pub(crate) const MAX_MESSAGES_PER_RUN: usize = 5000;
/// Upper bound of messages listed already that one pass of the rules with a wider reach looks at.
pub(crate) const MAX_EXISTING_MESSAGES: usize = 20_000;
/// After this time the rules with a wider reach look at the listed messages again: their age or read state has changed.
const EXISTING_INTERVAL_MINUTES: i64 = 60;
/// Upper bound of keys remembered per account from failed cycles for the next successful one.
pub(crate) const MAX_DEFERRED_PER_ACCOUNT: usize = 5000;
/// Actions other than destructive ones that one cycle sends to the server for messages listed already.
pub(crate) const MAX_EXISTING_ACTIONS_PER_CYCLE: usize = 100;
/// History entries of one pass about listed messages that only say what was simulated or left out, so that they do not
/// push what really happened out of the history.
pub(crate) const MAX_EXISTING_NOTES: usize = 200;
/// Failed downloads of one text after which the message is decided without it.
pub(crate) const MAX_BODY_FAILURES: u32 = 5;
/// Bound of the remembered download failures.
const MAX_REMEMBERED_BODY_FAILURES: usize = 1000;

/// Constructor arguments of [`RuleProcessingService`].
pub struct RuleProcessingDependencies {
    pub configuration_store: Arc<dyn ConfigurationStore>,
    pub cache: Arc<dyn MailboxCache>,
    pub annotations: Arc<dyn RuleAnnotationStore>,
    pub history: Arc<dyn RuleHistoryStore>,
    pub ledger: Arc<dyn RuleActionLedger>,
    pub operations: Arc<dyn MessageOperations>,
    pub providers: Arc<MailProviderRegistry>,
    pub evaluator: Arc<dyn RuleEvaluation>,
    pub events: Arc<SyncEvents>,
    /// `None` = body conditions are never evaluated.
    pub body_extractor: Option<Arc<dyn MessageBodyTextExtractor>>,
    pub clock: Arc<dyn Clock>,
    /// Its changes schedule a recomputation (account renames and rule assignments change the evaluation).
    pub accounts: Arc<AccountService>,
    /// `None` = nothing is handed over to agents.
    pub agents: Option<Arc<AgentHandoffService>>,
}

/// Evaluates new and changed messages after every synchronization cycle, before notifications: local actions become
/// persisted annotations, server actions of active rules are executed, simulation rules only record what they would do.
///
/// Safeguards for server actions, in order: the run must allow them (successful cycle or explicit request), the rule must
/// be active, the evaluator must have kept the action (destructive actions need an authorization, no Protect, at most one
/// per message), the account must be in Manage mode, the destructive maximum per run must not be reached, and the ledger
/// must not already contain the (rule definition, message, action) triple, neither for the provider key nor for the
/// message's content identity. The ledger entry is written before the operation is sent: after a crash an action is missed
/// rather than repeated. Disabled accounts are evaluated locally only: no body downloads and no server actions.
///
/// Rules act on new and changed messages. Those with a wider reach also act on messages that are listed already: after a
/// successful cycle, when the rules changed and then once per hour, with the same safeguards and the same maximum.
pub struct RuleProcessingService {
    me: Weak<Self>,
    deps: RuleProcessingDependencies,
    body_cache: RuleBodyCache,
    state: Mutex<State>,
    changed: broadcast::Sender<RuleAnnotationsChanged>,
    lifetime: CancellationToken,
    recomputes: TaskTracker,
}

#[derive(Default)]
struct State {
    registration: Option<HandlerRegistration>,
    deferred: HashMap<AccountId, Vec<MessageKey>>,
    /// New messages of failed cycles for the agents, without those of an initial listing.
    deferred_handoffs: HashMap<AccountId, HashSet<MessageKey>>,
    recompute_running: bool,
    recompute_pending: bool,
    last_rule_set_hash: Option<String>,
    existing: HashMap<AccountId, ExistingPass>,
    /// Failed downloads of texts since the start of the program.
    body_failures: HashMap<MessageKey, u32>,
}

/// One pass of the rules with a wider reach over the messages of an account that are listed already.
struct ExistingPass {
    /// The rules it was started for.
    rules: String,
    started_utc: DateTime<Utc>,
    /// Only the first pass downloads texts; later ones would download the whole mailbox again and again.
    is_first: bool,
    /// Messages it has not looked at yet; it goes on after the next cycle.
    left: Vec<MessageKey>,
    /// See [`MAX_EXISTING_NOTES`].
    notes: usize,
}

/// A rule that could not be evaluated for a message, although it may have an effect on what the rules below it may do.
#[derive(Clone, Copy)]
struct UnknownGuard {
    /// Order and id of the rule.
    position: (i32, Uuid),
    /// The next run may be able to evaluate it.
    is_temporary: bool,
}

/// A rule action together with its rule.
struct PlannedAction<'a> {
    rule: &'a Arc<MailRule>,
    action: &'a RuleAction,
}

impl RuleProcessingService {
    /// Creates the service; cycles are processed after [`Self::start`].
    pub fn new(deps: RuleProcessingDependencies) -> Arc<Self> {
        let recomputes = TaskTracker::new();
        recomputes.close();
        Arc::new_cyclic(|me| Self {
            me: me.clone(),
            deps,
            body_cache: Default::default(),
            state: Default::default(),
            changed: broadcast::channel(256).0,
            lifetime: CancellationToken::new(),
            recomputes,
        })
    }

    /// Processes every cycle from now on and recomputes outdated annotations in the background.
    pub fn start(&self) {
        {
            let mut state = lock(&self.state);
            if state.registration.is_none() && !self.lifetime.is_cancelled() {
                let me: Weak<dyn SyncCycleProcessor> = self.me.clone();
                state.registration = Some(self.deps.events.add_cycle_processor(me));
                let (me, lifetime) = (self.me.clone(), self.lifetime.clone());
                let mut changes = self.deps.accounts.subscribe_accounts_changed();
                tokio::spawn(async move {
                    while let Ok(Ok(()) | Err(broadcast::error::RecvError::Lagged(_))) =
                        or_cancelled(&lifetime, changes.recv()).await
                    {
                        let Some(me) = me.upgrade() else { return };
                        me.request_recompute();
                    }
                });
            }
        }
        self.request_recompute();
    }

    /// Stops processing cycles and waits for a running recomputation to end.
    pub async fn stop(&self) {
        lock(&self.state).registration = None;
        self.lifetime.cancel();
        self.recomputes.wait().await;
        self.body_cache.clear();
    }

    /// Changes of stored annotations and of marks for deletion set by rules, for the UI.
    pub fn subscribe_annotations_changed(&self) -> broadcast::Receiver<RuleAnnotationsChanged> {
        self.changed.subscribe()
    }

    /// Runs the rules on demand. The run completes even when the returned future is dropped; cancel the token to stop it.
    pub async fn run(&self, request: RuleRunRequest, cancel: &CancellationToken) -> ApplicationResult<RuleRunSummary> {
        let me = self.me.upgrade().expect("called through a live reference");
        let cancel = cancel.clone();
        tokio::spawn(async move { me.run_request(request, &cancel).await }).await.unwrap_or(Err(ApplicationError::Unexpected))
    }

    async fn run_request(&self, request: RuleRunRequest, cancel: &CancellationToken) -> ApplicationResult<RuleRunSummary> {
        let account_id = request.account_id;
        let keys = if request.messages.is_empty() {
            let query = MessageQuery { accounts: vec![account_id], limit: RuleRunRequest::MAX_MESSAGES, ..Default::default() };
            self.deps.cache.query(&query).await?.into_iter().map(|m| m.summary.key).collect()
        } else {
            own_keys(&request.messages, account_id, RuleRunRequest::MAX_MESSAGES)
        };
        if keys.is_empty() {
            return Ok(RuleRunSummary::default());
        }
        let configuration = self.deps.configuration_store.load().await?;
        let mut state = RunState::new(&configuration, request.execute_server_actions, true);
        state.by_user = true;
        state.on_demand = request.confirmed.is_some();
        state.confirmed = request.confirmed;
        state.selected_handoffs = request.handoffs;
        let fetchable = keys.iter().cloned().collect();
        self.process_account(account_id, &keys, &fetchable, &configuration, &mut state, true, cancel).await?;
        let summary = state.into_summary();
        tracing::info!(account = %account_id, server_actions = request.execute_server_actions,
            evaluated = summary.messages_evaluated, executed = summary.actions_executed, "on-demand rule run");
        Ok(summary)
    }

    /// Schedules a background recomputation of the local annotations of every cached message (call after the rules
    /// changed). Repeated requests are coalesced. Never touches a server.
    pub fn request_recompute(&self) {
        let mut state = lock(&self.state);
        state.recompute_pending = true;
        if state.recompute_running || self.lifetime.is_cancelled() {
            return;
        }
        let Some(me) = self.me.upgrade() else { return };
        state.recompute_running = true;
        self.recomputes.spawn(async move { me.recompute_loop().await });
    }

    async fn recompute_loop(&self) {
        loop {
            {
                let mut state = lock(&self.state);
                if !state.recompute_pending || self.lifetime.is_cancelled() {
                    state.recompute_running = false;
                    return;
                }
                state.recompute_pending = false;
            }
            match catch_panic(self.recompute_annotations(&self.lifetime)).await {
                Some(Ok(_)) => {}
                Some(Err(error)) if error.is_cancelled() => {}
                failure => {
                    let error = failure.and_then(Result::err).unwrap_or(ApplicationError::Unexpected);
                    tracing::error!(%error, "recomputing rule annotations failed");
                }
            }
        }
    }

    /// Recomputes outdated annotations now. Local only: no server actions and no body downloads.
    pub async fn recompute_annotations(&self, cancel: &CancellationToken) -> ApplicationResult<RuleRunSummary> {
        check(cancel)?;
        let configuration = self.deps.configuration_store.load().await?;
        let rule_set_hash = evaluation_hash(&configuration);
        lock(&self.state).last_rule_set_hash = Some(rule_set_hash.clone());
        if !configuration.rules.iter().any(|r| r.is_enabled) {
            // Nothing can match: drop every annotation instead of writing an empty one per message.
            self.deps.annotations.clear().await?;
            self.body_cache.clear();
            self.raise_bulk_change();
            return Ok(RuleRunSummary::default());
        }

        let mut state = RunState::new(&configuration, false, false);
        // Per configured account: messages of an account that is no longer configured (failed cleanup) can never be
        // annotated and must not hide the stale messages behind them.
        for account in &configuration.accounts {
            let mut processed = HashSet::new();
            loop {
                check(cancel)?;
                let stale = self.deps.annotations.get_stale_keys(&rule_set_hash, Some(account.id), BATCH_SIZE).await?;
                // Keys that stay stale (vanished between query and write) are not retried.
                let fresh: Vec<MessageKey> =
                    stale.into_iter().filter(|k| k.account_id == account.id && processed.insert(k.clone())).collect();
                if fresh.is_empty() {
                    break;
                }
                self.process_account(account.id, &fresh, &HashSet::new(), &configuration, &mut state, false, cancel).await?;
                self.raise_bulk_change();
            }
        }
        let summary = state.into_summary();
        tracing::info!(
            evaluated = summary.messages_evaluated,
            changed = summary.annotations_changed,
            "rule annotations recomputed"
        );
        Ok(summary)
    }

    /// Dry run of (possibly unsaved) rules against cached messages. Writes, executes and downloads nothing; body
    /// conditions only see bodies still held in memory from earlier runs.
    pub async fn simulate(
        &self,
        rules: &[MailRule],
        request: &RuleSimulationRequest,
        cancel: &CancellationToken,
    ) -> ApplicationResult<RuleSimulationResult> {
        let configuration = self.deps.configuration_store.load().await?;
        let messages = if request.messages.is_empty() {
            let query = MessageQuery {
                accounts: request.accounts.clone(),
                limit: request.max_messages.clamp(1, RuleSimulationRequest::MAX_MESSAGES_LIMIT),
                ..Default::default()
            };
            self.deps.cache.query(&query).await?
        } else {
            let mut messages = vec![];
            for key in request.messages.iter().take(RuleRunRequest::MAX_MESSAGES) {
                messages.extend(self.deps.cache.get(key).await?);
            }
            messages
        };
        let applicable: HashMap<AccountId, (&AccountSettings, Vec<Arc<MailRule>>)> =
            configuration.accounts.iter().map(|a| (a.id, (a, applicable_rules(rules, a)))).collect();

        let (mut matches, mut warnings, mut breaker) = (vec![], WarningCollector::default(), TimeoutBreaker::default());
        let messages_evaluated = messages.len();
        for message in messages {
            check(cancel)?;
            let key = &message.summary.key;
            let Some((account, rules)) = applicable.get(&key.account_id) else { continue };
            let rules = breaker.filter(rules);
            let body = self.body_cache.try_get(key);
            let body_missing = body.is_none();
            let all_rules = &applicable[&key.account_id].1;
            let result = self.evaluate(&rules, &message.summary, body, account).await?;
            warnings.extend(&result.warnings);
            breaker.observe(&rules, &result, &mut warnings);
            let held_back_below = unknown_guard(all_rules, &result, &breaker, body_missing, false).map(|g| g.position);
            if !result.matches.is_empty() {
                let subject = clean_text(&message.summary.subject, MAX_HISTORY_SUBJECT).unwrap_or_default();
                matches.push(RuleSimulationItem { key: message.summary.key, subject, result, held_back_below });
            }
        }
        Ok(RuleSimulationResult { messages_evaluated, matches, warnings: warnings.into_items() })
    }

    /// Completes when the scheduled recomputation (if any) has finished.
    #[cfg(test)]
    pub(crate) async fn when_recompute_idle(&self) {
        self.recomputes.wait().await;
    }

    #[cfg(test)]
    pub(crate) fn forget_bodies(&self) {
        self.body_cache.clear();
    }

    #[cfg(test)]
    pub(crate) fn cached_body_count(&self) -> usize {
        self.body_cache.len()
    }

    async fn evaluate(
        &self,
        rules: &[Arc<MailRule>],
        message: &MessageSummary,
        body: Option<Arc<str>>,
        account: &AccountSettings,
    ) -> ApplicationResult<RuleEvaluationResult> {
        if rules.is_empty() {
            return Ok(RuleEvaluationResult::default());
        }
        let now_utc = self.deps.clock.now_utc();
        if !rules.iter().any(|r| uses_regex(&r.conditions)) {
            return Ok(self.deps.evaluator.evaluate(
                rules,
                &RuleEvaluationContext {
                    message,
                    now_utc,
                    plain_text_body: body.as_deref(),
                    account_display_name: Some(&account.display_name),
                },
            ));
        }
        // A costly pattern must not hold up the runtime's worker threads.
        let evaluator = self.deps.evaluator.clone();
        let (rules, message, name) = (rules.to_vec(), message.clone(), account.display_name.clone());
        tokio::task::spawn_blocking(move || {
            evaluator.evaluate(
                &rules,
                &RuleEvaluationContext {
                    message: &message,
                    now_utc,
                    plain_text_body: body.as_deref(),
                    account_display_name: Some(&name),
                },
            )
        })
        .await
        .map_err(|_| ApplicationError::Unexpected)
    }

    /// Evaluates the rules for messages of one account, persists changed annotations and (when the run allows it) executes
    /// server actions. `fetchable` lists the messages whose body may be downloaded; others only when their annotation is
    /// missing or outdated.
    #[allow(clippy::too_many_arguments)]
    async fn process_account(
        &self,
        account_id: AccountId,
        keys: &[MessageKey],
        fetchable: &HashSet<MessageKey>,
        configuration: &AppConfiguration,
        state: &mut RunState,
        raise_events: bool,
        cancel: &CancellationToken,
    ) -> ApplicationResult<()> {
        let Some(account) = configuration.accounts.iter().find(|a| a.id == account_id) else { return Ok(()) };
        let rule_set_hash = evaluation_hash(configuration);
        self.note_rule_set(&rule_set_hash);
        if !configuration.rules.iter().any(|r| r.is_enabled) {
            // No rule can match; the recomputation scheduled by the rule change removes stale annotations.
            return Ok(());
        }

        let rules = applicable_rules(&configuration.rules, account);
        let run = AccountRun { configuration, account, rules, rule_set_hash, fetchable };
        let mut changed_keys = vec![];
        let mut result = Ok(());
        for batch in keys.chunks(BATCH_SIZE) {
            // A panic must not skip the bookkeeping below.
            let processed = catch_panic(self.process_batch(&run, batch, state, &mut changed_keys, cancel)).await;
            result = processed.unwrap_or(Err(ApplicationError::Unexpected));
            if result.is_err() {
                break;
            }
        }

        // Also after a failure or cancellation: actions that already happened must stay traceable.
        let history = std::mem::take(&mut state.history);
        if !history.is_empty()
            && let Err(error) = self.deps.history.append(history).await
        {
            tracing::error!(%error, "writing the rule history failed");
        }
        let mut deferred = std::mem::take(&mut state.deferred);
        if !deferred.is_empty() {
            // A text that cannot be downloaded must not hold up the others again.
            deferred.sort_by_key(|k| state.failed_bodies.contains(k));
            self.defer(account_id, deferred);
        }
        // A rule's mark for deletion changes what the message list shows, like an annotation.
        let annotated: HashSet<MessageKey> = changed_keys.iter().cloned().collect();
        changed_keys.extend(std::mem::take(&mut state.marked_for_delete).into_iter().filter(|k| !annotated.contains(k)));
        if raise_events && !changed_keys.is_empty() {
            let event = RuleAnnotationsChanged { account_id: Some(account_id), keys: changed_keys, is_bulk_change: false };
            let _ = self.changed.send(event);
        }
        result
    }

    async fn process_batch(
        &self,
        run: &AccountRun<'_>,
        batch: &[MessageKey],
        state: &mut RunState,
        changed_keys: &mut Vec<MessageKey>,
        cancel: &CancellationToken,
    ) -> ApplicationResult<()> {
        let account = run.account;
        // A disabled account is never contacted by rules: local evaluation only.
        let server_actions = state.server_actions && account.is_enabled;
        let body_fetch = state.allow_body_fetch && account.is_enabled;
        check(cancel)?;
        let mut existing = self.deps.annotations.get_many(batch).await?;
        let (mut to_save, mut not_new) = (vec![], vec![]);
        for key in batch.iter().filter(|k| k.account_id == account.id) {
            check(cancel)?;
            let Some(cached) = self.deps.cache.get(key).await? else { continue };
            let previous = existing.remove(key);
            let is_current = previous.as_ref().is_some_and(|p| p.rule_set_hash == run.rule_set_hash);
            let rules = state.breaker.filter(&run.rules);
            let rules_suspended = rules.len() != run.rules.len();

            let mut body = None;
            let (mut body_missing, mut may_follow) = (false, false);
            if let Some(body_rule) = rules.iter().find(|r| needs_body(r)) {
                let may_fetch = body_fetch && (run.fetchable.contains(key) || !is_current);
                body = self.get_body(account, &cached.summary, may_fetch, state, cancel).await?;
                body_missing = body.is_none();
                may_follow = may_fetch && !self.has_given_up(key);
                if body_missing {
                    state.warnings.add(warning(
                        body_rule,
                        RuleWarningKind::BodyUnavailable,
                        "Body conditions were not evaluated because the message body was not retrieved; they did not match.",
                    ));
                }
            }

            let result = self.evaluate(&rules, &cached.summary, body, account).await?;
            state.summary.messages_evaluated += 1;
            state.warnings.extend(&result.warnings);
            state.breaker.observe(&rules, &result, &mut state.warnings);

            // The text is missing only because of the limit of this run or of the connection, not because of the message.
            let body_follows = may_follow
                && state.settings.allow_body_fetch_for_rules
                && state.settings.effective_max_body_fetches_per_cycle() > 0
                && (state.body_budget == 0 || state.body_fetch_unavailable.contains(&account.id));
            let unknown_guard = unknown_guard(&run.rules, &result, &state.breaker, body_missing, body_follows);

            // Without the body (or with a suspended rule) a current annotation, computed with complete input, is better
            // than a guess.
            let suppressed = match previous {
                Some(current) if is_current && (body_missing || rules_suspended) => current.suppress_notification,
                previous => {
                    let now = self.deps.clock.now_utc();
                    let annotation = build_annotation_with(key, &result, &run.rule_set_hash, now, &mut state.warnings);
                    let suppressed = annotation.suppress_notification;
                    if !annotation.has_same_content(previous.as_ref()) {
                        to_save.push(annotation);
                    }
                    suppressed
                }
            };
            // A message whose notification a rule suppresses is not new either.
            if suppressed && cached.local.is_new {
                not_new.push(key.clone());
            }
            // Before the server actions: a move changes the key of the message.
            if account.is_enabled
                && let Some(agents) = &self.deps.agents
            {
                for rule in result.matches.iter().map(|m| &m.rule) {
                    if state.handoffs.contains(key) {
                        agents.offer(run.configuration, account, rule, &cached.summary).await;
                    } else if state.selected_handoffs.contains(&(key.clone(), rule.id))
                        && agents.offer_selected(run.configuration, account, rule, &cached.summary).await
                    {
                        state.summary.handed_over += 1;
                    }
                }
            }
            // A listed message that was already moved, or may have been, is left alone until the server lists it again.
            let is_gone = state.existing && may_be_gone(&cached.local);
            if server_actions && !is_gone && !result.matches.is_empty() {
                self.apply_server_actions(account, &cached, &result, unknown_guard, state, cancel).await?;
            }
        }

        if !to_save.is_empty() {
            check(cancel)?;
            let saved: Vec<MessageKey> = to_save.iter().map(|a| a.key.clone()).collect();
            self.deps.annotations.save(to_save).await?;
            state.summary.annotations_changed += saved.len();
            changed_keys.extend(saved);
        }
        if !not_new.is_empty() {
            self.deps.cache.clear_new(&not_new).await?;
        }
        Ok(())
    }

    /// The plain text of a message for body conditions; `None` when it is not available. Only cancellation is an error.
    async fn get_body(
        &self,
        account: &AccountSettings,
        message: &MessageSummary,
        may_fetch: bool,
        state: &mut RunState,
        cancel: &CancellationToken,
    ) -> ApplicationResult<Option<Arc<str>>> {
        if let Some(body) = self.body_cache.try_get(&message.key) {
            return Ok(Some(body));
        }
        let Some(extractor) = self.deps.body_extractor.clone().filter(|_| state.settings.allow_body_fetch_for_rules) else {
            return Ok(None);
        };
        let max_bytes = state.settings.effective_max_body_fetch_bytes();
        if !may_fetch
            || message.size_bytes.is_some_and(|size| size > max_bytes as i64)
            || state.body_budget == 0
            || state.body_fetch_unavailable.contains(&account.id)
            || (!state.by_user && self.has_given_up(&message.key))
        {
            return Ok(None);
        }
        state.body_budget -= 1;

        let download = async {
            let lease = self.deps.providers.acquire_provider(account).map_err(Some)?;
            if !lease.provider().capabilities().has(ProviderCapabilities::RAW_MIME) {
                return Err(None);
            }
            // Read-only retrieval: IMAP BODY.PEEK (never sets \Seen), POP3 RETR (no server state).
            lease.provider().download_raw_message(&message.key, max_bytes as u64, cancel).await.map_err(Some)
        };
        let raw = match catch_panic(download).await.unwrap_or(Err(None)) {
            Ok(raw) => raw,
            Err(Some(error)) if error.is_cancelled() && cancel.is_cancelled() => return Err(ApplicationError::Cancelled),
            Err(error) => {
                let category = error.map(|e| e.category);
                // No further downloads for this account in this run, so one dead connection does not cost one connect
                // timeout per message. A refusal that concerns only this message does not hold up the others.
                if !matches!(category, Some(Category::NotFound | Category::LimitExceeded | Category::Protocol)) {
                    state.body_fetch_unavailable.insert(account.id);
                    state.failed_bodies.insert(message.key.clone());
                    self.note_body_failure(&message.key);
                }
                tracing::info!(account = %account.id, ?category, "a message body for rules could not be retrieved");
                return Ok(None);
            }
        };
        if raw.len() > max_bytes {
            return Ok(None);
        }
        let max_chars = state.settings.effective_max_body_text_chars();
        // An extraction failure concerns this message only; the provider is fine.
        let extracted = tokio::task::spawn_blocking(move || extractor.extract_plain_text(&raw, max_chars)).await;
        let Ok(Some(text)) = extracted else {
            tracing::warn!(account = %account.id, "a message body for rules could not be read");
            return Ok(None);
        };
        let text: Arc<str> = utf16_prefix(&text, max_chars).into();
        state.summary.bodies_fetched += 1;
        self.body_cache.add(message.key.clone(), text.clone());
        Ok(Some(text))
    }

    async fn apply_server_actions(
        &self,
        account: &AccountSettings,
        message: &CachedMessage,
        result: &RuleEvaluationResult,
        unknown_guard: Option<UnknownGuard>,
        state: &mut RunState,
        cancel: &CancellationToken,
    ) -> ApplicationResult<()> {
        let (mut planned, mut try_again) = (vec![], false);
        for rule_match in &result.matches {
            let rule = &rule_match.rule;
            // It does not act here, but keeps its place: what it would move is not for the rules below it.
            if state.existing && !rule.applies_to.covers_existing(message.is_effectively_read()) {
                continue;
            }
            let mut kept: Vec<&RuleAction> = rule_match.actions.iter().collect();
            for action in rule.actions.iter().filter(|a| a.kind.is_executed_per_message()) {
                let item = PlannedAction { rule, action };
                let reason = match kept.iter().position(|k| *k == action) {
                    Some(index) => {
                        kept.remove(index);
                        match unknown_guard.filter(|g| action.kind.is_destructive() && g.position < (rule.order, rule.id)) {
                            // Without an entry: the next successful cycle decides.
                            Some(guard) if guard.is_temporary && !state.on_demand => {
                                try_again = true;
                                continue;
                            }
                            guard => guard.map(|_| reasons::PROTECTION_UNKNOWN),
                        }
                    }
                    // The evaluator removed the action (not authorized, protected, conflicting, invalid).
                    None => match removal_reason(rule, action, result) {
                        Some(reason) => Some(reason),
                        None => continue,
                    },
                };
                if rule_match.is_simulation {
                    // "Would do X" (with the reason it would still not happen), once per rule definition.
                    self.record_once(&item, message, RuleHistoryOutcome::Simulated, reason, state).await?;
                } else if reason.is_some() {
                    self.record_once(&item, message, RuleHistoryOutcome::Skipped, reason, state).await?;
                } else {
                    planned.push(item);
                }
            }
        }

        if try_again {
            let list = if state.existing { &mut state.existing_undecided } else { &mut state.deferred };
            list.push(message.summary.key.clone());
        }
        if let Some(confirmed) = &state.confirmed {
            let key = &message.summary.key;
            planned.retain(|p| confirmed.contains(&(key.clone(), p.action.kind)));
        }

        // Non-destructive actions first: after a move the message key is no longer valid in its old folder.
        planned.sort_by_key(|p| p.action.kind.is_destructive());
        let identity = content_identity(&message.summary);
        for item in &planned {
            check(cancel)?;
            self.apply_action(account, message, item, identity.as_ref(), state).await?;
        }
        Ok(())
    }

    async fn apply_action(
        &self,
        account: &AccountSettings,
        message: &CachedMessage,
        item: &PlannedAction<'_>,
        identity: Option<&MessageKey>,
        state: &mut RunState,
    ) -> ApplicationResult<()> {
        let (rule, action) = (item.rule, item.action);
        let (key, ledger) = (&message.summary.key, &self.deps.ledger);
        let is_destructive = action.kind.is_destructive();
        // POP3 keeps no read state on the server: "Mark read" only sets the local read state, and "Mark for deletion" only
        // sets a local mark. Neither touches the server, so both apply in read-only mode too.
        let local_read = action.kind == RuleActionKind::MarkRead && account.protocol == MailProtocol::Pop3;
        let local_mark = action.kind == RuleActionKind::MarkForDeletion;
        if account.access_mode != AccessMode::Manage && !local_read && !local_mark {
            let reason = Some(reasons::READ_ONLY_ACCOUNT);
            return self.record_once(item, message, RuleHistoryOutcome::Skipped, reason, state).await;
        }

        let attempt = ledger_key(item, key, RuleLedgerDisposition::Attempted, None, state);
        let content = identity.map(|id| ledger_key(item, id, RuleLedgerDisposition::Attempted, None, state));
        let already_applied = match action.kind {
            RuleActionKind::MarkRead if local_read => message.is_effectively_read(),
            RuleActionKind::MarkRead => message.summary.is_read == Some(true),
            RuleActionKind::Flag => message.summary.is_flagged == Some(true),
            // A mark this rule set itself is not reported again as "already applied" on the next cycle.
            RuleActionKind::MarkForDeletion => message.local.marked_for_delete && !ledger.contains(&attempt).await?,
            _ => false,
        };
        if already_applied {
            // Consumes the action: a later manual "unread" or "unflag" by the user is not overridden by this rule.
            let reason = Some(reasons::ALREADY_APPLIED);
            self.record_once(item, message, RuleHistoryOutcome::Skipped, reason, state).await?;
            self.claim(&attempt, content.as_ref()).await?;
            return Ok(());
        }

        // The same message under a new provider key (moved back from the trash, UIDVALIDITY reset) is not processed again.
        if let Some(content) = &content
            && !state.on_demand
            && ledger.contains(content).await?
        {
            if ledger.try_record(&attempt).await? {
                self.record(item, message, RuleHistoryOutcome::Skipped, Some(reasons::ALREADY_PROCESSED), state);
            }
            return Ok(());
        }
        let open = state.on_demand || !ledger.contains(&attempt).await?;
        if is_destructive && state.destructive_count >= state.destructive_cap && open {
            if state.existing {
                // The pass goes on with this message after the next cycle.
                state.existing_waits |= state.destructive_cap > 0;
                return Ok(());
            }
            // Not recorded in the ledger: an explicit later run may still execute it (again bounded by the maximum).
            if !state.summary.destructive_limit_reached {
                state.summary.destructive_limit_reached = true;
                let cap = state.destructive_cap;
                let text = format!(
                    "The maximum of {cap} destructive rule actions per run was reached; further destructive actions were skipped."
                );
                state.warnings.add(warning(rule, RuleWarningKind::DestructiveLimitReached, text));
                tracing::warn!(account = %account.id, cap, "the maximum of destructive rule actions per run was reached");
            }
            self.record(item, message, RuleHistoryOutcome::Skipped, Some(reasons::DESTRUCTIVE_LIMIT_REACHED), state);
            return Ok(());
        }

        let is_server = !local_read && !local_mark;
        if state.existing && is_server && open {
            if state.existing_impossible.contains(&(rule.id, action.kind)) {
                return Ok(());
            }
            // A mailbox full of messages must not hold up the cycle, and one lost connection must not use up the action of
            // every message.
            if state.existing_failed || (!is_destructive && state.existing_actions >= MAX_EXISTING_ACTIONS_PER_CYCLE) {
                state.existing_waits = true;
                return Ok(());
            }
            state.existing_actions += usize::from(!is_destructive);
        }

        // Claimed before sending: a crash between claim and execution misses the action instead of repeating it.
        if !self.claim(&attempt, content.as_ref()).await? && !state.on_demand {
            return Ok(());
        }
        if is_destructive {
            state.destructive_count += 1;
        }

        // Not cancellable once claimed.
        let keys = std::slice::from_ref(key);
        let (outcome, reason) = if local_read {
            local_outcome(self.deps.cache.set_local_read(keys, Some(true)).await)
        } else if local_mark {
            let marked = self.deps.cache.set_marked_for_delete(keys, true).await;
            if marked.is_ok() {
                state.marked_for_delete.push(key.clone());
            }
            local_outcome(marked)
        } else {
            self.execute(account, message, action).await
        };
        if state.existing && is_server && outcome == RuleHistoryOutcome::Failed {
            match FailureScope::of(reason.as_deref()) {
                FailureScope::Message => {}
                FailureScope::Action => _ = state.existing_impossible.insert((rule.id, action.kind)),
                FailureScope::Connection => state.existing_failed = true,
            }
        }
        self.record(item, message, outcome, reason.as_deref(), state);
        tracing::info!(account = %account.id, rule = %rule.id, action = ?action.kind, ?outcome, ?reason, "rule action");
        Ok(())
    }

    /// Records the attempt for the provider key and the content identity; false when it was recorded before.
    async fn claim(&self, attempt: &RuleLedgerKey, content: Option<&RuleLedgerKey>) -> ApplicationResult<bool> {
        let fresh = self.deps.ledger.try_record(attempt).await?;
        if let Some(content) = content {
            self.deps.ledger.try_record(content).await?;
        }
        Ok(fresh)
    }

    /// Sends one server action; the operation service records an unknown outcome as Ambiguous itself.
    async fn execute(
        &self,
        account: &AccountSettings,
        message: &CachedMessage,
        action: &RuleAction,
    ) -> (RuleHistoryOutcome, Option<String>) {
        use RuleHistoryOutcome::{Executed, Failed};
        let unexpected = (Failed, Some(failure_codes::UNEXPECTED.to_owned()));
        let Some(kind) = to_operation_kind(action.kind) else { return unexpected };
        let key = &message.summary.key;
        let request = MessageOperationRequest {
            operation_id: Uuid::new_v4(),
            account_id: account.id,
            kind,
            messages: vec![key.clone()],
            target_folder_id: action.argument.clone().filter(|_| action.kind == RuleActionKind::MoveToFolder),
        };
        let result = match catch_panic(self.deps.operations.execute(request, &CancellationToken::new())).await {
            Some(Ok(result)) => result,
            failure => {
                let error = failure.and_then(Result::err).unwrap_or(ApplicationError::Unexpected);
                tracing::error!(account = %account.id, action = ?action.kind, %error, "a rule action failed unexpectedly");
                return unexpected;
            }
        };
        let Some(single) = result.outcomes.into_iter().find(|o| o.key == *key) else {
            return (Failed, Some(failure_codes::NO_OUTCOME_REPORTED.to_owned()));
        };
        match single.state {
            OperationState::Confirmed => (Executed, None),
            OperationState::Pending => (Executed, Some(reasons::PENDING_CONFIRMATION.to_owned())),
            OperationState::Ambiguous => (Failed, Some(reasons::AMBIGUOUS.to_owned())),
            OperationState::Rejected
                if action.kind == RuleActionKind::MarkRead
                    && single.error_code.as_deref() == Some(rejection_codes::CAPABILITY_MISSING) =>
            {
                // The server keeps no read state: the message is marked read in this application instead.
                local_outcome(self.deps.cache.set_local_read(std::slice::from_ref(key), Some(true)).await)
            }
            state => (Failed, Some(single.error_code.unwrap_or_else(|| format!("{state:?}")))),
        }
    }

    /// Records a simulated or skipped action in the history once per rule definition, message and reason.
    async fn record_once(
        &self,
        item: &PlannedAction<'_>,
        message: &CachedMessage,
        outcome: RuleHistoryOutcome,
        reason: Option<&str>,
        state: &mut RunState,
    ) -> ApplicationResult<()> {
        let disposition = if outcome == RuleHistoryOutcome::Simulated {
            RuleLedgerDisposition::Simulated
        } else {
            RuleLedgerDisposition::Skipped
        };
        let key = ledger_key(item, &message.summary.key, disposition, reason, state);
        // The user who started the run is told every time.
        if self.deps.ledger.try_record(&key).await? || state.on_demand {
            if state.existing {
                if state.existing_notes >= MAX_EXISTING_NOTES {
                    return Ok(());
                }
                state.existing_notes += 1;
            }
            self.record(item, message, outcome, reason, state);
        }
        Ok(())
    }

    fn record(
        &self,
        item: &PlannedAction<'_>,
        message: &CachedMessage,
        outcome: RuleHistoryOutcome,
        reason: Option<&str>,
        state: &mut RunState,
    ) {
        state.record(item.rule, message, item.action, outcome, reason, self.deps.clock.now_utc());
    }

    /// Lets the rules with a wider reach act on the messages that are listed already. A failure is logged and the rest is
    /// tried again after the next cycle; it never fails the cycle, whose own messages are done.
    async fn process_existing(
        &self,
        account_id: AccountId,
        configuration: &AppConfiguration,
        state: &mut RunState,
        cancel: &CancellationToken,
    ) {
        let account = configuration.accounts.iter().find(|a| a.id == account_id && a.is_enabled);
        let rules = account.map(|a| applicable_rules(&configuration.rules, a)).unwrap_or_default();
        let reaching: Vec<_> = rules.iter().filter(|r| r.applies_to != RuleReach::New).collect();
        if reaching.is_empty() {
            lock(&self.state).existing.remove(&account_id);
            return;
        }
        let reach: Vec<String> = reaching.iter().map(|r| format!("{}:{}", r.id, r.applies_to as i32)).collect();
        let definition = format!("{} {}", evaluation_hash(configuration), reach.join(" "));
        let now = self.deps.clock.now_utc();
        let current = lock(&self.state).existing.remove(&account_id).filter(|p| p.rules == definition);
        let is_first = current.is_none();
        let mut pass = match current {
            Some(pass) if !pass.left.is_empty() => pass,
            Some(pass)
                if (Duration::zero()..Duration::minutes(EXISTING_INTERVAL_MINUTES)).contains(&(now - pass.started_utc)) =>
            {
                lock(&self.state).existing.insert(account_id, pass);
                return;
            }
            _ => match self.existing_keys(account_id).await {
                Ok(left) => ExistingPass { rules: definition, started_utc: now, is_first, left, notes: 0 },
                Err(error) => {
                    return tracing::warn!(account = %account_id, %error, "the listed messages could not be read for the rules");
                }
            },
        };

        state.handoffs.clear();
        state.existing = true;
        state.existing_notes = pass.notes;
        // Rules suspended by the messages of the cycle get a new chance; the pass stops when one is suspended again.
        state.breaker = TimeoutBreaker::default();
        let waiting: HashSet<MessageKey> = lock(&self.state).deferred.get(&account_id).into_iter().flatten().cloned().collect();
        let with_bodies =
            pass.is_first && state.settings.effective_max_body_fetches_per_cycle() > 0 && rules.iter().any(|r| needs_body(r));
        while !pass.left.is_empty() {
            // Never more than the run may still download, so that each message is looked at with its text.
            let size = if with_bodies { state.body_budget.min(BATCH_SIZE) } else { BATCH_SIZE };
            if size == 0 || (with_bodies && state.body_fetch_unavailable.contains(&account_id)) {
                break;
            }
            let all: Vec<MessageKey> = pass.left.iter().take(size).cloned().collect();
            // Messages that wait for the next cycle anyway are decided there.
            let batch: Vec<MessageKey> = all.iter().filter(|k| !waiting.contains(k)).cloned().collect();
            let fetchable = batch.iter().filter(|_| with_bodies).cloned().collect();
            let result = self.process_account(account_id, &batch, &fetchable, configuration, state, true, cancel).await;
            let undecided = std::mem::take(&mut state.existing_undecided);
            if let Err(error) = result {
                if !error.is_cancelled() {
                    tracing::warn!(account = %account_id, %error, "rules for listed messages go on after the next cycle");
                }
                break;
            }
            if state.existing_waits {
                break;
            }
            if with_bodies && state.body_fetch_unavailable.contains(&account_id) {
                // Tried again at the end of the pass, so that one message cannot hold up all others.
                pass.left.rotate_left(all.len());
                pass.left.sort_by_key(|k| state.failed_bodies.contains(k));
                break;
            }
            pass.left.drain(..all.len());
            if !undecided.is_empty() {
                pass.left.extend(undecided);
                break;
            }
        }
        state.existing = false;
        pass.notes = state.existing_notes;
        tracing::info!(account = %account_id, left = pass.left.len(), "rules processed for listed messages");
        lock(&self.state).existing.insert(account_id, pass);
    }

    /// Newest first.
    async fn existing_keys(&self, account_id: AccountId) -> ApplicationResult<Vec<MessageKey>> {
        let mut keys: Vec<MessageKey> = vec![];
        while keys.len() < MAX_EXISTING_MESSAGES {
            let query = MessageQuery {
                accounts: vec![account_id],
                offset: keys.len(),
                limit: MAX_MESSAGES_PER_RUN,
                ..Default::default()
            };
            let page = self.deps.cache.query(&query).await?;
            let is_last = page.len() < MAX_MESSAGES_PER_RUN;
            keys.extend(page.into_iter().map(|m| m.summary.key));
            if is_last {
                break;
            }
        }
        Ok(keys)
    }

    /// The text could not be downloaded so often that the message is decided without it.
    fn has_given_up(&self, key: &MessageKey) -> bool {
        lock(&self.state).body_failures.get(key).is_some_and(|count| *count >= MAX_BODY_FAILURES)
    }

    fn note_body_failure(&self, key: &MessageKey) {
        let failures = &mut lock(&self.state).body_failures;
        if failures.len() >= MAX_REMEMBERED_BODY_FAILURES && !failures.contains_key(key) {
            failures.clear();
        }
        *failures.entry(key.clone()).or_default() += 1;
    }

    /// Remembers the rule set; a change seen during normal processing schedules a recomputation.
    fn note_rule_set(&self, rule_set_hash: &str) {
        let changed = {
            let mut state = lock(&self.state);
            let known = state.last_rule_set_hash.get_or_insert_with(|| rule_set_hash.to_owned());
            known != rule_set_hash
        };
        if changed {
            self.body_cache.clear();
            self.request_recompute();
        }
    }

    /// Remembers messages whose server actions run after the next successful cycle.
    fn defer(&self, account_id: AccountId, keys: impl IntoIterator<Item = MessageKey>) {
        let mut state = lock(&self.state);
        let deferred = state.deferred.entry(account_id).or_default();
        let mut known: HashSet<MessageKey> = deferred.iter().cloned().collect();
        for key in keys {
            if deferred.len() >= MAX_DEFERRED_PER_ACCOUNT {
                tracing::warn!(account = %account_id, limit = MAX_DEFERRED_PER_ACCOUNT,
                    "too many messages wait for rule server actions; the rest is not deferred");
                break;
            }
            if known.insert(key.clone()) {
                deferred.push(key);
            }
        }
    }

    fn defer_handoffs(&self, account_id: AccountId, keys: HashSet<MessageKey>) {
        let mut state = lock(&self.state);
        let deferred = state.deferred_handoffs.entry(account_id).or_default();
        let free = MAX_DEFERRED_PER_ACCOUNT.saturating_sub(deferred.len());
        deferred.extend(keys.into_iter().take(free));
    }

    fn raise_bulk_change(&self) {
        let _ = self.changed.send(RuleAnnotationsChanged { account_id: None, keys: vec![], is_bulk_change: true });
    }
}

impl Drop for RuleProcessingService {
    fn drop(&mut self) {
        self.lifetime.cancel();
    }
}

#[async_trait]
impl SyncCycleProcessor for RuleProcessingService {
    async fn process_cycle(&self, report: &SyncCycleReport, cancel: &CancellationToken) -> ApplicationResult<()> {
        let account_id = report.account_id;
        let mut seen = HashSet::new();
        let mut own = |keys: &[MessageKey]| -> Vec<MessageKey> {
            keys.iter().filter(|k| k.account_id == account_id && seen.insert((*k).clone())).cloned().collect()
        };
        let new_keys = own(&report.newly_discovered);
        let mut keys = new_keys.clone();
        keys.extend(own(&report.changed));
        let mut new_mail: HashSet<MessageKey> = new_keys.iter().cloned().collect();
        report.discovered_by_initial_sync.iter().for_each(|k| _ = new_mail.remove(k));

        if !report.success {
            // The provider just failed (or the cycle was cancelled): server actions run after the next successful cycle.
            // The deferral happens first, also when the token is already cancelled.
            self.defer(account_id, new_keys);
            self.defer_handoffs(account_id, new_mail);
            if keys.is_empty() || cancel.is_cancelled() {
                return Ok(());
            }
            // Annotated locally now (notifications need it), without downloading from the provider that just failed.
            let configuration = self.deps.configuration_store.load().await?;
            let mut state = RunState::new(&configuration, false, false);
            keys.truncate(MAX_MESSAGES_PER_RUN);
            return self.process_account(account_id, &keys, &HashSet::new(), &configuration, &mut state, true, cancel).await;
        }

        // Detects rule or account changes made elsewhere (import, another writer) once per cycle.
        let configuration = match self.deps.configuration_store.load().await {
            Ok(configuration) => configuration,
            Err(error) => {
                self.defer_handoffs(account_id, new_mail);
                return Err(error.into());
            }
        };
        self.note_rule_set(&evaluation_hash(&configuration));

        let (taken, taken_handoffs) = {
            let mut state = lock(&self.state);
            (state.deferred.remove(&account_id).unwrap_or_default(), state.deferred_handoffs.remove(&account_id))
        };
        new_mail.extend(taken_handoffs.unwrap_or_default());
        let mut fetchable: HashSet<MessageKey> = new_keys.into_iter().collect();
        for key in &taken {
            if fetchable.insert(key.clone()) {
                keys.push(key.clone());
            }
        }
        // Messages whose rules failed in an earlier successful cycle are only offered to agents again.
        let mut late: Vec<MessageKey> = new_mail.iter().filter(|k| !fetchable.contains(*k)).cloned().collect();
        late.truncate(MAX_MESSAGES_PER_RUN);
        if !late.is_empty() && configuration.agents.enabled {
            new_mail.retain(|k| fetchable.contains(k));
            let mut state = RunState::new(&configuration, false, true);
            let late_keys: HashSet<MessageKey> = late.iter().cloned().collect();
            state.handoffs = late_keys.clone();
            let result = self.process_account(account_id, &late, &late_keys, &configuration, &mut state, true, cancel).await;
            if let Err(error) = result {
                // They must not hold back the messages of this cycle.
                tracing::warn!(account = %account_id, %error, "messages for agents are offered again after the next cycle");
                self.defer_handoffs(account_id, late_keys);
            }
        }
        let mut state = RunState::new(&configuration, true, true);
        if keys.is_empty() {
            self.process_existing(account_id, &configuration, &mut state, cancel).await;
            return Ok(());
        }
        if keys.len() > MAX_MESSAGES_PER_RUN {
            let rest = keys.split_off(MAX_MESSAGES_PER_RUN);
            self.defer(account_id, rest);
        }

        state.handoffs = new_mail;
        let result = self.process_account(account_id, &keys, &fetchable, &configuration, &mut state, true, cancel).await;
        if result.is_err() {
            // The taken keys must not be lost. Running them again is safe: the ledger prevents a repeated action.
            self.defer(account_id, taken);
            self.defer_handoffs(account_id, std::mem::take(&mut state.handoffs));
            return result;
        }
        self.process_existing(account_id, &configuration, &mut state, cancel).await;
        let summary = state.into_summary();
        tracing::info!(account = %account_id, evaluated = summary.messages_evaluated, executed = summary.actions_executed,
            simulated = summary.actions_simulated, skipped = summary.actions_skipped, failed = summary.actions_failed,
            warnings = summary.warnings.len(), "rules processed after a sync cycle");
        Ok(())
    }
}

#[async_trait]
impl RuleAnnotations for RuleProcessingService {
    async fn ensure_annotations(
        &self,
        account_id: AccountId,
        keys: &[MessageKey],
        cancel: &CancellationToken,
    ) -> ApplicationResult<HashMap<MessageKey, RuleAnnotation>> {
        let own = own_keys(keys, account_id, MAX_MESSAGES_PER_RUN);
        if own.is_empty() {
            return Ok(HashMap::new());
        }
        let configuration = self.deps.configuration_store.load().await?;
        if !configuration.rules.iter().any(|r| r.is_enabled) {
            return Ok(HashMap::new());
        }
        let rule_set_hash = evaluation_hash(&configuration);
        let is_current = |a: &RuleAnnotation| a.rule_set_hash == rule_set_hash;
        let mut existing = self.deps.annotations.get_many(&own).await?;
        let stale: Vec<MessageKey> = own.iter().filter(|k| !existing.get(k).is_some_and(is_current)).cloned().collect();
        if !stale.is_empty() {
            // New messages that missed the cycle processing (cancelled cycle): a body rule may download their bodies.
            let mut state = RunState::new(&configuration, false, true);
            let fetchable = stale.iter().cloned().collect();
            self.process_account(account_id, &stale, &fetchable, &configuration, &mut state, true, cancel).await?;
            existing = self.deps.annotations.get_many(&own).await?;
        }
        existing.retain(|_, annotation| is_current(annotation));
        Ok(existing)
    }
}

/// What else a failed action would fail for.
enum FailureScope {
    Message,
    /// The same action of the rule, whatever the message.
    Action,
    Connection,
}

impl FailureScope {
    /// From the code of the outcome; an unknown one counts as a problem of the connection.
    fn of(code: Option<&str>) -> Self {
        match code {
            Some("NotFound" | "NotSupported" | "AlreadyInTarget" | "FolderChanged" | "InvalidKey" | "MovedToTrash")
            | Some(rejection_codes::MAILBOX_CHANGED) => Self::Message,
            Some(rejection_codes::CAPABILITY_MISSING | rejection_codes::TARGET_FOLDER_REQUIRED) => Self::Action,
            _ => Self::Connection,
        }
    }
}

/// The first rule that could not be evaluated although it may have an effect on the rules below it.
fn unknown_guard(
    rules: &[Arc<MailRule>],
    result: &RuleEvaluationResult,
    breaker: &TimeoutBreaker,
    body_missing: bool,
    body_follows: bool,
) -> Option<UnknownGuard> {
    rules.iter().filter(|r| is_guard(r)).find_map(|rule| {
        let undecided = result.undecided.contains(&rule.id);
        let timed_out = result.warnings.iter().any(|w| w.rule_id == rule.id && w.kind == RuleWarningKind::RegexTimeout);
        let is_temporary = if undecided && timed_out {
            // The same text and pattern reach the limit every time.
            false
        } else if undecided && body_missing && needs_body(rule) {
            body_follows
        } else if !undecided && breaker.is_suspended(rule) && !timed_out {
            // Suspended because of other messages; this one was not tried.
            true
        } else {
            return None;
        };
        Some(UnknownGuard { position: (rule.order, rule.id), is_temporary })
    })
}

/// What stays the same for every message of one account in one run.
struct AccountRun<'a> {
    configuration: &'a AppConfiguration,
    account: &'a AccountSettings,
    rules: Vec<Arc<MailRule>>,
    rule_set_hash: String,
    fetchable: &'a HashSet<MessageKey>,
}

/// Hash stored with annotations: the rule set plus the account settings the evaluation reads.
fn evaluation_hash(configuration: &AppConfiguration) -> String {
    fingerprint::compute_evaluation_inputs(&configuration.rules, &configuration.accounts)
}

/// Whether an operation has moved or deleted the message, or may have done so.
fn may_be_gone(local: &LocalMessageState) -> bool {
    use OperationState::{Ambiguous, Confirmed, Pending};
    local.last_operation_kind.is_some_and(|k| k.is_destructive())
        && matches!(local.last_operation_state, Some(Confirmed | Pending | Ambiguous))
}

/// A match of the rule can keep the rules below it from moving or deleting the message: it protects, ends the processing or
/// moves the message itself.
fn is_guard(rule: &MailRule) -> bool {
    let moves = |a: &RuleAction| a.kind.is_destructive() && rule.destructive_actions_authorized;
    rule.mode == RuleExecutionMode::Active
        && (rule.stop_processing || rule.actions.iter().any(|a| a.kind == RuleActionKind::Protect || moves(a)))
}

fn own_keys(keys: &[MessageKey], account_id: AccountId, limit: usize) -> Vec<MessageKey> {
    let mut seen = HashSet::new();
    keys.iter().filter(|k| k.account_id == account_id && seen.insert(*k)).take(limit).cloned().collect()
}

fn uses_regex(group: &RuleConditionGroup) -> bool {
    let is_regex = |c: &RuleCondition| c.operator == RuleOperator::Regex;
    group.conditions.iter().any(is_regex) || group.groups.iter().any(uses_regex)
}

/// Why the evaluator removed an action, when that is worth a history entry.
fn removal_reason(rule: &MailRule, action: &RuleAction, result: &RuleEvaluationResult) -> Option<&'static str> {
    let warned = |kind| result.warnings.iter().any(|w| w.rule_id == rule.id && w.kind == kind);
    if !rule.destructive_actions_authorized && action.kind.is_destructive() {
        Some(reasons::NOT_AUTHORIZED)
    } else if warned(RuleWarningKind::DestructiveActionProtected) {
        Some(reasons::PROTECTED)
    } else if warned(RuleWarningKind::ConflictingDestructiveAction) {
        Some(reasons::CONFLICTING_DESTRUCTIVE_ACTION)
    } else {
        None
    }
}

fn ledger_key(
    item: &PlannedAction<'_>,
    message: &MessageKey,
    disposition: RuleLedgerDisposition,
    detail: Option<&str>,
    state: &mut RunState,
) -> RuleLedgerKey {
    RuleLedgerKey {
        rule_id: item.rule.id,
        rule_content_hash: state.rule_hash(item.rule),
        message: message.clone(),
        action: item.action.kind,
        disposition,
        detail: detail.map(str::to_owned),
    }
}

/// The history outcome of an action that only changes local state.
fn local_outcome(result: StorageResult<usize>) -> (RuleHistoryOutcome, Option<String>) {
    match result {
        Ok(_) => (RuleHistoryOutcome::Executed, Some(reasons::LOCAL_ONLY.to_owned())),
        Err(error) => {
            tracing::error!(%error, "a local rule action failed");
            (RuleHistoryOutcome::Failed, Some(failure_codes::UNEXPECTED.to_owned()))
        }
    }
}
