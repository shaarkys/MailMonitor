//! Per-user locations of configuration, cache, logs and secret-store files.
//!
//! Installed mode follows the platform conventions. Portable mode is selected by a [`PORTABLE_FLAG_FILE`] next to the
//! executable and keeps every file under `<exe>/Data`; a copy installed by the setup program ignores that file.
use std::{
    collections::HashMap,
    env, fs, io,
    path::{Path, PathBuf},
};

pub const PORTABLE_FLAG_FILE: &str = "portable.flag";
pub const CONFIG_FILE: &str = "settings.json";
pub const DATABASE_FILE: &str = "cache.db";
/// Optional developer-local OAuth registry overrides in the configuration folder.
pub const LOCAL_OAUTH_OVERRIDES_FILE: &str = "oauth-providers.local.json";
/// Release-provided registry overrides (application-owned client IDs) next to the executable.
pub const RELEASE_OAUTH_OVERRIDES_FILE: &str = "oauth-providers.json";

#[derive(Debug, thiserror::Error)]
pub enum PathError {
    #[error("{0}")]
    Invalid(&'static str),
    #[error("The {0} directory cannot be determined.")]
    Undetermined(&'static str),
    #[error("The application directory cannot be created ({}).", .0.kind())]
    Io(#[from] io::Error),
    /// The application must not start: configuration, cache, logs and secrets would be readable by other users.
    #[error("The portable data directory cannot be restricted to the current user ({}).", .source.kind())]
    PortableDataProtection { directory: PathBuf, source: io::Error },
}

/// Operating-system family whose rules are applied; every branch can be tested on every host.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum PathPlatform {
    Windows,
    Linux,
    MacOs,
}
impl PathPlatform {
    pub const CURRENT: Self = if cfg!(windows) {
        Self::Windows
    } else if cfg!(target_os = "macos") {
        Self::MacOs
    } else {
        Self::Linux
    };
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct AppPaths {
    product_name: String,
    executable_directory: PathBuf,
    is_portable: bool,
    config_directory: PathBuf,
    data_directory: PathBuf,
    log_directory: PathBuf,
    secrets_directory: PathBuf,
}

impl AppPaths {
    /// Paths from explicit absolute directories.
    pub fn new(
        product_name: &str,
        executable_directory: impl Into<PathBuf>,
        is_portable: bool,
        config_directory: impl Into<PathBuf>,
        data_directory: impl Into<PathBuf>,
        log_directory: impl Into<PathBuf>,
        secrets_directory: impl Into<PathBuf>,
    ) -> Result<Self, PathError> {
        validate_product_name(product_name)?;
        let paths = Self {
            product_name: product_name.to_owned(),
            executable_directory: executable_directory.into(),
            is_portable,
            config_directory: config_directory.into(),
            data_directory: data_directory.into(),
            log_directory: log_directory.into(),
            secrets_directory: secrets_directory.into(),
        };
        if paths.all().iter().chain([&paths.executable_directory.as_path()]).any(|d| !d.has_root()) {
            return Err(PathError::Invalid("Application directories must be absolute paths."));
        }
        Ok(paths)
    }

    /// The paths of the running application. The portable flag is ignored for an installed copy: the installer deletes the
    /// program folder on uninstall and upgrade, and portable data would be deleted with it.
    pub fn for_current_process(product_name: &str) -> Result<Self, PathError> {
        let exe = env::current_exe()?;
        let directory = exe.parent().ok_or(PathError::Undetermined("program"))?;
        Self::resolve(product_name, directory, !is_installed_copy(directory))
    }

    /// The paths for the current operating system and process environment.
    pub fn resolve(product_name: &str, executable_directory: &Path, allow_portable: bool) -> Result<Self, PathError> {
        Self::resolve_with(product_name, executable_directory, None, PathPlatform::CURRENT, allow_portable)
    }

    /// `environment` replaces the process environment.
    pub fn resolve_with(
        product_name: &str,
        executable_directory: &Path,
        environment: Option<&HashMap<String, String>>,
        platform: PathPlatform,
        allow_portable: bool,
    ) -> Result<Self, PathError> {
        validate_product_name(product_name)?;
        let exe = std::path::absolute(executable_directory)?;
        if allow_portable && exe.join(PORTABLE_FLAG_FILE).is_file() {
            let root = exe.join("Data");
            let [config, data, logs, secrets] = ["Config", "Storage", "Logs", "Secrets"].map(|name| root.join(name));
            return Self::new(product_name, exe, true, config, data, logs, secrets);
        }

        // A relative value is invalid and ignored (XDG base directory specification).
        let variable = |name: &str| {
            let value = match environment {
                Some(map) => map.get(name).map(PathBuf::from),
                None => env::var_os(name).map(PathBuf::from),
            }?;
            let absolute = match platform {
                PathPlatform::Windows => value.is_absolute(),
                _ => value.to_str().is_some_and(|v| v.starts_with('/')),
            };
            absolute.then_some(value)
        };
        let home = || variable("HOME").or_else(env::home_dir).ok_or(PathError::Undetermined("home (HOME)"));
        match platform {
            PathPlatform::Windows => {
                let roaming = variable("APPDATA")
                    .or_else(|| known_folder(KnownFolder::Roaming))
                    .ok_or(PathError::Undetermined("roaming application data (APPDATA)"))?;
                let local = variable("LOCALAPPDATA")
                    .or_else(|| known_folder(KnownFolder::Local))
                    .ok_or(PathError::Undetermined("local application data (LOCALAPPDATA)"))?
                    .join(product_name);
                let config = roaming.join(product_name);
                Self::new(product_name, exe, false, config, local.join("Data"), local.join("Logs"), local.join("Secrets"))
            }
            PathPlatform::MacOs => {
                let home = home()?;
                let support = home.join("Library").join("Application Support").join(product_name);
                let logs = home.join("Library").join("Logs").join(product_name);
                Self::new(product_name, exe, false, support.clone(), support.join("Data"), logs, support.join("Secrets"))
            }
            PathPlatform::Linux => {
                let home = home()?;
                let name = product_name.to_lowercase();
                let base =
                    |variable_name, fallback: &str| variable(variable_name).unwrap_or_else(|| home.join(fallback)).join(&name);
                let data = base("XDG_DATA_HOME", ".local/share");
                let logs = base("XDG_STATE_HOME", ".local/state").join("logs");
                Self::new(product_name, exe, false, base("XDG_CONFIG_HOME", ".config"), data.clone(), logs, data.join("secrets"))
            }
        }
    }

    pub fn product_name(&self) -> &str {
        &self.product_name
    }
    pub fn executable_directory(&self) -> &Path {
        &self.executable_directory
    }
    pub fn is_portable(&self) -> bool {
        self.is_portable
    }
    pub fn config_directory(&self) -> &Path {
        &self.config_directory
    }
    pub fn data_directory(&self) -> &Path {
        &self.data_directory
    }
    pub fn log_directory(&self) -> &Path {
        &self.log_directory
    }
    pub fn secrets_directory(&self) -> &Path {
        &self.secrets_directory
    }
    pub fn config_file(&self) -> PathBuf {
        self.config_directory.join(CONFIG_FILE)
    }
    pub fn database_file(&self) -> PathBuf {
        self.data_directory.join(DATABASE_FILE)
    }
    pub fn local_oauth_overrides_file(&self) -> PathBuf {
        self.config_directory.join(LOCAL_OAUTH_OVERRIDES_FILE)
    }
    pub fn release_oauth_overrides_file(&self) -> PathBuf {
        self.executable_directory.join(RELEASE_OAUTH_OVERRIDES_FILE)
    }

    /// Creates every directory for the current user only. On Unix they get mode 0700. On Windows the profile folders carry
    /// owner-only access lists already; in portable mode the folders get a protected list (current user and SYSTEM), which
    /// is read back. When that fails nothing further is created and the application must not start.
    pub fn ensure_created(&self) -> Result<(), PathError> {
        self.ensure_created_with(&restrict_to_current_user)
    }

    /// `protect` replaces the access-list step (tests).
    fn ensure_created_with(&self, protect: &dyn Fn(&Path) -> io::Result<()>) -> Result<(), PathError> {
        for directory in self.all() {
            create_private_directory(directory)?;
            if cfg!(windows) && self.is_portable {
                protect(directory)
                    .map_err(|source| PathError::PortableDataProtection { directory: directory.to_owned(), source })?;
            }
        }
        Ok(())
    }

    fn all(&self) -> [&Path; 4] {
        [&self.config_directory, &self.data_directory, &self.log_directory, &self.secrets_directory]
    }
}

/// `true` when the setup program installed this copy: its updater is in the parent folder and its version file here.
pub fn is_installed_copy(executable_directory: &Path) -> bool {
    executable_directory.join("sq.version").is_file()
        && executable_directory.parent().is_some_and(|parent| parent.join("Update.exe").is_file())
}

pub(crate) fn create_private_directory(directory: &Path) -> io::Result<()> {
    fs::create_dir_all(directory)?;
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        fs::set_permissions(directory, fs::Permissions::from_mode(0o700))?;
    }
    Ok(())
}

fn validate_product_name(name: &str) -> Result<(), PathError> {
    let invalid = name.trim().is_empty()
        || name.trim() != name
        || matches!(name, "." | "..")
        || name.contains(|c: char| c.is_control() || r#"<>:"/\|?*"#.contains(c));
    if invalid { Err(PathError::Invalid("The product name must be a plain directory name.")) } else { Ok(()) }
}

#[derive(Clone, Copy)]
enum KnownFolder {
    Roaming,
    Local,
}

#[cfg(not(windows))]
fn known_folder(_: KnownFolder) -> Option<PathBuf> {
    None
}

#[cfg(not(windows))]
fn restrict_to_current_user(_: &Path) -> io::Result<()> {
    Ok(())
}

#[cfg(windows)]
use windows_impl::{known_folder, restrict_to_current_user};

#[cfg(windows)]
mod windows_impl {
    use super::KnownFolder;
    use std::{
        ffi::{OsString, c_void},
        io,
        os::windows::ffi::{OsStrExt, OsStringExt},
        path::{Component, Path, PathBuf, Prefix},
    };
    use windows::{
        Win32::{
            Foundation::{CloseHandle, HANDLE, HLOCAL, LocalFree},
            Security::{
                ACCESS_ALLOWED_ACE, ACE_HEADER, ACL, Authorization::*, DACL_SECURITY_INFORMATION, EqualSid, GetAce,
                GetSecurityDescriptorControl, GetSecurityDescriptorDacl, GetTokenInformation, IsWellKnownSid,
                PROTECTED_DACL_SECURITY_INFORMATION, PSECURITY_DESCRIPTOR, PSID, SE_DACL_PROTECTED, TOKEN_QUERY, TOKEN_USER,
                TokenUser, WinLocalSystemSid,
            },
            Storage::FileSystem::GetVolumeInformationW,
            System::{
                Com::CoTaskMemFree,
                Threading::{GetCurrentProcess, OpenProcessToken},
            },
            UI::Shell::{FOLDERID_LocalAppData, FOLDERID_RoamingAppData, KF_FLAG_DEFAULT, SHGetKnownFolderPath},
        },
        core::{BOOL, HSTRING, PCWSTR, PWSTR},
    };

    /// Memory a security function allocated with `LocalAlloc`.
    struct Local(*mut c_void);
    impl Drop for Local {
        fn drop(&mut self) {
            if !self.0.is_null() {
                // SAFETY: the pointer came from a function that documents LocalFree as its release.
                unsafe { LocalFree(Some(HLOCAL(self.0))) };
            }
        }
    }

    struct Handle(HANDLE);
    impl Drop for Handle {
        fn drop(&mut self) {
            // SAFETY: the handle was opened by this module and is closed once.
            let _ = unsafe { CloseHandle(self.0) };
        }
    }

    pub(super) fn known_folder(folder: KnownFolder) -> Option<PathBuf> {
        let id = match folder {
            KnownFolder::Roaming => &FOLDERID_RoamingAppData,
            KnownFolder::Local => &FOLDERID_LocalAppData,
        };
        // SAFETY: the returned string is copied and then released with CoTaskMemFree.
        unsafe {
            let text = SHGetKnownFolderPath(id, KF_FLAG_DEFAULT, None).ok()?;
            let path = OsString::from_wide(text.as_wide());
            CoTaskMemFree(Some(text.0.cast()));
            (!path.is_empty()).then(|| path.into())
        }
    }

    /// The `TOKEN_USER` of this process, in memory aligned for it.
    fn current_user() -> io::Result<Vec<u64>> {
        // SAFETY: the buffer has the size the first call asked for; the token handle is closed by its guard.
        unsafe {
            let mut token = HANDLE::default();
            OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token)?;
            let token = Handle(token);
            let mut size = 0;
            // This call only reports the needed size, so it always "fails".
            let _ = GetTokenInformation(token.0, TokenUser, None, 0, &mut size);
            let mut buffer = vec![0u64; (size as usize).div_ceil(8).max(1)];
            GetTokenInformation(token.0, TokenUser, Some(buffer.as_mut_ptr().cast()), size, &mut size)?;
            Ok(buffer)
        }
    }

    fn user_sid(token_user: &[u64]) -> PSID {
        // SAFETY: the buffer was filled with a TOKEN_USER by `current_user`.
        unsafe { (*token_user.as_ptr().cast::<TOKEN_USER>()).User.Sid }
    }

    pub(super) fn restrict_to_current_user(directory: &Path) -> io::Result<()> {
        if is_volume_without_acls(directory) {
            let message = "The volume's file system (FAT or exFAT) does not keep access control lists.";
            return Err(io::Error::new(io::ErrorKind::Unsupported, message));
        }
        let token = current_user()?;
        let user = user_sid(&token);
        let path = HSTRING::from(directory.as_os_str());

        // SAFETY: all pointers refer to live local buffers; allocated results are owned by `Local` guards.
        unsafe {
            let mut text = PWSTR::null();
            ConvertSidToStringSidW(user, &mut text)?;
            let text = Local(text.0.cast());
            let sid = PCWSTR(text.0.cast_const().cast()).to_string().map_err(io::Error::other)?;

            // Full control for the user and SYSTEM, inherited by files and folders inside, nothing taken from the parent.
            let sddl = HSTRING::from(format!("D:P(A;OICI;FA;;;{sid})(A;OICI;FA;;;SY)"));
            let mut descriptor = PSECURITY_DESCRIPTOR::default();
            ConvertStringSecurityDescriptorToSecurityDescriptorW(&sddl, SDDL_REVISION_1, &mut descriptor, None)?;
            let _descriptor = Local(descriptor.0);
            let (mut present, mut defaulted, mut acl) = (BOOL(0), BOOL(0), std::ptr::null_mut());
            GetSecurityDescriptorDacl(descriptor, &mut present, &mut acl, &mut defaulted)?;
            SetNamedSecurityInfoW(
                &path,
                SE_FILE_OBJECT,
                DACL_SECURITY_INFORMATION | PROTECTED_DACL_SECURITY_INFORMATION,
                None,
                None,
                Some(acl),
                None,
            )
            .ok()?;
        }

        // Read the list back: a file system or share that silently ignores it must not pass as protected.
        let list = read_access_list(directory, user)?;
        if list.protected && list.entries > 0 && list.only_user_and_system {
            Ok(())
        } else {
            Err(io::Error::other("The owner-only access control list was not kept by the file system."))
        }
    }

    pub(super) struct AccessList {
        pub protected: bool,
        pub entries: usize,
        pub only_user_and_system: bool,
    }

    fn read_access_list(path: &Path, user: PSID) -> io::Result<AccessList> {
        let path = HSTRING::from(path.as_os_str());
        // SAFETY: the descriptor and the list inside it live until `_descriptor` is dropped; entries are read within the
        // bounds GetAce reports, and allow/deny entries share the layout of ACCESS_ALLOWED_ACE.
        unsafe {
            let mut acl: *mut ACL = std::ptr::null_mut();
            let mut descriptor = PSECURITY_DESCRIPTOR::default();
            GetNamedSecurityInfoW(
                &path,
                SE_FILE_OBJECT,
                DACL_SECURITY_INFORMATION,
                None,
                None,
                Some(&mut acl),
                None,
                &mut descriptor,
            )
            .ok()?;
            let _descriptor = Local(descriptor.0);
            let (mut control, mut revision) = (0u16, 0);
            GetSecurityDescriptorControl(descriptor, &mut control, &mut revision)?;
            let protected = control & SE_DACL_PROTECTED.0 != 0;
            if acl.is_null() {
                // No list at all: everybody has access.
                return Ok(AccessList { protected, entries: 0, only_user_and_system: false });
            }
            let entries = (*acl).AceCount as usize;
            let mut only_user_and_system = true;
            for index in 0..entries {
                let mut ace: *mut c_void = std::ptr::null_mut();
                GetAce(acl, index as u32, &mut ace)?;
                // 0 = allow, 1 = deny; anything else is not something this application wrote.
                let known = (*ace.cast::<ACE_HEADER>()).AceType <= 1;
                let sid = PSID((&raw mut (*ace.cast::<ACCESS_ALLOWED_ACE>()).SidStart).cast());
                only_user_and_system &=
                    known && (EqualSid(sid, user).is_ok() || IsWellKnownSid(sid, WinLocalSystemSid).as_bool());
            }
            Ok(AccessList { protected, entries, only_user_and_system })
        }
    }

    #[cfg(test)]
    pub(super) fn access_list(path: &Path) -> io::Result<AccessList> {
        let token = current_user()?;
        read_access_list(path, user_sid(&token))
    }

    /// FAT, FAT32 and exFAT cannot store access lists; everything else is verified by reading back.
    fn is_volume_without_acls(path: &Path) -> bool {
        let Some(Component::Prefix(prefix)) = path.components().next() else {
            return false;
        };
        if !matches!(prefix.kind(), Prefix::Disk(_) | Prefix::VerbatimDisk(_)) {
            return false;
        }
        let root: Vec<u16> = prefix.as_os_str().encode_wide().chain("\\\0".encode_utf16()).collect();
        let mut name = [0u16; 64];
        // SAFETY: `root` is null-terminated and `name` is passed with its length.
        let found = unsafe { GetVolumeInformationW(PCWSTR(root.as_ptr()), None, None, None, None, Some(&mut name)) };
        let end = name.iter().position(|c| *c == 0).unwrap_or(name.len());
        let name = String::from_utf16_lossy(&name[..end]).to_ascii_uppercase();
        found.is_ok() && (name.starts_with("FAT") || name == "EXFAT")
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use mailmonitor_core::PRODUCT_NAME;
    use tempfile::TempDir;

    fn env(values: &[(&str, &str)]) -> HashMap<String, String> {
        values.iter().map(|(k, v)| ((*k).to_owned(), (*v).to_owned())).collect()
    }
    fn explicit(temp: &TempDir, portable: bool) -> AppPaths {
        let at = |name| temp.path().join(name);
        AppPaths::new("Product", temp.path(), portable, at("c"), at("d"), at("l"), at("s")).unwrap()
    }

    #[cfg(windows)]
    #[test]
    fn windows_uses_roaming_config_and_local_data() {
        let temp = TempDir::new().unwrap();
        let env = env(&[("APPDATA", r"C:\Users\u\AppData\Roaming"), ("LOCALAPPDATA", r"C:\Users\u\AppData\Local")]);
        let paths = AppPaths::resolve_with("Product", temp.path(), Some(&env), PathPlatform::Windows, true).unwrap();
        assert!(!paths.is_portable());
        assert_eq!(paths.config_directory(), Path::new(r"C:\Users\u\AppData\Roaming\Product"));
        assert_eq!(paths.data_directory(), Path::new(r"C:\Users\u\AppData\Local\Product\Data"));
        assert_eq!(paths.log_directory(), Path::new(r"C:\Users\u\AppData\Local\Product\Logs"));
        assert_eq!(paths.secrets_directory(), Path::new(r"C:\Users\u\AppData\Local\Product\Secrets"));
        assert_eq!(paths.config_file(), Path::new(r"C:\Users\u\AppData\Roaming\Product\settings.json"));
        assert_eq!(paths.database_file(), Path::new(r"C:\Users\u\AppData\Local\Product\Data\cache.db"));
        assert_eq!(
            paths.local_oauth_overrides_file(),
            Path::new(r"C:\Users\u\AppData\Roaming\Product\oauth-providers.local.json")
        );
    }

    #[test]
    fn linux_uses_xdg_directories_and_lower_case_product() {
        let temp = TempDir::new().unwrap();
        let env =
            env(&[("HOME", "/home/u"), ("XDG_CONFIG_HOME", "/cfg"), ("XDG_DATA_HOME", "/data"), ("XDG_STATE_HOME", "/state")]);
        let paths = AppPaths::resolve_with("MyProduct", temp.path(), Some(&env), PathPlatform::Linux, true).unwrap();
        assert_eq!(paths.config_directory(), Path::new("/cfg/myproduct"));
        assert_eq!(paths.data_directory(), Path::new("/data/myproduct"));
        assert_eq!(paths.log_directory(), Path::new("/state/myproduct/logs"));
        assert_eq!(paths.secrets_directory(), Path::new("/data/myproduct/secrets"));
        assert_eq!(paths.product_name(), "MyProduct");
    }

    #[test]
    fn linux_ignores_relative_xdg_values_and_falls_back_to_home() {
        let temp = TempDir::new().unwrap();
        let env = env(&[("HOME", "/home/u"), ("XDG_CONFIG_HOME", "relative/cfg"), ("XDG_DATA_HOME", "")]);
        let paths = AppPaths::resolve_with("MyProduct", temp.path(), Some(&env), PathPlatform::Linux, true).unwrap();
        assert_eq!(paths.config_directory(), Path::new("/home/u/.config/myproduct"));
        assert_eq!(paths.data_directory(), Path::new("/home/u/.local/share/myproduct"));
        assert_eq!(paths.log_directory(), Path::new("/home/u/.local/state/myproduct/logs"));
    }

    #[test]
    fn macos_uses_library_directories() {
        let temp = TempDir::new().unwrap();
        let env = env(&[("HOME", "/Users/u")]);
        let paths = AppPaths::resolve_with("Product", temp.path(), Some(&env), PathPlatform::MacOs, true).unwrap();
        assert_eq!(paths.config_directory(), Path::new("/Users/u/Library/Application Support/Product"));
        assert_eq!(paths.data_directory(), Path::new("/Users/u/Library/Application Support/Product/Data"));
        assert_eq!(paths.log_directory(), Path::new("/Users/u/Library/Logs/Product"));
        assert_eq!(paths.secrets_directory(), Path::new("/Users/u/Library/Application Support/Product/Secrets"));
    }

    #[test]
    fn portable_flag_keeps_everything_next_to_the_executable() {
        for platform in [PathPlatform::Windows, PathPlatform::Linux, PathPlatform::MacOs] {
            let temp = TempDir::new().unwrap();
            fs::write(temp.path().join(PORTABLE_FLAG_FILE), "").unwrap();
            let env = env(&[("HOME", "/home/u"), ("APPDATA", r"C:\x"), ("LOCALAPPDATA", r"C:\y")]);
            let paths = AppPaths::resolve_with("Product", temp.path(), Some(&env), platform, true).unwrap();
            let root = temp.path().join("Data");
            assert!(paths.is_portable());
            assert_eq!(paths.config_directory(), root.join("Config"));
            assert_eq!(paths.data_directory(), root.join("Storage"));
            assert_eq!(paths.log_directory(), root.join("Logs"));
            assert_eq!(paths.secrets_directory(), root.join("Secrets"));
            assert_eq!(paths.database_file(), root.join("Storage").join("cache.db"));
        }
    }

    #[test]
    fn invalid_product_names_are_rejected() {
        let temp = TempDir::new().unwrap();
        let env = env(&[("HOME", "/h")]);
        for name in ["", " ", "..", "a/b", "a\u{8}", "a\\b", " padded"] {
            let result = AppPaths::resolve_with(name, temp.path(), Some(&env), PathPlatform::Linux, true);
            assert!(matches!(result, Err(PathError::Invalid(_))), "{name:?}");
        }
    }

    #[test]
    fn an_installed_copy_ignores_the_portable_flag() {
        let temp = TempDir::new().unwrap();
        fs::write(temp.path().join(PORTABLE_FLAG_FILE), "").unwrap();
        let paths = AppPaths::resolve(PRODUCT_NAME, temp.path(), false).unwrap();
        assert!(!paths.is_portable());
        assert!(paths.all().iter().all(|d| !d.starts_with(temp.path())));
    }

    #[test]
    fn an_installed_copy_is_recognized_by_the_files_of_the_setup_program() {
        let temp = TempDir::new().unwrap();
        let current = temp.path().join("current");
        fs::create_dir(&current).unwrap();
        assert!(!is_installed_copy(&current));
        fs::write(current.join("sq.version"), "").unwrap();
        assert!(!is_installed_copy(&current));
        fs::write(temp.path().join("Update.exe"), "").unwrap();
        assert!(is_installed_copy(&current));
    }

    #[test]
    fn the_process_environment_gives_absolute_paths() {
        let temp = TempDir::new().unwrap();
        let paths = AppPaths::resolve(PRODUCT_NAME, temp.path(), true).unwrap();
        assert!(!paths.is_portable());
        assert!(paths.config_directory().is_absolute() && paths.data_directory().is_absolute());
        assert!(paths.config_file().ends_with(CONFIG_FILE));
        #[cfg(windows)]
        for folder in [KnownFolder::Roaming, KnownFolder::Local] {
            assert!(known_folder(folder).unwrap().is_absolute());
        }
    }

    #[test]
    fn ensure_created_creates_all_directories() {
        let temp = TempDir::new().unwrap();
        let paths = explicit(&temp, false);
        paths.ensure_created().unwrap();
        paths.ensure_created().unwrap(); // idempotent
        for directory in paths.all() {
            assert!(directory.is_dir());
            #[cfg(unix)]
            {
                use std::os::unix::fs::PermissionsExt;
                assert_eq!(fs::metadata(directory).unwrap().permissions().mode() & 0o777, 0o700);
            }
        }
    }

    #[cfg(windows)]
    #[test]
    fn portable_directories_are_restricted_to_the_current_user_and_system() {
        let temp = TempDir::new().unwrap();
        fs::write(temp.path().join(PORTABLE_FLAG_FILE), "").unwrap();
        let paths = AppPaths::resolve("Product", temp.path(), true).unwrap();
        assert!(paths.is_portable());
        paths.ensure_created().unwrap();
        fs::write(paths.config_file(), "{}").unwrap();
        for directory in paths.all() {
            let list = windows_impl::access_list(directory).unwrap();
            assert!(list.protected && list.entries > 0 && list.only_user_and_system);
        }
        // Files created inside inherit the restricted list.
        let list = windows_impl::access_list(&paths.config_file()).unwrap();
        assert!(list.entries > 0 && list.only_user_and_system);
    }

    #[cfg(windows)]
    #[test]
    fn portable_mode_fails_closed_when_the_access_list_cannot_be_applied() {
        use io::ErrorKind::*;
        for kind in [Other, PermissionDenied, InvalidInput, NotFound, Unsupported] {
            let temp = TempDir::new().unwrap();
            let paths = explicit(&temp, true);
            let error = paths.ensure_created_with(&|_| Err(kind.into())).unwrap_err();
            let PathError::PortableDataProtection { directory, source } = error else { panic!("{error}") };
            assert_eq!(source.kind(), kind);
            assert_eq!(directory, paths.config_directory());
            // Nothing after the failing directory was created, so nothing can be written there by mistake.
            assert!(!paths.data_directory().exists());
        }
    }

    #[test]
    fn installed_mode_does_not_apply_the_portable_access_list() {
        let temp = TempDir::new().unwrap();
        let paths = explicit(&temp, false);
        paths.ensure_created_with(&|_| panic!("must not be called")).unwrap();
        assert!(paths.secrets_directory().is_dir());
    }

    #[test]
    fn relative_directories_are_rejected() {
        let temp = TempDir::new().unwrap();
        let at = temp.path();
        assert!(matches!(AppPaths::new("Product", at, false, "relative", at, at, at), Err(PathError::Invalid(_))));
    }
}
