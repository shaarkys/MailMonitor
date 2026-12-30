//! Settings window: loading, saving, autostart and the samples of notifications. The edited values live in `settings_form`.

use crate::{
    account_form::Ask,
    agents_window,
    app::App,
    config_updater::ConfigurationUpdater,
    dialogs::UnsavedChanges,
    host::LocalFuture,
    notification_service::NewMailNotificationService,
    oauth_registrations, rules_window,
    settings_form::{Abilities, SettingsForm, option_texts},
    strings::tr,
    ui::{self, SettingsCommand, SettingsFields, SettingsPreviewRow, SettingsWindow},
    windows::{ShowOptions, WindowKind},
};
use mailmonitor_core::{
    accounts::palette,
    configuration::{ConfigurationError, GeneralSettings, NotificationPopupMode},
    platform::{AutoStartService, AutoStartStatus},
};
use mailmonitor_platform::do_not_disturb::{SystemDoNotDisturb, WindowsDoNotDisturb};
use slint::ComponentHandle;
use std::{
    cell::{Cell, RefCell},
    rc::Rc,
    sync::Arc,
};
use tokio_util::sync::CancellationToken;

ui::app_windows!(SettingsWindow);

/// Shows and plays samples with values that are not saved yet.
pub trait NotificationTester {
    fn show_test(&self, mode: NotificationPopupMode, seconds: i32, hide_details: bool);
    fn supports_sound(&self) -> bool;
    fn play_sound(&self, name: &str);
}

impl NotificationTester for NewMailNotificationService {
    fn show_test(&self, mode: NotificationPopupMode, seconds: i32, hide_details: bool) {
        self.show_test(mode, seconds, hide_details);
    }
    fn supports_sound(&self) -> bool {
        self.supports_sound()
    }
    fn play_sound(&self, name: &str) {
        self.play_sound(name);
    }
}

struct Environment {
    configuration: Arc<ConfigurationUpdater>,
    auto_start: Arc<dyn AutoStartService>,
    tester: Arc<dyn NotificationTester>,
    dialogs: Rc<dyn Ask>,
    /// The operating system can tell whether its do not disturb is on.
    system_do_not_disturb: bool,
    /// Lets the synchronization pick up the new limits.
    reload_sync: Box<dyn Fn() -> LocalFuture<()>>,
}

pub struct SettingsModel {
    env: Environment,
    form: RefCell<SettingsForm>,
    error: RefCell<String>,
    saving: Cell<bool>,
    asking: Cell<bool>,
    changed: RefCell<Option<Rc<dyn Fn()>>>,
}

/// Registry access can block for a moment.
async fn auto_start_call(
    service: &Arc<dyn AutoStartService>,
    call: impl FnOnce(&dyn AutoStartService) -> Result<AutoStartStatus, String> + Send + 'static,
) -> Result<AutoStartStatus, String> {
    let service = service.clone();
    tokio::task::spawn_blocking(move || call(&*service)).await.unwrap_or_else(|e| Err(e.to_string()))
}

async fn read_auto_start(service: &Arc<dyn AutoStartService>) -> Result<AutoStartStatus, String> {
    let status = auto_start_call(service, |s| s.status()).await;
    if let Err(error) = &status {
        tracing::warn!(error, "The autostart state could not be read");
    }
    status
}

impl SettingsModel {
    async fn load(env: Environment) -> Result<Rc<Self>, ConfigurationError> {
        let configuration = env.configuration.load().await?;
        let supported = env.auto_start.is_supported();
        let status = if supported { read_auto_start(&env.auto_start).await } else { Ok(AutoStartStatus::default()) };
        let abilities = Abilities {
            sound: env.tester.supports_sound(),
            system_do_not_disturb: env.system_do_not_disturb,
            auto_start: supported,
        };
        Ok(Rc::new(Self {
            form: RefCell::new(SettingsForm::new(&configuration, abilities, status)),
            env,
            error: RefCell::default(),
            saving: Cell::new(false),
            asking: Cell::new(false),
            changed: RefCell::default(),
        }))
    }

