//! Diagnostics window: state of the accounts, storage, versions and folders. The copied report never contains credentials,
//! e-mail addresses or the name of the Windows user.

use crate::{
    about::{SLINT_VERSION, runtime},
    app::App,
    display,
    strings::{tr, trf},
    ui::{self, DiagnosticsCommand, DiagnosticsView, DiagnosticsWindow},
    windows::{ShowOptions, WindowKind},
};
use mailmonitor_application::{accounts::AccountService, providers::MailProviderRegistry, sync::try_parse_last_error};
use mailmonitor_core::{
    accounts::{AccountConnectionState, AccountRuntimeStatus, AccountSettings},
    clock::Clock,
    providers::{ProviderCapabilities as Capability, ProviderErrorCategory},
    secrets::{SecretStore, SecretStoreAvailability, SecretStoreStatus},
    storage::MailboxCache,
};
use mailmonitor_infrastructure::paths::AppPaths;
use mailmonitor_platform::product;
use mailmonitor_security::{
    certificate::parse_certificate_rejection, redaction::redact, secrets::InMemorySecretStore, text::clean_single_line,
};
use slint::{ComponentHandle, ModelRc, StandardListViewItem, TableColumn};
use std::{
    cell::{Cell, RefCell},
    path::{Path, PathBuf},
    rc::Rc,
    sync::Arc,
};

ui::app_windows!(DiagnosticsWindow);

/// Texts of the table: resource key and width. The most useful facts come first.
const COLUMNS: [(&str, f32); 10] = [
    ("Diagnostics_Column_Account", 150.0),
    ("Diagnostics_Column_State", 110.0),
    ("Diagnostics_Column_LastError", 320.0),
    ("Diagnostics_Column_Failures", 90.0),
    ("Diagnostics_Column_Auth", 130.0),
    ("Diagnostics_Column_LastAttempt", 150.0),
    ("Diagnostics_Column_LastSuccess", 150.0),
    ("Diagnostics_Column_NextScheduled", 150.0),
    ("Diagnostics_Column_Capabilities", 400.0),
    ("Diagnostics_Column_Certificate", 400.0),
];
const FAILURES: usize = 3;

struct Environment {
    accounts: Arc<AccountService>,
    cache: Arc<dyn MailboxCache>,
    providers: Arc<MailProviderRegistry>,
    secrets: Arc<dyn SecretStore>,
    paths: Arc<AppPaths>,
    clock: Arc<dyn Clock>,
    operating_system: String,
}

/// Cells in the order of `COLUMNS`.
type AccountRow = [String; 10];

#[derive(Default)]
struct State {
    accounts: Vec<AccountRow>,
    system: String,
    cache: String,
    secrets: String,
    paths: String,
    status: &'static str,
}

struct DiagnosticsModel {
    env: Environment,
    state: RefCell<State>,
    busy: Cell<bool>,
    changed: RefCell<Option<Rc<dyn Fn()>>>,
}

fn yes_no(value: bool) -> &'static str {
    tr(if value { "Common_Yes" } else { "Common_No" })
}

/// The names of the abilities are technical terms and stay English.
fn capability_names(capabilities: Capability) -> String {
    const NAMES: [(Capability, &str); 17] = [
        (Capability::FOLDERS, "Folders"),
        (Capability::LABELS, "Labels"),
        (Capability::SERVER_READ_STATE, "ServerReadState"),
        (Capability::MARK_READ_UNREAD, "MarkReadUnread"),
        (Capability::FLAG_UNFLAG, "FlagUnflag"),
        (Capability::MOVE_TO_TRASH, "MoveToTrash"),
        (Capability::RESTORE_FROM_TRASH, "RestoreFromTrash"),
        (Capability::ARCHIVE, "Archive"),
        (Capability::REPORT_SPAM, "ReportSpam"),
        (Capability::MOVE_TO_FOLDER, "MoveToFolder"),
        (Capability::PERMANENT_DELETE, "PermanentDelete"),
        (Capability::HEADERS_ONLY_RETRIEVAL, "HeadersOnlyRetrieval"),
        (Capability::INCREMENTAL_SYNC, "IncrementalSync"),
        (Capability::PUSH_NOTIFICATIONS, "PushNotifications"),
        (Capability::RAW_MIME, "RawMime"),
        (Capability::EXACT_SIZE, "ExactSize"),
        (Capability::REPORTS_DELETIONS, "ReportsDeletions"),
    ];
    let names: Vec<_> = NAMES.iter().filter(|(c, _)| capabilities.has(*c)).map(|(_, name)| *name).collect();
    if names.is_empty() { tr("Common_None").into() } else { names.join(", ") }
}

