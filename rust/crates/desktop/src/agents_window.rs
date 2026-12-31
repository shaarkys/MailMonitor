//! Window for handing messages over to agents (ADR 0023): main switch, allowed accounts and history. Every change is stored
//! at once, so that a withdrawn consent takes effect immediately.

use crate::{
    account_form::update_model,
    app::App,
    config_updater::ConfigurationUpdater,
    display,
    strings::{capitalize, find, tr, trf},
    ui::{self, AgentAccountItem, AgentCommand, AgentHistoryItem, AgentTargetItem, AgentsWindow, Tone},
    windows::{ShowOptions, WindowKind},
};
use mailmonitor_agents::{
    ATTACHMENT_TOOL, DotAdapter, DotState, EVENT, KIND, TOOL, TunnelState, create_connection, delete_connection, is_key,
    is_tunnel_id, is_tunnel_program,
};
use mailmonitor_application::agents::AgentHandoffService;
use mailmonitor_core::{
    accounts::{AccountId, AccountSettings, palette},
    agents::{AgentConnection, AgentSettings, AgentTarget, AgentTunnel, HandoffCase, HandoffState},
    configuration::{AppConfiguration, ConfigurationError},
    secrets::SecretStore,
};
use mailmonitor_platform::external_launcher::is_program;
use mailmonitor_security::text::clean_single_line;
use slint::{ComponentHandle, Model, ModelRc, VecModel};
use std::{cell::RefCell, collections::HashMap, path::PathBuf, rc::Rc, sync::Arc};
use tokio::sync::broadcast::error::RecvError;
use url::Url;
use uuid::Uuid;
use zeroize::Zeroizing;

ui::app_windows!(AgentsWindow);

/// Most handovers shown.
const MAX_HISTORY: usize = 100;
const MAX_NAME: usize = 100;

const DOWNLOAD_PAGE: &str = "https://github.com/openai/tunnel-client/releases/latest";
const TUNNELS_PAGE: &str = "https://platform.openai.com/settings/organization/tunnels";
const KEYS_PAGE: &str = "https://platform.openai.com/settings/organization/api-keys";

pub fn state_text(state: HandoffState) -> &'static str {
    tr(match state {
        HandoffState::Waiting => "Agents_State_Waiting",
        HandoffState::Sending => "Agents_State_Sending",
        HandoffState::Delivered => "Agents_State_Delivered",
        HandoffState::Failed => "Agents_State_Failed",
        HandoffState::Cancelled => "Agents_State_Cancelled",
        HandoffState::Unconfirmed => "Agents_State_Unconfirmed",
        HandoffState::Simulated => "Agents_State_Simulated",
        HandoffState::Skipped => "Agents_State_Skipped",
        HandoffState::Notified => "Agents_State_Notified",
        HandoffState::Read => "Agents_State_Read",
    })
}

/// Text of a reason code; an unknown code is shown as it is.
pub fn reason_text(code: &str) -> String {
    find(&format!("Agents_Reason_{code}")).map_or_else(|| clean_single_line(code, 60), str::to_owned)
}

fn tunnel_text(state: TunnelState) -> &'static str {
    match state {
        TunnelState::Off | TunnelState::Starting => "Agents_TunnelStarting",
        TunnelState::Connected => "Agents_TunnelConnected",
        TunnelState::KeyRefused => "Agents_TunnelKeyRefused",
        TunnelState::TunnelUnknown => "Agents_TunnelUnknown",
        TunnelState::NoContact => "Agents_TunnelNoContact",
        TunnelState::Ended => "Agents_TunnelEnded",
        TunnelState::ProgramMissing => "Agents_TunnelProgramMissing",
        TunnelState::ProgramChanged => "Agents_TunnelProgramChanged",
        TunnelState::ProgramFailed => "Agents_TunnelProgramFailed",
        TunnelState::NoKey => "Agents_TunnelNoKey",
    }
}

/// The state of the connection as a sentence and whether it is a problem.
fn connection_text(connection: &AgentConnection, dots: DotState, tunnel: TunnelState) -> (String, bool) {
    match dots {
        DotState::Off => (tr("Agents_ConnectionOff").into(), false),
        DotState::Ready if connection.tunnel.is_none() => (tr("Agents_TunnelNone").into(), false),
        DotState::Ready => {
            let quiet = matches!(tunnel, TunnelState::Off | TunnelState::Starting | TunnelState::Connected);
            (tr(tunnel_text(tunnel)).into(), !quiet)
        }
        DotState::PortInUse => (trf("Agents_ConnectionPortInUse", &[&connection.port.to_string()]), true),
        DotState::NoSecrets => (tr("Agents_ConnectionNoSecrets").into(), true),
    }
}

/// For the status bar of the main window.
#[derive(Clone, Debug, Default, PartialEq)]
pub struct ConnectionStatus {
    pub text: String,
    pub tip: String,
    pub tone: Tone,
}

/// `None` while no Dot is set up.
pub fn connection_status(agents: &AgentSettings, dots: &DotAdapter) -> Option<ConnectionStatus> {
    let connection = agents.connection.as_ref()?;
    let watched = agents.targets.iter().any(|t| dots.is_watched(t.id));
    Some(status_of(agents.enabled, connection, dots.state(), dots.tunnel_state(), watched))
}

