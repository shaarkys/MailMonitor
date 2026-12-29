//! Autostart through the current user's Run entry: the quoted path of the running executable, plus
//! [`MINIMIZED_ARGUMENT`](crate::startup::MINIMIZED_ARGUMENT) when it should start in the tray.
use crate::startup::{MINIMIZED_ARGUMENT, StartupOptions};
use mailmonitor_core::platform::{AutoStartService, AutoStartState, AutoStartStatus};

/// The per-user autostart entries of Windows (abstracted for tests).
pub trait AutoStartRegistry: Send + Sync {
    /// The command registered under `name`.
    fn read_command(&self, name: &str) -> Result<Option<String>, String>;
    fn write_command(&self, name: &str, command: &str) -> Result<(), String>;
    /// A missing entry is no error.
    fn delete_command(&self, name: &str) -> Result<(), String>;
    /// The binary value Windows keeps when the entry was switched in Task Manager or Settings > Startup apps. It is only
    /// read: the user's choice there is never overridden.
    fn read_approval(&self, name: &str) -> Result<Option<Vec<u8>>, String>;
}

/// Autostart where it is not available (other operating systems, a host that is not the application itself).
pub struct UnsupportedAutoStart;

impl AutoStartService for UnsupportedAutoStart {
    fn is_supported(&self) -> bool {
        false
    }
    fn status(&self) -> Result<AutoStartStatus, String> {
        Ok(AutoStartStatus::default())
    }
    fn set_enabled(&self, _enabled: bool, _start_minimized: bool) -> Result<AutoStartStatus, String> {
        Err("Autostart is not supported on this platform.".into())
    }
    fn repair(&self) -> Result<bool, String> {
        Ok(false)
    }
}

/// Windows ignores longer commands of a Run entry (documented limit, UTF-16 units).
pub const MAX_COMMAND_LENGTH: usize = 260;

/// The entry is written only when the user changes the option, or by `repair`, which never runs for a developer build.
/// The calls are quick registry I/O; run them off the UI thread.
pub struct WindowsAutoStart<R> {
    registry: R,
    entry_name: String,
    executable: String,
    is_developer_build: bool,
    file_exists: Box<dyn Fn(&str) -> bool + Send + Sync>,
}

/// The service for the running process. Supported only on Windows and only when the process is the application's own
/// executable: under a test host the path to register would be wrong.
pub fn create(entry_name: &str) -> Box<dyn AutoStartService> {
    #[cfg(windows)]
    if let Some(executable) = std::env::current_exe()
        .ok()
        .filter(|path| path.file_stem().is_some_and(|stem| stem.eq_ignore_ascii_case(crate::product::PRODUCT_NAME)))
        && let Some(executable) = executable.to_str()
    {
        return Box::new(WindowsAutoStart::new(
            WindowsRegistry::default(),
            entry_name,
            executable,
            is_developer_build(executable),
            |path| std::path::Path::new(path).is_file(),
        ));
    }
    let _ = entry_name;
    Box::new(UnsupportedAutoStart)
}

impl<R: AutoStartRegistry> WindowsAutoStart<R> {
    pub fn new(
        registry: R,
        entry_name: &str,
        executable: &str,
        is_developer_build: bool,
        file_exists: impl Fn(&str) -> bool + Send + Sync + 'static,
    ) -> Self {
        Self {
            registry,
            entry_name: entry_name.to_owned(),
            executable: executable.to_owned(),
            is_developer_build,
            file_exists: Box::new(file_exists),
        }
    }

    fn registered(&self) -> Result<Option<RegisteredCommand>, String> {
        Ok(self.registry.read_command(&self.entry_name)?.as_deref().and_then(parse_command))
    }
}

impl<R: AutoStartRegistry> AutoStartService for WindowsAutoStart<R> {
    fn is_supported(&self) -> bool {
        true
    }

