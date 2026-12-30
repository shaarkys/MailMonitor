//! Lifecycle of the application: start, tray icon, main window and orderly end.

use crate::{
    app::App,
    composition, demo,
    host::{LocalFuture, PopupActions},
    locale,
    main_view::{MainView, ShellActions},
    popup::PopupController,
    strings::{self, count, tr, trf},
    ui::{self, Command, MessageDialog},
    windows::{ShowOptions, Windows},
};
use mailmonitor_core::{
    accounts::AccountId,
    clock::SystemClock,
    configuration::{ConfigurationError, ConfigurationStore, GeneralSettings},
    messages::MessageKey,
};
use mailmonitor_infrastructure::{Infrastructure, paths::AppPaths};
use mailmonitor_platform::{
    product,
    startup::StartupOptions,
    tray::{Tray, TrayEvent, TrayMenuEntry},
    tray_click::{TrayClickAction, TrayClickToggle},
    tray_indicator::{TrayState, TrayTexts},
    window,
};
use std::{
    cell::{Cell, RefCell},
    collections::HashSet,
    rc::{Rc, Weak},
    sync::Arc,
    time::{Duration, Instant},
};
use tokio_util::sync::CancellationToken;

const SHUTDOWN_TIMEOUT: Duration = Duration::from_secs(10);

thread_local! {
    static CURRENT: RefCell<Option<Rc<Shell>>> = const { RefCell::new(None) };
}

/// An error that ends the start: shown in a window of its own, then the process exits with the code.
#[derive(Debug)]
pub struct StartupFailure {
    pub title: String,
    pub message: String,
    pub exit_code: u8,
}

struct Texts;

impl TrayTexts for Texts {
    fn new_messages(&self, value: usize) -> String {
        count("Tray_New", value as u64, &[])
    }
    fn unread_messages(&self, value: usize) -> String {
        count("Tray_Unread", value as u64, &[])
    }
    fn paused(&self) -> String {
        tr("Status_Paused").to_owned()
    }
}

pub struct Shell {
    me: Weak<Self>,
    app: Rc<App>,
    view: Rc<MainView>,
    popup: RefCell<Option<Rc<PopupController>>>,
    tray: RefCell<Option<Tray>>,
    click: RefCell<TrayClickToggle>,
    general: RefCell<GeneralSettings>,
    background: CancellationToken,
    ending: Cell<bool>,
}

/// Runs the start on the UI thread; a failure ends in an error window.
pub fn start(paths: AppPaths, options: StartupOptions, exit_code: Rc<Cell<u8>>) {
    ui::spawn(async move {
        if let Err(failure) = start_core(paths, options).await {
            show_failure(failure, exit_code);
        }
    });
}

/// Shows the error; the event loop ends when the user closes it.
pub fn show_failure(failure: StartupFailure, exit_code: Rc<Cell<u8>>) {
    exit_code.set(failure.exit_code);
    let quit = || {
        let _ = slint::quit_event_loop();
    };
    let Ok(dialog) = MessageDialog::new() else { return quit() };
    dialog.set_heading(failure.title.into());
    dialog.set_message(failure.message.into());
    dialog.set_confirm_text(tr("Common_Close").into());
    dialog.set_information(true);
    let windows = Rc::new(Windows::default());
    let id = windows.show(&dialog, ShowOptions { independent: true, ..Default::default() });
    for register in [MessageDialog::on_confirm, MessageDialog::on_cancel] {
        let windows = windows.clone();
        register(&dialog, move || windows.close(id));
    }
    let keep = windows.clone();
    windows.on_closed(id, move || {
        drop(keep);
        quit();
    });
}

fn configuration_failure(error: ConfigurationError, paths: &AppPaths) -> StartupFailure {
    let file = paths.config_file().display().to_string();
    match error {
        ConfigurationError::UnsupportedVersion { found, supported } => {
            tracing::error!(found, supported, "The configuration was written by a newer version; it was left unchanged");
            StartupFailure {
                title: tr("Startup_ConfigTooNewTitle").into(),
                message: trf("Startup_ConfigTooNewMessage", &[&found.to_string(), &supported.to_string(), &file]),
                exit_code: 3,
            }
        }
        error => {
            tracing::error!(%error, "The configuration could not be loaded; it was left unchanged");
            StartupFailure {
                title: tr("Startup_ConfigUnreadableTitle").into(),
                message: trf("Startup_ConfigUnreadableMessage", &[&file]),
                exit_code: 3,
            }
        }
    }
}

