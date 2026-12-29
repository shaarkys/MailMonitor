//! Pictures of windows with synthetic data, to look at their layout. Run on demand, without a display or an event loop:
//! `MAILMONITOR_SHOTS=<folder> cargo test -p mailmonitor-desktop pictures -- --ignored`

use crate::ui::AppWindowExt;
use mailmonitor_core::configuration::{GeneralSettings, ThemePreference};
use slint::{
    PhysicalSize, PlatformError,
    platform::{
        Platform, WindowAdapter,
        software_renderer::{MinimalSoftwareWindow, RepaintBufferType},
        update_timers_and_animations,
    },
};
use std::{path::PathBuf, rc::Rc, time::Duration};

struct Headless;

impl Platform for Headless {
    fn create_window_adapter(&self) -> Result<Rc<dyn WindowAdapter>, PlatformError> {
        Ok(MinimalSoftwareWindow::new(RepaintBufferType::NewBuffer))
    }
    fn duration_since_start(&self) -> Duration {
        std::time::SystemTime::UNIX_EPOCH.elapsed().unwrap_or_default()
    }
}

/// Call before the first window of the thread is created.
pub fn prepare() {
    let _ = slint::platform::set_platform(Box::new(Headless));
}

/// Writes `<name>-light.ppm` and `<name>-dark.ppm`.
pub fn take(window: &impl AppWindowExt, name: &str, width: u32, height: u32) {
    let folder = PathBuf::from(std::env::var_os("MAILMONITOR_SHOTS").expect("MAILMONITOR_SHOTS names the folder"));
    window.show().unwrap();
    window.window().set_size(PhysicalSize::new(width, height));
    for (theme, suffix) in [(ThemePreference::Light, "light"), (ThemePreference::Dark, "dark")] {
        window.prepare(&GeneralSettings { theme, ..Default::default() });
        for _ in 0..3 {
            update_timers_and_animations();
            std::thread::sleep(Duration::from_millis(120));
        }
        let picture = window.window().take_snapshot().unwrap();
        let mut file = format!("P6 {} {} 255\n", picture.width(), picture.height()).into_bytes();
        file.extend(picture.as_slice().iter().flat_map(|p| [p.r, p.g, p.b]));
        std::fs::write(folder.join(format!("{name}-{suffix}.ppm")), file).unwrap();
    }
}
