//! Helpers for the borderless new-mail popup: it stays on top, never takes the focus and sits in the bottom-right corner of the
//! primary screen's work area.
use crate::window::PixelRect;

/// Distance from the edges of the work area (device-independent units).
pub const SCREEN_MARGIN: f64 = 12.0;

/// Top-left corner (physical pixels) of a window of `size` (device-independent units) in the bottom-right corner of
/// `work_area`. A window larger than the area starts at its top-left corner. `scaling` is DPI / 96.
pub fn bottom_right(work_area: PixelRect, scaling: f64, size: (f64, f64)) -> (i32, i32) {
    let margin = (SCREEN_MARGIN * scaling).round_ties_even() as i32;
    let x = work_area.right - margin - (size.0 * scaling).ceil() as i32;
    let y = work_area.bottom - margin - (size.1 * scaling).ceil() as i32;
    (x.max(work_area.left), y.max(work_area.top))
}

/// Work area and scaling of the primary screen; `None` when the system cannot tell.
pub fn primary_work_area() -> Option<(PixelRect, f64)> {
    #[cfg(windows)]
    {
        use windows::Win32::{
            Foundation::POINT,
            Graphics::Gdi::{GetMonitorInfoW, MONITOR_DEFAULTTOPRIMARY, MONITORINFO, MonitorFromPoint},
            UI::HiDpi::{GetDpiForMonitor, MDT_EFFECTIVE_DPI},
        };
        let mut info = MONITORINFO { cbSize: size_of::<MONITORINFO>() as u32, ..Default::default() };
        let (mut dpi_x, mut dpi_y) = (0, 0);
        // SAFETY: all pointers are valid for the calls and the size field of `info` is set. The primary monitor contains the
        // origin.
        unsafe {
            let monitor = MonitorFromPoint(POINT { x: 0, y: 0 }, MONITOR_DEFAULTTOPRIMARY);
            GetMonitorInfoW(monitor, &mut info).ok().ok()?;
            GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, &mut dpi_x, &mut dpi_y).ok()?;
        }
        let area = info.rcWork;
        Some((PixelRect::new(area.left, area.top, area.right, area.bottom), f64::from(dpi_x) / 96.0))
    }
    #[cfg(not(windows))]
    None
}

/// Where a popup of `size` (device-independent units) belongs now, in physical pixels.
pub fn popup_position(size: (f64, f64)) -> Option<(i32, i32)> {
    primary_work_area().map(|(area, scaling)| bottom_right(area, scaling, size))
}

/// Makes a window topmost and a no-activate tool window: a click does not take the keyboard focus from the current
/// application, and the window is neither in the taskbar nor in Alt+Tab. Windows 11 also rounds its corners. Call it before the
/// window is shown for the first time.
pub fn prepare_popup_window(window: isize) -> Result<(), String> {
    #[cfg(windows)]
    {
        use windows::Win32::{
            Foundation::HWND,
            Graphics::Dwm::{DWMWA_WINDOW_CORNER_PREFERENCE, DWMWCP_ROUND, DwmSetWindowAttribute},
            UI::WindowsAndMessaging::{
                GWL_EXSTYLE, GetWindowLongPtrW, HWND_TOPMOST, IsWindow, SWP_FRAMECHANGED, SWP_NOACTIVATE, SWP_NOMOVE, SWP_NOSIZE,
                SetWindowLongPtrW, SetWindowPos,
            },
        };
        let window = HWND(window as _);
        // SAFETY: the calls check the handle themselves; pointer and size of the attribute describe `corner`.
        unsafe {
            if !IsWindow(Some(window)).as_bool() {
                return Err("The popup window does not exist.".into());
            }
            let style = popup_extended_style(GetWindowLongPtrW(window, GWL_EXSTYLE) as u32);
            SetWindowLongPtrW(window, GWL_EXSTYLE, style as isize);
            let corner = DWMWCP_ROUND;
            // Not supported on Windows 10, where windows have square corners.
            let _ = DwmSetWindowAttribute(
                window,
                DWMWA_WINDOW_CORNER_PREFERENCE,
                (&raw const corner).cast(),
                size_of_val(&corner) as u32,
            );
            let flags = SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_FRAMECHANGED;
            SetWindowPos(window, Some(HWND_TOPMOST), 0, 0, 0, 0, flags)
                .map_err(|error| format!("The popup window cannot be kept on top ({:#010x}).", error.code().0))
        }
    }
    #[cfg(not(windows))]
    {
        let _ = window;
        Err("Popup windows are not supported on this platform.".into())
    }
}

#[cfg(windows)]
fn popup_extended_style(style: u32) -> u32 {
    use windows::Win32::UI::WindowsAndMessaging::{WS_EX_APPWINDOW, WS_EX_NOACTIVATE, WS_EX_TOOLWINDOW};
    (style & !WS_EX_APPWINDOW.0) | WS_EX_TOOLWINDOW.0 | WS_EX_NOACTIVATE.0
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn position_respects_the_work_area_and_scaling() {
        let area = PixelRect::new(0, 0, 1920, 1040);
        assert_eq!((1920 - 12 - 360, 1040 - 12 - 200), bottom_right(area, 1.0, (360.0, 200.0)));
        assert_eq!((1920 - 18 - 540, 1040 - 18 - 300), bottom_right(area, 1.5, (360.0, 200.0)));
    }

    #[test]
    fn position_works_on_a_shifted_screen_and_never_leaves_a_small_one() {
        assert_eq!((-1920 + 1548, 60 + 828), bottom_right(PixelRect::new(-1920, 60, 0, 1100), 1.0, (360.0, 200.0)));
        assert_eq!((5, 7), bottom_right(PixelRect::new(5, 7, 305, 107), 1.0, (360.0, 200.0)));
    }

    #[test]
    fn the_real_position_is_in_the_work_area() {
        if let Some((area, scaling)) = primary_work_area() {
            assert!(scaling >= 1.0);
            let (x, y) = popup_position((360.0, 200.0)).unwrap();
            assert!((area.left..area.right).contains(&x) && (area.top..area.bottom).contains(&y));
        }
    }

    #[test]
    fn a_missing_window_is_an_error() {
        assert!(prepare_popup_window(0).is_err());
    }

    #[cfg(windows)]
    #[test]
    fn a_hidden_window_becomes_a_topmost_no_activate_tool_window() {
        use windows::{
            Win32::UI::WindowsAndMessaging::{
                CreateWindowExW, DestroyWindow, GWL_EXSTYLE, GetWindowLongPtrW, WS_EX_APPWINDOW, WS_EX_NOACTIVATE,
                WS_EX_TOOLWINDOW, WS_EX_TOPMOST, WS_POPUP,
            },
            core::w,
        };
        // SAFETY: a never shown window of a system class, used and destroyed on this thread only.
        unsafe {
            let window =
                CreateWindowExW(WS_EX_APPWINDOW, w!("STATIC"), w!(""), WS_POPUP, 0, 0, 10, 10, None, None, None, None).unwrap();
            let result = prepare_popup_window(window.0 as isize);
            let style = GetWindowLongPtrW(window, GWL_EXSTYLE) as u32;
            DestroyWindow(window).unwrap();
            assert_eq!(Ok(()), result);
            let expected = WS_EX_TOPMOST.0 | WS_EX_TOOLWINDOW.0 | WS_EX_NOACTIVATE.0;
            assert_eq!(expected, style & (expected | WS_EX_APPWINDOW.0));
        }
    }
}
