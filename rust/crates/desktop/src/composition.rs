//! Creates the services of the application.

use crate::{
    app::Services,
    config_updater::ConfigurationUpdater,
    demo,
    notification_service::{LocalizedNotificationTextFormatter, NewMailNotificationService},
    oauth_store::OAuthRegistrationStore,
    strings::tr,
    update_monitor::UpdateMonitor,
};
use mailmonitor_agents::DotAdapter;
use mailmonitor_application::{
    accounts::AccountService,
    agents::{AgentHandoffDependencies, AgentHandoffService},
    configuration::ConfigurationWriteGate,
    notifications::{NotificationCoordinator, NotificationDependencies, system_local_time},
    operations::MessageOperationService,
    providers::MailProviderRegistry,
    rules::{RuleProcessingDependencies, RuleProcessingService},
    sync::{AccountSyncGate, SyncCoordinator, SyncEvents},
};
use mailmonitor_auth::{AuthDependencies, AuthOptions, BrowserFlowOptions};
use mailmonitor_core::{
    agents::{HandoffReader, HandoffTargetAdapter},
    clock::{Clock, SystemClock},
    configuration::ConfigurationStore,
    platform::ExternalLauncher,
    rules::evaluator::RuleEvaluator,
    secrets::SecretStore,
    storage::MailboxCache,
};
use mailmonitor_infrastructure::{
    Infrastructure,
    http::HttpsTransport,
    paths::AppPaths,
    pictures::HttpRemotePictureLoader,
    updates::{GitHubUpdateChecker, UpdateCheckOptions},
};
use mailmonitor_platform::{
    auto_start, external_launcher::SystemLauncher, oauth_browser::OAuthBrowserLauncher, product,
    program_runner::SystemProgramRunner,
};
use mailmonitor_providers::{MockProviderFactory, NetworkProviderFactory, ProviderOptions};
use mailmonitor_security::{
    SafeMessageReader,
    secrets::{OsSecretStore, SecretStoreOptions},
};
use std::sync::Arc;

type Error = Box<dyn std::error::Error + Send + Sync>;

