//! Product identity from build metadata and facts about the operating system.

pub use mailmonitor_core::PRODUCT_NAME;

/// The product version without the source revision. A release build sets `MAILMONITOR_VERSION`.
pub fn version() -> &'static str {
    let version = option_env!("MAILMONITOR_VERSION").filter(|v| !v.trim().is_empty()).unwrap_or(env!("CARGO_PKG_VERSION"));
    version.split('+').next().unwrap_or(version)
}

/// The commit hash the build passed in `MAILMONITOR_SOURCE_REVISION`, or `None`.
pub fn source_revision() -> Option<&'static str> {
    option_env!("MAILMONITOR_SOURCE_REVISION").filter(|r| !r.is_empty() && r.bytes().all(|b| b.is_ascii_alphanumeric()))
}

/// The project website (the repository of the Cargo workspace), or `None` when not set.
pub fn project_url() -> Option<&'static str> {
    Some(env!("CARGO_PKG_REPOSITORY")).filter(|u| !u.is_empty())
}

/// Name and version of the operating system for diagnostics.
pub fn operating_system() -> String {
    #[cfg(windows)]
    {
        use windows::{Wdk::System::SystemServices::RtlGetVersion, Win32::System::SystemInformation::OSVERSIONINFOW};
        let mut info = OSVERSIONINFOW { dwOSVersionInfoSize: size_of::<OSVERSIONINFOW>() as u32, ..Default::default() };
        // SAFETY: `info` is a valid structure whose size field is set.
        if unsafe { RtlGetVersion(&mut info) }.is_ok() {
            return format!("Microsoft Windows {}.{}.{}", info.dwMajorVersion, info.dwMinorVersion, info.dwBuildNumber);
        }
    }
    std::env::consts::OS.to_owned()
}

pub fn architecture() -> &'static str {
    std::env::consts::ARCH
}

/// Without a tray, closing the main window exits instead of hiding it.
pub const fn supports_tray_icon() -> bool {
    cfg!(windows)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_build_names_the_project_and_keeps_the_commit_out_of_the_version() {
        assert_eq!("MailMonitor", PRODUCT_NAME);
        assert!(!version().trim().is_empty());
        assert!(!version().contains('+'));
        let website = url::Url::parse(project_url().unwrap()).unwrap();
        assert_eq!("https", website.scheme());
        assert!(source_revision().is_none_or(|r| !r.is_empty()));
    }

    #[test]
    fn the_environment_is_described() {
        assert!(!architecture().is_empty());
        #[cfg(windows)]
        assert!(operating_system().starts_with("Microsoft Windows 1"));
        #[cfg(not(windows))]
        assert!(!operating_system().is_empty());
    }
}
