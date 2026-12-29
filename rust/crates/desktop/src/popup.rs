//! The desktop new-mail popup: one window in the corner of the screen that grows with every announcement and never takes the
//! keyboard focus. While a full-screen application, a presentation or the system's do not disturb is active nothing is shown;
//! afterwards one popup announces what the user has not seen meanwhile.

use crate::{
    app::App,
    host::PopupActions,
    message_rows::NEUTRAL,
    native,
    strings::{count, tr},
    ui::{self, NewMailPopup, PopupRow},
    windows::{ShowOptions, WindowKind},
};
use mailmonitor_application::notifications::{is_do_not_disturb_active, system_local_time};
use mailmonitor_core::{
    accounts::AccountId,
    configuration::{GeneralSettings, NotificationPopupMode},
    messages::MessageKey,
    platform::{NewMailDetails, NewMailMessage},
};
use mailmonitor_platform::{
    do_not_disturb::{SystemDoNotDisturb, WindowsDoNotDisturb},
    popup::popup_position,
    sound::{NotificationSoundPlayer, SystemSoundPlayer},
    window::{FullScreenDetector, ShellFullScreenDetector},
};
use mailmonitor_security::text::clean_single_line;
use slint::{Color, ComponentHandle, LogicalSize, PhysicalPosition, Timer, TimerMode};
use std::{
    cell::{Cell, RefCell},
    collections::HashSet,
    rc::{Rc, Weak},
    time::{Duration, Instant},
};

ui::app_windows!(NewMailPopup);

const WIDTH: f32 = 360.0;
const MAX_ROWS: usize = 5;
/// Longest automatic display time accepted from the settings.
const MAX_SECONDS: i32 = 3600;
/// Messages kept per account; the count is always exact.
const MAX_KEPT_MESSAGES: usize = 100;
/// How often the end of a full-screen application or do not disturb is looked for, only while messages are held back.
const HELD_CHECK_INTERVAL: Duration = Duration::from_secs(5);
/// Several accounts are usually checked together; their announcements make one sound.
const SOUND_INTERVAL: Duration = Duration::from_secs(5);

/// Adds later news of the same account.
fn merge(into: &mut NewMailDetails, news: NewMailDetails) {
    into.account_name = news.account_name;
    into.account_color = news.account_color;
    into.message_count += news.message_count;
    into.details_hidden |= news.details_hidden;
    into.messages.extend(news.messages);
    sort(&mut into.messages);
}

fn sort(messages: &mut Vec<NewMailMessage>) {
    messages.sort_by_key(|m| std::cmp::Reverse(m.received_utc));
    messages.truncate(MAX_KEPT_MESSAGES);
}

fn add(list: &mut Vec<NewMailDetails>, mut news: NewMailDetails) {
    match list.iter_mut().find(|n| n.account_id == news.account_id) {
        Some(earlier) => merge(earlier, news),
        None => {
            sort(&mut news.messages);
            list.push(news);
        }
    }
}

/// One line: a message (with its key), or an account with its count when details are hidden. All texts are cleaned.
#[derive(Clone, Debug, PartialEq)]
struct Line {
    key: Option<MessageKey>,
    color: Color,
    heading: String,
    account: String,
    text: String,
}

/// What the popup shows. If any announcement in it has hidden details, all of it shows accounts and counts only.
#[derive(Default)]
struct Content {
    accounts: Vec<NewMailDetails>,
    /// Sample from the settings: its commands only close the popup, and it never mixes with real mail.
    is_test: bool,
}

impl Content {
    fn add(&mut self, news: NewMailDetails, is_test: bool) {
        if is_test || self.is_test {
            self.accounts.clear();
        }
        self.is_test = is_test;
        add(&mut self.accounts, news);
    }
    fn total(&self) -> usize {
        self.accounts.iter().map(|a| a.message_count).sum()
    }
    fn details_hidden(&self) -> bool {
        self.accounts.iter().any(|a| a.details_hidden)
    }
    fn keys(&self) -> Vec<MessageKey> {
        self.accounts.iter().flat_map(|a| &a.messages).map(|m| m.key.clone()).collect()
    }
    fn title(&self) -> String {
        count("Popup_Title", self.total() as u64, &[])
    }

