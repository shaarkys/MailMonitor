//! Local rules: persisted model, evaluation models, history, ledger and annotations.
pub mod evaluator;
pub mod fingerprint;
pub mod transfer;
pub mod validator;

use crate::{
    accounts::AccountId,
    agents::RuleHandoff,
    messages::{MessageKey, MessageSummary},
    storage::StorageResult,
};
use async_trait::async_trait;
use chrono::{DateTime, Utc};
use serde::{Deserialize, Serialize};
use std::{collections::HashMap, sync::Arc};
use uuid::Uuid;

#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash, Serialize, Deserialize)]
pub enum RuleField {
    SenderAddress = 0,
    SenderDisplayName = 1,
    SenderDomain = 2,
    Subject = 3,
    Recipient = 4,
    SizeBytes = 5,
    AgeMinutes = 6,
    Header = 7,
    Body = 8,
    HasAttachments = 9,
    Account = 10,
    Folder = 11,
    IsRead = 12,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash, Serialize, Deserialize)]
pub enum RuleOperator {
    Equals = 0,
    Contains = 1,
    StartsWith = 2,
    EndsWith = 3,
    Wildcard = 4,
    Regex = 5,
    GreaterThan = 6,
    LessThan = 7,
    GreaterOrEqual = 8,
    LessOrEqual = 9,
    IsTrue = 10,
    IsFalse = 11,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RuleCondition {
    pub field: RuleField,
    pub operator: RuleOperator,
    #[serde(default)]
    pub value: String,
    #[serde(default)]
    pub header_name: Option<String>,
    #[serde(default)]
    pub case_sensitive: bool,
    #[serde(default)]
    pub negate: bool,
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Hash, Serialize, Deserialize)]
pub enum RuleGroupMode {
    #[default]
    All = 0,
    Any = 1,
}

#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct RuleConditionGroup {
    pub mode: RuleGroupMode,
    pub conditions: Vec<RuleCondition>,
    pub groups: Vec<RuleConditionGroup>,
    pub negate: bool,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[repr(i32)]
pub enum RuleActionKind {
    Highlight = 0,
    AssignCategory = 1,
    SuppressNotification = 2,
    PlaySound = 3,
    Flag = 4,
    MarkRead = 5,
    MoveToTrash = 6,
    MoveToFolder = 7,
    ReportSpam = 8,
    /// Exempts the message from destructive actions of this and later rules.
    Protect = 9,
    /// Local mark only; not destructive.
    MarkForDeletion = 10,
    /// Cannot be undone. Stored as `MoveToTrash` with an addition, see [`StoredAction`].
    DeletePermanently = 11,
}
impl RuleActionKind {
    pub const ALL: [Self; 12] = [
        Self::Highlight,
        Self::AssignCategory,
        Self::SuppressNotification,
        Self::PlaySound,
        Self::Flag,
        Self::MarkRead,
        Self::MoveToTrash,
        Self::MoveToFolder,
        Self::ReportSpam,
        Self::Protect,
        Self::MarkForDeletion,
        Self::DeletePermanently,
    ];
    pub fn from_i32(value: i32) -> Option<Self> {
        Self::ALL.into_iter().find(|k| *k as i32 == value)
    }
    pub fn is_destructive(self) -> bool {
        matches!(self, Self::MoveToTrash | Self::MoveToFolder | Self::ReportSpam | Self::DeletePermanently)
    }
    pub fn changes_server_state(self) -> bool {
        self.is_destructive() || matches!(self, Self::Flag | Self::MarkRead)
    }
    /// Executed once per message with a history entry and a ledger record.
    pub fn is_executed_per_message(self) -> bool {
        self.changes_server_state() || self == Self::MarkForDeletion
    }
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(from = "StoredAction", into = "StoredAction")]
pub struct RuleAction {
    pub kind: RuleActionKind,
    /// Colour, category, sound name or folder ID depending on the kind.
    pub argument: Option<String>,
}

