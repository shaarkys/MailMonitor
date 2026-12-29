//! Import from PopMan or Thunderbird: choose a source, check the preview, import, see the result. Nothing is written before
//! "Import"; passwords are never imported and rules arrive in simulation mode.

use crate::{
    app::App,
    display,
    host::LocalFuture,
    strings::{find, tr, trf},
    ui::{
        self, IconKey, ImportAccountItem, ImportCommand, ImportLocationItem, ImportNoticeItem, ImportPage, ImportRuleItem,
        ImportView, ImportWindow, Tone,
    },
    windows::{ShowOptions, WindowKind},
};
use async_trait::async_trait;
use mailmonitor_application::{accounts::validator::validate, configuration::ConfigurationWriteGate};
use mailmonitor_core::{
    accounts::{AccountSettings, AuthenticationKind, palette},
    clock::Clock,
    configuration::{AppConfiguration, ConfigurationError, ConfigurationStore},
    import::*,
};
use mailmonitor_infrastructure::Infrastructure;
use mailmonitor_security::text::clean_single_line;
use mailmonitor_setup::{
    discovery::EmbeddedPresetCatalog,
    import::{ConfigurationEditor, ConfigurationImportTarget, DefaultImportService, system_import_service},
};
use slint::{ComponentHandle, Model};
use std::{
    cell::{Cell, RefCell},
    collections::HashSet,
    future::Future,
    path::PathBuf,
    rc::Rc,
    sync::Arc,
};
use tokio_util::sync::CancellationToken;

ui::app_windows!(ImportWindow);

type AppliedAction = Box<dyn Fn(&ImportResult) -> LocalFuture<()>>;

struct Environment {
    service: Arc<dyn ImportService>,
    /// Asks for `PopMan.ini` or the folder of a Thunderbird profile.
    pick: Box<dyn Fn() -> LocalFuture<Option<PathBuf>>>,
    /// Colours of the existing accounts.
    used_colors: Box<dyn Fn() -> LocalFuture<Vec<Option<String>>>>,
    /// The configuration has changed.
    applied: AppliedAction,
}

struct Account {
    draft: ImportedAccountDraft,
    selected: bool,
    use_alternative: bool,
}

struct Rule {
    draft: ImportedRuleDraft,
    selected: bool,
}

struct Outcome {
    summary: String,
    attention: Vec<String>,
    notices: Vec<ImportNotice>,
}

struct State {
    page: ImportPage,
    busy: bool,
    status: &'static str,
    error: String,
    locations: Vec<ImportSourceLocation>,
    location: Option<usize>,
    discovered: bool,
    discovery_notices: Vec<ImportNotice>,
    plan: Option<ImportPlan>,
    accounts: Vec<Account>,
    rules: Vec<Rule>,
    apply_general: bool,
    outcome: Option<Outcome>,
    /// Counts changes of the lists; the window replaces its lists only then.
    revision: u32,
}

struct ImportModel {
    env: Environment,
    source: ImportSourceKind,
    cancel: CancellationToken,
    state: RefCell<State>,
    changed: RefCell<Option<Rc<dyn Fn()>>>,
}

/// Text of the code, then the shortened argument and the line of the source.
fn notice_text(notice: &ImportNotice) -> String {
    let mut text =
        find(&format!("Import_Notice_{}", notice.code.as_str())).unwrap_or_else(|| tr("Import_Notice_Other")).to_owned();
    let argument = clean_single_line(notice.argument.as_deref().unwrap_or_default(), 80);
    if !argument.is_empty() {
        text = trf("Import_Notice_WithArgument", &[&text, &argument]);
    }
    match notice.line {
        Some(line) if line > 0 => trf("Import_Notice_WithLine", &[&text, &line.to_string()]),
        _ => text,
    }
}

fn notice_item(text: String, severity: ImportNoticeSeverity) -> ImportNoticeItem {
    let (icon, tone) = match severity {
        ImportNoticeSeverity::Info => (IconKey::Info, Tone::Muted),
        ImportNoticeSeverity::Warning => (IconKey::Warning, Tone::Warning),
        ImportNoticeSeverity::Error => (IconKey::Error, Tone::Error),
    };
    ImportNoticeItem { text: text.into(), icon, tone }
}

/// The most severe first, each text once.
fn notice_items<'a>(notices: impl IntoIterator<Item = &'a ImportNotice>) -> Vec<ImportNoticeItem> {
    let mut notices: Vec<_> = notices.into_iter().collect();
    notices.sort_by_key(|n| std::cmp::Reverse(n.severity));
    let mut seen = HashSet::new();
    notices
        .into_iter()
        .map(|n| (notice_text(n), n.severity))
        .filter(|(text, _)| seen.insert(text.clone()))
        .map(|(text, severity)| notice_item(text, severity))
        .collect()
}

fn location_item(location: &ImportSourceLocation) -> ImportLocationItem {
    let kind = tr(match location.kind {
        ImportLocationKind::PopManIniFile => "Import_Location_PopManIni",
        ImportLocationKind::PopManProgramFolder => "Import_Location_PopManFolder",
        ImportLocationKind::PopManRegistry => "Import_Location_PopManRegistry",
        ImportLocationKind::PopManDataFolder => "Import_Location_PopManDataFolder",
        ImportLocationKind::ThunderbirdProfile => "Import_Location_ThunderbirdProfile",
    });
    let label = clean_single_line(location.label.as_deref().unwrap_or_default(), 80);
    let mut title = if label.is_empty() { kind.to_owned() } else { trf("Import_Location_Labelled", &[kind, &label]) };
    if location.is_default {
        title = trf("Import_Location_Default", &[&title]);
    }
    let path =
        location.path.as_ref().or(location.data_folder.as_ref()).filter(|_| location.kind != ImportLocationKind::PopManRegistry);
    let path = path.map(|p| clean_single_line(&p.to_string_lossy(), 260)).unwrap_or_default();
    ImportLocationItem { title: title.into(), path: path.into() }
}

