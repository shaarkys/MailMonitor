//! Accounts window: the list, saving with its confirmations, passwords, sign-in, connection tests.

use crate::{
    account_editor::{Editor, FOLDER_DISPLAYS, READ_FILTERS},
    account_form::{self as form, Environment},
    account_wizard,
    app::App,
    dialogs::UnsavedChanges,
    sign_in,
    strings::{tr, trf},
    ui::{self, AccountCommand, AccountFields, AccountItem, AccountsWindow, FolderCheck},
    windows::{ShowOptions, WindowKind},
};
use mailmonitor_application::{
    ApplicationError, ApplicationResult, accounts::AccountCleanupError, sync::monitored_folder_selection::MAX_FOLDERS,
};
use mailmonitor_core::{
    accounts::{AccessMode, AccountId, AccountSettings, FolderDisplayMode, ReadStateFilter, palette},
    secrets::SecretStoreAvailability,
};
use slint::{ComponentHandle, ModelRc, VecModel};
use std::{
    cell::{Cell, RefCell},
    future::Future,
    pin::Pin,
    rc::{Rc, Weak},
};
use tokio_util::sync::CancellationToken;
use zeroize::Zeroizing;

ui::app_windows!(AccountsWindow);

/// Runs the account wizard and returns the added account.
type AddAccount = Box<dyn Fn() -> Pin<Box<dyn Future<Output = Option<AccountSettings>>>>>;

#[derive(Default)]
struct State {
    editors: Vec<Editor>,
    selected: Option<AccountId>,
    status: (String, bool),
    /// Its edits were just stored: the next reload starts it from the saved settings.
    saved: Option<AccountId>,
}

impl State {
    fn editor(&mut self, id: AccountId) -> Option<&mut Editor> {
        self.editors.iter_mut().find(|e| e.id() == id)
    }
    fn index(&self) -> Option<usize> {
        self.editors.iter().position(|e| Some(e.id()) == self.selected)
    }
}

/// State and actions of the window; without the window, so that tests can run it.
pub struct AccountsModel {
    env: Environment,
    add: AddAccount,
    state: RefCell<State>,
    /// A command does not start again while it runs.
    running: RefCell<Vec<AccountCommand>>,
    /// The question about unsaved changes is open.
    asking: Cell<bool>,
    changed: RefCell<Option<Rc<dyn Fn()>>>,
}

fn never() -> CancellationToken {
    CancellationToken::new()
}

impl AccountsModel {
    fn new(env: Environment, add: AddAccount) -> Rc<Self> {
        Rc::new(Self {
            env,
            add,
            state: RefCell::default(),
            running: RefCell::default(),
            asking: Cell::new(false),
            changed: RefCell::default(),
        })
    }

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

    fn with<T>(&self, id: AccountId, action: impl FnOnce(&mut Editor) -> T) -> Option<T> {
        self.state.borrow_mut().editor(id).map(action)
    }

    /// Changes the shown editor in reaction to the user.
    fn edit(&self, action: impl FnOnce(&mut Editor)) {
        {
            let mut state = self.state.borrow_mut();
            let Some(editor) = state.selected.and_then(|id| state.editor(id)) else { return };
            let tested = editor.test_result().shown;
            action(editor);
            if tested && !editor.test_result().shown {
                // The message was about the test.
                state.status = Default::default();
            }
        }
        self.notify();
    }

    fn set_selected(&self, id: Option<AccountId>) {
        self.state.borrow_mut().selected = id;
        self.notify();
    }

    fn has_unsaved_changes(&self) -> bool {
        let state = self.state.borrow();
        state.index().is_some_and(|i| state.editors[i].is_dirty())
    }

    pub async fn reload(&self) {
        let accounts = match self.env.accounts.get_accounts().await {
            Ok(accounts) => accounts,
            Err(error) => {
                tracing::warn!(%error, "The accounts could not be read");
                return self.report(tr("Accounts_Error"), true);
            }
        };
        let colors = palette::resolve_accounts(&accounts);
        {
            let state = &mut *self.state.borrow_mut();
            let saved = state.saved.take();
            let mut previous = std::mem::take(&mut state.editors);
            for account in accounts {
                let registration = account.authentication.oauth.as_ref().map(|o| o.registration_id.clone());
                let choice = registration.and_then(|id| self.env.sign_in.describe(&id, account.protocol));
                let color = colors.get(&account.id).cloned().unwrap_or_default();
                let old = previous.iter().position(|e| e.id() == account.id).map(|i| previous.swap_remove(i));
                let mut editor = Editor::new(account, choice, color);
                if let Some(mut old) = old.filter(|e| e.is_dirty() && Some(e.id()) != saved) {
                    // Actions that only reload the list keep the unsaved edits.
                    editor.copy_edits_from(&mut old);
                }
                state.editors.push(editor);
            }
            if state.index().is_none() {
                state.selected = state.editors.first().map(Editor::id);
            }
        }
        self.notify();
    }

    /// Selects an account after asking about unsaved edits; false when the user stays or the account does not exist.
    async fn select(&self, id: AccountId) -> bool {
        let shown = self.state.borrow().selected;
        let saving = self.has_unsaved_changes();
        let mut selected = shown == Some(id) || self.confirm_leave().await;
        selected &= self.with(id, |_| ()).is_some();
        if selected {
            if shown != Some(id) && !saving {
                // The message was about the other account.
                self.state.borrow_mut().status = Default::default();
            }
            self.set_selected(Some(id));
        } else {
            self.notify();
        }
        selected
    }

