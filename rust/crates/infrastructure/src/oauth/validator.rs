//! Structure and security rules of registry entries.
//!
//! Entries come from files and user input, so every rule guards against sending authorization codes or tokens to the wrong
//! place: endpoints must be https, redirects must be loopback (or the Windows broker URI), and token audiences are bound to
//! exact, lower-case DNS host names.
use super::inspector::{authorization_host, token_host};
use mailmonitor_core::{
    accounts::MailProtocol,
    authentication::{OAuthAccountTypes, OAuthClientKind, OAuthProviderRegistration, OAuthResource},
};
use std::collections::HashSet;
use url::{Host, Url};

const BROKER_SCHEME: &str = "ms-appx-web";
const BROKER_HOST: &str = "microsoft.aad.brokerplugin";
const MICROSOFT_AUTHORITY_HOST: &str = "login.microsoftonline.com";
const MAX_SCOPE_LENGTH: usize = 512;
const MAX_DISPLAY_NAME_LENGTH: usize = 100;

/// `None` when valid, else a reason that can be logged.
pub(super) fn validate(registration: &OAuthProviderRegistration) -> Option<&'static str> {
    if !is_valid_id(&registration.id) {
        return Some("the identifier must be 1-64 lower-case letters, digits, '.', '_' or '-'");
    }
    let name = &registration.display_name;
    if name.trim().is_empty() || name.encode_utf16().count() > MAX_DISPLAY_NAME_LENGTH {
        return Some("the display name is missing or too long");
    }
    if registration.account_types == OAuthAccountTypes::NONE || registration.account_types.0 > OAuthAccountTypes::BOTH.0 {
        return Some("the account types are invalid");
    }
    if registration.client_id.as_deref().is_some_and(|id| !is_token(id, "._-")) {
        return Some("the client ID contains unsupported characters");
    }
    if registration.tenant.as_deref().is_some_and(|tenant| !is_token(tenant, ".-")) {
        return Some("the tenant contains unsupported characters");
    }
    for (endpoint, reason) in [
        (&registration.authorization_endpoint, "the authorization endpoint must be an absolute https URL"),
        (&registration.token_endpoint, "the token endpoint must be an absolute https URL"),
        (&registration.revocation_endpoint, "the revocation endpoint must be an absolute https URL"),
    ] {
        if endpoint.as_ref().is_some_and(|url| !is_secure_endpoint(url)) {
            return Some(reason);
        }
    }
    if let Some(authority) = &registration.authority
        && !Url::parse(authority).is_ok_and(|url| is_secure_endpoint(&url))
    {
        return Some("the authority must be an absolute https URL");
    }

    match registration.client_kind {
        OAuthClientKind::Msal => {
            let Some(authority) = &registration.authority else {
                return Some("an MSAL registration requires an https authority");
            };
            if registration.client_secret.as_deref().is_some_and(|s| !s.is_empty()) {
                return Some("an MSAL public client must not carry a client secret");
            }
            if !is_microsoft_authority(authority) {
                return Some(
                    "an MSAL authority must be https://login.microsoftonline.com/<tenant> (Microsoft Entra global cloud)",
                );
            }
        }
        OAuthClientKind::NativeAppPkce => {
            if registration.authorization_endpoint.is_none() || registration.token_endpoint.is_none() {
                return Some("a native-app registration requires authorization and token endpoints");
            }
        }
    }

    if registration.redirect_uris.is_empty() {
        return Some("at least one redirect URI is required");
    }
    let mut has_loopback = false;
    for redirect in &registration.redirect_uris {
        if is_loopback_redirect(redirect) {
            has_loopback = true;
        } else if registration.client_kind != OAuthClientKind::Msal
            || !is_broker_redirect(redirect, registration.client_id.as_deref())
        {
            return Some("redirect URIs must be http loopback URIs (127.0.0.1, [::1], localhost) or the WAM broker URI");
        }
    }
    if !has_loopback {
        return Some("a loopback redirect URI is required");
    }

    validate_resources(&registration.resources).or_else(|| {
        (!registration.email_domains.iter().all(|d| is_valid_host_name(d)))
            .then_some("e-mail domains must be lower-case DNS names without wildcards")
    })
}

/// An entry that is not built-in but would obtain tokens for a host of a built-in registration (for example
/// imap.gmail.com) must use its genuine authorization server. Otherwise a foreign server could issue tokens that are sent
/// to Microsoft or Google hosts, or be presented as Microsoft or Google.
pub(super) fn validate_against_built_ins<'a>(
    candidate: &OAuthProviderRegistration,
    existing: impl Iterator<Item = &'a OAuthProviderRegistration>,
) -> Option<String> {
    let hosts = |r: &OAuthProviderRegistration| -> HashSet<String> {
        r.resources.iter().flat_map(|r| &r.allowed_hosts).map(|h| h.to_ascii_lowercase()).collect()
    };
    let wanted = hosts(candidate);
    let same = |left: Option<String>, right: Option<String>| left.is_some() && left == right;
    existing
        .filter(|built_in| built_in.is_built_in && !wanted.is_disjoint(&hosts(built_in)))
        .find(|built_in| {
            candidate.client_kind != built_in.client_kind
                || !same(authorization_host(candidate), authorization_host(built_in))
                || !same(token_host(candidate), token_host(built_in))
        })
        .map(|built_in| {
            format!(
                "resources for hosts of the built-in '{}' registration may only be obtained from its genuine authorization server",
                built_in.id
            )
        })
}

