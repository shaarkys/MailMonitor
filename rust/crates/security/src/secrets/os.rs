//! The store of the operating system.
//!
//! # File format (Windows)
//!
//! Shared with the .NET application, which writes through `Microsoft.Identity.Client.Extensions.Msal.Storage`:
//! - one file per secret, `<secrets folder>\<32 lower-case hex digits of the reference>.bin`;
//! - the content is exactly the output of `CryptProtectData` for the secret bytes: current user, no additional entropy, no
//!   description, no header of our own;
//! - an empty or missing file means that there is no such secret.
//!
//! Every other platform fails closed; nothing is ever stored unprotected.
use super::{ensure_not_empty, item_name};
use async_trait::async_trait;
use chrono::{DateTime, Utc};
use mailmonitor_core::{
    clock::Clock,
    secrets::{SecretReference, SecretStore, SecretStoreAvailability, SecretStoreError, SecretStoreStatus},
};
use std::{path::PathBuf, sync::Arc, time::Duration};
use tokio::sync::Mutex;
use uuid::Uuid;
use zeroize::Zeroizing;

#[derive(Clone, Debug)]
pub struct SecretStoreOptions {
    /// Absolute path of a per-user, non-roaming folder such as `%LOCALAPPDATA%\MailMonitor\secrets`.
    pub secrets_directory: PathBuf,
    /// How long the result of the self-test is reused.
    pub status_cache_duration: Duration,
}
impl SecretStoreOptions {
    pub fn new(secrets_directory: impl Into<PathBuf>) -> Self {
        Self { secrets_directory: secrets_directory.into(), status_cache_duration: Duration::from_secs(120) }
    }
}

/// One DPAPI file per secret. Fails closed: while the self-test fails, so does every operation. Operations are serialized
/// within the process; every secret has its own file, so no lock between processes is needed.
pub struct OsSecretStore {
    options: SecretStoreOptions,
    clock: Arc<dyn Clock>,
    /// The last self-test and when it expires. Held during every operation.
    state: Mutex<Option<(SecretStoreStatus, DateTime<Utc>)>>,
}

impl OsSecretStore {
    pub const BACKEND_NAME: &str = if cfg!(windows) { "Windows DPAPI (current user)" } else { "unsupported platform" };

    pub fn new(options: SecretStoreOptions, clock: Arc<dyn Clock>) -> Result<Self, SecretStoreError> {
        if !options.secrets_directory.is_absolute() {
            return Err(SecretStoreError("The secrets directory must be an absolute path.".to_owned()));
        }
        Ok(Self { options, clock, state: Mutex::new(None) })
    }

