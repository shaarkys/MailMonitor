use super::{
    RuleRunSummary,
    helpers::{clean_text, warning},
};
use chrono::{DateTime, Utc};
use mailmonitor_core::{
    accounts::AccountId,
    configuration::AppConfiguration,
    messages::MessageKey,
    rules::{
        MAX_HISTORY_REASON, MAX_HISTORY_RULE_NAME, MAX_HISTORY_SUBJECT, MailRule, RuleAction, RuleActionKind,
        RuleEvaluationResult, RuleEvaluationWarning, RuleExecutionSettings, RuleHistoryEntry, RuleHistoryOutcome,
        RuleWarningKind, fingerprint,
    },
    storage::CachedMessage,
};
use std::{
    collections::{HashMap, HashSet},
    sync::Arc,
};
use uuid::Uuid;

/// Upper bound of history entries written per run (the store's retention bounds the total).
pub(crate) const MAX_HISTORY_ENTRIES_PER_RUN: usize = 2000;
const MAX_DESTRUCTIVE_ACTIONS_LIMIT: i32 = 1000;
/// Regular-expression timeouts of one rule after which it is suspended for the rest of the run, so a catastrophic pattern
/// costs a bounded time.
pub(crate) const MAX_REGEX_TIMEOUTS_PER_RULE: u32 = 3;

/// Bounded, de-duplicated warnings.
#[derive(Default)]
pub(crate) struct WarningCollector {
    seen: HashSet<(Uuid, RuleWarningKind, String)>,
    items: Vec<RuleEvaluationWarning>,
}

impl WarningCollector {
    pub fn add(&mut self, warning: RuleEvaluationWarning) {
        if self.items.len() < RuleRunSummary::MAX_WARNINGS
            && self.seen.insert((warning.rule_id, warning.kind, warning.message.clone()))
        {
            self.items.push(warning);
        }
    }

    pub fn extend(&mut self, warnings: &[RuleEvaluationWarning]) {
        for warning in warnings {
            self.add(warning.clone());
        }
    }

    pub fn into_items(self) -> Vec<RuleEvaluationWarning> {
        self.items
    }
}

/// Per-run circuit breaker: a rule that timed out [`MAX_REGEX_TIMEOUTS_PER_RULE`] times is suspended for the rest of the run
/// (it does not match, like a condition that timed out).
#[derive(Default)]
pub(crate) struct TimeoutBreaker {
    timeouts: HashMap<Uuid, u32>,
    suspended: HashSet<Uuid>,
}

impl TimeoutBreaker {
    pub fn filter(&self, rules: &[Arc<MailRule>]) -> Vec<Arc<MailRule>> {
        rules.iter().filter(|r| !self.suspended.contains(&r.id)).cloned().collect()
    }

    pub fn is_suspended(&self, rule: &MailRule) -> bool {
        self.suspended.contains(&rule.id)
    }

    /// Counts the timeouts of the result and suspends rules.
    pub fn observe(&mut self, rules: &[Arc<MailRule>], result: &RuleEvaluationResult, warnings: &mut WarningCollector) {
        for timeout in result.warnings.iter().filter(|w| w.kind == RuleWarningKind::RegexTimeout) {
            if self.suspended.contains(&timeout.rule_id) {
                continue;
            }
            let count = self.timeouts.entry(timeout.rule_id).or_default();
            *count += 1;
            let Some(rule) = rules.iter().find(|r| r.id == timeout.rule_id && *count >= MAX_REGEX_TIMEOUTS_PER_RULE) else {
                continue;
            };
            self.suspended.insert(rule.id);
            tracing::warn!(rule = %rule.id, count = *count, "a rule timed out repeatedly and is skipped for the rest of the run");
            let text = format!("The rule timed out {count} times and was skipped for the rest of this run.");
            warnings.add(warning(rule, RuleWarningKind::RegexTimeout, text));
        }
    }
}

