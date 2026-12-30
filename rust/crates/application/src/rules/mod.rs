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
    rules::{RuleAnnotation, RuleEvaluationResult, RuleEvaluationWarning},
};
use std::collections::HashMap;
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
    /// `None` = all accounts.
    pub account_id: Option<AccountId>,
    /// Newest cached messages to test (clamped to 1..=[`Self::MAX_MESSAGES_LIMIT`]).
    pub max_messages: usize,
}
impl RuleSimulationRequest {
    /// Upper bound of messages per dry run.
    pub const MAX_MESSAGES_LIMIT: usize = 2000;
}
impl Default for RuleSimulationRequest {
    fn default() -> Self {
        Self { account_id: None, max_messages: 500 }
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
