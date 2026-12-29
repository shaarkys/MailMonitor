use super::{PendingOperationResolved, failure_codes};
use crate::{
    accounts::AccountService,
    error::ApplicationResult,
    internal::{lock, or_cancelled},
    sync::{SyncCompleted, SyncCompletedHandler, gate::MailboxResetHandler},
};
use mailmonitor_core::{
    accounts::{AccountId, MailProtocol},
    messages::MessageKey,
    providers::{MessageOperationKind, MessageOperationOutcome, OperationState},
    storage::{CachedMessage, MailboxCache, MessageQuery},
};
use std::{
    collections::{HashMap, HashSet},
    sync::{Arc, Mutex, Weak},
};
use tokio::sync::{Mutex as AsyncMutex, broadcast};
use tokio_util::{sync::CancellationToken, task::TaskTracker};

/// Successful cycles in which the message must still be present before the deletion is reported as failed. Two, because
/// the first one may have listed the mailbox before the deleting session's `QUIT` (cycles of one account never overlap).
pub(crate) const REQUIRED_OBSERVATIONS: u32 = 2;
/// Upper bound of tracked deletions per account; further ones stay Pending in the cache (adopted after a restart).
pub(crate) const MAX_TRACKED_PER_ACCOUNT: usize = 10_000;
/// Page size and page bound when pending deletions are adopted from the cache.
const ADOPTION_PAGE_SIZE: usize = 1000;
const MAX_ADOPTION_PAGES: usize = 100;
const NOT_DELETED_DETAIL: &str =
    "The message is still on the server after the deletion was sent: the server did not delete it. You can try again.";
const CONFIRMED_DETAIL: &str = "The message is no longer on the server.";

/// Resolves permanent deletions reported as Pending (POP3: the verifying login after `QUIT` is forbidden by
/// `LOGIN-DELAY`) from the account's next successful synchronizations, without another login:
/// - the message is gone from the cache: Confirmed;
/// - it is still cached after [`REQUIRED_OBSERVATIONS`] successful cycles: Failed with an explanation;
/// - its cached operation state changed in the meantime (the user retried, another operation): no longer tracked.
///
/// The pending state is persisted by the cache, so after a restart pending deletions of POP3 accounts are picked up again
/// on the account's first successful cycle. Destructive operations are never repeated here.
pub(crate) struct PendingDeletionVerifier {
    me: Weak<Self>,
    accounts: Arc<AccountService>,
    cache: Arc<dyn MailboxCache>,
    resolved: broadcast::Sender<PendingOperationResolved>,
    state: Mutex<State>,
    /// One verification at a time.
    serial: AsyncMutex<()>,
    tasks: TaskTracker,
    disposal: CancellationToken,
}

#[derive(Default)]
struct State {
    /// Observations per tracked deletion.
    tracked: HashMap<AccountId, HashMap<MessageKey, u32>>,
    adopted: HashSet<AccountId>,
}

impl PendingDeletionVerifier {
    pub fn new(
        accounts: Arc<AccountService>,
        cache: Arc<dyn MailboxCache>,
        resolved: broadcast::Sender<PendingOperationResolved>,
    ) -> Arc<Self> {
        let tasks = TaskTracker::new();
        tasks.close();
        Arc::new_cyclic(|me| Self {
            me: me.clone(),
            accounts,
            cache,
            resolved,
            state: Default::default(),
            serial: Default::default(),
            tasks,
            disposal: CancellationToken::new(),
        })
    }

    #[cfg(test)]
    pub fn tracked_count(&self) -> usize {
        lock(&self.state).tracked.values().map(HashMap::len).sum()
    }

    #[cfg(test)]
    pub async fn when_idle(&self) {
        self.tasks.wait().await;
    }

    pub fn dispose(&self) {
        self.disposal.cancel();
    }

    /// Starts (or restarts) the verification of deletions the provider reported as pending.
    pub fn track(&self, account_id: AccountId, keys: &[MessageKey]) {
        let mut state = lock(&self.state);
        let entries = state.tracked.entry(account_id).or_default();
        let mut dropped = 0;
        for key in keys {
            if entries.len() >= MAX_TRACKED_PER_ACCOUNT && !entries.contains_key(key) {
                dropped += 1;
            } else {
                // A new deletion attempt starts counting again.
                entries.insert(key.clone(), 0);
            }
        }
        if dropped > 0 {
            tracing::warn!(account = %account_id, dropped, "too many pending deletions to verify; the rest stays pending");
        }
    }

    async fn verify_account(&self, account_id: AccountId) {
        let _serial = self.serial.lock().await;
        // Only the reading part can be cancelled; the pending state stays in the cache then.
        let Ok(classified) = or_cancelled(&self.disposal, self.classify(account_id)).await else { return };
        let result = match classified {
            Ok(classified) => self.resolve(account_id, classified).await,
            Err(error) => Err(error),
        };
        if let Err(error) = result {
            // Nothing is counted for this cycle; the next successful cycle tries again.
            tracing::warn!(account = %account_id, %error, "verifying pending deletions failed");
        }
    }

