use chrono::{DateTime, TimeDelta, Utc};
use mailmonitor_core::{
    clock::{Clock, SystemClock},
    secrets::{SecretReference, SecretStore, SecretStoreAvailability},
};
use mailmonitor_security::{InMemorySecretStore, OsSecretStore, SecretStoreOptions};
use std::{
    collections::HashSet,
    path::Path,
    sync::{Arc, Mutex},
};

#[tokio::test]
async fn memory_reports_a_volatile_backend() {
    let status = InMemorySecretStore::new().status().await;
    assert_eq!(status.availability, SecretStoreAvailability::Available);
    assert_eq!(status.backend_name, "memory (volatile)");
}

#[tokio::test]
async fn memory_create_read_update_delete_round_trips() {
    let store = InMemorySecretStore::new();
    let reference = store.create(b"first").await.unwrap();
    assert!(SecretReference::parse(reference.id()).is_some());
    assert_eq!(store.read(&reference).await.unwrap().unwrap(), b"first");
    store.update(&reference, b"second").await.unwrap();
    assert_eq!(store.read(&reference).await.unwrap().unwrap(), b"second");
    store.delete(&reference).await.unwrap();
    assert!(store.read(&reference).await.unwrap().is_none());
    assert_eq!(store.count(), 0);
}

#[tokio::test]
async fn memory_returns_copies() {
    let store = InMemorySecretStore::new();
    let reference = store.create(b"secret").await.unwrap();
    store.read(&reference).await.unwrap().unwrap().fill(0);
    assert_eq!(store.read(&reference).await.unwrap().unwrap(), b"secret");
}

#[tokio::test]
async fn memory_missing_reference_and_empty_secret() {
    let store = InMemorySecretStore::new();
    let reference = SecretReference::new_random();
    assert!(store.read(&reference).await.unwrap().is_none());
    store.delete(&reference).await.unwrap();
    store.delete(&reference).await.unwrap();
    assert!(store.create(b"").await.is_err());
}

#[tokio::test]
async fn memory_concurrent_creates_all_succeed() {
    let store = Arc::new(InMemorySecretStore::new());
    let tasks: Vec<_> = (0..50)
        .map(|i| {
            let store = store.clone();
            tokio::spawn(async move { store.create(format!("s{i}").as_bytes()).await.unwrap() })
        })
        .collect();
    let mut references = HashSet::new();
    for task in tasks {
        references.insert(task.await.unwrap().id().to_owned());
    }
    assert_eq!(references.len(), 50);
    assert_eq!(store.count(), 50);
}

#[test]
fn a_reference_cannot_name_a_path() {
    for id in ["secret:../../evil", "secret:", "", "secret:0123456789abcdef0123456789abcde/"] {
        assert!(SecretReference::parse(id).is_none(), "{id}");
    }
}

#[test]
fn a_relative_or_empty_directory_is_rejected() {
    for directory in ["relative/path", ""] {
        assert!(OsSecretStore::new(SecretStoreOptions::new(directory), Arc::new(SystemClock)).is_err());
    }
}

fn os_store(directory: &Path) -> OsSecretStore {
    OsSecretStore::new(SecretStoreOptions::new(directory), Arc::new(SystemClock)).unwrap()
}

#[cfg(not(windows))]
#[tokio::test]
async fn other_platforms_fail_closed() {
    let root = tempfile::tempdir().unwrap();
    let store = os_store(&root.path().join("secrets"));
    assert_eq!(store.status().await.availability, SecretStoreAvailability::Unavailable);
    assert!(store.create(b"pw").await.is_err());
    assert_eq!(std::fs::read_dir(root.path()).unwrap().count(), 0);
}

#[cfg(windows)]
mod windows {
    use super::*;
    use std::{fs, path::PathBuf};

    struct ManualClock(Mutex<DateTime<Utc>>);
    impl Clock for ManualClock {
        fn now_utc(&self) -> DateTime<Utc> {
            *self.0.lock().unwrap()
        }
    }

    fn file(directory: &Path, reference: &SecretReference) -> PathBuf {
        directory.join(format!("{}.bin", reference.id().strip_prefix("secret:").unwrap()))
    }

    #[tokio::test]
    async fn the_self_test_leaves_no_files() {
        let root = tempfile::tempdir().unwrap();
        let directory = root.path().join("secrets");
        let status = os_store(&directory).status().await;
        assert_eq!(status.availability, SecretStoreAvailability::Available);
        assert!(status.backend_name.contains("DPAPI"));
        assert_eq!(fs::read_dir(directory).unwrap().count(), 0);
    }