    fn notify(&self) {
        let changed = self.changed.borrow().clone();
        if let Some(changed) = changed {
            changed();
        }
    }

    fn fail(&self, text: impl Into<String>) -> bool {
        *self.error.borrow_mut() = text.into();
        self.notify();
        false
    }

    fn edit(&self, fields: SettingsFields) {
        self.form.borrow_mut().fields = fields;
        self.notify();
    }

    fn saved_elsewhere(&self, saved: &GeneralSettings) {
        self.form.borrow_mut().saved_elsewhere(saved);
        self.notify();
    }

    fn has_unsaved_changes(&self) -> bool {
        self.form.borrow().is_dirty()
    }

    fn test_notification(&self) {
        let form = self.form.borrow();
        if form.view().can_test {
            self.env.tester.show_test(form.popup(), form.seconds(), form.fields.hide_details);
        }
    }

    fn play_sound(&self) {
        let form = self.form.borrow();
        if form.view().can_play {
            self.env.tester.play_sound(form.sound());
        }
    }

    /// Validates and saves; true when everything was saved and the window can close.
    async fn save(&self) -> bool {
        if self.saving.replace(true) {
            return false;
        }
        let saved = self.save_core().await;
        self.saving.set(false);
        self.notify();
        saved
    }

    async fn save_core(&self) -> bool {
        let checked = self.form.borrow().validate();
        if let Err(error) = checked {
            return self.fail(error);
        }
        self.error.borrow_mut().clear();
        let auto_start = self.form.borrow().auto_start_edit();
        if let Some((enabled, minimized)) = auto_start
            && !self.apply_auto_start(enabled, minimized).await
        {
            return self.fail(tr("Settings_AutoStart_ChangeFailed"));
        }

        let form = self.form.borrow().clone();
        let saved = self
            .env
            .configuration
            .update_general_and_updates(|general, updates| {
                *general = form.general(general);
                *updates = form.updates(updates);
            })
            .await;
        match saved {
            // Theme, density and the rest are applied by the listeners of the saved settings.
            Ok((general, updates)) => self.form.borrow_mut().saved(general, updates),
            Err(error) => {
                tracing::error!(%error, "The settings could not be saved");
                return self.fail(tr("Settings_Error_SaveFailed"));
            }
        }
        tracing::info!("General settings saved");
        (self.env.reload_sync)().await;
        let note = self.form.borrow().auto_start_note.clone();
        if auto_start.is_some_and(|(enabled, _)| enabled) && !note.is_empty() {
            // Everything is saved, but Windows keeps the entry turned off: the window stays open and says so.
            return self.fail(note);
        }
        true
    }

    /// Afterwards the controls show the real state, also after a failure.
    async fn apply_auto_start(&self, enabled: bool, minimized: bool) -> bool {
        let status = auto_start_call(&self.env.auto_start, move |s| s.set_enabled(enabled, minimized)).await;
        let status = match status {
            Ok(status) => Ok(status),
            Err(error) => {
                tracing::error!(error, "Autostart could not be changed");
                let current = read_auto_start(&self.env.auto_start).await;
                self.form.borrow_mut().show_auto_start(current);
                return false;
            }
        };
        let mut form = self.form.borrow_mut();
        form.show_auto_start(status);
        let applied = form.fields.auto_start == enabled;
        if applied {
            form.auto_start_applied(enabled);
        } else {
            tracing::error!("The autostart entry did not take effect");
        }
        applied
    }