/// Backend and availability, an explanation, and the technical (English) detail on its own line.
fn describe_secret_store(status: &SecretStoreStatus) -> String {
    let memory = status.backend_name == InMemorySecretStore::BACKEND_NAME;
    let backend = match status.backend_name.as_str() {
        InMemorySecretStore::BACKEND_NAME => tr("SecretStore_Backend_Memory").into(),
        "Windows DPAPI (current user)" => tr("SecretStore_Backend_Dpapi").into(),
        "unsupported platform" => tr("SecretStore_Backend_Unsupported").into(),
        other => clean_single_line(other, 100),
    };
    let (availability, explanation) = match status.availability {
        SecretStoreAvailability::Available => (tr("SecretStore_Available"), None),
        SecretStoreAvailability::Locked => (tr("SecretStore_Locked"), Some("SecretStore_Explain_Locked")),
        SecretStoreAvailability::Unavailable => (tr("SecretStore_Unavailable"), Some("SecretStore_Explain_Unavailable")),
    };
    let mut lines = vec![trf("Diagnostics_SecretStore", &[&backend, availability])];
    if memory {
        // Its detail only repeats the explanation.
        lines.push(tr("SecretStore_Explain_Memory").into());
        return lines.join("\n");
    }
    lines.extend(explanation.map(|key| tr(key).to_owned()));
    let detail = clean_single_line(status.detail.as_deref().unwrap_or_default(), 300);
    if !detail.is_empty() {
        lines.push(trf("Diagnostics_TechnicalDetail", &[&detail]));
    }
    lines.join("\n")
}

/// The certificate rejected by the last synchronization; empty when that did not fail because of a certificate.
fn rejected_certificate(last_error: Option<&str>) -> String {
    try_parse_last_error(last_error)
        .filter(|(category, _)| *category == ProviderErrorCategory::TlsFailure)
        .and_then(|(_, detail)| parse_certificate_rejection(&detail))
        .map(|c| trf("Diagnostics_Certificate", &[&c.subject, &c.issuer, &c.valid_from, &c.valid_to, &c.fingerprint]))
        .unwrap_or_default()
}

/// Folders whose path contains the name of the user.
fn user_folders() -> Vec<(PathBuf, &'static str)> {
    let variable = |name: &str| std::env::var_os(name).map(PathBuf::from);
    [
        (variable("LOCALAPPDATA"), "%LOCALAPPDATA%"),
        (variable("APPDATA"), "%APPDATA%"),
        (Some(std::env::temp_dir()), "%TEMP%"),
        (std::env::home_dir(), "%USERPROFILE%"),
    ]
    .into_iter()
    .filter_map(|(folder, name)| Some((folder?, name)))
    .collect()
}

/// Replaces user folders by their placeholders; the longest folder wins.
fn abbreviate_user_paths(text: &str, folders: &[(PathBuf, &str)]) -> String {
    let mut folders: Vec<_> = folders
        .iter()
        .map(|(folder, name)| (folder.to_string_lossy().trim_end_matches(['\\', '/']).to_ascii_lowercase(), *name))
        .filter(|(folder, _)| folder.len() > 3)
        .collect();
    folders.sort_by_key(|(folder, _)| std::cmp::Reverse(folder.len()));
    let mut text = text.to_owned();
    for (folder, name) in folders {
        // ASCII case folding keeps the positions of the bytes.
        let lower = text.to_ascii_lowercase();
        let (mut result, mut end) = (String::with_capacity(text.len()), 0);
        for (start, found) in lower.match_indices(&folder) {
            result += &text[end..start];
            result += name;
            end = start + found.len();
        }
        result += &text[end..];
        text = result;
    }
    text
}