    /// Asks what happens to unsaved edits before the shown account is left; true when the caller may continue.
    async fn confirm_leave(&self) -> bool {
        let edited = {
            let state = self.state.borrow();
            state.index().map(|i| &state.editors[i]).filter(|e| e.is_dirty()).map(|e| (e.id(), e.name()))
        };
        let Some((id, name)) = edited else { return true };
        if self.asking.replace(true) {
            return false;
        }
        let answer = self.env.dialogs.ask_unsaved(tr("Unsaved_Title"), &trf("Accounts_UnsavedMessage", &[&name])).await;
        let leave = match answer {
            UnsavedChanges::Save => self.save(id).await,
            UnsavedChanges::Discard => {
                self.with(id, Editor::revert);
                self.notify();
                true
            }
            UnsavedChanges::Cancel => false,
        };
        self.asking.set(false);
        leave
    }

    async fn run(self: Rc<Self>, command: AccountCommand) {
        if self.running.borrow().contains(&command) {
            return;
        }
        self.running.borrow_mut().push(command);
        let selected = self.state.borrow().selected;
        match (command, selected) {
            (AccountCommand::Add, _) => self.add_account().await,
            (_, None) => {}
            (AccountCommand::Save, Some(id)) => _ = self.save(id).await,
            (AccountCommand::ToggleEnabled, Some(id)) => self.toggle_enabled(id).await,
            (AccountCommand::Duplicate, Some(id)) => self.duplicate(id).await,
            (AccountCommand::Remove, Some(id)) => self.remove(id).await,
            (AccountCommand::Test, Some(id)) => self.test(id).await,
            (AccountCommand::ChangePassword, Some(_)) => self.edit(Editor::begin_password_change),
            (AccountCommand::CancelPassword, Some(_)) => self.edit(Editor::end_password_change),
            (AccountCommand::SavePassword, Some(id)) => self.save_typed_password(id).await,
            (AccountCommand::SignIn, Some(id)) => self.sign_in(id).await,
            (AccountCommand::SignOut, Some(id)) => self.sign_out(id).await,
        }
        self.running.borrow_mut().retain(|c| *c != command);
        self.notify();
    }

    /// Reports the outcome of a change and reloads the list. A change whose cleanup is incomplete was saved.
    async fn finish<T>(&self, id: AccountId, result: ApplicationResult<T>, done: &str) -> bool {
        let saved = match result {
            Ok(_) => {
                self.report(done, false);
                true
            }
            Err(ApplicationError::Cleanup(AccountCleanupError { steps, .. })) => {
                tracing::warn!(account = %id, steps = steps.len(), "The account was changed with incomplete cleanup");
                let incomplete = trf("Accounts_SavedIncomplete", &[&form::cleanup_steps(&steps)]);
                self.report(format!("{done} {incomplete}"), true);
                true
            }
            Err(error) => {
                self.report_failure(error);
                false
            }
        };
        self.reload().await;
        saved
    }

    fn report_failure(&self, error: ApplicationError) {
        tracing::warn!(kind = ?std::mem::discriminant(&error), "An account action failed");
        match error {
            ApplicationError::Validation(failure) => self.report(form::validation_errors(&failure.codes), true),
            ApplicationError::Secret(_) => self.report(tr("Accounts_PasswordStoreUnavailable"), true),
            _ => self.report(tr("Accounts_Error"), true),
        }
    }

    /// Validates, asks for the confirmations and saves the settings and the typed password; true when all of it was saved.
    async fn save(&self, id: AccountId) -> bool {
        let check = self.with(id, |e| {
            let problem = e.validate(&*self.env.presets).or_else(|| e.password_problem().map(str::to_owned));
            let grants = e.stored.access_mode == AccessMode::ReadOnly && e.access() == AccessMode::Manage;
            (problem, grants, e.is_pop3(), e.resets_mailbox(), e.name())
        });
        let Some((problem, grants, pop3, resets, name)) = check else { return false };
        if let Some(problem) = problem {
            self.report(problem, true);
            return false;
        }
        if grants {
            let mut message = trf("Accounts_ManageConfirmMessage", &[&name]);
            if pop3 {
                message = format!("{message}\n\n{}", tr("Accounts_ManageConfirmPop3"));
            }
            if !self
                .env
                .dialogs
                .confirm(tr("Accounts_ManageConfirmTitle"), &message, tr("Accounts_ManageConfirmButton"), true)
                .await
            {
                self.with(id, Editor::keep_read_only);
                self.report(tr("Accounts_AccessUnchanged"), false);
                return false;
            }
        }
        if resets {
            let message = trf("Accounts_ResetConfirm_Message", &[&name]);
            if !self
                .env
                .dialogs
                .confirm(tr("Accounts_ResetConfirm_Title"), &message, tr("Accounts_ResetConfirm_Button"), true)
                .await
            {
                self.report(tr("Accounts_NotSaved"), false);
                return false;
            }
        }
        let edits = self.with(id, |e| (e.has_settings_changes().then(|| e.settings()), e.has_password(), e.saved_text()));
        let Some((settings, password, saved_text)) = edits else { return false };
        let Some(settings) = settings else { return !password || self.save_password(id).await };
        if password && !self.check_secret_store().await {
            return false;
        }
        let result = if password {
            // Both change or neither does.
            let Some(password) = self.with(id, |e| e.password_bytes()) else { return false };
            self.env.accounts.update_with_password(settings, &password, &never()).await
        } else {
            self.env.accounts.update(settings, &never()).await
        };
        if matches!(result, Ok(_) | Err(ApplicationError::Cleanup(_))) {
            tracing::info!(account = %id, password, "Account updated in the accounts window");
            self.state.borrow_mut().saved = Some(id);
            self.with(id, Editor::password_stored);
        }
        self.finish(id, result, saved_text).await
    }

