//! What a click on the tray icon does with the main window.
use std::time::{Duration, Instant};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum TrayClickAction {
    /// Second click of a double-click: it must not undo the first one.
    None,
    Show,
    Hide,
}

/// The default Windows double-click time.
pub const DOUBLE_CLICK_TIME: Duration = Duration::from_millis(500);

/// Decides whether a click shows the main window or puts it back into the tray. The window is hidden only when the user can
/// see it: a hidden, minimized or covered window is brought to the front instead.
#[derive(Debug, Default)]
pub struct TrayClickToggle {
    last_handled: Option<Instant>,
}

impl TrayClickToggle {
    /// * `is_open` - the window is shown and not minimized.
    /// * `has_owned_windows` - Settings, a dialog or another window of the main window is open. Hiding the main window would
    ///   take it along, possibly with unsaved changes.
    /// * `is_covered` - asked only when the answer matters, see [`crate::window::is_covered_by_another_program`].
    pub fn on_click(
        &mut self,
        now: Instant,
        is_open: bool,
        has_owned_windows: bool,
        is_covered: impl FnOnce() -> bool,
    ) -> TrayClickAction {
        if self.last_handled.is_some_and(|last| now.saturating_duration_since(last) < DOUBLE_CLICK_TIME) {
            return TrayClickAction::None;
        }
        self.last_handled = Some(now);
        if is_open && !has_owned_windows && !is_covered() { TrayClickAction::Hide } else { TrayClickAction::Show }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_click_hides_only_a_window_the_user_can_see() {
        for (is_open, has_owned_windows, is_covered, expected) in [
            (true, false, false, TrayClickAction::Hide),
            (true, false, true, TrayClickAction::Show), // behind another program: bring it to the front
            (true, true, false, TrayClickAction::Show), // Settings or a dialog is open
            (false, false, false, TrayClickAction::Show), // in the tray or minimized
        ] {
            let action = TrayClickToggle::default().on_click(Instant::now(), is_open, has_owned_windows, || is_covered);
            assert_eq!(expected, action);
        }
    }

    #[test]
    fn a_double_click_acts_once_and_a_later_click_toggles_back() {
        let mut toggle = TrayClickToggle::default();
        let start = Instant::now();
        let at = |ms| start + Duration::from_millis(ms);
        assert_eq!(TrayClickAction::Show, toggle.on_click(at(0), false, false, || false));
        assert_eq!(TrayClickAction::None, toggle.on_click(at(200), true, false, || false));
        assert_eq!(TrayClickAction::Hide, toggle.on_click(at(500), true, false, || false));
    }
}
