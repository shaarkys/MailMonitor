use crate::{
    operations::{MessageOperationService, MessageOperations, failure_codes, rejection_codes},
    testing::*,
};
use mailmonitor_core::{
    accounts::{AccessMode, AccountId, AccountSettings},
    messages::MessageKey,
    providers::{
        MessageOperationKind as K, MessageOperationOutcome, MessageOperationResult, OperationState as S,
        ProviderCapabilities as C, ProviderError, ProviderErrorCategory as E,
    },
    storage::MailboxCache,
};
use std::sync::{Arc, atomic::Ordering::SeqCst};

struct Fixture {
    w: World,
    account: AccountSettings,
    provider: Arc<FakeMailProvider>,
    service: MessageOperationService,
}
impl Fixture {
    fn new() -> Self {
        let w = World::new(FactoryMode::PerAccount);
        let account = manage_account("Mock");
        w.set_accounts(std::slice::from_ref(&account));
        let provider = w.provider(account.id);
        provider.set_capabilities(
            C::MARK_READ_UNREAD
                | C::FLAG_UNFLAG
                | C::MOVE_TO_TRASH
                | C::RESTORE_FROM_TRASH
                | C::ARCHIVE
                | C::REPORT_SPAM
                | C::MOVE_TO_FOLDER,
        );
        let service = w.operations(w.cache.clone());
        for id in ["m1", "m2"] {
            w.cache.add_key(&key(account.id, id));
        }
        Self { w, account, provider, service }
    }
    fn key(&self, id: &str) -> MessageKey {
        key(self.account.id, id)
    }
    async fn execute(&self, kind: K, ids: &[&str]) -> MessageOperationResult {
        let keys: Vec<_> = ids.iter().map(|id| self.key(id)).collect();
        self.execute_keys(kind, &keys).await
    }
    async fn execute_keys(&self, kind: K, keys: &[MessageKey]) -> MessageOperationResult {
        self.service.execute(operation(kind, self.account.id, keys), &ct()).await.unwrap()
    }
    fn assert_rejected(&self, result: &MessageOperationResult, code: &str) {
        assert!(!result.outcomes.is_empty());
        for outcome in &result.outcomes {
            assert_eq!((outcome.state, outcome.error_code.as_deref()), (S::Rejected, Some(code)));
        }
        assert!(self.provider.execute_requests().is_empty());
        assert!(self.w.cache.operation_records().is_empty());
    }
}
fn states(result: &MessageOperationResult) -> Vec<S> {
    result.outcomes.iter().map(|o| o.state).collect()
}

#[tokio::test]
async fn confirmed_operation_records_pending_then_confirmed_without_removing_messages() {
    let f = Fixture::new();
    let result = f.execute(K::MoveToTrash, &["m1", "m2"]).await;
    assert!(result.all_confirmed());
    assert_eq!(f.w.cache.recorded_states(), [S::Pending, S::Confirmed]);
    assert!(f.w.cache.operation_records().iter().all(|r| r.kind == K::MoveToTrash));
    assert_eq!(f.w.cache.message_count(), 2);
    assert_eq!(f.provider.execute_requests().len(), 1);
    assert_eq!(f.w.registry.open_leases(), 0);
}

#[tokio::test]
async fn confirmed_read_state_changes_are_kept_as_the_local_read_state() {
    let f = Fixture::new();
    f.w.cache.mark_new(&[f.key("m1")]).await.unwrap();
    f.w.cache.set_local_read(&[f.key("m2")], Some(true)).await.unwrap();
    assert!(f.execute(K::MarkRead, &["m1"]).await.all_confirmed());
    assert!(f.execute(K::MarkUnread, &["m2"]).await.all_confirmed());
    let read = f.w.cache.local(&f.key("m1"));
    assert_eq!((read.local_read, read.is_new), (Some(true), false));
    assert_eq!(f.w.cache.local(&f.key("m2")).local_read, Some(false));
}

#[tokio::test]
async fn moving_a_message_away_clears_its_new_flag() {
    let f = Fixture::new();
    f.w.cache.mark_new(&[f.key("m1"), f.key("m2")]).await.unwrap();
    f.execute(K::MoveToTrash, &["m1"]).await;
    assert!(!f.w.cache.local(&f.key("m1")).is_new);
    assert!(f.w.cache.local(&f.key("m2")).is_new);
}

