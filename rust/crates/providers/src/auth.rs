//! Connection and sign-in policy shared by IMAP and POP3 (imap-pop3.md sections 2 and 3, ADR 0016).
//!
//! * There is no plaintext mode. STARTTLS is required when configured; without it the connection is closed.
//! * Credentials are read only after TLS is established.
//! * Passwords use one explicitly chosen mechanism, never APOP, and never go to a Microsoft host, which accepts only OAuth.
//! * An access token is requested and sent only when the host is in the allowed host list of its resource.
use crate::{
    errors::{WireError, WireResult, map_token},
    net::{Stream, Transport},
    options::ProviderOptions,
    sasl::{Sasl, ScramHash},
    tls::{self, TlsTrust},
};
use mailmonitor_core::CancellationToken;
use mailmonitor_core::account_setup::{ProviderPreset, ProviderPresetCatalog};
use mailmonitor_core::accounts::{
    AccountId, AccountSettings, AuthenticationKind, MailProtocol, ServerEndpoint, TransportSecurity,
};
use mailmonitor_core::authentication::{AccessTokenProvider, OAuthProviderRegistry, OAuthResource};
use mailmonitor_core::clock::Clock;
use mailmonitor_core::providers::{ProviderError, ProviderErrorCategory as Category, ProviderResult};
use mailmonitor_core::secrets::SecretStore;
use mailmonitor_security::{ensure_host_allowed, is_host_allowed};
use std::sync::Arc;
use tracing::{error, info, warn};
use zeroize::Zeroizing;

const OAUTH_NOT_AVAILABLE: &str = "OAuth sign-in for IMAP/POP3 arrives in a later phase.";
const NO_STARTTLS: &str =
    "The server does not offer STARTTLS, which this account requires. The connection was closed without sending credentials.";
const INJECTED_DATA: &str =
    "The server sent unprotected data after the STARTTLS answer. The connection was closed without sending credentials.";

/// Everything a provider needs to open connections for one account.
#[derive(Clone)]
pub struct ProviderContext {
    pub account: AccountSettings,
    pub options: Arc<ProviderOptions>,
    pub trust: Arc<TlsTrust>,
    pub secret_store: Option<Arc<dyn SecretStore>>,
    pub token_provider: Option<Arc<dyn AccessTokenProvider>>,
    pub oauth_registry: Option<Arc<dyn OAuthProviderRegistry>>,
    pub clock: Arc<dyn Clock>,
}

fn configuration(message: impl Into<String>) -> ProviderError {
    ProviderError::new(Category::Configuration, message)
}

struct MicrosoftHostsOnly;
impl ProviderPresetCatalog for MicrosoftHostsOnly {
    fn presets(&self) -> &[ProviderPreset] {
        &[]
    }
}

impl ProviderContext {
    pub fn id(&self) -> AccountId {
        self.account.id
    }

    fn server(&self) -> ProviderResult<(&ServerEndpoint, u16)> {
        let server = self.account.server.as_ref().filter(|s| !s.host.trim().is_empty());
        server
            .and_then(|s| Some((s, u16::try_from(s.port).ok().filter(|p| *p > 0)?)))
            .ok_or_else(|| configuration("The server host or port is missing or invalid."))
    }

    /// Checks the settings without any I/O. For OAuth accounts returns the resource the token must belong to.
    pub fn validate(&self, protocol: MailProtocol) -> ProviderResult<Option<OAuthResource>> {
        let account = &self.account;
        if account.protocol != protocol {
            return Err(configuration(format!("The account does not use {protocol:?}.")));
        }
        let (server, _) = self.server()?;
        if account.login_name().trim().is_empty() {
            return Err(configuration("The account has no user name or e-mail address."));
        }
        match account.authentication.kind {
            AuthenticationKind::Password | AuthenticationKind::AppPassword => {
                if account.authentication.password_reference.is_none() {
                    return Err(configuration("The account has no stored password."));
                }
                if MicrosoftHostsOnly.is_oauth_only_host(&server.host) {
                    return Err(ProviderError::new(
                        Category::PolicyBlocked,
                        "Microsoft accepts only OAuth sign-in for this server; the password is not sent.",
                    ));
                }
                Ok(None)
            }
            AuthenticationKind::OAuth2 => self.oauth_resource(protocol, &server.host).map(Some),
            AuthenticationKind::None => Err(configuration("The account has no supported sign-in method.")),
        }
    }

