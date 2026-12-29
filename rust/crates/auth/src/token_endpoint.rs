//! Token requests through the `oauth2` crate. The crate builds the requests and parses successful responses; this module
//! adds the transport policy it lacks: no redirects, time and size limits, cancellation and log-safe errors.
use crate::{http::HttpTransport, options::BrowserFlowOptions};
use chrono::TimeDelta;
use mailmonitor_core::CancellationToken;
use oauth2::{
    AsyncHttpClient, AuthType, AuthUrl, AuthorizationCode, ClientId, ClientSecret, EndpointNotSet, EndpointSet, ExtraTokenFields,
    HttpRequest, HttpResponse, PkceCodeVerifier, RedirectUrl, RefreshToken, RequestTokenError, Scope, StandardRevocableToken,
    StandardTokenResponse, TokenResponse, TokenUrl,
    basic::{BasicErrorResponse, BasicRevocationErrorResponse, BasicTokenIntrospectionResponse, BasicTokenType},
};
use serde::{Deserialize, Serialize};
use std::{borrow::Cow, fmt, pin::Pin, sync::Arc};
use url::{Url, form_urlencoded};
use zeroize::{Zeroize, Zeroizing};

const MAX_STRING_LENGTH: usize = 16 * 1024;

#[derive(Default, Deserialize, Serialize)]
pub(crate) struct ExtraFields {
    #[serde(default)]
    id_token: Option<String>,
    #[serde(default)]
    client_info: Option<String>,
    #[serde(default)]
    refresh_token_expires_in: Option<u32>,
}
impl fmt::Debug for ExtraFields {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str("ExtraFields([REDACTED])")
    }
}
impl Drop for ExtraFields {
    fn drop(&mut self) {
        self.id_token.zeroize();
    }
}
impl ExtraTokenFields for ExtraFields {}

pub(crate) type RawTokenResponse = StandardTokenResponse<ExtraFields, BasicTokenType>;

pub(crate) type OAuthClient = oauth2::Client<
    BasicErrorResponse,
    RawTokenResponse,
    BasicTokenIntrospectionResponse,
    StandardRevocableToken,
    BasicRevocationErrorResponse,
    EndpointSet,
    EndpointNotSet,
    EndpointNotSet,
    EndpointNotSet,
    EndpointSet,
>;

/// The secret of an installed app is not confidential; it is sent in the body when configured.
pub(crate) fn oauth_client(client_id: &str, client_secret: Option<&str>, authorization: &Url, token: &Url) -> OAuthClient {
    let client = oauth2::Client::new(ClientId::new(client_id.to_owned()))
        .set_auth_type(AuthType::RequestBody)
        .set_auth_uri(AuthUrl::from_url(authorization.clone()))
        .set_token_uri(TokenUrl::from_url(token.clone()));
    match client_secret.filter(|s| !s.is_empty()) {
        Some(secret) => client.set_client_secret(ClientSecret::new(secret.to_owned())),
        None => client,
    }
}

/// Values of a successful token response, wiped on drop.
pub(crate) struct Tokens {
    pub access_token: Zeroizing<String>,
    pub expires_in: TimeDelta,
    pub refresh_token: Option<Zeroizing<String>>,
    pub scopes: Option<Vec<String>>,
    pub id_token: Option<Zeroizing<String>>,
    pub client_info: Option<String>,
    /// Google limits the lifetime of some grants (`refresh_token_expires_in`).
    pub time_limited: bool,
}
impl fmt::Debug for Tokens {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "Tokens(expires_in={}s, values=[REDACTED])", self.expires_in.num_seconds())
    }
}

#[derive(Clone, PartialEq, Eq, thiserror::Error)]
pub(crate) enum EndpointError {
    /// An OAuth error response (RFC 6749 section 5.2). `code` is sanitized or "unknown".
    #[error("the endpoint answered '{code}' (HTTP {status})")]
    OAuth {
        code: String,
        status: u16,
        /// Provider text that may name the user: only searched for an AADSTS number.
        description: Option<String>,
        suberror: Option<String>,
        correlation_id: Option<String>,
    },
    #[error("{0}")]
    Transport(&'static str),
    #[error("the operation was cancelled")]
    Cancelled,
}
impl fmt::Debug for EndpointError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        fmt::Display::fmt(self, f)
    }
}

