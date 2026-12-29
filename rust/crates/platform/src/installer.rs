//! What the application does when the Velopack installer calls it. Only the uninstall call has an effect: it removes the
//! autostart entry of the copy being uninstalled. There is no update check and no update is ever applied.
#[cfg(any(windows, test))]
use mailmonitor_core::platform::{AutoStartService, AutoStartState};
use std::path::Path;

/// True for a copy installed by the setup program: Velopack keeps its `Update.exe` next to the application folder and the
/// package manifest `sq.version` in it. Both are checked, because a portable copy may lie next to any Update.exe.
pub fn is_installed(application_directory: &Path) -> bool {
    cfg!(windows)
        && application_directory.parent().is_some_and(|parent| parent.join("Update.exe").is_file())
        && application_directory.join("sq.version").is_file()
}

/// The package id given to the installer; Windows groups the taskbar button with the shortcut the installer creates.
#[cfg(windows)]
const APP_USER_MODEL_ID: windows::core::PCWSTR = windows::core::w!("velopack.MailMonitor.App");

/// Whether the installer or uninstaller called: Velopack starts the program with `--veloapp-<event> <version>` and waits for
/// its end.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Hook {
    Uninstall,
    /// Installed, updated or about to be replaced: nothing to do.
    Other,
}

fn parse_hook(args: &[String]) -> Option<Hook> {
    let [event, _version, ..] = args else { return None };
    match event.to_ascii_lowercase().as_str() {
        "--veloapp-uninstall" => Some(Hook::Uninstall),
        "--veloapp-install" | "--veloapp-updated" | "--veloapp-obsolete" => Some(Hook::Other),
        _ => None,
    }
}

/// Handles the calls of the setup program and tells whether this is an installed copy. Must be the first thing in `main`,
/// before logging and the single-instance guard: for a hook call the process ends here. Portable copies and developer builds
/// ignore the arguments.
///
/// The four arguments are answered here instead of by the Velopack library: the library brings a complete updater with an
/// archive reader, which this application never uses.
///
/// `args` without the program name.
pub fn run_hooks(args: &[String]) -> bool {
    let installed =
        std::env::current_exe().ok().and_then(|exe| exe.parent().map(Path::to_owned)).is_some_and(|dir| is_installed(&dir));
    #[cfg(windows)]
    if installed {
        if let Some(hook) = parse_hook(args) {
            if hook == Hook::Uninstall {
                // There is no logger yet and no user interface; a leftover entry just points to a missing file, which
                // Windows ignores.
                remove_own_auto_start(crate::auto_start::create(crate::product::PRODUCT_NAME).as_ref());
            }
            std::process::exit(0);
        }
        // SAFETY: the argument is a static string.
        let _ = unsafe { windows::Win32::UI::Shell::SetCurrentProcessExplicitAppUserModelID(APP_USER_MODEL_ID) };
    }
    installed
}

/// Removes the entry when it starts this copy; an entry of another (for example portable) copy is kept. True when an entry was
/// removed. A failure is no error: it must not stop the uninstallation.
#[cfg(any(windows, test))]
fn remove_own_auto_start(service: &dyn AutoStartService) -> bool {
    service.is_supported()
        && service.status().is_ok_and(|status| matches!(status.state, AutoStartState::On | AutoStartState::DisabledBySystem))
        && service.set_enabled(false, false).is_ok()
}

#[cfg(test)]
mod tests {
    use super::*;
    use mailmonitor_core::platform::AutoStartStatus;
    use std::sync::Mutex;

    struct FakeService {
        supported: bool,
        status: Result<AutoStartState, String>,
        calls: Mutex<Vec<&'static str>>,
    }
    impl FakeService {
        fn new(supported: bool, status: Result<AutoStartState, String>) -> Self {
            Self { supported, status, calls: Mutex::default() }
        }
        fn calls(&self) -> Vec<&'static str> {
            self.calls.lock().unwrap().clone()
        }
    }
    impl AutoStartService for FakeService {
        fn is_supported(&self) -> bool {
            self.supported
        }
        fn status(&self) -> Result<AutoStartStatus, String> {
            self.calls.lock().unwrap().push("status");
            self.status.clone().map(|state| AutoStartStatus { state, ..Default::default() })
        }
        fn set_enabled(&self, enabled: bool, _start_minimized: bool) -> Result<AutoStartStatus, String> {
            self.calls.lock().unwrap().push(if enabled { "enable" } else { "disable" });
            Ok(AutoStartStatus::default())
        }
        fn repair(&self) -> Result<bool, String> {
            unreachable!("uninstalling never repairs")
        }
    }

    #[test]
    fn uninstall_removes_only_the_entry_of_this_copy() {
        for (state, removed) in [
            (AutoStartState::On, true),
            (AutoStartState::DisabledBySystem, true),
            (AutoStartState::Off, false),
            (AutoStartState::OtherExecutable, false),
        ] {
            let service = FakeService::new(true, Ok(state));
            assert_eq!(removed, remove_own_auto_start(&service));
            assert_eq!(if removed { vec!["status", "disable"] } else { vec!["status"] }, service.calls());
        }
    }

    #[test]
    fn uninstall_does_nothing_where_autostart_is_not_supported() {
        let service = FakeService::new(false, Ok(AutoStartState::On));
        assert!(!remove_own_auto_start(&service));
        assert!(service.calls().is_empty());
    }

    #[test]
    fn a_registry_failure_does_not_stop_the_uninstallation() {
        assert!(!remove_own_auto_start(&FakeService::new(true, Err("denied".into()))));
    }

    #[test]
    fn only_a_copy_with_the_updater_and_the_package_manifest_counts_as_installed() {
        let root = std::env::temp_dir().join(format!("mm-hooks-{}", uuid::Uuid::new_v4().simple()));
        let application = root.join("current");
        std::fs::create_dir_all(&application).unwrap();
        let before = is_installed(&application);
        // A portable copy unpacked next to somebody else's Update.exe has no package manifest.
        std::fs::write(root.join("Update.exe"), "").unwrap();
        let without_manifest = is_installed(&application);
        std::fs::write(application.join("sq.version"), "").unwrap();
        let complete = is_installed(&application);
        let with_separator = is_installed(&application.join(""));
        std::fs::remove_dir_all(&root).unwrap();

        assert!(!before);
        assert!(!without_manifest);
        assert_eq!(cfg!(windows), complete);
        assert_eq!(cfg!(windows), with_separator);
    }

    #[test]
    fn installer_calls_are_recognized() {
        let parse = |args: &[&str]| parse_hook(&args.iter().map(|a| (*a).to_owned()).collect::<Vec<_>>());
        assert_eq!(parse(&["--veloapp-uninstall", "1.0.0"]), Some(Hook::Uninstall));
        assert_eq!(parse(&["--VELOAPP-Install", "1.0.0"]), Some(Hook::Other));
        assert_eq!(parse(&["--veloapp-uninstall"]), None);
        assert_eq!(parse(&["--minimized", "--veloapp-uninstall", "1.0.0"]), None);
        assert_eq!(parse(&[]), None);
    }

    #[test]
    fn the_test_host_is_not_an_installed_copy() {
        assert!(!run_hooks(&["--veloapp-uninstall".into(), "1.0.0".into()]));
    }
}