/// Mutable state of one run.
pub(crate) struct RunState {
    pub server_actions: bool,
    /// Bodies may be downloaded in this run (not in a recompute or after a failed cycle).
    pub allow_body_fetch: bool,
    /// Accounts whose provider failed a body download in this run: no further downloads.
    pub body_fetch_unavailable: HashSet<AccountId>,
    pub breaker: TimeoutBreaker,
    pub settings: RuleExecutionSettings,
    pub body_budget: usize,
    pub destructive_cap: usize,
    pub destructive_count: usize,
    /// Messages a rule marked for deletion in this run (the message list shows the mark afterwards).
    pub marked_for_delete: Vec<MessageKey>,
    /// Messages with destructive actions held back because a rule above could not be evaluated this time.
    pub deferred: Vec<MessageKey>,
    /// Messages whose text the provider failed to deliver in this run; they come last in the next one.
    pub failed_bodies: HashSet<MessageKey>,
    /// New messages that rules may hand over to agents.
    pub handoffs: HashSet<MessageKey>,
    /// Messages that the user confirmed for the agents of these rules.
    pub selected_handoffs: HashSet<(MessageKey, Uuid)>,
    /// Messages that were listed already: only rules that reach them act.
    pub existing: bool,
    /// A maximum was reached or the server refused an action: the pass goes on after the next cycle.
    pub existing_waits: bool,
    /// Other actions than destructive ones sent to the server for messages that were listed already.
    pub existing_actions: usize,
    /// An action for a listed message failed in a way that the next one may share: nothing more is sent in this cycle.
    pub existing_failed: bool,
    /// Actions of rules that are not possible at all in this account; they are left out until the next pass.
    pub existing_impossible: HashSet<(Uuid, RuleActionKind)>,
    /// The user started this run: texts are downloaded even after repeated failures.
    pub by_user: bool,
    /// Listed messages that could not be decided this time.
    pub existing_undecided: Vec<MessageKey>,
    /// History entries of this pass about actions that were only simulated or left out.
    pub existing_notes: usize,
    /// The user confirmed this run: earlier runs on the same messages do not count.
    pub on_demand: bool,
    /// The confirmed actions; `None` = no limit.
    pub confirmed: Option<HashSet<(MessageKey, RuleActionKind)>>,
    pub warnings: WarningCollector,
    /// Counters; `warnings` is filled in by [`Self::into_summary`].
    pub summary: RuleRunSummary,
    pub history: Vec<RuleHistoryEntry>,
    rule_hashes: HashMap<Uuid, (Arc<MailRule>, String)>,
}

impl RunState {
    pub fn new(configuration: &AppConfiguration, server_actions: bool, allow_body_fetch: bool) -> Self {
        let settings = configuration.rule_execution.clone();
        let cap = configuration.general.max_destructive_rule_actions_per_run.clamp(0, MAX_DESTRUCTIVE_ACTIONS_LIMIT);
        Self {
            server_actions,
            allow_body_fetch,
            body_fetch_unavailable: HashSet::new(),
            breaker: Default::default(),
            body_budget: settings.effective_max_body_fetches_per_cycle(),
            settings,
            destructive_cap: cap as usize,
            destructive_count: 0,
            marked_for_delete: vec![],
            deferred: vec![],
            failed_bodies: HashSet::new(),
            handoffs: HashSet::new(),
            selected_handoffs: HashSet::new(),
            existing: false,
            existing_waits: false,
            existing_actions: 0,
            existing_failed: false,
            existing_impossible: HashSet::new(),
            by_user: false,
            existing_undecided: vec![],
            existing_notes: 0,
            on_demand: false,
            confirmed: None,
            warnings: Default::default(),
            summary: Default::default(),
            history: vec![],
            rule_hashes: HashMap::new(),
        }
    }

    pub fn rule_hash(&mut self, rule: &Arc<MailRule>) -> String {
        match self.rule_hashes.get(&rule.id) {
            Some((known, hash)) if Arc::ptr_eq(known, rule) => hash.clone(),
            _ => {
                let hash = fingerprint::compute_rule(rule);
                self.rule_hashes.insert(rule.id, (rule.clone(), hash.clone()));
                hash
            }
        }
    }

    /// Adds a history entry and counts the outcome.
    pub fn record(
        &mut self,
        rule: &MailRule,
        message: &CachedMessage,
        action: &RuleAction,
        outcome: RuleHistoryOutcome,
        reason: Option<&str>,
        now: DateTime<Utc>,
    ) {
        *match outcome {
            RuleHistoryOutcome::Simulated => &mut self.summary.actions_simulated,
            RuleHistoryOutcome::Executed => &mut self.summary.actions_executed,
            RuleHistoryOutcome::Skipped => &mut self.summary.actions_skipped,
            RuleHistoryOutcome::Failed => &mut self.summary.actions_failed,
        } += 1;
        if self.history.len() >= MAX_HISTORY_ENTRIES_PER_RUN {
            return;
        }
        self.history.push(RuleHistoryEntry {
            id: 0,
            time_utc: now,
            rule_id: rule.id,
            rule_name: clean_text(&rule.name, MAX_HISTORY_RULE_NAME).unwrap_or_default(),
            message: message.summary.key.clone(),
            action: action.kind,
            action_argument: action.argument.as_deref().and_then(|a| clean_text(a, MAX_HISTORY_REASON)),
            outcome,
            reason: reason.and_then(|r| clean_text(r, MAX_HISTORY_REASON)),
            subject: clean_text(&message.summary.subject, MAX_HISTORY_SUBJECT),
        });
    }

    pub fn into_summary(self) -> RuleRunSummary {
        RuleRunSummary { warnings: self.warnings.into_items(), ..self.summary }
    }
}