    fn oauth_resource(&self, protocol: MailProtocol, host: &str) -> ProviderResult<OAuthResource> {
        if self.token_provider.is_none() {
            return Err(configuration(OAUTH_NOT_AVAILABLE));
        }
        let registration = self
            .account
            .authentication
            .oauth
            .as_ref()
            .map(|o| o.registration_id.as_str())
            .filter(|id| !id.trim().is_empty())
            .and_then(|id| self.oauth_registry.as_ref()?.find(id));
        let resource = registration
            .and_then(|r| r.find_resource(protocol).cloned())
            .ok_or_else(|| configuration(format!("No OAuth registration for {protocol:?} is configured for this account.")))?;
        if !is_host_allowed(&resource, host) {
            error!(account = %self.id(), resource = %resource.id, "the server is not an allowed host of the OAuth resource; no token is requested or sent");
            return Err(configuration(
                "The configured server is not an allowed recipient of this account's OAuth tokens; no token is sent to it.",
            ));
        }
        Ok(resource)
    }

    /// Opens the TCP connection and TLS and runs `greet` on the protected connection. For STARTTLS `upgrade` runs first on
    /// the plain connection; it returns `false` when the server does not offer the upgrade. All of it shares one time limit.
    pub async fn connect<T>(
        &self,
        cancel: &CancellationToken,
        upgrade: impl AsyncFnOnce(&mut Transport) -> WireResult<bool>,
        greet: impl AsyncFnOnce(Transport) -> WireResult<T>,
    ) -> WireResult<T> {
        let (server, port) = self.server()?;
        let (host, name) = tls::server_name(&server.host)?;
        let id = self.id();
        let work = async {
            let mut tcp = tls::connect_tcp(&host, port).await?;
            if server.security == TransportSecurity::StartTlsRequired {
                let mut plain = Transport::new(Stream::Plain(tcp), self.options.connect_timeout);
                if !upgrade(&mut plain).await? {
                    warn!(account = %id, "the server does not offer STARTTLS; the connection was closed before the sign-in");
                    return Err(WireError::provider(Category::TlsFailure, NO_STARTTLS));
                }
                tcp = plain.into_plain().ok_or_else(|| {
                    warn!(account = %id, "unprotected data arrived after the STARTTLS answer; the connection was closed");
                    WireError::provider(Category::TlsFailure, INJECTED_DATA)
                })?;
            }
            let (stream, tls) = tls::handshake(tcp, name, &self.trust).await.inspect_err(|error| {
                if let WireError::Provider(error) = error {
                    warn!(account = %id, host, port, reason = %error.message, "the TLS connection was rejected");
                }
            })?;
            info!(
                account = %id, host, port, security = ?server.security, tls = tls.version, cipher = %tls.cipher,
                additional_root = tls.via_additional_root, "connected"
            );
            greet(Transport::new(Stream::Tls(Box::new(stream)), self.options.operation_timeout)).await
        };
        tokio::select! {
            biased;
            _ = cancel.cancelled() => Err(WireError::Cancelled),
            result = work => result,
            _ = tokio::time::sleep(self.options.connect_timeout) => {
                Err(WireError::provider(Category::Network, "The connection to the server timed out."))
            }
        }
    }

