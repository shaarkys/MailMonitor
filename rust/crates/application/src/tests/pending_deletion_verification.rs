//! Permanent deletions a provider reported as Pending (POP3 LOGIN-DELAY) are verified by the next successful cycles.
use crate::{
    operations::{MessageOperationService, MessageOperations, PendingOperationResolved, failure_codes},
    sync::SyncCompleted,
    testing::*,
};
use mailmonitor_core::{
    accounts::{AccessMode, AccountId, AccountSettings, MailProtocol},
    messages::MessageKey,
    providers::{
        MessageOperationKind as K, MessageOperationResult, OperationState as S, ProviderCapabilities as C, SyncResult,
        SyncResultKind,
    },
    storage::MailboxCache,
};
use std::sync::{Arc, atomic::Ordering::SeqCst};

struct Fixture {
    w: World,
    account: AccountSettings,
    provider: Arc<FakeMailProvider>,
    service: Option<MessageOperationService>,
    resolved: Recorder<PendingOperationResolved>,
}
impl Fixture {
    fn new() -> Self {
        let w = World::new(FactoryMode::PerAccount);
        let account = with(&imap_account("POP3"), |a| {
            a.protocol = MailProtocol::Pop3;
            a.access_mode = AccessMode::Manage;
        });
        w.set_accounts(std::slice::from_ref(&account));
        let provider = w.provider(account.id);
        provider.set_capabilities(C::PERMANENT_DELETE);
        provider.on_execute(|request| {
            let mut result = outcomes(&request, S::Pending);
            for outcome in &mut result.outcomes {
                outcome.error_code = Some("VerificationDeferred".to_owned());
            }
            Ok(result)
        });
        for id in ["m1", "m2"] {
            w.cache.add_key(&key(account.id, id));
        }
        let service = w.operations(w.cache.clone());
        let resolved = Recorder::new(service.subscribe_pending_operation_resolved());
        Self { w, account, provider, service: Some(service), resolved }
    }
    fn service(&self) -> &MessageOperationService {
        self.service.as_ref().unwrap()
    }
    /// The previous process ended; a new one starts with the same cache.
    fn restart(&mut self) {
        self.service = None;
        let service = self.w.operations(self.w.cache.clone());
        self.resolved = Recorder::new(service.subscribe_pending_operation_resolved());
        self.service = Some(service);
    }
    fn key(&self, id: &str) -> MessageKey {
        key(self.account.id, id)
    }
    async fn delete(&self, id: &str) -> MessageOperationResult {
        let request = operation(K::DeletePermanently, self.account.id, &[self.key(id)]);
        self.service().execute(request, &ct()).await.unwrap()
    }
    async fn cycle_of(&self, account_id: AccountId, success: bool) {
        self.w.events.raise_completed(completed(account_id, success));
        self.service().when_pending_verification_idle().await;
    }
    async fn cycle(&self) {
        self.cycle_of(self.account.id, true).await;
    }
    /// A complete listing of the inbox containing only these messages.
    async fn listing(&self, ids: &[&str]) {
        let result = SyncResult {
            complete_id_set: Some(ids.iter().map(|id| id.to_string()).collect()),
            ..SyncResult::new(SyncResultKind::CompleteSnapshot)
        };
        self.w.cache.apply_sync_result(self.account.id, "inbox", result).await.unwrap();
    }
    async fn record(&self, key: &MessageKey, kind: K, state: S) {
        self.w.cache.record_operation_state(std::slice::from_ref(key), kind, state).await.unwrap();
    }
    fn tracked(&self) -> usize {
        self.service().pending_verification_count()
    }
    fn single_resolved(&self) -> (MessageKey, S) {
        let resolved = self.resolved.all();
        assert_eq!(resolved.len(), 1);
        (resolved[0].outcome.key.clone(), resolved[0].outcome.state)
    }
}
fn completed(account_id: AccountId, success: bool) -> SyncCompleted {
    SyncCompleted {
        account_id,
        success,
        newly_discovered: vec![],
        discovered_by_initial_sync: vec![],
        was_initial_sync: false,
        is_listing_after_reset: false,
        error: None,
    }
}

#[tokio::test]
async fn pending_deletion_stays_pending_and_is_tracked() {
    let f = Fixture::new();
    let result = f.delete("m1").await;
    assert_eq!(result.outcomes.len(), 1);
    assert_eq!(result.outcomes[0].state, S::Pending);
    assert_eq!(result.outcomes[0].error_code.as_deref(), Some("VerificationDeferred"));
    assert_eq!(f.w.cache.recorded_states(), [S::Pending, S::Pending]);
    assert_eq!(f.w.cache.local(&f.key("m1")).last_operation_state, Some(S::Pending));
    assert_eq!(f.tracked(), 1);
    assert_eq!(f.provider.execute_requests().len(), 1);
}

#[tokio::test]
async fn message_gone_after_the_next_sync_is_confirmed() {
    let f = Fixture::new();
    f.delete("m1").await;
    f.listing(&["m2"]).await;
    f.cycle().await;

    let record = f.w.cache.operation_records().last().unwrap().clone();
    assert_eq!((record.state, record.kind, record.keys), (S::Confirmed, K::DeletePermanently, vec![f.key("m1")]));
    assert_eq!(f.single_resolved(), (f.key("m1"), S::Confirmed));
    assert_eq!(f.resolved.last().account_id, f.account.id);
    assert_eq!(f.tracked(), 0);

    // Resolved deletions are not looked at again, and nothing is ever sent to the server again.
    f.cycle().await;
    assert_eq!(f.resolved.count(), 1);
    assert_eq!(f.provider.execute_requests().len(), 1);
}

