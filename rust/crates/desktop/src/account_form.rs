//! What the account wizard and the accounts window share: services, checks of typed connection details, option lists and the
//! presentation of folders and test results.

use crate::{
    app::App,
    connection_tester::{ConnectionTest, ConnectionTester, TestOutcome},
    dialogs::{Dialogs, UnsavedChanges},
    display,
    navigation::folder_label,
    sign_in::SignInService,
    strings::{find, tr, trf},
    ui::{self, CapabilityLine, Certificate, ColorChoice, FolderCheck, IconKey, TestResult, Tone},
};
use async_trait::async_trait;
use mailmonitor_application::accounts::{AccountCleanupStep, AccountService, AccountValidationError};
use mailmonitor_core::{
    account_setup::{ProviderPresetCatalog, email},
    accounts::{AccessMode, AccountSettings, MailProtocol, TransportSecurity, palette},
    configuration::sounds,
    messages::{FolderRole, MailFolder},
    platform::ExternalLauncher,
    providers::{ProviderCapabilities as Capability, ProviderErrorCategory},
    secrets::SecretStore,
};
use mailmonitor_security::{certificate::parse_certificate_rejection, text::clean_single_line};
use mailmonitor_setup::discovery::EmbeddedPresetCatalog;
use slint::{Model, SharedString, VecModel};
use std::{net::Ipv4Addr, rc::Rc, sync::Arc};

pub const MAX_NAME_LENGTH: usize = 100;
pub const MAX_PASSWORD_LENGTH: usize = 1024;
pub const MAX_POLL_MINUTES: i32 = 24 * 60;

pub const SECURITY: [TransportSecurity; 2] = [TransportSecurity::ImplicitTls, TransportSecurity::StartTlsRequired];
pub const ACCESS: [AccessMode; 2] = [AccessMode::ReadOnly, AccessMode::Manage];

/// The questions a window asks.
#[async_trait(?Send)]
pub trait Ask {
    async fn confirm(&self, title: &str, message: &str, confirm: &str, destructive: bool) -> bool;
    async fn ask_unsaved(&self, title: &str, message: &str) -> UnsavedChanges;
}

#[async_trait(?Send)]
impl Ask for Dialogs {
    async fn confirm(&self, title: &str, message: &str, confirm: &str, destructive: bool) -> bool {
        Dialogs::confirm(self, title, message, confirm, destructive).await
    }
    async fn ask_unsaved(&self, title: &str, message: &str) -> UnsavedChanges {
        Dialogs::ask_unsaved(self, title, message).await
    }
}

/// Everything the account windows work with.
pub struct Environment {
    pub accounts: Arc<AccountService>,
    pub secrets: Arc<dyn SecretStore>,
    pub tester: Arc<dyn ConnectionTest>,
    pub sign_in: SignInService,
    pub presets: Arc<dyn ProviderPresetCatalog>,
    pub launcher: Arc<dyn ExternalLauncher>,
    pub dialogs: Rc<dyn Ask>,
}

impl Environment {
    /// `None` (logged) when the built-in provider list is damaged: without it a password could go to a server that must not
    /// get one.
    pub fn new(app: &App) -> Option<Self> {
        let presets = match EmbeddedPresetCatalog::new() {
            Ok(presets) => presets,
            Err(error) => {
                tracing::error!(%error, "The built-in list of providers could not be read");
                app.notify(tr("Accounts_Title"), tr("Notify_WindowFailed"), true);
                return None;
            }
        };
        Some(Self {
            accounts: app.services.accounts.clone(),
            secrets: app.services.secrets.clone(),
            tester: Arc::new(ConnectionTester::new(app)),
            sign_in: SignInService::new(app),
            presets: Arc::new(presets),
            launcher: app.services.launcher.clone(),
            dialogs: Rc::new(app.dialogs.clone()),
        })
    }
}

pub fn port_for(protocol: MailProtocol, security: TransportSecurity) -> i32 {
    match (protocol, security) {
        (MailProtocol::Pop3, TransportSecurity::ImplicitTls) => 995,
        (MailProtocol::Pop3, TransportSecurity::StartTlsRequired) => 110,
        (_, TransportSecurity::ImplicitTls) => 993,
        (_, TransportSecurity::StartTlsRequired) => 143,
    }
}

