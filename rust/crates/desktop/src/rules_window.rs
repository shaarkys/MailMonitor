//! Rules window: ordered list, editor, dry run against cached messages, history, import and export.

use crate::{
    account_form::{self, update_model},
    agents_window,
    app::App,
    dialogs::{Dialogs, UnsavedChanges},
    display,
    rules_editor::{Context, Editor, field_names, sound_names},
    rules_paste, rules_text as text,
    strings::{capitalize, tr, trf},
    ui::{
        self, ConditionGroupItem, ConditionItem, RuleAccount, RuleCommand, RuleFields, RuleHistoryItem, RuleItem, RuleTestItem,
        RulesWindow,
    },
    windows::{ShowOptions, WindowKind},
};
use async_trait::async_trait;
use mailmonitor_application::{
    ApplicationError,
    agents::AgentHandoffService,
    providers::MailProviderRegistry,
    rules::{RuleProcessingService, RuleSimulationRequest, RuleSimulationResult},
};
use mailmonitor_core::{
    accounts::{AccessMode, AccountId, AccountSettings, MailProtocol, palette},
    agents::{AgentSettings, HandoffBlock, mask_secrets},
    configuration::{AppConfiguration, ConfigurationError},
    messages::MailFolder,
    providers::ProviderCapabilities,
    rules::{
        MAX_HISTORY_SUBJECT, MailRule, RuleAction, RuleActionKind, RuleCondition, RuleConditionGroup, RuleExecutionMode,
        RuleField, RuleHistoryOutcome, RuleHistoryQuery, RuleHistoryStore, RuleMatch, RuleOperator,
        transfer::{MAX_IMPORT_BYTES, RuleImportResult, RuleTransferService},
    },
};
use mailmonitor_security::text::clean_single_line;
use slint::{ComponentHandle, Model, ModelRc, SharedString, VecModel};
use std::{
    cell::{Cell, RefCell},
    collections::HashMap,
    io::Read as _,
    path::PathBuf,
    rc::{Rc, Weak},
    sync::Arc,
};
use tokio_util::sync::CancellationToken;
use uuid::Uuid;

ui::app_windows!(RulesWindow);

const EDITOR_TAB: i32 = 0;
const HISTORY_TAB: i32 = 2;
/// Most history entries shown.
const MAX_HISTORY: usize = 500;

/// Values of a message that a new rule starts with.
pub struct RuleSeed {
    pub account_id: AccountId,
    pub sender: Option<String>,
    pub subject: String,
}

/// What the window needs from the user and from the running application.
#[async_trait(?Send)]
pub trait Host {
    async fn confirm(&self, title: &str, message: &str, confirm: &str, destructive: bool) -> bool;
    async fn ask_unsaved(&self, title: &str, message: &str) -> UnsavedChanges;
    async fn message(&self, title: &str, message: &str);
    async fn save_file(&self, title: &str, name: &str, kind: &str, extension: &str, content: Vec<u8>) -> std::io::Result<bool>;
    async fn pick_file(&self, title: &str, kind: &str, extension: &str) -> Option<PathBuf>;
    async fn paste(&self, accounts: Vec<AccountSettings>) -> Vec<MailRule>;
    /// Dry run on cached messages of these accounts (empty = all); `None` when it failed.
    async fn simulate(&self, rule: MailRule, accounts: Vec<AccountId>, cancel: CancellationToken)
    -> Option<RuleSimulationResult>;
    /// The stored rules changed: cached messages are evaluated again and handovers that are no longer allowed cancelled.
    fn request_recompute(&self);
    fn supports_handoff(&self, account: &AccountSettings) -> bool;
    /// This version can reach agents of the kind.
    fn reaches_agent(&self, kind: &str) -> bool;
    /// Shows the settings for agents and waits until they are closed.
    async fn set_up_agents(&self);
    fn reports_spam(&self, account: &AccountSettings) -> bool;
    /// `None` when they could not be loaded.
    async fn folders(&self, account: AccountSettings) -> Option<Vec<MailFolder>>;
}

struct AppHost {
    dialogs: Dialogs,
    rules: Arc<RuleProcessingService>,
    providers: Arc<MailProviderRegistry>,
    agents: Arc<AgentHandoffService>,
    app: Weak<App>,
}

#[async_trait(?Send)]
impl Host for AppHost {
    async fn confirm(&self, title: &str, message: &str, confirm: &str, destructive: bool) -> bool {
        self.dialogs.confirm(title, message, confirm, destructive).await
    }
    async fn ask_unsaved(&self, title: &str, message: &str) -> UnsavedChanges {
        self.dialogs.ask_unsaved(title, message).await
    }
    async fn message(&self, title: &str, message: &str) {
        self.dialogs.message(title, message).await;
    }
    async fn save_file(&self, title: &str, name: &str, kind: &str, extension: &str, content: Vec<u8>) -> std::io::Result<bool> {
        self.dialogs.save_file(title, name, kind, extension, content).await
    }
    async fn pick_file(&self, title: &str, kind: &str, extension: &str) -> Option<PathBuf> {
        self.dialogs.pick_file(title, kind, &[extension]).await
    }
    async fn paste(&self, accounts: Vec<AccountSettings>) -> Vec<MailRule> {
        rules_paste::show(&self.dialogs.0, accounts).await
    }
    async fn simulate(
        &self,
        rule: MailRule,
        accounts: Vec<AccountId>,
        cancel: CancellationToken,
    ) -> Option<RuleSimulationResult> {
        let rules = self.rules.clone();
        // Evaluating thousands of messages would block the UI thread.
        let run = tokio::spawn(async move {
            let request =
                RuleSimulationRequest { accounts, max_messages: RuleSimulationRequest::MAX_MESSAGES_LIMIT, ..Default::default() };
            rules.simulate(&[rule], &request, &cancel).await
        });
        match run.await {
            Ok(Ok(result)) => return Some(result),
            Ok(Err(ApplicationError::Cancelled)) => {}
            Ok(Err(error)) => tracing::warn!(kind = ?std::mem::discriminant(&error), "A rule test failed"),
            Err(_) => tracing::warn!("A rule test failed"),
        }
        None
    }
    fn request_recompute(&self) {
        self.rules.request_recompute();
        self.agents.refresh();
    }
    fn supports_handoff(&self, account: &AccountSettings) -> bool {
        self.agents.supports_account(account)
    }
    fn reaches_agent(&self, kind: &str) -> bool {
        self.agents.is_available(kind)
    }
    async fn set_up_agents(&self) {
        if let Some(app) = self.app.upgrade() {
            agents_window::show(&app).await;
        }
    }
    fn reports_spam(&self, account: &AccountSettings) -> bool {
        self.providers.acquire_provider(account).is_ok_and(|l| l.provider().capabilities().has(ProviderCapabilities::REPORT_SPAM))
    }
    async fn folders(&self, account: AccountSettings) -> Option<Vec<MailFolder>> {
        let providers = self.providers.clone();
        let load = async {
            let lease = providers.acquire_provider(&account)?;
            lease.provider().get_folders(&CancellationToken::new()).await
        };
        load.await
            .inspect_err(
                |error| tracing::warn!(account = %account.id, category = ?error.category, "Listing folders for a rule failed"),
            )
            .ok()
    }
}

#[derive(Default)]
struct TestState {
    /// Index in the list of accounts; 0 = those of the rule, 1 = all.
    account: i32,
    results: Vec<RuleTestItem>,
    summary: (String, bool),
    running: Option<CancellationToken>,
}

#[derive(Default)]
struct HistoryState {
    all: bool,
    entries: Vec<RuleHistoryItem>,
    status: String,
    /// Counts the requests: only the last one may show its result.
    request: u64,
}

#[derive(Default)]
struct State {
    context: Rc<Context>,
    editors: Vec<Editor>,
    selected: Option<Uuid>,
    /// Only the rules that contain these words are listed.
    search: String,
    tab: i32,
    status: (String, bool),
    test: TestState,
    history: HistoryState,
}

impl State {
    fn position(&self, id: Uuid) -> Option<usize> {
        self.editors.iter().position(|e| e.id() == id)
    }
    fn index(&self) -> Option<usize> {
        self.position(self.selected?)
    }
    fn editor(&self) -> Option<&Editor> {
        Some(&self.editors[self.index()?])
    }
    /// The listed rules. A rule with unsaved edits never disappears while it is shown.
    fn listed(&self) -> impl Iterator<Item = &Editor> {
        self.editors.iter().filter(|e| e.matches(&self.search) || (self.selected == Some(e.id()) && e.is_dirty()))
    }
}

/// State and actions of the window; without the window, so that tests can run it.
pub struct RulesModel {
    configuration: Arc<crate::config_updater::ConfigurationUpdater>,
    transfer: Arc<dyn RuleTransferService>,
    history: Arc<dyn RuleHistoryStore>,
    host: Box<dyn Host>,
    state: RefCell<State>,
    /// A command does not start again while it runs.
    running: RefCell<Vec<RuleCommand>>,
    /// The question about unsaved changes is open.
    asking: Cell<bool>,
    changed: RefCell<Option<Rc<dyn Fn()>>>,
}

impl RulesModel {
    fn notify(&self) {
        let changed = self.changed.borrow().clone();
        if let Some(changed) = changed {
            changed();
        }
    }

    fn report(&self, text: impl Into<String>, error: bool) {
        self.state.borrow_mut().status = (text.into(), error);
        self.notify();
    }

    /// Changes the shown editor.
    fn edit<T>(&self, action: impl FnOnce(&mut Editor) -> T) -> Option<T> {
        let id = self.state.borrow().selected?;
        self.edit_rule(id, action)
    }

    fn edit_rule<T>(&self, id: Uuid, action: impl FnOnce(&mut Editor) -> T) -> Option<T> {
        let result = {
            let mut state = self.state.borrow_mut();
            let index = state.position(id)?;
            action(&mut state.editors[index])
        };
        self.notify();
        Some(result)
    }

    fn has_unsaved_changes(&self) -> bool {
        self.state.borrow().editor().is_some_and(Editor::is_dirty)
    }

    /// Shows another rule: the results of a test belong to the previous one.
    async fn set_selected(&self, id: Option<Uuid>) {
        self.cancel_test();
        let tab = {
            let mut state = self.state.borrow_mut();
            state.selected = id;
            state.test.results.clear();
            state.test.summary = Default::default();
            state.tab
        };
        self.notify();
        if tab == HISTORY_TAB {
            self.refresh_history().await;
        }
    }