fn status_of(
    enabled: bool,
    connection: &AgentConnection,
    dots: DotState,
    tunnel: TunnelState,
    watched: bool,
) -> ConnectionStatus {
    let (tip, problem) = connection_text(connection, dots, tunnel);
    let (key, tone) = match (dots, tunnel) {
        _ if !enabled => ("Status_AgentsOff", Tone::Muted),
        _ if problem || connection.tunnel.is_none() => ("Status_AgentsProblem", Tone::Error),
        (DotState::Ready, TunnelState::Connected) if watched => ("Status_AgentsConnected", Tone::Success),
        (DotState::Ready, TunnelState::Connected) => ("Status_AgentsNotWatched", Tone::Warning),
        _ => ("Status_AgentsConnecting", Tone::Muted),
    };
    let tip = if key == "Status_AgentsNotWatched" { tr("Status_AgentsNotWatchedTip").into() } else { tip };
    ConnectionStatus { text: tr(key).into(), tip, tone }
}

/// A change of the tunnel that is not saved yet.
#[derive(Default)]
struct TunnelDraft {
    program: Option<PathBuf>,
}

#[derive(Default)]
struct State {
    draft: Option<TunnelDraft>,
    saving: bool,
    settings: AgentSettings,
    accounts: Vec<AccountSettings>,
    /// `None` = it could not be read.
    history: Option<Vec<HandoffCase>>,
    error: &'static str,
    status: &'static str,
}

pub struct AgentsModel {
    configuration: Arc<ConfigurationUpdater>,
    agents: Arc<AgentHandoffService>,
    dots: Arc<DotAdapter>,
    secrets: Arc<dyn SecretStore>,
    state: RefCell<State>,
    changed: RefCell<Option<Rc<dyn Fn()>>>,
}

impl AgentsModel {
    async fn load(
        configuration: Arc<ConfigurationUpdater>,
        agents: Arc<AgentHandoffService>,
        dots: Arc<DotAdapter>,
        secrets: Arc<dyn SecretStore>,
    ) -> Result<Rc<Self>, ConfigurationError> {
        let current = configuration.load().await?;
        let model =
            Rc::new(Self { configuration, agents, dots, secrets, state: RefCell::default(), changed: RefCell::default() });
        model.take(current);
        model.refresh_history().await;
        Ok(model)
    }

    fn take(&self, configuration: AppConfiguration) {
        let state = &mut *self.state.borrow_mut();
        state.settings = configuration.agents;
        state.accounts = configuration.accounts;
        state.accounts.sort_by_key(|a| a.sort_order);
    }

    fn notify(&self) {
        let changed = self.changed.borrow().clone();
        if let Some(changed) = changed {
            changed();
        }
    }

    async fn refresh_history(&self) {
        let history = self.agents.history(MAX_HISTORY).await;
        if let Err(error) = &history {
            tracing::warn!(%error, "The history of the handovers could not be read");
        }
        self.state.borrow_mut().history = history.ok();
        self.notify();
    }

    /// Afterwards the controls show what is stored, also after a failure. `false` when saving failed.
    async fn change(&self, change: impl FnOnce(&mut AgentSettings)) -> bool {
        let saved = self.configuration.update(|c| change(&mut c.agents)).await;
        // Also after a failure: the file may have been written.
        self.agents.refresh();
        let error = match saved {
            Ok(saved) => {
                self.take(saved);
                ""
            }
            Err(error) => {
                tracing::error!(%error, "The settings for agents could not be saved");
                tr("Settings_Error_SaveFailed")
            }
        };
        self.report(error, "");
        error.is_empty()
    }

    fn report(&self, error: &'static str, status: &'static str) {
        {
            let mut state = self.state.borrow_mut();
            (state.error, state.status) = (error, status);
        }
        self.notify();
    }

    fn connection(&self) -> Option<AgentConnection> {
        self.state.borrow().settings.connection.clone()
    }

    async fn create_connection(&self) -> Option<AgentConnection> {
        match create_connection(&*self.secrets).await {
            Ok(connection) => Some(connection),
            Err(error) => {
                tracing::error!(%error, "The connection for agents could not be created");
                self.report(tr("Settings_Error_SaveFailed"), "");
                None
            }
        }
    }

    /// Without the secrets that the stored settings do not use.
    async fn forget(&self, connection: &AgentConnection) {
        delete_connection(&*self.secrets, connection, self.connection().as_ref()).await;
    }

    async fn add_dot(&self, name: &str) {
        let name = clean_single_line(name, MAX_NAME);
        if name.is_empty() {
            return;
        }
        let created = match self.connection() {
            Some(_) => None,
            None => match self.create_connection().await {
                Some(connection) => Some(connection),
                None => return,
            },
        };
        let target = AgentTarget { id: Uuid::new_v4(), name, kind: KIND.into() };
        let connection = created.clone();
        self.change(|a| {
            a.targets.push(target);
            a.connection = a.connection.take().or(connection);
        })
        .await;
        if let Some(created) = created {
            self.forget(&created).await;
        }
    }

    /// The Dot at a place of the list.
    fn dot(&self, index: usize) -> Option<AgentTarget> {
        self.state.borrow().settings.targets.get(index).filter(|t| t.kind == KIND).cloned()
    }

