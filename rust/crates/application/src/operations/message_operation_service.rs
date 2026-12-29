use super::{PendingOperationResolved, failure_codes, pending_deletion_verifier::PendingDeletionVerifier, rejection_codes};
use crate::{
    accounts::AccountService,
    error::{ApplicationError, ApplicationResult},
    internal::{HandlerRegistration, catch_panic, check},
    providers::{MailProviderLease, MailProviderRegistry},
    sync::{AccountSyncGate, SyncEvents},
};
use async_trait::async_trait;
use mailmonitor_core::{
    accounts::AccessMode,
    messages::MessageKey,
    providers::{
        MessageOperationKind, MessageOperationOutcome, MessageOperationRequest, MessageOperationResult, OperationState,
        ProviderErrorCategory,
    },
    storage::{MailboxCache, StorageResult},
};
use std::{
    collections::{HashMap, HashSet},
    sync::{Arc, Weak},
};
use tokio::sync::broadcast;
use tokio_util::sync::CancellationToken;

/// Executes user- or rule-initiated write operations with every safety guard.
#[async_trait]
pub trait MessageOperations: Send + Sync {
    /// Executes the request. Rejections and failures are outcomes; an error means that nothing was sent to the server.
    async fn execute(
        &self,
        request: MessageOperationRequest,
        cancel: &CancellationToken,
    ) -> ApplicationResult<MessageOperationResult>;
}

/// Executes write operations with local guards. Nothing is sent to the server unless every guard passes; outcomes are
/// recorded in the cache and messages are never removed locally here (the next synchronization reflects the server).
/// Destructive operations are never retried. A permanent deletion the provider reports as Pending (POP3 with LOGIN-DELAY)
/// stays Pending and is resolved by the account's next successful synchronizations; other unfinished outcomes are recorded
/// as Ambiguous (destructive) or Failed.
pub struct MessageOperationService {
    accounts: Arc<AccountService>,
    providers: Arc<MailProviderRegistry>,
    executor: Arc<Executor>,
    sync_gate: Arc<AccountSyncGate>,
    resolved: broadcast::Sender<PendingOperationResolved>,
    _registrations: [HandlerRegistration; 2],
}

/// The part that outlives a dropped `execute` future.
struct Executor {
    cache: Arc<dyn MailboxCache>,
    pending_deletions: Arc<PendingDeletionVerifier>,
}

impl MessageOperationService {
    /// `events` delivers the synchronizations that resolve pending deletions; `sync_gate` is the account service's.
    pub fn new(
        accounts: Arc<AccountService>,
        providers: Arc<MailProviderRegistry>,
        cache: Arc<dyn MailboxCache>,
        events: &SyncEvents,
        sync_gate: Arc<AccountSyncGate>,
    ) -> Self {
        let resolved = broadcast::channel(1024).0;
        let pending_deletions = PendingDeletionVerifier::new(accounts.clone(), cache.clone(), resolved.clone());
        // The intermediate variables fix the concrete type that is coerced to the trait object.
        let (completed, reset) = (Arc::downgrade(&pending_deletions), Arc::downgrade(&pending_deletions));
        let _registrations =
            [events.add_completed_handler(completed as Weak<_>), sync_gate.add_mailbox_reset_handler(reset as Weak<_>)];
        let executor = Arc::new(Executor { cache, pending_deletions });
        Self { accounts, providers, executor, sync_gate, resolved, _registrations }
    }

    /// Deletions first reported as Pending that a synchronization has resolved.
    pub fn subscribe_pending_operation_resolved(&self) -> broadcast::Receiver<PendingOperationResolved> {
        self.resolved.subscribe()
    }

    /// Completes when the verifications of pending deletions queued so far have finished.
    #[cfg(test)]
    pub(crate) async fn when_pending_verification_idle(&self) {
        self.executor.pending_deletions.when_idle().await;
    }

    #[cfg(test)]
    pub(crate) fn pending_verification_count(&self) -> usize {
        self.executor.pending_deletions.tracked_count()
    }

    async fn contains_unknown_message(&self, keys: &[MessageKey]) -> ApplicationResult<bool> {
        for key in keys {
            if self.executor.cache.get(key).await?.is_none() {
                return Ok(true);
            }
        }
        Ok(false)
    }
}

impl Drop for MessageOperationService {
    fn drop(&mut self) {
        // Unresolved deletions stay Pending in the cache and are adopted again after a restart.
        self.executor.pending_deletions.dispose();
    }
}