fn caption(settings: &AccountSettings) -> String {
    let protocol = display::protocol(settings.protocol);
    match &settings.server {
        Some(server) => {
            let address = format!("{}:{}", clean_single_line(&server.host, 120), server.port);
            trf("Import_Account_Caption", &[protocol, &address, display::transport_security(server.security)])
        }
        None => protocol.into(),
    }
}

fn alternative_text(primary: &AccountSettings, alternative: &AccountSettings) -> String {
    let kind = alternative.authentication.kind;
    if kind != primary.authentication.kind && kind == AuthenticationKind::Password {
        return trf("Import_Alternative_Password", &[display::protocol(alternative.protocol)]);
    }
    match &alternative.server {
        Some(server) => {
            trf("Import_Alternative_Server", &[display::transport_security(server.security), &server.port.to_string()])
        }
        None => tr("Import_Alternative_Other").into(),
    }
}

fn account_item(account: &Account) -> ImportAccountItem {
    let draft = &account.draft;
    ImportAccountItem {
        name: clean_single_line(&draft.settings.display_name, 120).into(),
        caption: caption(&draft.settings).into(),
        needs_password: draft.requires_password,
        needs_sign_in: draft.requires_sign_in,
        upgraded: draft.security_upgraded,
        duplicate: draft.status == ImportItemStatus::Duplicate,
        review: draft.status == ImportItemStatus::NeedsReview,
        alternative: draft.alternative.as_ref().map(|a| alternative_text(&draft.settings, a)).unwrap_or_default().into(),
        notices: ui::model(notice_items(&draft.notices)),
        selected: account.selected,
        use_alternative: account.use_alternative,
    }
}

fn rule_item(rule: &Rule) -> ImportRuleItem {
    ImportRuleItem {
        name: clean_single_line(&rule.draft.rule.name, 120).into(),
        duplicate: rule.draft.status == ImportItemStatus::Duplicate,
        notices: ui::model(notice_items(&rule.draft.notices)),
        selected: rule.selected,
    }
}

/// Gives the selected accounts without a colour the least used palette colour; a colour from the source is kept.
fn assign_colors(plan: &mut ImportPlan, selected: &HashSet<String>, mut used: Vec<Option<String>>) {
    used.extend(plan.accounts.iter().filter(|d| d.settings.color.is_some()).map(|d| d.settings.color.clone()));
    for draft in plan.accounts.iter_mut().filter(|d| d.settings.color.is_none() && selected.contains(&d.item_id)) {
        let color = palette::next_color(used.iter().map(Option::as_deref)).to_owned();
        used.push(Some(color.clone()));
        if let Some(alternative) = &mut draft.alternative {
            alternative.color.get_or_insert_with(|| color.clone());
        }
        draft.settings.color = Some(color);
    }
}

/// Reading files must not block the user interface.
async fn background<T: Send + 'static>(
    work: impl Future<Output = Result<T, ImportError>> + Send + 'static,
) -> Result<T, ImportError> {
    tokio::spawn(work).await.unwrap_or_else(|error| Err(ImportError::Configuration(error.to_string())))
}

/// `pattern` with the localized reason; the technical message goes nowhere because it is English.
fn error_text(pattern: &str, error: &ImportError) -> String {
    let reason = match error {
        ImportError::Source { code, .. } => notice_text(&ImportNotice::error(*code)),
        _ => tr("Import_Notice_Other").into(),
    };
    trf(pattern, &[&reason])
}

fn log_failure(step: &str, error: &ImportError) {
    let code = match error {
        ImportError::Source { code, .. } => code.as_str(),
        ImportError::SourceChanged => "SourceChanged",
        ImportError::Validation(_) => "Validation",
        ImportError::Configuration(_) => "Configuration",
        ImportError::Cancelled => "Cancelled",
    };
    tracing::warn!(step, code, "The import failed");
}

impl ImportModel {
    fn new(env: Environment, source: ImportSourceKind) -> Rc<Self> {
        let state = State {
            page: ImportPage::Source,
            busy: false,
            status: "",
            error: String::new(),
            locations: vec![],
            location: None,
            discovered: false,
            discovery_notices: vec![],
            plan: None,
            accounts: vec![],
            rules: vec![],
            apply_general: false,
            outcome: None,
            revision: 1,
        };
        Rc::new(Self { env, source, cancel: CancellationToken::new(), state: RefCell::new(state), changed: RefCell::default() })
    }

    fn change<T>(&self, change: impl FnOnce(&mut State) -> T) -> T {
        let result = change(&mut self.state.borrow_mut());
        let changed = self.changed.borrow().clone();
        if let Some(changed) = changed {
            changed();
        }
        result
    }

    fn begin(&self, status: &'static str) {
        self.change(|s| {
            s.busy = true;
            s.status = tr(status);
            s.error.clear();
        });
    }

    fn can_next(state: &State) -> bool {
        !state.busy && (state.page != ImportPage::Source || state.location.is_some())
    }

    async fn discover(&self) {
        self.begin("Import_Discovering");
        let (service, cancel) = (self.env.service.clone(), self.cancel.clone());
        let found = background(async move { service.discover(&cancel).await }).await;
        self.change(|s| {
            s.busy = false;
            s.discovered = true;
            s.revision += 1;
            match found {
                Ok(found) => {
                    s.discovery_notices = found.notices;
                    let mut own: Vec<_> = found.candidates.into_iter().filter(|c| c.source == self.source).collect();
                    own.sort_by_key(|c| !c.is_default);
                    s.discovery_notices.extend(own.iter().flat_map(|c| c.notices.clone()));
                    tracing::info!(source = %self.source, count = own.len(), "Import sources found");
                    s.location = (!own.is_empty()).then_some(0);
                    s.locations = own;
                }
                Err(ImportError::Cancelled) => {}
                Err(error) => {
                    log_failure("discovery", &error);
                    s.error = tr("Import_Error_Discovery").into();
                }
            }
        });
    }