impl DiagnosticsModel {
    fn new(env: Environment) -> Rc<Self> {
        Rc::new(Self { env, state: RefCell::default(), busy: Cell::new(false), changed: RefCell::default() })
    }

    fn notify(&self) {
        let changed = self.changed.borrow().clone();
        if let Some(changed) = changed {
            changed();
        }
    }

    fn capabilities(&self, account: &AccountSettings) -> Capability {
        match self.env.providers.acquire_provider(account) {
            Ok(lease) => lease.provider().capabilities(),
            Err(error) => {
                tracing::warn!(category = ?error.category, "Diagnostics: a provider is not available");
                Capability::NONE
            }
        }
    }

    async fn account_rows(&self) -> Result<Vec<AccountRow>, &'static str> {
        let mut rows = vec![];
        for account in self.env.accounts.get_accounts().await.map_err(|_| "accounts")? {
            let status = self.env.cache.get_status(account.id).await.map_err(|_| "account status")?;
            let status = status.unwrap_or_else(|| AccountRuntimeStatus::new(account.id));
            let error = status.last_error.as_deref();
            rows.push([
                clean_single_line(&account.display_name, 100),
                display::connection_state(if account.is_enabled { status.state } else { AccountConnectionState::Disabled })
                    .into(),
                display::account_error_with_detail(error),
                status.consecutive_failures.to_string(),
                display::authentication(status.authentication).into(),
                display::date_time(status.last_attempt_utc),
                display::date_time(status.last_success_utc),
                display::date_time(status.next_scheduled_utc),
                capability_names(self.capabilities(&account)),
                rejected_certificate(error),
            ]);
        }
        Ok(rows)
    }

    async fn refresh(&self) {
        if self.busy.replace(true) {
            return;
        }
        self.notify();
        let mut state = State::default();
        match self.account_rows().await {
            Ok(rows) => state.accounts = rows,
            Err(area) => {
                tracing::warn!(area, "Diagnostics: reading failed");
                state.status = tr("Diagnostics_LoadFailed");
            }
        }
        let paths = &self.env.paths;
        state.system = [
            trf("Diagnostics_AppVersion", &[product::PRODUCT_NAME, product::version()]),
            trf("Diagnostics_Os", &[&self.env.operating_system, product::architecture()]),
            trf("Diagnostics_Runtime", &[&runtime()]),
            format!("Slint: {SLINT_VERSION}"),
            trf("Diagnostics_Tray", &[yes_no(product::supports_tray_icon())]),
            trf("Diagnostics_Portable", &[yes_no(paths.is_portable())]),
        ]
        .join("\n");
        state.cache = match self.env.cache.statistics().await {
            Ok(s) => trf(
                "Diagnostics_Cache",
                &[
                    &s.message_count.to_string(),
                    &display::size(Some(s.database_size_bytes), false),
                    &s.schema_version.to_string(),
                    &s.sqlite_version,
                ],
            ),
            Err(_) => {
                tracing::warn!("Diagnostics: reading the cache statistics failed");
                tr("Diagnostics_Unavailable").into()
            }
        };
        state.secrets = describe_secret_store(&self.env.secrets.status().await);
        let line = |key: &str, folder: &Path| trf(key, &[&folder.to_string_lossy()]);
        state.paths = [
            line("Diagnostics_ConfigDir", paths.config_directory()),
            line("Diagnostics_DataDir", paths.data_directory()),
            line("Diagnostics_LogDir", paths.log_directory()),
        ]
        .join("\n");
        *self.state.borrow_mut() = state;
        self.busy.set(false);
        self.notify();
    }

    fn sort(&self, column: usize, descending: bool) {
        self.state.borrow_mut().accounts.sort_by(|a, b| {
            let order = if column == FAILURES {
                a[column].parse::<i64>().unwrap_or(0).cmp(&b[column].parse().unwrap_or(0))
            } else {
                a[column].to_lowercase().cmp(&b[column].to_lowercase())
            };
            if descending { order.reverse() } else { order }
        });
        self.notify();
    }

    /// Everything shown, before personal data is removed.
    fn report(&self) -> String {
        let state = self.state.borrow();
        let header = trf("Diagnostics_ReportHeader", &[product::PRODUCT_NAME, &self.env.clock.now_utc().to_rfc3339()]);
        let mut report = format!("{header}\n{}\n\n{}\n{}\n\n", state.system, state.cache, state.secrets);
        for row in &state.accounts {
            let [name, connection, error, failures, authentication, attempt, success, next, capabilities, certificate] = row;
            let title = |column: usize| tr(COLUMNS[column].0);
            report += &format!("[{name}] {connection}; {authentication}\n");
            report += &format!("  {}: {attempt}; {}: {success}; {}: {next}\n", title(5), title(6), title(7));
            report += &format!("  {}: {failures}; {}: {error}\n", title(FAILURES), title(2));
            report += &format!("  {}: {capabilities}\n", title(8));
            if !certificate.is_empty() {
                report += &format!("  {certificate}\n");
            }
        }
        report + "\n" + &state.paths + "\n"
    }

    fn sanitized_report(&self) -> String {
        redact(&abbreviate_user_paths(&self.report(), &user_folders())).replace('\n', "\r\n")
    }

    fn copy(&self, clipboard: impl FnOnce(&str) -> Result<(), String>) {
        let status = match clipboard(&self.sanitized_report()) {
            Ok(()) => "Diagnostics_Copied",
            Err(error) => {
                tracing::warn!(error, "The diagnostics report could not be copied");
                "Status_ClipboardFailed"
            }
        };
        self.state.borrow_mut().status = tr(status);
        self.notify();
    }
}