#[tokio::test]
async fn message_still_present_after_two_successful_syncs_is_failed_with_explanation() {
    let f = Fixture::new();
    f.delete("m1").await;
    // The first cycle may have listed the mailbox before the deleting session's QUIT: not conclusive.
    f.cycle().await;
    assert_eq!((f.resolved.count(), f.tracked()), (0, 1));
    assert!(!f.w.cache.recorded_states().contains(&S::Failed));

    f.cycle().await;
    assert_eq!(f.single_resolved(), (f.key("m1"), S::Failed));
    let outcome = f.resolved.last().outcome;
    assert_eq!(outcome.error_code.as_deref(), Some(failure_codes::DELETION_NOT_APPLIED));
    assert!(outcome.detail.unwrap().contains("still on the server"));
    assert_eq!(f.w.cache.local(&f.key("m1")).last_operation_state, Some(S::Failed));
    assert_eq!(f.tracked(), 0);
    assert_eq!(f.provider.execute_requests().len(), 1);
}

#[tokio::test]
async fn failed_cycles_and_other_accounts_do_not_count() {
    let f = Fixture::new();
    f.delete("m1").await;
    for _ in 0..5 {
        f.cycle_of(f.account.id, false).await;
        f.cycle_of(AccountId::new_random(), true).await;
    }
    assert_eq!((f.resolved.count(), f.tracked()), (0, 1));
    assert_eq!(f.w.cache.local(&f.key("m1")).last_operation_state, Some(S::Pending));
}

#[tokio::test]
async fn later_operation_on_the_message_supersedes_the_verification() {
    let f = Fixture::new();
    f.delete("m1").await;
    f.record(&f.key("m1"), K::DeletePermanently, S::Ambiguous).await;
    let records = f.w.cache.operation_records().len();
    f.cycle().await;
    f.cycle().await;
    assert_eq!((f.resolved.count(), f.tracked()), (0, 0));
    assert_eq!(f.w.cache.operation_records().len(), records);
}

#[tokio::test]
async fn repeated_deletion_restarts_the_count() {
    let f = Fixture::new();
    for _ in 0..2 {
        f.delete("m1").await;
        f.cycle().await;
        assert_eq!(f.resolved.count(), 0);
    }
    f.cycle().await;
    assert_eq!(f.single_resolved().1, S::Failed);
}

#[tokio::test]
async fn pending_state_left_in_the_cache_is_adopted_after_restart_for_pop3_accounts() {
    let mut f = Fixture::new();
    f.record(&f.key("m1"), K::DeletePermanently, S::Pending).await;
    f.record(&f.key("m2"), K::MoveToTrash, S::Pending).await;
    f.restart();
    f.cycle().await;
    assert_eq!(f.tracked(), 1);
    f.cycle().await;
    assert_eq!(f.single_resolved(), (f.key("m1"), S::Failed));
    assert_eq!(f.w.cache.local(&f.key("m2")).last_operation_state, Some(S::Pending));
}

#[tokio::test]
async fn adopted_pending_deletion_of_a_message_that_is_gone_is_confirmed() {
    let mut f = Fixture::new();
    f.record(&f.key("m1"), K::DeletePermanently, S::Pending).await;
    f.restart();
    // The adopting cycle sees it still cached; the next listing no longer contains it.
    f.cycle().await;
    f.listing(&["m2"]).await;
    f.cycle().await;
    assert_eq!(f.single_resolved().1, S::Confirmed);
}

#[tokio::test]
async fn pending_state_of_non_pop3_accounts_is_not_adopted() {
    let mut f = Fixture::new();
    let imap = with(&imap_account("IMAP"), |a| a.access_mode = AccessMode::Manage);
    f.w.set_accounts(&[f.account.clone(), imap.clone()]);
    let message = key(imap.id, "i1");
    f.w.cache.add_key(&message);
    f.record(&message, K::DeletePermanently, S::Pending).await;
    f.restart();
    f.cycle_of(imap.id, true).await;
    f.cycle_of(imap.id, true).await;
    assert_eq!((f.resolved.count(), f.tracked()), (0, 0));
}

#[tokio::test]
async fn cache_failure_during_verification_is_not_counted_and_retried_on_the_next_cycle() {
    let f = Fixture::new();
    f.delete("m1").await;
    f.w.cache.failing_gets.store(1, SeqCst);
    f.cycle().await;
    assert_eq!(f.w.cache.failing_gets.load(SeqCst), 0);
    assert_eq!(f.tracked(), 1);
    f.cycle().await;
    assert_eq!(f.resolved.count(), 0);
    f.cycle().await;
    assert_eq!(f.single_resolved().1, S::Failed);
    assert_eq!(f.w.cache.recorded_states().iter().filter(|s| **s == S::Failed).count(), 1);
}

#[tokio::test]
async fn several_deletions_are_resolved_by_one_cycle() {
    let f = Fixture::new();
    f.delete("m1").await;
    f.delete("m2").await;
    f.listing(&[]).await;
    f.cycle().await;
    assert_eq!((f.resolved.count(), f.tracked()), (2, 0));
}

#[tokio::test]
async fn after_the_service_is_dropped_cycles_are_ignored() {
    let mut f = Fixture::new();
    f.delete("m1").await;
    f.service = None;
    f.listing(&["m2"]).await;
    f.w.events.raise_completed(completed(f.account.id, true));
    settle().await;
    assert_eq!(f.resolved.count(), 0);
    assert!(!f.w.cache.recorded_states().contains(&S::Confirmed));
}