    fn status(&self) -> Result<AutoStartStatus, String> {
        let Some(registered) = self.registered()? else {
            return Ok(AutoStartStatus::default());
        };
        let state = if registered.executable.to_lowercase() != self.executable.to_lowercase() {
            AutoStartState::OtherExecutable
        } else if is_disabled_by_system(self.registry.read_approval(&self.entry_name)?.as_deref()) {
            AutoStartState::DisabledBySystem
        } else {
            AutoStartState::On
        };
        Ok(AutoStartStatus {
            state,
            starts_minimized: registered.starts_minimized,
            registered_executable: Some(registered.executable),
        })
    }

    fn set_enabled(&self, enabled: bool, start_minimized: bool) -> Result<AutoStartStatus, String> {
        if enabled {
            let command = build_command(&self.executable, start_minimized);
            if is_too_long(&command) {
                return Err("The path of the executable is too long for an autostart entry.".into());
            }
            self.registry.write_command(&self.entry_name, &command)?;
        } else {
            self.registry.delete_command(&self.entry_name)?;
        }
        let status = self.status()?;
        tracing::info!(requested = enabled, state = ?status.state, "Autostart changed");
        Ok(status)
    }

    fn repair(&self) -> Result<bool, String> {
        if self.is_developer_build {
            return Ok(false);
        }
        let Some(registered) = self.registered()?.filter(|r| !(self.file_exists)(&r.executable)) else {
            return Ok(false);
        };
        let command = build_command(&self.executable, registered.starts_minimized);
        if is_too_long(&command) {
            return Ok(false);
        }
        self.registry.write_command(&self.entry_name, &command)?;
        tracing::info!("The autostart entry pointed to a missing executable and was repaired");
        Ok(true)
    }
}

fn is_too_long(command: &str) -> bool {
    command.encode_utf16().count() > MAX_COMMAND_LENGTH
}

fn build_command(executable: &str, start_minimized: bool) -> String {
    if start_minimized { format!("\"{executable}\" {MINIMIZED_ARGUMENT}") } else { format!("\"{executable}\"") }
}

#[derive(Debug, PartialEq, Eq)]
struct RegisteredCommand {
    executable: String,
    starts_minimized: bool,
}

/// Splits a Run command into the executable and its minimized option; `None` when there is no executable.
fn parse_command(command: &str) -> Option<RegisteredCommand> {
    let text = command.trim();
    let (executable, arguments) = if let Some(quoted) = text.strip_prefix('"') {
        quoted.split_once('"')?
    } else {
        // Entries of this application are always quoted; an unquoted one was written by hand.
        text.split_at(text.to_ascii_lowercase().find(".exe").map_or(text.len(), |at| at + 4))
    };
    (!executable.trim().is_empty()).then(|| RegisteredCommand {
        executable: executable.to_owned(),
        starts_minimized: StartupOptions::parse(arguments.split(' ').filter(|a| !a.is_empty())).start_minimized,
    })
}

/// The first byte of a StartupApproved value is even (2, 6) for an enabled and odd (3, 7) for a disabled entry. The format is
/// not documented; a missing or empty value means enabled.
fn is_disabled_by_system(approval: Option<&[u8]>) -> bool {
    approval.and_then(<[u8]>::first).is_some_and(|flags| flags & 1 == 1)
}

/// A debug build, or an executable in a build output folder.
#[cfg(windows)]
fn is_developer_build(executable: &str) -> bool {
    cfg!(debug_assertions) || is_build_output_path(executable)
}

/// `bin` and `obj` (.NET) or `target` (Cargo) is one of the folders.
#[cfg(any(windows, test))]
fn is_build_output_path(executable: &str) -> bool {
    let mut folders = executable.split(['\\', '/']).rev().skip(1);
    folders.any(|folder| ["bin", "obj", "target"].iter().any(|name| folder.eq_ignore_ascii_case(name)))
}

#[cfg(windows)]
pub use registry::WindowsRegistry;

