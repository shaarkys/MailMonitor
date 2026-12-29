use crate::{auth::ProviderContext, imap, imap::ImapProvider, options::ProviderOptions, pop3, pop3::Pop3Provider, tls::TlsTrust};
use mailmonitor_core::accounts::{AccountSettings, MailProtocol};
use mailmonitor_core::authentication::{AccessTokenProvider, OAuthProviderRegistry};
use mailmonitor_core::clock::{Clock, SystemClock};
use mailmonitor_core::providers::{
    MailProvider, MailProviderFactory, ProviderCapabilities, ProviderError, ProviderErrorCategory, ProviderResult,
};
use mailmonitor_core::secrets::SecretStore;
use std::sync::Arc;

/// Creates [`ImapProvider`] and [`Pop3Provider`] instances (ADR 0002). Creation performs no network access; a provider
/// connects when it is used.
pub struct NetworkProviderFactory {
    options: Arc<ProviderOptions>,
    trust: Arc<TlsTrust>,
    secret_store: Option<Arc<dyn SecretStore>>,
    token_provider: Option<Arc<dyn AccessTokenProvider>>,
    oauth_registry: Option<Arc<dyn OAuthProviderRegistry>>,
    clock: Arc<dyn Clock>,
}

impl NetworkProviderFactory {
    /// Without a secret store password accounts fail with `CredentialStoreUnavailable`; without [`Self::with_oauth`] OAuth
    /// accounts fail with `Configuration`.
    pub fn new(options: ProviderOptions, secret_store: Option<Arc<dyn SecretStore>>) -> ProviderResult<Self> {
        options.validate()?;
        let trust = Arc::new(TlsTrust::new(&options)?);
        Ok(Self {
            options: Arc::new(options),
            trust,
            secret_store,
            token_provider: None,
            oauth_registry: None,
            clock: Arc::new(SystemClock),
        })
    }

    pub fn with_oauth(mut self, tokens: Arc<dyn AccessTokenProvider>, registry: Arc<dyn OAuthProviderRegistry>) -> Self {
        self.token_provider = Some(tokens);
        self.oauth_registry = Some(registry);
        self
    }

    pub fn with_clock(mut self, clock: Arc<dyn Clock>) -> Self {
        self.clock = clock;
        self
    }

    fn context(&self, account: &AccountSettings) -> ProviderContext {
        ProviderContext {
            account: account.clone(),
            options: self.options.clone(),
            trust: self.trust.clone(),
            secret_store: self.secret_store.clone(),
            token_provider: self.token_provider.clone(),
            oauth_registry: self.oauth_registry.clone(),
            clock: self.clock.clone(),
        }
    }
}

impl MailProviderFactory for NetworkProviderFactory {
    fn supports(&self, protocol: MailProtocol) -> bool {
        matches!(protocol, MailProtocol::Imap | MailProtocol::Pop3)
    }

    /// An estimate before the first connection (capabilities.md sections 2 and 3); the provider corrects it later.
    fn expected_capabilities(&self, account: &AccountSettings) -> ProviderCapabilities {
        match account.protocol {
            MailProtocol::Imap => imap::BASE_CAPABILITIES,
            MailProtocol::Pop3 => pop3::expected_capabilities(account),
            _ => ProviderCapabilities::NONE,
        }
    }

    fn create(&self, account: &AccountSettings) -> ProviderResult<Arc<dyn MailProvider>> {
        match account.protocol {
            MailProtocol::Imap => Ok(Arc::new(ImapProvider::new(self.context(account)))),
            MailProtocol::Pop3 => Ok(Arc::new(Pop3Provider::new(self.context(account)))),
            other => Err(ProviderError::new(
                ProviderErrorCategory::Configuration,
                format!("The protocol {other:?} is not supported by the network providers."),
            )),
        }
    }
}