    /// Reads the rules, accounts and limits; `select` is shown afterwards, otherwise the rule shown before or the first.
    async fn load(&self, select: Option<Uuid>) -> Result<(), ConfigurationError> {
        let mut configuration = self.configuration.load().await?;
        configuration.accounts.sort_by_key(|a| a.sort_order);
        let context = Rc::new(Context {
            cap: configuration.general.max_destructive_rule_actions_per_run.clamp(0, 1000),
            report_spam: configuration.accounts.iter().any(|a| self.host.reports_spam(a)),
            agent_kinds: {
                let kinds = configuration.agents.targets.iter().map(|t| t.kind.clone());
                kinds.filter(|kind| self.host.reaches_agent(kind)).collect()
            },
            without_handoff: configuration.accounts.iter().filter(|a| !self.host.supports_handoff(a)).map(|a| a.id).collect(),
            agents: RefCell::new(configuration.agents),
            accounts: configuration.accounts,
        });
        let mut rules = configuration.rules;
        rules.sort_by_key(|r| (r.order, r.id));
        let selected = {
            let state = &mut *self.state.borrow_mut();
            let keep = select.or(state.selected);
            state.editors = rules.into_iter().map(|r| Editor::new(r, context.clone(), false)).collect();
            state.context = context;
            state.history.all = configuration.ui.rule_history_all;
            if select.is_some() {
                state.search.clear();
            }
            keep.filter(|id| state.position(*id).is_some()).or(state.editors.first().map(Editor::id))
        };
        self.set_selected(selected).await;
        Ok(())
    }

    /// Selects a rule after asking about unsaved edits; false when the user stays or the rule does not exist.
    async fn select(&self, id: Uuid) -> bool {
        let shown = self.state.borrow().selected == Some(id);
        let selected = shown || (self.confirm_leave().await && self.state.borrow().position(id).is_some());
        if selected && !shown {
            self.set_selected(Some(id)).await;
        }
        self.notify();
        selected
    }

    /// Asks what happens to unsaved edits before the shown rule is left; true when the caller may continue.
    async fn confirm_leave(&self) -> bool {
        let edited = self.state.borrow().editor().filter(|e| e.is_dirty()).map(|e| (e.id(), e.list_name()));
        let Some((id, name)) = edited else { return true };
        if self.asking.replace(true) {
            return false;
        }
        let leave = match self.host.ask_unsaved(tr("Unsaved_Title"), &trf("Rules_UnsavedMessage", &[&name])).await {
            UnsavedChanges::Save => self.save(id).await,
            UnsavedChanges::Discard => {
                self.discard(id).await;
                true
            }
            UnsavedChanges::Cancel => false,
        };
        self.asking.set(false);
        leave
    }

    /// Starts an unsaved rule, prefilled from a message with `seed`.
    pub async fn start_new(&self, seed: Option<RuleSeed>) -> bool {
        if !self.confirm_leave().await {
            return false;
        }
        let rule = match seed {
            Some(seed) => rule_from_message(&seed),
            None => MailRule::new(Uuid::new_v4(), tr("Rules_NewRuleName")),
        };
        self.insert_new(rule, usize::MAX).await;
        true
    }

    async fn insert_new(&self, rule: MailRule, index: usize) {
        let id = rule.id;
        {
            let mut state = self.state.borrow_mut();
            let editor = Editor::new(rule, state.context.clone(), true);
            let index = index.min(state.editors.len());
            state.search.clear();
            state.editors.insert(index, editor);
            state.tab = EDITOR_TAB;
        }
        self.set_selected(Some(id)).await;
    }

    async fn run(self: Rc<Self>, command: RuleCommand) {
        if self.running.borrow().contains(&command) {
            return;
        }
        self.running.borrow_mut().push(command);
        let selected = self.state.borrow().selected;
        match (command, selected) {
            (RuleCommand::New, _) => _ = self.start_new(None).await,
            (RuleCommand::Paste, _) => self.paste().await,
            (RuleCommand::Import, _) => self.import().await,
            (RuleCommand::Export, _) => self.export().await,
            (RuleCommand::RefreshHistory, _) => self.refresh_history().await,
            (RuleCommand::ClearHistory, _) => self.clear_history().await,
            (_, None) => {}
            (RuleCommand::Save, Some(id)) => _ = self.save(id).await,
            (RuleCommand::Revert, Some(id)) => self.discard(id).await,
            (RuleCommand::Duplicate, Some(id)) => self.duplicate(id).await,
            (RuleCommand::Delete, Some(id)) => self.delete(id).await,
            (RuleCommand::MoveUp, Some(id)) => self.move_by(id, -1).await,
            (RuleCommand::MoveDown, Some(id)) => self.move_by(id, 1).await,
            (RuleCommand::AddCondition, Some(_)) => _ = self.edit(|e| e.add_condition(None)),
            (RuleCommand::AddGroup, Some(_)) => _ = self.edit(Editor::add_group),
            (RuleCommand::ReplaceConditions, Some(_)) => _ = self.edit(Editor::replace_conditions),
            (RuleCommand::LoadFolders, Some(id)) => self.load_folders(id).await,
            (RuleCommand::SetUpAgents, Some(_)) => self.set_up_agents().await,
            (RuleCommand::RunTest, Some(_)) => self.test().await,
        }
        self.running.borrow_mut().retain(|c| *c != command);
        self.notify();
    }

    // ----- Storing ---------------------------------------------------------------------------------------------------

    async fn store(&self, change: impl FnOnce(&AppConfiguration) -> Vec<MailRule>) -> bool {
        self.store_with_consent(|c| c.rules = change(c)).await
    }

    async fn store_with_consent(&self, change: impl FnOnce(&mut AppConfiguration)) -> bool {
        match self.configuration.update(change).await {
            Ok(saved) => *self.state.borrow().context.agents.borrow_mut() = saved.agents,
            Err(error) => {
                tracing::warn!(kind = ?std::mem::discriminant(&error), "The rules could not be saved");
                self.report(tr("Rules_SaveFailed"), true);
                return false;
            }
        }
        self.host.request_recompute();
        true
    }

    /// Checks and stores one rule; true when it was saved.
    async fn save(&self, id: Uuid) -> bool {
        let checked = {
            let state = self.state.borrow();
            let Some(editor) = state.position(id).map(|i| &state.editors[i]) else { return false };
            editor.errors().is_empty().then(|| (editor.build(), editor.handoff_allowed()))
        };
        let Some((rule, handoff_allowed)) = checked else {
            self.state.borrow_mut().tab = EDITOR_TAB;
            self.report(tr("Rules_FixProblems"), true);
            return false;
        };
        if !self.confirm_risk(id, Editor::new_risk).await {
            return false;
        }
        let mut stored = rule.clone();
        let saved = self
            .store_with_consent(|c| {
                let rules = &mut c.rules;
                match rules.iter_mut().find(|r| r.id == id) {
                    Some(existing) => {
                        // The rules may have been reordered while this one was edited.
                        stored.order = existing.order;
                        *existing = stored.clone();
                    }
                    None => {
                        stored.order = next_order(rules);
                        rules.push(stored.clone());
                    }
                }
                c.agents.allow_rule(&stored, handoff_allowed);
            })
            .await;
        if saved {
            tracing::info!(rule = %id, mode = ?stored.mode, enabled = stored.is_enabled, "Rule saved");
            self.edit_rule(id, |e| e.mark_saved(&rule, stored));
            self.report(tr("Rules_Saved"), false);
        }
        saved
    }

    /// A rule that deletes permanently, or moves messages that are already there, needs a last confirmation.
    async fn confirm_risk(&self, id: Uuid, risk: impl FnOnce(&Editor) -> Option<String>) -> bool {
        let message = {
            let state = self.state.borrow();
            state.position(id).and_then(|i| risk(&state.editors[i]))
        };
        match message {
            Some(message) => self.host.confirm(tr("Rules_RiskTitle"), &message, tr("Rules_RiskConfirm"), true).await,
            None => true,
        }
    }

    /// The check box of the list: stored at once, without the other edits. A new rule is only changed here.
    async fn set_enabled(&self, id: Uuid, enabled: bool) {
        let is_new = self.edit_rule(id, |e| {
            e.set_enabled(enabled);
            e.is_new()
        });
        if is_new != Some(false) {
            return;
        }
        if enabled && !self.confirm_risk(id, Editor::risk_when_enabled).await {
            self.edit_rule(id, |e| e.set_enabled(false));
            return;
        }
        let change = |c: &AppConfiguration| {
            let mut rules = c.rules.clone();
            rules.iter_mut().filter(|r| r.id == id).for_each(|r| r.is_enabled = enabled);
            rules
        };
        if self.store(change).await {
            self.edit_rule(id, |e| e.accept_enabled(enabled));
            self.report(tr(if enabled { "Rules_Enabled" } else { "Rules_Disabled" }), false);
        } else {
            self.edit_rule(id, |e| e.set_enabled(!enabled));
        }
    }

    async fn move_by(&self, id: Uuid, delta: isize) {
        let swap = |delta: isize| {
            let state = &mut *self.state.borrow_mut();
            let from = state.position(id)?;
            let to = from.checked_add_signed(delta).filter(|to| *to < state.editors.len())?;
            state.editors.swap(from, to);
            Some(state.editors.iter().filter(|e| !e.is_new()).map(Editor::id).collect::<Vec<_>>())
        };
        let Some(order) = swap(delta) else { return };
        self.notify();
        if self.store(|c| reorder(&c.rules, &order)).await {
            self.report(tr("Rules_OrderSaved"), false);
        } else {
            swap(-delta);
            self.notify();
        }
    }

    async fn duplicate(&self, id: Uuid) {
        let build = || {
            let state = self.state.borrow();
            state.position(id).map(|i| (state.editors[i].build(), i + 1))
        };
        let Some((shown, _)) = build() else { return };
        if !self.confirm_leave().await {
            return;
        }
        // A copy is reviewed like a new rule: it starts in simulation and without the authorization.
        let (source, index) = build().unwrap_or((shown, usize::MAX));
        let name = trf("Rules_CopyName", &[&source.name]);
        self.insert_new(MailRule { id: Uuid::new_v4(), name, ..source.as_imported_safe() }, index).await;
    }

    async fn delete(&self, id: Uuid) {
        let Some((is_new, name)) = self.state.borrow().editor().map(|e| (e.is_new(), e.list_name())) else { return };
        if !is_new {
            let message = trf("Rules_DeleteMessage", &[&name]);
            if !self.host.confirm(tr("Rules_DeleteTitle"), &message, tr("Rules_Delete"), true).await
                || !self.store(|c| c.rules.iter().filter(|r| r.id != id).cloned().collect()).await
            {
                return;
            }
            tracing::info!(rule = %id, "Rule deleted");
            self.report(tr("Rules_Deleted"), false);
        }
        self.remove(id, 0).await;
    }