    /// The lines and how many messages they stand for.
    fn lines(&self) -> (Vec<Line>, usize) {
        let name = |a: &NewMailDetails| clean_single_line(&a.account_name, 100);
        let color = |a: &NewMailDetails| a.account_color.as_deref().and_then(ui::color).unwrap_or(NEUTRAL);
        if self.details_hidden() {
            let shown: Vec<_> = self.accounts.iter().filter(|a| a.message_count > 0).take(MAX_ROWS).collect();
            let line = |a: &&NewMailDetails| Line {
                key: None,
                color: color(a),
                heading: name(a),
                account: String::new(),
                text: count("Popup_Title", a.message_count as u64, &[]),
            };
            return (shown.iter().map(line).collect(), shown.iter().map(|a| a.message_count).sum());
        }
        let mut all: Vec<_> = self.accounts.iter().flat_map(|a| a.messages.iter().map(move |m| (a, m))).collect();
        all.sort_by_key(|(_, m)| std::cmp::Reverse(m.received_utc));
        let line = |(a, m): &(&NewMailDetails, &NewMailMessage)| Line {
            key: Some(m.key.clone()),
            color: color(a),
            heading: clean(&m.sender, 80, "Common_UnknownSender"),
            account: name(a),
            text: clean(&m.subject, 200, "Common_NoSubject"),
        };
        let lines: Vec<Line> = all.iter().take(MAX_ROWS).map(line).collect();
        let shown = lines.len();
        (lines, shown)
    }

    /// "…and N more", or empty.
    fn more(&self) -> String {
        let rest = self.total().saturating_sub(self.lines().1);
        if rest > 0 { count("Notification_More", rest as u64, &[]) } else { String::new() }
    }
}

fn clean(text: &str, max: usize, placeholder: &str) -> String {
    let text = clean_single_line(text, max);
    let text = text.trim();
    if text.is_empty() { tr(placeholder).to_owned() } else { text.to_owned() }
}

/// Decides what is shown now, later or never, and what is heard.
#[derive(Default)]
struct Announcements {
    settings: GeneralSettings,
    content: Content,
    /// Held back, one entry per account.
    held: Vec<NewMailDetails>,
    /// The first sound that was held back; empty = silent.
    held_sound: &'static str,
    last_sound: Option<Instant>,
}

impl Announcements {
    fn is_held_back(&self, full_screen: &dyn FullScreenDetector, do_not_disturb: &dyn SystemDoNotDisturb) -> bool {
        (self.settings.notification_popup_respects_full_screen && full_screen.is_full_screen_active())
            || (self.settings.notification_popup_respects_system_do_not_disturb && do_not_disturb.is_active())
    }

    /// Adds to the popup, or keeps the news for later (when the user wants a summary). True when the popup is to be shown.
    fn announce(&mut self, news: NewMailDetails, sound: &'static str, held_back: bool) -> bool {
        if !held_back {
            self.content.add(news, false);
            return true;
        }
        tracing::debug!(count = news.message_count, "The new-mail popup is held back");
        if self.settings.notification_popup_summary_afterwards {
            add(&mut self.held, news);
            if self.held_sound.is_empty() {
                self.held_sound = sound;
            }
        }
        false
    }

    /// The sound to play now; none when it is silent or another one was just played.
    fn sound(&mut self, sound: &'static str, now: Instant) -> Option<&'static str> {
        if sound.is_empty() || self.last_sound.is_some_and(|last| now.duration_since(last) < SOUND_INTERVAL) {
            return None;
        }
        self.last_sound = Some(now);
        Some(sound)
    }

    fn drop_held(&mut self) {
        self.held.clear();
        self.held_sound = "";
    }

    /// True when the open popup must close.
    fn apply_settings(&mut self, general: &GeneralSettings) -> bool {
        self.settings = general.clone();
        let off = !general.notifications_enabled || general.notification_popup != NotificationPopupMode::Desktop;
        if off || !general.notification_popup_summary_afterwards {
            self.drop_held();
        }
        off || (general.hide_notification_details && !self.content.details_hidden())
    }

    /// True when the open popup has nothing left to show.
    fn remove_account(&mut self, account: AccountId) -> bool {
        self.held.retain(|n| n.account_id != account);
        self.content.accounts.retain(|n| n.account_id != account);
        self.content.total() == 0
    }

    /// Moves what was held back and still needs an announcement to the popup. Returns its sound, or nothing to show.
    fn release(&mut self, handled: &HashSet<MessageKey>) -> Option<&'static str> {
        let (held, sound) = (std::mem::take(&mut self.held), std::mem::take(&mut self.held_sound));
        let mut shown = false;
        for mut news in held {
            let known = news.messages.len();
            news.messages.retain(|m| !handled.contains(&m.key));
            news.message_count = news.message_count.saturating_sub(known - news.messages.len());
            if news.message_count > 0 {
                news.details_hidden |= self.settings.hide_notification_details;
                if news.details_hidden {
                    news.messages.clear();
                }
                self.content.add(news, false);
                shown = true;
            }
        }
        shown.then_some(sound)
    }
}

/// None = until the user closes the popup.
fn display_time(seconds: i32) -> Option<Duration> {
    (seconds > 0).then(|| Duration::from_secs(seconds.min(MAX_SECONDS) as u64))
}