    async fn browse(&self) {
        if self.state.borrow().busy || self.state.borrow().page != ImportPage::Source {
            return;
        }
        let Some(path) = (self.env.pick)().await else { return };
        let mut location = match self.source {
            ImportSourceKind::PopMan => ImportSourceLocation::pop_man_ini_file(path),
            ImportSourceKind::Thunderbird => ImportSourceLocation::thunderbird_profile(path),
        };
        location.label = Some(tr("Import_Location_Chosen").into());
        self.change(|s| {
            s.locations.push(location);
            s.location = Some(s.locations.len() - 1);
            s.error.clear();
            s.revision += 1;
        });
    }

    /// Continues to the next page; true when the window should close.
    async fn next(&self) -> bool {
        let page = {
            let state = self.state.borrow();
            if !Self::can_next(&state) {
                return false;
            }
            state.page
        };
        match page {
            ImportPage::Source => self.read().await,
            ImportPage::Preview => self.apply().await,
            ImportPage::Result => return true,
        }
        false
    }

    fn back(&self) {
        self.change(|s| {
            if s.page == ImportPage::Preview && !s.busy {
                s.error.clear();
                s.page = ImportPage::Source;
            }
        });
    }

    /// Reads the selected source into a preview. Nothing is written.
    async fn read(&self) {
        let location = {
            let state = self.state.borrow();
            state.location.and_then(|i| state.locations.get(i)).cloned()
        };
        let Some(location) = location else { return };
        self.begin("Import_Reading");
        let (service, cancel) = (self.env.service.clone(), self.cancel.clone());
        let plan = background(async move { service.read(&location, &ImportReadOptions::default(), &cancel).await }).await;
        self.change(|s| {
            s.busy = false;
            match plan {
                Ok(plan) => {
                    tracing::info!(source = %self.source, accounts = plan.accounts.len(), rules = plan.rules.len(), "Import preview shown");
                    let account = |d: &ImportedAccountDraft| Account {
                        draft: d.clone(),
                        selected: d.is_selected_by_default(),
                        use_alternative: false,
                    };
                    s.accounts = plan.accounts.iter().map(account).collect();
                    s.rules =
                        plan.rules.iter().map(|d| Rule { draft: d.clone(), selected: d.is_selected_by_default() }).collect();
                    s.apply_general = plan.general_settings.as_ref().is_some_and(ImportedGeneralSettings::has_changes);
                    s.plan = Some(plan);
                    s.page = ImportPage::Preview;
                    s.revision += 1;
                }
                Err(ImportError::Cancelled) => {}
                Err(error) => {
                    log_failure("read", &error);
                    s.error = error_text("Import_Error_Read", &error);
                }
            }
        });
    }

    fn selection(&self) -> ImportSelection {
        let state = self.state.borrow();
        let accounts = || state.accounts.iter().filter(|a| a.selected);
        let rules = || state.rules.iter().filter(|r| r.selected);
        // A selected duplicate means "add it anyway".
        let duplicates = accounts()
            .filter(|a| a.draft.status == ImportItemStatus::Duplicate)
            .map(|a| &a.draft.item_id)
            .chain(rules().filter(|r| r.draft.status == ImportItemStatus::Duplicate).map(|r| &r.draft.item_id));
        ImportSelection {
            account_item_ids: accounts().map(|a| a.draft.item_id.clone()).collect(),
            use_alternative_for: accounts()
                .filter(|a| a.use_alternative && a.draft.alternative.is_some())
                .map(|a| a.draft.item_id.clone())
                .collect(),
            rule_item_ids: rules().map(|r| r.draft.item_id.clone()).collect(),
            apply_general_settings: state.apply_general,
            duplicate_actions: duplicates.map(|id| (id.clone(), ImportDuplicateAction::AddAsNew)).collect(),
        }
    }

    async fn apply(&self) {
        let Some(mut plan) = self.state.borrow().plan.clone() else { return };
        let selection = self.selection();
        if selection.account_item_ids.is_empty() && selection.rule_item_ids.is_empty() && !selection.apply_general_settings {
            return self.change(|s| s.error = tr("Import_Error_NothingSelected").into());
        }
        self.begin("Import_Applying");
        assign_colors(&mut plan, &selection.account_item_ids, (self.env.used_colors)().await);
        let (service, cancel) = (self.env.service.clone(), self.cancel.clone());
        let work = {
            let (plan, selection) = (plan.clone(), selection.clone());
            background(async move { service.apply(&plan, &selection, &cancel).await })
        };
        let result = work.await;
        if let Ok(result) = &result {
            tracing::info!(
                source = %self.source,
                accounts = result.imported_account_count(),
                rules = result.imported_rule_count(),
                "Import applied"
            );
            // Also when the window was closed meanwhile: the configuration has changed.
            (self.env.applied)(result).await;
        }
        self.change(|s| {
            s.busy = false;
            match result {
                Ok(result) => {
                    s.outcome = Some(outcome(&plan, &selection, &result));
                    s.page = ImportPage::Result;
                    s.revision += 1;
                }
                Err(ImportError::Cancelled) => {}
                Err(ImportError::SourceChanged) => {
                    s.error = tr("Import_Error_SourceChanged").into();
                    s.page = ImportPage::Source;
                }
                Err(error) => {
                    log_failure("apply", &error);
                    s.error = error_text("Import_Error_Apply", &error);
                }
            }
        });
    }
}