/// The configuration has been read and the language set: the texts of the sign-in page are fixed here. `demo` adds the demo
/// agent, which sends nothing.
pub fn create_services(infrastructure: Infrastructure, demo: bool) -> Result<Services, Error> {
    let clock: Arc<dyn Clock> = Arc::new(SystemClock);
    let store: Arc<dyn ConfigurationStore> = infrastructure.configuration.clone();
    let cache: Arc<dyn MailboxCache> = infrastructure.cache.clone();
    let secrets: Arc<dyn SecretStore> =
        Arc::new(OsSecretStore::new(SecretStoreOptions::new(infrastructure.paths.secrets_directory()), clock.clone())?);
    let write_gate = Arc::new(ConfigurationWriteGate::new());
    let sync_gate = Arc::new(AccountSyncGate::new());
    let configuration = Arc::new(ConfigurationUpdater::new(store.clone(), write_gate.clone()));

    let launcher: Arc<dyn ExternalLauncher> = Arc::new(SystemLauncher::default());
    let browser = BrowserFlowOptions {
        callback_page_title: tr("OAuth_CallbackPage_Title").into(),
        callback_page_message: tr("OAuth_CallbackPage_Message").into(),
        ..Default::default()
    };
    let auth = mailmonitor_auth::compose(AuthDependencies {
        registry: infrastructure.oauth.clone(),
        secrets: secrets.clone(),
        launcher: Arc::new(OAuthBrowserLauncher::new(infrastructure.oauth.clone(), launcher.clone())),
        clock: clock.clone(),
        options: AuthOptions { browser, ..Default::default() },
    })?;

    let network = NetworkProviderFactory::new(ProviderOptions::default(), Some(secrets.clone()))?
        .with_oauth(auth.tokens.clone(), infrastructure.oauth.clone())
        .with_clock(clock.clone());
    let mock = MockProviderFactory::new(clock.clone(), Default::default());
    let network = Arc::new(network);
    let providers = Arc::new(MailProviderRegistry::new(vec![network.clone(), Arc::new(mock)]));
    let accounts = Arc::new(AccountService::new(
        store.clone(),
        secrets.clone(),
        cache.clone(),
        providers.clone(),
        Some(auth.tokens.clone()),
        write_gate.clone(),
        sync_gate.clone(),
    ));
    let events = SyncEvents::new();
    let sync = SyncCoordinator::new(
        accounts.clone(),
        store.clone(),
        cache.clone(),
        providers.clone(),
        clock.clone(),
        sync_gate.clone(),
        events.clone(),
    );
    let operations =
        Arc::new(MessageOperationService::new(accounts.clone(), providers.clone(), cache.clone(), &events, sync_gate));
    let dots = DotAdapter::new(secrets.clone(), clock.clone(), Arc::new(SystemProgramRunner))?;
    let mut adapters: Vec<Arc<dyn HandoffTargetAdapter>> = vec![dots.clone()];
    if demo {
        adapters.push(Arc::new(demo::DemoAgent));
    }
    let agents = AgentHandoffService::new(AgentHandoffDependencies {
        configuration_store: store.clone(),
        store: infrastructure.handoffs.clone(),
        registry: infrastructure.oauth.clone(),
        adapters,
        providers: providers.clone(),
        parser: Arc::new(SafeMessageReader::new()),
        clock: clock.clone(),
    });
    let reader: Arc<dyn HandoffReader> = agents.clone();
    dots.set_reader(Arc::downgrade(&reader));
    let rules = RuleProcessingService::new(RuleProcessingDependencies {
        configuration_store: store.clone(),
        cache: cache.clone(),
        annotations: infrastructure.rules.clone(),
        history: infrastructure.rules.clone(),
        ledger: infrastructure.rules.clone(),
        operations: operations.clone(),
        providers: providers.clone(),
        evaluator: Arc::new(RuleEvaluator::default()),
        events: events.clone(),
        body_extractor: Some(infrastructure.body_text.clone()),
        clock: clock.clone(),
        accounts: accounts.clone(),
        agents: Some(agents.clone()),
    });
    let notifications = Arc::new(NewMailNotificationService::default());
    let announcer = NotificationCoordinator::new(NotificationDependencies {
        events,
        configuration_store: store,
        cache: cache.clone(),
        formatter: Arc::new(LocalizedNotificationTextFormatter),
        notification_service: Some(notifications.clone()),
        clock: clock.clone(),
        local_time: system_local_time,
        rules: Some(rules.clone()),
    });

    let checker = GitHubUpdateChecker::new(
        Arc::new(HttpsTransport::new()?),
        UpdateCheckOptions {
            project_url: product::project_url().map(str::to_owned),
            current_version: product::version().to_owned(),
            product_name: product::PRODUCT_NAME.to_owned(),
        },
    );
    Ok(Services {
        updates: Arc::new(UpdateMonitor::new(Arc::new(checker), configuration.clone(), clock.clone())),
        oauth: Arc::new(OAuthRegistrationStore::new(configuration.clone(), secrets.clone(), infrastructure.oauth.clone())),
        auto_start: Arc::from(auto_start::create(product::PRODUCT_NAME)),
        pictures: Arc::new(HttpRemotePictureLoader::new()?),
        configuration,
        write_gate,
        cache,
        secrets,
        accounts,
        providers,
        network,
        sync,
        operations,
        rules,
        agents,
        dots,
        tokens: auth.tokens,
        google_consent: auth.google_consent,
        launcher,
        notifications,
        announcer,
        clock,
        infrastructure,
    })
}

/// Paths of the running application; an installed copy ignores the portable flag.
pub fn resolve_paths() -> Result<AppPaths, mailmonitor_infrastructure::paths::PathError> {
    let paths = AppPaths::for_current_process(product::PRODUCT_NAME)?;
    paths.ensure_created()?;
    Ok(paths)
}
