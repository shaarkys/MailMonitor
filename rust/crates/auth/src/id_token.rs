//! Claims of an ID token that came directly from the token endpoint over validated TLS. The signature is not verified:
//! OIDC Core section 3.1.3.7 item 6 accepts TLS instead. The token only binds the account identity; it is never a credential.
use base64::{Engine, engine::general_purpose::URL_SAFE_NO_PAD};
use chrono::{DateTime, TimeDelta, Utc};
use serde_json::{Map, Value};
use zeroize::Zeroizing;

const MAX_TOKEN_LENGTH: usize = 16 * 1024;
const MAX_CLAIM_LENGTH: usize = 512;

/// The reason is a fixed text, safe to log.
#[derive(Debug, PartialEq, Eq)]
pub(crate) struct IdTokenError(pub &'static str);

pub(crate) struct IdTokenClaims(Map<String, Value>);
impl std::fmt::Debug for IdTokenClaims {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str("IdTokenClaims([REDACTED])")
    }
}
impl IdTokenClaims {
    pub fn text(&self, name: &str) -> Option<&str> {
        self.0.get(name)?.as_str().filter(|v| !v.is_empty() && v.len() <= MAX_CLAIM_LENGTH)
    }
    fn time(&self, name: &str) -> Option<DateTime<Utc>> {
        self.0.get(name)?.as_i64().filter(|s| *s >= 0).and_then(|s| DateTime::from_timestamp(s, 0))
    }
}

/// Validates `aud`/`azp`, `exp`, `iat` and `nonce`; the caller checks the issuer.
pub(crate) fn read(
    id_token: Option<&str>,
    client_id: &str,
    nonce: &str,
    now: DateTime<Utc>,
    skew: TimeDelta,
) -> Result<IdTokenClaims, IdTokenError> {
    let token = id_token.filter(|t| t.len() <= MAX_TOKEN_LENGTH).ok_or(IdTokenError("missing or oversized token"))?;
    let mut parts = token.split('.');
    let (Some(_), Some(payload), Some(_), None) = (parts.next(), parts.next(), parts.next(), parts.next()) else {
        return Err(IdTokenError("not a compact JWS"));
    };
    let payload = URL_SAFE_NO_PAD.decode(payload.trim_end_matches('=')).map(Zeroizing::new);
    let payload = payload.map_err(|_| IdTokenError("payload is not base64url"))?;
    let claims = serde_json::from_slice(&payload).map(IdTokenClaims).map_err(|_| IdTokenError("payload is not a JSON object"))?;

    let audiences: Vec<Option<&str>> = match claims.0.get("aud") {
        Some(Value::String(a)) => vec![Some(a)],
        Some(Value::Array(a)) => a.iter().map(Value::as_str).collect(),
        _ => vec![],
    };
    if !audiences.contains(&Some(client_id)) {
        return Err(IdTokenError("issued for a different client"));
    }
    // OIDC Core section 3.1.3.7 items 4 and 5.
    if (audiences.len() > 1 || claims.0.contains_key("azp")) && claims.text("azp") != Some(client_id) {
        return Err(IdTokenError("the authorized party is a different client"));
    }
    if claims.time("exp").ok_or(IdTokenError("no valid exp"))? + skew <= now {
        return Err(IdTokenError("expired"));
    }
    if claims.time("iat").ok_or(IdTokenError("no valid iat"))? - skew > now {
        return Err(IdTokenError("issued in the future"));
    }
    if claims.text("nonce") != Some(nonce) {
        return Err(IdTokenError("nonce mismatch"));
    }
    Ok(claims)
}

pub(crate) struct GoogleIdentity {
    pub subject: String,
    pub email: String,
}
impl std::fmt::Debug for GoogleIdentity {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str("GoogleIdentity([REDACTED])")
    }
}

pub(crate) fn read_google(
    id_token: Option<&str>,
    client_id: &str,
    nonce: &str,
    now: DateTime<Utc>,
    skew: TimeDelta,
) -> Result<GoogleIdentity, IdTokenError> {
    let claims = read(id_token, client_id, nonce, now, skew)?;
    // Google may still use the legacy issuer form.
    if !matches!(claims.text("iss"), Some(crate::google::ISSUER | "accounts.google.com")) {
        return Err(IdTokenError("unexpected issuer"));
    }
    let subject = claims.text("sub").ok_or(IdTokenError("no sub"))?.to_owned();
    let email = claims.text("email").filter(|e| e.contains('@')).ok_or(IdTokenError("no e-mail address"))?.to_owned();
    Ok(GoogleIdentity { subject, email })
}