    /// The connection goes with the last Dot.
    async fn remove_dot(&self, id: Uuid) {
        let old = self.connection();
        self.change(|a| {
            a.targets.retain(|t| t.id != id);
            if !a.targets.iter().any(|t| t.kind == KIND) {
                a.connection = None;
            }
        })
        .await;
        if let Some(old) = old {
            self.forget(&old).await;
        }
    }

    async fn renew_connection(&self) {
        if self.state.borrow().saving {
            return;
        }
        let (old, Some(new)) = (self.connection(), self.create_connection().await) else { return };
        let connection = new.clone();
        self.change(|a| {
            // As it is now, not as it was before the waiting.
            let tunnel = a.connection.take().and_then(|c| c.tunnel);
            a.connection = Some(AgentConnection { tunnel, ..connection });
        })
        .await;
        for connection in old.iter().chain([&new]) {
            self.forget(connection).await;
        }
    }

    fn instructions(&self, index: usize) -> Option<String> {
        Some(trf("Agents_DotInstructionsText", &[&self.dot(index)?.id.to_string(), EVENT, TOOL, ATTACHMENT_TOOL]))
    }

    #[cfg(test)]
    fn tunnel(&self) -> Option<AgentTunnel> {
        self.connection()?.tunnel
    }

    /// `None` ends the change of the tunnel.
    fn edit_tunnel(&self, draft: Option<TunnelDraft>) {
        if self.state.borrow().saving {
            return;
        }
        self.state.borrow_mut().draft = draft;
        self.report("", "");
    }

    /// A program is allowed only here, by the user's choice of its file.
    fn choose_program(&self, program: PathBuf) {
        if !is_tunnel_program(&program) || !is_program(&program) {
            return self.report(tr("Agents_TunnelBadProgram"), "");
        }
        self.edit_tunnel(Some(TunnelDraft { program: Some(program) }));
    }

    /// An empty key keeps the saved one.
    async fn save_tunnel(&self, id: &str, key: &str) {
        if self.state.borrow().saving {
            return;
        }
        self.state.borrow_mut().saving = true;
        self.notify();
        let error = self.save_tunnel_core(id.trim(), key.trim()).await.err();
        self.state.borrow_mut().saving = false;
        match error {
            Some(error) => self.report(error, ""),
            None => {
                self.edit_tunnel(None);
                self.dots.retry_tunnel().await;
            }
        }
    }

    async fn save_tunnel_core(&self, id: &str, key: &str) -> Result<(), &'static str> {
        let failed = tr("Settings_Error_SaveFailed");
        let old = self.connection().ok_or(failed)?;
        let chosen = self.state.borrow().draft.as_ref().and_then(|d| d.program.clone());
        let (program, fingerprint) = match (chosen, &old.tunnel) {
            (Some(program), _) => {
                let fingerprint = self.dots.fingerprint(program.clone()).await.map_err(|_| tr("Agents_TunnelBadProgram"))?;
                (program.to_str().ok_or(tr("Agents_TunnelBadProgram"))?.to_owned(), fingerprint)
            }
            (None, Some(tunnel)) => (tunnel.program.clone(), tunnel.fingerprint.clone()),
            (None, None) => return Err(tr("Agents_TunnelBadProgram")),
        };
        if !is_tunnel_id(id) {
            return Err(tr("Agents_TunnelBadId"));
        }
        let key = match &old.tunnel {
            Some(tunnel) if key.is_empty() => tunnel.key.clone(),
            _ if !is_key(key) => return Err(tr("Agents_TunnelBadKey")),
            _ => self.secrets.create(key.as_bytes()).await.map_err(|error| {
                tracing::error!(%error, "The key of the tunnel could not be saved");
                failed
            })?,
        };
        let tunnel = AgentTunnel { program, fingerprint, tunnel_id: id.to_owned(), key };
        let new = AgentConnection { tunnel: Some(tunnel.clone()), ..old.clone() };
        let saved = self
            .change(|a| {
                if let Some(connection) = &mut a.connection {
                    connection.tunnel = Some(tunnel);
                }
            })
            .await;
        // The key that is not used any more: the old one, or the new one when saving failed.
        for connection in [&old, &new] {
            self.forget(connection).await;
        }
        if saved { Ok(()) } else { Err(failed) }
    }

    async fn notify_again(&self, index: usize) {
        let case = self.state.borrow().history.as_ref().and_then(|h| h.get(index)).map(|c| c.id);
        let Some(case) = case else { return };
        if let Err(error) = self.agents.notify_again(case).await {
            tracing::error!(%error, "An agent could not be notified again");
            self.report(tr("Settings_Error_SaveFailed"), "");
        }
        self.refresh_history().await;
    }

    /// The state of the connection and whether it is a problem.
    fn connection_state(&self) -> (String, bool) {
        let Some(connection) = self.connection() else { return Default::default() };
        connection_text(&connection, self.dots.state(), self.dots.tunnel_state())
    }

    async fn set_enabled(&self, enabled: bool) {
        self.change(|a| a.set_enabled(enabled)).await;
        tracing::info!(enabled, "Handing messages over to agents was switched");
    }

    /// The consent is given for the account as shown: it does not hold when the account was changed in the meantime.
    async fn allow_account(&self, index: usize, allowed: bool) {
        let Some(account) = self.state.borrow().accounts.get(index).cloned() else { return };
        if allowed && !self.agents.supports_account(&account) {
            return self.notify();
        }
        self.change(|a| a.allow_account(&account, allowed)).await;
        tracing::info!(account = %account.id, allowed, "The consent of an account for agents was changed");
    }

    fn targets(&self) -> Vec<AgentTargetItem> {
        let item = |target: &AgentTarget| {
            let available = self.agents.is_available(&target.kind);
            let name = clean_single_line(&target.name, MAX_NAME);
            let text = if available { name } else { trf("Agents_TargetUnavailable", &[&name]) };
            let (dot, watched) = (target.kind == KIND, self.dots.is_watched(target.id));
            let detail = match (dot, watched) {
                (false, _) => "",
                (true, true) => tr("Agents_DotWatched"),
                (true, false) => tr("Agents_DotNotWatched"),
            };
            AgentTargetItem { text: text.into(), available, dot, watched, detail: detail.into() }
        };
        self.state.borrow().settings.targets.iter().map(item).collect()
    }

    fn account_items(&self) -> Vec<AgentAccountItem> {
        let state = self.state.borrow();
        let colors = palette::resolve_accounts(&state.accounts);
        let item = |account: &AccountSettings| {
            let supported = self.agents.supports_account(account);
            AgentAccountItem {
                name: clean_single_line(&account.display_name, 100).into(),
                color: colors.get(&account.id).and_then(|c| ui::color(c)).unwrap_or_default(),
                supported,
                allowed: supported && state.settings.allows_account(account),
            }
        };
        state.accounts.iter().map(item).collect()
    }

    fn history_items(&self) -> Vec<AgentHistoryItem> {
        let state = self.state.borrow();
        let accounts: HashMap<AccountId, &str> = state.accounts.iter().map(|a| (a.id, a.display_name.as_str())).collect();
        let item = |case: &HandoffCase| {
            let account = accounts.get(&case.account_id).copied().unwrap_or(tr("Common_UnknownAccount"));
            let parts = [case.rule_name.as_str(), account, case.target_name.as_str()].map(|p| clean_single_line(p, 100));
            let reason = match case.state {
                HandoffState::Notified => tr("Agents_NotReadYet").to_owned(),
                _ => case.reason.as_deref().map(reason_text).unwrap_or_default(),
            };
            AgentHistoryItem {
                title: parts.iter().filter(|p| !p.is_empty()).cloned().collect::<Vec<_>>().join("  ·  ").into(),
                time: display::date_time(Some(case.created_utc)).into(),
                state: state_text(case.state).into(),
                reason: capitalize(&reason).into(),
                unread: case.state == HandoffState::Notified,
                failed: matches!(case.state, HandoffState::Failed | HandoffState::Unconfirmed),
            }
        };
        state.history.iter().flatten().map(item).collect()
    }
}