fn general_failure(error: impl std::fmt::Display) -> StartupFailure {
    tracing::error!(%error, "Startup failed");
    StartupFailure { title: tr("Startup_FailedTitle").into(), message: tr("Startup_FailedMessage").into(), exit_code: 1 }
}

async fn start_core(paths: AppPaths, options: StartupOptions) -> Result<(), StartupFailure> {
    let infrastructure = Infrastructure::new(paths, Arc::new(SystemClock));
    let configuration = infrastructure.configuration.load().await.map_err(|e| configuration_failure(e, &infrastructure.paths))?;
    let general = configuration.general.clone();
    strings::set_language(strings::resolve_language(general.language.as_deref(), &locale::ui_language()));

    let services = composition::create_services(infrastructure, options.demo).map_err(general_failure)?;
    services.oauth.reload_registry(&configuration).await;
    services.cache.initialize().await.map_err(general_failure)?;
    if options.demo {
        let created = demo::seed_accounts(&services.accounts).await.map_err(general_failure)?;
        tracing::info!(created, "Demo mode");
        if created > 0 {
            // Only together with new demo accounts, never in an existing configuration.
            let seed = |c: &mut mailmonitor_core::configuration::AppConfiguration| {
                if c.rules.is_empty() {
                    c.rules = demo::rules();
                }
                if c.agents.targets.is_empty() {
                    c.agents.targets.push(demo::agent());
                }
            };
            services.configuration.update(seed).await.map_err(general_failure)?;
        }
    }

    // Rules before notifications: a rule can suppress an announcement.
    services.agents.start();
    services.rules.start();
    services.announcer.start();
    services.sync.start();
    let background = CancellationToken::new();
    tokio::spawn({
        let (updates, cancel) = (services.updates.clone(), background.clone());
        async move { updates.run(cancel).await }
    });
    log_start(&services, &options).await;
    tokio::spawn({
        let (cache, days) = (services.cache.clone(), general.cache_retention_days.max(1));
        async move {
            match cache.cleanup(Duration::from_secs(days as u64 * 24 * 60 * 60)).await {
                Ok(removed) => tracing::info!(removed, days, "Old messages were removed from the cache"),
                Err(error) => tracing::warn!(%error, "The cache cleanup failed"),
            }
        }
    });
    if general.start_with_operating_system {
        let auto_start = services.auto_start.clone();
        tokio::task::spawn_blocking(move || {
            if let Err(error) = auto_start.repair() {
                tracing::warn!(error, "The autostart entry could not be repaired");
            }
        });
    }

    let windows = Rc::new(Windows::default());
    windows.apply(&general);
    let app = App::new(services, windows);
    let view = MainView::new(&app);
    let shell = Rc::new_cyclic(|me| Shell {
        me: me.clone(),
        app: app.clone(),
        view: view.clone(),
        popup: RefCell::default(),
        tray: RefCell::default(),
        click: RefCell::default(),
        general: RefCell::new(general.clone()),
        background,
        ending: Cell::new(false),
    });
    CURRENT.set(Some(shell.clone()));

    let popup = PopupController::new(&app, shell.clone());
    popup.apply_settings(&general);
    app.services.notifications.attach(&app, &popup);
    *shell.popup.borrow_mut() = Some(popup);
    let me = Rc::downgrade(&shell);
    app.services.configuration.on_general_saved(move |saved| {
        let Some(shell) = me.upgrade() else { return false };
        shell.app.windows.apply(&saved);
        if let Some(popup) = &*shell.popup.borrow() {
            popup.apply_settings(&saved);
        }
        *shell.general.borrow_mut() = saved;
        true
    });
    let notices = Rc::downgrade(&view);
    app.set_notice(Some(Rc::new(move |title, text, error| {
        if let Some(view) = notices.upgrade() {
            view.show_notice(title, text, error);
        }
    })));

    view.initialize(shell.clone(), &configuration).await;
    if shell.ending.get() {
        return Ok(());
    }
    shell.create_tray();
    let hidden = options.start_minimized || general.start_minimized;
    if hidden && shell.tray.borrow().is_some() {
        tracing::info!("Started in the tray");
        ui::later(|| {
            window::trim_working_set();
        });
    } else {
        view.show(hidden);
    }
    Ok(())
}

