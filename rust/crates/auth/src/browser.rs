//! The part of the RFC 8252 flow shared by Google and Microsoft: loopback listener plus system browser.
use crate::{
    loopback::{AuthorizationCallback, CallbackError, LoopbackListener, RedirectStyle},
    options::BrowserFlowOptions,
};
use async_trait::async_trait;
use mailmonitor_core::{CancellationToken, platform::ExternalLauncher};
use oauth2::CsrfToken;
use std::sync::Arc;
use tracing::warn;
use url::Url;

/// Opens the authorization URL in the system browser; never an embedded web view.
#[async_trait]
pub trait BrowserLauncher: Send + Sync {
    /// `false` when no browser could be started.
    async fn open(&self, url: &Url) -> bool;
}

pub struct ExternalLauncherBrowser(Arc<dyn ExternalLauncher>);
impl ExternalLauncherBrowser {
    pub fn new(launcher: Arc<dyn ExternalLauncher>) -> Self {
        Self(launcher)
    }
}

#[async_trait]
impl BrowserLauncher for ExternalLauncherBrowser {
    async fn open(&self, url: &Url) -> bool {
        if url.scheme() != "https" {
            return false;
        }
        let (launcher, url) = (self.0.clone(), url.clone());
        tokio::task::spawn_blocking(move || launcher.open_url(&url)).await.unwrap_or(false)
    }
}

#[derive(Debug, PartialEq, Eq)]
pub(crate) enum BrowserFlowError {
    ListenerFailed,
    BrowserNotOpened,
    TimedOut,
    Cancelled,
    TooManyInvalidRequests,
}

/// 256 bits from the CSPRNG, base64url: used for `state` and `nonce`.
pub(crate) fn random_value() -> CsrfToken {
    CsrfToken::new_random_len(32)
}

/// Runs one authorization request. `authorization_url` gets the redirect URI. Returns the callback, whose `state` was
/// verified, and the redirect URI. The port is closed when this returns or is dropped.
pub(crate) async fn authorize(
    browser: &dyn BrowserLauncher,
    options: &BrowserFlowOptions,
    style: RedirectStyle,
    state: &CsrfToken,
    authorization_url: impl FnOnce(&str) -> Url,
    cancel: &CancellationToken,
) -> Result<(AuthorizationCallback, String), BrowserFlowError> {
    let listener = LoopbackListener::start(style).map_err(|e| {
        tracing::error!(error = ?e.kind(), "the sign-in listener could not be started");
        BrowserFlowError::ListenerFailed
    })?;
    let redirect_uri = listener.redirect_uri.clone();
    let url = authorization_url(&redirect_uri);
    let flow = async {
        let opened = tokio::select! {
            biased;
            () = cancel.cancelled() => return Err(BrowserFlowError::Cancelled),
            opened = browser.open(&url) => opened,
        };
        if !opened {
            warn!("the system browser could not be opened for the sign-in");
            return Err(BrowserFlowError::BrowserNotOpened);
        }
        listener.wait_for_callback(state.secret(), options, cancel).await.map_err(|e| match e {
            CallbackError::Cancelled => BrowserFlowError::Cancelled,
            CallbackError::TooManyInvalidRequests => BrowserFlowError::TooManyInvalidRequests,
        })
    };
    let callback = tokio::time::timeout(options.interactive_timeout, flow).await.map_err(|_| BrowserFlowError::TimedOut)??;
    Ok((callback, redirect_uri))
}