/// An action in the settings and in exports. Earlier versions refuse a whole file with an unknown kind of action, but
/// ignore an unknown property: they move the message to the Trash instead of deleting it permanently.
#[derive(Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct StoredAction {
    kind: RuleActionKind,
    #[serde(default)]
    argument: Option<String>,
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    permanently: bool,
}
impl From<StoredAction> for RuleAction {
    fn from(stored: StoredAction) -> Self {
        let permanently = stored.permanently && stored.kind == RuleActionKind::MoveToTrash;
        Self { kind: if permanently { RuleActionKind::DeletePermanently } else { stored.kind }, argument: stored.argument }
    }
}
impl From<RuleAction> for StoredAction {
    fn from(action: RuleAction) -> Self {
        let permanently = action.kind == RuleActionKind::DeletePermanently;
        Self { kind: if permanently { RuleActionKind::MoveToTrash } else { action.kind }, argument: action.argument, permanently }
    }
}

/// Which messages the per-message actions of a rule reach. Each step includes the previous one. Colours, categories and
/// the other local results always apply to every listed message.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, PartialOrd, Ord, Hash, Serialize, Deserialize)]
pub enum RuleReach {
    /// Messages that arrive or change after the rule was saved.
    #[default]
    New = 0,
    /// Also every unread message that is listed already.
    Unread = 1,
    /// Also every message that is listed already, read or not.
    All = 2,
}
impl RuleReach {
    fn is_default(&self) -> bool {
        *self == Self::New
    }
    /// Whether a rule acts on a message that was listed already.
    pub fn covers_existing(self, is_read: bool) -> bool {
        self == Self::All || (self == Self::Unread && !is_read)
    }
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Hash, Serialize, Deserialize)]
pub enum RuleExecutionMode {
    #[default]
    Simulation = 0,
    /// Destructive actions additionally need `destructive_actions_authorized`.
    Active = 1,
}

fn yes() -> bool {
    true
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct MailRule {
    pub id: Uuid,
    pub name: String,
    #[serde(default = "yes")]
    pub is_enabled: bool,
    #[serde(default)]
    pub mode: RuleExecutionMode,
    #[serde(default)]
    pub destructive_actions_authorized: bool,
    #[serde(default)]
    pub order: i32,
    #[serde(default)]
    pub stop_processing: bool,
    /// Empty = all accounts.
    #[serde(default)]
    pub account_scope: Vec<AccountId>,
    #[serde(default)]
    pub conditions: RuleConditionGroup,
    #[serde(default)]
    pub actions: Vec<RuleAction>,
    /// Hands new messages over to an agent (ADR 0023). Not an action: earlier versions ignore this property, but refuse
    /// an unknown kind of action. Not part of the rule hashes either.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub agent_handoff: Option<RuleHandoff>,
    /// Earlier versions ignore it and act on new messages only. Not part of the rule hashes: a wider reach must not make
    /// the rule act again on the messages it has already handled.
    #[serde(default, skip_serializing_if = "RuleReach::is_default")]
    pub applies_to: RuleReach,
}
impl MailRule {
    pub fn new(id: Uuid, name: impl Into<String>) -> Self {
        Self {
            id,
            name: name.into(),
            is_enabled: true,
            mode: RuleExecutionMode::Simulation,
            destructive_actions_authorized: false,
            order: 0,
            stop_processing: false,
            account_scope: vec![],
            conditions: Default::default(),
            actions: vec![],
            agent_handoff: None,
            applies_to: RuleReach::New,
        }
    }
    pub fn has_destructive_actions(&self) -> bool {
        self.actions.iter().any(|a| a.kind.is_destructive())
    }
    pub fn deletes_permanently(&self) -> bool {
        self.actions.iter().any(|a| a.kind == RuleActionKind::DeletePermanently)
    }
    /// Simulation mode and no destructive authorization.
    pub fn as_imported_safe(&self) -> Self {
        Self { mode: RuleExecutionMode::Simulation, destructive_actions_authorized: false, ..self.clone() }
    }
}

/// Out-of-range values are clamped when used, never rejected.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct RuleExecutionSettings {
    pub allow_body_fetch_for_rules: bool,
    pub max_body_fetch_bytes: i32,
    pub max_body_text_chars: i32,
    pub max_body_fetches_per_cycle: i32,
}
impl Default for RuleExecutionSettings {
    fn default() -> Self {
        Self {
            allow_body_fetch_for_rules: true,
            max_body_fetch_bytes: 256 * 1024,
            max_body_text_chars: 64 * 1024,
            max_body_fetches_per_cycle: 50,
        }
    }
}
impl RuleExecutionSettings {
    pub fn effective_max_body_fetch_bytes(&self) -> usize {
        self.max_body_fetch_bytes.clamp(16 * 1024, 4 * 1024 * 1024) as usize
    }
    pub fn effective_max_body_text_chars(&self) -> usize {
        self.max_body_text_chars.clamp(1024, 256 * 1024) as usize
    }
    pub fn effective_max_body_fetches_per_cycle(&self) -> usize {
        self.max_body_fetches_per_cycle.clamp(0, 500) as usize
    }
}