#[cfg(windows)]
mod registry {
    use super::AutoStartRegistry;
    use crate::wide;
    use windows::{
        Win32::{
            Foundation::{ERROR_FILE_NOT_FOUND, ERROR_MORE_DATA, ERROR_SUCCESS, ERROR_UNSUPPORTED_TYPE, WIN32_ERROR},
            System::Registry::{
                HKEY_CURRENT_USER, REG_ROUTINE_FLAGS, REG_SZ, RRF_RT_REG_BINARY, RRF_RT_REG_SZ, RegDeleteKeyValueW, RegGetValueW,
                RegSetKeyValueW,
            },
        },
        core::PCWSTR,
    };

    const RUN_KEY: &str = r"Software\Microsoft\Windows\CurrentVersion\Run";
    const APPROVAL_KEY: &str = r"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

    /// The Run and StartupApproved keys of the current user, so no administrator rights are needed. Tests use a throw-away
    /// key instead.
    pub struct WindowsRegistry {
        run_key: Vec<u16>,
        approval_key: Vec<u16>,
    }

    impl Default for WindowsRegistry {
        fn default() -> Self {
            Self::with_keys(RUN_KEY, APPROVAL_KEY)
        }
    }

    impl WindowsRegistry {
        fn with_keys(run_key: &str, approval_key: &str) -> Self {
            Self { run_key: wide(run_key), approval_key: wide(approval_key) }
        }
    }

    impl AutoStartRegistry for WindowsRegistry {
        fn read_command(&self, name: &str) -> Result<Option<String>, String> {
            let Some(bytes) = read(&self.run_key, name, RRF_RT_REG_SZ)? else {
                return Ok(None);
            };
            let units: Vec<u16> = bytes.as_chunks::<2>().0.iter().map(|b| u16::from_le_bytes(*b)).collect();
            let end = units.iter().position(|u| *u == 0).unwrap_or(units.len());
            Ok(Some(String::from_utf16_lossy(&units[..end])))
        }

        fn write_command(&self, name: &str, command: &str) -> Result<(), String> {
            let (name, value) = (wide(name), wide(command));
            // SAFETY: the names are NUL-terminated and the data pointer and byte count describe `value`.
            check(unsafe {
                RegSetKeyValueW(
                    HKEY_CURRENT_USER,
                    PCWSTR(self.run_key.as_ptr()),
                    PCWSTR(name.as_ptr()),
                    REG_SZ.0,
                    Some(value.as_ptr().cast()),
                    size_of_val(value.as_slice()) as u32,
                )
            })
        }

        fn delete_command(&self, name: &str) -> Result<(), String> {
            let name = wide(name);
            // SAFETY: both names are NUL-terminated.
            match unsafe { RegDeleteKeyValueW(HKEY_CURRENT_USER, PCWSTR(self.run_key.as_ptr()), PCWSTR(name.as_ptr())) } {
                ERROR_FILE_NOT_FOUND => Ok(()),
                result => check(result),
            }
        }

        fn read_approval(&self, name: &str) -> Result<Option<Vec<u8>>, String> {
            read(&self.approval_key, name, RRF_RT_REG_BINARY)
        }
    }

    fn check(result: WIN32_ERROR) -> Result<(), String> {
        if result == ERROR_SUCCESS { Ok(()) } else { Err(format!("Registry access failed (error {}).", result.0)) }
    }

    /// `None` when the value is missing or has another type.
    fn read(key: &[u16], name: &str, kind: REG_ROUTINE_FLAGS) -> Result<Option<Vec<u8>>, String> {
        let name = wide(name);
        let mut buffer = vec![0u8; 1024];
        loop {
            let mut size = buffer.len() as u32;
            // SAFETY: the names are NUL-terminated; `size` is the length of `buffer`, which outlives the call.
            let result = unsafe {
                RegGetValueW(
                    HKEY_CURRENT_USER,
                    PCWSTR(key.as_ptr()),
                    PCWSTR(name.as_ptr()),
                    kind,
                    None,
                    Some(buffer.as_mut_ptr().cast()),
                    Some(&mut size),
                )
            };
            match result {
                ERROR_FILE_NOT_FOUND | ERROR_UNSUPPORTED_TYPE => return Ok(None),
                ERROR_MORE_DATA if buffer.len() < 1 << 20 => buffer.resize(buffer.len() * 4, 0),
                _ => {
                    check(result)?;
                    buffer.truncate(size as usize);
                    return Ok(Some(buffer));
                }
            }
        }
    }