#[derive(Default)]
struct Lists {
    targets: Rc<VecModel<AgentTargetItem>>,
    accounts: Rc<VecModel<AgentAccountItem>>,
    history: Rc<VecModel<AgentHistoryItem>>,
}

fn create_window() -> Result<(AgentsWindow, Rc<Lists>), slint::PlatformError> {
    let window = AgentsWindow::new()?;
    let lists = Rc::new(Lists::default());
    window.set_targets(ModelRc::from(lists.targets.clone()));
    window.set_accounts(ModelRc::from(lists.accounts.clone()));
    window.set_history(ModelRc::from(lists.history.clone()));
    Ok((window, lists))
}

fn render(model: &AgentsModel, window: &AgentsWindow, lists: &Lists) {
    update_model(&lists.targets, model.targets());
    update_model(&lists.accounts, model.account_items());
    update_model(&lists.history, model.history_items());
    let (connection, failed) = model.connection_state();
    let state = model.state.borrow();
    window.set_has_connection(state.settings.connection.is_some());
    window.set_connection_state(connection.into());
    window.set_connection_failed(failed);
    let tunnel = state.settings.connection.as_ref().and_then(|c| c.tunnel.as_ref());
    let chosen = state.draft.as_ref().and_then(|d| d.program.as_ref()).map(|p| p.to_string_lossy().into_owned());
    window.set_editing(state.draft.is_some() || tunnel.is_none());
    window.set_tunnel_set(tunnel.is_some());
    window.set_saving(state.saving);
    window.set_tunnel_program(chosen.or_else(|| tunnel.map(|t| t.program.clone())).unwrap_or_default().into());
    window.set_tunnel_id(tunnel.map(|t| t.tunnel_id.as_str()).unwrap_or_default().into());
    window.set_status(state.status.into());
    window.set_enabled(state.settings.enabled);
    window.set_error(state.error.into());
    window.set_history_status(
        match &state.history {
            None => tr("RuleHistory_Failed"),
            Some(history) if history.is_empty() => tr("Agents_HistoryEmpty"),
            Some(_) => "",
        }
        .into(),
    );
}