/// The host as it is stored: a DNS name in lower-case ASCII or, because the user typed it, an IPv4 address or the name of a
/// computer in the local network. The certificate still has to match it.
pub fn normalize_host(input: &str) -> Option<String> {
    let host = input.trim();
    if let Some(name) = email::normalize_host_name(host) {
        return Some(name);
    }
    if let Ok(address) = host.parse::<Ipv4Addr>() {
        return Some(address.to_string());
    }
    let label = host.to_lowercase();
    let valid = (1..=63).contains(&label.len())
        && label.bytes().all(|b| b.is_ascii_lowercase() || b.is_ascii_digit() || b == b'-')
        && !label.starts_with('-')
        && !label.ends_with('-')
        && !label.bytes().all(|b| b.is_ascii_digit());
    valid.then_some(label)
}

pub fn validation_error(error: AccountValidationError) -> &'static str {
    find(&format!("AccountValidation_{error:?}")).unwrap_or_else(|| tr("AccountValidation_Other"))
}

pub fn validation_errors(errors: &[AccountValidationError]) -> String {
    errors.iter().map(|e| validation_error(*e)).collect::<Vec<_>>().join(" ")
}

pub fn cleanup_steps(steps: &[AccountCleanupStep]) -> String {
    let text = |step: &AccountCleanupStep| find(&format!("CleanupStep_{step:?}")).unwrap_or_else(|| tr("CleanupStep_Other"));
    steps.iter().map(text).collect::<Vec<_>>().join("; ")
}

/// The problem of the server fields. `password` tells that one would be sent to the host.
pub fn check_server(host: &str, port: i32, password: bool, presets: &dyn ProviderPresetCatalog) -> Option<&'static str> {
    if host.trim().is_empty() {
        return Some(validation_error(AccountValidationError::HostRequired));
    }
    let Some(host) = normalize_host(host) else { return Some(tr("Wizard_Error_InvalidHost")) };
    if password && presets.is_oauth_only_host(&host) {
        // These mailboxes accept only the modern sign-in; their password is never collected.
        return Some(tr("Wizard_Error_OAuthOnlyHost"));
    }
    (!(1..=65535).contains(&port)).then(|| validation_error(AccountValidationError::PortOutOfRange))
}

pub fn check_user_name(name: &str) -> Option<&'static str> {
    let name = name.trim();
    (name.is_empty() || name.chars().any(char::is_control)).then(|| tr("Wizard_Error_UserNameRequired"))
}

pub fn check_password(password: &str) -> Option<&'static str> {
    if password.is_empty() {
        Some(tr("Wizard_Error_PasswordRequired"))
    } else if password.encode_utf16().count() > MAX_PASSWORD_LENGTH {
        Some(tr("Wizard_Error_PasswordTooLong"))
    } else {
        None
    }
}

pub fn check_poll_interval(minutes: i32) -> Option<String> {
    (!(1..=MAX_POLL_MINUTES).contains(&minutes))
        .then(|| trf("Accounts_Error_PollInterval", &["1", &MAX_POLL_MINUTES.to_string()]))
}

pub fn check_name(name: &str) -> Option<&'static str> {
    let name = name.trim();
    if name.is_empty() {
        Some(tr("Accounts_Error_NameRequired"))
    } else if name.encode_utf16().count() > MAX_NAME_LENGTH {
        Some(tr("Accounts_Error_NameTooLong"))
    } else {
        None
    }
}

pub fn index_of<T: PartialEq>(options: &[T], value: &T) -> i32 {
    options.iter().position(|o| o == value).map_or(-1, |i| i as i32)
}

pub fn security_texts() -> Vec<&'static str> {
    SECURITY.map(display::transport_security).into()
}

pub fn access_texts() -> Vec<&'static str> {
    ACCESS.map(display::access_mode).into()
}