    /// Takes a rule out of the list and shows the one that follows it, or with `back` = 1 the one before.
    async fn remove(&self, id: Uuid, back: usize) {
        let next = {
            let state = &mut *self.state.borrow_mut();
            let Some(index) = state.position(id) else { return };
            state.editors.remove(index);
            if state.selected.is_some_and(|s| s != id) {
                state.selected
            } else {
                state.editors.get(index.saturating_sub(back)).or(state.editors.last()).map(Editor::id)
            }
        };
        self.set_selected(next).await;
    }

    async fn discard(&self, id: Uuid) {
        let is_new = self.edit_rule(id, |e| {
            if !e.is_new() {
                e.revert();
            }
            e.is_new()
        });
        if is_new == Some(true) {
            self.remove(id, 1).await;
        }
    }

    // ----- Import and export -----------------------------------------------------------------------------------------

    async fn export(&self) {
        let failed = |error: &dyn std::fmt::Display| {
            tracing::warn!(%error, "The rules could not be exported");
            self.report(tr("Rules_ExportFailed"), true);
        };
        let mut rules = match self.configuration.load().await {
            Ok(configuration) => configuration.rules,
            Err(error) => return failed(&error),
        };
        if rules.is_empty() {
            return self.report(tr("Rules_ExportNothing"), true);
        }
        rules.sort_by_key(|r| (r.order, r.id));
        let (count, transfer) = (rules.len().to_string(), self.transfer.clone());
        let content = match tokio::task::spawn_blocking(move || transfer.export(&rules)).await {
            Ok(Ok(content)) => content,
            Ok(Err(error)) => return failed(&error),
            Err(error) => return failed(&error),
        };
        match self
            .host
            .save_file(tr("Rules_ExportTip"), tr("Rules_ExportFileName"), tr("Rules_JsonFileType"), "json", content)
            .await
        {
            Ok(true) => {
                tracing::info!(count, "Rules exported");
                self.report(trf("Rules_Exported", &[&count]), false);
            }
            Ok(false) => {}
            Err(error) => failed(&error.kind()),
        }
    }

    async fn import(&self) {
        if !self.confirm_leave().await {
            return;
        }
        let Some(path) = self.host.pick_file(tr("Rules_ImportTitle"), tr("Rules_JsonFileType"), "json").await else { return };
        match self.read_import(path).await {
            Ok(result) => self.add_imported(result).await,
            Err(error) => {
                tracing::warn!(kind = ?error.kind(), "Rules could not be imported");
                self.report(tr("Rules_ImportFailed"), true);
            }
        }
    }

    async fn read_import(&self, path: PathBuf) -> std::io::Result<RuleImportResult> {
        let configuration = self.configuration.load().await.map_err(std::io::Error::other)?;
        let transfer = self.transfer.clone();
        let read = move || {
            let mut source = vec![];
            std::fs::File::open(path)?.take(MAX_IMPORT_BYTES as u64 + 1).read_to_end(&mut source)?;
            let existing: Vec<_> = configuration.rules.iter().map(|r| r.id).collect();
            Ok(transfer.import(&source, &existing, &configuration.accounts))
        };
        tokio::task::spawn_blocking(read).await.map_err(std::io::Error::other)?
    }

    /// Shows the notices of an import and adds its rules after a confirmation.
    async fn add_imported(&self, result: RuleImportResult) {
        let notices: Vec<_> = result.notices.iter().take(30).map(|n| format!("• {}", text::transfer_notice(n))).collect();
        let with_notices =
            |text: &str| if notices.is_empty() { text.to_owned() } else { format!("{text}\n\n{}", notices.join("\n")) };
        let title = tr("Rules_ImportTitle");
        if result.rules.is_empty() {
            return self.host.message(title, &with_notices(tr("Rules_ImportNothing"))).await;
        }
        let message = with_notices(&trf("Rules_ImportConfirmMessage", &[&result.rules.len().to_string()]));
        if self.host.confirm(title, &message, tr("Rules_ImportConfirm"), false).await {
            self.add_rules(result.rules, "json").await;
        }
    }

    async fn paste(&self) {
        if !self.confirm_leave().await {
            return;
        }
        let accounts = self.state.borrow().context.accounts.clone();
        let rules = self.host.paste(accounts).await;
        if !rules.is_empty() {
            self.add_rules(rules, "popman-text").await;
        }
    }

    /// Appends rules in simulation mode, without authorization and with unused ids, and shows the first of them.
    async fn add_rules(&self, rules: Vec<MailRule>, source: &str) {
        let (count, mut first) = (rules.len(), None);
        let stored = self
            .store(|c| {
                let mut all = c.rules.clone();
                for rule in rules {
                    let mut rule = rule.as_imported_safe();
                    if rule.id.is_nil() || all.iter().any(|r| r.id == rule.id) {
                        rule.id = Uuid::new_v4();
                    }
                    rule.order = next_order(&all);
                    first.get_or_insert(rule.id);
                    all.push(rule);
                }
                all
            })
            .await;
        if !stored {
            return;
        }
        tracing::info!(count, source, "Rules added");
        if self.load(first).await.is_ok() {
            self.report(trf("Rules_Added", &[&count.to_string()]), false);
        }
    }

    async fn load_folders(&self, id: Uuid) {
        let account = self.edit_rule(id, Editor::folder_account).flatten();
        if let Some(account) = account {
            let folders = self.host.folders(account).await;
            self.edit_rule(id, |e| e.set_folders(folders));
        }
    }

    async fn set_up_agents(&self) {
        self.host.set_up_agents().await;
        match self.configuration.load().await {
            Ok(configuration) => {
                let state = &mut *self.state.borrow_mut();
                *state.context.agents.borrow_mut() = configuration.agents;
                state.editors.iter_mut().for_each(Editor::agents_changed);
            }
            Err(error) => tracing::warn!(%error, "The settings for agents could not be read"),
        }
    }

    // ----- Test ------------------------------------------------------------------------------------------------------

    fn cancel_test(&self) {
        if let Some(running) = self.state.borrow_mut().test.running.take() {
            running.cancel();
        }
    }

    /// Dry run of the rule as shown, also unsaved. Nothing is stored, executed or downloaded.
    async fn test(&self) {
        self.cancel_test();
        let cancel = CancellationToken::new();
        let prepared = {
            let state = &mut *self.state.borrow_mut();
            // A disabled rule is often exactly the one to be tried.
            let rule =
                state.editor().filter(|e| e.errors().is_empty()).map(|e| MailRule { is_enabled: true, order: 0, ..e.build() });
            let accounts = match (state.test.account, &rule) {
                (0, Some(rule)) => rule.account_scope.clone(),
                (index, _) => {
                    let chosen = usize::try_from(index - 2).ok().and_then(|i| state.context.accounts.get(i));
                    chosen.map(|a| a.id).into_iter().collect()
                }
            };
            state.test.results.clear();
            state.test.summary = if rule.is_some() { Default::default() } else { (tr("RuleTest_FixProblems").into(), true) };
            state.test.running = rule.is_some().then(|| cancel.clone());
            // The settings as stored, with the consent as shown.
            let mut agents = state.context.agents.borrow().clone();
            if let (Some(rule), Some(editor)) = (&rule, state.editor()) {
                agents.allow_rule(rule, editor.handoff_allowed());
            }
            rule.map(|r| (r, accounts, agents))
        };
        self.notify();
        let Some((rule, accounts, agents)) = prepared else { return };
        let result = self.host.simulate(rule.clone(), accounts, cancel.clone()).await;
        if cancel.is_cancelled() {
            return;
        }
        {
            let state = &mut *self.state.borrow_mut();
            state.test.running = None;
            match result {
                None => state.test.summary = (tr("RuleTest_Failed").into(), true),
                Some(result) => {
                    let accounts = by_id(&state.context);
                    let show = |item: &mailmonitor_application::rules::RuleSimulationItem| {
                        let account = accounts.get(&item.key.account_id).copied();
                        let matched = item.result.matches.iter().find(|m| m.rule.id == rule.id);
                        let mut effects: Vec<_> = matched.map(|m| describe_effect(&rule, m, account)).into_iter().collect();
                        effects.extend(describe_handoff(&state.context, &agents, &rule, account, &item.subject));
                        effects.retain(|e| !e.is_empty());
                        RuleTestItem {
                            subject: subject(&item.subject),
                            account: account_name(account),
                            effect: effects.join(" · ").into(),
                        }
                    };
                    state.test.results = result.matches.iter().map(show).collect();
                    let mut summary =
                        trf("RuleTest_Summary", &[&result.matches.len().to_string(), &result.messages_evaluated.to_string()]);
                    if !result.warnings.is_empty() {
                        summary = format!("{summary} {}", trf("RuleTest_Warnings", &[&text::warning_summary(&result.warnings)]));
                    }
                    state.test.summary = (summary, false);
                }
            }
        }
        self.notify();
    }

    // ----- History ---------------------------------------------------------------------------------------------------

    async fn show_tab(&self, tab: i32) {
        let changed = std::mem::replace(&mut self.state.borrow_mut().tab, tab) != tab;
        if changed && tab == HISTORY_TAB {
            self.refresh_history().await;
        }
    }

    async fn show_all_history(&self, all: bool) {
        self.state.borrow_mut().history.all = all;
        if let Err(error) = self.configuration.update_ui(|ui| ui.rule_history_all = all).await {
            tracing::warn!(%error, "The choice for the rule history could not be saved");
        }
        self.refresh_history().await;
    }

    /// The rule whose history is shown: `Some(None)` = all rules, `None` = nothing, because a new rule has no history.
    fn history_scope(&self) -> Option<Option<Uuid>> {
        let state = self.state.borrow();
        if state.history.all { Some(None) } else { state.editor().filter(|e| !e.is_new()).map(|e| Some(e.id())) }
    }