pub struct PopupController {
    me: Weak<Self>,
    app: Rc<App>,
    actions: Rc<dyn PopupActions>,
    state: RefCell<Announcements>,
    window: RefCell<Option<(u64, slint::Weak<NewMailPopup>)>>,
    duration: Cell<Option<Duration>>,
    pointer_over: Cell<bool>,
    close_timer: Timer,
    held_timer: Timer,
    releasing: Cell<bool>,
    closed: Cell<bool>,
}

impl PopupController {
    pub fn new(app: &Rc<App>, actions: Rc<dyn PopupActions>) -> Rc<Self> {
        Rc::new_cyclic(|me| Self {
            me: me.clone(),
            app: app.clone(),
            actions,
            state: RefCell::new(Announcements { settings: app.windows.general(), ..Default::default() }),
            window: RefCell::default(),
            duration: Cell::default(),
            pointer_over: Cell::new(false),
            close_timer: Timer::default(),
            held_timer: Timer::default(),
            releasing: Cell::new(false),
            closed: Cell::new(false),
        })
    }

    /// Shows or updates the popup, or holds the news back.
    pub fn show(&self, news: NewMailDetails, sound: &'static str) {
        if self.closed.get() {
            return;
        }
        let held_back = self.is_held_back();
        let shown = self.state.borrow_mut().announce(news, sound, held_back);
        if shown {
            let seconds = self.state.borrow().settings.notification_popup_seconds;
            self.present(seconds);
            self.play(sound);
        } else if !self.state.borrow().held.is_empty() && !self.held_timer.running() {
            let me = self.me.clone();
            self.held_timer.start(TimerMode::Repeated, HELD_CHECK_INTERVAL, move || {
                if let Some(me) = me.upgrade() {
                    ui::spawn(async move { me.release_held().await });
                }
            });
        }
    }

    /// The sound of an announcement that is shown elsewhere or not at all; silent in the same situations as the popup.
    pub fn play_sound(&self, sound: &'static str) {
        if !self.closed.get() && !self.is_held_back() {
            self.play(sound);
        }
    }

    /// Shows sample content requested in the settings, whatever else is active.
    pub fn show_test(&self, news: NewMailDetails, seconds: i32) {
        if !self.closed.get() {
            self.state.borrow_mut().content.add(news, true);
            self.present(seconds);
        }
    }

    /// Closes an open popup that the saved settings no longer allow.
    pub fn apply_settings(&self, general: &GeneralSettings) {
        let close = self.state.borrow_mut().apply_settings(general);
        if close {
            self.close();
        }
        self.stop_waiting();
    }

    /// Forgets the news of an account that was removed or switched to another mailbox.
    pub fn remove_account(&self, account: AccountId) {
        let empty = self.state.borrow_mut().remove_account(account);
        if empty {
            self.close()
        } else {
            self.push()
        }
        self.stop_waiting();
    }

    /// The user has seen all new mail: nothing held back needs a popup any more.
    pub fn drop_held(&self) {
        self.state.borrow_mut().drop_held();
        self.stop_waiting();
    }

    /// Closes the popup for good.
    pub fn shutdown(&self) {
        self.closed.set(true);
        self.drop_held();
        self.close();
    }

    fn is_held_back(&self) -> bool {
        self.state.borrow().is_held_back(&ShellFullScreenDetector, &WindowsDoNotDisturb)
    }

    fn play(&self, sound: &'static str) {
        let sound = self.state.borrow_mut().sound(sound, Instant::now());
        if let Some(sound) = sound {
            SystemSoundPlayer.play(sound);
        }
    }

    fn stop_waiting(&self) {
        if self.state.borrow().held.is_empty() {
            self.held_timer.stop();
        }
    }

    /// Shows what was held back once nothing holds it back any more.
    async fn release_held(&self) {
        self.stop_waiting();
        if self.closed.get() || self.releasing.get() || self.state.borrow().held.is_empty() || self.is_held_back() {
            return;
        }
        // The application's own quiet hours began meanwhile: they announce nothing, also not afterwards.
        let quiet = {
            let state = self.state.borrow();
            let now = system_local_time(self.app.services.clock.now_utc());
            is_do_not_disturb_active(state.settings.do_not_disturb_from, state.settings.do_not_disturb_until, now)
        };
        if quiet {
            return self.drop_held();
        }
        let keys = self.state.borrow().held.iter().flat_map(|n| &n.messages).map(|m| m.key.clone()).collect();
        self.releasing.set(true);
        let handled = self.actions.handled(keys).await;
        self.releasing.set(false);
        // Seen, closed or held back again meanwhile; in the last case the timer tries again.
        if self.closed.get() || self.state.borrow().held.is_empty() || self.is_held_back() {
            return;
        }
        let (sound, seconds) = {
            let mut state = self.state.borrow_mut();
            (state.release(&handled), state.settings.notification_popup_seconds)
        };
        self.stop_waiting();
        if let Some(sound) = sound {
            self.present(seconds);
            self.play(sound);
        }
    }