/// Sounds of an account: `None` as in the settings, the sounds of the system, none.
pub fn sound_options() -> Vec<(Option<&'static str>, &'static str)> {
    let label = |sound| {
        tr(match sound {
            "message" => "Sound_Message",
            "reminder" => "Sound_Reminder",
            "general" => "Sound_General",
            "soft" => "Sound_Soft",
            _ => "Sound_Mail",
        })
    };
    let mut options = vec![(None, tr("Sound_AsInSettings"))];
    options.extend(sounds::ALL.map(|s| (Some(s), label(s))));
    options.push((Some(""), tr("Sound_None")));
    options
}

/// The colours to choose from; a stored colour outside of the palette is offered too.
pub fn color_choices(selected: Option<&str>) -> Vec<ColorChoice> {
    let mut colors: Vec<String> = palette::COLORS.map(str::to_owned).into();
    if let Some(own) = palette::normalize(selected).filter(|c| !colors.contains(c)) {
        colors.push(own);
    }
    colors
        .into_iter()
        .map(|hex| ColorChoice {
            color: ui::color(&hex).unwrap_or_default(),
            name: trf("Common_ColorSwatch", &[&hex]).into(),
            hex: hex.into(),
        })
        .collect()
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct FolderChoice {
    pub folder: MailFolder,
    pub selected: bool,
}

/// Inbox first, then by name.
pub fn sort_folders(folders: &mut [MailFolder]) {
    folders.sort_by_cached_key(|f| (f.role != FolderRole::Inbox, f.display_name.to_lowercase()));
}

pub fn folder_checks(folders: &[FolderChoice]) -> Vec<FolderCheck> {
    let icon = |role| match role {
        FolderRole::Inbox => IconKey::Inbox,
        FolderRole::Trash => IconKey::Delete,
        FolderRole::Archive => IconKey::Archive,
        FolderRole::Junk => IconKey::Junk,
        FolderRole::Sent => IconKey::Sent,
        FolderRole::Drafts => IconKey::Drafts,
        FolderRole::None | FolderRole::All => IconKey::Folder,
    };
    folders
        .iter()
        .map(|f| FolderCheck { name: folder_label(&f.folder).into(), icon: icon(f.folder.role), selected: f.selected })
        .collect()
}

pub fn selected_ids(folders: &[FolderChoice]) -> Vec<String> {
    folders.iter().filter(|f| f.selected).map(|f| f.folder.id.clone()).collect()
}

/// Features of the server and what follows from missing ones.
pub fn describe_capabilities(protocol: MailProtocol, capabilities: Capability) -> Vec<CapabilityLine> {
    let has = |capability| capabilities.has(capability);
    let line = |key: &str, supported: bool, limitation: bool| {
        let (icon, tone) = match (supported, limitation) {
            (true, _) => (IconKey::Success, Tone::Success),
            (false, true) => (IconKey::Warning, Tone::Warning),
            (false, false) => (IconKey::Error, Tone::Muted),
        };
        CapabilityLine { text: tr(key).into(), icon, tone }
    };
    let either = |supported: bool, yes: &'static str, no: &'static str| if supported { yes } else { no };
    match protocol {
        MailProtocol::Imap => {
            let push = has(Capability::PUSH_NOTIFICATIONS);
            let trash = has(Capability::MOVE_TO_TRASH);
            let delete = has(Capability::PERMANENT_DELETE);
            let incremental = has(Capability::INCREMENTAL_SYNC);
            let no_trash = either(has(Capability::MOVE_TO_FOLDER), "Capability_MoveNoTrash", "Capability_NoMove");
            let changes = either(incremental, "Capability_CondStore", "Capability_NoCondStore");
            vec![
                line(either(push, "Capability_Idle", "Capability_NoIdle"), push, false),
                line(either(trash, "Capability_Move", no_trash), trash, !trash),
                line(either(delete, "Capability_UidPlus", "Capability_NoUidPlus"), delete, false),
                line(either(has(Capability::REPORTS_DELETIONS), "Capability_QResync", changes), incremental, false),
            ]
        }
        MailProtocol::Pop3 => {
            let top = has(Capability::HEADERS_ONLY_RETRIEVAL);
            let uidl = has(Capability::PERMANENT_DELETE);
            let mut lines = vec![
                line(either(top, "Capability_Top", "Capability_NoTop"), top, !top),
                line(either(uidl, "Capability_Uidl", "Capability_NoUidl"), uidl, !uidl),
            ];
            if !has(Capability::RAW_MIME) {
                lines.push(line("Capability_ExpireOnRetrieve", false, true));
            }
            lines.push(line("Capability_Pop3Limits", false, true));
            lines
        }
        _ => vec![],
    }
}

/// Advice for a failed connection test.
pub fn test_hint(category: ProviderErrorCategory, has_help: bool) -> &'static str {
    match category {
        ProviderErrorCategory::TlsFailure => tr("Wizard_Hint_Tls"),
        ProviderErrorCategory::AuthenticationFailed if has_help => tr("Wizard_Hint_AuthWithHelp"),
        ProviderErrorCategory::AuthenticationFailed => tr("Wizard_Hint_Auth"),
        ProviderErrorCategory::PolicyBlocked => tr("Wizard_Hint_Policy"),
        ProviderErrorCategory::Network => tr("Wizard_Hint_Network"),
        ProviderErrorCategory::CredentialStoreUnavailable => tr("Wizard_Hint_SecretStore"),
        ProviderErrorCategory::Throttled => tr("Wizard_Hint_Throttled"),
        _ => "",
    }
}