#[tokio::test]
async fn read_only_account_is_rejected_without_contacting_the_server() {
    let f = Fixture::new();
    f.w.set_accounts(&[with(&f.account, |a| a.access_mode = AccessMode::ReadOnly)]);
    for kind in K::ALL {
        f.assert_rejected(&f.execute(kind, &["m1"]).await, rejection_codes::READ_ONLY);
    }
    assert_eq!(f.w.cache.local(&f.key("m1")).local_read, None);
}

#[tokio::test]
async fn disabled_and_unknown_accounts_are_rejected() {
    let f = Fixture::new();
    f.w.set_accounts(&[with(&f.account, |a| a.is_enabled = false)]);
    f.assert_rejected(&f.execute(K::MarkRead, &["m1"]).await, rejection_codes::ACCOUNT_DISABLED);
    f.w.set_accounts(&[]);
    f.assert_rejected(&f.execute(K::MarkRead, &["m1"]).await, rejection_codes::ACCOUNT_NOT_FOUND);
}

#[tokio::test]
async fn cross_account_keys_reject_the_whole_request() {
    let f = Fixture::new();
    let foreign = key(AccountId::new_random(), "x1");
    let result = f.execute_keys(K::MarkRead, &[f.key("m1"), foreign]).await;
    f.assert_rejected(&result, rejection_codes::CROSS_ACCOUNT);
    assert_eq!(result.outcomes.len(), 2);
}

#[tokio::test]
async fn missing_capability_or_target_folder_is_rejected() {
    let f = Fixture::new();
    f.assert_rejected(&f.execute(K::DeletePermanently, &["m1"]).await, rejection_codes::CAPABILITY_MISSING);
    f.assert_rejected(&f.execute(K::MoveToFolder, &["m1"]).await, rejection_codes::TARGET_FOLDER_REQUIRED);
}

#[tokio::test]
async fn empty_request_has_no_outcomes() {
    let f = Fixture::new();
    let result = f.execute(K::MarkRead, &[]).await;
    assert!(result.outcomes.is_empty() && !result.all_confirmed());
    assert!(f.provider.execute_requests().is_empty());
}

#[tokio::test]
async fn unavailable_provider_is_rejected() {
    let f = Fixture::new();
    f.w.factory.is_failing.store(true, SeqCst);
    assert_eq!(states(&f.execute(K::MarkRead, &["m1"]).await), [S::Rejected]);
    assert!(f.w.cache.operation_records().is_empty());
}

#[tokio::test]
async fn network_failure_of_destructive_operation_is_ambiguous_and_not_retried() {
    let f = Fixture::new();
    f.provider.on_execute(|_| Err(failure(E::Network, "Connection lost.")));
    assert_eq!(states(&f.execute(K::Archive, &["m1", "m2"]).await), [S::Ambiguous; 2]);
    assert_eq!(f.provider.execute_requests().len(), 1);
    assert_eq!(f.w.cache.recorded_states().last(), Some(&S::Ambiguous));
    assert_eq!(f.w.cache.message_count(), 2);

    assert_eq!(states(&f.execute(K::MarkRead, &["m1"]).await), [S::Failed]);
}

#[tokio::test]
async fn refusal_of_destructive_operation_before_the_server_acted_is_failed() {
    for category in [
        E::AuthenticationFailed,
        E::TlsFailure,
        E::PolicyBlocked,
        E::Throttled,
        E::NotFound,
        E::NotSupported,
        E::LimitExceeded,
        E::CredentialStoreUnavailable,
        E::Configuration,
    ] {
        let f = Fixture::new();
        f.provider.on_execute(move |_| Err(failure(category, "Refused.")));
        let result = f.execute(K::MoveToTrash, &["m1"]).await;
        assert_eq!(states(&result), [S::Failed]);
        assert_eq!(result.outcomes[0].error_code, Some(format!("{category:?}")));
        assert_eq!(f.w.cache.recorded_states().last(), Some(&S::Failed));
    }
}

#[tokio::test]
async fn error_after_the_command_may_have_reached_the_server_of_destructive_operation_is_ambiguous() {
    for category in [E::Protocol, E::Unknown, E::Network] {
        let f = Fixture::new();
        f.provider.on_execute(move |_| Err(failure(category, "Connection dropped while reading the response.")));
        assert_eq!(states(&f.execute(K::MoveToTrash, &["m1"]).await), [S::Ambiguous]);
        assert_eq!(f.w.cache.recorded_states().last(), Some(&S::Ambiguous));
        assert_eq!(f.provider.execute_requests().len(), 1);
    }
}

