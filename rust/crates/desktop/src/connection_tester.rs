//! Connection tests of the account wizard and the accounts window, on short-lived providers that monitoring never uses.

use crate::app::App;
use async_trait::async_trait;
use mailmonitor_application::accounts::{AccountService, connection_policy};
use mailmonitor_core::{
    accounts::{AccountSettings, MailProtocol},
    clock::Clock,
    messages::MailFolder,
    providers::{MailProvider, MailProviderFactory, ProviderCapabilities, ProviderErrorCategory, ProviderResult},
    secrets::{SecretReference, SecretStore, SecretStoreAvailability, SecretStoreError, SecretStoreStatus},
};
use mailmonitor_providers::{MockProviderFactory, NetworkProviderFactory, ProviderOptions};
use std::sync::Arc;
use tokio_util::sync::CancellationToken;
use zeroize::Zeroizing;

#[derive(Clone, Debug, Default)]
pub struct TestOutcome {
    /// Of the server; only meaningful without a failure.
    pub capabilities: ProviderCapabilities,
    /// Category and provider detail (English, sanitized, never a credential).
    pub failure: Option<(ProviderErrorCategory, Option<String>)>,
    pub folders: Vec<MailFolder>,
    /// The test succeeded, but the folders could not be listed.
    pub folder_list_failed: bool,
}

