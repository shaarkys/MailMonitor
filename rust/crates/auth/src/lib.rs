//! OAuth sign-in: Microsoft through the Windows Web Account Manager (or the system browser) and Google through the
//! system browser (RFC 8252). [`compose`] builds the [`OAuthTokenService`] the application uses as its
//! `AccessTokenProvider`. Tokens, codes, verifiers, state values and e-mail addresses are never logged.

mod browser;
mod google;
mod google_consent;
mod grant_store;
mod http;
mod id_token;
mod loopback;
pub mod microsoft;
mod options;
mod provider;
mod scope_policy;
mod service;
mod token_endpoint;

#[cfg(test)]
mod tests;

pub use browser::{BrowserLauncher, ExternalLauncherBrowser};
pub use google::{GoogleOAuthClient, GoogleSignOutOutcome};
pub use google_consent::{Acknowledgement, GoogleBroadScopeConsent, GoogleBroadScopeRequirement};
pub use http::{HttpFailure, HttpReply, HttpTransport, HttpsTransport};
pub use options::{AuthOptions, BrowserFlowOptions};
pub use provider::{OAuthProviderClient, OAuthTokenRequest, ProviderSignInRequest};
pub use scope_policy::check_scopes;
pub use service::{DEVELOPER_SETUP_DOCUMENT, OAuthTokenService, not_configured_message};

use mailmonitor_core::{
    authentication::{OAuthProviderRegistry, TokenError, TokenFailureKind},
    clock::Clock,
    platform::ExternalLauncher,
    secrets::SecretStore,
};
use std::sync::Arc;

/// What the application supplies.
pub struct AuthDependencies {
    pub registry: Arc<dyn OAuthProviderRegistry>,
    pub secrets: Arc<dyn SecretStore>,
    pub launcher: Arc<dyn ExternalLauncher>,
    pub clock: Arc<dyn Clock>,
    pub options: AuthOptions,
}

pub struct AuthServices {
    /// The application's `AccessTokenProvider`.
    pub tokens: Arc<OAuthTokenService>,
    /// The UI records the confirmed broad-access warning here before a Gmail IMAP/POP sign-in.
    pub google_consent: Arc<GoogleBroadScopeConsent>,
    pub google: Arc<GoogleOAuthClient>,
}

/// Wires the production implementation. Fails on invalid options or when no TLS verifier is available.
pub fn compose(deps: AuthDependencies) -> Result<AuthServices, String> {
    let AuthDependencies { registry, secrets, launcher, clock, options } = deps;
    options.validate()?;
    let http: Arc<dyn HttpTransport> = Arc::new(HttpsTransport::new()?);
    let launcher: Arc<dyn BrowserLauncher> = Arc::new(ExternalLauncherBrowser::new(launcher));
    let google_consent = Arc::new(GoogleBroadScopeConsent::new(clock.clone()));
    let google = Arc::new(GoogleOAuthClient::new(
        http.clone(),
        secrets.clone(),
        launcher.clone(),
        google_consent.clone(),
        options.browser.clone(),
        clock.clone(),
    )?);
    let browser =
        microsoft::MicrosoftBrowserClient::new(http, secrets.clone(), launcher, options.browser.clone(), clock.clone())?;
    #[cfg(windows)]
    let wam = options.use_windows_broker.then(|| {
        microsoft::WamClient::new(Arc::new(microsoft::WindowsWam::new(&options.application_name)), secrets, clock.clone())
            .with_client_capabilities(options.client_capabilities.clone())
    });
    #[cfg(not(windows))]
    let wam = None;
    let microsoft = Arc::new(microsoft::MicrosoftOAuthClient::new(
        Arc::new(microsoft::MicrosoftClientSelector::new(wam, browser)),
        options.interactive_timeout(),
    ));
    let tokens = Arc::new(OAuthTokenService::new(registry, vec![microsoft, google.clone()], clock));
    Ok(AuthServices { tokens, google_consent, google })
}

pub(crate) fn cancelled() -> TokenError {
    TokenError::new(TokenFailureKind::Cancelled, "The operation was cancelled.")
}