fn connect(model: &Rc<AgentsModel>, window: &AgentsWindow, lists: Rc<Lists>) {
    let (weak_model, weak, shown) = (Rc::downgrade(model), window.as_weak(), lists.clone());
    *model.changed.borrow_mut() = Some(Rc::new(move || {
        if let (Some(model), Some(window)) = (weak_model.upgrade(), weak.upgrade()) {
            render(&model, &window, &shown);
        }
    }));
    let (switching, weak) = (model.clone(), window.as_weak());
    window.on_enabled_toggled(move || {
        let (Some(enabled), model) = (weak.upgrade().map(|w| w.get_enabled()), switching.clone()) else { return };
        ui::spawn(async move { model.set_enabled(enabled).await });
    });
    let allowing = model.clone();
    window.on_account_toggled(move |index| {
        let Some(item) = lists.accounts.row_data(index as usize) else { return };
        let model = allowing.clone();
        ui::spawn(async move { model.allow_account(index as usize, item.allowed).await });
    });
    let adding = model.clone();
    window.on_dot_added(move |name| {
        let model = adding.clone();
        ui::spawn(async move { model.add_dot(&name).await });
    });
    let saving = model.clone();
    window.on_tunnel_saved(move |id, key| {
        let (model, key) = (saving.clone(), Zeroizing::new(key.to_string()));
        ui::spawn(async move { model.save_tunnel(&id, &key).await });
    });
    let notifying = model.clone();
    window.on_notify_again(move |index| {
        let model = notifying.clone();
        ui::spawn(async move { model.notify_again(index as usize).await });
    });
}

fn open(app: &App, model: &AgentsModel, page: &str) {
    let opened = Url::parse(page).is_ok_and(|url| app.services.launcher.open_url(&url));
    model.report(if opened { "" } else { tr("About_LinkFailed") }, "");
}

/// What needs questions, the clipboard or the browser.
fn connect_dialogs(app: &Rc<App>, model: &Rc<AgentsModel>, window: &AgentsWindow) {
    let copied = |model: &AgentsModel, result: Result<(), String>, status: &'static str| match result {
        Ok(()) => model.report("", status),
        Err(error) => {
            tracing::warn!(error, "The clipboard is not available");
            model.report(tr("Agents_CopyFailed"), "");
        }
    };
    let (weak, copying) = (Rc::downgrade(app), model.clone());
    window.on_instructions_copied(move |index| {
        if let (Some(app), Some(text)) = (weak.upgrade(), copying.instructions(index as usize)) {
            copied(&copying, app.dialogs.copy_text(&text), tr("Agents_Copied"));
        }
    });
    let (weak, removing) = (Rc::downgrade(app), model.clone());
    window.on_dot_removed(move |index| {
        let (Some(app), Some(dot), model) = (weak.upgrade(), removing.dot(index as usize), removing.clone()) else { return };
        ui::spawn(async move {
            let question = trf("Agents_DotRemoveQuestion", &[&clean_single_line(&dot.name, MAX_NAME)]);
            if app.dialogs.confirm(tr("Agents_DotRemoveTitle"), &question, tr("Agents_DotRemove"), true).await {
                model.remove_dot(dot.id).await;
            }
        });
    });
    let (weak, model) = (Rc::downgrade(app), model.clone());
    window.on_command(move |command| {
        let (Some(app), model) = (weak.upgrade(), model.clone()) else { return };
        ui::spawn(async move {
            match command {
                AgentCommand::Download => open(&app, &model, DOWNLOAD_PAGE),
                AgentCommand::Tunnels => open(&app, &model, TUNNELS_PAGE),
                AgentCommand::Keys => open(&app, &model, KEYS_PAGE),
                AgentCommand::ChooseProgram => {
                    let title = tr("Agents_TunnelProgram");
                    if let Some(program) = app.dialogs.pick_file(title, title, &["exe"]).await {
                        model.choose_program(program);
                    }
                }
                AgentCommand::EditTunnel => model.edit_tunnel(Some(TunnelDraft::default())),
                AgentCommand::CancelTunnel => model.edit_tunnel(None),
                AgentCommand::NewConnection => {
                    let (title, question) = (tr("Agents_Connection"), tr("Agents_NewConnectionQuestion"));
                    let confirm = tr("Agents_NewConnection").trim_end_matches('…');
                    if app.dialogs.confirm(title, question, confirm, true).await {
                        model.renew_connection().await;
                    }
                }
            }
        });
    });
}

