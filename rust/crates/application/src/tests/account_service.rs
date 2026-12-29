use crate::{
    accounts::{AccountCleanupStep, AccountValidationError as V},
    error::{ApplicationError, ApplicationResult},
    internal::lock,
    testing::*,
};
use async_trait::async_trait;
use mailmonitor_core::{
    accounts::{AccountId, AccountSettings},
    authentication::{AccessToken, AccessTokenProvider, OAuthSignInRequest, OAuthSignInResult, TokenError, TokenFailureKind},
    configuration::ConfigurationError,
};
use std::sync::{Arc, Mutex, atomic::Ordering::SeqCst};
use tokio_util::sync::CancellationToken;

fn world() -> World {
    World::new(FactoryMode::PerAccount)
}
fn codes<T: std::fmt::Debug>(result: ApplicationResult<T>) -> Vec<V> {
    match result.unwrap_err() {
        ApplicationError::Validation(failure) => failure.codes,
        other => panic!("{other:?}"),
    }
}
async fn add(world: &World, account: AccountSettings) -> AccountSettings {
    world.accounts.add(account, &ct()).await.unwrap()
}
async fn set_password(world: &World, account: AccountId, password: &str) -> AccountSettings {
    world.accounts.set_password(account, password.as_bytes(), &ct()).await.unwrap()
}

#[tokio::test]
async fn add_assigns_id_and_sort_order_at_the_end_and_raises_accounts_changed() {
    let w = world();
    let changed = Recorder::new(w.accounts.subscribe_accounts_changed());
    let first = add(&w, with(&mock_account("First"), |a| a.id = AccountId::default())).await;
    let second = add(&w, with(&mock_account("Second"), |a| a.sort_order = 42)).await;

    assert!(!first.id.is_empty());
    assert_eq!((first.sort_order, second.sort_order), (0, 1));
    assert_eq!(changed.count(), 2);
    let names: Vec<_> = w.accounts.get_accounts().await.unwrap().into_iter().map(|a| a.display_name).collect();
    assert_eq!(names, ["First", "Second"]);
}

#[tokio::test]
async fn add_invalid_account_is_rejected_and_not_saved() {
    let w = world();
    assert_eq!(codes(w.accounts.add(mock_account(" "), &ct()).await), [V::DisplayNameRequired]);
    assert_eq!(w.store.save_count.load(SeqCst), 0);
}

#[tokio::test]
async fn add_duplicate_id_is_rejected() {
    let w = world();
    let account = add(&w, mock_account("a")).await;
    assert_eq!(codes(w.accounts.add(account, &ct()).await), [V::DuplicateAccountId]);
}

#[tokio::test]
async fn concurrent_adds_are_serialized_so_no_change_is_lost() {
    let w = world();
    let adds: Vec<_> = (0..20)
        .map(|i| {
            let accounts = w.accounts.clone();
            tokio::spawn(async move { accounts.add(mock_account(&format!("A{i}")), &ct()).await.unwrap() })
        })
        .collect();
    for task in adds {
        task.await.unwrap();
    }
    let orders: Vec<_> = w.accounts.get_accounts().await.unwrap().iter().map(|a| a.sort_order).collect();
    assert_eq!(orders, (0..20).collect::<Vec<_>>());
}

#[tokio::test]
async fn unknown_accounts_are_reported() {
    let w = world();
    let unknown = mock_account("a");
    for result in [w.accounts.update(unknown.clone(), &ct()).await.map(drop), w.accounts.remove(unknown.id, &ct()).await] {
        assert!(matches!(result, Err(ApplicationError::AccountNotFound(id)) if id == unknown.id));
    }
}

#[tokio::test]
async fn update_keeps_stored_password_reference_even_if_caller_omits_it() {
    let w = world();
    let account = add(&w, imap_account("a")).await;
    let with_password = set_password(&w, account.id, "secret").await;
    let updated = w.accounts.update(with(&account, |a| a.display_name = "Renamed".to_owned()), &ct()).await.unwrap();
    assert!(with_password.authentication.password_reference.is_some());
    assert_eq!(updated.authentication.password_reference, with_password.authentication.password_reference);
    assert_eq!(w.secrets.count(), 1);
}

#[tokio::test]
async fn set_password_creates_secret_and_links_reference_then_updates_in_place() {
    let w = world();
    let account = add(&w, imap_account("a")).await;
    let reference = set_password(&w, account.id, "one").await.authentication.password_reference.unwrap();
    let second = set_password(&w, account.id, "two").await;
    assert_eq!(second.authentication.password_reference.as_ref(), Some(&reference));
    assert_eq!(w.secrets.text(&reference).as_deref(), Some("two"));
    assert_eq!(w.secrets.count(), 1);
    assert_eq!(w.store.only_account().authentication.password_reference, Some(reference));
}

#[tokio::test]
async fn set_password_is_rejected_when_empty_or_not_applicable() {
    let w = world();
    let (mock, imap) = (add(&w, mock_account("a")).await, add(&w, imap_account("b")).await);
    assert_eq!(codes(w.accounts.set_password(mock.id, b"x", &ct()).await), [V::PasswordNotApplicable]);
    assert_eq!(codes(w.accounts.set_password(imap.id, b"", &ct()).await), [V::PasswordEmpty]);
    assert_eq!(w.secrets.count(), 0);
}

#[tokio::test]
async fn remove_deletes_secret_cache_and_provider_and_saves_configuration() {
    let w = world();
    let account = add(&w, imap_account("a")).await;
    let account = set_password(&w, account.id, "secret").await;
    drop(w.registry.acquire_provider(&account).unwrap());
    w.accounts.remove(account.id, &ct()).await.unwrap();

    assert_eq!(w.secrets.count(), 0);
    assert!(w.cache.deleted_accounts().contains(&account.id));
    assert!(w.provider(account.id).is_disconnected());
    assert!(w.store.current().accounts.is_empty());
}