    async fn refresh_history(&self) {
        let scope = self.history_scope();
        let request = {
            let history = &mut self.state.borrow_mut().history;
            history.request += 1;
            history.request
        };
        let loaded = match scope {
            Some(rule_id) => self.history.query(RuleHistoryQuery { rule_id, account_id: None, limit: MAX_HISTORY }).await,
            None => Ok(vec![]),
        };
        {
            let state = &mut *self.state.borrow_mut();
            if state.history.request != request {
                return;
            }
            let accounts = by_id(&state.context);
            state.history.status = match &loaded {
                Ok(entries) if entries.is_empty() => tr("RuleHistory_Empty").into(),
                Ok(entries) => trf("RuleHistory_Count", &[&entries.len().to_string()]),
                Err(error) => {
                    tracing::warn!(%error, "The rule history could not be read");
                    tr("RuleHistory_Failed").into()
                }
            };
            let entries = loaded.unwrap_or_default().into_iter().map(|entry| RuleHistoryItem {
                subject: subject(entry.subject.as_deref().unwrap_or_default()),
                time: display::date_time(Some(entry.time_utc)).into(),
                rule: clean_single_line(&entry.rule_name, 100).into(),
                account: account_name(accounts.get(&entry.message.account_id).copied()),
                action: text::action_with_argument(&RuleAction { kind: entry.action, argument: entry.action_argument }).into(),
                outcome: text::history_outcome(entry.outcome).into(),
                reason: capitalize(&text::history_reason(entry.reason.as_deref())).into(),
                failed: entry.outcome == RuleHistoryOutcome::Failed,
            });
            state.history.entries = entries.collect();
        }
        self.notify();
    }

    async fn clear_history(&self) {
        let Some(scope) = self.history_scope() else { return };
        let name = self.state.borrow().editor().map(Editor::list_name).unwrap_or_default();
        let message = match scope {
            None => tr("RuleHistory_ClearAllConfirm").into(),
            Some(_) => trf("RuleHistory_ClearRuleConfirm", &[&name]),
        };
        if !self.host.confirm(tr("RuleHistory_ClearTitle"), &message, tr("RuleHistory_Clear"), true).await {
            return;
        }
        if let Err(error) = self.history.clear(scope).await {
            tracing::warn!(%error, "The rule history could not be cleared");
            self.state.borrow_mut().history.status = tr("RuleHistory_Failed").into();
            return self.notify();
        }
        self.refresh_history().await;
    }
}

fn by_id(context: &Context) -> HashMap<AccountId, &AccountSettings> {
    context.accounts.iter().map(|a| (a.id, a)).collect()
}

fn subject(value: &str) -> SharedString {
    let text = clean_single_line(value, MAX_HISTORY_SUBJECT);
    if text.is_empty() { tr("Common_NoSubject").into() } else { text.into() }
}

fn account_name(account: Option<&AccountSettings>) -> SharedString {
    account.map_or_else(|| tr("Common_UnknownAccount").into(), |a| clean_single_line(&a.display_name, 100).into())
}

fn next_order(rules: &[MailRule]) -> i32 {
    rules.iter().map(|r| r.order).max().map_or(0, |o| o.saturating_add(1))
}

/// Numbers the stored rules in the given order; rules that it does not name follow.
fn reorder(stored: &[MailRule], order: &[Uuid]) -> Vec<MailRule> {
    let mut rules = stored.to_vec();
    rules.sort_by_key(|r| (order.iter().position(|id| *id == r.id).unwrap_or(usize::MAX), r.order, r.id));
    for (index, rule) in rules.iter_mut().enumerate() {
        rule.order = index as i32;
    }
    rules
}

/// A rule for messages like this one: same sender and subject, in its account. It highlights in simulation mode.
fn rule_from_message(seed: &RuleSeed) -> MailRule {
    let sender = clean_single_line(seed.sender.as_deref().unwrap_or_default(), 320);
    let subject = clean_single_line(&seed.subject, 200);
    let name = if sender.is_empty() {
        tr("Rules_NewRuleName").into()
    } else {
        trf("Rules_FromMessageName", &[&clean_single_line(&sender, 60)])
    };
    let conditions =
        [(RuleField::SenderAddress, RuleOperator::Equals, sender), (RuleField::Subject, RuleOperator::Contains, subject)]
            .into_iter()
            .filter(|c| !c.2.is_empty())
            .map(|(field, operator, value)| RuleCondition {
                field,
                operator,
                value,
                header_name: None,
                case_sensitive: false,
                negate: false,
            })
            .collect();
    MailRule {
        account_scope: vec![seed.account_id],
        conditions: RuleConditionGroup { conditions, ..Default::default() },
        actions: vec![RuleAction { kind: RuleActionKind::Highlight, argument: Some(palette::COLORS[0].into()) }],
        ..MailRule::new(Uuid::new_v4(), name)
    }
}

/// What the rule would do to one message. Colours and categories always apply, silence and sound only in active mode; actions
/// on the server also need an account with manage access and, when they move mail, the authorization.
fn describe_effect(rule: &MailRule, matched: &RuleMatch, account: Option<&AccountSettings>) -> String {
    let describe = |action: &RuleAction| {
        let kind = action.kind;
        let text = text::action_with_argument(action);
        let state = if !kind.is_executed_per_message() {
            if !(matched.is_simulation && matches!(kind, RuleActionKind::SuppressNotification | RuleActionKind::PlaySound)) {
                return text;
            }
            "RuleTest_SimulationOnly"
        } else if !matched.actions.iter().any(|a| a.kind == kind) {
            if kind.is_destructive() && !rule.destructive_actions_authorized {
                "RuleHistory_Reason_NotAuthorized"
            } else if rule.actions.iter().any(|a| a.kind == RuleActionKind::Protect) {
                "RuleHistory_Reason_Protected"
            } else {
                "RuleHistory_Reason_ConflictingDestructiveAction"
            }
        } else if matched.is_simulation {
            "RuleTest_SimulationOnly"
        } else if kind == RuleActionKind::MarkForDeletion
            || (kind == RuleActionKind::MarkRead && account.is_some_and(|a| a.protocol == MailProtocol::Pop3))
        {
            // POP3 has no read state on the server: the message is marked in this application, also for a read-only account.
            "RuleHistory_Reason_LocalOnly"
        } else if account.is_none_or(|a| a.access_mode != AccessMode::Manage) {
            "RuleHistory_Reason_ReadOnlyAccount"
        } else {
            "RuleTest_WouldRun"
        };
        trf("RuleTest_ActionState", &[&text, tr(state)])
    };
    rule.actions.iter().map(describe).collect::<Vec<_>>().join(" · ")
}

/// What handing over would do to one message, with the subject as the agent would get it.
fn describe_handoff(
    context: &Context,
    agents: &AgentSettings,
    rule: &MailRule,
    account: Option<&AccountSettings>,
    subject: &str,
) -> Option<String> {
    let name = text::handoff(agents.target(rule.agent_handoff.as_ref()?.target_id));
    let block = account.map_or(Some(HandoffBlock::AccountNotAllowed), |a| context.check_handoff(agents, a, rule));
    let state = match block {
        _ if rule.mode == RuleExecutionMode::Simulation => tr("RuleTest_SimulationOnly").to_owned(),
        Some(block) => agents_window::reason_text(block.code()),
        None => tr("RuleTest_WouldRun").to_owned(),
    };
    let subject = mask_secrets(&clean_single_line(subject, MAX_HISTORY_SUBJECT));
    Some(format!("{}, {}", trf("RuleTest_ActionState", &[&name, &state]), trf("RuleTest_HandoffSubject", &[&subject])))
}

// ----- Window --------------------------------------------------------------------------------------------------------

/// Lists that are updated in place, so that the focused control survives.
#[derive(Default)]
struct Lists {
    rules: Rc<VecModel<RuleItem>>,
    errors: Rc<VecModel<SharedString>>,
    notices: Rc<VecModel<SharedString>>,
    accounts: Rc<VecModel<RuleAccount>>,
    conditions: Rc<VecModel<ConditionItem>>,
    groups: Rc<VecModel<ConditionGroupItem>>,
    group_conditions: RefCell<Vec<Rc<VecModel<ConditionItem>>>>,
    folders: Rc<VecModel<SharedString>>,
    destructive: Rc<VecModel<SharedString>>,
    handoffs: Rc<VecModel<SharedString>>,
    test_accounts: Rc<VecModel<SharedString>>,
    results: Rc<VecModel<RuleTestItem>>,
    history: Rc<VecModel<RuleHistoryItem>>,
}

impl Lists {
    fn condition(&self, group: Option<usize>, index: usize) -> Option<ConditionItem> {
        match group {
            None => self.conditions.row_data(index),
            Some(group) => self.group_conditions.borrow().get(group)?.row_data(index),
        }
    }

    fn update_groups(&self, editor: &Editor) {
        let mut rows = self.group_conditions.borrow_mut();
        rows.resize_with(editor.groups().len(), Rc::default);
        let groups = editor.groups().iter().zip(rows.iter()).map(|(group, rows)| {
            update_model(rows, group.rows.iter().map(|r| r.item()).collect());
            ConditionGroupItem { mode: group.mode(), conditions: ModelRc::from(rows.clone()) }
        });
        update_model(&self.groups, groups.collect());
    }
}

fn create_window() -> Result<(RulesWindow, Rc<Lists>), slint::PlatformError> {
    let window = RulesWindow::new()?;
    let lists = Rc::new(Lists::default());
    window.set_rules(ModelRc::from(lists.rules.clone()));
    window.set_errors(ModelRc::from(lists.errors.clone()));
    window.set_notices(ModelRc::from(lists.notices.clone()));
    window.set_accounts(ModelRc::from(lists.accounts.clone()));
    window.set_conditions(ModelRc::from(lists.conditions.clone()));
    window.set_groups(ModelRc::from(lists.groups.clone()));
    window.set_folders(ModelRc::from(lists.folders.clone()));
    window.set_destructive_actions(ModelRc::from(lists.destructive.clone()));
    window.set_handoff_targets(ModelRc::from(lists.handoffs.clone()));
    window.set_test_accounts(ModelRc::from(lists.test_accounts.clone()));
    window.set_test_results(ModelRc::from(lists.results.clone()));
    window.set_history(ModelRc::from(lists.history.clone()));
    window.set_field_names(ui::texts(field_names()));
    window.set_sounds(ui::texts(sound_names()));
    window.set_colors(ui::model(account_form::color_choices(None)));
    Ok((window, lists))
}

