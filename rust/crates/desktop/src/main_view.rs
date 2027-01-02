//! Behaviour of the main window: navigation, message list, commands, counters and the message windows that belong to it.
//!
//! The view outlives its window: in the tray only this state stays in memory, the window is created again when it is shown.

use crate::{
    about, account_wizard, accounts_window, agents_window,
    app::App,
    columns::{Columns, canonical_id},
    demo, diagnostics, display,
    host::{AllowsPictures, LocalFuture, MessageWindowActions, MessageWindowOptions, MessageWindowView},
    import_window,
    message_rows::{AccountLook, Appearance, Grouping, MessageList, MessageRow, Sort, Step},
    message_window,
    native::{self, WindowEvent},
    navigation::{Folders, MAX_LISTED_MESSAGES, Navigation, Node, Selected, compare_messages, folder_label},
    planner::{self, OperationAvailability},
    preview::PreviewController,
    rules_apply::{self, Plan},
    rules_window::{self, RuleSeed},
    settings_transfer, settings_window,
    strings::{self, count, tr, trf},
    ui::{self, Availability, Command, Debouncer, Main, MainWindow, NavCommand, Theme},
    windows::{ShowOptions, WindowKind},
};
use mailmonitor_application::{
    accounts::connection_policy::is_different_mailbox,
    notifications::is_handled_by_operation,
    operations::MessageOperations,
    rules::{RuleRunRequest, RuleSimulationRequest},
    sync::{INBOX_SCOPE_ID, monitored_folder_selection as monitored},
};
use mailmonitor_core::{
    accounts::{AccountId, AccountSettings, AccountViewSettings, FolderDisplayMode, MailProtocol, ReadStateFilter},
    configuration::{
        DeleteMode, GeneralSettings, MarkReadOnViewMode, MessageOpenMode, NavigationLayout, TrayCountMode, UiPreferences,
        WindowPlacement,
    },
    import::ImportSourceKind,
    messages::{MailFolder, MessageKey},
    providers::{MessageOperationKind as Kind, OperationState, ProviderCapabilities, ProviderErrorCategory},
    rules::evaluator::applicable_rules,
    secrets::SecretStoreAvailability,
    storage::{CachedMessage, MailboxCache, MessageQuery, MessageSortField, StorageResult},
    updates::{AvailableUpdate, UpdateCheckStatus},
};
use mailmonitor_platform::{product, tray_indicator::AccountMailCount};
use mailmonitor_security::{content, text::clean_single_line};
use slint::{ComponentHandle, LogicalSize, Model, ModelRc, PhysicalPosition, SharedString};
use std::{
    cell::{Cell, RefCell},
    collections::{HashMap, HashSet},
    rc::{Rc, Weak},
    sync::Arc,
    time::Duration,
};
use tokio_util::sync::CancellationToken;

const MAX_MESSAGE_WINDOWS: usize = 20;
const MAX_SAVE_BYTES: u64 = 50 * 1024 * 1024;
const SEARCH_DELAY: Duration = Duration::from_millis(300);
const RELOAD_DELAY: Duration = Duration::from_millis(400);
const PREVIEW_DELAY: Duration = Duration::from_millis(200);
const MARK_READ_DELAY: Duration = Duration::from_millis(1500);
const ACKNOWLEDGE_DELAY: Duration = Duration::from_secs(2);
const COUNTS_DELAY: Duration = Duration::from_millis(150);
const NOTICE_TIME: Duration = Duration::from_secs(8);
const VIEW_STATE_DELAY: Duration = Duration::from_secs(1);

#[derive(Default)]
struct Timers {
    search: Debouncer,
    reload: Debouncer,
    preview: Debouncer,
    mark_read: Debouncer,
    acknowledge: Debouncer,
    counts: Debouncer,
    view_state: Debouncer,
    notice: Debouncer,
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum Activation {
    Click,
    ModifiedClick,
    DoubleClick,
    Keyboard,
}

/// Part of the settings that is saved shortly after the user changed it.
#[derive(Clone, PartialEq)]
struct ViewState {
    unread_only: bool,
    selected: Selected,
    sort: Sort,
}

struct OpenWindow {
    view: Rc<dyn MessageWindowView>,
    row: MessageRow,
    /// Follows the selection when a single click opens messages.
    follows: bool,
}

#[derive(Default)]
struct State {
    general: GeneralSettings,
    ui: UiPreferences,
    search: String,
    unread_only: bool,
    preview_visible: bool,
    actions_visible: bool,
    status: String,
    warning: String,
    count_text: String,
    cache_text: String,
    marked: usize,
    /// The connection to the agents, when one is set up.
    agents: Option<agents_window::ConnectionStatus>,
    counts_loaded: bool,
    acknowledge_on_first_counts: bool,
    window_active: bool,
    initialized: bool,
    closed: bool,
    sort: Sort,
    saved: Option<ViewState>,
    /// Folder of the last session, until the folder list of its account has been loaded.
    pending_folder: Option<Selected>,
    mark_read_candidate: Option<MessageKey>,
    folder_labels: HashMap<AccountId, HashMap<String, SharedString>>,
    outside_junk: HashMap<AccountId, HashMap<String, bool>>,
    message_placement: Option<WindowPlacement>,
}

struct Shown {
    window: slint::Weak<MainWindow>,
    preview: Rc<PreviewController>,
}

struct Counts {
    accounts: Vec<(AccountId, usize, usize)>,
    marked: Vec<MessageKey>,
}

/// What the tray shows about the main view.
pub struct TraySummary {
    pub mode: TrayCountMode,
    pub accounts: Vec<AccountMailCount>,
    pub new: usize,
    pub unread: usize,
    pub paused: bool,
    pub marked: usize,
    pub has_accounts: bool,
}

/// What the view asks the shell for.
pub trait ShellActions {
    /// Ends the application.
    fn exit(&self);
    /// The window should disappear; false when it stays (the shell ends the application instead or a dialog is open).
    fn close_requested(&self);
    fn minimized(&self);
    /// Counters, the pause state or the marked messages changed.
    fn summary_changed(&self);
    fn account_removed(&self, account: AccountId);
    fn new_mail_acknowledged(&self);
}

pub struct MainView {
    me: Weak<Self>,
    app: Rc<App>,
    shell: RefCell<Option<Rc<dyn ShellActions>>>,
    list: Rc<MessageList>,
    navigation: RefCell<Navigation>,
    columns: RefCell<Columns>,
    state: RefCell<State>,
    shown: RefCell<Option<Shown>>,
    windows: RefCell<Vec<OpenWindow>>,
    timers: Timers,
    /// Number of the newest load; results of older ones are dropped.
    load: Cell<u64>,
    accounts_gate: tokio::sync::Mutex<()>,
    accounts_queued: Cell<bool>,
}

fn sort_field(column: Option<&str>) -> Option<MessageSortField> {
    match column? {
        "Received" => Some(MessageSortField::ReceivedUtc),
        "Subject" => Some(MessageSortField::Subject),
        "SenderAddress" => Some(MessageSortField::Sender),
        "Size" => Some(MessageSortField::Size),
        _ => None,
    }
}

async fn load_messages(cache: &dyn MailboxCache, queries: &[MessageQuery]) -> StorageResult<(Vec<CachedMessage>, usize)> {
    let mut messages = vec![];
    let mut total = 0;
    for query in queries {
        messages.extend(cache.query(query).await?);
        total += cache.count(query).await?;
    }
    if let [first, _, ..] = queries {
        messages.sort_by(|x, y| compare_messages(x, y, first.sort_by, first.descending));
        messages.truncate(MAX_LISTED_MESSAGES);
    }
    for message in &mut messages {
        // The list does not show headers; 5000 messages would keep megabytes of them.
        message.summary.headers.clear();
    }
    Ok((messages, total))
}

async fn load_counts(cache: &dyn MailboxCache, accounts: &[AccountId]) -> StorageResult<Counts> {
    let mut result = vec![];
    for &id in accounts {
        let query = |new_only| MessageQuery { accounts: vec![id], unread_only: !new_only, new_only, ..Default::default() };
        result.push((id, cache.count(&query(false)).await?, cache.count(&query(true)).await?));
    }
    Ok(Counts { accounts: result, marked: cache.get_marked_for_delete().await? })
}

impl MainView {
    pub fn new(app: &Rc<App>) -> Rc<Self> {
        Rc::new_cyclic(|me| Self {
            me: me.clone(),
            app: app.clone(),
            shell: RefCell::default(),
            list: Rc::default(),
            navigation: RefCell::default(),
            columns: RefCell::default(),
            state: RefCell::default(),
            shown: RefCell::default(),
            windows: RefCell::default(),
            timers: Timers::default(),
            load: Cell::new(0),
            accounts_gate: tokio::sync::Mutex::default(),
            accounts_queued: Cell::new(false),
        })
    }

    fn cache(&self) -> Arc<dyn MailboxCache> {
        self.app.services.cache.clone()
    }

    /// Runs a task that needs the view; it ends when the view is gone.
    fn start<F: Future<Output = ()> + 'static>(&self, task: impl FnOnce(Rc<Self>) -> F) {
        if let Some(me) = self.me.upgrade() {
            ui::spawn(task(me));
        }
    }