#[tokio::test]
async fn remove_when_secret_deletion_fails_completes_other_steps_and_reports() {
    let w = world();
    let account = add(&w, imap_account("a")).await;
    let account = set_password(&w, account.id, "secret").await;
    drop(w.registry.acquire_provider(&account).unwrap());
    w.secrets.fail_deletes.store(true, SeqCst);
    let changed = Recorder::new(w.accounts.subscribe_accounts_changed());

    let error = w.accounts.remove(account.id, &ct()).await.unwrap_err();
    let ApplicationError::Cleanup(error) = error else { panic!("{error:?}") };
    assert_eq!(error.account_id, account.id);
    assert_eq!(error.steps, [AccountCleanupStep::DeleteStoredPassword]);
    assert!(error.to_string().to_lowercase().contains("password"));
    assert!(w.cache.deleted_accounts().contains(&account.id));
    assert!(w.provider(account.id).is_disconnected());
    assert!(w.store.current().accounts.is_empty());
    assert_eq!(changed.count(), 1);
}

#[derive(Default)]
struct FakeTokens {
    signed_out: Mutex<Vec<AccountId>>,
    is_offline: bool,
}
#[async_trait]
impl AccessTokenProvider for FakeTokens {
    async fn get_token_silent(&self, _: &AccountSettings, _: &CancellationToken) -> Result<AccessToken, TokenError> {
        unreachable!()
    }
    async fn sign_in_interactive(&self, _: &OAuthSignInRequest, _: &CancellationToken) -> Result<OAuthSignInResult, TokenError> {
        unreachable!()
    }
    async fn sign_out(&self, account: &AccountSettings, _: &CancellationToken) -> Result<(), TokenError> {
        lock(&self.signed_out).push(account.id);
        if self.is_offline { Err(TokenError::new(TokenFailureKind::Network, "offline")) } else { Ok(()) }
    }
}

#[tokio::test]
async fn remove_oauth_account_signs_out_and_reports_a_failure() {
    for is_offline in [false, true] {
        let tokens = Arc::new(FakeTokens { is_offline, ..Default::default() });
        let w = World::with_tokens(FactoryMode::PerAccount, Some(tokens.clone()));
        let account = add(&w, graph_account("a")).await;
        let result = w.accounts.remove(account.id, &ct()).await;
        assert_eq!(*lock(&tokens.signed_out), [account.id]);
        match result {
            Ok(()) => assert!(!is_offline),
            Err(ApplicationError::Cleanup(e)) => {
                assert!(is_offline);
                assert_eq!(e.steps, [AccountCleanupStep::SignOut]);
            }
            Err(other) => panic!("{other:?}"),
        }
        assert!(w.store.current().accounts.is_empty());
    }
}

#[tokio::test]
async fn remove_oauth_account_without_token_provider_succeeds() {
    let w = world();
    let account = add(&w, graph_account("a")).await;
    w.accounts.remove(account.id, &ct()).await.unwrap();
    assert!(w.store.current().accounts.is_empty());
}

#[tokio::test]
async fn duplicate_strips_credentials_and_is_placed_directly_after_original() {
    let w = world();
    let first = add(&w, imap_account("First")).await;
    let graph = add(&w, graph_account("Graph")).await;
    let last = add(&w, mock_account("Last")).await;
    let first = set_password(&w, first.id, "secret").await;

    let imap_copy = w.accounts.duplicate(first.id, &ct()).await.unwrap();
    let graph_copy = w.accounts.duplicate(graph.id, &ct()).await.unwrap();

    assert_ne!(imap_copy.id, first.id);
    assert_eq!(imap_copy.display_name, "First (copy)");
    assert_eq!(imap_copy.authentication.password_reference, None);
    assert_eq!(imap_copy.server, first.server);
    let oauth = graph_copy.authentication.oauth.unwrap();
    assert_eq!((oauth.provider_account_id, oauth.registration_id.as_str()), (None, "microsoft"));
    assert_eq!(w.secrets.count(), 1);
    let order: Vec<_> = w.accounts.get_accounts().await.unwrap().iter().map(|a| a.id).collect();
    assert_eq!(order, [first.id, imap_copy.id, graph.id, graph_copy.id, last.id]);
}

#[tokio::test]
async fn set_enabled_persists_and_raises_event_only_on_change() {
    let w = world();
    let account = add(&w, mock_account("a")).await;
    let changed = Recorder::new(w.accounts.subscribe_accounts_changed());
    for _ in 0..2 {
        w.accounts.set_enabled(account.id, false, &ct()).await.unwrap();
    }
    assert!(!w.store.only_account().is_enabled);
    assert_eq!(changed.count(), 1);
}

#[tokio::test]
async fn update_switching_away_from_password_deletes_the_orphaned_secret() {
    let w = world();
    let account = add(&w, imap_account("a")).await;
    let account = set_password(&w, account.id, "secret").await;
    let updated = w.accounts.update(with(&account, |a| a.authentication = oauth(None)), &ct()).await.unwrap();
    assert_eq!(updated.authentication.password_reference, None);
    assert_eq!(w.secrets.count(), 0);
}

#[tokio::test]
async fn get_accounts_propagates_unsupported_configuration_version() {
    let w = world();
    w.store.is_newer_version.store(true, SeqCst);
    assert!(matches!(
        w.accounts.get_accounts().await,
        Err(ApplicationError::Configuration(ConfigurationError::UnsupportedVersion { found: 9, .. }))
    ));
}