/// Keeps OAuth error codes to a safe, short subset.
pub(crate) fn sanitize_error_code(value: &str) -> Option<&str> {
    let safe = |b: u8| b.is_ascii_alphanumeric() || matches!(b, b'_' | b'-' | b'.');
    ((1..=64).contains(&value.len()) && value.bytes().all(safe)).then_some(value)
}

#[derive(Clone)]
pub(crate) struct TokenEndpoint {
    transport: Arc<dyn HttpTransport>,
    timeout: std::time::Duration,
    max_response_bytes: usize,
}

struct Call<'a> {
    endpoint: &'a TokenEndpoint,
    cancel: &'a CancellationToken,
}

impl<'c> AsyncHttpClient<'c> for Call<'_> {
    type Error = EndpointError;
    type Future = Pin<Box<dyn Future<Output = Result<HttpResponse, EndpointError>> + Send + 'c>>;

    fn call(&'c self, request: HttpRequest) -> Self::Future {
        Box::pin(async move {
            let url = Url::parse(&request.uri().to_string()).map_err(|_| EndpointError::Transport("invalid endpoint URL"))?;
            let body = self.endpoint.post(&url, Zeroizing::new(request.into_body()), self.cancel).await?;
            // The crate takes a plain buffer; it is parsed and dropped immediately.
            Ok(HttpResponse::new(body.to_vec()))
        })
    }
}

impl TokenEndpoint {
    pub fn new(transport: Arc<dyn HttpTransport>, options: &BrowserFlowOptions) -> Self {
        Self { transport, timeout: options.http_timeout, max_response_bytes: options.max_response_bytes }
    }