#[async_trait]
impl MessageOperations for MessageOperationService {
    async fn execute(
        &self,
        mut request: MessageOperationRequest,
        cancel: &CancellationToken,
    ) -> ApplicationResult<MessageOperationResult> {
        let mut seen = HashSet::new();
        request.messages.retain(|key| seen.insert(key.clone()));
        if request.messages.is_empty() {
            return Ok(MessageOperationResult { operation_id: request.operation_id, outcomes: vec![] });
        }
        if request.messages.iter().any(|k| k.account_id != request.account_id) {
            tracing::warn!(operation = %request.operation_id, account = %request.account_id,
                "operation contains messages of another account");
            let detail = "Messages of other accounts cannot be part of this operation.";
            return Ok(reject(&request, rejection_codes::CROSS_ACCOUNT, detail));
        }

        let accounts = self.accounts.get_accounts().await?;
        let Some(account) = accounts.into_iter().find(|a| a.id == request.account_id) else {
            return Ok(reject(&request, rejection_codes::ACCOUNT_NOT_FOUND, "The account does not exist."));
        };
        if !account.is_enabled {
            return Ok(reject(&request, rejection_codes::ACCOUNT_DISABLED, "The account is disabled."));
        }
        if account.access_mode != AccessMode::Manage {
            return Ok(reject(&request, rejection_codes::READ_ONLY, "The account is configured as read-only."));
        }
        if request.kind == MessageOperationKind::MoveToFolder
            && request.target_folder_id.as_deref().is_none_or(|f| f.trim().is_empty())
        {
            return Ok(reject(&request, rejection_codes::TARGET_FOLDER_REQUIRED, "A target folder is required."));
        }
        if self.sync_gate.version(account.id).mailbox > 0 && self.contains_unknown_message(&request.messages).await? {
            // A request prepared before the account was switched to another mailbox must not act on the new one.
            let detail = "The account was switched to another mailbox.";
            return Ok(reject(&request, rejection_codes::MAILBOX_CHANGED, detail));
        }

        let lease = match self.providers.acquire_provider(&account) {
            Ok(lease) => lease,
            Err(error) => {
                tracing::warn!(account = %account.id, category = ?error.category, "no mail provider is available");
                return Ok(reject(&request, rejection_codes::PROVIDER_UNAVAILABLE, &error.message));
            }
        };
        if !lease.provider().capabilities().has(request.kind.required_capability()) {
            let detail = "The mailbox does not support this operation.";
            return Ok(reject(&request, rejection_codes::CAPABILITY_MISSING, detail));
        }
        check(cancel)?;

        // On a task of its own: once something was sent, the outcome is recorded even when the caller goes away.
        let (executor, cancel) = (self.executor.clone(), cancel.clone());
        tokio::spawn(async move { executor.execute_on_provider(lease, request, &cancel).await })
            .await
            .unwrap_or(Err(ApplicationError::Unexpected))
    }
}

impl Executor {
    async fn execute_on_provider(
        &self,
        lease: MailProviderLease,
        request: MessageOperationRequest,
        cancel: &CancellationToken,
    ) -> ApplicationResult<MessageOperationResult> {
        self.cache.record_operation_state(&request.messages, request.kind, OperationState::Pending).await?;
        tracing::info!(operation = %request.operation_id, account = %request.account_id, kind = ?request.kind,
            count = request.messages.len(), "executing operation");

        let outcomes = match catch_panic(lease.provider().execute(&request, cancel)).await {
            Some(Ok(result)) => reconcile_outcomes(&request, result),
            // The request may already have reached the server.
            Some(Err(error)) if error.is_cancelled() => {
                unknown_outcomes(&request, failure_codes::CANCELLED, "The operation was cancelled.")
            }
            Some(Err(error)) => {
                let state = if request.kind.is_destructive() && !failed_before_the_server_acted(error.category) {
                    OperationState::Ambiguous
                } else {
                    OperationState::Failed
                };
                tracing::warn!(operation = %request.operation_id, account = %request.account_id, kind = ?request.kind,
                    category = ?error.category, ?state, "operation failed");
                let code = format!("{:?}", error.category);
                request.messages.iter().map(|key| outcome(key, state, &code, &error.message)).collect()
            }
            None => {
                // A panic says nothing about whether the server already acted.
                tracing::error!(operation = %request.operation_id, account = %request.account_id, kind = ?request.kind,
                    "operation failed unexpectedly");
                unknown_outcomes(&request, failure_codes::UNEXPECTED, "The operation failed unexpectedly.")
            }
        };
        drop(lease);

        self.record_outcomes(&request, &outcomes).await;
        if let Err(error) = self.apply_local_state(&request, &outcomes).await {
            tracing::warn!(operation = %request.operation_id, account = %request.account_id, %error,
                "updating the local read or new state after an operation failed");
        }
        let pending = keys_in(&outcomes, &[OperationState::Pending]);
        if !pending.is_empty() {
            self.pending_deletions.track(request.account_id, &pending);
        }

        let count = |state| outcomes.iter().filter(|o| o.state == state).count();
        tracing::info!(operation = %request.operation_id, account = %request.account_id, kind = ?request.kind,
            confirmed = count(OperationState::Confirmed), ambiguous = count(OperationState::Ambiguous),
            failed = count(OperationState::Failed) + count(OperationState::Rejected), pending = pending.len(),
            "operation finished");
        Ok(MessageOperationResult { operation_id: request.operation_id, outcomes })
    }