/// The rejected certificate in a provider detail, to compare it with what the provider publishes. It can never be accepted.
pub fn certificate(category: ProviderErrorCategory, detail: Option<&str>) -> Option<Certificate> {
    let rejection = parse_certificate_rejection(detail.filter(|_| category == ProviderErrorCategory::TlsFailure)?)?;
    let clean = |text: &str| SharedString::from(clean_single_line(text, 300));
    Some(Certificate {
        reason: clean(&rejection.reason),
        subject: clean(&rejection.subject),
        issuer: clean(&rejection.issuer),
        validity: format!("{} – {}", rejection.valid_from, rejection.valid_to).into(),
        fingerprint: rejection.fingerprint.into(),
    })
}

/// A test result as shown; `fallback_name` stands for the host of accounts without a server.
pub fn test_result(account: &AccountSettings, outcome: &TestOutcome, fallback_name: &str, hint: Option<&str>) -> TestResult {
    let Some((category, detail)) = &outcome.failure else {
        let host = account.server.as_ref().map_or(fallback_name, |s| &s.host);
        return TestResult {
            shown: true,
            success: true,
            title: tr("Wizard_Test_SuccessTitle").into(),
            message: trf("Wizard_Test_SuccessText", &[&clean_single_line(host, 255)]).into(),
            capabilities: ui::model(describe_capabilities(account.protocol, outcome.capabilities)),
            ..Default::default()
        };
    };
    let certificate = certificate(*category, detail.as_deref());
    TestResult {
        shown: true,
        title: tr("Wizard_Test_FailedTitle").into(),
        message: display::error_category(*category).into(),
        hint: hint.unwrap_or_else(|| test_hint(*category, false)).into(),
        detail: detail.as_deref().filter(|_| certificate.is_none()).map(|d| clean_single_line(d, 400)).unwrap_or_default().into(),
        has_certificate: certificate.is_some(),
        certificate: certificate.unwrap_or_default(),
        ..Default::default()
    }
}

/// Changes only what differs, so that the control with the keyboard focus survives.
pub fn update_model<T: Clone + PartialEq + 'static>(model: &VecModel<T>, items: Vec<T>) {
    if model.row_count() != items.len() {
        model.set_vec(items);
        return;
    }
    for (row, item) in items.into_iter().enumerate() {
        if model.row_data(row).as_ref() != Some(&item) {
            model.set_row_data(row, item);
        }
    }
}