fn outcome(plan: &ImportPlan, selection: &ImportSelection, result: &ImportResult) -> Outcome {
    let items = || result.accounts.iter().chain(&result.rules);
    let skipped =
        items().filter(|i| matches!(i.outcome, ImportItemOutcome::SkippedDuplicate | ImportItemOutcome::Invalid)).count();
    let counts = [result.imported_account_count(), result.imported_rule_count(), skipped].map(|n| n.to_string());
    let mut summary = trf("Import_Result_Summary", &[&counts[0], &counts[1], &counts[2]]);
    if result.general_settings_applied {
        summary = format!("{summary} {}", tr("Import_Result_SettingsApplied"));
    }
    let attention = result.accounts.iter().filter(|a| a.outcome == ImportItemOutcome::Imported).filter_map(|item| {
        let draft = plan.accounts.iter().find(|d| d.item_id == item.item_id)?;
        let alternative = draft.alternative.as_ref().filter(|_| selection.use_alternative_for.contains(&item.item_id));
        let settings = alternative.unwrap_or(&draft.settings);
        let key = match settings.authentication.kind {
            AuthenticationKind::OAuth2 => "Import_Result_NeedsSignIn",
            AuthenticationKind::Password | AuthenticationKind::AppPassword => "Import_Result_NeedsPassword",
            AuthenticationKind::None => return None,
        };
        Some(trf(key, &[&clean_single_line(&settings.display_name, 120)]))
    });
    let invalid = items().filter(|i| i.outcome == ImportItemOutcome::Invalid).flat_map(|i| &i.notices);
    Outcome { summary, attention: attention.collect(), notices: result.notices.iter().chain(invalid).cloned().collect() }
}

fn render(model: &ImportModel, window: &ImportWindow, shown: &Cell<u32>) {
    let state = model.state.borrow();
    let pop_man = model.source == ImportSourceKind::PopMan;
    let text = |pop_man_key, thunderbird_key| tr(if pop_man { pop_man_key } else { thunderbird_key }).into();
    let (step, next) = match state.page {
        ImportPage::Source => ("1", "Import_Next"),
        ImportPage::Preview => ("2", "Import_Apply"),
        ImportPage::Result => ("3", "Common_Close"),
    };
    if shown.replace(state.revision) != state.revision {
        window.set_locations(ui::model(state.locations.iter().map(location_item).collect()));
        window.set_discovery_notices(ui::model(notice_items(&state.discovery_notices)));
        window.set_accounts(ui::model(state.accounts.iter().map(account_item).collect()));
        window.set_rules(ui::model(state.rules.iter().map(rule_item).collect()));
        window.set_apply_settings(state.apply_general);
        if let Some(plan) = &state.plan {
            window.set_plan_notices(ui::model(notice_items(&plan.notices)));
            window.set_settings_notices(ui::model(notice_items(plan.general_settings.iter().flat_map(|g| &g.notices))));
            let unsupported = |item: &ImportUnsupportedItem| {
                let text = trf("Import_Unsupported_Item", &[&clean_single_line(&item.name, 80), &notice_text(&item.reason)]);
                notice_item(text, item.reason.severity)
            };
            window.set_unsupported(ui::model(plan.unsupported.iter().map(unsupported).collect()));
        }
        if let Some(outcome) = &state.outcome {
            window.set_attention(ui::texts(&outcome.attention));
            window.set_result_notices(ui::model(notice_items(&outcome.notices)));
        }
    }
    window.set_view(ImportView {
        page: state.page,
        title: text("Import_Title_PopMan", "Import_Title_Thunderbird"),
        source_title: text("Import_Source_PopManTitle", "Import_Source_ThunderbirdTitle"),
        source_help: text("Import_Source_PopManHelp", "Import_Source_ThunderbirdHelp"),
        step: trf("Import_Step", &[step, "3"]).into(),
        next: tr(next).into(),
        can_next: ImportModel::can_next(&state),
        busy: state.busy,
        status: state.status.into(),
        error: state.error.as_str().into(),
        location: state.location.map_or(-1, |i| i as i32),
        no_locations: state.discovered && state.locations.is_empty(),
        has_settings: state.plan.as_ref().and_then(|p| p.general_settings.as_ref()).is_some_and(|g| g.has_changes()),
        summary: state.outcome.as_ref().map(|o| o.summary.as_str()).unwrap_or_default().into(),
    });
}

/// `close(true)` closes the window and opens the accounts.
fn connect(model: &Rc<ImportModel>, window: &ImportWindow, close: Rc<dyn Fn(bool)>) {
    let (weak_model, weak, shown) = (Rc::downgrade(model), window.as_weak(), Cell::new(0));
    *model.changed.borrow_mut() = Some(Rc::new(move || {
        if let (Some(model), Some(window)) = (weak_model.upgrade(), weak.upgrade()) {
            render(&model, &window, &shown);
        }
    }));
    let commands = model.clone();
    window.on_command(move |command| match command {
        ImportCommand::Browse => {
            let model = commands.clone();
            ui::spawn(async move { model.browse().await });
        }
        ImportCommand::Next => {
            let (model, close) = (commands.clone(), close.clone());
            ui::spawn(async move {
                if model.next().await {
                    close(false);
                }
            });
        }
        ImportCommand::Back => commands.back(),
        ImportCommand::OpenAccounts => close(true),
        ImportCommand::Cancel => close(false),
    });
    let choosing = model.clone();
    window.on_choose_location(move |index| {
        choosing.change(|s| {
            if !s.busy && (index as usize) < s.locations.len() {
                s.location = Some(index as usize);
            }
        });
    });
    let (selecting, weak) = (model.clone(), window.as_weak());
    window.on_select_account(move |index, on| {
        let mut state = selecting.state.borrow_mut();
        let (Some(account), Some(window)) = (state.accounts.get_mut(index as usize), weak.upgrade()) else { return };
        account.selected = on;
        // The alternative connection can be chosen only for a selected account.
        window.get_accounts().set_row_data(index as usize, account_item(account));
    });
    let selecting = model.clone();
    window.on_select_alternative(move |index, on| {
        if let Some(account) = selecting.state.borrow_mut().accounts.get_mut(index as usize) {
            account.use_alternative = on;
        }
    });
    let selecting = model.clone();
    window.on_select_rule(move |index, on| {
        if let Some(rule) = selecting.state.borrow_mut().rules.get_mut(index as usize) {
            rule.selected = on;
        }
    });
    let selecting = model.clone();
    window.on_select_settings(move |on| selecting.state.borrow_mut().apply_general = on);
}