    /// Not cancellable: the server may already have acted and the cache must reflect it.
    async fn record_outcomes(&self, request: &MessageOperationRequest, outcomes: &[MessageOperationOutcome]) {
        use OperationState as S;
        for state in [S::Confirmed, S::Failed, S::Ambiguous, S::Rejected, S::Pending] {
            let keys = keys_in(outcomes, &[state]);
            if keys.is_empty() {
                continue;
            }
            if let Err(error) = self.cache.record_operation_state(&keys, request.kind, state).await {
                tracing::error!(operation = %request.operation_id, account = %request.account_id, ?state, %error,
                    "recording an operation state failed");
            }
        }
    }

    /// A confirmed Mark read/unread sets the local read state (shown before the next synchronization reports it), and a
    /// message that was moved away or deleted (confirmed or pending) is no longer new.
    async fn apply_local_state(
        &self,
        request: &MessageOperationRequest,
        outcomes: &[MessageOperationOutcome],
    ) -> StorageResult<()> {
        use MessageOperationKind as K;
        match request.kind {
            K::MarkRead | K::MarkUnread => {
                let confirmed = keys_in(outcomes, &[OperationState::Confirmed]);
                if !confirmed.is_empty() {
                    self.cache.set_local_read(&confirmed, Some(request.kind == K::MarkRead)).await?;
                }
            }
            K::MoveToTrash | K::MoveToFolder | K::ReportSpam | K::Archive | K::DeletePermanently => {
                let handled = keys_in(outcomes, &[OperationState::Confirmed, OperationState::Pending]);
                if !handled.is_empty() {
                    self.cache.clear_new(&handled).await?;
                }
            }
            K::Flag | K::Unflag | K::RestoreFromTrash => {}
        }
        Ok(())
    }
}

/// Categories that guarantee the server did not perform the operation: it was refused before or instead of being
/// executed. Network, protocol and unknown errors can occur after the command reached the server.
fn failed_before_the_server_acted(category: ProviderErrorCategory) -> bool {
    use ProviderErrorCategory as C;
    match category {
        C::TlsFailure
        | C::AuthenticationFailed
        | C::PolicyBlocked
        | C::Throttled
        | C::NotFound
        | C::NotSupported
        | C::LimitExceeded
        | C::CredentialStoreUnavailable
        | C::Configuration => true,
        C::Unknown | C::Network | C::Protocol | C::Cancelled => false,
    }
}

/// Maps provider outcomes onto the requested keys; missing or unfinished outcomes are not trusted.
fn reconcile_outcomes(request: &MessageOperationRequest, result: MessageOperationResult) -> Vec<MessageOperationOutcome> {
    let requested: HashSet<&MessageKey> = request.messages.iter().collect();
    let mut reported = HashMap::new();
    for outcome in result.outcomes {
        if requested.contains(&outcome.key) {
            reported.insert(outcome.key.clone(), outcome);
        } else {
            tracing::warn!(operation = %request.operation_id, account = %request.account_id,
                "ignored an outcome for a message that was not part of the operation");
        }
    }
    let code = failure_codes::NO_OUTCOME_REPORTED;
    let mut reconcile = |key: &MessageKey| match reported.remove(key) {
        None => unknown_outcome(key, request.kind, code, "The server did not report an outcome."),
        // A permanent deletion was sent and its confirmation deferred (POP3 LOGIN-DELAY): the next synchronizations
        // resolve it, it is never retried.
        Some(o) if o.state == OperationState::Pending && request.kind != MessageOperationKind::DeletePermanently => {
            unknown_outcome(key, request.kind, code, "The outcome is not known yet.")
        }
        Some(outcome) => outcome,
    };
    request.messages.iter().map(&mut reconcile).collect()
}

fn outcome(key: &MessageKey, state: OperationState, code: &str, detail: &str) -> MessageOperationOutcome {
    MessageOperationOutcome { key: key.clone(), state, error_code: Some(code.to_owned()), detail: Some(detail.to_owned()) }
}

fn unknown_outcome(key: &MessageKey, kind: MessageOperationKind, code: &str, detail: &str) -> MessageOperationOutcome {
    let state = if kind.is_destructive() { OperationState::Ambiguous } else { OperationState::Failed };
    outcome(key, state, code, detail)
}

fn unknown_outcomes(request: &MessageOperationRequest, code: &str, detail: &str) -> Vec<MessageOperationOutcome> {
    request.messages.iter().map(|key| unknown_outcome(key, request.kind, code, detail)).collect()
}

fn keys_in(outcomes: &[MessageOperationOutcome], states: &[OperationState]) -> Vec<MessageKey> {
    outcomes.iter().filter(|o| states.contains(&o.state)).map(|o| o.key.clone()).collect()
}

fn reject(request: &MessageOperationRequest, code: &str, detail: &str) -> MessageOperationResult {
    tracing::info!(operation = %request.operation_id, account = %request.account_id, kind = ?request.kind, code,
        "operation rejected locally");
    let outcomes = request.messages.iter().map(|key| outcome(key, OperationState::Rejected, code, detail)).collect();
    MessageOperationResult { operation_id: request.operation_id, outcomes }
}