#[cfg(test)]
pub mod testing {
    use super::*;
    use crate::{
        connection_tester::{Cancelled, TypedPassword},
        sign_in::{ProviderFamily, family_of},
    };
    use mailmonitor_application::{
        configuration::ConfigurationWriteGate, providers::MailProviderRegistry, sync::AccountSyncGate,
    };
    use mailmonitor_auth::GoogleBroadScopeConsent;
    use mailmonitor_core::{
        accounts::{AccountId, AuthenticationKind, ServerEndpoint},
        authentication::{AccessToken, AccessTokenProvider, OAuthSignInRequest, OAuthSignInResult, TokenError, TokenFailureKind},
        clock::SystemClock,
        configuration::{AppConfiguration, ConfigurationStore},
        secrets::{SecretReference, SecretStoreAvailability, SecretStoreError, SecretStoreStatus},
    };
    use mailmonitor_infrastructure::{Infrastructure, paths::AppPaths};
    use mailmonitor_security::secrets::InMemorySecretStore;
    use std::{
        cell::RefCell,
        path::PathBuf,
        sync::{
            Mutex,
            atomic::{AtomicBool, Ordering},
        },
    };
    use tokio_util::sync::CancellationToken;
    use uuid::Uuid;

    pub const TLS_SAMPLE_HASH: [u8; 32] = [0xAB; 32];

    /// Answers and records questions.
    pub struct Answers {
        pub confirm: std::cell::Cell<bool>,
        pub unsaved: std::cell::Cell<UnsavedChanges>,
        pub asked: RefCell<Vec<(String, String)>>,
    }

    #[async_trait(?Send)]
    impl Ask for Answers {
        async fn confirm(&self, title: &str, message: &str, _: &str, _: bool) -> bool {
            self.asked.borrow_mut().push((title.into(), message.into()));
            self.confirm.get()
        }
        async fn ask_unsaved(&self, title: &str, message: &str) -> UnsavedChanges {
            self.asked.borrow_mut().push((title.into(), message.into()));
            self.unsaved.get()
        }
    }

    /// The secret store of the tests: counts, and fails on demand.
    pub struct FakeSecrets {
        pub inner: InMemorySecretStore,
        pub availability: Mutex<SecretStoreAvailability>,
        pub fail_create: AtomicBool,
        pub fail_delete: AtomicBool,
    }

    #[async_trait]
    impl SecretStore for FakeSecrets {
        async fn status(&self) -> SecretStoreStatus {
            SecretStoreStatus { availability: *self.availability.lock().unwrap(), backend_name: "test".into(), detail: None }
        }
        async fn create(&self, secret: &[u8]) -> Result<SecretReference, SecretStoreError> {
            if self.fail_create.load(Ordering::Relaxed) {
                Err(SecretStoreError("locked".into()))
            } else {
                self.inner.create(secret).await
            }
        }
        async fn update(&self, reference: &SecretReference, secret: &[u8]) -> Result<(), SecretStoreError> {
            if self.fail_create.load(Ordering::Relaxed) {
                Err(SecretStoreError("locked".into()))
            } else {
                self.inner.update(reference, secret).await
            }
        }
        async fn read(&self, reference: &SecretReference) -> Result<Option<Vec<u8>>, SecretStoreError> {
            self.inner.read(reference).await
        }
        async fn delete(&self, reference: &SecretReference) -> Result<(), SecretStoreError> {
            if self.fail_delete.load(Ordering::Relaxed) {
                Err(SecretStoreError("locked".into()))
            } else {
                self.inner.delete(reference).await
            }
        }
    }

    #[derive(Default)]
    pub struct FakeTester {
        pub outcome: Mutex<TestOutcome>,
        pub tested: Mutex<Vec<(AccountSettings, Option<String>)>>,
        /// Holds the result back until it is notified.
        pub hold: Mutex<Option<Arc<tokio::sync::Notify>>>,
    }

    #[async_trait]
    impl ConnectionTest for FakeTester {
        async fn test(
            &self,
            account: AccountSettings,
            password: Option<TypedPassword>,
            _: bool,
            cancel: CancellationToken,
        ) -> Result<TestOutcome, Cancelled> {
            let password = password.map(|p| String::from_utf8(p.to_vec()).unwrap());
            self.tested.lock().unwrap().push((account, password));
            let hold = self.hold.lock().unwrap().clone();
            if let Some(hold) = hold {
                tokio::select! {
                    () = hold.notified() => {}
                    () = cancel.cancelled() => return Err(Cancelled),
                }
            }
            Ok(self.outcome.lock().unwrap().clone())
        }
    }