    /// Runs `work` on a thread for blocking calls.
    async fn blocking<T: Send + 'static>(
        &self,
        work: impl FnOnce(PathBuf) -> Result<T, backend::Failure> + Send + 'static,
    ) -> Result<T, backend::Failure> {
        let directory = self.options.secrets_directory.clone();
        tokio::task::spawn_blocking(move || work(directory)).await.unwrap_or(Err(backend::Failure::Other("task")))
    }

    async fn checked_status(&self, state: &mut Option<(SecretStoreStatus, DateTime<Utc>)>) -> SecretStoreStatus {
        let now = self.clock.now_utc();
        if let Some((status, _)) = state.as_ref().filter(|(_, expires)| now < *expires) {
            return status.clone();
        }
        let name = format!("probe-{}", Uuid::new_v4().simple());
        let (availability, detail) = if !cfg!(windows) {
            let detail = "No supported operating-system credential store exists on this platform.";
            (SecretStoreAvailability::Unavailable, Some(detail.to_owned()))
        } else {
            match self.blocking(move |directory| backend::probe(&directory, &name)).await {
                Ok(()) => (SecretStoreAvailability::Available, None),
                Err(failure) => {
                    tracing::warn!(backend = Self::BACKEND_NAME, failure = failure.name(), "Secret store self-test failed");
                    // System texts can contain paths; only a category is reported.
                    let detail = format!(
                        "The storage self-test failed ({}). Make sure the user profile is loaded and the secrets folder is writable.",
                        failure.name()
                    );
                    (SecretStoreAvailability::Unavailable, Some(detail))
                }
            }
        };
        let status = SecretStoreStatus { availability, backend_name: Self::BACKEND_NAME.to_owned(), detail };
        let expires = chrono::Duration::from_std(self.options.status_cache_duration)
            .ok()
            .and_then(|duration| now.checked_add_signed(duration))
            .unwrap_or(DateTime::<Utc>::MAX_UTC);
        *state = Some((status.clone(), expires));
        status
    }

    async fn run<T: Send + 'static>(
        &self,
        operation: &'static str,
        work: impl FnOnce(PathBuf) -> Result<T, backend::Failure> + Send + 'static,
    ) -> Result<T, SecretStoreError> {
        let mut state = self.state.lock().await;
        let status = self.checked_status(&mut state).await;
        if status.availability != SecretStoreAvailability::Available {
            return Err(SecretStoreError(format!(
                "Secure credential storage ({}) is not available: {}",
                Self::BACKEND_NAME,
                status.detail.unwrap_or_default()
            )));
        }
        self.blocking(work).await.map_err(|failure| {
            // The store may have gone away: test it again on the next call.
            *state = None;
            tracing::warn!(operation, backend = Self::BACKEND_NAME, failure = failure.name(), "Secret operation failed");
            SecretStoreError(match failure {
                backend::Failure::Protection => format!(
                    "The secret could not be decrypted during {operation} ({}); it may have been created by another user or machine.",
                    Self::BACKEND_NAME
                ),
                _ => format!("The secret {operation} operation failed in {} ({}).", Self::BACKEND_NAME, failure.name()),
            })
        })
    }

    async fn write(&self, reference: &SecretReference, secret: &[u8], operation: &'static str) -> Result<(), SecretStoreError> {
        let name = item_name(reference)?;
        ensure_not_empty(secret)?;
        let secret = Zeroizing::new(secret.to_vec());
        self.run(operation, move |directory| backend::write(&directory, &name, &secret)).await?;
        tracing::debug!(operation, %reference, "Secret stored");
        Ok(())
    }
}

#[async_trait]
impl SecretStore for OsSecretStore {
    async fn status(&self) -> SecretStoreStatus {
        let mut state = self.state.lock().await;
        self.checked_status(&mut state).await
    }

    async fn create(&self, secret: &[u8]) -> Result<SecretReference, SecretStoreError> {
        let reference = SecretReference::new_random();
        self.write(&reference, secret, "create").await?;
        Ok(reference)
    }

    /// Writes the secret again when it no longer exists.
    async fn update(&self, reference: &SecretReference, secret: &[u8]) -> Result<(), SecretStoreError> {
        self.write(reference, secret, "update").await
    }

    async fn read(&self, reference: &SecretReference) -> Result<Option<Vec<u8>>, SecretStoreError> {
        let name = item_name(reference)?;
        let secret = self.run("read", move |directory| backend::read(&directory, &name)).await?;
        Ok(secret.map(|mut secret| std::mem::take(&mut *secret)))
    }

    async fn delete(&self, reference: &SecretReference) -> Result<(), SecretStoreError> {
        let name = item_name(reference)?;
        self.run("delete", move |directory| backend::delete(&directory, &name)).await?;
        tracing::debug!(%reference, "Secret deleted");
        Ok(())
    }
}

#[cfg(windows)]
mod backend {
    use super::super::dpapi::{self, DpapiError};
    use std::{
        fs, io,
        path::{Path, PathBuf},
        thread,
        time::Duration,
    };
    use zeroize::Zeroizing;

    /// Another process (a virus scanner, the .NET application) can hold a file for a moment.
    const ATTEMPTS: usize = 3;
    const RETRY_DELAY: Duration = Duration::from_millis(100);

