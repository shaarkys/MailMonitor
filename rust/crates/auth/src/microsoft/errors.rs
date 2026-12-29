//! Failures of Microsoft sign-in and their mapping to [`TokenFailureKind`] (microsoft.md section 8). The mapping uses
//! the category, the error code and the AADSTS number, never the description text. Descriptions can contain the user's
//! sign-in name, so neither `Debug` nor `Display` nor the mapped message shows them.
use crate::token_endpoint::EndpointError;
use mailmonitor_core::authentication::{TokenError, TokenFailureKind};
use std::fmt;
use uuid::Uuid;

/// The variants correspond to MSAL's exception types.
#[derive(Clone)]
pub enum MicrosoftError {
    /// The user has to sign in, consent or satisfy a policy.
    UiRequired { code: String, description: String, correlation_id: Option<String> },
    /// The identity platform or the broker refused the request. `status` is 0 without an HTTP response.
    Service { code: String, status: u16, description: String, correlation_id: Option<String> },
    /// A local condition, e.g. `authentication_canceled`.
    Client { code: String },
    /// The service could not be reached.
    Network,
    /// The caller cancelled.
    Cancelled,
    /// Already mapped, e.g. unavailable secret storage. Reported unchanged.
    Token(TokenError),
}

impl MicrosoftError {
    pub(crate) fn user_cancelled() -> Self {
        Self::Client { code: "authentication_canceled".into() }
    }
    pub(crate) fn unknown_account() -> Self {
        Self::UiRequired {
            code: "user_null".into(),
            description: "The account is not known to this application.".into(),
            correlation_id: None,
        }
    }
    fn parts(&self) -> (&str, Option<&str>, Option<&str>) {
        match self {
            Self::UiRequired { code, description, correlation_id } | Self::Service { code, description, correlation_id, .. } => {
                (code, Some(description), correlation_id.as_deref())
            }
            Self::Client { code } => (code, None, None),
            Self::Network => ("network", None, None),
            Self::Cancelled => ("cancelled", None, None),
            Self::Token(_) => ("token", None, None),
        }
    }
}

impl fmt::Display for MicrosoftError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        let (code, _, correlation) = self.parts();
        write!(f, "{code}")?;
        if let Some(number) = extract_aadsts_code(self) {
            write!(f, ", AADSTS{number}")?;
        }
        if let Some(id) = correlation.and_then(|c| Uuid::try_parse(c).ok()) {
            write!(f, ", correlation {id}")?;
        }
        Ok(())
    }
}
impl fmt::Debug for MicrosoftError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "MicrosoftError({self})")
    }
}

impl From<TokenError> for MicrosoftError {
    fn from(error: TokenError) -> Self {
        Self::Token(error)
    }
}

impl From<EndpointError> for MicrosoftError {
    fn from(error: EndpointError) -> Self {
        match error {
            EndpointError::Cancelled => Self::Cancelled,
            EndpointError::Transport(_) => Self::Network,
            EndpointError::OAuth { code, status, description, suberror, correlation_id } => {
                let description = description.unwrap_or_default();
                // MSAL raises these two as "UI required" and reads the consent classification from the suberror.
                if matches!(code.as_str(), "invalid_grant" | "interaction_required") {
                    let code = suberror.filter(|s| s == "consent_required").unwrap_or(code);
                    Self::UiRequired { code, description, correlation_id }
                } else {
                    Self::Service { code, status, description, correlation_id }
                }
            }
        }
    }
}

/// The number of the first `AADSTSnnnnn` in the description.
pub fn extract_aadsts_code(error: &MicrosoftError) -> Option<u32> {
    let text = error.parts().1?;
    text.match_indices("AADSTS").find_map(|(at, tag)| {
        let preceded = text[..at].chars().next_back().is_some_and(|c| c.is_alphanumeric() || c == '_');
        let rest = &text[at + tag.len()..];
        let end = rest.find(|c: char| !c.is_ascii_digit()).unwrap_or(rest.len());
        let followed = rest[end..].starts_with(|c: char| c.is_alphanumeric() || c == '_');
        (!preceded && !followed && (4..=8).contains(&end)).then(|| rest[..end].parse().ok()).flatten()
    })
}

fn classify_number(number: u32) -> Option<TokenFailureKind> {
    use TokenFailureKind::*;
    Some(match number {
        65001 | 65004 | 90094 | 90095 => ConsentRequired,
        53000..=53004 | 50105 | 50057 => PolicyBlocked,
        50173 => Revoked,
        50076 | 50079 | 50158 | 50055 | 50074 | 50078 | 70008 | 700082 | 70043 => InteractionRequired,
        700016 | 50011 | 7000218 | 70002 | 50194 | 500208 | 9002331 | 70011 | 50020 | 16000 | 500011 => NotConfigured,
        _ => return None,
    })
}

fn classify(error: &MicrosoftError, number: Option<u32>) -> TokenFailureKind {
    use TokenFailureKind::*;
    let known = number.and_then(classify_number);
    match error {
        MicrosoftError::UiRequired { code, .. } => match known {
            Some(kind @ (ConsentRequired | PolicyBlocked | Revoked)) => kind,
            _ if code == "consent_required" => ConsentRequired,
            _ if number.is_none() && code == "invalid_grant" => Revoked,
            _ => InteractionRequired,
        },
        // The number is more specific: Conditional Access blocks also arrive as "access_denied".
        MicrosoftError::Service { code, status, .. } => known.unwrap_or(match code.as_str() {
            "consent_required" | "access_denied" => ConsentRequired,
            _ if *status == 429 || *status >= 500 => Network,
            "service_not_available" | "request_timeout" | "request_throttled" | "temporarily_unavailable" => Network,
            "invalid_grant" => Revoked,
            _ => Unknown,
        }),
        MicrosoftError::Client { code } => match code.as_str() {
            "authentication_canceled" => Cancelled,
            "request_timeout" => Network,
            "access_denied" => ConsentRequired,
            "user_null" | "no_account_for_login_hint" => InteractionRequired,
            _ => Unknown,
        },
        MicrosoftError::Network => Network,
        MicrosoftError::Cancelled => Cancelled,
        MicrosoftError::Token(e) => e.kind,
    }
}

/// The message holds only the AADSTS number and the correlation ID, both safe to show.
pub fn map_error(error: &MicrosoftError) -> TokenError {
    use TokenFailureKind::*;
    if let MicrosoftError::Token(error) = error {
        return error.clone();
    }
    let number = extract_aadsts_code(error);
    let kind = classify(error, number);
    let mut message = match kind {
        InteractionRequired => "Microsoft requires you to sign in again.",
        ConsentRequired => {
            "Permission to access the mailbox has not been granted. Sign in again and accept the permission request; in an \
             organization an administrator may have to approve the application."
        }
        PolicyBlocked => "Your organization's sign-in policy blocks this application or this device. Contact your administrator.",
        Revoked => "The sign-in was revoked (for example after a password change). Sign in again.",
        NotConfigured => {
            "The Microsoft application registration does not match this account or is incomplete (check the client ID, tenant, \
             redirect URIs and supported account types)."
        }
        Network => "The Microsoft sign-in service could not be reached or is temporarily unavailable.",
        Cancelled => "The sign-in was cancelled.",
        Unknown => "Microsoft sign-in failed.",
    }
    .to_owned();
    if let Some(number) = number {
        message += &format!(" (AADSTS{number})");
    }
    if let Some(id) = error.parts().2.and_then(|c| Uuid::try_parse(c).ok()) {
        message += &format!(" Correlation ID: {id}.");
    }
    TokenError::new(kind, message)
}
