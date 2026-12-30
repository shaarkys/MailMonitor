//! What the view code of every window works with: services, open windows, dialogs and short notices.

use crate::{
    config_updater::ConfigurationUpdater, dialogs::Dialogs, notification_service::NewMailNotificationService,
    oauth_store::OAuthRegistrationStore, update_monitor::UpdateMonitor, windows::Windows,
};
use mailmonitor_agents::DotAdapter;
use mailmonitor_application::{
    accounts::AccountService, agents::AgentHandoffService, configuration::ConfigurationWriteGate,
    notifications::NotificationCoordinator, operations::MessageOperationService, providers::MailProviderRegistry,
    rules::RuleProcessingService, sync::SyncCoordinator,
};
use mailmonitor_auth::{GoogleBroadScopeConsent, OAuthTokenService};
use mailmonitor_core::{
    clock::Clock,
    messages::RemotePictureLoader,
    platform::{AutoStartService, ExternalLauncher},
    secrets::SecretStore,
    storage::MailboxCache,
};
use mailmonitor_infrastructure::Infrastructure;
use mailmonitor_providers::NetworkProviderFactory;
use std::{cell::RefCell, rc::Rc, sync::Arc};

/// Services of the running application; all of them may be used from any thread.
pub struct Services {
    pub infrastructure: Infrastructure,
    pub configuration: Arc<ConfigurationUpdater>,
    /// Held while the settings are read, changed and written.
    pub write_gate: Arc<ConfigurationWriteGate>,
    pub cache: Arc<dyn MailboxCache>,
    pub secrets: Arc<dyn SecretStore>,
    pub accounts: Arc<AccountService>,
    pub providers: Arc<MailProviderRegistry>,
    /// Creates providers outside the registry, for connection tests.
    pub network: Arc<NetworkProviderFactory>,
    pub sync: Arc<SyncCoordinator>,
    pub operations: Arc<MessageOperationService>,
    pub rules: Arc<RuleProcessingService>,
    /// Hands messages over to agents outside of the application.
    pub agents: Arc<AgentHandoffService>,
    /// The endpoint that ChatGPT Dots use.
    pub dots: Arc<DotAdapter>,
    pub tokens: Arc<OAuthTokenService>,
    pub google_consent: Arc<GoogleBroadScopeConsent>,
    pub oauth: Arc<OAuthRegistrationStore>,
    pub updates: Arc<UpdateMonitor>,
    pub launcher: Arc<dyn ExternalLauncher>,
    pub auto_start: Arc<dyn AutoStartService>,
    pub notifications: Arc<NewMailNotificationService>,
    pub announcer: Arc<NotificationCoordinator>,
    pub pictures: Arc<dyn RemotePictureLoader>,
    pub clock: Arc<dyn Clock>,
}

type Notice = Rc<dyn Fn(&str, &str, bool)>;

pub struct App {
    pub services: Services,
    pub windows: Rc<Windows>,
    pub dialogs: Dialogs,
    notice: RefCell<Option<Notice>>,
}

impl App {
    pub fn new(services: Services, windows: Rc<Windows>) -> Rc<Self> {
        Rc::new(Self { services, dialogs: Dialogs(windows.clone()), windows, notice: RefCell::default() })
    }

    /// Sets where short notices appear (the main window); `true` marks an error.
    pub fn set_notice(&self, notice: Option<Notice>) {
        *self.notice.borrow_mut() = notice;
    }

    /// Shows a short notice in the main window. Nothing happens while the window is closed.
    pub fn notify(&self, title: &str, text: &str, error: bool) {
        let notice = self.notice.borrow().clone();
        if let Some(notice) = notice {
            notice(title, text, error);
        }
    }
}