    pub async fn exchange_code(
        &self,
        client: &OAuthClient,
        code: &str,
        verifier: PkceCodeVerifier,
        redirect_uri: &str,
        extra: &[(&'static str, String)],
        cancel: &CancellationToken,
    ) -> Result<Tokens, EndpointError> {
        let redirect = RedirectUrl::new(redirect_uri.to_owned()).map_err(|_| EndpointError::Transport("invalid redirect URI"))?;
        let mut request = client
            .exchange_code(AuthorizationCode::new(code.to_owned()))
            .set_pkce_verifier(verifier)
            .set_redirect_uri(Cow::Owned(redirect));
        for (name, value) in extra {
            request = request.add_extra_param(*name, value.clone());
        }
        finish(request.request_async(&Call { endpoint: self, cancel }).await)
    }

    pub async fn refresh(
        &self,
        client: &OAuthClient,
        refresh_token: &str,
        scopes: &[String],
        extra: &[(&'static str, String)],
        cancel: &CancellationToken,
    ) -> Result<Tokens, EndpointError> {
        let token = RefreshToken::new(refresh_token.to_owned());
        let mut request = client.exchange_refresh_token(&token).add_scopes(scopes.iter().cloned().map(Scope::new));
        for (name, value) in extra {
            request = request.add_extra_param(*name, value.clone());
        }
        let result = finish(request.request_async(&Call { endpoint: self, cancel }).await);
        token.into_secret().zeroize();
        result
    }

    /// RFC 7009. `true` when the grant is gone, also when the token was already invalid.
    pub async fn revoke(&self, url: &Url, token: &str, cancel: &CancellationToken) -> Result<(), EndpointError> {
        let form = form_urlencoded::Serializer::new(String::new()).append_pair("token", token).finish();
        match self.post(url, Zeroizing::new(form.into_bytes()), cancel).await {
            Ok(_) => Ok(()),
            Err(EndpointError::OAuth { code, .. }) if matches!(code.as_str(), "invalid_token" | "invalid_grant") => Ok(()),
            Err(EndpointError::OAuth { status: 500.., .. }) => Err(EndpointError::Transport("the endpoint is unavailable")),
            Err(e) => Err(e),
        }
    }

    /// Returns the body of a 2xx answer.
    async fn post(
        &self,
        url: &Url,
        form: Zeroizing<Vec<u8>>,
        cancel: &CancellationToken,
    ) -> Result<Zeroizing<Vec<u8>>, EndpointError> {
        if url.scheme() != "https" || !url.username().is_empty() || url.password().is_some() {
            return Err(EndpointError::Transport("the endpoint is not an https URL"));
        }
        let reply = tokio::select! {
            biased;
            () = cancel.cancelled() => return Err(EndpointError::Cancelled),
            reply = tokio::time::timeout(self.timeout, self.transport.post_form(url, form, self.max_response_bytes)) => reply,
        };
        // A transport that fails because of the caller's cancellation must not look like a network error.
        if cancel.is_cancelled() {
            return Err(EndpointError::Cancelled);
        }
        let reply = reply
            .map_err(|_| EndpointError::Transport("the request timed out"))?
            .map_err(|_| EndpointError::Transport("the identity provider could not be reached"))?;
        if reply.body.len() > self.max_response_bytes {
            return Err(EndpointError::Transport("the response is too large"));
        }
        match reply.status {
            200..=299 => Ok(reply.body),
            // A token request must not be re-sent anywhere else.
            300..=399 => Err(EndpointError::Transport("the endpoint answered with a redirect")),
            status => Err(error_response(status, &reply.body)),
        }
    }
}

fn error_response(status: u16, body: &[u8]) -> EndpointError {
    let json: Option<serde_json::Value> = serde_json::from_slice(body).ok();
    let text = |name: &str| json.as_ref().and_then(|j| j.get(name)).and_then(|v| v.as_str());
    match text("error").and_then(sanitize_error_code) {
        None if status >= 500 => EndpointError::Transport("the endpoint is unavailable"),
        code => EndpointError::OAuth {
            code: code.unwrap_or("unknown").to_owned(),
            status,
            description: text("error_description").map(str::to_owned),
            suberror: text("suberror").and_then(sanitize_error_code).map(str::to_owned),
            correlation_id: text("correlation_id").map(str::to_owned),
        },
    }
}

fn finish(
    result: Result<RawTokenResponse, RequestTokenError<EndpointError, BasicErrorResponse>>,
) -> Result<Tokens, EndpointError> {
    match result {
        Ok(response) => tokens(response),
        Err(RequestTokenError::Request(e)) => Err(e),
        // Error answers never reach the crate, so everything else is a malformed success response.
        Err(RequestTokenError::Parse(_, mut body)) => {
            body.zeroize();
            Err(EndpointError::Transport("the token response is malformed"))
        }
        Err(_) => Err(EndpointError::Transport("the token response is malformed")),
    }
}

/// Checks what the crate leaves optional.
pub(crate) fn tokens(response: RawTokenResponse) -> Result<Tokens, EndpointError> {
    let malformed = EndpointError::Transport;
    if *response.token_type() != BasicTokenType::Bearer {
        return Err(malformed("the token response has an unsupported token type"));
    }
    let seconds = response.expires_in().map_or(0, |d| d.as_secs());
    if !(1..=i32::MAX as u64).contains(&seconds) {
        return Err(malformed("the token response has no valid expires_in"));
    }
    let extra = response.extra_fields();
    if extra.refresh_token_expires_in == Some(0) {
        return Err(malformed("the token response has an invalid refresh_token_expires_in"));
    }
    let secret = |value: Option<&String>| -> Result<Option<Zeroizing<String>>, EndpointError> {
        match value {
            Some(v) if v.len() > MAX_STRING_LENGTH => Err(malformed("a token response field is too long")),
            Some(v) if !v.is_empty() => Ok(Some(Zeroizing::new(v.clone()))),
            _ => Ok(None),
        }
    };
    let mut scopes: Option<Vec<String>> = None;
    for scope in response.scopes().into_iter().flatten().map(|s| s.to_string()).filter(|s| !s.is_empty()) {
        let list = scopes.get_or_insert_default();
        if !list.contains(&scope) {
            list.push(scope);
        }
    }
    Ok(Tokens {
        access_token: secret(Some(response.access_token().secret()))?
            .ok_or(malformed("the token response has no access_token"))?,
        expires_in: TimeDelta::seconds(seconds as i64),
        refresh_token: secret(response.refresh_token().map(|t| t.secret()))?,
        scopes,
        id_token: secret(extra.id_token.as_ref())?,
        client_info: extra.client_info.clone().filter(|c| c.len() <= MAX_STRING_LENGTH),
        time_limited: extra.refresh_token_expires_in.is_some(),
    })
}