    // ----- Window -----

    fn present(&self, seconds: i32) {
        self.duration.set(display_time(seconds));
        if self.window.borrow().is_none() && !self.open() {
            self.state.borrow_mut().content = Content::default();
            return;
        }
        self.push();
        self.restart_timer();
    }

    fn open(&self) -> bool {
        let popup = match NewMailPopup::new() {
            Ok(popup) => popup,
            Err(error) => {
                tracing::warn!(%error, "The new-mail popup could not be created");
                return false;
            }
        };
        let me = self.me.clone();
        popup.on_close_requested(move || me.upgrade().into_iter().for_each(|m| m.close()));
        let me = self.me.clone();
        popup.on_open_main(move || me.upgrade().into_iter().for_each(|m| m.open_main()));
        let me = self.me.clone();
        popup.on_open_row(move |index| me.upgrade().into_iter().for_each(|m| m.open_row(index)));
        let me = self.me.clone();
        popup.on_mark_all_seen(move || me.upgrade().into_iter().for_each(|m| m.mark_all_seen()));
        let me = self.me.clone();
        popup.on_pointer_over(move |over| {
            if let Some(me) = me.upgrade() {
                me.pointer_over.set(over);
                me.restart_timer();
            }
        });
        let me = self.me.clone();
        popup.on_resized(move || me.upgrade().into_iter().for_each(|m| m.arrange()));

        // The texts and the size are needed before the window is visible.
        ui::AppWindowExt::prepare(&popup, &self.app.windows.general());
        *self.window.borrow_mut() = Some((0, popup.as_weak()));
        self.push();
        let (weak, me) = (popup.as_weak(), self.me.clone());
        let quiet = quiet::first_show(
            move || native::handle(weak.upgrade()?.window()),
            Some(Rc::new(move || me.upgrade().into_iter().for_each(|m| m.arrange()))),
        );
        let options = ShowOptions { kind: Some(WindowKind::Popup), independent: true, placed: true, ..Default::default() };
        let id = self.app.windows.show(&popup, options);
        *self.window.borrow_mut() = Some((id, popup.as_weak()));
        let (weak, me) = (popup.as_weak(), self.me.clone());
        ui::when_native(
            move || weak.upgrade(),
            |w| native::handle(w.window()),
            move |_, _| {
                drop(quiet);
                me.upgrade().into_iter().for_each(|m| m.arrange());
            },
        );
        let me = self.me.clone();
        self.app.windows.on_closed(id, move || {
            // Also when it was closed from outside: the content must not reappear with the next message.
            if let Some(me) = me.upgrade()
                && me.window.borrow().as_ref().is_some_and(|(open, _)| *open == id)
            {
                me.window.borrow_mut().take();
                me.close();
            }
        });
        self.window.borrow().is_some()
    }

    fn close(&self) {
        self.close_timer.stop();
        self.pointer_over.set(false);
        self.state.borrow_mut().content = Content::default();
        let window = self.window.borrow_mut().take();
        if let Some((id, _)) = window {
            self.app.windows.close(id);
        }
    }

    fn push(&self) {
        let Some(popup) = self.popup() else { return };
        let (title, lines, more) = {
            let content = &self.state.borrow().content;
            (content.title(), content.lines().0, content.more())
        };
        let row = |line: Line| {
            let name = [&*line.heading, &*line.account, &*line.text]
                .into_iter()
                .filter(|t| !t.is_empty())
                .collect::<Vec<_>>()
                .join(", ");
            PopupRow {
                color: line.color,
                heading: line.heading.into(),
                account: line.account.into(),
                text: line.text.into(),
                name: name.into(),
            }
        };
        popup.set_heading(title.into());
        popup.set_rows(ui::model(lines.into_iter().map(row).collect()));
        popup.set_more(more.into());
        self.arrange();
    }

    fn popup(&self) -> Option<NewMailPopup> {
        self.window.borrow().as_ref()?.1.upgrade()
    }

    /// Fits the height to the content and keeps the window in the corner.
    fn arrange(&self) {
        let Some(popup) = self.popup() else { return };
        let height = popup.get_content_height();
        popup.window().set_size(LogicalSize::new(WIDTH, height));
        if let Some((x, y)) = popup_position((f64::from(WIDTH), f64::from(height))) {
            popup.window().set_position(PhysicalPosition::new(x, y));
        }
    }

