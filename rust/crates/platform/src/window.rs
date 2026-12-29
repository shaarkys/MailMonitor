//! Questions about windows on the screen, and the working set of the process. Windows are passed as the integer value of the
//! `HWND`; 0 is no window.

/// Physical pixels; right and bottom are exclusive.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct PixelRect {
    pub left: i32,
    pub top: i32,
    pub right: i32,
    pub bottom: i32,
}

impl PixelRect {
    pub const fn new(left: i32, top: i32, right: i32, bottom: i32) -> Self {
        Self { left, top, right, bottom }
    }

    /// Touching edges do not overlap.
    pub fn overlaps(&self, other: &Self) -> bool {
        self.right.min(other.right) > self.left.max(other.left) && self.bottom.min(other.bottom) > self.top.max(other.top)
    }
}

/// Tells whether a popup would disturb a full-screen application or a presentation.
pub trait FullScreenDetector {
    fn is_full_screen_active(&self) -> bool;
}

/// Asks the Windows shell. On other systems, and when the shell cannot answer, nothing is reported as full screen.
pub struct ShellFullScreenDetector;

impl FullScreenDetector for ShellFullScreenDetector {
    fn is_full_screen_active(&self) -> bool {
        #[cfg(windows)]
        {
            // SAFETY: the call has no parameters besides the result, which the binding owns.
            unsafe { windows::Win32::UI::Shell::SHQueryUserNotificationState() }.is_ok_and(|state| is_full_screen_state(state.0))
        }
        #[cfg(not(windows))]
        false
    }
}

/// `QUERY_USER_NOTIFICATION_STATE`: 2 = full-screen application or presentation settings, 3 = Direct3D full screen,
/// 4 = presentation mode.
#[cfg(any(windows, test))]
fn is_full_screen_state(state: i32) -> bool {
    matches!(state, 2..=4)
}

/// Another program's window lies over this one. The active state cannot answer that for a tray click: the click itself (or
/// opening the tray overflow area before it) has already deactivated the window.
pub fn is_covered_by_another_program(window: isize) -> bool {
    #[cfg(windows)]
    {
        native::is_covered_by_another_program(window)
    }
    #[cfg(not(windows))]
    {
        let _ = window;
        false
    }
}

/// The window the user works in belongs to the same process as `window`.
pub fn is_foreground_process_window(window: isize) -> bool {
    #[cfg(windows)]
    {
        native::is_foreground_process_window(window)
    }
    #[cfg(not(windows))]
    {
        let _ = window;
        false
    }
}

/// Gives memory pages the process does not use at the moment back to Windows (after hiding into the tray). They are read back
/// when needed, so do not call it regularly. False when nothing was done.
pub fn trim_working_set() -> bool {
    #[cfg(windows)]
    {
        use windows::Win32::System::Threading::{GetCurrentProcess, SetProcessWorkingSetSize};
        // SAFETY: the pseudo handle is always valid; the maximum value for both sizes asks for trimming only.
        unsafe { SetProcessWorkingSetSize(GetCurrentProcess(), usize::MAX, usize::MAX) }.is_ok()
    }
    #[cfg(not(windows))]
    false
}

#[cfg(windows)]
mod native {
    use super::PixelRect;
    use windows::Win32::{
        Foundation::{HWND, RECT},
        Graphics::Dwm::{DWMWA_CLOAKED, DWMWA_EXTENDED_FRAME_BOUNDS, DWMWINDOWATTRIBUTE, DwmGetWindowAttribute},
        UI::WindowsAndMessaging::{
            GW_HWNDPREV, GWL_EXSTYLE, GetForegroundWindow, GetWindow, GetWindowLongPtrW, GetWindowThreadProcessId, IsIconic,
            IsWindowVisible, WS_EX_NOACTIVATE, WS_EX_TOPMOST, WS_EX_TRANSPARENT,
        },
    };

    /// Topmost: taskbar, tray overflow and always-on-top tools, which activating our window would not uncover either.
    /// Transparent and no-activate: overlays the user does not work in.
    const IGNORED_EXTENDED_STYLES: u32 = WS_EX_TOPMOST.0 | WS_EX_TRANSPARENT.0 | WS_EX_NOACTIVATE.0;

    /// The order can change during the walk; never loop without an end.
    const MAX_WINDOWS: usize = 2000;

