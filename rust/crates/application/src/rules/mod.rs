//! Runs the configured rules after every synchronization cycle and on demand.
mod body_cache;
mod helpers;
mod rule_processing_service;
mod run_state;

pub(crate) use helpers::clean_text as clean_line;
pub use helpers::{build_annotation, content_identity, to_operation_kind, try_normalize_color};
pub use rule_processing_service::{RuleProcessingDependencies, RuleProcessingService};

use crate::error::ApplicationResult;
use async_trait::async_trait;
use mailmonitor_core::{
    accounts::AccountId,
    messages::MessageKey,
    rules::{RuleActionKind, RuleAnnotation, RuleEvaluationResult, RuleEvaluationWarning},
};
use std::collections::{HashMap, HashSet};
use tokio_util::sync::CancellationToken;

/// Current rule results of messages (used by notifications).
#[async_trait]
pub trait RuleAnnotations: Send + Sync {
    /// Current annotations of messages of one account. Missing or outdated ones are evaluated first: never with server
    /// actions; bodies may be downloaded when a rule needs them (bounded, never for a disabled account).
    async fn ensure_annotations(
        &self,
        account_id: AccountId,
        keys: &[MessageKey],
        cancel: &CancellationToken,
    ) -> ApplicationResult<HashMap<MessageKey, RuleAnnotation>>;
}

/// An explicit (user-requested) rule run over cached messages.
#[derive(Clone, Debug)]
pub struct RuleRunRequest {
    pub account_id: AccountId,
    /// Messages to process; empty = the account's newest cached messages (up to [`Self::MAX_MESSAGES`]).
    pub messages: Vec<MessageKey>,
    /// Also execute server actions of active rules, subject to every safeguard and the ledger.
    pub execute_server_actions: bool,
    /// The user confirmed this run with these actions: every other one is left out, and what the rules did to the messages
    /// before does not count. `None` = a run with the same protection against repetition as a cycle.
    pub confirmed: Option<HashSet<(MessageKey, RuleActionKind)>>,
    /// The user confirmed handing these messages over to the agents of these rules (by id). Otherwise a run on demand hands
    /// nothing over.
    pub handoffs: HashSet<(MessageKey, uuid::Uuid)>,
}
impl RuleRunRequest {
    /// Upper bound of messages per run.
    pub const MAX_MESSAGES: usize = 5000;
}

/// Counters and warnings of one rule run.
#[derive(Clone, Debug, Default)]
pub struct RuleRunSummary {
    pub messages_evaluated: usize,
    pub annotations_changed: usize,
    pub bodies_fetched: usize,
    pub actions_executed: usize,
    pub actions_simulated: usize,
    pub actions_skipped: usize,
    pub actions_failed: usize,
    /// Messages that wait for an agent after the user confirmed it.
    pub handed_over: usize,
    /// The maximum of destructive actions per run was reached; further ones were skipped.
    pub destructive_limit_reached: bool,
    /// At most [`Self::MAX_WARNINGS`]; never contain message content.
    pub warnings: Vec<RuleEvaluationWarning>,
}
impl RuleRunSummary {
    /// Upper bound of warnings kept per run.
    pub const MAX_WARNINGS: usize = 100;
}

/// Request for a dry run of (possibly unsaved) rules against cached messages.
#[derive(Clone, Debug)]
pub struct RuleSimulationRequest {
    /// Empty = all accounts.
    pub accounts: Vec<AccountId>,
    /// Exactly these messages (at most [`RuleRunRequest::MAX_MESSAGES`]); empty = the newest ones.
    pub messages: Vec<MessageKey>,
    /// Newest cached messages to test (clamped to 1..=[`Self::MAX_MESSAGES_LIMIT`]).
    pub max_messages: usize,
}
impl RuleSimulationRequest {
    /// Upper bound of messages per dry run.
    pub const MAX_MESSAGES_LIMIT: usize = 2000;
}
impl Default for RuleSimulationRequest {
    fn default() -> Self {
        Self { accounts: vec![], messages: vec![], max_messages: 500 }
    }
}

/// Dry run result of one message that at least one rule matched.
#[derive(Clone, Debug)]
pub struct RuleSimulationItem {
    pub key: MessageKey,
    /// Truncated for display.
    pub subject: String,
    /// The matches with the actions they would perform.
    pub result: RuleEvaluationResult,
    /// Order and id of a rule that could not be evaluated: destructive actions of the rules below it are held back.
    pub held_back_below: Option<(i32, uuid::Uuid)>,
}

/// Result of a dry run.
#[derive(Clone, Debug)]
pub struct RuleSimulationResult {
    pub messages_evaluated: usize,
    pub matches: Vec<RuleSimulationItem>,
    pub warnings: Vec<RuleEvaluationWarning>,
}

/// Stored rule results changed.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct RuleAnnotationsChanged {
    /// `None` = several accounts (see `is_bulk_change`).
    pub account_id: Option<AccountId>,
    pub keys: Vec<MessageKey>,
    /// Many messages changed: reload instead of updating `keys`.
    pub is_bulk_change: bool,
}