pub struct RuleEvaluationContext<'a> {
    pub message: &'a MessageSummary,
    pub now_utc: DateTime<Utc>,
    /// `None` = not retrieved (body conditions are unknown).
    pub plain_text_body: Option<&'a str>,
    pub account_display_name: Option<&'a str>,
}

#[derive(Clone, Debug)]
pub struct RuleMatch {
    pub rule: Arc<MailRule>,
    /// Actions after removing those that are not executable.
    pub actions: Vec<RuleAction>,
    pub is_simulation: bool,
}

#[derive(Clone, Debug, Default)]
pub struct RuleEvaluationResult {
    pub matches: Vec<RuleMatch>,
    /// Contributed only by active rules.
    pub effective_actions: Vec<RuleAction>,
    pub is_protected: bool,
    /// Rules that neither match nor fail to match, because something they need is missing or could not be evaluated.
    pub undecided: Vec<Uuid>,
    pub warnings: Vec<RuleEvaluationWarning>,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub enum RuleWarningKind {
    RegexTimeout,
    InvalidPattern,
    PatternTooLong,
    InvalidNumber,
    OperatorNotSupported,
    MissingHeaderName,
    DepthExceeded,
    DestructiveActionNotAuthorized,
    DestructiveActionProtected,
    ConflictingDestructiveAction,
    InvalidAction,
    SimulatedStopProcessing,
    BodyUnavailable,
    DestructiveLimitReached,
}

/// `message` never contains message content.
#[derive(Clone, Debug)]
pub struct RuleEvaluationWarning {
    pub rule_id: Uuid,
    pub rule_name: String,
    pub kind: RuleWarningKind,
    pub message: String,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
#[repr(i32)]
pub enum RuleHistoryOutcome {
    Simulated = 0,
    Executed = 1,
    Skipped = 2,
    Failed = 3,
}

/// Stable reason codes; the UI localizes them.
pub mod history_reasons {
    pub const READ_ONLY_ACCOUNT: &str = "ReadOnlyAccount";
    pub const NOT_AUTHORIZED: &str = "NotAuthorized";
    pub const PROTECTED: &str = "Protected";
    pub const CONFLICTING_DESTRUCTIVE_ACTION: &str = "ConflictingDestructiveAction";
    pub const DESTRUCTIVE_LIMIT_REACHED: &str = "DestructiveLimitReached";
    pub const ALREADY_APPLIED: &str = "AlreadyApplied";
    pub const ALREADY_PROCESSED: &str = "AlreadyProcessed";
    pub const PENDING_CONFIRMATION: &str = "PendingConfirmation";
    pub const AMBIGUOUS: &str = "Ambiguous";
    pub const LOCAL_ONLY: &str = "LocalOnly";
    /// A rule above could protect the message, but the text it needs was not available.
    pub const PROTECTION_UNKNOWN: &str = "ProtectionUnknown";
}

#[derive(Clone, Debug)]
pub struct RuleHistoryEntry {
    /// 0 before the entry is stored.
    pub id: i64,
    pub time_utc: DateTime<Utc>,
    pub rule_id: Uuid,
    pub rule_name: String,
    pub message: MessageKey,
    pub action: RuleActionKind,
    pub action_argument: Option<String>,
    pub outcome: RuleHistoryOutcome,
    pub reason: Option<String>,
    /// Truncated to [`MAX_HISTORY_SUBJECT`].
    pub subject: Option<String>,
}
pub const MAX_HISTORY_SUBJECT: usize = 120;
pub const MAX_HISTORY_RULE_NAME: usize = 200;
pub const MAX_HISTORY_REASON: usize = 200;
pub const MAX_HISTORY_LIMIT: usize = 5000;

#[derive(Clone, Debug)]
pub struct RuleHistoryQuery {
    pub rule_id: Option<Uuid>,
    pub account_id: Option<AccountId>,
    pub limit: usize,
}
impl Default for RuleHistoryQuery {
    fn default() -> Self {
        Self { rule_id: None, account_id: None, limit: 200 }
    }
}

#[async_trait]
pub trait RuleHistoryStore: Send + Sync {
    async fn append(&self, entries: Vec<RuleHistoryEntry>) -> StorageResult<()>;
    /// Newest first.
    async fn query(&self, query: RuleHistoryQuery) -> StorageResult<Vec<RuleHistoryEntry>>;
    async fn clear(&self, rule_id: Option<Uuid>) -> StorageResult<()>;
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
#[repr(i32)]
pub enum RuleLedgerDisposition {
    Attempted = 0,
    Simulated = 1,
    Skipped = 2,
}

#[derive(Clone, Debug, PartialEq, Eq, Hash)]
pub struct RuleLedgerKey {
    pub rule_id: Uuid,
    pub rule_content_hash: String,
    pub message: MessageKey,
    pub action: RuleActionKind,
    pub disposition: RuleLedgerDisposition,
    pub detail: Option<String>,
}

/// Persistent loop protection.
#[async_trait]
pub trait RuleActionLedger: Send + Sync {
    /// `false` when the key was recorded before.
    async fn try_record(&self, key: &RuleLedgerKey) -> StorageResult<bool>;
    async fn contains(&self, key: &RuleLedgerKey) -> StorageResult<bool>;
}

pub trait MessageBodyTextExtractor: Send + Sync {
    /// Plain text truncated to `max_chars`; empty without a text body; `None` when it cannot be parsed within the limits.
    fn extract_plain_text(&self, raw: &[u8], max_chars: usize) -> Option<String>;
}

/// Local result of the rules for one message.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct RuleAnnotation {
    pub key: MessageKey,
    pub rule_set_hash: String,
    pub evaluated_utc: DateTime<Utc>,
    pub highlight_color: Option<String>,
    pub categories: Vec<String>,
    /// Parallel to `matched_rule_names`.
    pub matched_rule_ids: Vec<Uuid>,
    pub matched_rule_names: Vec<String>,
    pub suppress_notification: bool,
    pub sound_requested: bool,
    pub sound_name: Option<String>,
}
impl RuleAnnotation {
    pub const MAX_CATEGORIES: usize = 16;
    pub const MAX_CATEGORY_LENGTH: usize = 100;
    pub const MAX_MATCHED_RULES: usize = 32;
    /// Ignores `evaluated_utc`.
    pub fn has_same_content(&self, other: Option<&Self>) -> bool {
        other.is_some_and(|o| Self { evaluated_utc: o.evaluated_utc, ..self.clone() } == *o)
    }
}

#[async_trait]
pub trait RuleAnnotationStore: Send + Sync {
    async fn get_many(&self, keys: &[MessageKey]) -> StorageResult<HashMap<MessageKey, RuleAnnotation>>;
    /// Annotations of messages that are not cached are ignored.
    async fn save(&self, annotations: Vec<RuleAnnotation>) -> StorageResult<()>;
    /// Present messages whose annotation is missing or from another rule set, newest first.
    async fn get_stale_keys(
        &self,
        rule_set_hash: &str,
        account: Option<AccountId>,
        limit: usize,
    ) -> StorageResult<Vec<MessageKey>>;
    async fn clear(&self) -> StorageResult<()>;
}