    pub struct FakeTokens {
        pub result: Mutex<Result<OAuthSignInResult, TokenFailureKind>>,
        pub requests: Mutex<Vec<OAuthSignInRequest>>,
        pub signed_out: Mutex<Vec<AccountId>>,
        pub fail_sign_out: AtomicBool,
    }

    #[async_trait]
    impl AccessTokenProvider for FakeTokens {
        async fn get_token_silent(&self, _: &AccountSettings, _: &CancellationToken) -> Result<AccessToken, TokenError> {
            Err(TokenError::new(TokenFailureKind::InteractionRequired, "test"))
        }
        async fn sign_in_interactive(
            &self,
            request: &OAuthSignInRequest,
            _: &CancellationToken,
        ) -> Result<OAuthSignInResult, TokenError> {
            self.requests.lock().unwrap().push(request.clone());
            self.result.lock().unwrap().clone().map_err(|kind| TokenError::new(kind, "AADSTS53003 raw provider text"))
        }
        async fn sign_out(&self, account: &AccountSettings, _: &CancellationToken) -> Result<(), TokenError> {
            if self.fail_sign_out.load(Ordering::Relaxed) {
                return Err(TokenError::new(TokenFailureKind::Network, "offline"));
            }
            self.signed_out.lock().unwrap().push(account.id);
            Ok(())
        }
    }

    pub struct NoLauncher(pub AtomicBool);

    impl ExternalLauncher for NoLauncher {
        fn open_url(&self, _: &url::Url) -> bool {
            self.0.store(true, Ordering::Relaxed);
            true
        }
        fn open_file(&self, _: &std::path::Path) -> bool {
            false
        }
    }

    /// The real services on a temporary folder; everything that would leave the process is replaced.
    pub struct Fixture {
        folder: PathBuf,
        pub infrastructure: Infrastructure,
        pub gate: Arc<ConfigurationWriteGate>,
        pub accounts: Arc<AccountService>,
        pub secrets: Arc<FakeSecrets>,
        pub tester: Arc<FakeTester>,
        pub tokens: Arc<FakeTokens>,
        pub launcher: Arc<NoLauncher>,
        pub answers: Rc<Answers>,
    }

    impl Drop for Fixture {
        fn drop(&mut self) {
            let _ = std::fs::remove_dir_all(&self.folder);
        }
    }

    impl Fixture {
        pub fn new() -> Self {
            let folder = std::env::temp_dir().join(format!("mailmonitor-ui-test-{}", Uuid::new_v4().simple()));
            let sub = |name: &str| folder.join(name);
            let paths =
                AppPaths::new("MailMonitorTest", sub("exe"), false, sub("config"), sub("data"), sub("logs"), sub("secrets"))
                    .unwrap();
            paths.ensure_created().unwrap();
            let infrastructure = Infrastructure::new(paths, Arc::new(SystemClock));
            let secrets = Arc::new(FakeSecrets {
                inner: InMemorySecretStore::new(),
                availability: Mutex::new(SecretStoreAvailability::Available),
                fail_create: AtomicBool::new(false),
                fail_delete: AtomicBool::new(false),
            });
            let tokens = Arc::new(FakeTokens {
                result: Mutex::new(Ok(OAuthSignInResult {
                    provider_account_id: "subject-1".into(),
                    email_address: "user@example.com".into(),
                    granted_scopes: vec![],
                })),
                requests: Mutex::default(),
                signed_out: Mutex::default(),
                fail_sign_out: AtomicBool::new(false),
            });
            let gate = Arc::new(ConfigurationWriteGate::new());
            let accounts = Arc::new(AccountService::new(
                infrastructure.configuration.clone(),
                secrets.clone(),
                infrastructure.cache.clone(),
                Arc::new(MailProviderRegistry::new(vec![])),
                Some(tokens.clone()),
                gate.clone(),
                Arc::new(AccountSyncGate::new()),
            ));
            Self {
                folder,
                infrastructure,
                gate,
                accounts,
                secrets,
                tester: Arc::default(),
                tokens,
                launcher: Arc::new(NoLauncher(AtomicBool::new(false))),
                answers: Rc::new(Answers {
                    confirm: std::cell::Cell::new(true),
                    unsaved: std::cell::Cell::new(UnsavedChanges::Cancel),
                    asked: RefCell::default(),
                }),
            }
        }