/// Changes the settings file under the gate that all writers of the program share.
struct GatedEditor {
    store: Arc<dyn ConfigurationStore>,
    gate: Arc<ConfigurationWriteGate>,
}

#[async_trait]
impl ConfigurationEditor for GatedEditor {
    async fn load(&self) -> Result<AppConfiguration, ConfigurationError> {
        self.store.load().await
    }
    async fn update(&self, change: &mut (dyn FnMut(&mut AppConfiguration) -> bool + Send)) -> Result<(), ConfigurationError> {
        let _guard = self.gate.wait(&CancellationToken::new()).await.map_err(|e| ConfigurationError::Io(e.to_string()))?;
        let mut configuration = self.store.load().await?;
        if change(&mut configuration) { self.store.save(&configuration).await } else { Ok(()) }
    }
}

fn import_service(
    infrastructure: &Infrastructure,
    gate: Arc<ConfigurationWriteGate>,
    clock: Arc<dyn Clock>,
    committed: impl Fn() + Send + Sync + 'static,
) -> Result<DefaultImportService, String> {
    let editor = GatedEditor { store: infrastructure.configuration.clone(), gate };
    let target = ConfigurationImportTarget::new(Arc::new(editor))
        .with_validator(Box::new(|account| validate(account).into_iter().map(|e| e.describe().to_owned()).collect()))
        .on_committed(Box::new(move |_| committed()));
    let presets = EmbeddedPresetCatalog::new().map_err(|e| e.to_string())?;
    let folder = infrastructure.paths.config_directory();
    Ok(system_import_service(folder, Arc::new(target), Arc::new(presets), infrastructure.oauth.clone(), clock))
}

fn environment(app: &Rc<App>, source: ImportSourceKind) -> Result<Environment, String> {
    let services = &app.services;
    let changed = services.accounts.clone();
    let service = import_service(&services.infrastructure, services.write_gate.clone(), services.clock.clone(), move || {
        changed.notify_accounts_changed_externally();
    })?;
    let dialogs = app.dialogs.clone();
    let accounts = services.accounts.clone();
    let (rules, configuration) = (services.rules.clone(), services.configuration.clone());
    Ok(Environment {
        service: Arc::new(service),
        pick: Box::new(move || {
            let dialogs = dialogs.clone();
            Box::pin(async move {
                match source {
                    ImportSourceKind::PopMan => {
                        dialogs.pick_file(tr("Import_Browse_PopManTitle"), tr("Import_Browse_PopManType"), &["ini"]).await
                    }
                    ImportSourceKind::Thunderbird => dialogs.pick_folder(tr("Import_Browse_ThunderbirdTitle")).await,
                }
            })
        }),
        used_colors: Box::new(move || {
            let accounts = accounts.clone();
            Box::pin(async move {
                // Colours are only cosmetic: without the accounts the palette starts at its beginning.
                accounts.get_accounts().await.map(|all| all.into_iter().map(|a| a.color).collect()).unwrap_or_default()
            })
        }),
        applied: Box::new(move |result| {
            if result.imported_account_count() + result.imported_rule_count() > 0 {
                // Highlights and categories of imported rules appear without waiting for new mail.
                rules.request_recompute();
            }
            let configuration = result.general_settings_applied.then(|| configuration.clone());
            Box::pin(async move {
                // The import writes the file itself; this tells the open windows about the new settings.
                if let Some(configuration) = configuration
                    && let Err(error) = configuration.update_general(|_| {}).await
                {
                    tracing::warn!(%error, "The imported settings take effect after a restart");
                }
            })
        }),
    })
}

