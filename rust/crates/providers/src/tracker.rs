//! Collects one outcome per requested message (provider-contract.md section 5).
//!
//! The first decision for a key wins, so a later code path cannot turn a failure into a confirmation. A key without a decision
//! is reported as failed ("not sent"), never as confirmed.
use mailmonitor_core::accounts::{AccessMode, AccountId};
use mailmonitor_core::messages::MessageKey;
use mailmonitor_core::providers::{
    MessageOperationOutcome, MessageOperationRequest, MessageOperationResult, OperationState, ProviderCapabilities,
    ProviderErrorCategory,
};
use std::collections::{HashMap, HashSet};

pub const CAPABILITY_MISSING: &str = "CapabilityMissing";
pub const READ_ONLY: &str = "ReadOnly";
pub const CROSS_ACCOUNT: &str = "CrossAccount";
pub const INVALID_KEY: &str = "InvalidKey";
pub const NOT_SENT: &str = "NotSent";
/// A permanent deletion ended half-way: the message is in the Trash.
pub const MOVED_TO_TRASH: &str = "MovedToTrash";
pub const CONNECTION_LOST: &str = "ConnectionLost";

type Decision = (OperationState, Option<String>, Option<String>);

pub struct OperationTracker {
    pub request: MessageOperationRequest,
    outcomes: HashMap<MessageKey, Decision>,
}

impl OperationTracker {
    pub fn new(request: &MessageOperationRequest) -> Self {
        Self { request: request.clone(), outcomes: HashMap::new() }
    }

    /// Distinct requested keys without an outcome, in request order.
    pub fn pending(&self) -> Vec<MessageKey> {
        let mut seen = HashSet::new();
        self.request.messages.iter().filter(|k| !self.outcomes.contains_key(*k) && seen.insert(*k)).cloned().collect()
    }

    pub fn has_pending(&self) -> bool {
        self.request.messages.iter().any(|k| !self.outcomes.contains_key(k))
    }

    /// The local checks (read-only account, foreign keys, capability). True when nothing is left to send.
    pub fn reject_all_if_invalid(&mut self, account: AccountId, mode: AccessMode, capabilities: ProviderCapabilities) -> bool {
        let foreign: Vec<_> = self.request.messages.iter().filter(|k| k.account_id != account).cloned().collect();
        self.reject(&foreign, CROSS_ACCOUNT, "The message belongs to a different account.");
        if self.request.account_id != account {
            self.reject_pending(CROSS_ACCOUNT, "The request belongs to a different account.");
        }
        if mode != AccessMode::Manage {
            self.reject_pending(READ_ONLY, "The account is read-only.");
        }
        if !capabilities.has(self.request.kind.required_capability()) {
            self.reject_pending(CAPABILITY_MISSING, "The server does not support this operation.");
        }
        !self.has_pending()
    }

    pub fn confirm(&mut self, keys: &[MessageKey]) {
        self.set(keys, OperationState::Confirmed, None, None);
    }
    pub fn fail(&mut self, keys: &[MessageKey], code: &str, detail: &str) {
        self.set(keys, OperationState::Failed, Some(code), Some(detail));
    }
    pub fn fail_as(&mut self, keys: &[MessageKey], category: ProviderErrorCategory, detail: &str) {
        self.fail(keys, &format!("{category:?}"), detail);
    }
    pub fn reject(&mut self, keys: &[MessageKey], code: &str, detail: &str) {
        self.set(keys, OperationState::Rejected, Some(code), Some(detail));
    }
    pub fn ambiguous(&mut self, keys: &[MessageKey], detail: &str) {
        self.set(keys, OperationState::Ambiguous, Some(CONNECTION_LOST), Some(detail));
    }
    pub fn postpone(&mut self, keys: &[MessageKey], code: &str, detail: &str) {
        self.set(keys, OperationState::Pending, Some(code), Some(detail));
    }
    pub fn fail_pending(&mut self, category: ProviderErrorCategory, detail: &str) {
        let keys = self.pending();
        self.fail_as(&keys, category, detail);
    }
    pub fn reject_pending(&mut self, code: &str, detail: &str) {
        let keys = self.pending();
        self.reject(&keys, code, detail);
    }

    fn set(&mut self, keys: &[MessageKey], state: OperationState, code: Option<&str>, detail: Option<&str>) {
        for key in keys {
            self.outcomes.entry(key.clone()).or_insert_with(|| (state, code.map(str::to_owned), detail.map(str::to_owned)));
        }
    }

    /// One outcome per requested key in request order; duplicates repeat the same outcome.
    pub fn result(&self) -> MessageOperationResult {
        let outcomes = self
            .request
            .messages
            .iter()
            .map(|key| {
                let (state, error_code, detail) = self.outcomes.get(key).cloned().unwrap_or_else(|| {
                    (
                        OperationState::Failed,
                        Some(NOT_SENT.to_owned()),
                        Some("The operation was not sent to the server.".to_owned()),
                    )
                });
                MessageOperationOutcome { key: key.clone(), state, error_code, detail }
            })
            .collect();
        MessageOperationResult { operation_id: self.request.operation_id, outcomes }
    }
}

pub fn count(result: &MessageOperationResult, state: OperationState) -> usize {
    result.outcomes.iter().filter(|o| o.state == state).count()
}
