use crate::{providers::MailProviderRegistry, testing::*};
use mailmonitor_core::{
    accounts::{AccountId, AccountSettings, MailProtocol},
    providers::{MailProvider, ProviderErrorCategory},
};
use std::sync::Arc;

fn registry() -> (Arc<FakeProviderFactory>, Arc<MailProviderRegistry>) {
    let factory = FakeProviderFactory::new(FactoryMode::AlwaysNew, &[MailProtocol::Mock]);
    (factory.clone(), Arc::new(MailProviderRegistry::new(vec![factory])))
}
/// Identity of the instance handed out for these settings.
fn use_provider(registry: &MailProviderRegistry, account: &AccountSettings) -> usize {
    let lease = registry.acquire_provider(account).unwrap();
    address(lease.provider())
}
fn address(provider: &dyn MailProvider) -> usize {
    std::ptr::from_ref(provider).cast::<()>() as usize
}
fn other_server(account: &AccountSettings) -> AccountSettings {
    with(account, |a| a.preset_id = Some("other-server".to_owned()))
}

#[tokio::test]
async fn acquire_provider_caches_one_instance_per_account() {
    let (factory, registry) = registry();
    let (a, b) = (mock_account("a"), mock_account("b"));
    let first = use_provider(&registry, &a);
    assert_eq!(use_provider(&registry, &with(&a, |a| a.display_name = "Renamed".to_owned())), first);
    assert_ne!(use_provider(&registry, &b), first);
    assert_eq!(factory.created().len(), 2);
}

#[tokio::test]
async fn acquire_provider_with_different_connection_settings_replaces_the_outdated_instance() {
    let (factory, registry) = registry();
    let account = mock_account("a");
    let original = use_provider(&registry, &account);
    let changed = with(&other_server(&account), |a| a.poll_interval = minutes(9));
    let replacement = use_provider(&registry, &changed);
    assert_ne!(original, replacement);
    assert_eq!(use_provider(&registry, &with(&changed, |a| a.display_name = "Cosmetic".to_owned())), replacement);
    assert_eq!(factory.created().len(), 2);
    until("outdated provider disconnected", || factory.created()[0].1.is_disconnected()).await;
}

#[tokio::test]
async fn acquire_provider_after_changes_without_effect_on_the_connection_keeps_the_instance() {
    let (factory, registry) = registry();
    let account = mock_account("a");
    let first = use_provider(&registry, &account);
    let changed = with(&account, |a| {
        a.monitor_all_folders = true;
        a.all_folders.include_junk = true;
        a.excluded_folders = vec!["Trash".to_owned()];
        a.monitored_folders = vec!["a".to_owned()];
        a.rule_ids = vec![uuid::Uuid::new_v4()];
        a.view.group_by_folder = true;
    });
    assert_eq!(use_provider(&registry, &changed), first);
    assert_eq!(factory.created().len(), 1);
}

#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn acquire_provider_is_thread_safe() {
    let (factory, registry) = registry();
    let account = mock_account("a");
    let tasks: Vec<_> = (0..32)
        .map(|_| {
            let (registry, account) = (registry.clone(), account.clone());
            tokio::spawn(async move { use_provider(&registry, &account) })
        })
        .collect();
    let mut providers = std::collections::HashSet::new();
    for task in tasks {
        providers.insert(task.await.unwrap());
    }
    assert_eq!((providers.len(), factory.created().len()), (1, 1));
}

#[tokio::test]
async fn acquire_provider_uses_the_factory_supporting_the_protocol() {
    let imap = FakeProviderFactory::new(FactoryMode::AlwaysNew, &[MailProtocol::Imap]);
    let mock = FakeProviderFactory::new(FactoryMode::AlwaysNew, &[MailProtocol::Mock]);
    let registry = MailProviderRegistry::new(vec![imap.clone(), mock.clone()]);
    use_provider(&registry, &mock_account("a"));
    assert_eq!((imap.created().len(), mock.created().len()), (0, 1));
}

#[tokio::test]
async fn acquire_provider_without_factory_is_a_configuration_error() {
    let error = registry().1.acquire_provider(&imap_account("a")).err().unwrap();
    assert_eq!(error.category, ProviderErrorCategory::Configuration);
}

#[tokio::test]
async fn release_disconnects_and_forgets_the_provider() {
    let (factory, registry) = registry();
    let account = mock_account("a");
    let _first = use_provider(&registry, &account);
    registry.release(account.id).await;
    assert!(factory.created()[0].1.is_disconnected());
    use_provider(&registry, &account);
    assert_eq!(factory.created().len(), 2);
    registry.release(AccountId::new_random()).await;
}

#[tokio::test]
async fn dispose_disconnects_all_providers_and_rejects_further_use() {
    let (factory, registry) = registry();
    use_provider(&registry, &mock_account("a"));
    use_provider(&registry, &mock_account("b"));
    registry.dispose().await;
    assert!(factory.created().iter().all(|(_, p)| p.is_disconnected()));
    assert!(registry.acquire_provider(&mock_account("c")).is_err());
}

#[tokio::test]
async fn replacement_while_leased_disconnects_the_outdated_instance_only_after_the_last_lease() {
    let (factory, registry) = registry();
    let account = mock_account("a");
    let cycle = registry.acquire_provider(&account).unwrap();
    let preview = registry.acquire_provider(&account).unwrap();
    // A caller with different connection settings (e.g. a stale UI snapshot) gets its own instance.
    assert_ne!(use_provider(&registry, &other_server(&account)), address(cycle.provider()));

    let original = factory.created()[0].1.clone();
    settle().await;
    assert!(!original.is_disconnected());
    drop(cycle);
    settle().await;
    assert!(!original.is_disconnected());
    drop(preview);
    until("outdated provider disconnected after its last lease", || original.is_disconnected()).await;
}

#[tokio::test]
async fn release_and_dispose_while_leased_are_deferred() {
    for dispose in [false, true] {
        let (factory, registry) = registry();
        let account = mock_account("a");
        let lease = registry.acquire_provider(&account).unwrap();
        let leased = factory.created()[0].1.clone();
        if dispose {
            registry.dispose().await;
        } else {
            registry.release(account.id).await;
            assert_ne!(use_provider(&registry, &account), address(lease.provider()));
        }
        settle().await;
        assert!(!leased.is_disconnected());
        drop(lease);
        until("provider disconnected after its lease", || leased.is_disconnected()).await;
        assert_eq!(leased.disconnects.load(std::sync::atomic::Ordering::SeqCst), 1);
    }
}