    /// Reads the credential and chooses the mechanism. `mechanisms` are the SASL names the server offered after TLS.
    pub async fn credentials(
        &self,
        resource: Option<&OAuthResource>,
        mechanisms: &[String],
        login_disabled: bool,
        cancel: &CancellationToken,
    ) -> WireResult<Credentials> {
        let offered = |name: &str| mechanisms.iter().any(|m| m.eq_ignore_ascii_case(name));
        let user = self.account.login_name().to_owned();
        if let Some(resource) = resource {
            let token = self.token(resource, cancel).await?;
            if !offered("XOAUTH2") {
                return Err(configuration("The server does not offer OAuth (XOAUTH2) sign-in.").into());
            }
            return Ok(Credentials::Sasl(Sasl::XOAuth2 { user, token, sent: false }));
        }
        let password = self.password(cancel).await?;
        let failed = |_| WireError::provider(Category::AuthenticationFailed, "The sign-in could not be prepared.");
        if offered("SCRAM-SHA-256") {
            Sasl::scram(ScramHash::Sha256, &user, &password).map(Credentials::Sasl).map_err(failed)
        } else if offered("SCRAM-SHA-1") {
            Sasl::scram(ScramHash::Sha1, &user, &password).map(Credentials::Sasl).map_err(failed)
        } else if offered("PLAIN") {
            Ok(Credentials::Sasl(Sasl::Plain { user, password }))
        } else if offered("LOGIN") {
            Ok(Credentials::Sasl(Sasl::Login { user, password, step: 0 }))
        } else if login_disabled {
            Err(WireError::provider(
                Category::PolicyBlocked,
                "The server does not accept password sign-in for this account (LOGINDISABLED). Use OAuth or ask the provider to enable password access.",
            ))
        } else {
            Ok(Credentials::Command { user, password })
        }
    }

    async fn token(&self, resource: &OAuthResource, cancel: &CancellationToken) -> WireResult<Zeroizing<String>> {
        let provider = self.token_provider.as_ref().ok_or_else(|| configuration(OAUTH_NOT_AVAILABLE))?;
        let token = provider.get_token_silent(&self.account, cancel).await.map_err(|e| map_token(&e))?;
        let value = Zeroizing::new(token.value);
        // The token must belong to the resource whose hosts were checked, and the host is checked again right before use.
        if token.resource_id != resource.id {
            return Err(configuration("The access token was issued for a different resource; it is not sent.").into());
        }
        ensure_host_allowed(resource, &self.server()?.0.host)
            .map_err(|_| configuration("The access token is not valid for this server."))?;
        Ok(value)
    }

    async fn password(&self, cancel: &CancellationToken) -> WireResult<Zeroizing<String>> {
        let unavailable = |message: &str| WireError::provider(Category::CredentialStoreUnavailable, message);
        let store = self.secret_store.as_ref().ok_or_else(|| unavailable("No credential store is available."))?;
        let reference = self
            .account
            .authentication
            .password_reference
            .as_ref()
            .ok_or_else(|| configuration("The account has no stored password."))?;
        let secret = tokio::select! {
            biased;
            _ = cancel.cancelled() => return Err(WireError::Cancelled),
            secret = store.read(reference) => secret.map_err(|_| unavailable("The credential store is unavailable."))?,
        };
        match secret.map(Zeroizing::new) {
            Some(secret) if !secret.is_empty() => Ok(Zeroizing::new(String::from_utf8_lossy(&secret).into_owned())),
            _ => Err(WireError::provider(Category::AuthenticationFailed, "No password is stored for this account.")),
        }
    }
}

pub enum Credentials {
    Sasl(Sasl),
    /// IMAP `LOGIN` or POP3 `USER` and `PASS`.
    Command {
        user: String,
        password: Zeroizing<String>,
    },
}

/// Logs and builds the error for a refused sign-in.
pub fn rejected(id: AccountId, text: &str, alerts: &[String]) -> WireError {
    let error = crate::errors::map_authentication(text, alerts);
    warn!(account = %id, category = ?error.category, "the server rejected the sign-in");
    WireError::Provider(error)
}

pub fn not_confirmed() -> WireError {
    WireError::provider(Category::AuthenticationFailed, "The server did not confirm the sign-in.")
}