fn render(model: &RulesModel, window: &RulesWindow, lists: &Lists) {
    let strings = |texts: &[String]| texts.iter().map(SharedString::from).collect::<Vec<_>>();
    let state = model.state.borrow();
    update_model(&lists.rules, state.listed().map(Editor::item).collect());
    window.set_rule_count(state.editors.len() as i32);
    window.set_has_rule(state.editor().is_some());
    if window.get_search() != state.search {
        window.set_search(state.search.as_str().into());
    }
    window.set_status(state.status.0.as_str().into());
    window.set_status_error(state.status.1);
    let accounts = state.context.accounts.iter().map(|a| account_name(Some(a)));
    let general = ["RuleTest_RuleAccounts", "RuleTest_AllAccounts"].map(|key| tr(key).into());
    update_model(&lists.test_accounts, general.into_iter().chain(accounts).collect());
    update_model(&lists.results, state.test.results.clone());
    window.set_test_account(state.test.account);
    window.set_test_summary(state.test.summary.0.as_str().into());
    window.set_test_error(state.test.summary.1);
    window.set_test_running(state.test.running.is_some());
    update_model(&lists.history, state.history.entries.clone());
    window.set_history_status(state.history.status.as_str().into());
    window.set_all_history(state.history.all);
    if let Some(editor) = state.editor() {
        update_model(&lists.errors, strings(editor.errors()));
        update_model(&lists.notices, strings(editor.notices()));
        update_model(&lists.accounts, editor.accounts());
        update_model(&lists.conditions, editor.conditions().iter().map(|r| r.item()).collect());
        lists.update_groups(editor);
        update_model(&lists.folders, editor.folder_names());
        update_model(&lists.destructive, editor.destructive_names());
        update_model(&lists.handoffs, editor.handoff_names());
        window.set_detail(editor.detail());
        if window.get_fields() != *editor.fields() {
            window.set_fields(editor.fields().clone());
        }
    }
    window.set_selected(state.listed().position(|e| state.selected == Some(e.id())).map_or(-1, |i| i as i32));
    let tab = state.tab;
    drop(state);
    if window.get_tab() != tab {
        window.set_tab(tab);
    }
}

fn connect(model: &Rc<RulesModel>, window: &RulesWindow, lists: Rc<Lists>) {
    let (weak_model, weak, shown) = (Rc::downgrade(model), window.as_weak(), lists.clone());
    *model.changed.borrow_mut() = Some(Rc::new(move || {
        if let (Some(model), Some(window)) = (weak_model.upgrade(), weak.upgrade()) {
            render(&model, &window, &shown);
        }
    }));
    let id_at = |model: &RulesModel, index: i32| model.state.borrow().listed().nth(index as usize).map(Editor::id);
    let (searching, weak) = (model.clone(), window.as_weak());
    window.on_searched(move || {
        let Some(window) = weak.upgrade() else { return };
        searching.state.borrow_mut().search = window.get_search().into();
        searching.notify();
    });
    let selecting = model.clone();
    window.on_select(move |index| {
        let (Some(id), model) = (id_at(&selecting, index), selecting.clone()) else { return };
        ui::spawn(async move { _ = model.select(id).await });
    });
    let (enabling, rows) = (model.clone(), lists.clone());
    window.on_enable_toggled(move |index| {
        let (Some(id), Some(item)) = (id_at(&enabling, index), rows.rules.row_data(index as usize)) else { return };
        let model = enabling.clone();
        ui::spawn(async move { model.set_enabled(id, item.enabled).await });
    });
    let (editing, weak) = (model.clone(), window.as_weak());
    window.on_edited(move || {
        let Some(fields) = weak.upgrade().map(|w| -> RuleFields { w.get_fields() }) else { return };
        let started_moving = editing.edit(|e| {
            let before = e.moving();
            e.edit(fields);
            e.moving().is_some() && e.moving() != before
        });
        if started_moving == Some(true) {
            // The warning and the authorization appear below; their place is known after this event.
            let weak = weak.clone();
            ui::later(move || {
                if let Some(window) = weak.upgrade() {
                    window.invoke_show_authorization();
                }
            });
        }
    });
    let (editing, rows) = (model.clone(), lists.clone());
    window.on_account_toggled(move |index| {
        if let Some(account) = rows.accounts.row_data(index as usize) {
            editing.edit(|e| e.toggle_account(index as usize, account.selected));
        }
    });
    let group = |index: i32| usize::try_from(index).ok();
    let (editing, rows) = (model.clone(), lists.clone());
    window.on_condition_edited(move |number, index| {
        if let Some(item) = rows.condition(group(number), index as usize) {
            editing.edit(|e| e.edit_condition(group(number), index as usize, &item));
        }
    });
    let (editing, rows) = (model.clone(), lists.clone());
    window.on_group_edited(move |number| {
        if let Some(item) = rows.groups.row_data(number as usize) {
            editing.edit(|e| e.edit_group(number as usize, item.mode));
        }
    });
    let editing = model.clone();
    window.on_add_condition(move |number| _ = editing.edit(|e| e.add_condition(group(number))));
    // A list must not lose the row whose button is being handled.
    let editing = model.clone();
    window.on_remove_condition(move |number, index| {
        let model = editing.clone();
        ui::later(move || _ = model.edit(|e| e.remove_condition(group(number), index as usize)));
    });
    let editing = model.clone();
    window.on_remove_group(move |number| {
        let model = editing.clone();
        ui::later(move || _ = model.edit(|e| e.remove_group(number as usize)));
    });
    let editing = model.clone();
    window.on_folder_picked(move |index| _ = editing.edit(|e| e.pick_folder(index as usize)));
    let tabs = model.clone();
    window.on_tab_shown(move |tab| {
        let model = tabs.clone();
        ui::spawn(async move { model.show_tab(tab).await });
    });
    let (history, weak) = (model.clone(), window.as_weak());
    window.on_all_history_toggled(move || {
        let (Some(all), model) = (weak.upgrade().map(|w| w.get_all_history()), history.clone()) else { return };
        ui::spawn(async move { model.show_all_history(all).await });
    });
    let choosing = model.clone();
    window.on_test_account_chosen(move |index| choosing.state.borrow_mut().test.account = index);
    let commands = model.clone();
    window.on_command(move |command| ui::spawn(commands.clone().run(command)));
}

thread_local! {
    static OPEN: RefCell<Weak<RulesModel>> = RefCell::default();
}