    /// The display time starts again after every update and stands still while the pointer is over the popup.
    fn restart_timer(&self) {
        self.close_timer.stop();
        let Some(duration) = self.duration.get().filter(|_| !self.pointer_over.get() && self.window.borrow().is_some()) else {
            return;
        };
        let me = self.me.clone();
        self.close_timer.start(TimerMode::SingleShot, duration, move || me.upgrade().into_iter().for_each(|m| m.close()));
    }

    // ----- Commands -----

    fn open_row(&self, index: i32) {
        let (key, announced, is_test) = {
            let content = &self.state.borrow().content;
            let Some(line) = usize::try_from(index).ok().and_then(|i| content.lines().0.into_iter().nth(i)) else { return };
            (line.key, content.keys(), content.is_test)
        };
        match key {
            Some(key) if !is_test => {
                self.close();
                self.actions.show_message(key, announced);
            }
            _ => self.open_main(),
        }
    }

    fn open_main(&self) {
        let is_test = self.state.borrow().content.is_test;
        self.close();
        if !is_test {
            self.actions.open_main_window();
        }
    }

    fn mark_all_seen(&self) {
        let is_test = self.state.borrow().content.is_test;
        self.close();
        if !is_test {
            ui::spawn(self.actions.mark_all_seen());
        }
    }
}

/// Shows a window for the first time without giving it the keyboard focus. Slint offers no way to say so, and its window
/// becomes visible in the same step that creates it, so hooks of this thread watch for that moment.
pub mod quiet {
    use std::rc::Rc;

    pub type Handle = Box<dyn Fn() -> Option<isize>>;
    /// Runs when the screen or the scale factor changed.
    pub type ScreenChanged = Rc<dyn Fn()>;

    #[cfg(windows)]
    mod imp {
        use super::*;
        use crate::ui;
        use mailmonitor_platform::popup::prepare_popup_window;
        use std::cell::{Cell, RefCell};
        use windows::Win32::{
            Foundation::{HWND, LPARAM, LRESULT, WPARAM},
            System::Threading::GetCurrentThreadId,
            UI::{
                Shell::{DefSubclassProc, RemoveWindowSubclass, SetWindowSubclass},
                WindowsAndMessaging::{
                    CWPSTRUCT, CallNextHookEx, GWL_EXSTYLE, HCBT_ACTIVATE, HHOOK, MA_NOACTIVATE, STYLESTRUCT, SetWindowsHookExW,
                    UnhookWindowsHookEx, WH_CALLWNDPROC, WH_CBT, WM_DISPLAYCHANGE, WM_DPICHANGED, WM_MOUSEACTIVATE, WM_NCDESTROY,
                    WM_SETTINGCHANGE, WM_SHOWWINDOW, WM_STYLECHANGING, WS_EX_APPWINDOW, WS_EX_NOACTIVATE, WS_EX_TOOLWINDOW,
                },
            },
        };

        const SUBCLASS_ID: usize = 3;

        struct Target {
            id: usize,
            handle: Handle,
            popup: Option<ScreenChanged>,
        }

        thread_local! {
            /// Windows that are about to be shown; hooks have no parameter of their own.
            static TARGETS: RefCell<Vec<Target>> = const { RefCell::new(vec![]) };
            static NEXT: Cell<usize> = const { Cell::new(0) };
        }

        /// Watches until it is dropped.
        pub struct FirstShow {
            id: usize,
            hooks: Vec<HHOOK>,
        }

        pub fn first_show(handle: impl Fn() -> Option<isize> + 'static, popup: Option<ScreenChanged>) -> FirstShow {
            let id = NEXT.get();
            NEXT.set(id + 1);
            TARGETS.with_borrow_mut(|t| t.push(Target { id, handle: Box::new(handle), popup }));
            // SAFETY: the procedures live as long as the program and are called on this thread only.
            let hooks = unsafe {
                let thread = GetCurrentThreadId();
                [
                    SetWindowsHookExW(WH_CALLWNDPROC, Some(before_message), None, thread),
                    SetWindowsHookExW(WH_CBT, Some(before_change), None, thread),
                ]
            };
            let hooks = hooks
                .into_iter()
                .filter_map(|h| h.inspect_err(|error| tracing::warn!(%error, "A window hook failed")).ok())
                .collect();
            FirstShow { id, hooks }
        }

        impl Drop for FirstShow {
            fn drop(&mut self) {
                for hook in self.hooks.drain(..) {
                    // SAFETY: installed by `first_show` and removed once.
                    let _ = unsafe { UnhookWindowsHookEx(hook) };
                }
                TARGETS.with_borrow_mut(|t| t.retain(|t| t.id != self.id));
            }
        }