    /// Asks what happens to unsaved edits; true when the window may close.
    async fn confirm_close(&self) -> bool {
        if !self.has_unsaved_changes() {
            return true;
        }
        if self.asking.replace(true) {
            return false;
        }
        let answer = self.env.dialogs.ask_unsaved(tr("Unsaved_Title"), tr("Settings_UnsavedMessage")).await;
        self.asking.set(false);
        match answer {
            UnsavedChanges::Save => self.save().await,
            UnsavedChanges::Discard => true,
            UnsavedChanges::Cancel => false,
        }
    }
}

fn create_window(model: &SettingsModel) -> Result<SettingsWindow, slint::PlatformError> {
    let window = SettingsWindow::new()?;
    let texts = option_texts();
    window.set_languages(ui::texts(texts.languages));
    window.set_themes(ui::texts(texts.themes));
    window.set_color_styles(ui::texts(texts.color_styles));
    window.set_layouts(ui::texts(texts.layouts));
    window.set_open_modes(ui::texts(texts.open_modes));
    window.set_mark_read_modes(ui::texts(texts.mark_read));
    window.set_mail_clients(ui::texts(texts.mail_clients));
    window.set_delete_modes(ui::texts(texts.delete_modes));
    window.set_popups(ui::texts(texts.popups));
    window.set_tray_counts(ui::texts(texts.tray_counts));
    window.set_sounds(ui::texts(texts.sounds));
    window.set_popup_seconds(ui::texts(model.form.borrow().popup_seconds_texts()));
    let row = |account: &str, subject: &str, color: usize| SettingsPreviewRow {
        account: tr(account).into(),
        subject: tr(subject).into(),
        color: ui::color(palette::COLORS[color]).unwrap_or_default(),
    };
    window.set_preview(ui::model(vec![
        row("Settings_Preview_AccountPersonal", "Settings_Preview_Subject1", 0),
        row("Settings_Preview_AccountWork", "Settings_Preview_Subject2", 1),
        row("Settings_Preview_AccountPersonal", "Settings_Preview_Subject3", 0),
    ]));
    Ok(window)
}

fn render(model: &SettingsModel, window: &SettingsWindow) {
    let form = model.form.borrow();
    if window.get_fields() != form.fields {
        window.set_fields(form.fields.clone());
    }
    window.set_view(form.view());
    window.set_error(model.error.borrow().as_str().into());
    window.set_saving(model.saving.get());
}

/// `close` closes the window without questions.
fn connect(model: &Rc<SettingsModel>, window: &SettingsWindow, close: Rc<dyn Fn()>, open: impl Fn(SettingsCommand) + 'static) {
    let (weak_model, weak) = (Rc::downgrade(model), window.as_weak());
    *model.changed.borrow_mut() = Some(Rc::new(move || {
        if let (Some(model), Some(window)) = (weak_model.upgrade(), weak.upgrade()) {
            render(&model, &window);
        }
    }));
    let (editing, weak) = (model.clone(), window.as_weak());
    window.on_edited(move || {
        if let Some(window) = weak.upgrade() {
            editing.edit(window.get_fields());
        }
    });
    let commands = model.clone();
    window.on_command(move |command| match command {
        SettingsCommand::Save => {
            let (model, close) = (commands.clone(), close.clone());
            ui::spawn(async move {
                if model.save().await {
                    close();
                }
            });
        }
        SettingsCommand::Cancel => close(),
        SettingsCommand::TestNotification => commands.test_notification(),
        SettingsCommand::PlaySound => commands.play_sound(),
        SettingsCommand::Rules
        | SettingsCommand::Agents
        | SettingsCommand::OauthRegistrations
        | SettingsCommand::BrowseMailClient => open(command),
    });
}