fn create_window() -> Result<DiagnosticsWindow, slint::PlatformError> {
    let window = DiagnosticsWindow::new()?;
    let column = |(key, width): (&str, f32)| {
        let mut column = TableColumn::default();
        column.title = tr(key).into();
        column.min_width = width;
        column
    };
    window.set_columns(ui::model(COLUMNS.map(column).to_vec()));
    Ok(window)
}

fn render(model: &DiagnosticsModel, window: &DiagnosticsWindow) {
    let state = model.state.borrow();
    window.set_view(DiagnosticsView {
        system: state.system.as_str().into(),
        cache: state.cache.as_str().into(),
        secrets: state.secrets.as_str().into(),
        paths: state.paths.as_str().into(),
        status: state.status.into(),
        busy: model.busy.get(),
    });
    let cells = |row: &AccountRow| -> ModelRc<StandardListViewItem> {
        ui::model(row.iter().map(|text| StandardListViewItem::from(text.as_str())).collect())
    };
    window.set_rows(ui::model(state.accounts.iter().map(cells).collect()));
}

fn connect(model: &Rc<DiagnosticsModel>, window: &DiagnosticsWindow) {
    let (weak_model, weak) = (Rc::downgrade(model), window.as_weak());
    *model.changed.borrow_mut() = Some(Rc::new(move || {
        if let (Some(model), Some(window)) = (weak_model.upgrade(), weak.upgrade()) {
            render(&model, &window);
        }
    }));
    let sorting = model.clone();
    window.on_sort(move |column, descending| sorting.sort(column as usize, descending));
}

