//! Opens web addresses and saved messages with the operating system's default handler.
use mailmonitor_core::platform::ExternalLauncher;
use mailmonitor_security::LinkInspector;
use std::path::Path;
use url::Url;

type Start = Box<dyn Fn(&str) -> Result<(), String> + Send + Sync>;

/// Only http and https addresses that the link inspector does not block and existing `.eml` files are ever passed on. The target
/// is handed over as a whole, never through a command line.
pub struct SystemLauncher {
    start: Start,
}

impl Default for SystemLauncher {
    fn default() -> Self {
        Self::with_start(start)
    }
}

impl SystemLauncher {
    /// `start` replaces the real launch, so that tests open nothing.
    pub(crate) fn with_start(start: impl Fn(&str) -> Result<(), String> + Send + Sync + 'static) -> Self {
        Self { start: Box::new(start) }
    }

    fn launch(&self, target: &str, kind: &str) -> bool {
        match (self.start)(target) {
            Ok(()) => {
                tracing::info!(kind, "Handed over to the operating system");
                true
            }
            Err(error) => {
                tracing::warn!(kind, error, "Opening failed");
                false
            }
        }
    }
}

impl ExternalLauncher for SystemLauncher {
    fn open_url(&self, url: &Url) -> bool {
        let inspection = LinkInspector.inspect(url.as_str(), None);
        match inspection.url.as_ref().filter(|url| inspection.is_openable() && matches!(url.scheme(), "http" | "https")) {
            Some(url) => self.launch(url.as_str(), "url"),
            None => {
                tracing::warn!(scheme = inspection.scheme, risks = ?inspection.risks, "Refused to open a URL");
                false
            }
        }
    }

    fn open_file(&self, path: &Path) -> bool {
        // Only explicitly saved messages are opened; anything else could be an executable.
        let is_message = path.is_absolute() && path.extension().is_some_and(|e| e.eq_ignore_ascii_case("eml")) && path.is_file();
        match path.to_str().filter(|_| is_message) {
            Some(path) => self.launch(path, "file"),
            None => {
                tracing::warn!("Refused to open a file that is not an existing, fully qualified .eml file");
                false
            }
        }
    }
}

/// The shell resolves the default browser or mail handler. Shell extensions need a single-threaded COM apartment, which the
/// calling thread may not have, so the call gets its own thread.
#[cfg(windows)]
fn start(target: &str) -> Result<(), String> {
    let target = crate::wide(target);
    std::thread::Builder::new()
        .name("shell-open".into())
        .spawn(move || shell_execute(&target))
        .map_err(|error| error.kind().to_string())?
        .join()
        .unwrap_or_else(|_| Err("the shell call failed".into()))
}

#[cfg(windows)]
fn shell_execute(target: &[u16]) -> Result<(), String> {
    use windows::{
        Win32::{
            System::Com::{COINIT_APARTMENTTHREADED, COINIT_DISABLE_OLE1DDE, CoInitializeEx, CoUninitialize},
            UI::{
                Shell::{SEE_MASK_FLAG_NO_UI, SEE_MASK_NOASYNC, SHELLEXECUTEINFOW, ShellExecuteExW},
                WindowsAndMessaging::SW_SHOWNORMAL,
            },
        },
        core::PCWSTR,
    };
    let mut info = SHELLEXECUTEINFOW {
        cbSize: size_of::<SHELLEXECUTEINFOW>() as u32,
        fMask: SEE_MASK_NOASYNC | SEE_MASK_FLAG_NO_UI,
        lpFile: PCWSTR(target.as_ptr()),
        nShow: SW_SHOWNORMAL.0,
        ..Default::default()
    };
    // SAFETY: `target` is NUL-terminated and outlives the call, the size field is set, and COM is left as often as it was
    // entered on this thread.
    unsafe {
        let com = CoInitializeEx(None, COINIT_APARTMENTTHREADED | COINIT_DISABLE_OLE1DDE);
        let result = ShellExecuteExW(&mut info);
        if com.is_ok() {
            CoUninitialize();
        }
        // The message of the system could contain the target.
        result.map_err(|error| format!("{:#010x}", error.code().0))
    }
}

#[cfg(not(windows))]
fn start(target: &str) -> Result<(), String> {
    let opener = if cfg!(target_os = "macos") { "open" } else { "xdg-open" };
    std::process::Command::new(opener).arg(target).spawn().map(drop).map_err(|error| error.kind().to_string())
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::{Arc, Mutex};

    fn launcher() -> (SystemLauncher, Arc<Mutex<Vec<String>>>) {
        let started = Arc::new(Mutex::new(Vec::new()));
        let log = started.clone();
        let launcher = SystemLauncher::with_start(move |target| {
            log.lock().unwrap().push(target.to_owned());
            Ok(())
        });
        (launcher, started)
    }

    #[test]
    fn refuses_unsafe_urls() {
        let (launcher, started) = launcher();
        for url in [
            "javascript:alert(1)",
            "mailto:someone@example.test",
            "file:///C:/Windows/System32/calc.exe",
            "ftp://example.test/file",
            "https://user:password@example.test/",
            "https://user@example.test/",
        ] {
            assert!(!launcher.open_url(&Url::parse(url).unwrap()), "{url}");
        }
        let long = format!("https://example.test/{}", "x".repeat(32768));
        assert!(!launcher.open_url(&Url::parse(&long).unwrap()));
        assert!(started.lock().unwrap().is_empty());
    }

    #[test]
    fn opens_https_urls_without_argument_parsing() {
        let (launcher, started) = launcher();
        assert!(launcher.open_url(&Url::parse("https://example.test/path?q=1&x=2").unwrap()));
        assert_eq!(vec!["https://example.test/path?q=1&x=2"], *started.lock().unwrap());
    }

    #[test]
    fn reports_failure_when_the_system_cannot_open_it() {
        let launcher = SystemLauncher::with_start(|_| Err("not found".into()));
        assert!(!launcher.open_url(&Url::parse("https://example.test/").unwrap()));
    }

    #[test]
    fn opens_only_existing_eml_files() {
        let (launcher, started) = launcher();
        let directory = std::env::temp_dir().join(format!("mm-launcher-{}", uuid::Uuid::new_v4().simple()));
        std::fs::create_dir(&directory).unwrap();
        let (eml, exe) = (directory.join("message.eml"), directory.join("payload.exe"));
        std::fs::write(&eml, "Subject: x\r\n\r\nbody").unwrap();
        std::fs::write(&exe, "MZ").unwrap();

        let refused = [exe.as_path(), Path::new("message.eml"), &directory.join("missing.eml"), &directory]
            .map(|path| launcher.open_file(path));
        let nothing_started = started.lock().unwrap().is_empty();
        let opened = launcher.open_file(&eml);
        std::fs::remove_dir_all(&directory).unwrap();

        assert_eq!([false; 4], refused);
        assert!(nothing_started);
        assert!(opened);
        assert_eq!(1, started.lock().unwrap().len());
    }
}