    async fn classify(&self, account_id: AccountId) -> ApplicationResult<Classified> {
        self.adopt_from_cache(account_id).await?;
        let snapshot: Vec<(MessageKey, u32)> = lock(&self.state)
            .tracked
            .get(&account_id)
            .map(|entries| entries.iter().map(|(key, count)| (key.clone(), *count)).collect())
            .unwrap_or_default();
        let mut classified = Classified::default();
        for (key, observations) in snapshot {
            let group = match self.cache.get(&key).await? {
                None => &mut classified.confirmed,
                Some(cached) if !is_pending_deletion(&cached) => &mut classified.superseded,
                Some(_) if observations + 1 >= REQUIRED_OBSERVATIONS => &mut classified.failed,
                Some(_) => &mut classified.observed,
            };
            group.push(key);
        }
        Ok(classified)
    }

    /// Not cancellable: the outcomes are known and the cache must reflect them.
    async fn resolve(&self, account_id: AccountId, classified: Classified) -> ApplicationResult<()> {
        let Classified { confirmed, failed, superseded, observed } = classified;
        let kind = MessageOperationKind::DeletePermanently;
        if !confirmed.is_empty() {
            self.cache.record_operation_state(&confirmed, kind, OperationState::Confirmed).await?;
        }
        if !failed.is_empty() {
            self.cache.record_operation_state(&failed, kind, OperationState::Failed).await?;
        }
        {
            let mut state = lock(&self.state);
            if let Some(entries) = state.tracked.get_mut(&account_id) {
                for key in confirmed.iter().chain(&failed).chain(&superseded) {
                    entries.remove(key);
                }
                for key in &observed {
                    if let Some(count) = entries.get_mut(key) {
                        *count += 1;
                    }
                }
                if entries.is_empty() {
                    state.tracked.remove(&account_id);
                }
            }
        }
        if !(confirmed.is_empty() && failed.is_empty() && superseded.is_empty()) {
            tracing::info!(account = %account_id, confirmed = confirmed.len(), not_deleted = failed.len(),
                superseded = superseded.len(), "pending deletions resolved by synchronization");
        }
        for (keys, state, code, detail) in [
            (confirmed, OperationState::Confirmed, None, CONFIRMED_DETAIL),
            (failed, OperationState::Failed, Some(failure_codes::DELETION_NOT_APPLIED), NOT_DELETED_DETAIL),
        ] {
            for key in keys {
                let outcome =
                    MessageOperationOutcome { key, state, error_code: code.map(str::to_owned), detail: Some(detail.to_owned()) };
                let _ = self.resolved.send(PendingOperationResolved { account_id, outcome });
            }
        }
        Ok(())
    }

    /// Once per account and process: picks up POP3 deletions left Pending in the cache by an earlier run.
    async fn adopt_from_cache(&self, account_id: AccountId) -> ApplicationResult<()> {
        if lock(&self.state).adopted.contains(&account_id) {
            return Ok(());
        }
        let is_pop3 = self.accounts.get_accounts().await?.iter().any(|a| a.id == account_id && a.protocol == MailProtocol::Pop3);
        let mut found = vec![];
        for page in 0..if is_pop3 { MAX_ADOPTION_PAGES } else { 0 } {
            let query = MessageQuery {
                accounts: vec![account_id],
                offset: page * ADOPTION_PAGE_SIZE,
                limit: ADOPTION_PAGE_SIZE,
                ..Default::default()
            };
            let messages = self.cache.query(&query).await?;
            let count = messages.len();
            found.extend(
                messages
                    .into_iter()
                    .filter(|m| m.summary.key.account_id == account_id && is_pending_deletion(m))
                    .map(|m| m.summary.key),
            );
            if count < ADOPTION_PAGE_SIZE {
                break;
            }
        }

        let mut state = lock(&self.state);
        if state.adopted.insert(account_id) && !found.is_empty() {
            let entries = state.tracked.entry(account_id).or_default();
            for key in found {
                // Deletions tracked in this process keep their count.
                if entries.len() < MAX_TRACKED_PER_ACCOUNT {
                    entries.entry(key).or_insert(0);
                }
            }
            tracing::info!(account = %account_id, tracked = entries.len(),
                "pending deletions of an earlier run are verified by the next synchronizations");
        }
        Ok(())
    }
}

#[derive(Default)]
struct Classified {
    confirmed: Vec<MessageKey>,
    failed: Vec<MessageKey>,
    superseded: Vec<MessageKey>,
    observed: Vec<MessageKey>,
}

fn is_pending_deletion(message: &CachedMessage) -> bool {
    message.local.last_operation_state == Some(OperationState::Pending)
        && message.local.last_operation_kind == Some(MessageOperationKind::DeletePermanently)
}

impl SyncCompletedHandler for PendingDeletionVerifier {
    fn on_sync_completed(&self, event: &Arc<SyncCompleted>) {
        if !event.success || self.disposal.is_cancelled() {
            return;
        }
        if let Some(me) = self.me.upgrade() {
            let account_id = event.account_id;
            self.tasks.spawn(async move { me.verify_account(account_id).await });
        }
    }
}

impl MailboxResetHandler for PendingDeletionVerifier {
    /// The deletions belong to another mailbox: their absence from the new one says nothing about the old server.
    fn on_mailbox_reset(&self, account_id: AccountId) {
        lock(&self.state).tracked.remove(&account_id);
    }
}