    pub fn is_covered_by_another_program(window: isize) -> bool {
        let window = HWND(window as _);
        let Some(bounds) = bounds(window) else {
            return false;
        };
        let own_process = std::process::id();
        // SAFETY: a window that no longer exists only makes the call fail, which ends the walk.
        std::iter::successors(Some(window), |w| unsafe { GetWindow(*w, GW_HWNDPREV) }.ok()).skip(1).take(MAX_WINDOWS).any(
            |above| {
                // SAFETY: these calls only read the state of a window and fail for one that no longer exists.
                let is_candidate = unsafe {
                    IsWindowVisible(above).as_bool()
                        && !IsIconic(above).as_bool()
                        && GetWindowLongPtrW(above, GWL_EXSTYLE) as u32 & IGNORED_EXTENDED_STYLES == 0
                };
                is_candidate
                    && process_of(above).is_some_and(|process| process != own_process)
                    && !is_cloaked(above)
                    && self::bounds(above).is_some_and(|other| bounds.overlaps(&other))
            },
        )
    }

    pub fn is_foreground_process_window(window: isize) -> bool {
        // SAFETY: the call has no parameters.
        let foreground = unsafe { GetForegroundWindow() };
        process_of(HWND(window as _)).is_some_and(|process| process_of(foreground) == Some(process))
    }

    fn process_of(window: HWND) -> Option<u32> {
        let mut process = 0;
        // SAFETY: `process` is valid for the call; an invalid window gives 0.
        (unsafe { GetWindowThreadProcessId(window, Some(&mut process)) } != 0).then_some(process)
    }

    /// The visible frame, without the invisible resize borders that make snapped neighbours overlap.
    fn bounds(window: HWND) -> Option<PixelRect> {
        attribute::<RECT>(window, DWMWA_EXTENDED_FRAME_BOUNDS).map(|r| PixelRect::new(r.left, r.top, r.right, r.bottom))
    }

    /// Suspended Store apps and windows on other virtual desktops count as visible but are cloaked.
    fn is_cloaked(window: HWND) -> bool {
        attribute::<u32>(window, DWMWA_CLOAKED).is_some_and(|cloaked| cloaked != 0)
    }

    /// `T` must be the plain data type documented for `attribute`; only used with `RECT` and `u32`.
    fn attribute<T: Default>(window: HWND, attribute: DWMWINDOWATTRIBUTE) -> Option<T> {
        if window.is_invalid() {
            return None;
        }
        let mut value = T::default();
        // SAFETY: pointer and size describe `value`, which has the type of the attribute.
        unsafe { DwmGetWindowAttribute(window, attribute, (&raw mut value).cast(), size_of::<T>() as u32) }.ok()?;
        Some(value)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn windows_side_by_side_do_not_cover_each_other() {
        let left = PixelRect::new(0, 0, 100, 100);
        assert!(!left.overlaps(&PixelRect::new(100, 0, 200, 100)));
        assert!(!left.overlaps(&PixelRect::new(0, 100, 100, 200)));
        assert!(left.overlaps(&PixelRect::new(99, 99, 200, 200)));
        assert!(left.overlaps(&PixelRect::new(10, 10, 20, 20)));
    }

    #[test]
    fn shell_states_are_mapped() {
        for (state, full_screen) in [
            (1, false), // not present
            (2, true),  // busy: full-screen application
            (3, true),  // Direct3D full screen
            (4, true),  // presentation
            (5, false), // accepts notifications
            (6, false), // quiet time
            (7, false), // store application
        ] {
            assert_eq!(full_screen, is_full_screen_state(state));
        }
    }

    #[test]
    fn the_real_queries_work_without_a_window() {
        assert!(!is_covered_by_another_program(0));
        assert!(!is_foreground_process_window(0));
        let _ = ShellFullScreenDetector.is_full_screen_active();
        assert_eq!(cfg!(windows), trim_working_set());
    }

    #[cfg(windows)]
    #[test]
    fn the_real_queries_work_with_the_foreground_window() {
        use windows::Win32::UI::WindowsAndMessaging::GetForegroundWindow;
        // SAFETY: the call has no parameters.
        let foreground = unsafe { GetForegroundWindow() }.0 as isize;
        let _ = is_covered_by_another_program(foreground);
        let _ = is_foreground_process_window(foreground);
    }
}