#[tokio::test]
async fn cancellation_after_sending_of_destructive_operation_is_ambiguous() {
    let f = Fixture::new();
    f.provider.on_execute(|_| Err(ProviderError::cancelled()));
    assert_eq!(states(&f.execute(K::MoveToTrash, &["m1"]).await), [S::Ambiguous]);
    assert_eq!(states(&f.execute(K::Flag, &["m2"]).await), [S::Failed]);
}

#[tokio::test]
async fn dropping_the_call_does_not_lose_the_outcome() {
    let f = Fixture::new();
    f.provider.on_execute(|_| Err(failure(E::Network, "Connection lost.")));
    let cancel = ct();
    {
        let call = f.service.execute(operation(K::MoveToTrash, f.account.id, &[f.key("m1")]), &cancel);
        tokio::pin!(call);
        for _ in 0..200 {
            if f.w.cache.recorded_states().first() == Some(&S::Pending) {
                break;
            }
            tokio::select! { biased; _ = &mut call => break, _ = tokio::task::yield_now() => {} }
        }
    }
    until("the outcome", || f.w.cache.recorded_states().last() == Some(&S::Ambiguous)).await;
}

#[tokio::test]
async fn a_panicking_provider_is_ambiguous_for_destructive_and_failed_otherwise() {
    let f = Fixture::new();
    f.provider.on_execute(|_| panic!("provider bug (simulated)"));
    let destructive = f.execute(K::MoveToTrash, &["m1"]).await;
    assert_eq!(states(&destructive), [S::Ambiguous]);
    assert_eq!(destructive.outcomes[0].error_code.as_deref(), Some(failure_codes::UNEXPECTED));
    assert_eq!(states(&f.execute(K::MarkRead, &["m2"]).await), [S::Failed]);
}

#[tokio::test]
async fn per_message_outcomes_are_recorded_individually_and_missing_outcomes_are_not_trusted() {
    let f = Fixture::new();
    let (m1, unrelated) = (f.key("m1"), f.key("unrelated"));
    f.provider.on_execute(move |request| {
        let outcomes = vec![outcome(&m1, S::Confirmed), outcome(&unrelated, S::Confirmed)];
        Ok(MessageOperationResult { operation_id: request.operation_id, outcomes })
    });
    let result = f.execute(K::MoveToTrash, &["m1", "m2"]).await;
    assert_eq!(states(&result), [S::Confirmed, S::Ambiguous]);
    assert!(result.outcomes.iter().all(|o| o.key != f.key("unrelated")));
    let recorded = |state| -> Vec<Vec<MessageKey>> {
        f.w.cache.operation_records().into_iter().filter(|r| r.state == state).map(|r| r.keys).collect()
    };
    assert_eq!(recorded(S::Confirmed), [[f.key("m1")]]);
    assert_eq!(recorded(S::Ambiguous), [[f.key("m2")]]);
}

#[tokio::test]
async fn pending_outcome_of_a_non_deletion_is_not_trusted() {
    let f = Fixture::new();
    f.provider.on_execute(|request| {
        let deferred = |o: MessageOperationOutcome| MessageOperationOutcome { error_code: Some("Deferred".to_owned()), ..o };
        let mut result = outcomes(&request, S::Pending);
        result.outcomes = result.outcomes.into_iter().map(deferred).collect();
        Ok(result)
    });
    let destructive = f.execute(K::MoveToTrash, &["m1"]).await;
    assert_eq!(states(&destructive), [S::Ambiguous]);
    assert_eq!(destructive.outcomes[0].error_code.as_deref(), Some(failure_codes::NO_OUTCOME_REPORTED));
    assert_eq!(states(&f.execute(K::MarkRead, &["m2"]).await), [S::Failed]);
    assert_eq!(f.service.pending_verification_count(), 0);
}

#[tokio::test]
async fn duplicate_keys_are_sent_once() {
    let f = Fixture::new();
    f.execute(K::MarkRead, &["m1", "m1"]).await;
    let requests = f.provider.execute_requests();
    assert_eq!(requests.len(), 1);
    assert_eq!(requests[0].messages, [f.key("m1")]);
}