        /// With configured registrations `test-microsoft`, `test-google` and, without a client ID, `test-empty`.
        pub fn with_registrations() -> Self {
            let fixture = Self::new();
            let snapshot = fixture.infrastructure.oauth.snapshot();
            let custom = |family, id: &str, client: Option<&str>| {
                let mut registration = (**snapshot.registrations.iter().find(|r| family_of(r) == family).unwrap()).clone();
                registration.id = id.into();
                registration.display_name = format!("Test {id}");
                registration.client_id = client.map(str::to_owned);
                registration
            };
            let configuration = AppConfiguration {
                custom_oauth_registrations: vec![
                    custom(ProviderFamily::Microsoft, "test-microsoft", Some("00000000-1111-2222-3333-444444444444")),
                    custom(ProviderFamily::Google, "test-google", Some("test.apps.googleusercontent.com")),
                    custom(ProviderFamily::Microsoft, "test-empty", None),
                ],
                ..Default::default()
            };
            fixture.infrastructure.oauth.reload(&configuration);
            fixture
        }

        /// Searches every file that the services have written.
        pub fn files_contain(&self, text: &str) -> bool {
            let mut folders = vec![self.folder.clone()];
            while let Some(folder) = folders.pop() {
                for entry in std::fs::read_dir(folder).unwrap().flatten() {
                    if entry.path().is_dir() {
                        folders.push(entry.path());
                    } else if std::fs::read(entry.path()).unwrap().windows(text.len()).any(|w| w == text.as_bytes()) {
                        return true;
                    }
                }
            }
            false
        }

        pub fn environment(&self) -> Environment {
            Environment {
                accounts: self.accounts.clone(),
                secrets: self.secrets.clone(),
                tester: self.tester.clone(),
                sign_in: self.sign_in(),
                presets: Arc::new(EmbeddedPresetCatalog::new().unwrap()),
                launcher: self.launcher.clone(),
                dialogs: self.answers.clone(),
            }
        }

        pub fn sign_in(&self) -> SignInService {
            SignInService {
                registry: self.infrastructure.oauth.clone(),
                tokens: self.tokens.clone(),
                consent: Arc::new(GoogleBroadScopeConsent::new(Arc::new(SystemClock))),
                secrets: self.secrets.clone(),
                parent_window: Rc::new(|| 0),
            }
        }

        pub async fn configuration(&self) -> AppConfiguration {
            self.infrastructure.configuration.load().await.unwrap()
        }

        pub async fn stored(&self) -> Vec<AccountSettings> {
            self.accounts.get_accounts().await.unwrap()
        }

        /// Adds an account; a password account gets the password "stored".
        pub async fn add(&self, account: AccountSettings) -> AccountSettings {
            let password = account.authentication.kind == AuthenticationKind::Password;
            let cancel = CancellationToken::new();
            let added = self.accounts.add(account, &cancel).await.unwrap();
            if password { self.accounts.set_password(added.id, b"stored", &cancel).await.unwrap() } else { added }
        }

        pub async fn password(&self, account: &AccountSettings) -> Option<String> {
            let reference = account.authentication.password_reference.as_ref()?;
            self.secrets.read(reference).await.unwrap().map(|p| String::from_utf8(p).unwrap())
        }

        pub fn set_outcome(&self, outcome: TestOutcome) {
            *self.tester.outcome.lock().unwrap() = outcome;
        }

        pub fn questions(&self) -> Vec<String> {
            self.answers.asked.borrow().iter().map(|(title, _)| title.clone()).collect()
        }
    }

    pub fn imap_account() -> AccountSettings {
        let mut account = AccountSettings::new(AccountId::default(), "Personal", MailProtocol::Imap);
        account.email_address = Some("user@example.com".into());
        account.user_name = Some("user".into());
        account.server =
            Some(ServerEndpoint { host: "imap.example.com".into(), port: 993, security: TransportSecurity::ImplicitTls });
        account.authentication.kind = AuthenticationKind::Password;
        account
    }