        /// `Some` for a window that must not be activated; the popup's screen action inside.
        fn find(window: HWND) -> Option<Option<ScreenChanged>> {
            TARGETS.with(|targets| {
                let targets = targets.try_borrow().ok()?;
                targets.iter().find(|t| (t.handle)() == Some(window.0 as isize)).map(|t| t.popup.clone())
            })
        }

        /// SAFETY: a WH_CALLWNDPROC hook; Windows passes a valid `CWPSTRUCT`.
        unsafe extern "system" fn before_message(code: i32, w: WPARAM, l: LPARAM) -> LRESULT {
            if code >= 0 {
                // SAFETY: see above.
                let message = unsafe { &*(l.0 as *const CWPSTRUCT) };
                if message.message == WM_SHOWWINDOW
                    && message.wParam.0 != 0
                    && let Some(Some(changed)) = find(message.hwnd)
                {
                    keep_popup_style(message.hwnd, changed);
                }
            }
            // SAFETY: passes the unchanged call on.
            unsafe { CallNextHookEx(None, code, w, l) }
        }

        /// SAFETY: a WH_CBT hook; `w` is the window for HCBT_ACTIVATE.
        unsafe extern "system" fn before_change(code: i32, w: WPARAM, l: LPARAM) -> LRESULT {
            if code == HCBT_ACTIVATE as i32 && find(HWND(w.0 as _)).is_some() {
                return LRESULT(1);
            }
            // SAFETY: passes the unchanged call on.
            unsafe { CallNextHookEx(None, code, w, l) }
        }

        fn keep_popup_style(window: HWND, changed: ScreenChanged) {
            let data = Box::into_raw(Box::new(changed));
            // SAFETY: a window of this thread; WM_NCDESTROY, its last message, frees the box.
            if !unsafe { SetWindowSubclass(window, Some(popup_procedure), SUBCLASS_ID, data as usize) }.as_bool() {
                // SAFETY: the subclass was not installed, so nobody else has the pointer.
                drop(unsafe { Box::from_raw(data) });
            }
            if let Err(error) = prepare_popup_window(window.0 as isize) {
                tracing::warn!(error, "The new-mail popup could not be prepared");
            }
        }

        /// The window library writes its own styles again after showing the window; this keeps those of the popup.
        /// SAFETY: called by Windows on the thread of the window with the pointer passed to `SetWindowSubclass`.
        unsafe extern "system" fn popup_procedure(
            window: HWND,
            message: u32,
            w: WPARAM,
            l: LPARAM,
            id: usize,
            data: usize,
        ) -> LRESULT {
            match message {
                WM_MOUSEACTIVATE => return LRESULT(MA_NOACTIVATE as isize),
                WM_STYLECHANGING if w.0 as i32 == GWL_EXSTYLE.0 => {
                    // SAFETY: Windows passes a valid structure that may be changed.
                    let style = unsafe { &mut *(l.0 as *mut STYLESTRUCT) };
                    style.styleNew = (style.styleNew & !WS_EX_APPWINDOW.0) | WS_EX_TOOLWINDOW.0 | WS_EX_NOACTIVATE.0;
                }
                WM_DISPLAYCHANGE | WM_SETTINGCHANGE | WM_DPICHANGED => {
                    // SAFETY: the box lives until WM_NCDESTROY.
                    let changed = unsafe { (*(data as *const ScreenChanged)).clone() };
                    ui::later(move || changed());
                }
                WM_NCDESTROY => {
                    // SAFETY: the subclass is removed first, so this is the last use of the pointer.
                    unsafe {
                        let _ = RemoveWindowSubclass(window, Some(popup_procedure), id);
                        drop(Box::from_raw(data as *mut ScreenChanged));
                    }
                }
                _ => {}
            }
            // SAFETY: passes the message on.
            unsafe { DefSubclassProc(window, message, w, l) }
        }
    }

    #[cfg(not(windows))]
    mod imp {
        use super::*;
        pub struct FirstShow;
        pub fn first_show(_handle: impl Fn() -> Option<isize> + 'static, _popup: Option<ScreenChanged>) -> FirstShow {
            FirstShow
        }
    }

    pub use imp::first_show;
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::strings::{Language, test_language};
    use chrono::{DateTime, TimeDelta, Utc};

    fn now() -> DateTime<Utc> {
        "2026-12-23T08:00:00Z".parse().unwrap()
    }

    fn news(id: AccountId, name: &str, count: usize, listed: usize) -> NewMailDetails {
        let message = |i: usize| NewMailMessage {
            key: MessageKey::new(id, format!("m{i}")),
            sender: format!("Sender {i}"),
            subject: format!("Subject {i}"),
            received_utc: Some(now() - TimeDelta::minutes(i as i64)),
        };
        NewMailDetails {
            account_id: id,
            account_name: name.into(),
            account_color: Some("#1565C0".into()),
            message_count: count,
            messages: (0..listed).map(message).collect(),
            details_hidden: false,
        }
    }