    /// Reports an unavailable or locked secret store; true when a password can be stored.
    async fn check_secret_store(&self) -> bool {
        let text = match self.env.secrets.status().await.availability {
            SecretStoreAvailability::Available => return true,
            SecretStoreAvailability::Locked => "Accounts_PasswordStoreLocked",
            _ => "Accounts_PasswordStoreUnavailable",
        };
        self.report(tr(text), true);
        false
    }

    async fn save_typed_password(&self, id: AccountId) {
        let state = self.with(id, |e| (e.has_connection_changes(), e.is_password_account(), form::check_password(e.password())));
        match state {
            // The password is meant for the edited connection: stored alone it would be sent to the old server.
            Some((true, true, _)) => _ = self.save(id).await,
            Some((false, true, Some(problem))) => self.report(problem, true),
            Some((false, true, None)) => _ = self.save_password(id).await,
            _ => {}
        }
    }

    /// Stores the typed password. It stays in the field only when no attempt was made.
    async fn save_password(&self, id: AccountId) -> bool {
        if !self.check_secret_store().await {
            return false;
        }
        let taken = self.with(id, |e| {
            let taken = (e.password_bytes(), e.name());
            e.end_password_change();
            taken
        });
        let Some((password, name)) = taken else { return false };
        let result = self.env.accounts.set_password(id, &password, &never()).await;
        drop(password);
        self.finish(id, result, &trf("Accounts_PasswordSaved", &[&name])).await
    }

    async fn toggle_enabled(&self, id: AccountId) {
        let Some(enable) = self.with(id, |e| !e.stored.is_enabled) else { return };
        let result = self.env.accounts.set_enabled(id, enable, &never()).await;
        self.finish(id, result, tr(if enable { "Accounts_Enabled" } else { "Accounts_Disabled" })).await;
    }

    async fn duplicate(&self, id: AccountId) {
        // The copy is made from the stored settings and shown afterwards.
        if !self.confirm_leave().await {
            return;
        }
        match self.env.accounts.duplicate(id, &never()).await {
            Ok(copy) => self.show_added(copy.id, "Accounts_Duplicated").await,
            Err(error) => self.report_failure(error),
        }
    }

    async fn add_account(&self) {
        if !self.confirm_leave().await {
            return;
        }
        if let Some(added) = (self.add)().await {
            self.show_added(added.id, "Accounts_Added").await;
        }
    }

    async fn show_added(&self, id: AccountId, text: &str) {
        self.reload().await;
        if self.with(id, |_| ()).is_some() {
            self.set_selected(Some(id));
        }
        self.report(tr(text), false);
    }

    async fn remove(&self, id: AccountId) {
        let Some(name) = self.with(id, |e| e.name()) else { return };
        let message = trf("Accounts_RemoveMessage", &[&name]);
        if !self.env.dialogs.confirm(tr("Accounts_RemoveTitle"), &message, tr("Accounts_RemoveButton"), true).await {
            return;
        }
        match self.env.accounts.remove(id, &never()).await {
            Ok(()) => self.report(tr("Accounts_Removed"), false),
            Err(ApplicationError::Cleanup(error)) => {
                tracing::warn!(account = %id, steps = error.steps.len(), "The account was removed with incomplete cleanup");
                self.report(trf("Accounts_RemoveIncomplete", &[&form::cleanup_steps(&error.steps)]), true);
            }
            Err(error) => self.report_failure(error),
        }
        self.reload().await;
    }

    /// Tests the connection as shown, on its own connection; nothing is saved. Without a typed password the stored
    /// credentials are used, but never for another host.
    async fn test(&self, id: AccountId) {
        let started = self.with(id, |e| {
            if let Some(problem) = e.validate_connection(&*self.env.presets).or_else(|| e.password_problem()) {
                return Err(problem);
            }
            let password = e.has_password().then(|| e.password_bytes());
            Ok((e.connection(), password, e.is_imap(), e.begin_test()))
        });
        let (connection, password, folders, ticket) = match started {
            None => return,
            Some(Err(problem)) => return self.report(problem, true),
            Some(Ok(started)) => started,
        };
        self.report("", false);
        // Nothing cancels this test.
        let Ok(outcome) = self.env.tester.test(connection.clone(), password, folders, never()).await else { return };
        let success = outcome.success();
        if self.with(id, |e| e.apply_test(ticket, connection, outcome)) == Some(true) {
            self.report(tr(if success { "Wizard_Test_SuccessTitle" } else { "Wizard_Test_FailedTitle" }), !success);
        } else {
            self.report(tr("Accounts_ConnectionNotTested"), false);
        }
    }

    /// The account as stored now: it may have changed while the user was asked.
    async fn stored(&self, id: AccountId) -> Option<(AccountSettings, Vec<AccountSettings>)> {
        match self.env.accounts.get_accounts().await {
            Ok(accounts) => accounts.iter().find(|a| a.id == id).cloned().map(|a| (a, accounts)),
            Err(error) => {
                tracing::warn!(%error, "The accounts could not be read");
                None
            }
        }
    }