pub(super) fn is_valid_id(id: &str) -> bool {
    id.len() <= 64
        && id.starts_with(|c: char| c.is_ascii_lowercase() || c.is_ascii_digit())
        && id.bytes().all(|b| b.is_ascii_lowercase() || b.is_ascii_digit() || b"._-".contains(&b))
}

/// Letters, digits and `extra`; starts with a letter or digit.
fn is_token(text: &str, extra: &str) -> bool {
    text.len() <= 256
        && text.starts_with(|c: char| c.is_ascii_alphanumeric())
        && text.chars().all(|c| c.is_ascii_alphanumeric() || extra.contains(c))
}

fn has_user_info(url: &Url) -> bool {
    !url.username().is_empty() || url.password().is_some()
}
fn is_empty(part: Option<&str>) -> bool {
    part.is_none_or(str::is_empty)
}

fn is_secure_endpoint(url: &Url) -> bool {
    url.scheme() == "https" && !has_user_info(url) && is_empty(url.fragment()) && !is_empty(url.host_str())
}

/// `https://login.microsoftonline.com/<tenant>`, optionally with a slash at the end.
fn is_microsoft_authority(authority: &str) -> bool {
    Url::parse(authority).is_ok_and(|url| {
        let mut tenant = url.path().split('/').filter(|segment| !segment.is_empty());
        is_secure_endpoint(&url)
            && url.port().is_none()
            && is_empty(url.query())
            && url.host_str() == Some(MICROSOFT_AUTHORITY_HOST)
            && tenant.next().is_some_and(|t| is_token(t, ".-"))
            && tenant.next().is_none()
    })
}

pub(super) fn is_loopback_redirect(url: &Url) -> bool {
    url.scheme() == "http"
        && !has_user_info(url)
        && is_empty(url.query())
        && is_empty(url.fragment())
        && url.path() == "/"
        && matches!(url.host_str(), Some("127.0.0.1" | "[::1]" | "localhost"))
}

fn is_broker_redirect(url: &Url, client_id: Option<&str>) -> bool {
    client_id.is_some_and(|id| {
        url.scheme() == BROKER_SCHEME
            && url.host_str().is_some_and(|h| h.eq_ignore_ascii_case(BROKER_HOST))
            && is_empty(url.query())
            && is_empty(url.fragment())
            && url.path().strip_prefix('/').is_some_and(|path| path.eq_ignore_ascii_case(id))
    })
}

/// A lower-case DNS name with at least two labels; no wildcards, IP addresses or ports.
pub(super) fn is_valid_host_name(host: &str) -> bool {
    let labels: Vec<&str> = host.split('.').collect();
    let valid = |label: &&str| {
        (1..=63).contains(&label.len())
            && label.bytes().all(|b| b.is_ascii_lowercase() || b.is_ascii_digit() || b == b'-')
            && !label.starts_with('-')
            && !label.ends_with('-')
    };
    host.len() <= 253 && labels.len() >= 2 && labels.iter().all(valid) && matches!(Host::parse(host), Ok(Host::Domain(_)))
}

fn validate_resources(resources: &[OAuthResource]) -> Option<&'static str> {
    if resources.is_empty() {
        return Some("at least one resource is required");
    }
    let mut ids = HashSet::new();
    let mut protocols = HashSet::new();
    for resource in resources {
        if !is_valid_id(&resource.id) {
            return Some("a resource identifier is invalid");
        }
        if !ids.insert(&resource.id) {
            return Some("resource identifiers must be unique");
        }
        if resource.protocols.is_empty() {
            return Some("a resource must name at least one protocol");
        }
        for protocol in &resource.protocols {
            if *protocol == MailProtocol::Mock {
                return Some("a resource names an unsupported protocol");
            }
            if !protocols.insert(protocol) {
                return Some("a protocol is served by more than one resource");
            }
        }
        if resource.allowed_hosts.is_empty() {
            return Some("a resource must list at least one allowed host");
        }
        if !resource.allowed_hosts.iter().all(|h| is_valid_host_name(h)) {
            return Some("allowed hosts must be lower-case DNS names without wildcards or IP addresses");
        }
        if !are_valid_scopes(&resource.scopes.read_only) || !are_valid_scopes(&resource.scopes.manage) {
            return Some("a resource must define non-empty read-only and manage scope sets");
        }
    }
    None
}

fn are_valid_scopes(scopes: &[String]) -> bool {
    let valid = |scope: &String| {
        !scope.is_empty()
            && scope.encode_utf16().count() <= MAX_SCOPE_LENGTH
            && !scope.contains(|c: char| c.is_whitespace() || c.is_control())
    };
    !scopes.is_empty() && scopes.iter().all(valid)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn loopback_redirect_rules() {
        for (uri, expected) in [
            ("http://127.0.0.1", true),
            ("http://127.0.0.1/", true),
            ("http://[::1]", true),
            ("http://localhost", true),
            ("http://localhost/callback", false),
            ("http://localhost?x=1", false),
            ("http://localhost.example.com", false),
            ("http://127.0.0.2", false),
            ("https://127.0.0.1", false),
            ("http://user@127.0.0.1", false),
        ] {
            assert_eq!(is_loopback_redirect(&Url::parse(uri).unwrap()), expected, "{uri}");
        }
    }

    #[test]
    fn host_name_rules() {
        for (host, expected) in [
            ("imap.example.org", true),
            ("Imap.example.org", false),
            ("*.example.org", false),
            ("example", false),
            ("192.168.1.1", false),
            ("::1", false),
            ("-bad.example.org", false),
            ("imap.example.org:993", false),
        ] {
            assert_eq!(is_valid_host_name(host), expected, "{host}");
        }
    }
}