/// Shows the rules window (one at most) and starts a new rule with `seed`. Returns while it is open.
pub async fn show(app: &Rc<App>, seed: Option<RuleSeed>) {
    if app.windows.activate(WindowKind::Rules) {
        let model = OPEN.with_borrow(Weak::upgrade);
        if let (Some(model), Some(seed)) = (model, seed) {
            model.start_new(Some(seed)).await;
        }
        return;
    }
    let services = &app.services;
    let model = Rc::new(RulesModel {
        configuration: services.configuration.clone(),
        transfer: services.infrastructure.rule_transfer.clone(),
        history: services.infrastructure.rules.clone(),
        host: Box::new(AppHost {
            dialogs: app.dialogs.clone(),
            rules: services.rules.clone(),
            providers: services.providers.clone(),
            agents: services.agents.clone(),
            app: Rc::downgrade(app),
        }),
        state: RefCell::default(),
        running: RefCell::default(),
        asking: Cell::new(false),
        changed: RefCell::default(),
    });
    let failed = |error: &dyn std::fmt::Display| {
        tracing::error!(%error, "The rules window could not be opened");
        app.notify(tr("Rules_Title"), tr("Notify_WindowFailed"), true);
    };
    if let Err(error) = model.load(None).await {
        return failed(&error);
    }
    if app.windows.activate(WindowKind::Rules) {
        return;
    }
    let (window, lists) = match create_window() {
        Ok(created) => created,
        Err(error) => return failed(&error),
    };
    connect(&model, &window, lists);
    if seed.is_some() {
        model.start_new(seed).await;
    }
    model.notify();

    let id = Rc::new(Cell::new(0));
    let (windows, closing, window_id) = (Rc::downgrade(&app.windows), model.clone(), id.clone());
    let guard = move || {
        if !closing.has_unsaved_changes() {
            return true;
        }
        let (windows, model, id) = (windows.clone(), closing.clone(), window_id.get());
        ui::spawn(async move {
            if model.confirm_leave().await
                && let Some(windows) = windows.upgrade()
            {
                windows.close(id);
            }
        });
        false
    };
    id.set(
        app.windows
            .show(&window, ShowOptions { kind: Some(WindowKind::Rules), guard: Some(Rc::new(guard)), ..Default::default() }),
    );
    let (windows, window_id) = (Rc::downgrade(&app.windows), id.clone());
    window.on_done(move || {
        if let Some(windows) = windows.upgrade() {
            windows.request_close(window_id.get());
        }
    });
    OPEN.set(Rc::downgrade(&model));
    app.windows.on_closed(id.get(), move || model.cancel_test());
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{
        account_form::testing::Fixture,
        config_updater::ConfigurationUpdater,
        rules_editor::testing::rule,
        strings::{Language, test_language},
    };
    use chrono::Utc;
    use mailmonitor_application::rules::RuleSimulationItem;
    use mailmonitor_core::{
        agents::AgentTarget,
        configuration::ConfigurationStore as _,
        messages::MessageKey,
        rules::{RuleEvaluationResult, RuleExecutionMode, RuleHistoryEntry, history_reasons},
    };

    struct Shared {
        fixture: Fixture,
        /// What the user pastes and what the evaluation answers; `None` fails, `hold` waits for the cancellation.
        pasted: RefCell<Vec<MailRule>>,
        result: RefCell<Option<RuleSimulationResult>>,
        hold: Cell<bool>,
        simulated: RefCell<Vec<(MailRule, Vec<AccountId>)>>,
        saved: RefCell<Option<Vec<u8>>>,
        picked: RefCell<Option<PathBuf>>,
        recomputed: Cell<usize>,
    }

    #[async_trait(?Send)]
    impl Host for Rc<Shared> {
        async fn confirm(&self, title: &str, message: &str, _: &str, _: bool) -> bool {
            self.fixture.answers.asked.borrow_mut().push((title.into(), message.into()));
            self.fixture.answers.confirm.get()
        }
        async fn ask_unsaved(&self, title: &str, message: &str) -> UnsavedChanges {
            self.fixture.answers.asked.borrow_mut().push((title.into(), message.into()));
            self.fixture.answers.unsaved.get()
        }
        async fn message(&self, title: &str, message: &str) {
            self.fixture.answers.asked.borrow_mut().push((title.into(), message.into()));
        }
        async fn save_file(&self, _: &str, _: &str, _: &str, _: &str, content: Vec<u8>) -> std::io::Result<bool> {
            *self.saved.borrow_mut() = Some(content);
            Ok(true)
        }
        async fn pick_file(&self, _: &str, _: &str, _: &str) -> Option<PathBuf> {
            self.picked.borrow().clone()
        }
        async fn paste(&self, _: Vec<AccountSettings>) -> Vec<MailRule> {
            self.pasted.borrow().clone()
        }
        async fn simulate(
            &self,
            rule: MailRule,
            accounts: Vec<AccountId>,
            cancel: CancellationToken,
        ) -> Option<RuleSimulationResult> {
            self.simulated.borrow_mut().push((rule, accounts));
            if self.hold.get() {
                cancel.cancelled().await;
            }
            self.result.borrow().clone()
        }
        fn request_recompute(&self) {
            self.recomputed.set(self.recomputed.get() + 1);
        }
        fn supports_handoff(&self, account: &AccountSettings) -> bool {
            account.display_name != "Read only"
        }
        fn reaches_agent(&self, kind: &str) -> bool {
            kind == "test"
        }
        /// Turns the handover on and allows the first account.
        async fn set_up_agents(&self) {
            let store = &self.fixture.infrastructure.configuration;
            let mut configuration = store.load().await.unwrap();
            configuration.agents.set_enabled(true);
            let account = configuration.accounts[0].clone();
            configuration.agents.allow_account(&account, true);
            store.save(&configuration).await.unwrap();
        }
        fn reports_spam(&self, _: &AccountSettings) -> bool {
            false
        }
        async fn folders(&self, _: AccountSettings) -> Option<Vec<MailFolder>> {
            Some(vec![])
        }
    }

    impl Shared {
        async fn rules(&self) -> Vec<MailRule> {
            let mut rules = self.fixture.configuration().await.rules;
            rules.sort_by_key(|r| r.order);
            rules
        }
        async fn names(&self) -> Vec<String> {
            self.rules().await.into_iter().map(|r| r.name).collect()
        }
        fn file(&self, content: &[u8]) {
            let path = self.fixture.infrastructure.paths.data_directory().join("rules-to-import.json");
            std::fs::write(&path, content).unwrap();
            *self.picked.borrow_mut() = Some(path);
        }
    }

    fn accounts() -> [AccountSettings; 2] {
        let account = |name, order, access_mode| AccountSettings {
            sort_order: order,
            access_mode,
            ..AccountSettings::new(AccountId::new_random(), name, MailProtocol::Imap)
        };
        [account("Personal", 0, AccessMode::Manage), account("Read only", 1, AccessMode::ReadOnly)]
    }

    /// The model with stored rules and the two accounts.
    async fn create(rules: Vec<MailRule>) -> (Rc<Shared>, Rc<RulesModel>) {
        let fixture = Fixture::new();
        let store = fixture.infrastructure.configuration.clone();
        store.save(&AppConfiguration { accounts: accounts().into(), rules, ..Default::default() }).await.unwrap();
        let shared = Rc::new(Shared {
            pasted: RefCell::default(),
            result: RefCell::default(),
            hold: Cell::new(false),
            simulated: RefCell::default(),
            saved: RefCell::default(),
            picked: RefCell::default(),
            recomputed: Cell::new(0),
            fixture,
        });
        let infrastructure = &shared.fixture.infrastructure;
        let model = Rc::new(RulesModel {
            configuration: Arc::new(ConfigurationUpdater::new(store, shared.fixture.gate.clone())),
            transfer: infrastructure.rule_transfer.clone(),
            history: infrastructure.rules.clone(),
            host: Box::new(shared.clone()),
            state: RefCell::default(),
            running: RefCell::default(),
            asking: Cell::new(false),
            changed: RefCell::default(),
        });
        model.load(None).await.unwrap();
        (shared, model)
    }

    fn plain(names: &[&str]) -> Vec<MailRule> {
        names.iter().enumerate().map(|(i, name)| rule(name, i as i32, &[])).collect()
    }
    fn names(model: &RulesModel) -> Vec<String> {
        model.state.borrow().editors.iter().map(|e| e.fields().name.to_string()).collect()
    }
    fn selected(model: &RulesModel) -> usize {
        model.state.borrow().index().unwrap()
    }
    fn built(model: &RulesModel) -> MailRule {
        model.state.borrow().editor().unwrap().build()
    }
    fn rename(model: &RulesModel, name: &str) {
        model.edit(|e| e.change(|f| f.name = name.into()));
    }
    fn id_at(model: &RulesModel, index: usize) -> Uuid {
        model.state.borrow().editors[index].id()
    }
    fn status(model: &RulesModel) -> (String, bool) {
        model.state.borrow().status.clone()
    }
    fn said(key: &str, error: bool) -> (String, bool) {
        (tr(key).into(), error)
    }
    fn dangerous(name: &str) -> MailRule {
        MailRule {
            mode: RuleExecutionMode::Active,
            destructive_actions_authorized: true,
            ..rule(name, 0, &[(RuleActionKind::MoveToTrash, None)])
        }
    }

    #[tokio::test]
    async fn a_new_rule_is_saved_in_simulation_at_the_end() {
        let _language = test_language(Language::English);
        let (shared, model) = create(vec![rule("Second", 1, &[]), rule("First", 0, &[])]).await;
        assert_eq!((names(&model), selected(&model)), (vec!["First".into(), "Second".into()], 0));
        assert!(!model.has_unsaved_changes());

        assert!(model.start_new(None).await);
        assert!(model.has_unsaved_changes());
        model.edit(|e| {
            e.change_condition(None, 0, |c| c.value = "boss@example.com".into());
            e.change(|f| f.flag = true);
        });
        model.clone().run(RuleCommand::Save).await;
        assert_eq!(status(&model), said("Rules_Saved", false));
        assert!(!model.has_unsaved_changes());
        let stored = shared.rules().await.pop().unwrap();
        assert_eq!((stored.order, stored.mode, stored.id), (2, RuleExecutionMode::Simulation, id_at(&model, 2)));
        assert_eq!(shared.recomputed.get(), 1);
    }

    #[tokio::test]
    async fn an_invalid_rule_is_not_saved() {
        let _language = test_language(Language::English);
        let (shared, model) = create(plain(&["Existing"])).await;
        rename(&model, "");
        model.show_tab(1).await;
        model.clone().run(RuleCommand::Save).await;
        assert_eq!((status(&model), model.state.borrow().tab), (said("Rules_FixProblems", true), EDITOR_TAB));
        assert_eq!((shared.names().await, shared.recomputed.get()), (vec!["Existing".into()], 0));
    }

    #[tokio::test]
    async fn leaving_an_edited_rule_asks() {
        let _language = test_language(Language::English);
        let (shared, model) = create(plain(&["First", "Second"])).await;
        let second = id_at(&model, 1);
        let answers = &shared.fixture.answers;
        rename(&model, "Edited");
        assert!(!model.select(second).await);
        assert_eq!((selected(&model), names(&model)[0].as_str()), (0, "Edited"));
        {
            let asked = answers.asked.borrow();
            assert!(asked.len() == 1 && asked[0].0 == tr("Unsaved_Title") && asked[0].1.contains("Edited"));
        }

        answers.unsaved.set(UnsavedChanges::Discard);
        assert!(model.select(second).await);
        assert_eq!((selected(&model), names(&model)), (1, vec!["First".into(), "Second".into()]));
        assert_eq!(shared.names().await, ["First", "Second"]);

        // A new rule disappears.
        model.start_new(None).await;
        assert_eq!(names(&model).len(), 3);
        assert!(model.confirm_leave().await);
        assert_eq!((names(&model).len(), selected(&model)), (2, 1));

        answers.unsaved.set(UnsavedChanges::Save);
        rename(&model, "Saved");
        assert!(model.select(id_at(&model, 0)).await);
        assert_eq!((selected(&model), shared.names().await), (0, vec!["First".into(), "Saved".into()]));

        // An invalid rule cannot be left with "Save".
        rename(&model, "");
        assert!(!model.select(second).await);
        assert_eq!(selected(&model), 0);
    }

    #[tokio::test]
    async fn moving_a_rule_stores_the_order_of_all_rules() {
        let _language = test_language(Language::English);
        let (shared, model) = create(plain(&["A", "B", "C"])).await;
        model.set_selected(Some(id_at(&model, 2))).await;
        model.clone().run(RuleCommand::MoveDown).await;
        assert_eq!(shared.recomputed.get(), 0);
        model.clone().run(RuleCommand::MoveUp).await;
        assert_eq!((names(&model), selected(&model)), (vec!["A".into(), "C".into(), "B".into()], 1));
        assert_eq!(status(&model), said("Rules_OrderSaved", false));
        let stored: Vec<_> = shared.rules().await.into_iter().map(|r| (r.order, r.name)).collect();
        assert_eq!(stored, [(0, "A".into()), (1, "C".into()), (2, "B".into())]);

        // An edit started before does not bring the old order back.
        rename(&model, "C2");
        model.move_by(id_at(&model, 1), -1).await;
        model.clone().run(RuleCommand::Save).await;
        assert_eq!(shared.names().await, ["C2", "A", "B"]);
    }

    #[tokio::test]
    async fn the_check_box_of_the_list_is_stored_without_the_other_edits() {
        let _language = test_language(Language::English);
        let (shared, model) = create(plain(&["A"])).await;
        rename(&model, "Pending rename");
        model.set_enabled(id_at(&model, 0), false).await;
        let stored = &shared.rules().await[0];
        assert_eq!((stored.is_enabled, stored.name.as_str()), (false, "A"));
        assert!(model.has_unsaved_changes());
        assert_eq!(status(&model), said("Rules_Disabled", false));

        // A new rule is only stored with "Save".
        shared.fixture.answers.unsaved.set(UnsavedChanges::Discard);
        model.start_new(None).await;
        model.set_enabled(id_at(&model, 1), false).await;
        assert_eq!(shared.rules().await.len(), 1);
    }

    fn permanent(name: &str) -> MailRule {
        MailRule { actions: rule("", 0, &[(RuleActionKind::DeletePermanently, None)]).actions, ..dangerous(name) }
    }

    #[tokio::test]
    async fn a_rule_that_deletes_permanently_is_confirmed_before_it_works() {
        let _language = test_language(Language::English);
        let (shared, model) = create(vec![MailRule { is_enabled: false, ..permanent("Purge") }]).await;
        let (id, answers) = (id_at(&model, 0), &shared.fixture.answers);
        answers.confirm.set(false);
        model.set_enabled(id, true).await;
        assert!(!shared.rules().await[0].is_enabled && !model.has_unsaved_changes());
        assert_eq!(answers.asked.borrow_mut().pop().unwrap().0, tr("Rules_RiskTitle"));
        answers.confirm.set(true);
        model.set_enabled(id, true).await;
        assert!(shared.rules().await[0].is_enabled);

        // Another condition concerns other messages.
        model.edit(|e| e.change_condition(None, 0, |c| c.value = "everything".into()));
        answers.confirm.set(false);
        assert!(!model.save(id).await && model.has_unsaved_changes());
        assert_eq!(shared.rules().await[0].conditions.conditions[0].value, "Purge");
        answers.confirm.set(true);
        assert!(model.save(id).await);
        assert_eq!(shared.rules().await[0].conditions.conditions[0].value, "everything");
    }

    #[tokio::test]
    async fn the_choice_of_the_history_is_remembered() {
        let _language = test_language(Language::English);
        let (shared, model) = create(plain(&["A"])).await;
        assert!(!model.state.borrow().history.all);
        model.show_all_history(true).await;
        assert!(shared.fixture.configuration().await.ui.rule_history_all);
        model.state.borrow_mut().history.all = false;
        model.load(None).await.unwrap();
        assert!(model.state.borrow().history.all);
    }

    #[tokio::test]
    async fn the_search_narrows_the_list_but_not_the_shown_rule() {
        let _language = test_language(Language::English);
        let (_shared, model) = create(plain(&["Invoices", "News", "Newsletter"])).await;
        let listed = |model: &RulesModel| model.state.borrow().listed().map(|e| e.fields().name.to_string()).collect::<Vec<_>>();
        model.state.borrow_mut().search = "news".into();
        assert_eq!((listed(&model), selected(&model)), (vec!["News".into(), "Newsletter".into()], 0));
        rename(&model, "Edited");
        assert_eq!(listed(&model), ["Edited", "News", "Newsletter"]);
        model.discard(id_at(&model, 0)).await;
        assert_eq!(listed(&model).len(), 2);
        model.start_new(None).await;
        assert_eq!(listed(&model).len(), 4, "a new rule is always visible");
    }

    #[tokio::test]
    async fn a_copy_starts_in_simulation_without_authorization() {
        let _language = test_language(Language::English);
        let (shared, model) = create(vec![dangerous("Spam"), rule("Other", 1, &[])]).await;
        model.clone().run(RuleCommand::Duplicate).await;
        assert_eq!(selected(&model), 1);
        let copy = built(&model);
        assert!(model.state.borrow().editor().unwrap().is_new() && copy.id != id_at(&model, 0));
        assert_eq!((copy.mode, copy.destructive_actions_authorized), (RuleExecutionMode::Simulation, false));
        assert_eq!(copy.name, trf("Rules_CopyName", &["Spam"]));
        assert_eq!(shared.rules().await.len(), 2);
    }

    #[tokio::test]
    async fn deleting_a_saved_rule_asks_first() {
        let _language = test_language(Language::English);
        let (shared, model) = create(plain(&["A", "B"])).await;
        shared.fixture.answers.confirm.set(false);
        model.clone().run(RuleCommand::Delete).await;
        assert_eq!(shared.names().await, ["A", "B"]);
        shared.fixture.answers.confirm.set(true);
        model.clone().run(RuleCommand::Delete).await;
        assert_eq!((shared.names().await, names(&model), selected(&model)), (vec!["B".into()], vec!["B".into()], 0));
        model.clone().run(RuleCommand::Delete).await;
        assert_eq!(model.state.borrow().selected, None);
    }

    #[tokio::test]
    async fn a_rule_from_a_message_matches_its_sender_and_subject_in_its_account() {
        let _language = test_language(Language::English);
        let (_shared, model) = create(vec![]).await;
        let account_id = model.state.borrow().context.accounts[0].id;
        let seed = RuleSeed { account_id, sender: Some("alerts@example.com".into()), subject: "Weekly\r\n digest".into() };
        assert!(model.start_new(Some(seed)).await);
        let rule = built(&model);
        let conditions: Vec<_> =
            rule.conditions.conditions.iter().map(|c| (c.field, c.operator, c.value.contains("digest"))).collect();
        assert_eq!(
            conditions,
            [(RuleField::SenderAddress, RuleOperator::Equals, false), (RuleField::Subject, RuleOperator::Contains, true)]
        );
        assert_eq!((rule.account_scope, rule.mode), (vec![account_id], RuleExecutionMode::Simulation));
        assert!(model.state.borrow().editor().unwrap().errors().is_empty());
    }

    #[tokio::test]
    async fn exported_rules_are_imported_as_safe_copies() {
        let _language = test_language(Language::English);
        let (shared, model) = create(vec![dangerous("Phishing"), rule("Invoices", 1, &[])]).await;
        model.clone().run(RuleCommand::Export).await;
        assert_eq!(status(&model), (trf("Rules_Exported", &["2"]), false));
        let exported = shared.saved.take().unwrap();
        shared.file(&exported);
        shared.fixture.answers.confirm.set(false);
        model.clone().run(RuleCommand::Import).await;
        assert_eq!(shared.rules().await.len(), 2);
        shared.fixture.answers.confirm.set(true);
        model.clone().run(RuleCommand::Import).await;
        assert_eq!(status(&model), (trf("Rules_Added", &["2"]), false));

        let rules = shared.rules().await;
        assert_eq!(rules.iter().map(|r| r.order).collect::<Vec<_>>(), [0, 1, 2, 3]);
        assert_eq!(rules.iter().map(|r| r.id).collect::<std::collections::HashSet<_>>().len(), 4);
        let imported = &rules[2];
        assert_eq!((imported.name.as_str(), imported.mode), ("Phishing", RuleExecutionMode::Simulation));
        assert!(!imported.destructive_actions_authorized && rules[0].destructive_actions_authorized);
        assert_eq!(imported.conditions, rules[0].conditions);
        assert_eq!(id_at(&model, selected(&model)), imported.id);
    }

    #[tokio::test]
    async fn an_unreadable_import_file_adds_nothing() {
        let _language = test_language(Language::English);
        let (shared, model) = create(plain(&["A"])).await;
        for content in [&b"{ not json"[..], &vec![b' '; MAX_IMPORT_BYTES + 10]] {
            shared.file(content);
            model.clone().run(RuleCommand::Import).await;
            let (title, message) = shared.fixture.answers.asked.borrow_mut().pop().unwrap();
            assert!(title == tr("Rules_ImportTitle") && message.starts_with(tr("Rules_ImportNothing")) && message.contains("• "));
        }
        *shared.picked.borrow_mut() = Some("does/not/exist.json".into());
        model.clone().run(RuleCommand::Import).await;
        assert_eq!(status(&model), said("Rules_ImportFailed", true));
        assert_eq!(shared.names().await, ["A"]);
    }

    #[tokio::test]
    async fn pasted_rules_are_added_in_simulation() {
        let _language = test_language(Language::English);
        let (shared, model) = create(vec![]).await;
        *shared.pasted.borrow_mut() = vec![dangerous("Pasted")];
        model.clone().run(RuleCommand::Paste).await;
        let stored = &shared.rules().await[0];
        assert_eq!((stored.mode, stored.destructive_actions_authorized), (RuleExecutionMode::Simulation, false));
        assert_eq!(status(&model), (trf("Rules_Added", &["1"]), false));
    }

    #[tokio::test]
    async fn a_test_uses_the_unsaved_rule_and_describes_the_effect() {
        let _language = test_language(Language::English);
        let spam = MailRule { is_enabled: false, ..rule("Spam", 0, &[(RuleActionKind::MoveToTrash, None)]) };
        let (shared, model) = create(vec![spam.clone()]).await;
        rename(&model, "Unsaved name");
        let account = model.state.borrow().context.accounts[0].id;
        let matched = RuleMatch { rule: Arc::new(spam), actions: vec![], is_simulation: true };
        let result = RuleEvaluationResult { matches: vec![matched], effective_actions: vec![], ..Default::default() };
        *shared.result.borrow_mut() = Some(RuleSimulationResult {
            messages_evaluated: 40,
            matches: vec![mailmonitor_application::rules::RuleSimulationItem {
                key: MessageKey::new(account, "1"),
                subject: "Spam offer".into(),
                result,
                held_back_below: None,
            }],
            warnings: vec![],
        });
        model.state.borrow_mut().test.account = 2;
        model.clone().run(RuleCommand::RunTest).await;
        {
            let (tested, accounts) = &shared.simulated.borrow()[0];
            assert_eq!(
                (tested.name.as_str(), tested.is_enabled, accounts.as_slice()),
                ("Unsaved name", true, [account].as_slice())
            );
            let state = model.state.borrow();
            assert_eq!(state.test.summary, (trf("RuleTest_Summary", &["1", "40"]), false));
            let item = &state.test.results[0];
            assert_eq!((item.subject.as_str(), item.account.as_str()), ("Spam offer", "Personal"));
            assert!(item.effect.contains(tr("RuleHistory_Reason_NotAuthorized")) && state.test.running.is_none());
        }
        // Nothing was stored by the test.
        assert!(!shared.rules().await[0].is_enabled && shared.recomputed.get() == 0);

        *shared.result.borrow_mut() = None;
        model.clone().run(RuleCommand::RunTest).await;
        assert_eq!(model.state.borrow().test.summary, said("RuleTest_Failed", true));
        rename(&model, "");
        model.clone().run(RuleCommand::RunTest).await;
        assert_eq!(model.state.borrow().test.summary, said("RuleTest_FixProblems", true));
        assert_eq!(shared.simulated.borrow().len(), 2);
    }

    #[tokio::test]
    async fn a_test_covers_the_accounts_of_the_rule_unless_others_are_chosen() {
        let _language = test_language(Language::English);
        let (shared, model) = create(plain(&["A"])).await;
        let account = model.state.borrow().context.accounts[0].id;
        // A rule for every account.
        model.clone().run(RuleCommand::RunTest).await;
        model.edit(|e| {
            e.change(|f| f.selected_accounts = 1);
            e.toggle_account(0, true);
        });
        model.clone().run(RuleCommand::RunTest).await;
        model.state.borrow_mut().test.account = 1;
        model.clone().run(RuleCommand::RunTest).await;
        let tested: Vec<_> = shared.simulated.borrow().iter().map(|(_, accounts)| accounts.clone()).collect();
        assert_eq!(tested, [vec![], vec![account], vec![]]);
    }

    #[tokio::test]
    async fn another_selection_cancels_a_running_test() {
        let _language = test_language(Language::English);
        let (shared, model) = create(plain(&["A", "B"])).await;
        shared.hold.set(true);
        let second = id_at(&model, 1);
        let leave = async {
            assert!(model.state.borrow().test.running.is_some());
            assert!(model.select(second).await);
        };
        tokio::join!(model.clone().run(RuleCommand::RunTest), leave);
        let state = model.state.borrow();
        assert!(state.test.running.is_none() && state.test.results.is_empty() && state.test.summary.0.is_empty());
    }

    #[test]
    fn the_effect_tells_simulation_read_only_and_real_execution_apart() {
        let _language = test_language(Language::English);
        let [personal, read_only] = accounts();
        let effect = |kind, argument, simulation, account: &AccountSettings| {
            let rule = rule("R", 0, &[(kind, argument)]);
            let matched = RuleMatch { rule: Arc::new(rule.clone()), actions: rule.actions.clone(), is_simulation: simulation };
            describe_effect(&rule, &matched, Some(account))
        };
        let state =
            |kind, simulation, account: &AccountSettings, key: &str| effect(kind, None, simulation, account).contains(tr(key));
        use RuleActionKind::*;
        assert!(state(Flag, false, &personal, "RuleTest_WouldRun"));
        assert!(state(Flag, false, &read_only, "RuleHistory_Reason_ReadOnlyAccount"));
        assert!(state(Flag, true, &personal, "RuleTest_SimulationOnly"));
        assert!(state(MarkRead, false, &read_only, "RuleHistory_Reason_ReadOnlyAccount"));
        let pop3 = AccountSettings { protocol: MailProtocol::Pop3, ..read_only };
        assert!(state(MarkRead, false, &pop3, "RuleHistory_Reason_LocalOnly"));
        assert!(state(MarkForDeletion, false, &personal, "RuleHistory_Reason_LocalOnly"));
        assert!(state(SuppressNotification, true, &personal, "RuleTest_SimulationOnly"));
        assert!(!state(SuppressNotification, false, &personal, "RuleTest_SimulationOnly"));
        assert_eq!(effect(Highlight, Some("#2E7D32"), true, &personal), trf("RuleAction_HighlightFormat", &["#2E7D32"]));

        // Withheld by the evaluation, not by the authorization.
        let rule =
            MailRule { actions: [Protect, MoveToTrash].map(|kind| RuleAction { kind, argument: None }).into(), ..dangerous("P") };
        let matched = RuleMatch { rule: Arc::new(rule.clone()), actions: vec![], is_simulation: false };
        assert!(describe_effect(&rule, &matched, Some(&personal)).contains(tr("RuleHistory_Reason_Protected")));
    }

    #[tokio::test]
    async fn history_shows_the_selected_rule_and_is_cleared_after_a_confirmation() {
        let _language = test_language(Language::English);
        let (shared, model) = create(plain(&["A", "B"])).await;
        let account = model.state.borrow().context.accounts[0].id;
        let store = shared.fixture.infrastructure.rules.clone();
        let entry = |rule_id| RuleHistoryEntry {
            id: 0,
            time_utc: Utc::now(),
            rule_id,
            rule_name: "A".into(),
            message: MessageKey::new(account, "1"),
            action: RuleActionKind::MoveToTrash,
            action_argument: None,
            outcome: RuleHistoryOutcome::Skipped,
            reason: Some(history_reasons::NOT_AUTHORIZED.into()),
            subject: Some("Offer".into()),
        };
        store.append(vec![entry(id_at(&model, 0)), entry(id_at(&model, 1))]).await.unwrap();
        let count = || model.state.borrow().history.entries.len();
        model.show_tab(HISTORY_TAB).await;
        assert_eq!(count(), 1);
        {
            let state = model.state.borrow();
            let shown = &state.history.entries[0];
            assert_eq!((shown.account.as_str(), shown.subject.as_str(), shown.failed), ("Personal", "Offer", false));
            assert_eq!(shown.outcome, tr("RuleHistory_Outcome_Skipped"));
            assert_eq!(shown.reason, capitalize(tr("RuleHistory_Reason_NotAuthorized")));
            assert_eq!(state.history.status, trf("RuleHistory_Count", &["1"]));
        }
        model.show_all_history(true).await;
        assert_eq!(count(), 2);
        model.show_all_history(false).await;

        shared.fixture.answers.confirm.set(false);
        model.clone().run(RuleCommand::ClearHistory).await;
        assert_eq!(count(), 1);
        shared.fixture.answers.confirm.set(true);
        model.clone().run(RuleCommand::ClearHistory).await;
        assert_eq!((count(), model.state.borrow().history.status.as_str()), (0, tr("RuleHistory_Empty")));
        model.show_all_history(true).await;
        assert_eq!(count(), 1);
    }
    #[tokio::test]
    async fn an_agent_needs_the_consent_that_is_saved_with_the_rule() {
        let _language = test_language(Language::English);
        let (shared, model) = create(vec![]).await;
        let store = shared.fixture.infrastructure.configuration.clone();
        let mut configuration = store.load().await.unwrap();
        let target = AgentTarget { id: Uuid::new_v4(), name: "Dot".into(), kind: "test".into() };
        configuration.agents.targets.push(target);
        configuration.rules = vec![rule("Reports", 0, &[])];
        store.save(&configuration).await.unwrap();
        model.load(None).await.unwrap();
        let id = id_at(&model, 0);
        model.edit(|e| e.change(|f| (f.handoff, f.active) = (1, 1)));
        model.edit(|e| e.change(|f| f.handoff_allowed = true));
        assert!(model.save(id).await && !model.has_unsaved_changes());
        let stored = store.load().await.unwrap();
        assert!(stored.agents.allows_rule(&stored.rules[0]));

        let key = |i: usize| MessageKey::new(stored.accounts[i].id, "1");
        let result = |i: usize| RuleSimulationItem {
            key: key(i),
            subject: "Your code is 1234".into(),
            result: RuleEvaluationResult::default(),
            held_back_below: None,
        };
        *shared.result.borrow_mut() =
            Some(RuleSimulationResult { messages_evaluated: 2, matches: vec![result(0), result(1)], warnings: vec![] });
        let effects = async || {
            model.clone().run(RuleCommand::RunTest).await;
            model.state.borrow().test.results.iter().map(|r| r.effect.to_string()).collect::<Vec<_>>()
        };
        let text = |state: &str| format!("Hand over to: Dot ({state}), subject for the agent: \"Your code is […]\"");
        assert_eq!(effects().await[0], text("handing over is turned off"));
        model.clone().run(RuleCommand::SetUpAgents).await;
        assert_eq!(effects().await, [text("would run"), text(tr("Agents_Reason_AccountUnsupported"))]);
        assert!(model.state.borrow().editor().unwrap().notices().is_empty());

        // A copy and a changed rule need their own consent.
        model.clone().run(RuleCommand::Duplicate).await;
        let copy = model.state.borrow().selected.unwrap();
        assert!(model.edit(|e| (e.build().agent_handoff.is_some(), e.handoff_allowed())) == Some((true, false)));
        assert!(model.save(copy).await);
        assert!(model.select(id).await);
        model.edit(|e| e.change(|f| f.mark_read = true));
        assert!(model.save(id).await);
        assert_eq!(store.load().await.unwrap().agents.allowed_rules, []);
    }

    #[tokio::test]
    #[ignore = "writes pictures"]
    async fn pictures() {
        crate::shots::prepare();
        for (language, suffix) in Language::ALL.map(|l| (l, l.code())) {
            let _language = test_language(language);
            let (shared, model) = create(vec![]).await;
            let (window, lists) = create_window().unwrap();
            connect(&model, &window, lists);
            model.notify();
            let take = |name: &str, width, height| crate::shots::take(&window, &format!("rules-{name}-{suffix}"), width, height);
            take("empty", 1080, 720);
            {
                let state = model.state.borrow();
                let context = &state.context;
                let target = AgentTarget { id: Uuid::new_v4(), name: "ChatGPT Dot".into(), kind: "test".into() };
                context.agents.borrow_mut().targets = vec![target];
            }
            {
                let store = &shared.fixture.infrastructure.configuration;
                let mut configuration = store.load().await.unwrap();
                configuration.agents = model.state.borrow().context.agents.borrow().clone();
                store.save(&configuration).await.unwrap();
            }
            let long = MailRule {
                is_enabled: false,
                ..rule("A rule with a rather long name for the list", 2, &[(RuleActionKind::MarkRead, None)])
            };
            *shared.pasted.borrow_mut() =
                vec![rule("Invoices", 0, &[]), rule("Spam", 1, &[(RuleActionKind::MoveToTrash, None)]), long];
            model.clone().run(RuleCommand::Paste).await;
            take("plain", 1080, 720);
            model.select(id_at(&model, 1)).await;
            model.clone().run(RuleCommand::AddGroup).await;
            model.edit(|e| {
                e.change(|f| (f.active, f.selected_accounts, f.categorize, f.play_sound, f.handoff) = (1, 1, true, true, 1));
                e.change_condition(Some(0), 0, |c| {
                    c.field = field_names().iter().position(|n| *n == text::field(RuleField::Header)).unwrap() as i32
                });
            });
            take("destructive", 1080, 2700);
            take("small", 940, 600);
            model.edit(|e| {
                e.choose_moving(Some(RuleActionKind::DeletePermanently));
                e.change(|f| f.reach = 2);
            });
            take("permanent", 940, 2800);
            let account = model.state.borrow().context.accounts[0].id;
            {
                let state = &mut *model.state.borrow_mut();
                state.test.summary = (trf("RuleTest_Summary", &["2", "40"]), false);
                let item = RuleTestItem {
                    subject: "A special offer with a subject that does not fit into the width of the window, so that it has to be shortened somewhere".into(),
                    account: "Personal".into(),
                    effect: trf("RuleTest_ActionState", &[tr("RuleAction_MoveToTrash"), tr("RuleHistory_Reason_NotAuthorized")]).into(),
                };
                state.test.results = vec![item.clone(), item];
                state.tab = 1;
            }
            model.notify();
            take("test", 1080, 720);
            let entry = RuleHistoryEntry {
                id: 0,
                time_utc: Utc::now(),
                rule_id: id_at(&model, 1),
                rule_name: "Spam".into(),
                message: MessageKey::new(account, "1"),
                action: RuleActionKind::MoveToTrash,
                action_argument: None,
                outcome: RuleHistoryOutcome::Skipped,
                reason: Some(history_reasons::NOT_AUTHORIZED.into()),
                subject: Some("Offer".into()),
            };
            let failed = RuleHistoryEntry { outcome: RuleHistoryOutcome::Failed, reason: None, ..entry.clone() };
            shared.fixture.infrastructure.rules.append(vec![entry, failed]).await.unwrap();
            model.show_tab(HISTORY_TAB).await;
            take("history", 1080, 720);
            window.hide().unwrap();
        }
    }
}