    #[cfg(test)]
    mod tests {
        use super::*;
        use windows::Win32::System::Registry::{REG_BINARY, REG_DWORD, RegDeleteTreeW};

        /// A key of this test run only, removed at the end.
        struct ThrowAwayKey(String);
        impl Drop for ThrowAwayKey {
            fn drop(&mut self) {
                let key = wide(&self.0);
                // SAFETY: the name is NUL-terminated and names the key this test created.
                let _ = unsafe { RegDeleteTreeW(HKEY_CURRENT_USER, PCWSTR(key.as_ptr())) };
            }
        }

        fn write_raw(key: &str, name: &str, kind: u32, data: &[u8]) {
            let (key, name) = (wide(key), wide(name));
            // SAFETY: the names are NUL-terminated and pointer and length describe `data`.
            let result = unsafe {
                RegSetKeyValueW(
                    HKEY_CURRENT_USER,
                    PCWSTR(key.as_ptr()),
                    PCWSTR(name.as_ptr()),
                    kind,
                    Some(data.as_ptr().cast()),
                    data.len() as u32,
                )
            };
            assert_eq!(ERROR_SUCCESS, result);
        }

        #[test]
        fn the_registry_is_read_written_and_deleted_on_a_throwaway_key() {
            const ENTRY: &str = "MailMonitorTest";
            let root = ThrowAwayKey(format!(r"Software\MailMonitor.Tests-{}", uuid::Uuid::new_v4().simple()));
            let approved = format!(r"{}\Approved", root.0);
            let registry = WindowsRegistry::with_keys(&format!(r"{}\Run", root.0), &approved);
            assert_eq!(Ok(None), registry.read_command(ENTRY));
            assert_eq!(Ok(None), registry.read_approval(ENTRY));
            registry.delete_command(ENTRY).unwrap(); // nothing there: no error

            registry.write_command(ENTRY, "\"C:\\x.exe\"").unwrap();
            assert_eq!(Ok(Some("\"C:\\x.exe\"".into())), registry.read_command(ENTRY));
            write_raw(&approved, ENTRY, REG_BINARY.0, &[3, 0]);
            assert_eq!(Ok(Some(vec![3, 0])), registry.read_approval(ENTRY));

            let long = format!("\"C:\\{}ž.exe\"", "x".repeat(2000));
            registry.write_command(ENTRY, &long).unwrap();
            assert_eq!(Ok(Some(long)), registry.read_command(ENTRY));

            write_raw(&approved, "Number", REG_DWORD.0, &[1, 0, 0, 0]);
            assert_eq!(Ok(None), registry.read_approval("Number"));

            registry.delete_command(ENTRY).unwrap();
            assert_eq!(Ok(None), registry.read_command(ENTRY));
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::{
        collections::BTreeMap,
        sync::{Arc, Mutex, MutexGuard},
    };

    const ENTRY: &str = "MailMonitorTest";
    const EXECUTABLE: &str = r"C:\Apps\Mail Monitor\MailMonitor.exe";
    const OTHER_EXECUTABLE: &str = r"D:\Old copy\MailMonitor.exe";

    #[derive(Default)]
    struct Entries {
        commands: BTreeMap<String, String>,
        approvals: BTreeMap<String, Vec<u8>>,
        writes: usize,
        failure: bool,
    }

    #[derive(Clone, Default)]
    struct FakeRegistry(Arc<Mutex<Entries>>);
    impl FakeRegistry {
        fn entries(&self) -> MutexGuard<'_, Entries> {
            self.0.lock().unwrap()
        }
        fn checked(&self) -> Result<MutexGuard<'_, Entries>, String> {
            let entries = self.entries();
            if entries.failure { Err("denied".into()) } else { Ok(entries) }
        }
        fn command(&self) -> Option<String> {
            self.entries().commands.get(ENTRY).cloned()
        }
        fn register(&self, command: String) {
            self.entries().commands.insert(ENTRY.into(), command);
        }
    }
    impl AutoStartRegistry for FakeRegistry {
        fn read_command(&self, name: &str) -> Result<Option<String>, String> {
            Ok(self.checked()?.commands.get(name).cloned())
        }
        fn write_command(&self, name: &str, command: &str) -> Result<(), String> {
            let mut entries = self.checked()?;
            entries.writes += 1;
            entries.commands.insert(name.into(), command.into());
            Ok(())
        }
        fn delete_command(&self, name: &str) -> Result<(), String> {
            self.entries().commands.remove(name);
            Ok(())
        }
        fn read_approval(&self, name: &str) -> Result<Option<Vec<u8>>, String> {
            Ok(self.entries().approvals.get(name).cloned())
        }
    }