/// Runs the import and returns when the window is closed; true when the user wants to open the accounts window.
pub async fn show(app: &Rc<App>, source: ImportSourceKind) -> bool {
    if app.windows.activate(WindowKind::Import) {
        return false;
    }
    let created = environment(app, source).and_then(|env| Ok((env, ImportWindow::new().map_err(|e| e.to_string())?)));
    let (env, window) = match created {
        Ok(created) => created,
        Err(error) => {
            tracing::error!(error, "The import window could not be created");
            app.notify(tr("Import_Title_PopMan"), tr("Notify_WindowFailed"), true);
            return false;
        }
    };
    let model = ImportModel::new(env, source);
    let (id, open_accounts) = (Rc::new(Cell::new(0)), Rc::new(Cell::new(false)));
    let close = {
        let (windows, id, open_accounts) = (Rc::downgrade(&app.windows), id.clone(), open_accounts.clone());
        Rc::new(move |accounts| {
            open_accounts.set(accounts);
            if let Some(windows) = windows.upgrade() {
                windows.close(id.get());
            }
        })
    };
    connect(&model, &window, close);
    model.change(|_| {});
    id.set(app.windows.show(&window, ShowOptions { kind: Some(WindowKind::Import), modal: true, ..Default::default() }));
    drop(window);
    let discovering = model.clone();
    ui::spawn(async move { discovering.discover().await });
    app.windows.closed(id.get()).await;
    model.cancel.cancel();
    open_accounts.get()
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{
        account_form::testing::{Fixture, imap_account},
        strings::{Language, test_language},
    };
    use ImportNoticeCode::*;
    use mailmonitor_core::{
        accounts::{AccountId, MailProtocol, ServerEndpoint, TransportSecurity},
        clock::SystemClock,
        rules::{MailRule, RuleExecutionMode},
    };
    use std::{path::Path, sync::Mutex};
    use uuid::Uuid;

    #[derive(Default)]
    struct FakeImport {
        found: ImportDiscoveryResult,
        fail_read: bool,
        changed: bool,
        read: Mutex<Vec<ImportSourceLocation>>,
        applied: Mutex<Vec<(ImportPlan, ImportSelection)>>,
    }

    #[async_trait]
    impl ImportService for FakeImport {
        async fn discover(&self, _: &CancellationToken) -> Result<ImportDiscoveryResult, ImportError> {
            Ok(self.found.clone())
        }
        async fn read(
            &self,
            location: &ImportSourceLocation,
            _: &ImportReadOptions,
            _: &CancellationToken,
        ) -> Result<ImportPlan, ImportError> {
            self.read.lock().unwrap().push(location.clone());
            if self.fail_read { Err(ImportError::source(SourceFileMissing, "missing")) } else { Ok(plan(location)) }
        }
        async fn apply(
            &self,
            plan: &ImportPlan,
            selection: &ImportSelection,
            _: &CancellationToken,
        ) -> Result<ImportResult, ImportError> {
            if self.changed {
                return Err(ImportError::SourceChanged);
            }
            self.applied.lock().unwrap().push((plan.clone(), selection.clone()));
            let item = |id: &String, selected: &HashSet<String>| ImportItemResult {
                item_id: id.clone(),
                outcome: if selected.contains(id) { ImportItemOutcome::Imported } else { ImportItemOutcome::NotSelected },
                notices: vec![],
                account_id: None,
                rule_id: None,
            };
            Ok(ImportResult {
                plan_id: plan.plan_id,
                accounts: plan.accounts.iter().map(|a| item(&a.item_id, &selection.account_item_ids)).collect(),
                rules: plan.rules.iter().map(|r| item(&r.item_id, &selection.rule_item_ids)).collect(),
                general_settings_applied: selection.apply_general_settings,
                notices: vec![],
            })
        }
    }

    fn default_ini() -> ImportSourceLocation {
        ImportSourceLocation { is_default: true, ..ImportSourceLocation::pop_man_ini_file(r"C:\Program Files\PopMan\PopMan.ini") }
    }

    fn draft(id: &str, name: &str, kind: AuthenticationKind, port: i32) -> ImportedAccountDraft {
        let mut settings = AccountSettings::new(AccountId::new_random(), name, MailProtocol::Pop3);
        settings.user_name = Some("user".into());
        let security = if port == 995 { TransportSecurity::ImplicitTls } else { TransportSecurity::StartTlsRequired };
        settings.server = Some(ServerEndpoint { host: "pop.example.com".into(), port, security });
        settings.authentication.kind = kind;
        ImportedAccountDraft {
            item_id: id.into(),
            settings,
            alternative: None,
            source_name: name.into(),
            status: ImportItemStatus::Ready,
            requires_password: kind == AuthenticationKind::Password,
            requires_sign_in: kind == AuthenticationKind::OAuth2,
            source_had_saved_password: None,
            security_upgraded: false,
            duplicate_of: None,
            duplicate_of_item_id: None,
            notices: vec![],
        }
    }

    fn plan(location: &ImportSourceLocation) -> ImportPlan {
        let mut home = draft("Acc1", "Home", AuthenticationKind::Password, 110);
        home.alternative = Some(draft("", "Home", AuthenticationKind::Password, 995).settings);
        home.security_upgraded = true;
        home.notices =
            vec![ImportNotice::info(AccountImplicitTlsAvailable).arg("995"), ImportNotice::warning(AccountSecurityUpgraded)];
        let mut outlook = draft("Acc2", "Outlook", AuthenticationKind::OAuth2, 995);
        outlook.notices = vec![ImportNotice::warning(AccountSignInRequired)];
        let mut existing = draft("Acc3", "Existing", AuthenticationKind::Password, 995);
        existing.status = ImportItemStatus::Duplicate;
        existing.notices = vec![ImportNotice::warning(AccountDuplicateExisting)];
        ImportPlan {
            plan_id: Uuid::new_v4(),
            location: location.clone(),
            created_utc: Default::default(),
            options: Default::default(),
            encoding_name: None,
            fingerprints: vec![],
            accounts: vec![home, outlook, existing],
            rules: vec![ImportedRuleDraft {
                item_id: "BlackList".into(),
                rule: MailRule::new(Uuid::new_v4(), "Black list"),
                original_text: None,
                line: None,
                content_hash: None,
                status: ImportItemStatus::Ready,
                duplicate_of: None,
                notices: vec![ImportNotice::info(RuleSimulationMode), ImportNotice::warning(RuleBlackListWasDelete)],
            }],
            general_settings: Some(ImportedGeneralSettings { notifications_enabled: Some(true), ..Default::default() }),
            unsupported: vec![ImportUnsupportedItem {
                category: ImportItemCategory::Account,
                name: "Hotmail.dll".into(),
                reason: ImportNotice::warning(AccountProtocolUnsupported).arg("Hotmail"),
            }],
            notices: vec![ImportNotice::info(SourcePasswordsNotImported)],
        }
    }

    struct Setup {
        service: Arc<FakeImport>,
        model: Rc<ImportModel>,
        applied: Rc<Cell<usize>>,
    }

    /// With a found `PopMan.ini` and Thunderbird profile, unless the test changes that.
    fn setup(source: ImportSourceKind, change: impl FnOnce(&mut FakeImport)) -> Setup {
        let candidates = vec![ImportSourceLocation::thunderbird_profile(r"C:\Profiles\abc.default"), default_ini()];
        let mut service = FakeImport { found: ImportDiscoveryResult { candidates, notices: vec![] }, ..Default::default() };
        change(&mut service);
        let (service, applied) = (Arc::new(service), Rc::new(Cell::new(0)));
        let counter = applied.clone();
        let env = Environment {
            service: service.clone(),
            pick: Box::new(|| Box::pin(async { Some(PathBuf::from(r"D:\Backup\profile")) })),
            used_colors: Box::new(|| Box::pin(async { vec![] })),
            applied: Box::new(move |_| {
                counter.set(counter.get() + 1);
                Box::pin(async {})
            }),
        };
        Setup { service, model: ImportModel::new(env, source), applied }
    }

    async fn preview(change: impl FnOnce(&mut FakeImport)) -> Setup {
        let setup = setup(ImportSourceKind::PopMan, change);
        setup.model.discover().await;
        assert!(!setup.model.next().await);
        setup
    }

    #[tokio::test]
    async fn discovery_lists_only_locations_of_the_chosen_source() {
        let _language = test_language(Language::English);
        let Setup { model, .. } = setup(ImportSourceKind::PopMan, |_| {});
        assert!(!ImportModel::can_next(&model.state.borrow()));
        model.discover().await;
        let state = model.state.borrow();
        assert_eq!((state.locations.as_slice(), state.location), ([default_ini()].as_slice(), Some(0)));
        assert_eq!(
            location_item(&state.locations[0]).title,
            trf("Import_Location_Default", &[tr("Import_Location_PopManIni")]).as_str()
        );
        assert!(ImportModel::can_next(&state));
    }

    #[tokio::test]
    async fn browse_adds_and_selects_the_chosen_folder() {
        let Setup { model, .. } = setup(ImportSourceKind::Thunderbird, |_| {});
        model.discover().await;
        model.browse().await;
        let state = model.state.borrow();
        assert_eq!((state.locations.len(), state.location), (2, Some(1)));
        assert_eq!(state.locations[1].path.as_deref(), Some(Path::new(r"D:\Backup\profile")));
        assert_eq!(state.locations[1].kind, ImportLocationKind::ThunderbirdProfile);
    }

    #[tokio::test]
    async fn nothing_found_offers_browse() {
        let Setup { model, .. } = setup(ImportSourceKind::Thunderbird, |f| f.found = Default::default());
        model.discover().await;
        assert!(model.state.borrow().discovered && model.state.borrow().locations.is_empty());
        assert!(!ImportModel::can_next(&model.state.borrow()) && !model.next().await);
        model.browse().await;
        assert!(ImportModel::can_next(&model.state.borrow()));
    }

    #[tokio::test]
    async fn the_preview_shows_every_item_and_only_the_selection_is_applied() {
        let _language = test_language(Language::English);
        let Setup { service, model, applied } = preview(|_| {}).await;
        assert_eq!(*service.read.lock().unwrap(), [default_ini()]);
        {
            let mut state = model.state.borrow_mut();
            assert_eq!(state.page, ImportPage::Preview);
            let items: Vec<_> = state.accounts.iter().map(account_item).collect();
            let home = &items[0];
            assert!(home.selected && home.needs_password && home.upgraded && !home.alternative.is_empty());
            let notices: Vec<_> = home.notices.iter().collect();
            assert_eq!(notices[0].text, tr("Import_Notice_AccountSecurityUpgraded"), "warnings come first");
            assert_eq!(notices[0].tone, Tone::Warning);
            let argument = trf("Import_Notice_WithArgument", &[tr("Import_Notice_AccountImplicitTlsAvailable"), "995"]);
            assert_eq!(notices[1].text, argument.as_str());
            assert!(items[1].needs_sign_in && items[2].duplicate && !items[2].selected);
            assert!(state.rules[0].selected && state.apply_general);

            state.accounts[0].use_alternative = true;
            state.accounts[2].selected = true;
            state.apply_general = false;
        }
        assert_eq!(applied.get(), 0);
        assert!(!model.next().await);

        let (_, selection) = service.applied.lock().unwrap().pop().unwrap();
        let ids = |list: &[&str]| list.iter().map(|id| id.to_string()).collect::<HashSet<_>>();
        assert_eq!(selection.account_item_ids, ids(&["Acc1", "Acc2", "Acc3"]));
        assert_eq!(selection.use_alternative_for, ids(&["Acc1"]));
        assert_eq!(selection.rule_item_ids, ids(&["BlackList"]));
        assert!(!selection.apply_general_settings);
        assert_eq!(selection.duplicate_actions, [("Acc3".to_owned(), ImportDuplicateAction::AddAsNew)].into());
        assert_eq!(applied.get(), 1);
        {
            let state = model.state.borrow();
            let outcome = state.outcome.as_ref().unwrap();
            assert_eq!(state.page, ImportPage::Result);
            assert_eq!(outcome.summary, trf("Import_Result_Summary", &["3", "1", "0"]));
            assert_eq!(outcome.attention[0], trf("Import_Result_NeedsPassword", &["Home"]));
            assert_eq!(outcome.attention[1], trf("Import_Result_NeedsSignIn", &["Outlook"]));
        }
        assert!(model.next().await, "the last page closes the window");
    }

    #[tokio::test]
    async fn nothing_selected_is_refused() {
        let Setup { service, model, applied } = preview(|_| {}).await;
        {
            let mut state = model.state.borrow_mut();
            state.accounts.iter_mut().for_each(|a| a.selected = false);
            state.rules[0].selected = false;
            state.apply_general = false;
        }
        model.next().await;
        let state = model.state.borrow();
        assert_eq!((state.page, state.error.as_str()), (ImportPage::Preview, tr("Import_Error_NothingSelected")));
        assert!(service.applied.lock().unwrap().is_empty() && applied.get() == 0);
    }

    #[tokio::test]
    async fn failures_are_explained() {
        let _language = test_language(Language::English);
        let Setup { model, .. } = preview(|f| f.fail_read = true).await;
        assert_eq!(model.state.borrow().page, ImportPage::Source);
        assert_eq!(model.state.borrow().error, trf("Import_Error_Read", &[tr("Import_Notice_SourceFileMissing")]));

        let Setup { model, applied, .. } = preview(|f| f.changed = true).await;
        model.next().await;
        let state = model.state.borrow();
        assert_eq!((state.page, state.error.as_str()), (ImportPage::Source, tr("Import_Error_SourceChanged")));
        assert!(state.outcome.is_none() && applied.get() == 0);
    }

    #[test]
    fn selected_accounts_without_a_colour_get_unused_colours() {
        let mut plan = plan(&default_ini());
        plan.accounts[1].settings.color = Some("#FF0000".into());
        let mut extra = |id: &str| plan.accounts.push(draft(id, id, AuthenticationKind::Password, 995));
        extra("Acc4");
        assign_colors(&mut plan, &["Acc1", "Acc2", "Acc3"].map(String::from).into(), vec![Some("#2E7D32".into())]);
        let colors: Vec<_> = plan.accounts.iter().map(|a| a.settings.color.as_deref()).collect();
        assert_eq!(colors, [Some("#1565C0"), Some("#FF0000"), Some("#C62828"), None]);
        assert_eq!(plan.accounts[0].alternative.as_ref().unwrap().color.as_deref(), Some("#1565C0"));
    }

    #[test]
    fn every_notice_has_a_text() {
        for language in [Language::English, Language::Czech] {
            let _language = test_language(language);
            for code in ImportNoticeCode::ALL {
                assert!(find(&format!("Import_Notice_{}", code.as_str())).is_some(), "{}", code.as_str());
            }
            assert_eq!(
                notice_text(&ImportNotice::error(RuleRegexInvalid).at(12)),
                trf("Import_Notice_WithLine", &[tr("Import_Notice_RuleRegexInvalid"), "12"])
            );
        }
    }

    /// The real services on synthetic files; the discovery of real programs is not used.
    #[tokio::test]
    async fn an_import_from_a_file_is_saved_without_the_password() {
        let fixture = Fixture::new();
        let kept = fixture.add(imap_account()).await;
        let source = fixture.infrastructure.paths.data_directory().join("popman");
        std::fs::create_dir_all(&source).unwrap();
        let ini = "[Accounts\\Acc1]\r\nName=Synthetic\r\nProtocol=POP3 TLS\r\nServer=pop.example.com\r\nPort=995\r\nUser=someone\r\nPass=5ECRE7D1\r\n";
        std::fs::write(source.join("PopMan.ini"), ini).unwrap();

        let commits = Arc::new(Mutex::new(0));
        let counter = commits.clone();
        let service = import_service(&fixture.infrastructure, fixture.gate.clone(), Arc::new(SystemClock), move || {
            *counter.lock().unwrap() += 1;
        })
        .unwrap();
        let Setup { model, .. } = setup(ImportSourceKind::PopMan, |_| {});
        let env = Environment { service: Arc::new(service), ..Rc::try_unwrap(model).ok().unwrap().env };
        let model = ImportModel::new(env, ImportSourceKind::PopMan);
        let mut location = ImportSourceLocation::pop_man_ini_file(source.join("PopMan.ini"));
        location.data_folder = Some(source.clone());
        model.change(|s| {
            s.locations = vec![location];
            s.location = Some(0);
        });
        model.next().await;
        assert_eq!(model.state.borrow().page, ImportPage::Preview, "{}", model.state.borrow().error);
        assert_eq!(fixture.stored().await, [kept], "the preview writes nothing");
        assert_eq!(*commits.lock().unwrap(), 0);
        model.next().await;
        assert_eq!(model.state.borrow().page, ImportPage::Result, "{}", model.state.borrow().error);
        assert_eq!(*commits.lock().unwrap(), 1);

        std::fs::remove_dir_all(&source).unwrap();
        let stored = fixture.stored().await;
        assert_eq!(stored.len(), 2);
        assert_eq!(stored[1].display_name, "Synthetic");
        assert!(stored[1].authentication.password_reference.is_none() && stored[1].color.is_some());
        assert!(fixture.configuration().await.rules.iter().all(|r| r.mode == RuleExecutionMode::Simulation));
        assert!(!fixture.files_contain("5ECRE7D1"));
        assert_eq!(model.state.borrow().outcome.as_ref().unwrap().attention.len(), 1);
    }

    #[tokio::test]
    #[ignore = "writes pictures"]
    async fn pictures() {
        crate::shots::prepare();
        for (language, suffix) in [(Language::English, "en"), (Language::Czech, "cs")] {
            let _language = test_language(language);
            let Setup { model, .. } = setup(ImportSourceKind::PopMan, |_| {});
            let window = ImportWindow::new().unwrap();
            connect(&model, &window, Rc::new(|_| {}));
            model.discover().await;
            model.browse().await;
            crate::shots::take(&window, &format!("import-source-{suffix}"), 860, 680);
            model.next().await;
            crate::shots::take(&window, &format!("import-preview-{suffix}"), 860, 1050);
            model.change(|s| s.error = tr("Import_Error_NothingSelected").into());
            crate::shots::take(&window, &format!("import-preview-small-{suffix}"), 680, 520);
            model.next().await;
            crate::shots::take(&window, &format!("import-result-{suffix}"), 860, 680);
            window.hide().unwrap();
        }
    }
}