    /// Interactive sign-in. A bound identity must stay the same; a first sign-in binds it and turns monitoring on.
    async fn sign_in(&self, id: AccountId) {
        let Some(Some((choice, settings))) = self.with(id, |e| e.can_sign_in().then(|| (e.choice.clone(), e.stored.clone())))
        else {
            return;
        };
        let Some(choice) = choice else { return };
        if choice.requires_broad_scope {
            let (title, text) = (tr("Wizard_SignIn_BroadScopeTitle"), tr("Wizard_SignIn_BroadScopeText"));
            if !self.env.dialogs.confirm(title, text, tr("Wizard_SignIn_Button"), false).await {
                return;
            }
        }
        let previous =
            settings.authentication.oauth.as_ref().and_then(|o| o.provider_account_id.clone()).filter(|p| !p.is_empty());
        let hint = settings.email_address.clone().or(settings.user_name.clone());
        self.with(id, |e| e.signing_in = true);
        self.notify();
        let result = self.env.sign_in.sign_in(&choice, settings.access_mode, hint, previous.clone(), &never()).await;
        self.with(id, |e| e.signing_in = false);
        let identity = match result {
            Ok(result) => result.provider_account_id,
            Err(failure) => return self.report(sign_in::failure_text(&failure, &choice.display_name()), true),
        };
        let Some((mut account, accounts)) = self.stored(id).await else { return self.report(tr("Accounts_Error"), true) };
        if sign_in::is_bound_to_other_account(&accounts, &choice.registration.id, &identity, Some(id)) {
            tracing::warn!(account = %id, "The identity of the sign-in belongs to another account");
            return self.report(tr("Accounts_SignIn_IdentityInUse"), true);
        }
        let Some(oauth) = &mut account.authentication.oauth else { return self.report(tr("Accounts_Error"), true) };
        oauth.provider_account_id = Some(identity);
        account.is_enabled |= previous.is_none();
        let text = tr(if account.is_enabled { "Accounts_SignedInStatus" } else { "Accounts_SignedInPausedStatus" });
        let result = self.env.accounts.update(account, &never()).await;
        self.finish(id, result, text).await;
    }

    /// Removes the stored sign-in, forgets the identity and pauses monitoring.
    async fn sign_out(&self, id: AccountId) {
        let Some(Some(choice)) = self.with(id, |e| e.identity().is_some().then(|| e.choice.clone())) else { return };
        let Some((settings, accounts)) = self.stored(id).await else { return self.report(tr("Accounts_Error"), true) };
        let key = |a: &AccountSettings| {
            a.authentication.oauth.as_ref().and_then(|o| Some((o.registration_id.to_lowercase(), o.provider_account_id.clone()?)))
        };
        let shared = accounts.iter().filter(|a| a.id != id && key(a).is_some() && key(a) == key(&settings)).count();
        let mut message = sign_in::sign_out_explanation(choice.as_ref()).to_owned();
        if shared > 0 {
            message = format!("{message}\n\n{}", trf("Accounts_SignOut_Shared", &[&shared.to_string()]));
        }
        if !self.env.dialogs.confirm(tr("Accounts_SignOut_Title"), &message, tr("Accounts_SignOut"), true).await {
            return;
        }
        if let Err(failure) = self.env.sign_in.sign_out(&settings).await {
            // The stored sign-in may still exist, so the account stays bound to it.
            let name = choice.map(|c| c.display_name()).unwrap_or_default();
            return self.report(sign_in::failure_text(&failure, &name), true);
        }
        let Some((mut account, _)) = self.stored(id).await else { return self.report(tr("Accounts_Error"), true) };
        if let Some(oauth) = &mut account.authentication.oauth {
            oauth.provider_account_id = None;
        }
        account.is_enabled = false;
        let result = self.env.accounts.update(account, &never()).await;
        self.finish(id, result, tr("Accounts_SignedOutStatus")).await;
    }
}

/// Lists that are updated in place, so that the focused control survives.
#[derive(Default)]
struct Lists {
    accounts: Rc<VecModel<AccountItem>>,
    colors: Rc<VecModel<ui::ColorChoice>>,
    folders: Rc<VecModel<FolderCheck>>,
    exclusions: Rc<VecModel<FolderCheck>>,
}

fn create_window() -> Result<(AccountsWindow, Lists), slint::PlatformError> {
    let window = AccountsWindow::new()?;
    let lists = Lists::default();
    window.set_accounts(ModelRc::from(lists.accounts.clone()));
    window.set_colors(ModelRc::from(lists.colors.clone()));
    window.set_folders(ModelRc::from(lists.folders.clone()));
    window.set_exclusions(ModelRc::from(lists.exclusions.clone()));
    window.set_sounds(ui::texts(form::sound_options().into_iter().map(|o| o.1)));
    window.set_access_modes(ui::texts(form::access_texts()));
    window.set_securities(ui::texts(form::security_texts()));
    window.set_folder_displays(ui::texts(FOLDER_DISPLAYS.map(|mode| match mode {
        FolderDisplayMode::FolderTree => tr("View_FolderDisplay_Tree"),
        FolderDisplayMode::Flat => tr("View_FolderDisplay_Flat"),
    })));
    window.set_read_filters(ui::texts(READ_FILTERS.map(|filter| match filter {
        ReadStateFilter::All => tr("View_ReadFilter_All"),
        ReadStateFilter::UnreadOnly => tr("View_ReadFilter_Unread"),
        ReadStateFilter::ReadOnly => tr("View_ReadFilter_Read"),
    })));
    window.set_monitor_all_help(trf("Accounts_MonitorAllHelp", &[&MAX_FOLDERS.to_string()]).into());
    Ok((window, lists))
}

fn render(model: &AccountsModel, window: &AccountsWindow, lists: &Lists) {
    let state = model.state.borrow();
    form::update_model(&lists.accounts, state.editors.iter().map(Editor::item).collect());
    window.set_status(state.status.0.as_str().into());
    window.set_status_error(state.status.1);
    let index = state.index();
    let password = index.map(|i| state.editors[i].password()).unwrap_or_default();
    if window.get_password() != password {
        window.set_password(password.into());
    }
    let Some(index) = index else { return window.set_selected(-1) };
    let editor = &state.editors[index];
    form::update_model(&lists.colors, form::color_choices(editor.stored.color.as_deref()));
    let (folders, exclusions) = editor.folder_checks();
    form::update_model(&lists.folders, folders);
    form::update_model(&lists.exclusions, exclusions);
    window.set_detail(editor.detail());
    window.set_test(editor.test_result());
    if window.get_fields() != *editor.fields() {
        window.set_fields(editor.fields().clone());
    }
    window.set_selected(index as i32);
}

