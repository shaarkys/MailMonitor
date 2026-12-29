use crate::service::not_configured_message;
use mailmonitor_core::authentication::{OAuthAccountTypes, OAuthProviderRegistration, TokenError, TokenFailureKind};
use url::Url;

/// Only the Entra global cloud is accepted: the built-in resources' token audience belongs to it.
pub const GLOBAL_AUTHORITY_HOST: &str = "login.microsoftonline.com";
/// Home tenant of personal Microsoft accounts.
pub const CONSUMERS_TENANT_ID: &str = "9188040d-6c67-4c5b-b112-36a304b66dad";

/// One public client: client ID (not a secret) and lower-case tenant.
#[derive(Clone, Debug, PartialEq, Eq, Hash)]
pub struct MicrosoftClientKey {
    pub client_id: String,
    pub tenant: String,
}

impl MicrosoftClientKey {
    /// Always ends with "/".
    pub fn authority(&self) -> Url {
        tenant_authority(&self.tenant)
    }
    /// The authority for an account that is already known: a generic tenant is replaced by the account's home tenant.
    pub(crate) fn authority_for(&self, home_tenant: Option<&str>) -> Url {
        match home_tenant.filter(|t| self.is_generic() && is_tenant(t)) {
            Some(tenant) => tenant_authority(tenant),
            None => self.authority(),
        }
    }
    fn is_generic(&self) -> bool {
        matches!(self.tenant.as_str(), "common" | "organizations" | "consumers")
    }
}

fn tenant_authority(tenant: &str) -> Url {
    Url::parse(&format!("https://{GLOBAL_AUTHORITY_HOST}/{}/", tenant.to_ascii_lowercase()))
        .expect("the tenant pattern allows only host-safe characters")
}

fn is_tenant(tenant: &str) -> bool {
    tenant.len() <= 256
        && tenant.starts_with(|c: char| c.is_ascii_alphanumeric())
        && tenant.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'.' || b == b'-')
}

pub fn create_key(registration: &OAuthProviderRegistration) -> Result<MicrosoftClientKey, TokenError> {
    let client_id =
        registration.client_id.as_deref().filter(|_| registration.is_configured()).ok_or_else(|| {
            TokenError::new(TokenFailureKind::NotConfigured, not_configured_message(&registration.display_name))
        })?;
    Ok(MicrosoftClientKey { client_id: client_id.to_owned(), tenant: resolve_tenant(registration)? })
}

/// The effective authority, always ending with "/".
pub fn resolve_authority(registration: &OAuthProviderRegistration) -> Result<Url, TokenError> {
    resolve_tenant(registration).map(|t| tenant_authority(&t))
}

fn resolve_tenant(registration: &OAuthProviderRegistration) -> Result<String, TokenError> {
    let name = &registration.display_name;
    let not_configured = |message: String| TokenError::new(TokenFailureKind::NotConfigured, message);
    let authority = registration
        .authority
        .as_deref()
        .and_then(|a| Url::parse(a).ok())
        .filter(|u| {
            u.scheme() == "https"
                && u.host_str() == Some(GLOBAL_AUTHORITY_HOST)
                && u.port().is_none()
                && u.username().is_empty()
                && u.password().is_none()
                && u.query().is_none_or(str::is_empty)
                && u.fragment().is_none_or(str::is_empty)
        })
        .ok_or_else(|| {
            not_configured(format!("The {name} registration must use the authority https://{GLOBAL_AUTHORITY_HOST}/<tenant>."))
        })?;
    let segments: Vec<&str> = authority.path().split('/').filter(|s| !s.is_empty()).collect();
    let configured = registration.tenant.as_deref().map(str::trim).filter(|t| !t.is_empty());
    let tenant = configured
        .or(segments.first().copied())
        .filter(|t| segments.len() <= 1 && is_tenant(t))
        .ok_or_else(|| {
            not_configured(format!(
                "The {name} registration has no valid tenant (common, organizations, consumers, a tenant ID or a verified \
                 domain)."
            ))
        })?
        .to_ascii_lowercase();
    Ok(match registration.account_types {
        OAuthAccountTypes::PERSONAL if tenant == "common" => "consumers".into(),
        OAuthAccountTypes::WORK_OR_SCHOOL if tenant == "common" => "organizations".into(),
        _ => tenant,
    })
}