    fn debounce<F: Future<Output = ()> + 'static>(
        &self,
        timer: &Debouncer,
        delay: Duration,
        task: impl FnOnce(Rc<Self>) -> F + 'static,
    ) {
        let me = self.me.clone();
        timer.run(delay, move || {
            if let Some(me) = me.upgrade() {
                ui::spawn(task(me));
            }
        });
    }

    fn shell(&self) -> Option<Rc<dyn ShellActions>> {
        self.shell.borrow().clone()
    }

    fn window(&self) -> Option<MainWindow> {
        self.shown.borrow().as_ref().and_then(|s| s.window.upgrade())
    }

    fn preview(&self) -> Option<Rc<PreviewController>> {
        self.shown.borrow().as_ref().map(|s| s.preview.clone())
    }

    fn message_windows(&self) -> Vec<Rc<dyn MessageWindowView>> {
        self.windows.borrow().iter().map(|w| w.view.clone()).collect()
    }

    // ----- Start and end -----

    pub async fn initialize(
        &self,
        shell: Rc<dyn ShellActions>,
        configuration: &mailmonitor_core::configuration::AppConfiguration,
    ) {
        *self.shell.borrow_mut() = Some(shell);
        let (general, preferences) = (&configuration.general, &configuration.ui);
        {
            let mut state = self.state.borrow_mut();
            state.general = general.clone();
            state.ui = preferences.clone();
            state.preview_visible = preferences.preview_pane_visible;
            state.actions_visible = preferences.message_actions_visible;
            state.message_placement = preferences.message_window.clone();
            state.sort = Sort {
                column: preferences.sort_column.as_deref().and_then(canonical_id).map(str::to_owned),
                descending: preferences.sort_descending,
            };
            state.unread_only = preferences.unread_only;
        }
        self.list.set_sort(self.state.borrow().sort.clone());
        self.columns.borrow_mut().restore(&preferences.columns);
        self.apply_general(general);
        self.listen();
        if let Err(error) = self.reload_accounts().await {
            tracing::error!(%error, "The accounts could not be loaded");
            self.set_status(tr("Status_LoadFailed"));
        }
        self.check_secret_store().await;
        self.restore_navigation(preferences);
        {
            let mut state = self.state.borrow_mut();
            state.initialized = true;
            state.saved = None;
        }
        let view_state = self.view_state();
        self.state.borrow_mut().saved = Some(view_state);
        self.apply_folder_view();
        self.reload().await;
    }

    /// Follows changes of the services on the UI thread.
    fn listen(&self) {
        let services = &self.app.services;
        fn follow<T: Clone + 'static>(
            me: &Weak<MainView>,
            mut events: tokio::sync::broadcast::Receiver<T>,
            action: impl Fn(&Rc<MainView>, Option<T>) + 'static,
        ) {
            let me = me.clone();
            ui::spawn(async move {
                loop {
                    let event = match events.recv().await {
                        Ok(event) => Some(event),
                        // Missed events: the action looks at the current state.
                        Err(tokio::sync::broadcast::error::RecvError::Lagged(_)) => None,
                        Err(tokio::sync::broadcast::error::RecvError::Closed) => return,
                    };
                    match me.upgrade() {
                        Some(me) if !me.state.borrow().closed => action(&me, event),
                        _ => return,
                    }
                }
            });
        }
        follow(&self.me, services.accounts.subscribe_accounts_changed(), |me, _| {
            me.start(|me| async move { me.accounts_changed().await })
        });
        follow(&self.me, services.dots.subscribe(), |me, _| me.start(|me| async move { me.agents_changed().await }));
        self.start(|me| async move { me.agents_changed().await });
        follow(&self.me, services.sync.events().subscribe_status_changed(), |me, status| {
            if let Some(status) = status {
                if let Some(account) = me.navigation.borrow_mut().account_mut(status.account_id) {
                    account.apply_status(&status);
                }
                me.push_navigation();
                me.push_status();
            }
        });
        follow(&self.me, services.sync.events().subscribe_sync_completed(), |me, _| me.reload_soon());
        follow(&self.me, services.rules.subscribe_annotations_changed(), |me, _| me.reload_soon());
        follow(&self.me, services.updates.subscribe_checked(), |me, _| me.push_status());
        let me = self.me.clone();
        services.configuration.on_general_saved(move |general| {
            let Some(me) = me.upgrade() else { return false };
            me.apply_general(&general);
            true
        });
    }

    /// Stops all delayed work. Called once at the end of the application.
    pub fn close(&self) {
        self.state.borrow_mut().closed = true;
        for timer in [
            &self.timers.search,
            &self.timers.reload,
            &self.timers.preview,
            &self.timers.mark_read,
            &self.timers.acknowledge,
            &self.timers.counts,
            &self.timers.view_state,
            &self.timers.notice,
        ] {
            timer.cancel();
        }
    }

    // ----- Window -----

    /// Shows the window, creating it when it is in the tray.
    pub fn show(&self, minimized: bool) {
        if self.app.windows.activate(WindowKind::Main) {
            return;
        }
        let window = match MainWindow::new() {
            Ok(window) => window,
            Err(error) => {
                tracing::error!(%error, "The main window could not be created");
                return;
            }
        };
        let preview = PreviewController::new(&self.app, window.as_weak(), self.allows_pictures());
        *self.shown.borrow_mut() = Some(Shown { window: window.as_weak(), preview });
        self.connect(&window);
        self.push_all(&window);
        let placed = self.place(&window);
        let me = self.me.clone();
        let guard: crate::windows::CloseGuard = Rc::new(move || {
            if let Some(shell) = me.upgrade().and_then(|m| m.shell()) {
                // The callback may close this very window, so it runs after the current event.
                ui::later(move || shell.close_requested());
            }
            false
        });
        let options =
            ShowOptions { kind: Some(WindowKind::Main), independent: true, placed, guard: Some(guard), ..Default::default() };
        self.app.windows.show(&window, options);
        if minimized {
            window.window().set_minimized(true);
        }
        let (weak, me) = (window.as_weak(), self.me.clone());
        ui::when_native(
            move || weak.upgrade(),
            |w| native::handle(w.window()),
            move |_, handle| {
                // After it was minimized into the tray, Windows shows the new window behind those of other programs.
                if !minimized {
                    native::activate(handle);
                }
                let active = native::is_foreground(handle);
                let events = me.clone();
                native::watch(handle, move |event| {
                    let me = events.clone();
                    ui::later(move || {
                        if let Some(me) = me.upgrade() {
                            me.window_event(event);
                        }
                    });
                });
                if let Some(me) = me.upgrade() {
                    me.window_event(WindowEvent::Active(active));
                    me.app.windows.show_hidden();
                }
            },
        );
        window.invoke_focus_list();
        self.show_preview();
    }

    /// Closes the window but keeps the view, for the tray. False while a dialog waits for an answer.
    pub fn hide(&self) -> bool {
        if !self.app.windows.hide_owned() {
            return false;
        }
        self.remember_window();
        self.shown.borrow_mut().take();
        self.app.windows.close_kind(WindowKind::Main);
        self.set_window_active(false);
        self.timers.mark_read.cancel();
        true
    }

    fn window_event(&self, event: WindowEvent) {
        match event {
            WindowEvent::Active(active) => self.set_window_active(active),
            WindowEvent::Minimized => {
                if let Some(shell) = self.shell() {
                    shell.minimized();
                }
            }
            WindowEvent::SessionEnding => {
                self.start(|me| async move { me.save_preferences().await });
            }
        }
    }

    /// Restores size and place; returns whether the place is known.
    fn place(&self, window: &MainWindow) -> bool {
        let state = self.state.borrow();
        let stored = &state.ui;
        if let (Some(width), Some(height)) = (stored.window_width, stored.window_height)
            && (640.0..=20000.0).contains(&width)
            && (400.0..=20000.0).contains(&height)
        {
            window.window().set_size(LogicalSize::new(width as f32, height as f32));
        }
        let main = window.global::<Main>();
        if let Some(width) = stored.navigation_pane_width.filter(|w| (80.0..=1200.0).contains(w)) {
            main.set_navigation_width(width as f32);
        }
        if let Some(height) = stored.preview_pane_height.filter(|h| (60.0..=2000.0).contains(h)) {
            main.set_preview_height(height as f32);
        }
        let place = stored
            .window_x
            .zip(stored.window_y)
            .filter(|(x, y)| x.abs() <= 100_000.0 && y.abs() <= 100_000.0 && native::is_on_screen(*x as i32, *y as i32));
        if let Some((x, y)) = place {
            window.window().set_position(PhysicalPosition::new(x as i32, y as i32));
        }
        if stored.window_maximized {
            window.window().set_maximized(true);
        }
        place.is_some()
    }

    /// Keeps size, place and panes of the window for the next time.
    fn remember_window(&self) {
        let Some(component) = self.window() else { return };
        let window = component.window();
        let mut state = self.state.borrow_mut();
        let stored = &mut state.ui;
        if !window.is_minimized() {
            stored.window_maximized = window.is_maximized();
            let (size, scale, place) = (window.size(), f64::from(window.scale_factor()), window.position());
            if !window.is_maximized() && size.width > 0 && size.height > 0 {
                stored.window_width = Some(f64::from(size.width) / scale);
                stored.window_height = Some(f64::from(size.height) / scale);
                stored.window_x = Some(f64::from(place.x));
                stored.window_y = Some(f64::from(place.y));
            }
        }
        let main = component.global::<Main>();
        stored.navigation_pane_width = Some(f64::from(main.get_navigation_width()));
        stored.preview_pane_height = Some(f64::from(main.get_preview_height()));
        stored.columns = self.columns.borrow().capture();
    }

    /// Saves the layout and the view state.
    pub async fn save_preferences(&self) {
        self.remember_window();
        self.timers.view_state.cancel();
        let view = self.view_state();
        let preferences = {
            let state = self.state.borrow();
            UiPreferences {
                preview_pane_visible: state.preview_visible,
                message_actions_visible: state.actions_visible,
                message_window: state.message_placement.clone(),
                unread_only: view.unread_only,
                selected_navigation: view.selected.stored(),
                sort_column: view.sort.column,
                sort_descending: view.sort.descending,
                ..state.ui.clone()
            }
        };
        let saved = self
            .app
            .services
            .configuration
            .update_ui(|current| {
                let message_window = preferences.message_window.clone().or(current.message_window.take());
                *current = UiPreferences { message_window, ..preferences };
            })
            .await;
        if let Err(error) = saved {
            tracing::warn!(%error, "The window layout could not be saved");
        }
    }

    fn set_window_active(&self, active: bool) {
        let acknowledge = {
            let mut state = self.state.borrow_mut();
            state.window_active = active;
            state.acknowledge_on_first_counts = active && !state.counts_loaded;
            active && self.total_new() > 0
        };
        if acknowledge {
            self.acknowledge_soon();
        } else if !active {
            self.timers.acknowledge.cancel();
        }
    }

    fn connect(&self, window: &MainWindow) {
        let main = window.global::<Main>();
        macro_rules! on {
            ($method:ident, |$me:ident $(, $argument:ident)*| $body:expr) => {{
                let me = self.me.clone();
                main.$method(move |$($argument),*| {
                    #[allow(clippy::unused_unit)]
                    match me.upgrade() {
                        Some($me) => $body,
                        None => Default::default(),
                    }
                });
            }};
        }
        on!(on_run, |me, command, shift| me.run(command, shift));
        on!(on_nav_clicked, |me, index| me.select_node(index as usize));
        on!(on_nav_toggle, |me, index| me.toggle_node(index as usize));
        on!(on_nav_key, |me, key| me.navigation_key(&key));
        on!(on_nav_command, |me, index, tabs, command| me.navigation_command(index as usize, tabs, command));
        on!(on_tab_clicked, |me, index| me.select_tab(index as usize));
        on!(on_tab_folder_selected, |me, index| me.select_tab_folder(index as usize));
        on!(on_search_edited, |me, text| me.set_search(&text));
        on!(on_row_clicked, |me, index, control, shift| me.row_clicked(index as usize, control, shift));
        on!(on_row_double_clicked, |me, index| me.row_double_clicked(index as usize));
        on!(on_row_menu, |me, index| {
            me.list.select_for_menu(index as usize);
            me.selection_changed();
        });
        on!(on_list_key, |me, key, control, shift| me.list_key(&key, control, shift));
        on!(on_shortcut, |me, key, control, shift, alt| me.shortcut(&key, control, shift, alt));
        on!(on_sort, |me, column| me.sort_by(column as usize));
        on!(on_resize_column, |me, column, width| {
            me.columns.borrow_mut().resize(column as usize, f64::from(width));
            me.push_columns();
        });
        on!(on_move_column, |me, from, to| {
            me.columns.borrow_mut().move_to(from as usize, to);
            me.push_columns();
        });
        on!(on_toggle_column, |me, choice| {
            me.columns.borrow_mut().toggle(choice as usize);
            me.push_columns();
        });
        on!(on_list_width, |me, width| {
            me.columns.borrow_mut().set_available(f64::from(width));
            me.push_columns();
        });
        on!(on_notice_dismissed, |me| me.show_notice("", "", false));
        on!(on_theme_changed, |me| me.apply_appearance());
    }

    // ----- What the window shows -----

    fn push_all(&self, window: &MainWindow) {
        let main = window.global::<Main>();
        main.set_rows(ModelRc::from(self.list.clone()));
        main.set_can_import(true);
        main.set_about_text(strings::format(&strings::without_access_key(tr("Command_About")), &[product::PRODUCT_NAME]).into());
        main.set_search(self.state.borrow().search.as_str().into());
        self.apply_appearance();
        self.push_columns();
        self.push_commands();
        self.push_status();
    }

    fn apply_appearance(&self) {
        let Some(window) = self.window() else { return };
        let style = self.state.borrow().general.account_color_style;
        self.list.set_appearance(Appearance { style, dark: window.global::<Theme>().get_dark() });
        self.push_navigation();
    }

    fn push_columns(&self) {
        let Some(window) = self.window() else { return };
        let columns = self.columns.borrow();
        let main = window.global::<Main>();
        let view = columns.view(&self.state.borrow().sort);
        // While a column is resized the number stays the same: the items are updated in place so that the drag goes on.
        let current = main.get_columns();
        if current.row_count() == view.len() && !view.is_empty() {
            for (index, column) in view.into_iter().enumerate() {
                if current.row_data(index).as_ref() != Some(&column) {
                    current.set_row_data(index, column);
                }
            }
        } else {
            main.set_columns(ui::model(view));
        }
        main.set_column_choices(ui::model(columns.choices()));
    }

    fn push_navigation(&self) {
        use mailmonitor_core::configuration::MessageListAccountColorStyle as Style;
        let Some(window) = self.window() else { return };
        let main = window.global::<Main>();
        let navigation = self.navigation.borrow();
        let style = self.state.borrow().general.account_color_style;
        let dark = window.global::<Theme>().get_dark();
        fn update<T: Clone + PartialEq + 'static>(current: ModelRc<T>, items: Vec<T>, set: impl FnOnce(ModelRc<T>)) {
            if current.row_count() != items.len() || items.is_empty() {
                return set(ui::model(items));
            }
            for (index, item) in items.into_iter().enumerate() {
                if current.row_data(index).as_ref() != Some(&item) {
                    current.set_row_data(index, item);
                }
            }
        }
        update(main.get_navigation(), if navigation.tabs { vec![] } else { navigation.tree(style, dark) }, |m| {
            main.set_navigation(m)
        });
        update(main.get_tabs(), if navigation.tabs { navigation.tab_items(style, dark) } else { vec![] }, |m| main.set_tabs(m));
        main.set_selected_tab(navigation.selected_tab() as i32);
        main.set_tabs_layout(navigation.tabs);
        let folders = navigation.tab_folders();
        main.set_show_tab_folders(navigation.tabs && !folders.is_empty());
        let selected = folders.iter().position(|(_, s)| *s == navigation.selected).unwrap_or(0);
        update(main.get_tab_folders(), folders.into_iter().map(|(name, _)| name.into()).collect(), |m| main.set_tab_folders(m));
        main.set_selected_tab_folder(selected as i32);
        main.set_account_stripe(matches!(style, Style::Stripe | Style::RowTint));
        main.set_account_edge(style == Style::LeftBorder);
        main.set_has_accounts(!navigation.accounts.is_empty());
    }

    fn push_commands(&self) {
        let Some(window) = self.window() else { return };
        let main = window.global::<Main>();
        let selection = self.list.selection();
        let keys: Vec<MessageKey> = selection.iter().map(|r| r.key().clone()).collect();
        let marks = self.state.borrow().general.delete_mode == DeleteMode::MarkForDeletion;
        let available = |kind: Kind, tip: &str| {
            let a = self.availability_of(kind, &keys);
            Availability { enabled: a.allowed, tip: a.describe(tr(tip)).into() }
        };
        main.set_read(available(Kind::MarkRead, "Tip_MarkRead"));
        main.set_unread(available(Kind::MarkUnread, "Tip_MarkUnread"));
        main.set_flag(available(Kind::Flag, "Tip_Flag"));
        let trash = available(Kind::MoveToTrash, "Tip_MoveToTrash");
        let permanent = self.availability_of(Kind::DeletePermanently, &keys).allowed;
        let tip = if marks { SharedString::from(tr("Tip_MarkForDeletion")) } else { trash.tip.clone() };
        main.set_remove(Availability {
            enabled: !keys.is_empty() && (marks || trash.enabled || permanent),
            tip: format!("{tip}\n{}", tr("Tip_ShiftDeletesPermanently")).into(),
        });
        main.set_permanent_available(permanent);
        main.set_permanent(Availability { enabled: permanent, tip: Default::default() });
        let single = |raw, tip: &str| {
            let reason = match keys.as_slice() {
                [key] => self.single_reason(key, raw),
                _ => Some(tr("Reason_SingleSelection").to_owned()),
            };
            Availability { enabled: reason.is_none(), tip: reason.unwrap_or_else(|| tr(tip).to_owned()).into() }
        };
        main.set_headers(single(false, "Tip_ViewHeaders"));
        main.set_eml(single(true, "Tip_SaveAsEml"));
        main.set_has_single(keys.len() == 1);
        main.set_has_selection(!keys.is_empty());
        main.set_delete_menu_text(menu_text(tr(if marks { "Command_ToggleMarkForDeletion" } else { "Command_MoveToTrash" })));
        main.set_delete_marks(marks);
        main.set_delete_text(menu_text(tr(if marks { "Toolbar_MarkForDeletion" } else { "Toolbar_Trash" })));
        let excludable = self.excludable(&selection);
        main.set_can_exclude_folder(excludable.is_some());
        main.set_exclude_text(
            excludable
                .map(|r| menu_text(&trf("Command_ExcludeNamedFolder", &[&r.folder_name().replace('_', "__")])))
                .unwrap_or_default(),
        );
    }

    fn push_status(&self) {
        if let Some(shell) = self.shell() {
            shell.summary_changed();
        }
        let Some(window) = self.window() else { return };
        let main = window.global::<Main>();
        let paused = self.app.services.sync.is_paused();
        let state = self.state.borrow();
        let navigation = self.navigation.borrow();
        main.set_paused(paused);
        main.set_pause_menu_text(menu_text(tr(if paused { "Command_Resume" } else { "Command_Pause" })));
        main.set_pause_text(menu_text(tr(if paused { "Toolbar_Resume" } else { "Toolbar_Pause" })));
        main.set_unread_only(state.unread_only);
        main.set_preview_visible(state.preview_visible);
        main.set_actions_visible(state.actions_visible);
        main.set_warning(state.warning.as_str().into());
        main.set_status_text(state.status.as_str().into());
        main.set_count_text(state.count_text.as_str().into());
        main.set_cache_text(state.cache_text.as_str().into());
        main.set_show_delete_marked(state.marked > 0 || state.general.delete_mode == DeleteMode::MarkForDeletion);
        main.set_has_marked(state.marked > 0);
        main.set_delete_marked_text(self.delete_marked_text(state.marked));
        main.set_marked_text(if state.marked > 0 {
            count("Status_Marked", state.marked as u64, &[]).into()
        } else {
            Default::default()
        });
        main.set_monitoring_text(
            tr(if navigation.accounts.is_empty() {
                "Status_NoAccounts"
            } else if paused {
                "Status_Paused"
            } else {
                "Status_Running"
            })
            .into(),
        );
        let errors = navigation.accounts.iter().filter(|a| a.is_error()).count();
        main.set_errors_text(if errors > 0 {
            count("Status_AccountErrors", errors as u64, &[]).into()
        } else {
            Default::default()
        });
        let last = navigation.accounts.iter().filter_map(|a| a.last_success).max();
        main.set_last_sync_text(trf("Status_LastSync", &[&display::date_time_or_never(last)]).into());
        let agents = state.agents.clone().unwrap_or_default();
        main.set_agents_text(agents.text.into());
        main.set_agents_tip(agents.tip.into());
        main.set_agents_tone(agents.tone);
        let update = self.app.services.updates.available();
        main.set_update_text(
            update.map(|u| trf("Updates_StatusAvailable", &[&u.version.to_string()]).into()).unwrap_or_default(),
        );
    }

    async fn agents_changed(&self) {
        let status = match self.app.services.configuration.load().await {
            Ok(configuration) => agents_window::connection_status(&configuration.agents, &self.app.services.dots),
            // Shown elsewhere; the last state stays.
            Err(_) => return,
        };
        self.state.borrow_mut().agents = status;
        self.push_status();
    }

    fn delete_marked_text(&self, marked: usize) -> SharedString {
        menu_text(&trf("Command_DeleteMarked", &[&marked.to_string()]))
    }

    pub fn set_status(&self, text: &str) {
        self.state.borrow_mut().status = text.to_owned();
        if let Some(window) = self.window() {
            window.global::<Main>().set_status_text(text.into());
        }
    }

    pub fn tray_summary(&self) -> TraySummary {
        let (state, navigation) = (self.state.borrow(), self.navigation.borrow());
        let accounts: Vec<_> =
            navigation.accounts.iter().map(|a| AccountMailCount { name: a.name(), new: a.new, unread: a.unread }).collect();
        TraySummary {
            mode: state.general.tray_count_mode,
            new: accounts.iter().map(|a| a.new).sum(),
            unread: accounts.iter().map(|a| a.unread).sum(),
            has_accounts: !accounts.is_empty(),
            accounts,
            paused: self.app.services.sync.is_paused(),
            marked: state.marked,
        }
    }

    fn total_new(&self) -> usize {
        self.navigation.borrow().accounts.iter().map(|a| a.new).sum()
    }

    /// A short notice at the edge of the window; it disappears by itself.
    pub fn show_notice(&self, title: &str, text: &str, error: bool) {
        let Some(window) = self.window() else { return };
        let main = window.global::<Main>();
        main.set_notice_title(title.into());
        main.set_notice_text(text.into());
        main.set_notice_error(error);
        self.debounce(&self.timers.notice, NOTICE_TIME, |me| async move {
            if let Some(window) = me.window() {
                window.global::<Main>().set_notice_text(Default::default());
            }
        });
    }

    pub fn close_message_windows(&self) {
        for window in self.message_windows() {
            self.app.windows.close(window.id());
        }
    }

    // ----- Settings -----

    fn apply_general(&self, general: &GeneralSettings) {
        self.state.borrow_mut().general = general.clone();
        {
            let mut navigation = self.navigation.borrow_mut();
            navigation.tabs = general.navigation_layout == NavigationLayout::Tabs;
            navigation.by_account = general.group_all_accounts_by_account;
            navigation.by_folder = general.group_all_accounts_by_folder;
        }
        self.apply_appearance();
        self.apply_folder_view();
        self.request_tab_folders();
        if let Some(preview) = self.preview() {
            preview.apply_settings(general);
        }
        for window in self.message_windows() {
            window.apply_settings(general);
            window.refresh();
        }
        self.push_commands();
        self.push_status();
    }

    async fn change_general(&self, change: impl FnOnce(&mut GeneralSettings)) {
        if let Err(error) = self.app.services.configuration.update_general(change).await {
            tracing::warn!(%error, "The navigation layout could not be saved");
            self.set_status(tr("Status_LayoutSaveFailed"));
        }
    }

    async fn check_secret_store(&self) {
        let status = self.app.services.secrets.status().await;
        let warning = if status.availability == SecretStoreAvailability::Available {
            String::new()
        } else {
            trf("Banner_SecretStoreUnavailable", &[&clean_single_line(&status.backend_name, 100)])
        };
        self.state.borrow_mut().warning = warning;
        self.push_status();
    }

    // ----- View state -----

    fn view_state(&self) -> ViewState {
        let state = self.state.borrow();
        ViewState {
            unread_only: state.unread_only,
            selected: state.pending_folder.clone().unwrap_or_else(|| self.navigation.borrow().selected.clone()),
            sort: state.sort.clone(),
        }
    }

    fn save_view_state_soon(&self) {
        let state = self.view_state();
        {
            let current = self.state.borrow();
            if !current.initialized || current.closed || current.pending_folder.is_some() {
                return;
            }
            if current.saved.as_ref() == Some(&state) {
                return self.timers.view_state.cancel();
            }
        }
        self.debounce(&self.timers.view_state, VIEW_STATE_DELAY, move |me| async move {
            let view = state.clone();
            let saved = me
                .app
                .services
                .configuration
                .update_ui(move |ui| {
                    ui.unread_only = view.unread_only;
                    ui.selected_navigation = view.selected.stored();
                    ui.sort_column = view.sort.column;
                    ui.sort_descending = view.sort.descending;
                })
                .await;
            match saved {
                Ok(_) => me.state.borrow_mut().saved = Some(state),
                Err(error) => tracing::warn!(%error, "The view state could not be saved"),
            }
        });
    }

    fn restore_navigation(&self, stored: &UiPreferences) {
        let Some(id) = stored.selected_navigation.as_ref().and_then(|s| s.account_id) else { return };
        let folder = stored.selected_navigation.as_ref().and_then(|s| s.folder_id.clone()).filter(|f| !f.is_empty());
        let has_tree = {
            let mut navigation = self.navigation.borrow_mut();
            let Some(account) = navigation.account(id) else { return };
            let has_tree = !account.is_flat();
            navigation.selected = Selected::Account(id);
            has_tree
        };
        let Some(folder) = folder.filter(|_| has_tree) else { return };
        let wanted = Selected::Folder(id, folder);
        self.state.borrow_mut().pending_folder = Some(wanted.clone());
        self.start(|me| async move {
            if let Some(account) = me.navigation.borrow_mut().account_mut(id) {
                account.expanded = true;
            }
            me.load_tree_folders(id).await;
            // The user may have chosen another node meanwhile.
            if me.state.borrow_mut().pending_folder.take().as_ref() != Some(&wanted) {
                return;
            }
            let exists = me.navigation.borrow().nodes().contains(&Node::Select(wanted.clone()));
            if exists && me.navigation.borrow().selected == Selected::Account(id) {
                me.select(wanted);
            } else {
                me.save_view_state_soon();
            }
        });
    }

    // ----- Navigation -----

    fn select(&self, selected: Selected) {
        if self.navigation.borrow().selected == selected {
            return;
        }
        self.navigation.borrow_mut().selected = selected;
        self.state.borrow_mut().pending_folder = None;
        self.request_tab_folders();
        self.apply_folder_view();
        self.push_navigation();
        self.reload_now();
        self.save_view_state_soon();
    }

    fn node(&self, index: usize) -> Option<Selected> {
        match self.navigation.borrow().nodes().into_iter().nth(index)? {
            Node::Select(selected) => Some(selected),
            Node::Placeholder => None,
        }
    }

    fn select_node(&self, index: usize) {
        if let Some(selected) = self.node(index) {
            self.select(selected);
        }
    }

    fn toggle_node(&self, index: usize) {
        if let Some(Selected::Account(id)) = self.node(index) {
            let expanded = self.navigation.borrow().account(id).is_some_and(|a| a.expanded);
            self.expand(id, !expanded);
        }
    }

    fn expand(&self, id: AccountId, expanded: bool) {
        let load = {
            let mut navigation = self.navigation.borrow_mut();
            let Some(account) = navigation.account_mut(id).filter(|a| !a.is_flat()) else { return };
            account.expanded = expanded;
            expanded && matches!(account.folders, Folders::NotLoaded | Folders::Failed)
        };
        self.push_navigation();
        if load {
            self.start(move |me| async move { me.load_tree_folders(id).await });
        }
    }

    fn navigation_key(&self, key: &str) -> bool {
        use slint::platform::Key;
        let (nodes, selected) = {
            let navigation = self.navigation.borrow();
            (navigation.nodes(), navigation.selected.clone())
        };
        let Some(current) = nodes.iter().position(|n| *n == Node::Select(selected.clone())) else { return false };
        let is = |k: Key| key == SharedString::from(k).as_str();
        let selectable =
            |mut range: &mut dyn Iterator<Item = usize>| Iterator::find(&mut range, |i| matches!(nodes[*i], Node::Select(_)));
        let target = if is(Key::UpArrow) {
            selectable(&mut (0..current).rev())
        } else if is(Key::DownArrow) {
            selectable(&mut (current + 1..nodes.len()))
        } else if is(Key::Home) {
            Some(0)
        } else if is(Key::End) {
            selectable(&mut (0..nodes.len()).rev())
        } else if is(Key::RightArrow) || is(Key::LeftArrow) {
            match selected {
                Selected::Account(id) => self.expand(id, is(Key::RightArrow)),
                Selected::Folder(id, _) if is(Key::LeftArrow) => self.select(Selected::Account(id)),
                _ => {}
            }
            return true;
        } else {
            return false;
        };
        if let Some(target) = target {
            self.select_node(target);
        }
        true
    }

    fn select_tab(&self, index: usize) {
        let selected = match index.checked_sub(1) {
            None => Selected::All,
            Some(i) => match self.navigation.borrow().accounts.get(i) {
                Some(account) => Selected::Account(account.id()),
                None => return,
            },
        };
        // The tab of the selected folder's account keeps the folder.
        let keeps = matches!(&self.navigation.borrow().selected, Selected::Folder(id, _) if selected == Selected::Account(*id));
        if !keeps {
            self.select(selected);
        }
    }

    fn move_tab(&self, step: isize) {
        let (current, count) = {
            let navigation = self.navigation.borrow();
            (navigation.selected_tab() as isize, navigation.accounts.len() as isize + 1)
        };
        self.select_tab((current + step).rem_euclid(count) as usize);
    }

    fn select_tab_folder(&self, index: usize) {
        let selected = self.navigation.borrow().tab_folders().into_iter().nth(index);
        if let Some((_, selected)) = selected {
            self.select(selected);
        }
    }

    /// The folder box beside the tabs needs the folders without the user opening the account in the tree.
    fn request_tab_folders(&self) {
        let account = {
            let navigation = self.navigation.borrow();
            navigation.selected_account().filter(|a| navigation.tabs && !a.is_flat() && !a.expanded).map(|a| a.id())
        };
        if let Some(id) = account {
            self.expand(id, true);
        }
    }

    fn navigation_command(&self, index: usize, tabs: bool, command: NavCommand) {
        let target = if tabs {
            match index.checked_sub(1) {
                None => Some(Selected::All),
                Some(i) => self.navigation.borrow().accounts.get(i).map(|a| Selected::Account(a.id())),
            }
        } else {
            self.node(index)
        };
        let Some(target) = target else { return };
        if command == NavCommand::Check {
            return self.start(move |me| async move { me.refresh(target.account()).await });
        }
        let id = match target {
            Selected::All => {
                let (by_account, by_folder) = {
                    let navigation = self.navigation.borrow();
                    (
                        navigation.by_account ^ (command == NavCommand::ByAccount),
                        navigation.by_folder ^ (command == NavCommand::ByFolder),
                    )
                };
                {
                    let mut navigation = self.navigation.borrow_mut();
                    navigation.by_account = by_account;
                    navigation.by_folder = by_folder;
                }
                self.apply_folder_view();
                self.push_navigation();
                return self.start(move |me| async move {
                    me.change_general(|g| {
                        g.group_all_accounts_by_account = by_account;
                        g.group_all_accounts_by_folder = by_folder;
                    })
                    .await;
                });
            }
            Selected::Folder(id, scope) => {
                let folder = self.navigation.borrow().account(id).and_then(|a| match &a.folders {
                    Folders::Loaded(folders) => folders.iter().find(|f| f.scope == scope).map(|f| (f.id.clone(), f.name.clone())),
                    _ => None,
                });
                if let Some((folder, name)) = folder.filter(|_| command == NavCommand::Exclude) {
                    self.start(move |me| async move { me.exclude_folder(id, folder, name).await });
                }
                return;
            }
            Selected::Account(id) => id,
        };
        if command == NavCommand::Settings {
            return self.start(move |me| async move { accounts_window::show(&me.app, Some(id)).await });
        }
        let change = move |view: &mut AccountViewSettings| match command {
            NavCommand::Tree => view.folder_display = FolderDisplayMode::FolderTree,
            NavCommand::Flat => view.folder_display = FolderDisplayMode::Flat,
            NavCommand::ByFolder => view.group_by_folder = !view.group_by_folder,
            NavCommand::FilterAll => view.read_filter = ReadStateFilter::All,
            NavCommand::FilterUnread => view.read_filter = ReadStateFilter::UnreadOnly,
            NavCommand::FilterRead => view.read_filter = ReadStateFilter::ReadOnly,
            NavCommand::Flagged => view.flagged_only = !view.flagged_only,
            _ => {}
        };
        self.start(move |me| async move {
            let Some(mut settings) = me.settings(id) else { return };
            change(&mut settings.view);
            if me.update_account(settings).await {
                me.reload_now();
            }
        });
    }

    fn settings(&self, id: AccountId) -> Option<AccountSettings> {
        self.navigation.borrow().settings(id).cloned()
    }

    async fn update_account(&self, settings: AccountSettings) -> bool {
        let id = settings.id;
        match self.app.services.accounts.update(settings, &CancellationToken::new()).await {
            Ok(updated) => {
                let accounts = self
                    .navigation
                    .borrow()
                    .accounts
                    .iter()
                    .map(|a| if a.id() == id { updated.clone() } else { a.settings.clone() })
                    .collect();
                self.take_accounts(accounts);
                true
            }
            Err(error) => {
                tracing::error!(account = %id, %error, "The view of an account could not be changed");
                self.set_status(tr("Accounts_Error"));
                false
            }
        }
    }

    fn take_accounts(&self, accounts: Vec<AccountSettings>) {
        let reload = self.navigation.borrow_mut().set_accounts(accounts);
        for id in reload {
            self.start(move |me| async move { me.load_tree_folders(id).await });
        }
        self.apply_folder_view();
        self.push_navigation();
        self.push_commands();
        self.push_status();
    }

    /// Grouping and the folder column follow the selected node.
    fn apply_folder_view(&self) {
        let (grouping, folder_column, labels) = {
            let navigation = self.navigation.borrow();
            let account = match &navigation.selected {
                Selected::Account(id) => navigation.account(*id),
                _ => None,
            };
            let all = navigation.selected == Selected::All;
            let grouping = Grouping {
                account: all && navigation.by_account,
                folder: if all { navigation.by_folder } else { account.is_some_and(|a| a.grouped_by_folder()) },
                several_accounts: all,
            };
            let column = !grouping.folder && account.is_some_and(|a| a.is_flat() || (navigation.tabs && a.mixes_folders()));
            let labels: Vec<AccountId> = if all && grouping.folder {
                navigation.accounts.iter().filter(|a| a.has_folder_options() && a.settings.is_enabled).map(|a| a.id()).collect()
            } else {
                account.filter(|_| column || grouping.folder).map(|a| a.id()).into_iter().collect()
            };
            (grouping, column, labels)
        };
        self.list.set_grouping(grouping);
        self.columns.borrow_mut().force_folder(folder_column);
        self.push_columns();
        if !self.state.borrow().initialized {
            return;
        }
        for id in labels {
            if self.state.borrow().folder_labels.contains_key(&id) {
                continue;
            }
            self.start(move |me| async move {
                if me.load_folders(id).await.is_some() {
                    me.reload_soon();
                }
            });
        }
    }

    /// Folder list of an account from its server; also keeps the localized names and which folders are outside Junk.
    async fn load_folders(&self, id: AccountId) -> Option<Vec<MailFolder>> {
        let settings = self.settings(id)?;
        let result = match self.app.services.providers.acquire_provider(&settings) {
            Ok(lease) => lease.provider().get_folders(&CancellationToken::new()).await,
            Err(error) => Err(error),
        };
        match result {
            Ok(folders) => {
                let mut state = self.state.borrow_mut();
                state.outside_junk.insert(id, monitored::find_folders_outside_junk(&folders));
                let labels =
                    folders.iter().take(monitored::MAX_FOLDERS * 5).map(|f| (f.id.clone(), folder_label(f).into())).collect();
                state.folder_labels.insert(id, labels);
                Some(folders)
            }
            Err(error) => {
                tracing::warn!(account = %id, category = ?error.category, "The folders of an account could not be loaded");
                None
            }
        }
    }

    async fn load_tree_folders(&self, id: AccountId) {
        if let Some(account) = self.navigation.borrow_mut().account_mut(id) {
            account.folders = Folders::Loading;
        }
        self.push_navigation();
        let folders = self.load_folders(id).await;
        {
            let mut navigation = self.navigation.borrow_mut();
            if let Some(account) = navigation.account_mut(id) {
                match folders {
                    Some(folders) => account.set_folders(&folders),
                    None => account.folders = Folders::Failed,
                }
            }
        }
        self.push_navigation();
    }

    async fn exclude_folder(&self, id: AccountId, folder: String, name: String) {
        let Some(settings) = self.settings(id) else { return };
        // Folders chosen one by one are excluded without their subfolders.
        let message =
            if monitored::uses_all_folders(&settings) { "ExcludeFolder_Message" } else { "ExcludeFolder_MessageSingle" };
        if !self.app.dialogs.confirm(tr("ExcludeFolder_Title"), &trf(message, &[&name]), tr("ExcludeFolder_Confirm"), false).await
        {
            return;
        }
        let Some(changed) = self.settings(id).and_then(|s| monitored::exclude(&s, &folder)) else { return };
        if !self.update_account(changed).await {
            return;
        }
        // The next check removes the messages of the folder from the list.
        if let Err(error) = self.app.services.sync.reload_accounts(&CancellationToken::new()).await {
            tracing::error!(account = %id, %error, "The monitoring could not take over the changed folders");
            return self.set_status(tr("Accounts_Error"));
        }
        self.refresh(Some(id)).await;
    }

    // ----- Loading -----

    async fn accounts_changed(&self) {
        // A reload that still waits has not read the list yet and will see this change too.
        if self.accounts_queued.replace(true) {
            return;
        }
        match self.reload_accounts().await {
            Ok(()) => self.reload().await,
            Err(error) => {
                tracing::error!(%error, "The accounts could not be loaded");
                self.set_status(tr("Status_LoadFailed"));
            }
        }
    }

    async fn reload_accounts(&self) -> Result<(), mailmonitor_application::ApplicationError> {
        let _gate = self.accounts_gate.lock().await;
        self.accounts_queued.set(false);
        let accounts = self.app.services.accounts.get_accounts().await?;
        // An account may have been changed or removed: its messages may no longer be handed over.
        self.app.services.agents.refresh();
        let mut statuses = vec![];
        for account in &accounts {
            if self.navigation.borrow().account(account.id).is_none()
                && let Some(status) = self.cache().get_status(account.id).await?
            {
                statuses.push(status);
            }
        }
        let gone: Vec<AccountId> = {
            let navigation = self.navigation.borrow();
            navigation
                .accounts
                .iter()
                .filter(|a| accounts.iter().find(|n| n.id == a.id()).is_none_or(|n| is_different_mailbox(&a.settings, n)))
                .map(|a| a.id())
                .collect()
        };
        for id in &gone {
            let mut state = self.state.borrow_mut();
            state.folder_labels.remove(id);
            state.outside_junk.remove(id);
        }
        self.take_accounts(accounts);
        for status in statuses {
            if let Some(account) = self.navigation.borrow_mut().account_mut(status.account_id) {
                account.apply_status(&status);
            }
        }
        self.push_navigation();
        self.push_status();
        let closing: Vec<u64> =
            self.windows.borrow().iter().filter(|w| gone.contains(&w.row.account_id())).map(|w| w.view.id()).collect();
        for id in closing {
            self.app.windows.close(id);
        }
        if let Some(shell) = self.shell() {
            gone.into_iter().for_each(|id| shell.account_removed(id));
        }
        self.message_windows().iter().for_each(|w| w.refresh());
        Ok(())
    }

    fn queries(&self) -> Vec<MessageQuery> {
        let state = self.state.borrow();
        let (field, descending) = match sort_field(state.sort.column.as_deref()) {
            Some(field) => (field, state.sort.descending),
            // The list sorts the newest messages by the other columns.
            None => (MessageSortField::ReceivedUtc, true),
        };
        self.navigation.borrow().queries(&state.search, state.unread_only, field, descending)
    }

    fn reload_soon(&self) {
        self.debounce(&self.timers.reload, RELOAD_DELAY, |me| async move { me.reload().await });
    }

    fn reload_now(&self) {
        if self.state.borrow().initialized {
            self.start(|me| async move { me.reload().await });
        }
    }

    /// Loads messages and counters. A newer load replaces an older one that has not finished.
    async fn reload(&self) {
        self.timers.reload.cancel();
        self.timers.search.cancel();
        let load = self.load.get() + 1;
        self.load.set(load);
        let (cache, queries) = (self.cache(), self.queries());
        let accounts: Vec<AccountId> = self.navigation.borrow().accounts.iter().map(|a| a.id()).collect();
        let result = async {
            let messages = load_messages(&*cache, &queries).await?;
            Ok::<_, mailmonitor_core::storage::StorageError>((messages, load_counts(&*cache, &accounts).await?))
        }
        .await;
        let statistics = cache.statistics().await;
        if load != self.load.get() || self.state.borrow().closed {
            return;
        }
        let ((messages, total), counts) = match result {
            Ok(loaded) => loaded,
            Err(error) => {
                tracing::error!(%error, "The message list could not be loaded");
                return self.set_status(tr("Status_LoadFailed"));
            }
        };
        let listed = messages.len();
        let rows = self.rows(messages);
        let changed = self.list.replace(rows);
        let hidden = self.list.hidden_count();
        let (listed, total) = (listed - hidden, total.saturating_sub(hidden));
        self.update_message_windows();
        {
            let mut state = self.state.borrow_mut();
            state.count_text = if listed < total {
                trf("Status_MessagesShown", &[&listed.to_string(), &total.to_string()])
            } else {
                count("Status_Messages", total as u64, &[])
            };
            match statistics {
                Ok(s) => state.cache_text = trf("Status_Cache", &[&display::size(Some(s.database_size_bytes), false)]),
                Err(error) => tracing::warn!(%error, "The cache statistics could not be read"),
            }
        }
        self.apply_counts(counts);
        if changed {
            self.selection_changed();
        } else {
            self.push_commands();
        }
    }

    fn rows(&self, messages: Vec<CachedMessage>) -> Vec<MessageRow> {
        let (navigation, state) = (self.navigation.borrow(), self.state.borrow());
        let looks: HashMap<AccountId, AccountLook> = navigation
            .accounts
            .iter()
            .map(|a| (a.id(), AccountLook { name: a.name().into(), color: navigation.color(a.id()) }))
            .collect();
        let unknown = AccountLook { name: tr("Common_UnknownAccount").into(), color: None };
        messages
            .into_iter()
            .map(|message| {
                let id = message.summary.key.account_id;
                let label = message.summary.folder_ids.first().and_then(|f| state.folder_labels.get(&id)?.get(f)).cloned();
                MessageRow::new(message, looks.get(&id).unwrap_or(&unknown).clone(), label)
            })
            .collect()
    }

    fn apply_counts(&self, counts: Counts) {
        {
            let mut navigation = self.navigation.borrow_mut();
            for (id, unread, new) in counts.accounts {
                if let Some(account) = navigation.account_mut(id) {
                    (account.unread, account.new) = (unread, new);
                }
            }
        }
        let new = self.total_new();
        let acknowledge = {
            let mut state = self.state.borrow_mut();
            // Those being deleted are done for the user.
            state.marked = counts.marked.iter().filter(|k| !self.list.is_hidden(k)).count();
            state.counts_loaded = true;
            std::mem::take(&mut state.acknowledge_on_first_counts) && state.window_active && new > 0
        };
        if acknowledge {
            self.acknowledge_soon();
        }
        self.push_navigation();
        self.push_status();
    }

    fn counts_soon(&self) {
        self.debounce(&self.timers.counts, COUNTS_DELAY, |me| async move {
            let accounts: Vec<AccountId> = me.navigation.borrow().accounts.iter().map(|a| a.id()).collect();
            match load_counts(&*me.cache(), &accounts).await {
                Ok(counts) => me.apply_counts(counts),
                Err(error) => tracing::error!(%error, "The counters could not be loaded"),
            }
        });
    }

    fn set_search(&self, text: &str) {
        self.state.borrow_mut().search = text.to_owned();
        self.debounce(&self.timers.search, SEARCH_DELAY, |me| async move { me.reload().await });
    }

    fn clear_search(&self) {
        self.state.borrow_mut().search.clear();
        if let Some(window) = self.window() {
            window.global::<Main>().set_search(Default::default());
        }
    }

    fn sort_by(&self, column: usize) {
        let Some(id) = self.columns.borrow().id(column) else { return };
        let before = self.queries();
        {
            let mut state = self.state.borrow_mut();
            let same = state.sort.column.as_deref() == Some(id);
            state.sort = Sort { column: Some(id.to_owned()), descending: same && !state.sort.descending };
        }
        self.list.set_sort(self.state.borrow().sort.clone());
        self.push_columns();
        if self.queries() != before {
            self.reload_now();
        }
        self.save_view_state_soon();
    }

    // ----- List -----

    fn selection_changed(&self) {
        self.push_commands();
        if self.state.borrow().preview_visible {
            self.debounce(&self.timers.preview, PREVIEW_DELAY, |me| async move { me.show_preview() });
        }
        self.mark_read_soon();
    }

    fn show_preview(&self) {
        let Some(preview) = self.preview() else { return };
        if !self.state.borrow().preview_visible {
            return preview.clear(None);
        }
        match self.list.selection().as_slice() {
            [row] => match self.settings(row.account_id()) {
                Some(account) => preview.show(&row.message, &account),
                None => preview.clear(None),
            },
            [] => preview.clear(None),
            _ => preview.clear(Some(tr("Preview_MultipleSelected"))),
        }
    }

    fn row_clicked(&self, line: usize, control: bool, shift: bool) {
        if self.list.toggle_group(line) {
            return;
        }
        self.list.click(line, control, shift);
        self.selection_changed();
        if let Some(window) = self.window() {
            window.invoke_focus_list();
        }
        if let Some(row) = self.list.at(line) {
            self.activate(row, if control || shift { Activation::ModifiedClick } else { Activation::Click });
        }
    }

    fn row_double_clicked(&self, line: usize) {
        if let Some(row) = self.list.at(line) {
            self.activate(row, Activation::DoubleClick);
        }
    }

    fn activate(&self, row: MessageRow, activation: Activation) -> bool {
        if activation == Activation::ModifiedClick || self.list.selection().len() > 1 {
            return false;
        }
        let mode = self.state.borrow().general.message_open_mode;
        match mode {
            MessageOpenMode::DoubleClickOpensWindow if matches!(activation, Activation::DoubleClick | Activation::Keyboard) => {
                self.open_message(row, false, true)
            }
            MessageOpenMode::SingleClickOpensWindow => self.open_message(row, true, activation != Activation::Click),
            _ => false,
        }
    }

    fn list_key(&self, key: &str, control: bool, shift: bool) -> bool {
        use slint::platform::Key;
        let is = |k: Key| key == SharedString::from(k).as_str();
        let page = 10;
        let step = if is(Key::UpArrow) {
            Step::By(-1)
        } else if is(Key::DownArrow) {
            Step::By(1)
        } else if is(Key::PageUp) {
            Step::By(-page)
        } else if is(Key::PageDown) {
            Step::By(page)
        } else if is(Key::Home) {
            Step::First
        } else if is(Key::End) {
            Step::Last
        } else {
            if control && !shift && key.eq_ignore_ascii_case("a") {
                self.list.select_all();
                self.selection_changed();
            } else if is(Key::Delete) && !control {
                self.start(move |me| async move { me.delete_selection(me.list.selection(), shift).await });
            } else if is(Key::Insert) && !control && !shift {
                self.run(Command::ToggleFlag, false);
            } else if is(Key::Return) && !control && !shift {
                if let [row] = self.list.selection().as_slice() {
                    self.activate(row.clone(), Activation::Keyboard);
                }
            } else {
                return false;
            }
            return true;
        };
        if let (Some(line), Some(window)) = (self.list.step(step, shift), self.window()) {
            window.invoke_show_row(line as i32);
        }
        self.selection_changed();
        true
    }

    fn shortcut(&self, key: &str, control: bool, shift: bool, alt: bool) -> bool {
        use slint::platform::Key;
        if alt {
            return false;
        }
        let is = |k: Key| key == SharedString::from(k).as_str();
        // The Tab key with Shift arrives as its own key.
        if control && (is(Key::Tab) || is(Key::Backtab)) && self.navigation.borrow().tabs {
            self.move_tab(if shift || is(Key::Backtab) { -1 } else { 1 });
            return true;
        }
        let command = match (key.to_lowercase().as_str(), control, shift) {
            _ if is(Key::F5) => {
                if control || shift {
                    Command::RefreshAll
                } else {
                    Command::RefreshSelected
                }
            }
            _ if is(Key::F8) && !control && !shift => Command::TogglePreview,
            ("p", true, false) => Command::TogglePause,
            ("q", true, false) => Command::MarkRead,
            ("u", true, false) => Command::MarkUnread,
            ("g", true, true) => Command::ToggleFlag,
            ("h", true, false) => Command::Headers,
            ("s", true, false) => Command::SaveEml,
            ("c", true, true) => Command::CopySender,
            ("t", true, true) => Command::CopySubject,
            ("u", true, true) => Command::UnreadOnly,
            (",", true, false) => Command::Settings,
            ("n", true, false) => Command::AddAccount,
            ("m", true, false) => Command::OpenMailClient,
            ("r", true, false) => Command::Rules,
            ("f", true, false) => {
                if let Some(window) = self.window() {
                    window.invoke_focus_search();
                }
                return true;
            }
            _ => return false,
        };
        self.run(command, false);
        true
    }

    // ----- Commands -----

    pub fn run(&self, command: Command, shift: bool) {
        self.start(move |me| async move { me.execute_command(command, shift).await });
    }

    async fn execute_command(&self, command: Command, shift: bool) {
        let app = &self.app;
        let selection = self.list.selection();
        let keys: Vec<MessageKey> = selection.iter().map(|r| r.key().clone()).collect();
        let allowed = |kind| self.availability_of(kind, &keys).allowed;
        let single = |raw| match selection.as_slice() {
            [row] if self.single_reason(row.key(), raw).is_none() => Some(row.clone()),
            _ => None,
        };
        match command {
            Command::AddAccount => {
                if account_wizard::add_account(app).await.is_some() {
                    self.set_status(tr("Accounts_Added"));
                }
            }
            Command::AddDemo => {
                if let Err(error) = demo::seed_accounts(&app.services.accounts).await {
                    tracing::error!(%error, "The demo accounts could not be created");
                    self.set_status(tr("Accounts_Error"));
                }
            }
            Command::ImportPopman => self.import(ImportSourceKind::PopMan).await,
            Command::ImportThunderbird => self.import(ImportSourceKind::Thunderbird).await,
            Command::ExportSettings => settings_transfer::export(app).await,
            Command::ImportSettings => {
                if settings_transfer::import(app).await {
                    accounts_window::show(app, None).await;
                }
                self.agents_changed().await;
            }
            Command::Accounts => accounts_window::show(app, None).await,
            Command::OpenMailClient => self.open_mail_client().await,
            Command::Settings => settings_window::show(app).await,
            Command::Diagnostics => diagnostics::show(app).await,
            Command::About => about::show(app).await,
            Command::Rules => rules_window::show(app, None).await,
            Command::Agents => {
                agents_window::show(app).await;
                self.agents_changed().await;
            }
            Command::ApplyRules => self.apply_rules(keys).await,
            Command::CreateRule => {
                if let [row] = selection.as_slice() {
                    self.new_rule(row).await;
                }
            }
            Command::Exit => {
                if let Some(shell) = self.shell() {
                    shell.exit();
                }
            }
            Command::OpenWindow => {
                if let [row] = selection.as_slice() {
                    let follows = self.state.borrow().general.message_open_mode == MessageOpenMode::SingleClickOpensWindow;
                    self.open_message(row.clone(), follows, true);
                }
            }
            Command::MarkRead if allowed(Kind::MarkRead) => self.operate(Kind::MarkRead, keys).await,
            Command::MarkUnread if allowed(Kind::MarkUnread) => self.operate(Kind::MarkUnread, keys).await,
            Command::ToggleFlag if allowed(Kind::Flag) => {
                let flagged = selection.iter().all(|r| r.message.summary.is_flagged == Some(true));
                self.operate(if flagged { Kind::Unflag } else { Kind::Flag }, keys).await;
            }
            Command::MarkRead | Command::MarkUnread | Command::ToggleFlag => {}
            Command::Delete => self.delete_selection(selection, shift).await,
            Command::DeletePermanently => self.delete_permanently(keys, false).await,
            Command::DeleteMarked => self.delete_marked().await,
            Command::UnmarkAll => self.unmark_all().await,
            Command::Headers => {
                if let Some(row) = single(false) {
                    self.headers(row).await;
                }
            }
            Command::SaveEml => {
                if let Some(row) = single(true) {
                    self.save_eml(row).await;
                }
            }
            Command::CopySender => self.copy(selection.iter().map(MessageRow::sender_address), "Status_CopiedSender"),
            Command::CopySubject => self.copy(selection.iter().map(MessageRow::subject), "Status_CopiedSubject"),
            Command::TogglePreview => {
                {
                    let mut state = self.state.borrow_mut();
                    state.preview_visible = !state.preview_visible;
                }
                self.push_status();
                self.show_preview();
                self.mark_read_soon();
            }
            Command::MessageActions => {
                {
                    let mut state = self.state.borrow_mut();
                    state.actions_visible = !state.actions_visible;
                }
                self.push_status();
            }
            Command::UnreadOnly => {
                let unread = !self.state.borrow().unread_only;
                self.set_unread_only(unread);
                self.reload().await;
            }
            Command::AccountTabs => {
                let tabs = !self.navigation.borrow().tabs;
                self.navigation.borrow_mut().tabs = tabs;
                self.push_navigation();
                self.request_tab_folders();
                self.apply_folder_view();
                self.change_general(|g| {
                    g.navigation_layout = if tabs { NavigationLayout::Tabs } else { NavigationLayout::SidePanel }
                })
                .await;
            }
            Command::RefreshSelected => {
                let account = self.navigation.borrow().selected.account().or_else(|| selection.first().map(|r| r.account_id()));
                self.refresh(account).await;
            }
            Command::RefreshAll => self.refresh(None).await,
            Command::TogglePause => {
                if !self.navigation.borrow().accounts.is_empty() {
                    let sync = &app.services.sync;
                    if sync.is_paused() {
                        sync.resume()
                    } else {
                        sync.pause()
                    }
                    self.push_status();
                }
            }
            Command::CheckUpdates => self.check_updates().await,
            Command::ShowUpdate => {
                if let Some(update) = app.services.updates.available() {
                    self.show_update(update).await;
                }
            }
            Command::ExcludeFolder => {
                if let Some(row) = self.excludable(&selection)
                    && let Some(folder) = row.folder_id()
                {
                    self.exclude_folder(row.account_id(), folder.to_owned(), row.folder_name().to_owned()).await;
                }
            }
            Command::ClearSearch => {
                self.clear_search();
                self.reload().await;
            }
            Command::DismissWarning => {
                self.state.borrow_mut().warning.clear();
                self.push_status();
            }
        }
    }

    fn set_unread_only(&self, unread: bool) {
        self.state.borrow_mut().unread_only = unread;
        self.push_status();
        self.save_view_state_soon();
    }

    async fn new_rule(&self, row: &MessageRow) {
        let summary = &row.message.summary;
        let sender = summary.from.as_ref().map(|f| f.address.clone());
        rules_window::show(&self.app, Some(RuleSeed { account_id: row.account_id(), sender, subject: summary.subject.clone() }))
            .await;
    }

    async fn import(&self, source: ImportSourceKind) {
        if import_window::show(&self.app, source).await {
            accounts_window::show(&self.app, None).await;
        }
    }

    async fn check_updates(&self) {
        self.set_status(tr("Updates_Checking"));
        let result = self.app.services.updates.check().await;
        self.set_status("");
        let status = match result {
            Ok(result) => match result.update {
                Some(update) => return self.show_update(update).await,
                None => result.status,
            },
            Err(error) => {
                tracing::warn!(%error, "Checking for updates failed");
                UpdateCheckStatus::ServerError
            }
        };
        let text = match status {
            UpdateCheckStatus::UpToDate => "Updates_UpToDate",
            UpdateCheckStatus::NetworkError => "Updates_NetworkError",
            UpdateCheckStatus::NotSupported => "Updates_NotSupported",
            _ => "Updates_ServerError",
        };
        self.app.dialogs.message(tr("Updates_Title"), &trf(text, &[product::PRODUCT_NAME, product::version()])).await;
    }

    async fn open_mail_client(&self) {
        let chosen = self.state.borrow().general.mail_client_path.clone().filter(|p| !p.trim().is_empty());
        if self.app.services.launcher.open_mail_client(chosen.as_deref().map(std::path::Path::new)) {
            return;
        }
        // The command is also in the tray menu; the message needs a visible owner.
        self.show(false);
        let text = match &chosen {
            Some(program) => trf("MailClient_StartFailed", &[program]),
            None => tr("MailClient_NoDefault").to_owned(),
        };
        self.app.dialogs.message(tr("MailClient_Title"), &text).await;
    }

    async fn show_update(&self, update: AvailableUpdate) {
        let mut message = trf("Updates_Available", &[product::PRODUCT_NAME, &update.version.to_string(), product::version()]);
        if !update.notes.is_empty() {
            message += &format!("\n\n{}", update.notes);
        }
        if self.app.dialogs.confirm(tr("Updates_Title"), &message, tr("Updates_OpenPage"), false).await
            && !self.app.services.launcher.open_url(&update.page)
        {
            self.app.dialogs.message(tr("Updates_Title"), &trf("Updates_OpenFailed", &[update.page.as_str()])).await;
        }
    }

    async fn refresh(&self, account: Option<AccountId>) {
        if self.navigation.borrow().accounts.is_empty() {
            return;
        }
        self.set_status(tr("Status_Refreshing"));
        match self.app.services.sync.refresh(account, &CancellationToken::new()).await {
            Ok(()) => self.set_status(tr("Status_RefreshDone")),
            Err(error) => {
                tracing::error!(%error, "Checking for mail failed");
                self.set_status(tr("Status_RefreshFailed"));
            }
        }
        self.reload_soon();
    }

    fn copy(&self, values: impl Iterator<Item = String>, done: &str) {
        let mut lines: Vec<String> = vec![];
        for value in values {
            if !value.is_empty() && !lines.contains(&value) {
                lines.push(value);
            }
        }
        if lines.is_empty() {
            return;
        }
        match self.app.dialogs.copy_text(&lines.join("\r\n")) {
            Ok(()) => self.set_status(tr(done)),
            Err(error) => {
                tracing::warn!(error, "The clipboard is not available");
                self.set_status(tr("Status_ClipboardFailed"));
            }
        }
    }

    // ----- Operations -----

    fn capabilities(&self, account: &AccountSettings) -> ProviderCapabilities {
        match self.app.services.providers.acquire_provider(account) {
            Ok(lease) => lease.provider().capabilities(),
            Err(error) => {
                tracing::warn!(account = %account.id, category = ?error.category, "No provider for the account");
                ProviderCapabilities::NONE
            }
        }
    }

    fn availability_of(&self, kind: Kind, keys: &[MessageKey]) -> OperationAvailability {
        let navigation = self.navigation.borrow();
        planner::evaluate(keys, kind, &|id| navigation.settings(id).map(|a| (a, self.capabilities(a))))
    }

    fn describe_accounts(&self, keys: &[MessageKey]) -> String {
        let navigation = self.navigation.borrow();
        planner::describe_accounts(keys, &|id| navigation.settings(id).map(|a| (a, ProviderCapabilities::NONE)))
    }

    fn single_reason(&self, key: &MessageKey, raw: bool) -> Option<String> {
        let Some(account) = self.settings(key.account_id) else { return Some(tr("Reason_AccountMissing").into()) };
        (raw && !self.capabilities(&account).has(ProviderCapabilities::RAW_MIME))
            .then(|| trf("Reason_CapabilityMissing", &[&clean_single_line(&account.display_name, 100)]))
    }

    /// The first selected message when all are in one folder that can be excluded from monitoring.
    fn excludable(&self, selection: &[MessageRow]) -> Option<MessageRow> {
        let first = selection.first()?;
        let settings = self.settings(first.account_id())?;
        (monitored::can_exclude(&settings, first.folder_id())
            && selection.iter().all(|r| r.account_id() == first.account_id() && r.folder_id() == first.folder_id()))
        .then(|| first.clone())
    }

    fn uses_server_read_state(&self, id: AccountId) -> bool {
        self.settings(id).is_some_and(|a| planner::uses_server_read_state(&a, self.capabilities(&a)))
    }

    /// Changes messages in the list and in the open message windows.
    fn change_rows(&self, keys: &HashSet<MessageKey>, change: impl Fn(&mut MessageRow)) {
        self.list.change(keys, &change);
        let mut updated = vec![];
        for window in self.windows.borrow_mut().iter_mut().filter(|w| keys.contains(w.row.key())) {
            change(&mut window.row);
            updated.push((window.view.clone(), window.row.clone()));
        }
        for (view, row) in updated {
            view.update(row);
        }
    }

    /// Gives the message windows the state from the reloaded list.
    fn update_message_windows(&self) {
        let mut updated = vec![];
        for window in self.windows.borrow_mut().iter_mut() {
            if let Some(row) = self.list.find(window.row.key()) {
                window.row = row.clone();
                updated.push((window.view.clone(), Some(row)));
            } else {
                updated.push((window.view.clone(), None));
            }
        }
        for (view, row) in updated {
            match row {
                Some(row) => view.update(row),
                None => view.refresh(),
            }
        }
    }

    /// Deletes or marks what is selected in the list. After marking, the selection goes on to the next message, so that several
    /// can be marked one after another; after unmarking it stays.
    async fn delete_selection(&self, rows: Vec<MessageRow>, permanent: bool) {
        let keys: HashSet<MessageKey> = rows.iter().map(|r| r.key().clone()).collect();
        let marks = !permanent
            && self.state.borrow().general.delete_mode == DeleteMode::MarkForDeletion
            && !rows.iter().all(MessageRow::marked);
        self.delete_rows(rows, permanent).await;
        if !marks || !keys.iter().all(|k| self.list.find(k).is_some_and(|r| r.marked())) {
            return;
        }
        if let Some(line) = self.list.select_next_after(&keys) {
            if let Some(window) = self.window() {
                window.invoke_show_row(line as i32);
            }
            self.selection_changed();
        }
    }

    async fn delete_rows(&self, rows: Vec<MessageRow>, permanent: bool) {
        let keys: Vec<MessageKey> = rows.iter().map(|r| r.key().clone()).collect();
        if keys.is_empty() {
            return;
        }
        if permanent {
            return self.delete_permanently(keys, true).await;
        }
        let general = self.state.borrow().general.clone();
        if general.delete_mode == DeleteMode::MarkForDeletion {
            let mark = !rows.iter().all(MessageRow::marked);
            let total = keys.len() as u64;
            if self.set_marks(keys, mark).await {
                self.set_status(&count(if mark { "Status_MarkedNow" } else { "Status_UnmarkedNow" }, total, &[]));
            }
            return;
        }
        let trash = self.availability_of(Kind::MoveToTrash, &keys);
        if !trash.allowed {
            let reason = trash.reason.unwrap_or_default();
            let permanent = self.availability_of(Kind::DeletePermanently, &keys).allowed;
            return self.set_status(&if permanent { format!("{reason} {}", tr("Tip_ShiftDeletesPermanently")) } else { reason });
        }
        if general.confirm_move_to_trash {
            let message = count("Confirm_Trash_Message", keys.len() as u64, &[&self.describe_accounts(&keys)]);
            if !self.app.dialogs.confirm(tr("Confirm_Trash_Title"), &message, tr("Confirm_Trash_Button"), true).await {
                return self.set_status(tr("Status_Cancelled"));
            }
        }
        self.operate(Kind::MoveToTrash, keys).await;
    }

    async fn delete_permanently(&self, keys: Vec<MessageKey>, show_refusal: bool) {
        if keys.is_empty() {
            return;
        }
        let title = tr("Confirm_DeletePermanently_Title");
        let availability = self.availability_of(Kind::DeletePermanently, &keys);
        if !availability.allowed {
            let reason = availability.reason.unwrap_or_default();
            self.set_status(&reason);
            if show_refusal {
                self.app.dialogs.message(title, &reason).await;
            }
            return;
        }
        if self.state.borrow().general.confirm_permanent_delete {
            let message = count("Confirm_DeletePermanently_Message", keys.len() as u64, &[&self.describe_accounts(&keys)]);
            if !self.app.dialogs.confirm(title, &message, tr("Confirm_DeletePermanently_Button"), true).await {
                return self.set_status(tr("Status_Cancelled"));
            }
        }
        self.operate(Kind::DeletePermanently, keys).await;
    }

    async fn set_marks(&self, keys: Vec<MessageKey>, mark: bool) -> bool {
        if let Err(error) = self.cache().set_marked_for_delete(&keys, mark).await {
            tracing::error!(count = keys.len(), %error, "Marking messages for deletion failed");
            self.set_status(tr("Status_MarkFailed"));
            return false;
        }
        self.change_rows(&keys.into_iter().collect(), |row| row.message.local.marked_for_delete = mark);
        self.push_commands();
        self.counts_soon();
        true
    }

    async fn marked(&self) -> Option<Vec<MessageKey>> {
        match self.cache().get_marked_for_delete().await {
            Ok(marked) => Some(marked.into_iter().filter(|k| !self.list.is_hidden(k)).collect()),
            Err(error) => {
                tracing::error!(%error, "The marked messages could not be read");
                self.set_status(tr("Status_MarkFailed"));
                None
            }
        }
    }

    async fn unmark_all(&self) {
        let Some(marked) = self.marked().await.filter(|m| !m.is_empty()) else { return };
        let total = marked.len() as u64;
        if self.set_marks(marked, false).await {
            self.set_status(&count("Status_UnmarkedNow", total, &[]));
        }
    }

    /// Moves all marked messages to Trash. It never deletes permanently; where only that is possible, the user learns how to
    /// do it for selected messages.
    pub async fn delete_marked(&self) {
        let Some(marked) = self.marked().await else { return };
        if marked.is_empty() {
            return self.counts_soon();
        }
        let (mut allowed, mut skipped, mut permanent, mut refusal) = (vec![], 0usize, false, None);
        for request in planner::build_requests(&marked, Kind::MoveToTrash) {
            let availability = self.availability_of(Kind::MoveToTrash, &request.messages);
            if availability.allowed {
                allowed.extend(request.messages);
            } else {
                skipped += request.messages.len();
                refusal = refusal.or(availability.reason);
                permanent |= self.availability_of(Kind::DeletePermanently, &request.messages).allowed;
            }
        }
        let refusal = refusal.unwrap_or_default();
        let hint = if permanent { format!("\n\n{}", tr("Confirm_DeleteMarked_PermanentHint")) } else { String::new() };
        let title = tr("Confirm_DeleteMarked_Title");
        if allowed.is_empty() {
            self.set_status(&refusal);
            return self.app.dialogs.message(title, &(refusal + &hint)).await;
        }
        if self.state.borrow().general.confirm_move_to_trash || skipped > 0 {
            let mut message = count("Confirm_DeleteMarked_Message", allowed.len() as u64, &[&self.describe_accounts(&allowed)]);
            if skipped > 0 {
                message += &format!("\n\n{}{hint}", count("Confirm_DeleteMarked_Skipped", skipped as u64, &[&refusal]));
            }
            if !self.app.dialogs.confirm(title, &message, tr("Confirm_Trash_Button"), true).await {
                return self.set_status(tr("Status_Cancelled"));
            }
        }
        self.operate(Kind::MoveToTrash, allowed).await;
        self.counts_soon();
    }

    async fn set_local_read(&self, keys: &[MessageKey], read: bool) -> bool {
        if let Err(error) = self.cache().set_local_read(keys, Some(read)).await {
            tracing::error!(count = keys.len(), %error, "The local read state could not be saved");
            return false;
        }
        self.change_rows(&keys.iter().cloned().collect(), |row| row.set_read(read));
        true
    }

    /// Runs an operation that the user has confirmed (where needed) and shows its result on every message.
    /// Messages that leave their folder disappear at once and come back when the server does not confirm it.
    async fn operate(&self, kind: Kind, mut keys: Vec<MessageKey>) {
        if kind.is_destructive() {
            // From a message window: already on its way.
            keys.retain(|k| !self.list.is_hidden(k));
            if keys.is_empty() {
                return;
            }
        }
        let availability = self.availability_of(kind, &keys);
        if !availability.allowed {
            return self.set_status(&availability.reason.unwrap_or_default());
        }
        let (mut confirmed, mut failed) = (0usize, 0usize);
        let is_read_state = matches!(kind, Kind::MarkRead | Kind::MarkUnread);
        let read = kind == Kind::MarkRead;
        // POP3, read-only and disabled accounts keep the read state only on this computer.
        let (local, server): (Vec<_>, Vec<_>) =
            keys.iter().cloned().partition(|k| is_read_state && !self.uses_server_read_state(k.account_id));
        if !local.is_empty() {
            if self.set_local_read(&local, read).await { confirmed += local.len() } else { failed += local.len() }
        }
        let set_state = |keys: &HashSet<MessageKey>, state| self.change_rows(keys, |row| row.set_operation(kind, state));
        set_state(&server.iter().cloned().collect(), OperationState::Pending);
        if kind.is_destructive() {
            self.set_status(&format!("{}: {}", display::operation_kind(kind), tr("OperationState_Pending")));
            if self.list.hide(&server.iter().cloned().collect()) {
                self.selection_changed();
            }
            self.counts_soon();
            self.reload_soon();
        }
        let mut done = vec![];
        for request in planner::build_requests(&server, kind) {
            let operation = request.operation_id;
            let mut pending: HashSet<MessageKey> = request.messages.iter().cloned().collect();
            let missing = match self.app.services.operations.execute(request, &CancellationToken::new()).await {
                Ok(result) => {
                    for outcome in result.outcomes {
                        if !pending.remove(&outcome.key) {
                            continue;
                        }
                        let one = HashSet::from([outcome.key.clone()]);
                        set_state(&one, outcome.state);
                        if outcome.state == OperationState::Confirmed {
                            confirmed += 1;
                            if is_read_state {
                                self.change_rows(&one, |row| row.set_read(read));
                            }
                            done.push(outcome.key);
                        } else {
                            failed += 1;
                            tracing::warn!(%operation, ?kind, state = ?outcome.state, code = outcome.error_code, "A message operation was not confirmed");
                        }
                    }
                    // The server may or may not have processed a message without an outcome.
                    OperationState::Ambiguous
                }
                Err(error) => {
                    tracing::error!(%operation, ?kind, %error, "A message operation failed");
                    OperationState::Failed
                }
            };
            failed += pending.len();
            set_state(&pending, missing);
        }
        if kind.is_destructive() {
            self.list.unhide(&server.iter().filter(|k| !done.contains(k)).cloned().collect());
        }
        let name = display::operation_kind(kind);
        if failed == 0 {
            self.set_status(&trf("Status_OperationDone", &[name, &confirmed.to_string()]));
        } else {
            let text = trf("Status_OperationFailed", &[name, &failed.to_string(), &keys.len().to_string()]);
            self.set_status(&text);
            self.app.notify(tr("Notify_OperationFailedTitle"), &text, true);
        }
        if kind.is_destructive() && !done.is_empty() {
            self.clear_marks(done.clone()).await;
        }
        self.push_commands();
        self.message_windows().iter().for_each(|w| w.refresh());
        self.reload_soon();
        if is_read_state || kind.is_destructive() {
            self.counts_soon();
        }
        if kind.is_destructive() {
            self.refresh_after_leaving(done.into_iter().collect());
        }
    }

    /// Runs the rules on the selected messages. What moves or deletes messages is shown first and needs a confirmation;
    /// the run then does only what was shown.
    async fn apply_rules(&self, mut keys: Vec<MessageKey>) {
        keys.retain(|k| !self.list.is_hidden(k));
        if keys.is_empty() {
            return;
        }
        self.set_status(tr("ApplyRules_Running"));
        let failed = |error: &dyn std::fmt::Display| {
            tracing::error!(%error, "The rules could not be applied to the selected messages");
            self.set_status(tr("ApplyRules_Failed"));
        };
        let (rules, cancel) = (self.app.services.rules.clone(), CancellationToken::new());
        let configuration = match self.app.services.configuration.load().await {
            Ok(configuration) => configuration,
            Err(error) => return failed(&error),
        };
        let cap = configuration.general.max_destructive_rule_actions_per_run.clamp(0, 1000) as usize;
        let requests = rules_apply::requests(&keys);
        let mut plan = Plan::new(cap);
        for (account, messages) in &requests {
            // Evaluates with the texts of the messages, but changes nothing on the server.
            let run = RuleRunRequest {
                account_id: *account,
                messages: messages.clone(),
                execute_server_actions: false,
                confirmed: None,
                handoffs: HashSet::new(),
            };
            match rules.run(run, &cancel).await {
                Ok(summary) => plan.note_missing_texts(&summary.warnings),
                Err(error) => return failed(&error),
            }
            let request = RuleSimulationRequest { messages: messages.clone(), ..Default::default() };
            let (service, stored, token) = (rules.clone(), configuration.rules.clone(), cancel.clone());
            // Evaluating thousands of messages would block the UI thread.
            match tokio::spawn(async move { service.simulate(&stored, &request, &token).await }).await {
                Ok(Ok(result)) => {
                    plan.add(&result, |kind| {
                        let availability = self.availability_of(kind, &messages[..1]);
                        if availability.allowed { Ok(()) } else { Err(availability.reason.unwrap_or_default()) }
                    });
                    if let Some(account) = configuration.accounts.iter().find(|a| a.id == *account) {
                        plan.add_handoffs(&result, |rule| {
                            let target = self.app.services.agents.check(&configuration, account, rule);
                            target.map(|t| t.name.clone()).map_err(|block| agents_window::reason_text(block.code()))
                        });
                    }
                }
                Ok(Err(error)) => return failed(&error),
                Err(error) => return failed(&error),
            }
        }
        let title = tr("ApplyRules_Title");
        if plan.is_empty() {
            let any = configuration.accounts.iter().filter(|a| requests.iter().any(|r| r.0 == a.id));
            let any_rule = any.into_iter().any(|a| !applicable_rules(&configuration.rules, a).is_empty());
            let message = if any_rule { plan.nothing() } else { tr("ApplyRules_NoRules").into() };
            self.set_status("");
            return self.app.dialogs.message(title, &message).await;
        }
        let leaving = plan.leaving();
        if plan.needs_question() {
            if !self.app.dialogs.confirm(title, &plan.question(), title, !leaving.is_empty()).await {
                return self.set_status(tr("Status_Cancelled"));
            }
            // The answer is about the rules as they were when the question was asked.
            match self.app.services.configuration.load().await {
                Ok(now) if now.rules == configuration.rules => {}
                Ok(_) => return failed(&"the rules were changed in the meantime"),
                Err(error) => return failed(&error),
            }
        }

        self.set_status(tr("ApplyRules_Running"));
        if !leaving.is_empty() {
            if self.list.hide(&leaving) {
                self.selection_changed();
            }
            self.counts_soon();
            self.reload_soon();
        }
        let (mut done, mut skipped, mut unfinished, mut handed_over) = (0, 0, 0, 0);
        for (account_id, messages) in requests {
            let confirmed = plan.confirmed.iter().filter(|c| c.0.account_id == account_id).cloned().collect();
            let handoffs = plan.handoffs.iter().filter(|h| h.0.account_id == account_id).cloned().collect();
            let run = RuleRunRequest { account_id, messages, execute_server_actions: true, confirmed: Some(confirmed), handoffs };
            match rules.run(run, &cancel).await {
                Ok(summary) => {
                    done += summary.actions_executed;
                    skipped += summary.actions_skipped;
                    unfinished += summary.actions_failed;
                    handed_over += summary.handed_over;
                }
                Err(error) => {
                    tracing::error!(account = %account_id, %error, "The rules could not be applied to the selected messages");
                    unfinished += 1;
                }
            }
        }
        // Messages that did not leave their folder come back.
        let mut left = HashSet::new();
        for key in &leaving {
            let gone = match self.cache().get(key).await {
                Ok(Some(message)) => {
                    message.local.last_operation_kind.is_some_and(Kind::is_destructive)
                        && message.local.last_operation_state == Some(OperationState::Confirmed)
                }
                Ok(None) => true,
                Err(_) => false,
            };
            if gone {
                left.insert(key.clone());
            }
        }
        self.list.unhide(&leaving.difference(&left).cloned().collect());
        let mut text = trf("ApplyRules_Done", &[&done.to_string(), &skipped.to_string(), &unfinished.to_string()]);
        if !plan.handoffs.is_empty() {
            text += &format!(" · {}", trf("ApplyRules_HandedOver", &[&handed_over.to_string()]));
        }
        self.set_status(&text);
        if unfinished > 0 {
            self.app.notify(tr("Notify_OperationFailedTitle"), &text, true);
        }
        let not_handed_over = plan.handoffs.len().saturating_sub(handed_over);
        if not_handed_over > 0 {
            let message = trf("ApplyRules_NotHandedOver", &[&not_handed_over.to_string()]);
            self.start(move |me| async move { me.app.dialogs.message(tr("ApplyRules_Title"), &message).await });
        }
        if !left.is_empty() {
            self.clear_marks(left.iter().cloned().collect()).await;
        }
        self.push_commands();
        self.reload_soon();
        self.counts_soon();
        self.refresh_after_leaving(left);
    }

    /// Checks the accounts of messages that were moved away or deleted; what the server still lists is shown again.
    fn refresh_after_leaving(&self, keys: HashSet<MessageKey>) {
        for account in planner::accounts(&keys.iter().cloned().collect::<Vec<_>>()) {
            let left: HashSet<MessageKey> = keys.iter().filter(|k| k.account_id == account).cloned().collect();
            self.start(move |me| async move {
                if let Err(error) = me.app.services.sync.refresh(Some(account), &CancellationToken::new()).await {
                    tracing::warn!(%account, %error, "Checking for mail after an operation failed");
                }
                // The check has removed them from the cache. What the server still lists is shown again.
                me.reload_current().await;
                me.list.unhide(&left);
            });
        }
    }

    async fn clear_marks(&self, keys: Vec<MessageKey>) {
        if let Err(error) = self.cache().set_marked_for_delete(&keys, false).await {
            return tracing::error!(count = keys.len(), %error, "Marks for deletion could not be removed");
        }
        self.change_rows(&keys.into_iter().collect(), |row| row.message.local.marked_for_delete = false);
        self.counts_soon();
    }

    // ----- Read state while viewing, new messages -----

    fn mark_read_soon(&self) {
        self.timers.mark_read.cancel();
        let candidate = {
            let mut state = self.state.borrow_mut();
            state.mark_read_candidate = None;
            if state.general.mark_read_on_view != MarkReadOnViewMode::PreviewAndWindow
                || !state.preview_visible
                || self.window().is_none()
            {
                return;
            }
            match self.list.selection().as_slice() {
                [row] if !row.read || row.new => state.mark_read_candidate = Some(row.key().clone()),
                _ => return,
            }
            state.mark_read_candidate.clone()
        };
        self.debounce(&self.timers.mark_read, MARK_READ_DELAY, move |me| async move {
            let selection = me.list.selection();
            let valid = {
                let state = me.state.borrow();
                state.preview_visible && state.mark_read_candidate == candidate
            };
            if let [row] = selection.as_slice()
                && valid
                && Some(row.key()) == candidate.as_ref()
            {
                me.mark_viewed(row.clone()).await;
            }
        });
    }

    async fn mark_viewed(&self, row: MessageRow) {
        if row.read && !row.new {
            return;
        }
        let keys = [row.key().clone()];
        if !self.set_local_read(&keys, true).await {
            return;
        }
        self.counts_soon();
        let on_server = self.state.borrow().general.mark_read_on_server_on_view;
        if !on_server || row.message.summary.is_read == Some(true) || !self.uses_server_read_state(row.account_id()) {
            return;
        }
        for request in planner::build_requests(&keys, Kind::MarkRead) {
            match self.app.services.operations.execute(request, &CancellationToken::new()).await {
                Ok(result) if result.all_confirmed() => {}
                Ok(_) => tracing::warn!("Marking a viewed message as read on the server was not confirmed"),
                Err(error) => tracing::warn!(%error, "Marking a viewed message as read on the server failed"),
            }
        }
    }

    fn mark_opened(&self, row: MessageRow) {
        if self.state.borrow().general.mark_read_on_view != MarkReadOnViewMode::Never {
            self.start(move |me| async move { me.mark_viewed(row).await });
        }
    }

    fn acknowledge_soon(&self) {
        self.debounce(&self.timers.acknowledge, ACKNOWLEDGE_DELAY, |me| async move { me.mark_all_seen().await });
    }

    /// New messages stop being "new" (they stay unread).
    pub async fn mark_all_seen(&self) {
        if let Err(error) = self.cache().clear_all_new().await {
            return tracing::error!(%error, "New messages could not be acknowledged");
        }
        self.list.change_all(|row| row.new = false);
        for window in self.windows.borrow_mut().iter_mut() {
            window.row.new = false;
        }
        for account in &mut self.navigation.borrow_mut().accounts {
            account.new = 0;
        }
        self.push_navigation();
        self.push_status();
        if let Some(shell) = self.shell() {
            shell.new_mail_acknowledged();
        }
        self.counts_soon();
    }

    /// Messages that need no announcement any more.
    pub fn handled(&self, keys: Vec<MessageKey>) -> LocalFuture<HashSet<MessageKey>> {
        let cache = self.cache();
        Box::pin(async move {
            let mut handled = HashSet::new();
            for key in keys {
                match cache.get(&key).await {
                    Ok(Some(m)) if !m.is_effectively_read() && !is_handled_by_operation(&m.local) => {}
                    Ok(_) => {
                        handled.insert(key);
                    }
                    Err(error) => tracing::warn!(%error, "The state of a new message could not be read"),
                }
            }
            handled
        })
    }

    /// Selects an announced message in the list. Filters that hide it are reset. False when it no longer exists.
    pub async fn reveal(&self, key: MessageKey, announced: Vec<MessageKey>) -> bool {
        let Ok(Some(cached)) = self.cache().get(&key).await else { return false };
        let handled = self.handled(announced.clone()).await;
        let mut wanted: Vec<MessageKey> = announced.into_iter().filter(|k| !handled.contains(k) && *k != key).collect();
        wanted.push(key.clone());
        self.reload_current().await;
        let listed: HashSet<MessageKey> = self.list.keys().into_iter().collect();
        if !wanted.iter().all(|k| listed.contains(k)) {
            self.clear_search();
            self.select(Selected::All);
            self.reload_current().await;
            if self.state.borrow().unread_only && self.list.find(&key).is_none() {
                self.set_unread_only(false);
                self.reload_current().await;
            }
        }
        if self.list.find(&key).is_none() {
            // Not among the listed messages: shown in its own window.
            let Some(row) = self.rows(vec![cached]).pop() else { return false };
            return self.open_message(row, false, true);
        }
        self.list.reveal(&key);
        self.selection_changed();
        if let (Some(window), Some(line)) = (self.window(), self.list.line_of(&key)) {
            // The list can scroll only after the layout, which a window coming out of the tray has not had yet.
            let weak = window.as_weak();
            slint::Timer::single_shot(Duration::from_millis(50), move || {
                if let Some(window) = weak.upgrade() {
                    window.invoke_show_row(line as i32);
                    window.invoke_focus_list();
                }
            });
        }
        true
    }

    /// Loads until the list shows the current query, also when other loads overtake this one.
    async fn reload_current(&self) {
        for _ in 0..3 {
            let load = self.load.get() + 1;
            self.reload().await;
            if self.load.get() == load {
                return;
            }
        }
    }

    // ----- Single messages -----

    async fn headers(&self, row: MessageRow) {
        let Some(account) = self.settings(row.account_id()) else { return };
        let result = match self.app.services.providers.acquire_provider(&account) {
            Ok(lease) => lease.provider().get_headers(row.key(), &CancellationToken::new()).await,
            Err(error) => Err(error),
        };
        match result {
            Ok(headers) => {
                let text = content::headers::format_headers(headers.iter().map(|(name, value)| (name.as_str(), value.as_str())));
                self.app.dialogs.text(&trf("Headers_Title", &[&row.subject()]), &text).await;
            }
            Err(error) => {
                tracing::error!(account = %account.id, category = ?error.category, "The headers could not be loaded");
                self.set_status(tr("Status_HeadersFailed"));
                self.app.dialogs.message(tr("Headers_ErrorTitle"), tr("Status_HeadersFailed")).await;
            }
        }
    }

    async fn save_eml(&self, row: MessageRow) {
        let Some(account) = self.settings(row.account_id()) else { return };
        if self.single_reason(row.key(), true).is_some() {
            return;
        }
        let result = match self.app.services.providers.acquire_provider(&account) {
            Ok(lease) => lease.provider().download_raw_message(row.key(), MAX_SAVE_BYTES, &CancellationToken::new()).await,
            Err(error) => Err(error),
        };
        let failure = match result {
            Ok(raw) => {
                let name = content::attachments::suggest_eml_file_name(&row.message.summary.subject);
                match self.app.dialogs.save_file(tr("Save_DialogTitle"), &name, tr("Save_FileTypeName"), "eml", raw).await {
                    Ok(saved) => return self.set_status(tr(if saved { "Status_Saved" } else { "Status_Cancelled" })),
                    Err(error) => {
                        tracing::error!(kind = ?error.kind(), "The message could not be written");
                        "Status_SaveFailed"
                    }
                }
            }
            Err(error) => {
                tracing::error!(account = %account.id, category = ?error.category, "The message could not be downloaded");
                if error.category == ProviderErrorCategory::LimitExceeded { "Status_SaveTooLarge" } else { "Status_SaveFailed" }
            }
        };
        self.set_status(tr(failure));
        self.app.dialogs.message(tr("Save_ErrorTitle"), tr(failure)).await;
    }

    fn open_message(&self, row: MessageRow, follows: bool, activate: bool) -> bool {
        let existing = self.windows.borrow().iter().find(|w| w.row.key() == row.key()).map(|w| w.view.clone());
        if let Some(window) = existing {
            if activate {
                window.activate();
            }
            self.mark_opened(row);
            return true;
        }
        let reading = self.windows.borrow().iter().find(|w| follows && w.follows).map(|w| w.view.clone());
        if let Some(window) = reading {
            self.navigate_window(window.id(), row);
            if activate {
                window.activate();
            }
            return true;
        }
        if self.settings(row.account_id()).is_none() {
            self.set_status(tr("Reason_AccountMissing"));
            return false;
        }
        let cascade = self.windows.borrow().len();
        if cascade >= MAX_MESSAGE_WINDOWS {
            self.set_status(&trf("Status_TooManyMessageWindows", &[&MAX_MESSAGE_WINDOWS.to_string()]));
            return false;
        }
        let Some(me) = self.me.upgrade() else { return false };
        let options = MessageWindowOptions { placement: self.state.borrow().message_placement.clone(), cascade, activate };
        match message_window::open(&self.app, row.clone(), me, options) {
            Ok(view) => {
                self.windows.borrow_mut().push(OpenWindow { view, row: row.clone(), follows });
                self.mark_opened(row);
                true
            }
            Err(error) => {
                tracing::error!(%error, "A message window could not be opened");
                self.set_status(tr("Notify_WindowFailed"));
                false
            }
        }
    }

    fn navigate_window(&self, window: u64, target: MessageRow) {
        let other = self.windows.borrow().iter().find(|w| w.row.key() == target.key()).map(|w| w.view.clone());
        if let Some(other) = other {
            if other.id() != window {
                other.activate();
            }
            return;
        }
        let view = {
            let mut windows = self.windows.borrow_mut();
            let Some(open) = windows.iter_mut().find(|w| w.view.id() == window) else { return };
            open.row = target.clone();
            open.view.clone()
        };
        view.show(target.clone());
        self.mark_opened(target);
    }

    async fn allows_automatic_pictures(&self, message: CachedMessage) -> bool {
        let id = message.summary.key.account_id;
        let folders = message.summary.folder_ids;
        let Some(settings) = self.settings(id) else { return false };
        if settings.protocol == MailProtocol::Pop3
            || (!folders.is_empty() && folders.iter().all(|f| f.eq_ignore_ascii_case(INBOX_SCOPE_ID)))
        {
            return true;
        }
        let known =
            |me: &Self| me.state.borrow().outside_junk.get(&id).is_some_and(|k| folders.iter().all(|f| k.contains_key(f)));
        // A folder can be created or renamed after the list was loaded.
        if !known(self) && self.load_folders(id).await.is_none() {
            return false;
        }
        !folders.is_empty()
            && self.state.borrow().outside_junk.get(&id).is_some_and(|k| folders.iter().all(|f| k.get(f) == Some(&true)))
    }
}

