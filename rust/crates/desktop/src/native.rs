//! Window relations that Slint does not offer: owner, modality and activation.

use slint::Window;

/// Something that Slint does not report about a window.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum WindowEvent {
    Active(bool),
    Minimized,
    /// Windows is signing out or shutting down.
    SessionEnding,
}

#[cfg(windows)]
mod imp {
    use super::*;
    use raw_window_handle::{HasWindowHandle, RawWindowHandle};
    use windows::Win32::{
        Foundation::{HWND, LPARAM, LRESULT, RECT, WPARAM},
        Graphics::Gdi::{MONITOR_DEFAULTTONULL, MonitorFromRect},
        UI::{
            Input::KeyboardAndMouse::EnableWindow,
            Shell::{DefSubclassProc, RemoveWindowSubclass, SetWindowSubclass},
            WindowsAndMessaging::{
                GWLP_HWNDPARENT, GetForegroundWindow, IsIconic, SIZE_MINIMIZED, SW_RESTORE, SetForegroundWindow, SetWindowLongPtrW, ShowWindow,
                WM_ACTIVATE, WM_NCDESTROY, WM_QUERYENDSESSION, WM_SIZE,
            },
        },
    };

    const WATCH_ID: usize = 1;
    type Watcher = Box<dyn Fn(WindowEvent)>;

    /// Reports events of a window until it is destroyed. The action runs on the UI thread after the message was handled.
    pub fn watch(window: isize, action: impl Fn(WindowEvent) + 'static) {
        let watcher: Box<Watcher> = Box::new(Box::new(action));
        let data = Box::into_raw(watcher);
        // SAFETY: the window belongs to this thread. The box stays alive until WM_NCDESTROY, the last message, frees it.
        if !unsafe { SetWindowSubclass(hwnd(window), Some(procedure), WATCH_ID, data as usize) }.as_bool() {
            // SAFETY: the subclass was not installed, so nobody else has the pointer.
            drop(unsafe { Box::from_raw(data) });
        }
    }

    /// SAFETY: called by Windows on the thread of the window with the pointer passed to `SetWindowSubclass`.
    unsafe extern "system" fn procedure(window: HWND, message: u32, w: WPARAM, l: LPARAM, id: usize, data: usize) -> LRESULT {
        if message == WM_NCDESTROY {
            // SAFETY: the subclass is removed first, so this is the last use of the pointer.
            unsafe {
                let _ = RemoveWindowSubclass(window, Some(procedure), id);
                drop(Box::from_raw(data as *mut Watcher));
            }
        } else {
            let event = match message {
                WM_ACTIVATE => Some(WindowEvent::Active(w.0 & 0xFFFF != 0)),
                WM_SIZE if w.0 == SIZE_MINIMIZED as usize => Some(WindowEvent::Minimized),
                WM_QUERYENDSESSION => Some(WindowEvent::SessionEnding),
                _ => None,
            };
            if let Some(event) = event {
                // SAFETY: the box lives until WM_NCDESTROY.
                unsafe { (*(data as *const Watcher))(event) };
            }
        }
        // SAFETY: passes the unchanged message on.
        unsafe { DefSubclassProc(window, message, w, l) }
    }

    /// Whether some monitor shows the title bar area of a window at this place.
    pub fn is_on_screen(x: i32, y: i32) -> bool {
        let probe = RECT { left: x, top: y, right: x.saturating_add(120), bottom: y.saturating_add(40) };
        // SAFETY: the rectangle lives for the duration of the call.
        !unsafe { MonitorFromRect(&probe, MONITOR_DEFAULTTONULL) }.is_invalid()
    }

    /// Native handle; none until the window has been shown.
    pub fn handle(window: &Window) -> Option<isize> {
        let handle = window.window_handle();
        match handle.window_handle().ok()?.as_raw() {
            RawWindowHandle::Win32(raw) => Some(raw.hwnd.get()),
            _ => None,
        }
    }

    fn hwnd(value: isize) -> HWND {
        HWND(value as *mut _)
    }

    pub fn set_owner(window: isize, owner: Option<isize>) {
        // SAFETY: both handles belong to live windows of this thread; an owned window stays above its owner and closes with it.
        unsafe { SetWindowLongPtrW(hwnd(window), GWLP_HWNDPARENT, owner.unwrap_or(0)) };
    }

    pub fn set_enabled(window: isize, enabled: bool) {
        // SAFETY: changes only the input state of a window of this thread; a stale handle makes the call fail.
        let _ = unsafe { EnableWindow(hwnd(window), enabled) };
    }

    pub fn activate(window: isize) {
        // SAFETY: calls with a window handle of this process; a stale handle makes them fail.
        unsafe {
            if IsIconic(hwnd(window)).as_bool() {
                let _ = ShowWindow(hwnd(window), SW_RESTORE);
            }
            let _ = SetForegroundWindow(hwnd(window));
        }
    }

    pub fn is_foreground(window: isize) -> bool {
        // SAFETY: no arguments.
        unsafe { GetForegroundWindow() == hwnd(window) }
    }
}

#[cfg(not(windows))]
mod imp {
    use super::*;
    pub fn handle(_window: &Window) -> Option<isize> {
        None
    }
    pub fn set_owner(_window: isize, _owner: Option<isize>) {}
    pub fn set_enabled(_window: isize, _enabled: bool) {}
    pub fn activate(_window: isize) {}
    pub fn is_foreground(_window: isize) -> bool {
        false
    }
    pub fn watch(_window: isize, _action: impl Fn(WindowEvent) + 'static) {}
    pub fn is_on_screen(_x: i32, _y: i32) -> bool {
        true
    }
}

pub use imp::*;
