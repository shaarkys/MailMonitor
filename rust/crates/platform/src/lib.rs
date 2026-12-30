//! Windows integration of the desktop application, independent of the UI toolkit. On other systems every service compiles
//! and reports itself as not supported.
//!
//! Tray, popup and do-not-disturb calls belong on the main thread, which runs the Windows message loop.

pub mod app_icon;
pub mod auto_start;
pub mod do_not_disturb;
pub mod external_launcher;
pub mod installer;
pub mod oauth_browser;
pub mod popup;
pub mod product;
pub mod program_runner;
pub mod shell;
pub mod single_instance;
pub mod sound;
pub mod startup;
pub mod tray;
pub mod tray_click;
pub mod tray_indicator;
pub mod window;

/// NUL-terminated UTF-16 text for Windows calls.
#[cfg(windows)]
fn wide(text: &str) -> Vec<u16> {
    text.encode_utf16().chain(std::iter::once(0)).collect()
}
