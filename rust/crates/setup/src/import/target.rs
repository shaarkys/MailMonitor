//! Writes an import into the configuration in one save, so it is all or nothing.
use async_trait::async_trait;
use mailmonitor_core::{
    accounts::{AccountSettings, AuthenticationKind, MINIMUM_POLL_INTERVAL, MailProtocol},
    configuration::{AppConfiguration, ConfigurationError, ConfigurationStore},
    import::{ImportCommit, ImportError, ImportTarget, ImportTargetState},
    rules::RuleExecutionMode,
};
use std::{collections::HashSet, sync::Arc};
use tokio::sync::Mutex;

/// Read-modify-write access to the configuration.
#[async_trait]
pub trait ConfigurationEditor: Send + Sync {
    async fn load(&self) -> Result<AppConfiguration, ConfigurationError>;
    /// Loads the configuration, applies `change` once and saves the result unless `change` returns `false`. The
    /// implementation must exclude other writers for the whole operation.
    async fn update(&self, change: &mut (dyn FnMut(&mut AppConfiguration) -> bool + Send)) -> Result<(), ConfigurationError>;
}

/// Excludes only writers that use the same instance.
pub struct StoreConfigurationEditor {
    store: Arc<dyn ConfigurationStore>,
    gate: Mutex<()>,
}
impl StoreConfigurationEditor {
    pub fn new(store: Arc<dyn ConfigurationStore>) -> Self {
        Self { store, gate: Default::default() }
    }
}
#[async_trait]
impl ConfigurationEditor for StoreConfigurationEditor {
    async fn load(&self) -> Result<AppConfiguration, ConfigurationError> {
        self.store.load().await
    }
    async fn update(&self, change: &mut (dyn FnMut(&mut AppConfiguration) -> bool + Send)) -> Result<(), ConfigurationError> {
        let _gate = self.gate.lock().await;
        let mut configuration = self.store.load().await?;
        if change(&mut configuration) { self.store.save(&configuration).await } else { Ok(()) }
    }
}

/// English problems without secrets; empty when the account is valid.
pub type AccountValidator = Box<dyn Fn(&AccountSettings) -> Vec<String> + Send + Sync>;
/// Called after a commit was saved, for example to refresh services that depend on the accounts.
pub type CommitObserver = Box<dyn Fn(&ImportTargetState) + Send + Sync>;

pub struct ConfigurationImportTarget {
    editor: Arc<dyn ConfigurationEditor>,
    validator: AccountValidator,
    on_committed: Option<CommitObserver>,
}
impl ConfigurationImportTarget {
    /// Checks only the structure of accounts; the application should set its own validator.
    pub fn new(editor: Arc<dyn ConfigurationEditor>) -> Self {
        Self { editor, validator: Box::new(validate_structure), on_committed: None }
    }
    pub fn with_validator(self, validator: AccountValidator) -> Self {
        Self { validator, ..self }
    }
    pub fn on_committed(self, observer: CommitObserver) -> Self {
        Self { on_committed: Some(observer), ..self }
    }
}

fn configuration_error(error: ConfigurationError) -> ImportError {
    ImportError::Configuration(error.to_string())
}
fn state(configuration: &AppConfiguration) -> ImportTargetState {
    ImportTargetState {
        accounts: configuration.accounts.clone(),
        rules: configuration.rules.clone(),
        general: configuration.general.clone(),
    }
}

#[async_trait]
impl ImportTarget for ConfigurationImportTarget {
    async fn load(&self) -> Result<ImportTargetState, ImportError> {
        self.editor.load().await.map(|c| state(&c)).map_err(configuration_error)
    }

    fn validate_account(&self, account: &AccountSettings) -> Vec<String> {
        (self.validator)(account)
    }

    async fn commit(&self, commit: ImportCommit) -> Result<ImportTargetState, ImportError> {
        let mut result = Err(ImportError::Configuration("The configuration was not updated.".into()));
        self.editor
            .update(&mut |configuration| {
                result = add(configuration, &commit, &self.validator).map(|()| state(configuration));
                result.is_ok()
            })
            .await
            .map_err(configuration_error)?;
        if let (Ok(saved), Some(observer)) = (&result, &self.on_committed) {
            observer(saved);
        }
        result
    }
}

fn add(configuration: &mut AppConfiguration, commit: &ImportCommit, validator: &AccountValidator) -> Result<(), ImportError> {
    let mut account_ids: HashSet<_> = configuration.accounts.iter().map(|a| a.id).collect();
    let mut rule_ids: HashSet<_> = configuration.rules.iter().map(|r| r.id).collect();
    let mut errors: Vec<String> = vec![];

    let mut next = configuration.accounts.iter().map(|a| a.sort_order.saturating_add(1)).max().unwrap_or(0);
    for account in &commit.accounts_to_add {
        if account.id.is_empty() || !account_ids.insert(account.id) {
            errors.push("An imported account has an empty or duplicate identifier.".into());
        } else if account.authentication.password_reference.is_some() {
            // Imports never carry credentials.
            errors.push("An imported account must not reference a stored password.".into());
        } else {
            errors.extend(validator(account));
            configuration.accounts.push(AccountSettings { sort_order: next, ..account.clone() });
            next = next.saturating_add(1);
        }
    }
    let mut next = configuration.rules.iter().map(|r| r.order.saturating_add(1)).max().unwrap_or(0);
    for rule in &commit.rules_to_add {
        if rule.id.is_nil() || !rule_ids.insert(rule.id) {
            errors.push("An imported rule has an empty or duplicate identifier.".into());
        } else if rule.mode != RuleExecutionMode::Simulation || rule.destructive_actions_authorized {
            errors.push("Imported rules must start in simulation mode without destructive authorization.".into());
        } else if rule.account_scope.iter().any(|id| !account_ids.contains(id)) {
            errors.push("An imported rule refers to an unknown account.".into());
        } else {
            let mut rule = rule.clone();
            rule.order = next;
            configuration.rules.push(rule);
            next = next.saturating_add(1);
        }
    }
    if let Some(general) = &commit.general_settings {
        configuration.general = general.apply_to(&configuration.general);
    }
    if errors.is_empty() {
        return Ok(());
    }
    let mut seen = HashSet::new();
    errors.retain(|e| seen.insert(e.clone()));
    Err(ImportError::Validation(errors))
}

fn validate_structure(account: &AccountSettings) -> Vec<String> {
    let mut errors = vec![];
    let mut check = |valid: bool, message: &str| {
        if !valid {
            errors.push(message.to_owned());
        }
    };
    let is_oauth = account.authentication.kind == AuthenticationKind::OAuth2;
    check(!account.display_name.trim().is_empty(), "Display name must not be empty.");
    match account.protocol {
        MailProtocol::Imap | MailProtocol::Pop3 => match &account.server {
            Some(server) if !server.host.trim().is_empty() => {
                check((1..=65535).contains(&server.port), "Server port is invalid.");
            }
            _ => check(false, "Server settings are required for IMAP and POP3 accounts."),
        },
        MailProtocol::MicrosoftGraph | MailProtocol::GmailApi => {
            check(is_oauth, "Microsoft Graph and Gmail API accounts require OAuth authentication.");
        }
        MailProtocol::Mock => {}
    }
    let registration = account.authentication.oauth.as_ref().map_or("", |o| o.registration_id.trim());
    let has_registration = !is_oauth || !registration.is_empty();
    check(has_registration, "OAuth settings with a registration are required for OAuth authentication.");
    check(account.poll_interval >= MINIMUM_POLL_INTERVAL, "Poll interval is too short.");
    errors
}