fn connect(model: &Rc<AccountsModel>, window: &AccountsWindow, lists: Lists) {
    let (weak_model, weak) = (Rc::downgrade(model), window.as_weak());
    *model.changed.borrow_mut() = Some(Rc::new(move || {
        if let (Some(model), Some(window)) = (weak_model.upgrade(), weak.upgrade()) {
            render(&model, &window, &lists);
        }
    }));
    let selecting = model.clone();
    window.on_select(move |index| {
        let id = usize::try_from(index).ok().and_then(|i| selecting.state.borrow().editors.get(i).map(Editor::id));
        let (Some(id), model) = (id, selecting.clone()) else { return };
        ui::spawn(async move { _ = model.select(id).await });
    });
    let (editing, weak) = (model.clone(), window.as_weak());
    window.on_edited(move || {
        let Some(fields) = weak.upgrade().map(|w| -> AccountFields { w.get_fields() }) else { return };
        editing.edit(|e| e.edit(fields));
    });
    let (editing, weak) = (model.clone(), window.as_weak());
    window.on_password_edited(move || {
        let Some(window) = weak.upgrade() else { return };
        let password = Zeroizing::new(window.get_password().to_string());
        editing.edit(|e| e.set_password(password));
    });
    let editing = model.clone();
    window.on_folder_toggled(move |index, on| editing.edit(|e| e.toggle_folder(index as usize, on)));
    let editing = model.clone();
    window.on_exclusion_toggled(move |index, on| editing.edit(|e| e.toggle_exclusion(index as usize, on)));
    let commands = model.clone();
    window.on_command(move |command| ui::spawn(commands.clone().run(command)));
}

thread_local! {
    static OPEN: RefCell<(Weak<AccountsModel>, slint::Weak<AccountsWindow>)> = RefCell::default();
}

/// Shows the accounts window (one at most) and, with `select`, the view options of that account. Returns while it is open.
pub async fn show(app: &Rc<App>, select: Option<AccountId>) {
    if app.windows.activate(WindowKind::Accounts) {
        let (model, window) = OPEN.with_borrow(Clone::clone);
        if let (Some(model), Some(id)) = (model.upgrade(), select)
            && model.select(id).await
        {
            show_view_card(window);
        }
        return;
    }
    let Some(env) = Environment::new(app) else { return };
    let owner = Rc::downgrade(app);
    let model = AccountsModel::new(
        env,
        Box::new(move || {
            let app = owner.upgrade();
            Box::pin(async move { account_wizard::add_account(&app?).await })
        }),
    );
    model.reload().await;
    if app.windows.activate(WindowKind::Accounts) {
        return;
    }
    let (window, lists) = match create_window() {
        Ok(created) => created,
        Err(error) => {
            tracing::error!(%error, "The accounts window could not be created");
            return app.notify(tr("Accounts_Title"), tr("Notify_WindowFailed"), true);
        }
    };
    if select.is_some_and(|id| model.with(id, |_| ()).is_some()) {
        model.set_selected(select);
    }
    connect(&model, &window, lists);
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
            .show(&window, ShowOptions { kind: Some(WindowKind::Accounts), guard: Some(Rc::new(guard)), ..Default::default() }),
    );
    let (windows, window_id) = (Rc::downgrade(&app.windows), id.clone());
    window.on_done(move || {
        if let Some(windows) = windows.upgrade() {
            windows.request_close(window_id.get());
        }
    });
    OPEN.set((Rc::downgrade(&model), window.as_weak()));
    if select.is_some() {
        show_view_card(window.as_weak());
    }
}