impl TestOutcome {
    pub fn failed(category: ProviderErrorCategory, detail: Option<String>) -> Self {
        Self { failure: Some((category, detail)), ..Default::default() }
    }
    pub fn success(&self) -> bool {
        self.failure.is_none()
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Cancelled;

pub type TypedPassword = Zeroizing<Vec<u8>>;

#[async_trait]
pub trait ConnectionTest: Send + Sync {
    /// Connects, signs in, reads the capabilities and disconnects. A typed password is used for this test only and stays in
    /// memory; without one the stored credentials are used, but only for the server they are stored for.
    async fn test(
        &self,
        account: AccountSettings,
        password: Option<TypedPassword>,
        list_folders: bool,
        cancel: CancellationToken,
    ) -> Result<TestOutcome, Cancelled>;
}

#[derive(Clone)]
pub struct ConnectionTester {
    accounts: Arc<AccountService>,
    /// Providers that use the stored credentials.
    factories: Vec<Arc<dyn MailProviderFactory>>,
    clock: Arc<dyn Clock>,
}

impl ConnectionTester {
    pub fn new(app: &App) -> Self {
        let services = &app.services;
        let mock = MockProviderFactory::new(services.clock.clone(), Default::default());
        Self {
            accounts: services.accounts.clone(),
            factories: vec![services.network.clone(), Arc::new(mock)],
            clock: services.clock.clone(),
        }
    }

    /// A stored password or an OAuth token must never reach another host than the one it is stored for.
    async fn would_expose_stored_credentials(&self, account: &AccountSettings, typed: bool) -> bool {
        match self.accounts.get_accounts().await {
            Ok(accounts) => accounts.iter().find(|a| a.id == account.id).is_some_and(|stored| {
                connection_policy::changes_oauth_server(stored, account)
                    || !typed && connection_policy::requires_new_password(stored, account)
            }),
            // Without the stored account nothing proves that its credentials belong to this server.
            Err(_) => !typed,
        }
    }

    fn provider(&self, account: &AccountSettings, password: Option<TypedPassword>) -> ProviderResult<Arc<dyn MailProvider>> {
        let configuration =
            |text: &str| mailmonitor_core::providers::ProviderError::new(ProviderErrorCategory::Configuration, text);
        let Some(password) = password else {
            let factory = self.factories.iter().find(|f| f.supports(account.protocol));
            return factory.ok_or_else(|| configuration("No mail provider is available for this protocol."))?.create(account);
        };
        if !matches!(account.protocol, MailProtocol::Imap | MailProtocol::Pop3) {
            return Err(configuration("A password can only be tested for IMAP and POP3 accounts."));
        }
        // The only secret this factory knows is the typed one: the test can neither read nor write stored secrets.
        let secret = TransientSecretStore::new(password);
        let mut account = account.clone();
        account.authentication.password_reference = Some(secret.reference.clone());
        NetworkProviderFactory::new(ProviderOptions::default(), Some(Arc::new(secret)))?
            .with_clock(self.clock.clone())
            .create(&account)
    }

    async fn run(
        &self,
        account: AccountSettings,
        password: Option<TypedPassword>,
        list_folders: bool,
        cancel: CancellationToken,
    ) -> TestOutcome {
        if self.would_expose_stored_credentials(&account, password.is_some()).await {
            tracing::warn!(account = %account.id, "Connection test refused: the stored credentials belong to another server");
            let detail = "The stored credentials belong to another server.".to_owned();
            return TestOutcome::failed(ProviderErrorCategory::Configuration, Some(detail));
        }
        let provider = match self.provider(&account, password) {
            Ok(provider) => provider,
            Err(error) => return TestOutcome::failed(error.category, Some(error.message)),
        };
        let outcome = match provider.test_connection(&cancel).await {
            Ok(result) if result.success => {
                let mut outcome = TestOutcome { capabilities: result.capabilities, ..Default::default() };
                if list_folders && result.capabilities.has(ProviderCapabilities::FOLDERS) {
                    match provider.get_folders(&cancel).await {
                        Ok(folders) => outcome.folders = folders,
                        Err(error) => {
                            tracing::warn!(account = %account.id, category = ?error.category, "Listing the folders during the connection test failed");
                            outcome.folder_list_failed = true;
                        }
                    }
                }
                outcome
            }
            Ok(result) => TestOutcome::failed(result.error_category.unwrap_or(ProviderErrorCategory::Unknown), result.detail),
            Err(error) => TestOutcome::failed(error.category, Some(error.message)),
        };
        provider.disconnect().await;
        let category = outcome.failure.as_ref().map(|(category, _)| *category);
        tracing::info!(account = %account.id, protocol = ?account.protocol, ?category, folders = outcome.folders.len(), "Connection test finished");
        outcome
    }
}

#[async_trait]
impl ConnectionTest for ConnectionTester {
    async fn test(
        &self,
        account: AccountSettings,
        password: Option<TypedPassword>,
        list_folders: bool,
        cancel: CancellationToken,
    ) -> Result<TestOutcome, Cancelled> {
        if cancel.is_cancelled() {
            return Err(Cancelled);
        }
        // Not on the UI thread: a TLS handshake is work for the processor.
        let (tester, token) = (self.clone(), cancel.clone());
        let task = tokio::spawn(async move { tester.run(account, password, list_folders, token).await });
        let outcome = task.await.unwrap_or_else(|_| TestOutcome::failed(ProviderErrorCategory::Unknown, None));
        if cancel.is_cancelled() { Err(Cancelled) } else { Ok(outcome) }
    }
}

/// Holds the typed password of one test in memory, hands out copies and refuses every write.
struct TransientSecretStore {
    secret: TypedPassword,
    reference: SecretReference,
}

impl TransientSecretStore {
    fn new(secret: TypedPassword) -> Self {
        Self { secret, reference: SecretReference::new_random() }
    }
}

fn read_only<T>() -> Result<T, SecretStoreError> {
    Err(SecretStoreError("The credential store of a connection test is read-only.".into()))
}

#[async_trait]
impl SecretStore for TransientSecretStore {
    async fn status(&self) -> SecretStoreStatus {
        SecretStoreStatus {
            availability: SecretStoreAvailability::Available,
            backend_name: "memory (connection test)".into(),
            detail: None,
        }
    }
    async fn create(&self, _: &[u8]) -> Result<SecretReference, SecretStoreError> {
        read_only()
    }
    async fn update(&self, _: &SecretReference, _: &[u8]) -> Result<(), SecretStoreError> {
        read_only()
    }
    async fn read(&self, reference: &SecretReference) -> Result<Option<Vec<u8>>, SecretStoreError> {
        Ok((*reference == self.reference).then(|| self.secret.to_vec()))
    }
    async fn delete(&self, _: &SecretReference) -> Result<(), SecretStoreError> {
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::account_form::testing::{Fixture, imap_account};
    use mailmonitor_core::{
        accounts::{AuthenticationKind, OAuthAccountSettings},
        clock::SystemClock,
    };
    use std::sync::atomic::{AtomicUsize, Ordering};

    #[derive(Default)]
    struct CountingFactory(AtomicUsize);

    impl MailProviderFactory for CountingFactory {
        fn supports(&self, protocol: MailProtocol) -> bool {
            protocol != MailProtocol::Mock
        }
        fn expected_capabilities(&self, _: &AccountSettings) -> ProviderCapabilities {
            ProviderCapabilities::NONE
        }
        fn create(&self, _: &AccountSettings) -> ProviderResult<Arc<dyn MailProvider>> {
            self.0.fetch_add(1, Ordering::Relaxed);
            Err(mailmonitor_core::providers::ProviderError::new(ProviderErrorCategory::Network, "not in a test"))
        }
    }

    fn tester(fixture: &Fixture, factories: Vec<Arc<dyn MailProviderFactory>>) -> ConnectionTester {
        ConnectionTester { accounts: fixture.accounts.clone(), factories, clock: Arc::new(SystemClock) }
    }

    #[tokio::test]
    async fn stored_credentials_are_never_sent_to_another_host() {
        for kind in [AuthenticationKind::Password, AuthenticationKind::OAuth2] {
            let fixture = Fixture::new();
            let mut stored = imap_account();
            stored.authentication.kind = kind;
            if kind == AuthenticationKind::OAuth2 {
                stored.authentication.oauth = Some(OAuthAccountSettings {
                    registration_id: "example".into(),
                    mode: Default::default(),
                    provider_account_id: None,
                });
            }
            let stored = fixture.add(stored).await;
            let factory = Arc::new(CountingFactory::default());
            let tester = tester(&fixture, vec![factory.clone()]);

            let mut edited = stored.clone();
            edited.server.as_mut().unwrap().host = "imap.example.net".into();
            let outcome = tester.test(edited, None, false, CancellationToken::new()).await.unwrap();
            assert_eq!(outcome.failure.unwrap().0, ProviderErrorCategory::Configuration);
            assert_eq!(factory.0.load(Ordering::Relaxed), 0);

            let outcome = tester.test(stored, None, false, CancellationToken::new()).await.unwrap();
            assert_eq!(outcome.failure.unwrap().0, ProviderErrorCategory::Network);
            assert_eq!(factory.0.load(Ordering::Relaxed), 1);
        }
    }

    #[tokio::test]
    async fn unsupported_protocols_and_cancellation() {
        let fixture = Fixture::new();
        let tester = tester(&fixture, vec![]);
        let mut account = imap_account();
        account.protocol = MailProtocol::Mock;
        for password in [None, Some(Zeroizing::new(b"x".to_vec()))] {
            let outcome = tester.test(account.clone(), password, false, CancellationToken::new()).await.unwrap();
            assert_eq!(outcome.failure.unwrap().0, ProviderErrorCategory::Configuration);
        }
        let cancel = CancellationToken::new();
        cancel.cancel();
        assert_eq!(tester.test(account, None, false, cancel).await.unwrap_err(), Cancelled);
    }

    #[tokio::test]
    async fn the_transient_store_hands_out_copies_and_refuses_writes() {
        let store = TransientSecretStore::new(Zeroizing::new(b"pw".to_vec()));
        store.read(&store.reference).await.unwrap().unwrap()[0] = 0;
        assert_eq!(store.read(&store.reference).await.unwrap().unwrap(), b"pw");
        assert_eq!(store.read(&SecretReference::new_random()).await.unwrap(), None);
        assert!(store.create(b"x").await.is_err());
        assert!(store.update(&store.reference, b"x").await.is_err());
    }
}
