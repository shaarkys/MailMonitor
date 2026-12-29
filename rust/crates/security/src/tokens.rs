//! Client-side binding of a token to its hosts (oauth-security-checklist T1). A host is allowed only when it equals one of the
//! allowed hosts of the resource after conversion to ASCII and without one trailing dot. There are no wildcards. An IP address
//! is allowed only when the same address is listed.
use crate::text::escape_invisible;
use mailmonitor_core::authentication::OAuthResource;
use std::{fmt, net::IpAddr};

const MAX_HOST_LENGTH: usize = 253;

/// Code tried to send a token to a host outside its audience. Never contains token material.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct TokenAudienceViolation {
    pub resource_id: String,
    /// The rejected host as supplied; escape it before display.
    pub host: String,
}
impl fmt::Display for TokenAudienceViolation {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(
            f,
            "Refusing to send a token for resource '{}' to host '{}': the host is not in the resource's allowed host list.",
            escape_invisible(&self.resource_id, 100),
            escape_invisible(&self.host, 255)
        )
    }
}
impl std::error::Error for TokenAudienceViolation {}

pub fn is_host_allowed(resource: &OAuthResource, host: &str) -> bool {
    normalize(host).is_some_and(|host| {
        resource.allowed_hosts.iter().any(|allowed| normalize(allowed).is_some_and(|allowed| allowed == host))
    })
}

pub fn ensure_host_allowed(resource: &OAuthResource, host: &str) -> Result<(), TokenAudienceViolation> {
    if is_host_allowed(resource, host) {
        Ok(())
    } else {
        Err(TokenAudienceViolation { resource_id: resource.id.clone(), host: host.to_owned() })
    }
}

/// IP addresses are a variant of their own, so they can never equal a DNS name.
#[derive(PartialEq, Eq)]
enum Host {
    Ip(IpAddr),
    Name(String),
}

fn normalize(host: &str) -> Option<Host> {
    let host = host.trim();
    let host = host.strip_suffix('.').unwrap_or(host);
    if host.is_empty() || host.len() > MAX_HOST_LENGTH * 4 {
        return None;
    }
    let bare = host.strip_prefix('[').and_then(|h| h.strip_suffix(']')).unwrap_or(host);
    if bare.contains(':') || bare.bytes().all(|b| b.is_ascii_digit() || b == b'.') {
        // Only complete addresses; short forms ("1.2"), numbers and "host:443" are refused.
        return bare.parse().ok().map(Host::Ip);
    }
    let ascii = idna::domain_to_ascii_strict(host).ok()?;
    (!ascii.is_empty() && ascii.len() <= MAX_HOST_LENGTH && !ascii.ends_with('.')).then_some(Host::Name(ascii))
}