    #[tokio::test]
    async fn a_secret_is_an_encrypted_file_named_by_its_reference() {
        let root = tempfile::tempdir().unwrap();
        let directory = root.path().join("secrets");
        let store = os_store(&directory);
        let secret = b"correct horse battery staple";
        let reference = store.create(secret).await.unwrap();
        let path = file(&directory, &reference);
        let raw = fs::read(&path).unwrap();
        assert!(!raw.windows(secret.len()).any(|part| part == secret), "stored in plaintext");
        assert_eq!(store.read(&reference).await.unwrap().unwrap(), secret);

        store.update(&reference, b"new value").await.unwrap();
        assert_eq!(store.read(&reference).await.unwrap().unwrap(), b"new value");
        // After a restart, and without a temporary file left over.
        assert_eq!(os_store(&directory).read(&reference).await.unwrap().unwrap(), b"new value");
        assert_eq!(fs::read_dir(&directory).unwrap().count(), 1);

        store.delete(&reference).await.unwrap();
        assert!(!path.exists());
        assert!(store.read(&reference).await.unwrap().is_none());
    }

    #[tokio::test]
    async fn missing_reference_and_empty_secret() {
        let root = tempfile::tempdir().unwrap();
        let store = os_store(&root.path().join("secrets"));
        let reference = SecretReference::new_random();
        assert!(store.read(&reference).await.unwrap().is_none());
        store.delete(&reference).await.unwrap();
        store.delete(&reference).await.unwrap();
        assert!(store.create(b"").await.is_err());
    }

    #[tokio::test]
    async fn a_corrupt_file_is_an_error_and_is_kept() {
        let root = tempfile::tempdir().unwrap();
        let store = os_store(root.path());
        let reference = store.create(b"value").await.unwrap();
        let path = file(root.path(), &reference);
        fs::write(&path, [1, 2, 3, 4, 5]).unwrap();
        let error = store.read(&reference).await.unwrap_err();
        assert!(!error.to_string().contains("value"));
        assert!(path.exists());
    }

    #[tokio::test]
    async fn an_unusable_directory_fails_closed() {
        let root = tempfile::tempdir().unwrap();
        // A path below a file can never be created.
        let blocker = root.path().join("blocker");
        fs::write(&blocker, "not a directory").unwrap();
        let store = os_store(&blocker.join("secrets"));

        let status = store.status().await;
        assert_eq!(status.availability, SecretStoreAvailability::Unavailable);
        assert!(!status.detail.unwrap().to_lowercase().contains(&blocker.to_string_lossy().to_lowercase()));

        let reference = SecretReference::new_random();
        assert!(store.create(b"pw").await.is_err());
        assert!(store.read(&reference).await.is_err());
        assert!(store.update(&reference, b"pw").await.is_err());
        assert!(store.delete(&reference).await.is_err());
        assert_eq!(fs::read_dir(root.path()).unwrap().count(), 1);
        assert_eq!(fs::read(&blocker).unwrap(), b"not a directory");
    }

    #[tokio::test]
    async fn the_status_is_reused_until_it_expires() {
        let root = tempfile::tempdir().unwrap();
        let blocker = root.path().join("blocker");
        fs::write(&blocker, "x").unwrap();
        let clock = Arc::new(ManualClock(Mutex::new(Utc::now())));
        let store = OsSecretStore::new(SecretStoreOptions::new(blocker.join("secrets")), clock.clone()).unwrap();
        assert_eq!(store.status().await.availability, SecretStoreAvailability::Unavailable);

        fs::remove_file(&blocker).unwrap();
        assert_eq!(store.status().await.availability, SecretStoreAvailability::Unavailable);

        *clock.0.lock().unwrap() += TimeDelta::minutes(3);
        assert_eq!(store.status().await.availability, SecretStoreAvailability::Available);
    }

    #[tokio::test]
    async fn concurrent_operations_are_safe() {
        let root = tempfile::tempdir().unwrap();
        let store = Arc::new(os_store(&root.path().join("secrets")));
        let tasks: Vec<_> = (0..20)
            .map(|i| {
                let store = store.clone();
                tokio::spawn(async move {
                    let reference = store.create(format!("secret-{i}").as_bytes()).await.unwrap();
                    (i, store.read(&reference).await.unwrap().unwrap())
                })
            })
            .collect();
        for task in tasks {
            let (i, value) = task.await.unwrap();
            assert_eq!(value, format!("secret-{i}").as_bytes());
        }
    }

    /// Driven by hand together with a small .NET program that uses the store of the .NET application.
    /// `MM_DPAPI_DIR` is a temporary directory; `MM_DPAPI_READ` a reference written there by .NET.
    #[tokio::test]
    #[ignore = "needs the .NET application"]
    async fn files_are_shared_with_the_dotnet_application() {
        let directory = PathBuf::from(std::env::var_os("MM_DPAPI_DIR").expect("MM_DPAPI_DIR"));
        let store = os_store(&directory);
        if let Ok(reference) = std::env::var("MM_DPAPI_READ") {
            let reference = SecretReference::parse(&reference).unwrap();
            assert_eq!(store.read(&reference).await.unwrap().unwrap(), "synthetic-from-dotnet-ž".as_bytes());
            store.update(&reference, "synthetic-updated-by-rust-ž".as_bytes()).await.unwrap();
        }
        let created = store.create("synthetic-from-rust-ž".as_bytes()).await.unwrap();
        println!("created {created}");
    }
}