async fn log_start(services: &crate::app::Services, options: &StartupOptions) {
    let sqlite = services.cache.statistics().await.map(|s| s.sqlite_version).unwrap_or_else(|_| "?".into());
    tracing::info!(
        version = product::version(),
        system = product::operating_system(),
        architecture = product::architecture(),
        sqlite,
        portable = services.infrastructure.paths.is_portable(),
        log_level = ?options.log_level,
        language = ?strings::language(),
        "Started {}",
        product::PRODUCT_NAME
    );
    if options.ignored_argument_count > 0 {
        tracing::info!(count = options.ignored_argument_count, "Unknown command-line arguments were ignored");
    }
}

/// Called on the UI thread when another instance was started.
pub fn activate() {
    if let Some(shell) = current() {
        shell.show_main_window();
    }
}

fn current() -> Option<Rc<Shell>> {
    CURRENT.with_borrow(Clone::clone)
}

fn on_tray_event(event: TrayEvent) {
    let Some(shell) = current().filter(|s| !s.ending.get()) else { return };
    match event {
        TrayEvent::Click => shell.tray_clicked(),
        TrayEvent::DoubleClick => {}
        TrayEvent::Menu(id) => match id.as_str() {
            "open" => shell.show_main_window(),
            "mail-client" => shell.view.run(Command::OpenMailClient, false),
            "refresh" => shell.view.run(Command::RefreshAll, false),
            "seen" => {
                let view = shell.view.clone();
                ui::spawn(async move { view.mark_all_seen().await });
            }
            "delete-marked" => {
                // The question needs a visible owner.
                shell.show_main_window();
                shell.view.run(Command::DeleteMarked, false);
            }
            "pause" => shell.view.run(Command::TogglePause, false),
            "exit" => shell.exit(),
            _ => {}
        },
    }
}

impl Shell {
    fn show_main_window(&self) {
        if !self.ending.get() {
            self.view.show(false);
        }
    }

    fn hide_main_window(&self) {
        if self.view.hide() {
            // Later: the window releases its memory after this event.
            slint::Timer::single_shot(Duration::from_millis(500), || {
                window::trim_working_set();
            });
        }
    }

    fn tray_clicked(&self) {
        let window = self.app.windows.main_state();
        let action = self.click.borrow_mut().on_click(
            Instant::now(),
            window.is_some_and(|w| !w.minimized),
            self.app.windows.has_owned(),
            || window.and_then(|w| w.handle).is_some_and(window::is_covered_by_another_program),
        );
        match action {
            TrayClickAction::Show => self.show_main_window(),
            TrayClickAction::Hide => self.hide_main_window(),
            TrayClickAction::None => {}
        }
    }

    fn tray_state(&self) -> TrayState {
        let s = self.view.tray_summary();
        TrayState::compute(product::PRODUCT_NAME, s.mode, &s.accounts, s.new, s.unread, s.paused, &Texts)
    }

    fn create_tray(&self) {
        if !product::supports_tray_icon() {
            return tracing::info!("No tray icon on this platform; closing the window ends the application");
        }
        let item = |id, text: &str| TrayMenuEntry::Item { id, text: native_menu_text(text), enabled: true };
        let menu = [
            item("open", tr("Tray_Open")),
            item("mail-client", tr("Command_OpenMailClient")),
            item("refresh", tr("Tray_RefreshAll")),
            item("seen", tr("Tray_MarkAllSeen")),
            item("delete-marked", tr("Command_DeleteMarked")),
            item("pause", tr("Command_Pause")),
            TrayMenuEntry::Separator,
            item("exit", tr("Tray_Exit")),
        ];
        match Tray::new(&self.tray_state(), &menu, |event| ui::post(move || on_tray_event(event))) {
            Ok(tray) => {
                *self.tray.borrow_mut() = Some(tray);
                self.summary_changed();
            }
            // Without a tray icon, closing the window ends the application instead of hiding the window.
            Err(error) => tracing::warn!(error, "The tray icon could not be created"),
        }
    }