    fn service(registry: &FakeRegistry) -> WindowsAutoStart<FakeRegistry> {
        WindowsAutoStart::new(registry.clone(), ENTRY, EXECUTABLE, false, |path| path == EXECUTABLE)
    }

    fn status(state: AutoStartState, starts_minimized: bool, executable: &str) -> AutoStartStatus {
        AutoStartStatus { state, starts_minimized, registered_executable: Some(executable.into()) }
    }

    #[test]
    fn enabling_registers_the_quoted_executable() {
        for (minimized, expected) in [(true, format!("\"{EXECUTABLE}\" --minimized")), (false, format!("\"{EXECUTABLE}\""))] {
            let registry = FakeRegistry::default();
            let service = service(&registry);
            assert_eq!(AutoStartState::Off, service.status().unwrap().state);

            let result = service.set_enabled(true, minimized).unwrap();

            assert_eq!(Some(expected), registry.command());
            assert_eq!(status(AutoStartState::On, minimized, EXECUTABLE), result);
            assert_eq!(result, service.status().unwrap());
        }
    }

    #[test]
    fn disabling_removes_only_the_own_entry() {
        let registry = FakeRegistry::default();
        registry.entries().commands.insert("Other".into(), "other.exe".into());
        let service = service(&registry);
        service.set_enabled(true, true).unwrap();

        assert_eq!(AutoStartState::Off, service.set_enabled(false, true).unwrap().state);

        assert_eq!(vec!["Other"], registry.entries().commands.keys().collect::<Vec<_>>());
    }

    #[test]
    fn an_entry_disabled_in_the_task_manager_is_reported_and_not_overridden() {
        let approval = vec![3, 0, 0, 0, 1, 2, 3, 4, 5, 6, 7, 8];
        let registry = FakeRegistry::default();
        registry.entries().approvals.insert(ENTRY.into(), approval.clone());

        assert_eq!(AutoStartState::DisabledBySystem, service(&registry).set_enabled(true, false).unwrap().state);

        assert_eq!(approval, registry.entries().approvals[ENTRY]);
    }

    #[test]
    fn the_approval_value_is_interpreted() {
        for (value, disabled) in [
            (None, false),
            (Some(vec![]), false),
            (Some(vec![2, 0]), false),
            (Some(vec![6, 0]), false),
            (Some(vec![3, 0]), true),
            (Some(vec![7, 0]), true),
        ] {
            assert_eq!(disabled, is_disabled_by_system(value.as_deref()));
        }
    }

    #[test]
    fn another_registered_copy_is_reported() {
        let registry = FakeRegistry::default();
        registry.register(format!("\"{OTHER_EXECUTABLE}\" --minimized"));
        assert_eq!(status(AutoStartState::OtherExecutable, true, OTHER_EXECUTABLE), service(&registry).status().unwrap());
    }

