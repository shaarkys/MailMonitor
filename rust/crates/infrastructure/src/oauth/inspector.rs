//! Validation and description of registrations for the advanced settings, with the rules of the loader.
use super::{loader::resolve_redirect, validator};
use mailmonitor_core::authentication::{OAuthClientKind, OAuthProviderRegistration};
use std::sync::Arc;
use url::Url;

/// Every host that receives requests or tokens for a registration, shown before a sign-in with an own registration.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct OAuthRecipientHosts {
    /// The page where the user signs in.
    pub authorization: Option<String>,
    /// Issues the tokens.
    pub token: Option<String>,
    pub revocation: Option<String>,
    /// May receive the access tokens; without duplicates.
    pub resources: Vec<String>,
}

/// `None` when the loader would accept the user's registration, else a reason without secrets.
pub fn validate_custom(candidate: &OAuthProviderRegistration, existing: &[Arc<OAuthProviderRegistration>]) -> Option<String> {
    let mut resolved = candidate.clone();
    resolved.is_built_in = false;
    let redirects: Result<Vec<_>, _> = candidate
        .redirect_uris
        .iter()
        .filter_map(|uri| resolve_redirect(uri.as_str(), candidate.client_id.as_deref()).transpose())
        .collect();
    match redirects {
        Ok(redirects) => resolved.redirect_uris = redirects,
        Err(reason) => return Some(reason.to_owned()),
    }
    if existing.iter().any(|r| r.id.eq_ignore_ascii_case(&candidate.id)) {
        return Some("the identifier is already used by another registration".into());
    }
    validator::validate(&resolved)
        .map(str::to_owned)
        .or_else(|| validator::validate_against_built_ins(&resolved, existing.iter().map(Arc::as_ref)))
}

/// Lower case; `None` when the registration names no such host.
pub fn authorization_host(registration: &OAuthProviderRegistration) -> Option<String> {
    match registration.client_kind {
        OAuthClientKind::Msal => authority_host(registration),
        OAuthClientKind::NativeAppPkce => host(registration.authorization_endpoint.as_ref()),
    }
}

/// Lower case; `None` when the registration names no such host.
pub fn token_host(registration: &OAuthProviderRegistration) -> Option<String> {
    match registration.client_kind {
        OAuthClientKind::Msal => authority_host(registration),
        OAuthClientKind::NativeAppPkce => host(registration.token_endpoint.as_ref()),
    }
}

pub fn describe_recipients(registration: &OAuthProviderRegistration) -> OAuthRecipientHosts {
    let mut resources = Vec::new();
    for name in registration.resources.iter().flat_map(|r| &r.allowed_hosts) {
        let name = name.to_ascii_lowercase();
        if !resources.contains(&name) {
            resources.push(name);
        }
    }
    OAuthRecipientHosts {
        authorization: authorization_host(registration),
        token: token_host(registration),
        revocation: host(registration.revocation_endpoint.as_ref()),
        resources,
    }
}

fn authority_host(registration: &OAuthProviderRegistration) -> Option<String> {
    host(Url::parse(registration.authority.as_deref()?).ok().as_ref())
}

fn host(url: Option<&Url>) -> Option<String> {
    url?.host_str().map(str::to_ascii_lowercase)
}