/// Shows the window (one at most). Returns when it was closed.
pub async fn show(app: &Rc<App>) {
    if app.windows.activate(WindowKind::Agents) {
        return;
    }
    let failed = |error: &dyn std::fmt::Display| {
        tracing::error!(%error, "The window for agents could not be opened");
        app.notify(tr("Agents_Title"), tr("Notify_WindowFailed"), true);
    };
    let services = &app.services;
    let (mut changes, mut dots) = (services.agents.subscribe(), services.dots.subscribe());
    // Another attempt when the port was in use.
    services.agents.refresh();
    let loading = AgentsModel::load(
        services.configuration.clone(),
        services.agents.clone(),
        services.dots.clone(),
        services.secrets.clone(),
    );
    let model = match loading.await {
        Ok(model) => model,
        Err(error) => return failed(&error),
    };
    if app.windows.activate(WindowKind::Agents) {
        return;
    }
    let (window, lists) = match create_window() {
        Ok(created) => created,
        Err(error) => return failed(&error),
    };
    connect(&model, &window, lists);
    connect_dialogs(app, &model, &window);
    model.notify();
    let id = app.windows.show(&window, ShowOptions { kind: Some(WindowKind::Agents), modal: true, ..Default::default() });
    let windows = Rc::downgrade(&app.windows);
    window.on_done(move || {
        if let Some(windows) = windows.upgrade() {
            windows.request_close(id);
        }
    });
    drop(window);
    let closed = app.windows.closed(id);
    tokio::pin!(closed);
    loop {
        tokio::select! {
            _ = &mut closed => return,
            change = changes.recv() => match change {
                Ok(()) | Err(RecvError::Lagged(_)) => model.refresh_history().await,
                Err(RecvError::Closed) => return closed.await,
            },
            Ok(()) | Err(RecvError::Lagged(_)) = dots.recv() => model.notify(),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{
        account_form::testing::{Fixture, imap_account},
        demo,
        strings::{Language, test_language},
    };
    use chrono::Utc;
    use mailmonitor_application::{agents::AgentHandoffDependencies, providers::MailProviderRegistry};
    use mailmonitor_core::{
        accounts::{AuthenticationKind, OAuthAccountSettings},
        agents::{HandoffStore as _, reasons},
        clock::SystemClock,
        messages::MessageKey,
        secrets::SecretReference,
        storage::MailboxCache as _,
    };
    use mailmonitor_platform::program_runner::SystemProgramRunner;
    use mailmonitor_security::{SafeMessageReader, secrets::InMemorySecretStore};

    async fn create(fixture: &Fixture) -> Rc<AgentsModel> {
        let infrastructure = &fixture.infrastructure;
        let secrets: Arc<dyn SecretStore> = Arc::new(InMemorySecretStore::new());
        let dots = DotAdapter::new(secrets.clone(), Arc::new(SystemClock), Arc::new(SystemProgramRunner)).unwrap();
        let agents = AgentHandoffService::new(AgentHandoffDependencies {
            configuration_store: infrastructure.configuration.clone(),
            store: infrastructure.handoffs.clone(),
            registry: infrastructure.oauth.clone(),
            adapters: vec![Arc::new(demo::DemoAgent), dots.clone()],
            providers: Arc::new(MailProviderRegistry::new(vec![])),
            parser: Arc::new(SafeMessageReader::new()),
            clock: Arc::new(SystemClock),
        });
        let configuration = Arc::new(ConfigurationUpdater::new(infrastructure.configuration.clone(), fixture.gate.clone()));
        AgentsModel::load(configuration, agents, dots, secrets).await.unwrap()
    }

    fn google_account() -> AccountSettings {
        let mut account = AccountSettings { display_name: "Google".into(), sort_order: 1, ..imap_account() };
        account.authentication.kind = AuthenticationKind::OAuth2;
        account.authentication.oauth = Some(OAuthAccountSettings {
            registration_id: "test-google".into(),
            mode: Default::default(),
            provider_account_id: None,
        });
        account
    }

    fn case(account_id: AccountId, state: HandoffState, reason: Option<&str>) -> HandoffCase {
        let now = Utc::now();
        HandoffCase {
            id: Uuid::new_v4(),
            rule_id: Uuid::new_v4(),
            rule_name: "Reports".into(),
            account_id,
            target_id: Uuid::new_v4(),
            target_name: "Dot".into(),
            created_utc: now,
            state,
            reason: reason.map(str::to_owned),
            attempts: 1,
            next_attempt_utc: now,
            announcement: 1,
            consent: String::new(),
            content: None,
        }
    }

    #[test]
    fn the_status_bar_says_whether_the_agents_are_reached() {
        let _language = test_language(Language::English);
        let mut connection = AgentConnection {
            port: 1,
            password: SecretReference::new_random(),
            subscriptions: SecretReference::new_random(),
            tunnel: None,
        };
        let status = |connection: &AgentConnection, enabled, dots, tunnel, watched| {
            let status = status_of(enabled, connection, dots, tunnel, watched);
            assert!(!status.tip.is_empty());
            (status.text, status.tone)
        };
        let expect = |text: &str, tone| (format!("ChatGPT: {text}"), tone);
        use {DotState::*, TunnelState as T};
        assert_eq!(status(&connection, true, Ready, T::Off, true), expect("not connected", Tone::Error));
        let (program, fingerprint, tunnel_id) = ("p".to_owned(), "f".to_owned(), "t".to_owned());
        connection.tunnel = Some(AgentTunnel { program, fingerprint, tunnel_id, key: SecretReference::new_random() });
        assert_eq!(status(&connection, false, Off, T::Off, true), expect("turned off", Tone::Muted));
        assert_eq!(status(&connection, true, Off, T::Off, true), expect("connecting…", Tone::Muted));
        assert_eq!(status(&connection, true, Ready, T::Starting, true), expect("connecting…", Tone::Muted));
        assert_eq!(status(&connection, true, Ready, T::Connected, true), expect("connected", Tone::Success));
        let nobody = expect("connected, no Dot is watching", Tone::Warning);
        assert_eq!(status(&connection, true, Ready, T::Connected, false), nobody);
        for tunnel in [T::KeyRefused, T::TunnelUnknown, T::NoContact, T::Ended, T::ProgramMissing, T::NoKey] {
            assert_eq!(status(&connection, true, Ready, tunnel, true), expect("not connected", Tone::Error));
        }
        assert_eq!(status(&connection, true, PortInUse, T::Off, true), expect("not connected", Tone::Error));
    }

    #[test]
    fn every_reason_has_a_text() {
        use reasons::*;
        for code in [
            TURNED_OFF,
            RULE_INACTIVE,
            TARGET_MISSING,
            TARGET_UNAVAILABLE,
            ACCOUNT_UNSUPPORTED,
            ACCOUNT_NOT_ALLOWED,
            RULE_NOT_ALLOWED,
            CONSENT_CHANGED,
            TOO_OLD,
            QUEUE_FULL,
            EXPIRED,
            REFUSED,
            UNCONFIRMED,
            RETRY,
            NOT_WATCHED,
            NOT_READ,
        ] {
            assert!(find(&format!("Agents_Reason_{code}")).is_some(), "{code}");
        }
        assert_eq!(reason_text("Later\u{202e}"), "Later");
    }

    #[tokio::test]
    async fn changes_are_stored_at_once() {
        let _language = test_language(Language::English);
        let fixture = Fixture::with_registrations();
        let account = fixture.add(imap_account()).await;
        let google = fixture.add(google_account()).await;
        let model = create(&fixture).await;
        assert!(!model.state.borrow().settings.enabled);
        model.set_enabled(true).await;
        model.allow_account(0, true).await;
        model.allow_account(1, true).await;
        let stored = fixture.configuration().await.agents;
        assert!(stored.enabled && stored.allows_account(&account));
        assert!(!stored.allows_account(&google), "Google restricts passing data on");
        let shown: Vec<_> = model.account_items().iter().map(|a| (a.supported, a.allowed)).collect();
        assert_eq!(shown, [(true, true), (false, false)]);
        model.allow_account(0, false).await;
        model.set_enabled(false).await;
        assert!(fixture.configuration().await.agents.is_default());
    }

    #[tokio::test]
    async fn an_account_changed_in_the_meantime_is_not_allowed() {
        let fixture = Fixture::new();
        let account = fixture.add(imap_account()).await;
        let model = create(&fixture).await;
        let changed = AccountSettings { user_name: Some("other".into()), ..account };
        fixture.accounts.update(changed, &Default::default()).await.unwrap();
        model.allow_account(0, true).await;
        assert!(!model.account_items()[0].allowed);
        assert!(fixture.configuration().await.agents.allowed_accounts.is_empty());
    }

    #[tokio::test]
    async fn a_failed_save_is_shown() {
        let _language = test_language(Language::English);
        let fixture = Fixture::new();
        let model = create(&fixture).await;
        std::fs::create_dir_all(fixture.infrastructure.paths.config_file()).unwrap();
        model.set_enabled(true).await;
        assert_eq!(model.state.borrow().error, tr("Settings_Error_SaveFailed"));
        assert!(!model.state.borrow().settings.enabled);
    }

    #[tokio::test]
    async fn the_history_names_rule_account_agent_and_reason() {
        let _language = test_language(Language::English);
        let fixture = Fixture::new();
        fixture.infrastructure.cache.initialize().await.unwrap();
        let account = fixture.add(imap_account()).await;
        let model = create(&fixture).await;
        assert_eq!(model.state.borrow().history, Some(vec![]));
        let skipped = case(account.id, HandoffState::Skipped, Some(reasons::RULE_NOT_ALLOWED));
        assert!(fixture.infrastructure.handoffs.add(skipped, MessageKey::new(account.id, "1"), None).await.unwrap());
        model.refresh_history().await;
        let items = model.history_items();
        assert_eq!(items[0].title, "Reports  ·  Personal  ·  Dot");
        assert_eq!((items[0].state.as_str(), items[0].failed), ("Skipped", false));
        assert_eq!(items[0].reason, "The rule is not allowed or was changed");
    }

    #[tokio::test]
    async fn dots_share_one_connection_that_goes_with_the_last_one() {
        let _language = test_language(Language::English);
        let fixture = Fixture::new();
        let model = create(&fixture).await;
        model.add_dot(" \n ").await;
        assert!(model.targets().is_empty());
        model.add_dot("Security\ncheck").await;
        let first = fixture.configuration().await.agents;
        let connection = first.connection.clone().unwrap();
        model.add_dot("Invoices").await;
        let stored = fixture.configuration().await.agents;
        assert_eq!((stored.targets.len(), stored.connection.as_ref()), (2, Some(&connection)));
        assert!(!stored.enabled, "a Dot allows nothing by itself");
        let item = model.targets()[0].clone();
        assert_eq!((item.text.as_str(), item.available, item.watched), ("Security check", true, false));

        let instructions = model.instructions(0).unwrap();
        for part in [&stored.targets[0].id.to_string(), EVENT, TOOL, ATTACHMENT_TOOL] {
            assert!(instructions.contains(part), "{part} in {instructions}");
        }
        let password = |c: &AgentConnection| {
            let (secrets, reference) = (model.secrets.clone(), c.password.clone());
            async move { secrets.read(&reference).await.unwrap() }
        };
        let first_password = String::from_utf8(password(&connection).await.unwrap()).unwrap();
        let file = std::fs::read_to_string(fixture.infrastructure.paths.config_file()).unwrap();
        assert!(first_password.len() >= 32 && !file.contains(&first_password));

        model.renew_connection().await;
        let renewed = fixture.configuration().await.agents.connection.unwrap();
        assert_ne!(renewed.password, connection.password);
        assert_ne!(password(&renewed).await.unwrap(), first_password.as_bytes());
        assert_eq!(password(&connection).await, None);

        model.remove_dot(stored.targets[0].id).await;
        assert!(fixture.configuration().await.agents.connection.is_some());
        model.remove_dot(stored.targets[1].id).await;
        assert!(fixture.configuration().await.agents.is_default());
        assert_eq!(password(&renewed).await, None);
    }

    #[tokio::test]
    async fn the_tunnel_is_set_up_once_and_keeps_its_key() {
        let _language = test_language(Language::English);
        let fixture = Fixture::new();
        let model = create(&fixture).await;
        model.add_dot("Security").await;
        let error = |m: &AgentsModel| m.state.borrow().error;
        let folder = fixture.infrastructure.paths.config_file().parent().unwrap().to_owned();
        let (program, id) = (folder.join("tunnel-client.exe"), "tunnel_0123456789abcdef");
        std::fs::write(&program, "program").unwrap();
        std::fs::write(folder.join("cloudflared.exe"), "helper").unwrap();
        let key = |c: &str| format!("sk-{}", c.repeat(40));

        model.save_tunnel(id, &key("a")).await;
        assert_eq!(error(&model), tr("Agents_TunnelBadProgram"));
        model.choose_program(folder.join("cloudflared.exe"));
        assert_eq!(error(&model), tr("Agents_TunnelBadProgram"));
        model.choose_program(program.clone());
        model.save_tunnel("wrong", &key("a")).await;
        assert_eq!(error(&model), tr("Agents_TunnelBadId"));
        model.save_tunnel(id, "").await;
        assert_eq!(error(&model), tr("Agents_TunnelBadKey"));
        assert!(model.tunnel().is_none());

        model.save_tunnel(id, &key("a")).await;
        let first = fixture.configuration().await.agents.connection.unwrap().tunnel.unwrap();
        assert!(error(&model).is_empty() && model.state.borrow().draft.is_none());
        assert_eq!((first.program.as_str(), first.tunnel_id.as_str()), (program.to_str().unwrap(), id));
        assert_eq!(model.secrets.read(&first.key).await.unwrap().unwrap(), key("a").as_bytes());
        let file = std::fs::read_to_string(fixture.infrastructure.paths.config_file()).unwrap();
        assert!(!file.contains(&key("a")));

        // A changed program is allowed only when it is chosen again.
        std::fs::write(&program, "newer program").unwrap();
        model.edit_tunnel(Some(TunnelDraft::default()));
        model.save_tunnel("tunnel_fedcba9876543210", "").await;
        let second = model.tunnel().unwrap();
        assert_eq!((&second.key, &second.fingerprint), (&first.key, &first.fingerprint));
        model.choose_program(program);
        model.save_tunnel(id, &key("b")).await;
        let third = model.tunnel().unwrap();
        assert_ne!(third.fingerprint, first.fingerprint);
        assert_eq!(model.secrets.read(&first.key).await.unwrap(), None, "the replaced key");

        model.renew_connection().await;
        assert_eq!(model.tunnel().as_ref(), Some(&third));
        assert!(model.secrets.read(&third.key).await.unwrap().is_some());
        model.remove_dot(model.dot(0).unwrap().id).await;
        assert_eq!(model.secrets.read(&third.key).await.unwrap(), None);
    }

    #[tokio::test]
    async fn a_dot_that_could_not_be_saved_leaves_no_password() {
        let fixture = Fixture::new();
        let model = create(&fixture).await;
        std::fs::create_dir_all(fixture.infrastructure.paths.config_file()).unwrap();
        model.add_dot("Security").await;
        assert!(model.targets().is_empty() && model.connection().is_none());
        assert!(!model.state.borrow().error.is_empty());
    }

    #[tokio::test]
    #[ignore = "writes pictures"]
    async fn pictures() {
        crate::shots::prepare();
        for (language, suffix) in Language::ALL.map(|l| (l, l.code())) {
            let _language = test_language(language);
            let fixture = Fixture::with_registrations();
            fixture.infrastructure.cache.initialize().await.unwrap();
            let account = fixture.add(imap_account()).await;
            fixture.add(google_account()).await;
            let model = create(&fixture).await;
            model.change(|a| (a.enabled, a.targets) = (true, vec![demo::agent()])).await;
            model.add_dot("Security check").await;
            model.allow_account(0, true).await;
            let history = [
                (HandoffState::Waiting, Some(reasons::RETRY)),
                (HandoffState::Notified, None),
                (HandoffState::Read, None),
                (HandoffState::Failed, Some(reasons::NOT_READ)),
                (HandoffState::Delivered, None),
                (HandoffState::Unconfirmed, Some(reasons::UNCONFIRMED)),
                (HandoffState::Skipped, Some(reasons::RULE_NOT_ALLOWED)),
            ];
            model.state.borrow_mut().history = Some(history.map(|(s, r)| case(account.id, s, r)).into());
            let (window, lists) = create_window().unwrap();
            connect(&model, &window, lists);
            model.notify();
            crate::shots::take(&window, &format!("agents-tall-{suffix}"), 640, 1900);
            window.set_editing(false);
            crate::shots::take(&window, &format!("agents-set-{suffix}"), 640, 1700);
            crate::shots::take(&window, &format!("agents-small-{suffix}"), 520, 420);
            window.hide().unwrap();
        }
    }
}