    #[test]
    fn the_own_copy_is_recognized_in_any_case() {
        let registry = FakeRegistry::default();
        registry.register(format!("\"{}\"", EXECUTABLE.to_uppercase()));
        assert_eq!(AutoStartState::On, service(&registry).status().unwrap().state);
    }

    #[test]
    fn repair_only_replaces_an_entry_whose_executable_is_gone() {
        let before = format!("\"{OTHER_EXECUTABLE}\" --minimized");
        for (exists, registered, repaired) in [
            (false, true, true),   // missing executable: repaired
            (true, true, false),   // the other copy still exists: left alone
            (false, false, false), // nothing registered: never created
        ] {
            let registry = FakeRegistry::default();
            if registered {
                registry.register(before.clone());
            }
            let service = WindowsAutoStart::new(registry.clone(), ENTRY, EXECUTABLE, false, move |path| {
                path == EXECUTABLE || (exists && path == OTHER_EXECUTABLE)
            });

            assert_eq!(Ok(repaired), service.repair());

            let expected = if repaired { format!("\"{EXECUTABLE}\" --minimized") } else { before.clone() };
            assert_eq!(registered.then_some(expected), registry.command());
        }
    }

    #[test]
    fn a_developer_build_never_repairs() {
        let registry = FakeRegistry::default();
        registry.register(format!("\"{OTHER_EXECUTABLE}\""));
        let service = WindowsAutoStart::new(registry.clone(), ENTRY, EXECUTABLE, true, |_| false);
        assert_eq!(Ok(false), service.repair());
        assert_eq!(0, registry.entries().writes);
    }

    #[test]
    fn build_output_folders_are_recognized() {
        for (path, expected) in [
            (r"C:\src\app\bin\Debug\net10.0\MailMonitor.exe", true),
            (r"C:\artifacts\BIN\app\release\MailMonitor.exe", true),
            (r"C:\src\rust\target\release\MailMonitor.exe", true),
            (r"C:\Apps\Binary\MailMonitor.exe", false),
            (r"C:\Apps\bin", false),
        ] {
            assert_eq!(expected, is_build_output_path(path), "{path}");
        }
    }

    #[test]
    fn commands_are_parsed() {
        for (command, expected) in [
            ("", None),
            ("  ", None),
            ("\"\"", None),
            ("\"C:\\never closed", None),
            ("\"C:\\a b\\x.exe\" --MINIMIZED", Some((r"C:\a b\x.exe", true))),
            ("C:\\a b\\x.exe --minimized", Some((r"C:\a b\x.exe", true))),
            ("\"C:\\--minimized\\x.exe\"", Some((r"C:\--minimized\x.exe", false))),
        ] {
            let expected = expected
                .map(|(executable, starts_minimized)| RegisteredCommand { executable: executable.into(), starts_minimized });
            assert_eq!(expected, parse_command(command));
        }
    }

    #[test]
    fn a_command_windows_would_ignore_is_refused() {
        let registry = FakeRegistry::default();
        let executable = format!("C:\\{}.exe", "x".repeat(300));
        let service = WindowsAutoStart::new(registry.clone(), ENTRY, &executable, false, |_| true);
        assert!(service.set_enabled(true, false).unwrap_err().contains("too long"));
        assert_eq!(0, registry.entries().writes);
    }

    #[test]
    fn registry_failures_are_not_hidden() {
        let registry = FakeRegistry::default();
        registry.entries().failure = true;
        assert!(service(&registry).set_enabled(true, false).is_err());
        assert!(service(&registry).status().is_err());
    }

    #[test]
    fn the_test_host_is_not_the_application_so_autostart_is_unsupported() {
        let service = create(ENTRY);
        assert!(!service.is_supported());
        assert_eq!(Ok(false), service.repair());
        assert!(service.set_enabled(true, false).is_err());
    }
}