    async fn end(self: Rc<Self>) {
        tracing::info!("Shutdown started");
        if let Some(popup) = &*self.popup.borrow() {
            popup.shutdown();
        }
        self.app.set_notice(None);
        // Closing the message windows records their place, which is part of the saved layout.
        self.view.close_message_windows();
        self.view.save_preferences().await;
        self.view.close();
        self.app.windows.close_all();
        self.tray.borrow_mut().take();
        self.background.cancel();
        let services = &self.app.services;
        let stop = async {
            services.announcer.stop().await;
            services.sync.stop().await;
            services.rules.stop().await;
            services.agents.stop().await;
            services.providers.dispose().await;
        };
        if tokio::time::timeout(SHUTDOWN_TIMEOUT, stop).await.is_err() {
            tracing::warn!("The background services did not stop in time");
        }
        tracing::info!("Shutdown completed");
        CURRENT.set(None);
        let _ = slint::quit_event_loop();
    }
}

/// Access keys of the texts (`_`) in the notation of native menus (`&`).
fn native_menu_text(text: &str) -> String {
    let text = text.replace('&', "&&");
    let mut result = String::with_capacity(text.len());
    let mut chars = text.chars().peekable();
    while let Some(c) = chars.next() {
        if c != '_' {
            result.push(c);
        } else if chars.next_if_eq(&'_').is_some() {
            result.push('_');
        } else {
            result.push('&');
        }
    }
    result
}

impl ShellActions for Shell {
    fn exit(&self) {
        if !self.ending.replace(true)
            && let Some(me) = self.me.upgrade()
        {
            ui::spawn(me.end());
        }
    }
    fn close_requested(&self) {
        if self.tray.borrow().is_some() && self.general.borrow().close_to_tray {
            self.hide_main_window();
        } else {
            self.exit();
        }
    }
    fn minimized(&self) {
        if self.tray.borrow().is_some() && self.general.borrow().minimize_to_tray {
            self.hide_main_window();
        }
    }
    fn summary_changed(&self) {
        let mut tray = self.tray.borrow_mut();
        let Some(tray) = tray.as_mut() else { return };
        tray.update(&self.tray_state());
        let summary = self.view.tray_summary();
        tray.set_menu_item(
            "delete-marked",
            &native_menu_text(&trf("Command_DeleteMarked", &[&summary.marked.to_string()])),
            summary.marked > 0,
        );
        tray.set_menu_item(
            "pause",
            &native_menu_text(tr(if summary.paused { "Command_Resume" } else { "Command_Pause" })),
            summary.has_accounts,
        );
        tray.set_menu_item("refresh", &native_menu_text(tr("Tray_RefreshAll")), summary.has_accounts);
    }
    fn account_removed(&self, account: AccountId) {
        if let Some(popup) = &*self.popup.borrow() {
            popup.remove_account(account);
        }
    }
    fn new_mail_acknowledged(&self) {
        if let Some(popup) = &*self.popup.borrow() {
            popup.drop_held();
        }
    }
}

impl PopupActions for Shell {
    fn show_message(&self, key: MessageKey, announced: Vec<MessageKey>) {
        // At once, while Windows still lets the click on the popup bring the application to the front.
        self.show_main_window();
        let view = self.view.clone();
        ui::spawn(async move {
            // False when it was deleted or moved meanwhile: the list shows what is there now.
            let _ = view.reveal(key, announced).await;
        });
    }
    fn open_main_window(&self) {
        self.show_main_window();
    }
    fn mark_all_seen(&self) -> LocalFuture<()> {
        let view = self.view.clone();
        Box::pin(async move { view.mark_all_seen().await })
    }
    fn handled(&self, keys: Vec<MessageKey>) -> LocalFuture<HashSet<MessageKey>> {
        self.view.handled(keys)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn access_keys_are_converted_for_native_menus() {
        assert_eq!(native_menu_text("_Open A & B __x"), "&Open A && B _x");
    }
}