    fn hidden(id: AccountId, name: &str, count: usize) -> NewMailDetails {
        NewMailDetails { details_hidden: true, ..news(id, name, count, 0) }
    }

    fn content(all: impl IntoIterator<Item = NewMailDetails>) -> Content {
        let mut content = Content::default();
        all.into_iter().for_each(|n| content.add(n, false));
        content
    }

    fn id() -> AccountId {
        AccountId::new_random()
    }

    #[test]
    fn shows_the_newest_five_messages_of_all_accounts_and_the_rest_as_a_count() {
        let _guard = test_language(Language::English);
        let mut work = news(id(), "Work", 3, 3);
        for message in &mut work.messages {
            message.received_utc = message.received_utc.map(|t| t - TimeDelta::seconds(30));
        }
        let content = content([news(id(), "Home", 30, 4), work]);
        assert_eq!(content.title(), count("Popup_Title", 33, &[]));
        assert_eq!(
            content.lines().0.iter().map(|l| l.account.as_str()).collect::<Vec<_>>(),
            ["Home", "Work", "Home", "Work", "Home"]
        );
        assert_eq!(content.more(), count("Notification_More", 28, &[]));
    }

    #[test]
    fn hidden_details_show_only_accounts_and_counts_for_the_whole_popup() {
        let _guard = test_language(Language::English);
        let content = content([news(id(), "Home", 1, 1), hidden(id(), "Work", 7)]);
        let lines = content.lines().0;
        assert_eq!(lines.iter().map(|l| l.heading.as_str()).collect::<Vec<_>>(), ["Home", "Work"]);
        assert!(
            lines
                .iter()
                .all(|l| l.key.is_none() && !format!("{l:?}").contains("Sender") && !format!("{l:?}").contains("Subject"))
        );
        assert_eq!(content.more(), "");
    }

    #[test]
    fn untrusted_texts_are_single_line_and_neutralized() {
        let _guard = test_language(Language::English);
        let mut news = news(id(), "Ho\u{202E}me", 2, 2);
        news.account_color = Some("not a colour".into());
        news.messages[0].sender = "Bank\u{202E}gro.live\r\n".into();
        news.messages[0].subject = format!("Line one\r\nLine\u{7} two\u{200B} \u{2066}x\u{2069}{}", "y".repeat(500));
        news.messages[1].sender = " ".into();
        news.messages[1].subject = "\u{200B}\r\n".into();
        let lines = content([news]).lines().0;
        assert_eq!((lines[0].heading.as_str(), lines[0].account.as_str(), lines[0].color), ("Bankgro.live", "Home", NEUTRAL));
        assert!(lines[0].text.starts_with("Line one Line two xyyy") && lines[0].text.chars().count() <= 201);
        assert_eq!((lines[1].heading.as_str(), lines[1].text.as_str()), (tr("Common_UnknownSender"), tr("Common_NoSubject")));
    }

    #[test]
    fn a_test_popup_never_mixes_with_real_mail() {
        let mut content = content([news(id(), "Real", 1, 1)]);
        content.add(news(id(), "Sample", 2, 2), true);
        assert!(content.is_test && content.accounts.len() == 1);
        content.add(news(id(), "Real", 1, 1), false);
        assert!(!content.is_test && content.accounts.len() == 1 && content.accounts[0].account_name == "Real");
    }

    #[test]
    fn a_removed_account_disappears_and_the_last_one_closes_the_popup() {
        let (home, work) = (id(), id());
        let mut state = Announcements::default();
        assert!(state.announce(news(home, "Home", 2, 2), "", false));
        assert!(state.announce(hidden(work, "Work", 7), "", false));
        assert!(!state.remove_account(id()));
        assert_eq!(state.content.total(), 9);
        assert!(!state.remove_account(work));
        assert!(!state.content.details_hidden() && state.content.total() == 2);
        assert!(state.remove_account(home));
    }

    #[test]
    fn czech_titles_use_the_right_plural() {
        let _guard = test_language(Language::Czech);
        for (count, expected) in [(1, "1 nová zpráva"), (3, "3 nové zprávy"), (5, "5 nových zpráv")] {
            assert_eq!(content([news(id(), "Domů", count, 1)]).title(), expected);
        }
    }

    #[test]
    fn the_display_time_is_limited() {
        assert_eq!((display_time(0), display_time(-5)), (None, None));
        assert_eq!((display_time(10), display_time(i32::MAX)), (Some(Duration::from_secs(10)), Some(Duration::from_secs(3600))));
    }