/// Shows the diagnostics (one window at most). Returns while it is open.
pub async fn show(app: &Rc<App>) {
    if app.windows.activate(WindowKind::Diagnostics) {
        return;
    }
    let window = match create_window() {
        Ok(window) => window,
        Err(error) => {
            tracing::error!(%error, "The diagnostics window could not be created");
            return app.notify(tr("Diagnostics_Title"), tr("Notify_WindowFailed"), true);
        }
    };
    let services = &app.services;
    let model = DiagnosticsModel::new(Environment {
        accounts: services.accounts.clone(),
        cache: services.cache.clone(),
        providers: services.providers.clone(),
        secrets: services.secrets.clone(),
        paths: services.infrastructure.paths.clone(),
        clock: services.clock.clone(),
        operating_system: product::operating_system(),
    });
    connect(&model, &window);
    let id = app.windows.show(&window, ShowOptions { kind: Some(WindowKind::Diagnostics), ..Default::default() });
    let (commands, windows, dialogs) = (model.clone(), Rc::downgrade(&app.windows), app.dialogs.clone());
    window.on_command(move |command| match command {
        DiagnosticsCommand::Refresh => {
            let model = commands.clone();
            ui::spawn(async move { model.refresh().await });
        }
        DiagnosticsCommand::Copy => commands.copy(|text| dialogs.copy_text(text)),
        DiagnosticsCommand::Done => {
            if let Some(windows) = windows.upgrade() {
                windows.close(id);
            }
        }
    });
    drop(window);
    model.refresh().await;
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{
        account_form::testing::{Fixture, imap_account, tls_detail},
        strings::{Language, test_language},
    };
    use mailmonitor_core::{
        accounts::{AccountId, MailProtocol},
        clock::SystemClock,
    };
    use mailmonitor_providers::MockProviderFactory;

    fn model(fixture: &Fixture) -> Rc<DiagnosticsModel> {
        let clock = Arc::new(SystemClock);
        DiagnosticsModel::new(Environment {
            accounts: fixture.accounts.clone(),
            cache: fixture.infrastructure.cache.clone(),
            providers: Arc::new(MailProviderRegistry::new(vec![Arc::new(MockProviderFactory::new(
                clock.clone(),
                Default::default(),
            ))])),
            secrets: fixture.secrets.clone(),
            paths: fixture.infrastructure.paths.clone(),
            clock,
            operating_system: "TestOS".into(),
        })
    }

    async fn add(fixture: &Fixture, mut account: AccountSettings, name: &str, failures: i32, error: &str) {
        account.id = AccountId::new_random();
        account.display_name = name.into();
        let account = fixture.accounts.add(account, &Default::default()).await.unwrap();
        let status = AccountRuntimeStatus {
            state: AccountConnectionState::Error,
            last_error: Some(error.into()),
            consecutive_failures: failures,
            ..AccountRuntimeStatus::new(account.id)
        };
        fixture.infrastructure.cache.set_status(&status).await.unwrap();
    }

    fn mock_account() -> AccountSettings {
        AccountSettings::new(AccountId::default(), "", MailProtocol::Mock)
    }

    #[tokio::test]
    async fn the_copied_report_is_redacted() {
        let _language = test_language(Language::English);
        let fixture = Fixture::new();
        let error = "AuthenticationFailed: password=hunter2 rejected for alice.private@example.com";
        add(&fixture, mock_account(), "alice.private@example.com", 3, error).await;
        let model = model(&fixture);
        model.refresh().await;
        {
            let state = model.state.borrow();
            assert_eq!(state.accounts.len(), 1);
            assert_eq!(state.accounts[0][FAILURES], "3");
            assert!(state.accounts[0][8].contains("MarkReadUnread"), "{}", state.accounts[0][8]);
            assert!(state.cache.contains("SQLite 3."), "{}", state.cache);
            assert!(state.system.contains("Rust 1."), "{}", state.system);
            let data = fixture.infrastructure.paths.data_directory().to_string_lossy().into_owned();
            assert!(state.paths.contains(&data));
        }
        let copied = RefCell::new(String::new());
        model.copy(|text| {
            *copied.borrow_mut() = text.into();
            Ok(())
        });
        let copied = copied.into_inner().to_lowercase();
        assert!(copied.contains("testos") && !copied.contains("hunter2") && !copied.contains("alice.private@example.com"));
        // The folders of the test are below the profile of the user.
        assert!(copied.contains("%temp%"), "{copied}");
        for (folder, _) in user_folders() {
            assert!(!copied.contains(folder.to_string_lossy().trim_end_matches('\\').to_lowercase().as_str()));
        }
        assert_eq!(model.state.borrow().status, tr("Diagnostics_Copied"));
        model.copy(|_| Err("busy".into()));
        assert_eq!(model.state.borrow().status, tr("Status_ClipboardFailed"));
    }

    #[tokio::test]
    async fn the_last_error_is_a_localized_category_with_its_detail() {
        let _language = test_language(Language::Czech);
        let fixture = Fixture::new();
        add(&fixture, imap_account(), "Práce", 1, "Network: Connection reset by peer.").await;
        add(&fixture, imap_account(), "Domov", 12, &format!("TlsFailure: {}", tls_detail())).await;
        let model = model(&fixture);
        model.refresh().await;
        let rows = model.state.borrow().accounts.clone();
        assert!(rows[0][2].starts_with(tr("Error_Category_Network")) && rows[0][2].contains("Connection reset by peer."));
        assert!(!rows[0][2].contains("Network:"));
        assert_eq!(rows[0][8], tr("Common_None"), "no provider for this account");
        assert!(
            rows[0][9].is_empty() && rows[1][9].contains("CN=imap.example.com") && rows[1][9].contains("AB:AB"),
            "{}",
            rows[1][9]
        );
        assert!(!model.report().contains(" diagnostics ("));

        model.sort(FAILURES, true);
        assert_eq!(model.state.borrow().accounts[0][0], "Domov");
        model.sort(FAILURES, false);
        assert_eq!(model.state.borrow().accounts[0][0], "Práce");
    }

    #[test]
    fn the_secret_store_is_described_in_the_language_of_the_user() {
        let _language = test_language(Language::Czech);
        let describe = |availability, backend: &str, detail: Option<&str>| {
            describe_secret_store(&SecretStoreStatus {
                availability,
                backend_name: backend.into(),
                detail: detail.map(Into::into),
            })
        };
        use SecretStoreAvailability::*;
        assert_eq!(
            describe(Available, InMemorySecretStore::BACKEND_NAME, Some("Secrets are kept in memory only.")),
            "Úložiště tajných údajů: jen v paměti (neukládá se) – dostupné.\nHesla jsou jen v paměti a po ukončení aplikace se ztratí."
        );
        let broken =
            describe(Unavailable, "Secret Service (libsecret)", Some("The storage self-test failed (IOException).\u{202e}"));
        assert_eq!(
            broken.lines().collect::<Vec<_>>(),
            [
                "Úložiště tajných údajů: Secret Service (libsecret) – nedostupné.",
                tr("SecretStore_Explain_Unavailable"),
                "Technické podrobnosti: The storage self-test failed (IOException).",
            ]
        );
        assert_eq!(
            describe(Available, "Windows DPAPI (current user)", None),
            "Úložiště tajných údajů: Windows DPAPI (aktuální uživatel) – dostupné."
        );
    }

    #[test]
    fn user_folders_are_replaced_by_the_most_specific_placeholder() {
        let text = "Data: C:\\Users\\Jan.Novak\\AppData\\Local\\MailMonitor\nDocs: c:\\users\\jan.novak\\Documents – žluťoučký";
        let folders = [
            (PathBuf::from(r"C:\Users\jan.novak"), "%USERPROFILE%"),
            (PathBuf::from(r"C:\Users\jan.novak\AppData\Local\"), "%LOCALAPPDATA%"),
        ];
        assert_eq!(
            abbreviate_user_paths(text, &folders),
            "Data: %LOCALAPPDATA%\\MailMonitor\nDocs: %USERPROFILE%\\Documents – žluťoučký"
        );
        assert_eq!(abbreviate_user_paths(text, &[(PathBuf::from(r"C:\"), "%TEMP%")]), text);
    }

    #[tokio::test]
    #[ignore = "writes pictures"]
    async fn pictures() {
        crate::shots::prepare();
        for (language, suffix) in [(Language::English, "en"), (Language::Czech, "cs")] {
            let _language = test_language(language);
            let fixture = Fixture::new();
            add(&fixture, mock_account(), "Demo", 0, "").await;
            add(&fixture, imap_account(), "Personal", 3, "Network: Connection reset by peer while reading the greeting.").await;
            add(&fixture, imap_account(), "Work", 12, &format!("TlsFailure: {}", tls_detail())).await;
            let model = model(&fixture);
            let window = create_window().unwrap();
            connect(&model, &window);
            model.refresh().await;
            crate::shots::take(&window, &format!("diagnostics-normal-{suffix}"), 960, 620);
            model.copy(|_| Ok(()));
            crate::shots::take(&window, &format!("diagnostics-small-{suffix}"), 600, 420);
            window.hide().unwrap();
        }
    }
}