/// Text of a menu entry or button without the access key mark.
fn menu_text(text: &str) -> SharedString {
    crate::strings::without_access_key(text).into()
}

impl MessageWindowActions for MainView {
    fn account(&self, id: AccountId) -> Option<AccountSettings> {
        self.settings(id)
    }
    fn availability(&self, kind: Kind, key: &MessageKey) -> OperationAvailability {
        self.availability_of(kind, std::slice::from_ref(key))
    }
    fn single_message_reason(&self, key: &MessageKey, raw: bool) -> Option<String> {
        self.single_reason(key, raw)
    }
    fn delete_mode(&self) -> DeleteMode {
        self.state.borrow().general.delete_mode
    }
    fn adjacent(&self, key: &MessageKey, offset: isize) -> Option<MessageRow> {
        self.list.adjacent(key, offset)
    }
    fn navigate(&self, window: u64, target: MessageRow) {
        self.navigate_window(window, target);
    }
    fn execute(&self, kind: Kind, row: MessageRow) {
        self.start(move |me| async move { me.operate(kind, vec![row.key().clone()]).await });
    }
    fn delete(&self, row: MessageRow, permanent: bool) {
        self.start(move |me| async move { me.delete_rows(vec![row], permanent).await });
    }
    fn show_headers(&self, row: MessageRow) {
        self.start(move |me| async move { me.headers(row).await });
    }
    fn save_as_eml(&self, row: MessageRow) {
        self.start(move |me| async move { me.save_eml(row).await });
    }
    fn create_rule(&self, row: MessageRow) {
        self.start(move |me| async move { me.new_rule(&row).await });
    }
    fn allows_pictures(&self) -> AllowsPictures {
        let me = self.me.clone();
        Rc::new(move |message| {
            let me = me.clone();
            Box::pin(async move {
                match me.upgrade() {
                    Some(me) => me.allows_automatic_pictures(message).await,
                    None => false,
                }
            })
        })
    }
    fn closed(&self, window: u64, placement: Option<WindowPlacement>) {
        self.windows.borrow_mut().retain(|w| w.view.id() != window);
        let Some(placement) = placement else { return };
        self.state.borrow_mut().message_placement = Some(placement.clone());
        if self.state.borrow().closed {
            return;
        }
        self.start(move |me| async move {
            if let Err(error) = me.app.services.configuration.update_ui(|ui| ui.message_window = Some(placement)).await {
                tracing::warn!(%error, "The place of the message window could not be saved");
            }
        });
    }
}