    struct Fixed(bool);
    impl FullScreenDetector for Fixed {
        fn is_full_screen_active(&self) -> bool {
            self.0
        }
    }
    impl SystemDoNotDisturb for Fixed {
        fn is_supported(&self) -> bool {
            true
        }
        fn is_active(&self) -> bool {
            self.0
        }
    }

    #[test]
    fn each_reason_to_hold_back_can_be_turned_off() {
        let mut state = Announcements::default();
        assert!(state.is_held_back(&Fixed(true), &Fixed(false)) && state.is_held_back(&Fixed(false), &Fixed(true)));
        assert!(!state.is_held_back(&Fixed(false), &Fixed(false)));
        state.settings.notification_popup_respects_full_screen = false;
        assert!(!state.is_held_back(&Fixed(true), &Fixed(false)) && state.is_held_back(&Fixed(false), &Fixed(true)));
        state.settings.notification_popup_respects_system_do_not_disturb = false;
        assert!(!state.is_held_back(&Fixed(true), &Fixed(true)));
    }

    #[test]
    fn held_back_mail_is_summed_up_without_what_was_read_meanwhile() {
        let (home, work) = (id(), id());
        let mut state = Announcements::default();
        assert!(!state.announce(news(home, "Home", 2, 2), "", true));
        assert!(!state.announce(news(work, "Work", 1, 1), "reminder", true));
        let mut later = news(home, "Home", 1, 1);
        later.messages[0] = NewMailMessage {
            key: MessageKey::new(home, "later"),
            received_utc: Some(now() + TimeDelta::minutes(1)),
            subject: "Later".into(),
            sender: "S".into(),
        };
        assert!(!state.announce(later, "mail", true));
        assert_eq!(state.content.total(), 0);

        assert_eq!(state.release(&HashSet::from([MessageKey::new(home, "m0")])), Some("reminder"));
        assert_eq!(
            state.content.lines().0.iter().map(|l| l.text.as_str()).collect::<Vec<_>>(),
            ["Later", "Subject 0", "Subject 1"]
        );
        assert_eq!(state.content.total(), 3);
        assert!(state.held.is_empty() && state.release(&HashSet::new()).is_none());
    }

    #[test]
    fn held_back_mail_is_dropped_when_it_needs_no_popup_any_more() {
        let account = id();
        let reasons: [fn(&mut Announcements, AccountId); 5] = [
            |s, _| s.drop_held(),
            |s, _| {
                s.apply_settings(&GeneralSettings { notification_popup_summary_afterwards: false, ..Default::default() });
            },
            |s, _| {
                s.apply_settings(&GeneralSettings { notifications_enabled: false, ..Default::default() });
            },
            |s, id| {
                s.remove_account(id);
            },
            |s, id| assert_eq!(s.release(&HashSet::from([MessageKey::new(id, "m0")])), None),
        ];
        for reason in reasons {
            let mut state = Announcements::default();
            state.announce(news(account, "Home", 1, 1), "mail", true);
            reason(&mut state, account);
            assert!(state.held.is_empty() && state.content.total() == 0);
        }
        // Without a summary nothing is kept at all.
        let mut state = Announcements::default();
        state.settings.notification_popup_summary_afterwards = false;
        assert!(!state.announce(news(account, "Home", 1, 1), "mail", true) && state.held.is_empty());
    }

    #[test]
    fn details_hidden_meanwhile_stay_hidden_in_the_summary() {
        let mut state = Announcements::default();
        state.announce(news(id(), "Home", 1, 1), "", true);
        state.apply_settings(&GeneralSettings { hide_notification_details: true, ..Default::default() });
        assert!(state.release(&HashSet::new()).is_some());
        assert!(state.content.details_hidden() && state.content.keys().is_empty());
    }

    #[test]
    fn saved_settings_close_a_popup_they_no_longer_allow() {
        for (settings, closes) in [
            (GeneralSettings::default(), false),
            (GeneralSettings { notifications_enabled: false, ..Default::default() }, true),
            (GeneralSettings { notification_popup: NotificationPopupMode::None, ..Default::default() }, true),
            (GeneralSettings { hide_notification_details: true, ..Default::default() }, true),
        ] {
            let mut state = Announcements::default();
            state.announce(news(id(), "Home", 1, 1), "", false);
            assert_eq!(state.apply_settings(&settings), closes);
        }
    }

    #[test]
    fn accounts_checked_together_make_one_sound() {
        let (mut state, start) = (Announcements::default(), Instant::now());
        assert_eq!(state.sound("", start), None);
        assert_eq!(state.sound("reminder", start), Some("reminder"));
        assert_eq!(state.sound("mail", start + Duration::from_secs(1)), None);
        assert_eq!(state.sound("mail", start + SOUND_INTERVAL), Some("mail"));
    }
}
