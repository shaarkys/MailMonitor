//! Read-only access to files and facts of the current user, behind traits so that tests can prove what is opened.
use mailmonitor_core::import::{ImportError, ImportNoticeCode};
use std::{
    fs::File,
    io::{ErrorKind, Read},
    path::{Path, PathBuf},
};

/// Blocking and read-only.
pub trait ImportFileSystem: Send + Sync {
    fn file_exists(&self, path: &Path) -> bool;
    fn directory_exists(&self, path: &Path) -> bool;
    /// The whole file. Fails when it is missing, unreadable or larger than `max_bytes`.
    fn read(&self, path: &Path, max_bytes: u64) -> Result<Vec<u8>, ImportError>;
}

pub struct PhysicalImportFileSystem;

impl ImportFileSystem for PhysicalImportFileSystem {
    fn file_exists(&self, path: &Path) -> bool {
        path.is_file()
    }
    fn directory_exists(&self, path: &Path) -> bool {
        path.is_dir()
    }
    fn read(&self, path: &Path, max_bytes: u64) -> Result<Vec<u8>, ImportError> {
        let unreadable = |error: std::io::Error| match error.kind() {
            ErrorKind::NotFound => ImportError::source(ImportNoticeCode::SourceFileMissing, "The import file does not exist."),
            ErrorKind::PermissionDenied => {
                ImportError::source(ImportNoticeCode::SourceFileUnreadable, "The import file cannot be read (access denied).")
            }
            _ => ImportError::source(ImportNoticeCode::SourceFileUnreadable, "The import file cannot be read."),
        };
        // The standard library shares reading, writing and deleting, so the source application is never blocked.
        let file = File::open(path).map_err(unreadable)?;
        let mut bytes = Vec::new();
        // The file may grow while it is read.
        file.take(max_bytes.saturating_add(1)).read_to_end(&mut bytes).map_err(unreadable)?;
        if bytes.len() as u64 > max_bytes {
            return Err(ImportError::source(ImportNoticeCode::SourceFileTooLarge, "The import file exceeds the size limit."));
        }
        Ok(bytes)
    }
}

pub trait ImportEnvironment: Send + Sync {
    fn is_windows(&self) -> bool;
    fn is_macos(&self) -> bool;
    /// `%APPDATA%` on Windows.
    fn roaming_app_data_directory(&self) -> Option<PathBuf>;
    fn home_directory(&self) -> Option<PathBuf>;
    /// Advisory: PopMan's single-instance mutex exists.
    fn is_pop_man_running(&self) -> bool;
}

pub struct SystemImportEnvironment;

impl ImportEnvironment for SystemImportEnvironment {
    fn is_windows(&self) -> bool {
        cfg!(windows)
    }
    fn is_macos(&self) -> bool {
        cfg!(target_os = "macos")
    }
    fn roaming_app_data_directory(&self) -> Option<PathBuf> {
        std::env::var_os("APPDATA").map(PathBuf::from).filter(|p| p.is_absolute())
    }
    fn home_directory(&self) -> Option<PathBuf> {
        std::env::home_dir().filter(|p| p.is_absolute())
    }
    #[cfg(windows)]
    fn is_pop_man_running(&self) -> bool {
        use windows::{
            Win32::{
                Foundation::{CloseHandle, ERROR_ACCESS_DENIED},
                System::Threading::{OpenMutexW, SYNCHRONIZATION_SYNCHRONIZE},
            },
            core::w,
        };
        let name = w!("PopMan-3D27B5E3-841D-4dc2-B0ED-5FAEA6DE1990");
        // SAFETY: the name is a static null-terminated string; opening does not acquire the mutex.
        match unsafe { OpenMutexW(SYNCHRONIZATION_SYNCHRONIZE, false, name) } {
            Ok(handle) => {
                // SAFETY: the handle was just opened and is not used afterwards.
                let _ = unsafe { CloseHandle(handle) };
                true
            }
            // It exists but belongs to another security context.
            Err(error) => error.code() == ERROR_ACCESS_DENIED.to_hresult(),
        }
    }
    #[cfg(not(windows))]
    fn is_pop_man_running(&self) -> bool {
        false
    }
}
