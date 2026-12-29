//! Glue between Slint and the application: tasks on the UI thread, delayed actions, texts and theme of a new window.

use mailmonitor_core::configuration::{GeneralSettings, ThemePreference};
use slint::{ComponentHandle, ModelRc, SharedString, Timer, TimerMode, VecModel, language::ColorScheme};
use std::{future::Future, rc::Rc, time::Duration};

slint::include_modules!();

/// Runs a task on the UI thread. The thread has entered the Tokio runtime (see `main`), so the task may await services directly.
pub fn spawn(task: impl Future<Output = ()> + 'static) {
    if let Err(error) = slint::spawn_local(task) {
        tracing::error!(%error, "A user interface task could not be started");
    }
}

/// Runs an action on the UI thread; it is dropped when the event loop has ended.
pub fn post(action: impl FnOnce() + Send + 'static) {
    let _ = slint::invoke_from_event_loop(action);
}

/// Runs an action on the UI thread after the current event has been handled.
pub fn later(action: impl FnOnce() + 'static) {
    Timer::single_shot(Duration::ZERO, action);
}

/// Runs an action once the native window exists: the event loop creates it only after `show` has returned. `window` returns
/// nothing when the window is gone.
pub fn when_native<W: 'static>(
    window: impl Fn() -> Option<W> + 'static,
    handle: impl Fn(&W) -> Option<isize> + 'static,
    action: impl FnOnce(W, isize) + 'static,
) {
    spawn(async move {
        for _ in 0..200 {
            let Some(window) = window() else { return };
            if let Some(handle) = handle(&window) {
                return action(window, handle);
            }
            drop(window);
            tokio::time::sleep(Duration::from_millis(5)).await;
        }
    });
}

pub fn model<T: Clone + 'static>(items: Vec<T>) -> ModelRc<T> {
    ModelRc::from(Rc::new(VecModel::from(items)))
}

pub fn texts<S: Into<SharedString>>(items: impl IntoIterator<Item = S>) -> ModelRc<SharedString> {
    model(items.into_iter().map(Into::into).collect())
}

/// `#RRGGBB` (as stored in the settings) to a colour.
pub fn color(hex: &str) -> Option<slint::Color> {
    let hex = mailmonitor_core::accounts::palette::normalize(Some(hex))?;
    let value = u32::from_str_radix(&hex[1..], 16).ok()?;
    Some(slint::Color::from_rgb_u8((value >> 16) as u8, (value >> 8) as u8, value as u8))
}

/// Runs only the last of several actions that follow each other faster than the delay.
#[derive(Default)]
pub struct Debouncer(Timer);

impl Debouncer {
    pub fn run(&self, delay: Duration, action: impl FnOnce() + 'static) {
        let mut action = Some(action);
        self.0.start(TimerMode::SingleShot, delay, move || {
            if let Some(action) = action.take() {
                action();
            }
        });
    }
    pub fn cancel(&self) {
        self.0.stop();
    }
    pub fn is_pending(&self) -> bool {
        self.0.running()
    }
}

pub fn color_scheme(general: &GeneralSettings) -> ColorScheme {
    match general.theme {
        ThemePreference::Light => ColorScheme::Light,
        ThemePreference::Dark => ColorScheme::Dark,
        ThemePreference::System => ColorScheme::Unknown,
    }
}

/// Texts, theme and density: the globals of every window are separate, so each new window needs this once.
pub trait AppWindowExt: ComponentHandle {
    fn prepare(&self, general: &GeneralSettings);
    fn apply_theme(&self, general: &GeneralSettings);
}

/// Implements `AppWindowExt` for window components; every window module calls it for its own windows.
macro_rules! app_windows {
    ($($window:ty),* $(,)?) => {$(
        impl $crate::ui::AppWindowExt for $window {
            fn prepare(&self, general: &mailmonitor_core::configuration::GeneralSettings) {
                use slint::ComponentHandle as _;
                let texts = self.global::<$crate::ui::Tr>();
                texts.on_t(|key| $crate::strings::without_access_key($crate::strings::tr(&key)).into());
                texts.on_f(|key, argument| $crate::strings::format(&$crate::strings::without_access_key($crate::strings::tr(&key)), &[&argument]).into());
                self.apply_theme(general);
            }
            fn apply_theme(&self, general: &mailmonitor_core::configuration::GeneralSettings) {
                use slint::ComponentHandle as _;
                self.global::<$crate::ui::Palette>().set_color_scheme($crate::ui::color_scheme(general));
                let theme = self.global::<$crate::ui::Theme>();
                theme.set_compact(general.compact_mode);
            }
        }
    )*};
}

pub(crate) use app_windows;

app_windows!(MainWindow, MessageDialog, TextViewer);