fn show_view_card(window: slint::Weak<AccountsWindow>) {
    // The layout of the newly shown account is known only after this event.
    ui::later(move || {
        if let Some(window) = window.upgrade() {
            window.invoke_show_view_card();
        }
    });
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{
        account_form::testing::{Fixture, folder, imap_account, success},
        connection_tester::TestOutcome,
        strings::{Language, test_language},
    };
    use mailmonitor_core::{
        accounts::{AuthenticationKind, MailProtocol, OAuthAccountSettings, ServerEndpoint, TransportSecurity},
        authentication::TokenFailureKind,
        messages::FolderRole,
        providers::{ProviderCapabilities, ProviderErrorCategory},
    };
    use std::sync::{Arc, atomic::Ordering};

    async fn model(fixture: &Fixture) -> Rc<AccountsModel> {
        let model = AccountsModel::new(fixture.environment(), Box::new(|| Box::pin(async { None })));
        model.reload().await;
        model
    }
    fn change(model: &AccountsModel, edit: impl FnOnce(&mut AccountFields)) {
        model.edit(|e| {
            let mut fields = e.fields().clone();
            edit(&mut fields);
            e.edit(fields);
        });
    }
    fn type_password(model: &AccountsModel, text: &str) {
        model.edit(|e| e.set_password(Zeroizing::new(text.into())));
    }
    fn status(model: &AccountsModel) -> (String, bool) {
        model.state.borrow().status.clone()
    }
    fn said(key: &str, error: bool) -> (String, bool) {
        (tr(key).into(), error)
    }
    fn oauth_account(identity: Option<&str>) -> AccountSettings {
        let mut account = imap_account();
        account.server =
            Some(ServerEndpoint { host: "outlook.office365.com".into(), port: 993, security: TransportSecurity::ImplicitTls });
        account.authentication.kind = AuthenticationKind::OAuth2;
        account.authentication.oauth = Some(OAuthAccountSettings {
            registration_id: "test-microsoft".into(),
            mode: Default::default(),
            provider_account_id: identity.map(str::to_owned),
        });
        account
    }

    #[tokio::test]
    async fn an_edited_server_is_tested_and_saved_with_its_password() {
        let _language = test_language(Language::English);
        let fixture = Fixture::new();
        let stored = fixture.add(imap_account()).await;
        let model = model(&fixture).await;
        change(&model, |f| f.host = "mail.example.org".into());
        model.clone().run(AccountCommand::Test).await;
        model.clone().run(AccountCommand::Save).await;
        assert_eq!(status(&model), said("AccountValidation_PasswordRequiredForHostChange", true));
        assert!(fixture.tester.tested.lock().unwrap().is_empty());

        type_password(&model, "new password");
        fixture.set_outcome(success(ProviderCapabilities::FOLDERS, vec![folder("INBOX", FolderRole::Inbox)]));
        model.clone().run(AccountCommand::Test).await;
        assert_eq!(status(&model), said("Wizard_Test_SuccessTitle", false));
        {
            let tested = fixture.tester.tested.lock().unwrap();
            assert_eq!(tested[0].0.server.as_ref().unwrap().host, "mail.example.org");
            assert_eq!(tested[0].1.as_deref(), Some("new password"));
        }
        assert_eq!(fixture.stored().await[0], stored, "a test saves nothing");

        model.clone().run(AccountCommand::Save).await;
        assert_eq!(status(&model), said("Accounts_Saved", false));
        assert_eq!(fixture.questions(), [tr("Accounts_ResetConfirm_Title")]);
        let saved = &fixture.stored().await[0];
        assert_eq!(saved.server.as_ref().unwrap().host, "mail.example.org");
        assert_eq!(fixture.password(saved).await.as_deref(), Some("new password"));
        assert!(!model.has_unsaved_changes() && model.state.borrow().editors[0].password().is_empty());
        assert!(!fixture.files_contain("new password"));
    }

    #[tokio::test]
    async fn a_test_without_edits_uses_the_stored_credentials() {
        let fixture = Fixture::new();
        fixture.add(imap_account()).await;
        let model = model(&fixture).await;
        fixture.set_outcome(TestOutcome::failed(ProviderErrorCategory::Network, None));
        model.clone().run(AccountCommand::Test).await;
        assert_eq!(fixture.tester.tested.lock().unwrap()[0].1, None);
        assert!(status(&model).1);
        change(&model, |f| f.port = 1993);
        assert_eq!(status(&model), Default::default(), "the message was about the old connection");
    }

    #[tokio::test]
    async fn an_edit_during_the_test_discards_its_result() {
        let _language = test_language(Language::English);
        let fixture = Fixture::new();
        fixture.add(imap_account()).await;
        let model = model(&fixture).await;
        let hold = Arc::new(tokio::sync::Notify::new());
        *fixture.tester.hold.lock().unwrap() = Some(hold.clone());
        let edit = async {
            tokio::task::yield_now().await;
            change(&model, |f| f.port = 1993);
            hold.notify_one();
        };
        tokio::join!(model.clone().run(AccountCommand::Test), edit);
        assert_eq!(status(&model), said("Accounts_ConnectionNotTested", false));
        assert!(!model.state.borrow().editors[0].test_result().shown);
    }

    #[tokio::test]
    async fn nothing_changes_when_the_password_cannot_be_stored() {
        let _language = test_language(Language::English);
        let fixture = Fixture::new();
        let stored = fixture.add(imap_account()).await;
        let model = model(&fixture).await;
        change(&model, |f| f.host = "mail.example.org".into());
        type_password(&model, "typed");
        for (availability, text) in [
            (SecretStoreAvailability::Locked, "Accounts_PasswordStoreLocked"),
            (SecretStoreAvailability::Unavailable, "Accounts_PasswordStoreUnavailable"),
        ] {
            *fixture.secrets.availability.lock().unwrap() = availability;
            model.clone().run(AccountCommand::Save).await;
            assert_eq!(status(&model), said(text, true));
        }
        *fixture.secrets.availability.lock().unwrap() = SecretStoreAvailability::Available;
        fixture.secrets.fail_create.store(true, Ordering::Relaxed);
        model.clone().run(AccountCommand::Save).await;
        assert_eq!(status(&model), said("Accounts_PasswordStoreUnavailable", true));
        assert_eq!(fixture.stored().await[0], stored);
        assert!(model.has_unsaved_changes());
        assert_eq!(model.state.borrow().editors[0].password(), "typed");
    }

    #[tokio::test]
    async fn an_old_password_that_cannot_be_deleted_is_told_after_saving() {
        let _language = test_language(Language::English);
        let fixture = Fixture::new();
        fixture.add(imap_account()).await;
        let model = model(&fixture).await;
        change(&model, |f| f.host = "mail.example.org".into());
        type_password(&model, "typed");
        fixture.secrets.fail_delete.store(true, Ordering::Relaxed);
        model.clone().run(AccountCommand::Save).await;
        let (text, error) = status(&model);
        assert!(
            error && text.starts_with(tr("Accounts_SavedNotTested")) && text.contains(tr("CleanupStep_DeletePreviousPassword")),
            "{text}"
        );
        assert!(!model.has_unsaved_changes());
        assert_eq!(fixture.password(&fixture.stored().await[0]).await.as_deref(), Some("typed"));
    }

    #[tokio::test]
    async fn write_access_and_a_mailbox_reset_need_a_confirmation() {
        let _language = test_language(Language::English);
        let fixture = Fixture::new();
        let mut account = imap_account();
        account.protocol = MailProtocol::Pop3;
        let stored = fixture.add(account).await;
        let model = model(&fixture).await;
        fixture.answers.confirm.set(false);
        change(&model, |f| f.access = 1);
        model.clone().run(AccountCommand::Save).await;
        assert_eq!(status(&model), said("Accounts_AccessUnchanged", false));
        assert!(fixture.answers.asked.borrow()[0].1.contains(tr("Accounts_ManageConfirmPop3")));
        assert!(!model.has_unsaved_changes(), "back to read-only");
        change(&model, |f| f.user = "other".into());
        model.clone().run(AccountCommand::Save).await;
        assert_eq!(status(&model), said("Accounts_NotSaved", false));
        assert_eq!(fixture.stored().await[0], stored);

        fixture.answers.confirm.set(true);
        change(&model, |f| f.access = 1);
        model.clone().run(AccountCommand::Save).await;
        let saved = &fixture.stored().await[0];
        assert_eq!((saved.access_mode, saved.user_name.as_deref()), (AccessMode::Manage, Some("other")));
        let asked = fixture.questions().len();
        change(&model, |f| f.access = 0);
        model.clone().run(AccountCommand::Save).await;
        assert_eq!(fixture.questions().len(), asked, "less access needs no question");
        assert_eq!(fixture.stored().await[0].access_mode, AccessMode::ReadOnly);
    }

    #[tokio::test]
    async fn a_new_password_goes_only_to_the_secret_store() {
        let _language = test_language(Language::English);
        let fixture = Fixture::new();
        fixture.add(imap_account()).await;
        let model = model(&fixture).await;
        model.clone().run(AccountCommand::ChangePassword).await;
        model.clone().run(AccountCommand::SavePassword).await;
        assert_eq!(status(&model), said("Wizard_Error_PasswordRequired", true));
        type_password(&model, "changed");
        assert!(model.has_unsaved_changes());
        model.clone().run(AccountCommand::SavePassword).await;
        assert!(!status(&model).1 && !model.has_unsaved_changes());
        assert_eq!(fixture.password(&fixture.stored().await[0]).await.as_deref(), Some("changed"));
        model.clone().run(AccountCommand::ChangePassword).await;
        type_password(&model, "dropped");
        model.clone().run(AccountCommand::CancelPassword).await;
        assert!(!model.has_unsaved_changes() && model.state.borrow().editors[0].password().is_empty());
    }

    #[tokio::test]
    async fn leaving_unsaved_edits_asks_first() {
        let fixture = Fixture::new();
        let first = fixture.add(imap_account()).await.id;
        let second = fixture.add(AccountSettings { display_name: "Second".into(), ..imap_account() }).await.id;
        let model = model(&fixture).await;
        assert!(model.select(second).await && model.select(first).await);
        assert!(fixture.questions().is_empty(), "nothing to save");

        change(&model, |f| f.name = "Renamed".into());
        assert!(!model.select(second).await);
        assert_eq!(model.state.borrow().selected, Some(first));
        assert!(model.has_unsaved_changes());

        fixture.answers.unsaved.set(UnsavedChanges::Save);
        assert!(model.select(second).await);
        assert_eq!(fixture.stored().await[0].display_name, "Renamed");

        change(&model, |f| f.name = " ".into());
        assert!(!model.select(first).await, "invalid edits cannot be saved");
        fixture.answers.unsaved.set(UnsavedChanges::Discard);
        assert!(model.select(first).await);
        assert_eq!(model.state.borrow().editors[1].fields().name, "Second");
        assert!(!model.select(AccountId::new_random()).await);
    }

    #[tokio::test]
    async fn the_wizard_starts_only_after_the_question_and_its_account_is_shown() {
        let fixture = Fixture::new();
        fixture.add(imap_account()).await;
        let (started, accounts) = (Rc::new(Cell::new(0)), fixture.accounts.clone());
        let counter = started.clone();
        let add = move || -> Pin<Box<dyn Future<Output = Option<AccountSettings>>>> {
            counter.set(counter.get() + 1);
            let accounts = accounts.clone();
            Box::pin(async move { accounts.add(imap_account(), &never()).await.ok() })
        };
        let model = AccountsModel::new(fixture.environment(), Box::new(add));
        model.reload().await;
        change(&model, |f| f.name = "Renamed".into());
        model.clone().run(AccountCommand::Add).await;
        assert_eq!(started.get(), 0);
        fixture.answers.unsaved.set(UnsavedChanges::Discard);
        model.clone().run(AccountCommand::Add).await;
        assert_eq!(started.get(), 1);
        assert_eq!(model.state.borrow().index(), Some(1));
    }

    #[tokio::test]
    async fn enabling_duplicating_and_removing() {
        let fixture = Fixture::new();
        let id = fixture.add(imap_account()).await.id;
        let model = model(&fixture).await;
        change(&model, |f| f.name = "Renamed".into());
        model.clone().run(AccountCommand::ToggleEnabled).await;
        assert!(!fixture.stored().await[0].is_enabled);
        assert!(model.has_unsaved_changes(), "a reload keeps the edits");
        model.clone().run(AccountCommand::Duplicate).await;
        assert_eq!(fixture.stored().await.len(), 1, "the question was cancelled");
        fixture.answers.unsaved.set(UnsavedChanges::Discard);
        model.clone().run(AccountCommand::Duplicate).await;
        let accounts = fixture.stored().await;
        assert_eq!(accounts.len(), 2);
        let copy = accounts.iter().find(|a| a.id != id).unwrap();
        assert_eq!(copy.authentication.password_reference, None);
        assert_eq!(model.state.borrow().selected, Some(copy.id));
        fixture.answers.confirm.set(false);
        model.clone().run(AccountCommand::Remove).await;
        assert_eq!(fixture.stored().await.len(), 2);
        fixture.answers.confirm.set(true);
        model.clone().run(AccountCommand::Remove).await;
        assert_eq!(fixture.stored().await.iter().map(|a| a.id).collect::<Vec<_>>(), [id]);
        assert_eq!(model.state.borrow().selected, Some(id));
    }

    #[tokio::test]
    async fn the_first_sign_in_binds_the_identity_and_starts_monitoring() {
        let _language = test_language(Language::English);
        let fixture = Fixture::with_registrations();
        let id = fixture.add(AccountSettings { is_enabled: false, ..oauth_account(None) }).await.id;
        let model = model(&fixture).await;
        model.clone().run(AccountCommand::SignIn).await;
        assert_eq!(status(&model), said("Accounts_SignedInStatus", false));
        let identity = |account: &AccountSettings| account.authentication.oauth.as_ref().unwrap().provider_account_id.clone();
        let stored = fixture.stored().await;
        assert!(stored[0].is_enabled);
        assert_eq!(identity(&stored[0]).as_deref(), Some("subject-1"));
        assert_eq!(fixture.tokens.requests.lock().unwrap()[0].expected_provider_account_id, None);

        // Again: the same identity is expected, and a paused account stays paused.
        fixture.accounts.set_enabled(id, false, &never()).await.unwrap();
        model.reload().await;
        model.clone().run(AccountCommand::SignIn).await;
        assert_eq!(status(&model), said("Accounts_SignedInPausedStatus", false));
        assert_eq!(fixture.tokens.requests.lock().unwrap()[1].expected_provider_account_id.as_deref(), Some("subject-1"));

        let other = fixture.add(oauth_account(None)).await.id;
        model.reload().await;
        model.select(other).await;
        model.clone().run(AccountCommand::SignIn).await;
        assert_eq!(status(&model), said("Accounts_SignIn_IdentityInUse", true));
        assert_eq!(identity(&fixture.stored().await[1]), None);
    }

    #[tokio::test]
    async fn a_failed_sign_in_changes_nothing_and_hides_the_provider_text() {
        let _language = test_language(Language::English);
        let fixture = Fixture::with_registrations();
        let account = fixture.add(oauth_account(None)).await;
        let model = model(&fixture).await;
        *fixture.tokens.result.lock().unwrap() = Err(TokenFailureKind::PolicyBlocked);
        model.clone().run(AccountCommand::SignIn).await;
        let (text, error) = status(&model);
        assert!(error && !text.contains("AADSTS"), "{text}");
        assert_eq!(fixture.stored().await[0], account);
    }

    #[tokio::test]
    async fn signing_out_forgets_the_identity_unless_it_fails() {
        let _language = test_language(Language::English);
        let fixture = Fixture::with_registrations();
        let account = fixture.add(oauth_account(Some("subject-1"))).await;
        fixture.add(oauth_account(Some("subject-1"))).await;
        let model = model(&fixture).await;
        fixture.tokens.fail_sign_out.store(true, Ordering::Relaxed);
        model.clone().run(AccountCommand::SignOut).await;
        assert_eq!(status(&model), said("OAuth_Error_Network", true));
        assert_eq!(fixture.stored().await[0], account);
        assert!(fixture.answers.asked.borrow()[0].1.contains(&trf("Accounts_SignOut_Shared", &["1"])));

        fixture.tokens.fail_sign_out.store(false, Ordering::Relaxed);
        model.clone().run(AccountCommand::SignOut).await;
        assert_eq!(status(&model), said("Accounts_SignedOutStatus", false));
        let stored = &fixture.stored().await[0];
        assert!(!stored.is_enabled);
        assert_eq!(stored.authentication.oauth.as_ref().unwrap().provider_account_id, None);
        assert_eq!(*fixture.tokens.signed_out.lock().unwrap(), [account.id]);
    }

    #[tokio::test]
    #[ignore = "writes pictures"]
    async fn pictures() {
        crate::shots::prepare();
        for (language, suffix) in [(Language::English, "en"), (Language::Czech, "cs")] {
            let _language = test_language(language);
            let fixture = Fixture::with_registrations();
            fixture.add(imap_account()).await;
            fixture
                .add(AccountSettings { display_name: "Work mail with a rather long name".into(), ..oauth_account(Some("s")) })
                .await;
            let model = model(&fixture).await;
            let (window, lists) = create_window().unwrap();
            connect(&model, &window, lists);
            model.notify();
            let take = |name: &str, height| crate::shots::take(&window, &format!("accounts-{name}-{suffix}"), 960, height);
            take("password", 680);
            take("tall", 2300);
            fixture.set_outcome(TestOutcome::failed(
                ProviderErrorCategory::TlsFailure,
                Some(crate::account_form::testing::tls_detail()),
            ));
            model.clone().run(AccountCommand::Test).await;
            take("tls", 2600);
            let folders = vec![
                folder("INBOX", FolderRole::Inbox),
                folder("Archive", FolderRole::Archive),
                folder("Work", FolderRole::None),
            ];
            fixture.set_outcome(success(ProviderCapabilities::FOLDERS, folders));
            model.clone().run(AccountCommand::Test).await;
            take("tested", 2600);
            let second = model.state.borrow().editors[1].id();
            model.set_selected(Some(second));
            take("oauth", 2300);
            crate::shots::take(&window, &format!("accounts-small-{suffix}"), 720, 480);
            window.hide().unwrap();
        }
    }
}