/// Shows the settings (one window at most). Returns while it is open.
pub async fn show(app: &Rc<App>) {
    if app.windows.activate(WindowKind::Settings) {
        return;
    }
    let sync = app.services.sync.clone();
    let env = Environment {
        configuration: app.services.configuration.clone(),
        auto_start: app.services.auto_start.clone(),
        tester: app.services.notifications.clone(),
        dialogs: Rc::new(app.dialogs.clone()),
        system_do_not_disturb: WindowsDoNotDisturb.is_supported(),
        reload_sync: Box::new(move || {
            let sync = sync.clone();
            Box::pin(async move {
                if let Err(error) = sync.reload_accounts(&CancellationToken::new()).await {
                    tracing::warn!(%error, "The synchronization did not pick up the new settings");
                }
            })
        }),
    };
    let model = match SettingsModel::load(env).await {
        Ok(model) => model,
        Err(error) => {
            tracing::error!(%error, "The settings could not be read");
            return app.notify(tr("Settings_Title"), tr("Notify_WindowFailed"), true);
        }
    };
    if app.windows.activate(WindowKind::Settings) {
        return;
    }
    let window = match create_window(&model) {
        Ok(window) => window,
        Err(error) => {
            tracing::error!(%error, "The settings window could not be created");
            return app.notify(tr("Settings_Title"), tr("Notify_WindowFailed"), true);
        }
    };

    let id = Rc::new(Cell::new(0));
    let close: Rc<dyn Fn()> = Rc::new({
        let (windows, id) = (Rc::downgrade(&app.windows), id.clone());
        move || {
            if let Some(windows) = windows.upgrade() {
                windows.close(id.get());
            }
        }
    });
    let (owner, picking) = (Rc::downgrade(app), model.clone());
    connect(&model, &window, close.clone(), move |command| {
        let Some(app) = owner.upgrade() else { return };
        let model = picking.clone();
        ui::spawn(async move {
            match command {
                SettingsCommand::Rules => rules_window::show(&app, None).await,
                SettingsCommand::Agents => agents_window::show(&app).await,
                SettingsCommand::BrowseMailClient => {
                    let (title, kind) = (tr("Settings_MailClient_Pick"), tr("Settings_MailClient_PickType"));
                    if let Some(path) = app.dialogs.pick_file(title, kind, &["exe"]).await {
                        model.form.borrow_mut().choose_mail_client(&path.to_string_lossy());
                        model.notify();
                    }
                }
                _ => oauth_registrations::show(&app).await,
            }
        });
    });
    model.notify();
    let follower = Rc::downgrade(&model);
    app.services.configuration.on_general_saved(move |saved| {
        let Some(model) = follower.upgrade() else { return false };
        model.saved_elsewhere(&saved);
        true
    });
    let guard = move || {
        if !model.has_unsaved_changes() {
            return true;
        }
        let (model, close) = (model.clone(), close.clone());
        ui::spawn(async move {
            if model.confirm_close().await {
                close();
            }
        });
        false
    };
    id.set(
        app.windows
            .show(&window, ShowOptions { kind: Some(WindowKind::Settings), guard: Some(Rc::new(guard)), ..Default::default() }),
    );
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{
        account_form::testing::{Fixture, imap_account},
        strings::{Language, test_language},
    };
    use mailmonitor_core::{
        configuration::{AppConfiguration, NavigationLayout, ThemePreference},
        platform::AutoStartState,
    };
    use std::sync::Mutex;

    /// Registration in memory; `forced` is what the system answers to every change.
    #[derive(Default)]
    struct FakeAutoStart {
        unsupported: bool,
        status: Mutex<Option<Result<AutoStartStatus, String>>>,
        forced: Option<Result<AutoStartStatus, String>>,
        changes: Mutex<Vec<(bool, bool)>>,
    }

    impl AutoStartService for FakeAutoStart {
        fn is_supported(&self) -> bool {
            !self.unsupported
        }
        fn status(&self) -> Result<AutoStartStatus, String> {
            assert!(!self.unsupported);
            self.status.lock().unwrap().clone().unwrap_or_else(|| Ok(Default::default()))
        }
        fn set_enabled(&self, enabled: bool, starts_minimized: bool) -> Result<AutoStartStatus, String> {
            self.changes.lock().unwrap().push((enabled, starts_minimized));
            let state = if enabled { AutoStartState::On } else { AutoStartState::Off };
            let status = Ok(AutoStartStatus { state, starts_minimized, registered_executable: None });
            let status = self.forced.clone().unwrap_or(status);
            if status.is_ok() {
                *self.status.lock().unwrap() = Some(status.clone());
            }
            status
        }
        fn repair(&self) -> Result<bool, String> {
            unreachable!("the settings window never repairs")
        }
    }

    #[derive(Default)]
    struct FakeNotifications {
        tests: Mutex<Vec<(NotificationPopupMode, i32, bool)>>,
        sounds: Mutex<Vec<String>>,
    }

    impl NotificationTester for FakeNotifications {
        fn show_test(&self, mode: NotificationPopupMode, seconds: i32, hide_details: bool) {
            self.tests.lock().unwrap().push((mode, seconds, hide_details));
        }
        fn supports_sound(&self) -> bool {
            true
        }
        fn play_sound(&self, name: &str) {
            self.sounds.lock().unwrap().push(name.into());
        }
    }

    struct Setup {
        fixture: Fixture,
        auto_start: Arc<FakeAutoStart>,
        notifications: Arc<FakeNotifications>,
        reloads: Rc<Cell<usize>>,
    }

    impl Setup {
        fn new(auto_start: FakeAutoStart) -> Self {
            Self {
                fixture: Fixture::new(),
                auto_start: Arc::new(auto_start),
                notifications: Arc::default(),
                reloads: Rc::default(),
            }
        }
        fn updater(&self) -> ConfigurationUpdater {
            ConfigurationUpdater::new(self.fixture.infrastructure.configuration.clone(), self.fixture.gate.clone())
        }
        async fn model(&self) -> Rc<SettingsModel> {
            let reloads = self.reloads.clone();
            let env = Environment {
                configuration: Arc::new(self.updater()),
                auto_start: self.auto_start.clone(),
                tester: self.notifications.clone(),
                dialogs: self.fixture.answers.clone(),
                system_do_not_disturb: true,
                reload_sync: Box::new(move || {
                    reloads.set(reloads.get() + 1);
                    Box::pin(async {})
                }),
            };
            SettingsModel::load(env).await.unwrap()
        }
        async fn stored(&self) -> AppConfiguration {
            self.fixture.configuration().await
        }
        fn changes(&self) -> Vec<(bool, bool)> {
            self.auto_start.changes.lock().unwrap().clone()
        }
    }

    fn change(model: &SettingsModel, change: impl FnOnce(&mut SettingsFields)) {
        let mut fields = model.form.borrow().fields.clone();
        change(&mut fields);
        model.edit(fields);
    }

    #[tokio::test]
    async fn saving_replaces_only_the_general_settings() {
        let setup = Setup::new(Default::default());
        let model = setup.model().await;
        // Another writer adds an account while the window is open.
        let account = setup.fixture.add(imap_account()).await;
        change(&model, |f| {
            f.theme = 2;
            f.compact = false;
            f.concurrent = 2;
            f.layout = 1;
            f.check_updates = true;
            f.prereleases = true;
        });
        assert!(model.has_unsaved_changes());
        assert!(model.save().await);
        assert!(!model.has_unsaved_changes());
        let stored = setup.stored().await;
        assert_eq!(stored.accounts, [account]);
        assert_eq!(stored.general.theme, ThemePreference::Dark);
        assert_eq!((stored.general.compact_mode, stored.general.max_concurrent_syncs), (false, 2));
        assert_eq!(stored.general.navigation_layout, NavigationLayout::Tabs);
        assert!(stored.updates.check_automatically && stored.updates.include_prereleases);
        assert_eq!(setup.reloads.get(), 1);
        assert!(setup.changes().is_empty(), "autostart was not edited");
    }

    #[tokio::test]
    async fn a_layout_from_the_view_menu_survives_saving() {
        let setup = Setup::new(Default::default());
        let model = setup.model().await;
        setup.updater().update_general(|g| g.navigation_layout = NavigationLayout::Tabs).await.unwrap();
        change(&model, |f| f.compact = !f.compact);
        assert!(model.save().await);
        assert_eq!(setup.stored().await.general.navigation_layout, NavigationLayout::Tabs);
        assert!(!model.has_unsaved_changes());
    }

    #[tokio::test]
    async fn invalid_values_are_not_saved() {
        let setup = Setup::new(Default::default());
        let model = setup.model().await;
        change(&model, |f| {
            f.concurrent = 17;
            f.auto_start = true;
        });
        assert!(!model.save().await);
        assert!(!model.error.borrow().is_empty());
        assert_eq!(setup.stored().await.general.max_concurrent_syncs, 4);
        assert!(setup.changes().is_empty() && setup.reloads.get() == 0);
    }

    #[tokio::test]
    async fn a_failed_save_is_reported() {
        let _language = test_language(Language::English);
        let setup = Setup::new(Default::default());
        let model = setup.model().await;
        // A folder in the place of the file.
        std::fs::create_dir_all(setup.fixture.infrastructure.paths.config_file()).unwrap();
        assert!(!model.save().await);
        assert_eq!(*model.error.borrow(), tr("Settings_Error_SaveFailed"));
    }

    #[tokio::test]
    async fn closing_with_edits_asks() {
        let setup = Setup::new(Default::default());
        for (answer, closes, saves) in
            [(UnsavedChanges::Cancel, false, false), (UnsavedChanges::Discard, true, false), (UnsavedChanges::Save, true, true)]
        {
            let model = setup.model().await;
            assert!(model.confirm_close().await, "nothing was edited");
            change(&model, |f| f.compact = false);
            setup.fixture.answers.unsaved.set(answer);
            assert_eq!(model.confirm_close().await, closes, "{answer:?}");
            assert_eq!(!setup.stored().await.general.compact_mode, saves, "{answer:?}");
        }
        assert_eq!(setup.fixture.questions().len(), 3);

        let model = setup.model().await;
        change(&model, |f| f.retention = 0);
        assert!(!model.confirm_close().await, "invalid values keep the window open");
        assert!(!model.error.borrow().is_empty());
    }

    #[tokio::test]
    async fn samples_use_the_unsaved_values() {
        let setup = Setup::new(Default::default());
        let model = setup.model().await;
        change(&model, |f| {
            f.popup_seconds = 0;
            f.hide_details = true;
            f.sound = 2;
        });
        model.test_notification();
        model.play_sound();
        change(&model, |f| f.notifications = false);
        model.test_notification();
        model.play_sound();
        assert_eq!(*setup.notifications.tests.lock().unwrap(), [(NotificationPopupMode::Desktop, 5, true)]);
        assert_eq!(*setup.notifications.sounds.lock().unwrap(), ["reminder"]);
        assert_eq!(setup.stored().await, AppConfiguration::default());
    }

    #[tokio::test]
    async fn autostart_changes_only_on_save_and_only_when_edited() {
        let setup = Setup::new(Default::default());
        let model = setup.model().await;
        change(&model, |f| f.auto_start = true);
        assert!(model.has_unsaved_changes() && setup.changes().is_empty());
        assert!(model.save().await);
        assert!(setup.stored().await.general.start_with_operating_system);
        assert!(!model.has_unsaved_changes());
        change(&model, |f| f.auto_start_minimized = false);
        assert!(model.save().await);
        change(&model, |f| f.auto_start = false);
        assert!(model.save().await);
        assert_eq!(setup.changes(), [(true, true), (true, false), (false, false)]);
        assert!(!setup.stored().await.general.start_with_operating_system);
    }

    #[tokio::test]
    async fn a_failed_autostart_change_saves_nothing_and_shows_the_real_state() {
        let _language = test_language(Language::English);
        for forced in [Err("denied".to_owned()), Ok(AutoStartStatus::default())] {
            let setup = Setup::new(FakeAutoStart { forced: Some(forced), ..Default::default() });
            let model = setup.model().await;
            change(&model, |f| {
                f.auto_start = true;
                f.compact = false;
            });
            assert!(!model.save().await);
            assert_eq!(*model.error.borrow(), tr("Settings_AutoStart_ChangeFailed"));
            assert!(!model.form.borrow().fields.auto_start);
            assert_eq!(setup.stored().await, AppConfiguration::default());
        }
    }

    #[tokio::test]
    async fn an_entry_that_windows_turned_off_is_saved_and_reported_once() {
        let _language = test_language(Language::English);
        let forced =
            AutoStartStatus { state: AutoStartState::DisabledBySystem, starts_minimized: true, registered_executable: None };
        let setup = Setup::new(FakeAutoStart { forced: Some(Ok(forced)), ..Default::default() });
        let model = setup.model().await;
        change(&model, |f| f.auto_start = true);
        assert!(!model.save().await);
        assert_eq!(*model.error.borrow(), tr("Settings_AutoStart_DisabledBySystem"));
        assert!(setup.stored().await.general.start_with_operating_system && !model.has_unsaved_changes());
        assert!(model.save().await, "nothing about autostart changed: a second save closes the window");
    }

    #[tokio::test]
    async fn another_registered_copy_is_left_alone() {
        let setup = Setup::new(Default::default());
        *setup.auto_start.status.lock().unwrap() = Some(Ok(AutoStartStatus {
            state: AutoStartState::OtherExecutable,
            starts_minimized: true,
            registered_executable: Some(r"D:\other\MailMonitor.exe".into()),
        }));
        setup.updater().update_general(|g| g.start_with_operating_system = true).await.unwrap();
        let model = setup.model().await;
        change(&model, |f| f.compact = false);
        assert!(model.save().await);
        assert!(setup.changes().is_empty());
        assert!(setup.stored().await.general.start_with_operating_system);
    }

    #[tokio::test]
    async fn unsupported_autostart_is_never_called() {
        let setup = Setup::new(FakeAutoStart { unsupported: true, ..Default::default() });
        let model = setup.model().await;
        assert!(!model.form.borrow().view().auto_start_supported);
        change(&model, |f| f.auto_start = true);
        assert!(model.save().await);
        assert!(setup.changes().is_empty());
    }

    #[tokio::test]
    #[ignore = "writes pictures"]
    async fn pictures() {
        crate::shots::prepare();
        for (language, suffix) in Language::ALL.map(|l| (l, l.code())) {
            let _language = test_language(language);
            let setup = Setup::new(Default::default());
            *setup.auto_start.status.lock().unwrap() = Some(Ok(AutoStartStatus {
                state: AutoStartState::OtherExecutable,
                starts_minimized: true,
                registered_executable: Some(r"D:\other\MailMonitor.exe".into()),
            }));
            let model = setup.model().await;
            let window = create_window(&model).unwrap();
            connect(&model, &window, Rc::new(|| {}), |_| {});
            change(&model, |f| {
                f.language = 2;
                f.auto_start = true;
                f.start_minimized = true;
                f.dnd = true;
                f.color_style = 1;
                f.mail_client = 1;
                f.mail_client_path = r"C:\Program Files\Example\mail.exe".into();
            });
            crate::shots::take(&window, &format!("settings-tall-{suffix}"), 640, 2900);
            change(&model, |f| f.retention = 0);
            model.save().await;
            crate::shots::take(&window, &format!("settings-normal-{suffix}"), 640, 680);
            crate::shots::take(&window, &format!("settings-small-{suffix}"), 520, 420);
            window.hide().unwrap();
        }
    }
}