    pub fn folder(id: &str, role: FolderRole) -> MailFolder {
        MailFolder { id: id.into(), display_name: id.into(), role, ..Default::default() }
    }

    pub fn success(capabilities: Capability, folders: Vec<MailFolder>) -> TestOutcome {
        TestOutcome { capabilities, folders, ..Default::default() }
    }

    pub fn tls_detail() -> String {
        let at = |text: &str| text.parse().unwrap();
        mailmonitor_security::certificate::format_certificate_rejection(
            "UntrustedRoot",
            &TLS_SAMPLE_HASH,
            at("2026-01-01T00:00:00Z"),
            at("2027-01-01T00:00:00Z"),
            "CN=Test CA",
            "CN=imap.example.com",
        )
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::strings::{Language, test_language};

    #[test]
    fn typed_host_names_are_normalized_or_rejected() {
        for (input, expected) in [
            (" IMAP.Example.COM ", Some("imap.example.com")),
            ("pošta.example.cz", Some("xn--pota-h6a.example.cz")),
            ("127.0.0.1", Some("127.0.0.1")),
            ("mailserver", Some("mailserver")),
            ("imap.example.com:993", None),
            ("imaps://imap.example.com", None),
            ("imap.example.com/path", None),
            ("-bad", None),
            ("12345", None),
            ("::1", None),
            ("", None),
        ] {
            assert_eq!(normalize_host(input).as_deref(), expected, "{input}");
        }
    }

    #[test]
    fn missing_server_features_are_named_as_limitations() {
        let _guard = test_language(Language::English);
        let lines = describe_capabilities(MailProtocol::Imap, Capability::FOLDERS | Capability::PERMANENT_DELETE);
        assert_eq!(
            lines.iter().map(|l| (l.text.as_str(), l.tone)).collect::<Vec<_>>(),
            [
                (tr("Capability_NoIdle"), Tone::Muted),
                (tr("Capability_NoMove"), Tone::Warning),
                (tr("Capability_UidPlus"), Tone::Success),
                (tr("Capability_NoCondStore"), Tone::Muted),
            ]
        );
        let pop3 = describe_capabilities(MailProtocol::Pop3, Capability::NONE);
        assert_eq!(pop3.len(), 4);
        assert_eq!(pop3[2].text, tr("Capability_ExpireOnRetrieve"));
    }

    #[test]
    fn a_rejected_certificate_is_shown_and_other_details_are_not_mistaken_for_one() {
        let detail = testing::tls_detail();
        let shown = certificate(ProviderErrorCategory::TlsFailure, Some(&detail)).unwrap();
        assert_eq!((shown.subject.as_str(), shown.issuer.as_str()), ("CN=imap.example.com", "CN=Test CA"));
        assert!(shown.fingerprint.starts_with("AB:AB:"));
        assert!(shown.validity.contains("2027-01-01"));
        assert_eq!(certificate(ProviderErrorCategory::Network, Some(&detail)), None);
        assert_eq!(certificate(ProviderErrorCategory::TlsFailure, Some("The server does not offer STARTTLS.")), None);
    }

    #[test]
    fn every_validation_error_and_cleanup_step_has_a_text() {
        use AccountCleanupStep::*;
        for step in [DeleteStoredPassword, DeletePreviousPassword, SignOut, DeleteCachedData] {
            assert!(find(&format!("CleanupStep_{step:?}")).is_some(), "{step:?}");
        }
        for error in [
            AccountValidationError::HostRequired,
            AccountValidationError::PortOutOfRange,
            AccountValidationError::PasswordRequiredForHostChange,
            AccountValidationError::OAuthServerChangeNotAllowed,
            AccountValidationError::ColorInvalid,
        ] {
            assert!(find(&format!("AccountValidation_{error:?}")).is_some(), "{error:?}");
        }
    }

    #[test]
    fn a_stored_colour_outside_of_the_palette_can_be_kept() {
        assert_eq!(color_choices(Some("#2e7d32")).len(), palette::COLORS.len());
        assert_eq!(color_choices(Some("#123456")).last().unwrap().hex, "#123456");
        assert_eq!(color_choices(Some("red")).len(), palette::COLORS.len());
    }
}