    #[derive(Debug)]
    pub enum Failure {
        Io(io::ErrorKind),
        /// DPAPI refused the data.
        Protection,
        Other(&'static str),
    }
    impl Failure {
        pub fn name(&self) -> String {
            match self {
                Self::Io(kind) => format!("{kind:?}"),
                Self::Protection => "Protection".to_owned(),
                Self::Other(name) => (*name).to_owned(),
            }
        }
    }
    impl From<io::Error> for Failure {
        fn from(error: io::Error) -> Self {
            Self::Io(error.kind())
        }
    }
    impl From<DpapiError> for Failure {
        fn from(_: DpapiError) -> Self {
            Self::Protection
        }
    }

    fn file(directory: &Path, name: &str) -> PathBuf {
        directory.join(format!("{name}.bin"))
    }

    fn retry<T>(mut action: impl FnMut() -> io::Result<T>) -> io::Result<T> {
        for _ in 1..ATTEMPTS {
            match action() {
                Err(error) if matches!(error.raw_os_error(), Some(5 | 32 | 33)) => thread::sleep(RETRY_DELAY),
                result => return result,
            }
        }
        action()
    }

    fn missing_is_none<T>(result: io::Result<T>) -> io::Result<Option<T>> {
        match result {
            Ok(value) => Ok(Some(value)),
            Err(error) if error.kind() == io::ErrorKind::NotFound => Ok(None),
            Err(error) => Err(error),
        }
    }

    /// The new content replaces the old file in one step, so a crash never leaves half a secret.
    pub fn write(directory: &Path, name: &str, secret: &[u8]) -> Result<(), Failure> {
        let protected = dpapi::protect(secret)?;
        fs::create_dir_all(directory)?;
        let temporary = directory.join(format!("{name}.{}.tmp", uuid::Uuid::new_v4().simple()));
        let result = retry(|| {
            let mut target = fs::File::create(&temporary)?;
            io::Write::write_all(&mut target, &protected)?;
            target.sync_all()
        })
        .and_then(|()| retry(|| fs::rename(&temporary, file(directory, name))));
        if result.is_err() {
            let _ = fs::remove_file(&temporary);
        }
        Ok(result?)
    }

    pub fn read(directory: &Path, name: &str) -> Result<Option<Zeroizing<Vec<u8>>>, Failure> {
        match missing_is_none(retry(|| fs::read(file(directory, name))))? {
            Some(protected) if !protected.is_empty() => {
                Ok(Some(dpapi::unprotect(&protected)?).filter(|secret| !secret.is_empty()))
            }
            _ => Ok(None),
        }
    }

    pub fn delete(directory: &Path, name: &str) -> Result<(), Failure> {
        missing_is_none(retry(|| fs::remove_file(file(directory, name))))?;
        Ok(())
    }

    /// Writes, reads back and deletes a value without meaning.
    pub fn probe(directory: &Path, name: &str) -> Result<(), Failure> {
        const VALUE: &[u8] = b"self-test";
        write(directory, name, VALUE)?;
        let read_back = read(directory, name);
        delete(directory, name)?;
        match read_back? {
            Some(value) if value.as_slice() == VALUE => Ok(()),
            _ => Err(Failure::Other("Mismatch")),
        }
    }
}

/// Never reached: the self-test reports the store as unavailable first.
#[cfg(not(windows))]
mod backend {
    use std::path::Path;
    use zeroize::Zeroizing;

    #[derive(Debug)]
    pub enum Failure {
        Protection,
        Other(&'static str),
    }
    impl Failure {
        pub fn name(&self) -> String {
            match self {
                Self::Protection => "Protection".to_owned(),
                Self::Other(name) => (*name).to_owned(),
            }
        }
    }
    const UNSUPPORTED: Failure = Failure::Other("Unsupported");

    pub fn write(_: &Path, _: &str, _: &[u8]) -> Result<(), Failure> {
        Err(UNSUPPORTED)
    }
    pub fn read(_: &Path, _: &str) -> Result<Option<Zeroizing<Vec<u8>>>, Failure> {
        Err(UNSUPPORTED)
    }
    pub fn delete(_: &Path, _: &str) -> Result<(), Failure> {
        Err(UNSUPPORTED)
    }
    pub fn probe(_: &Path, _: &str) -> Result<(), Failure> {
        Err(UNSUPPORTED)
    }
}
