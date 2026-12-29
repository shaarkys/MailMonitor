//! HTTPS-only GET of small XML documents from untrusted servers.
use super::http::{HttpError, HttpResponse, HttpTransport};
use mailmonitor_core::account_setup::DiscoveryStepDetail;
use std::time::Duration;
use tokio::time::{Instant, timeout_at};
use url::Url;

pub const MAX_REDIRECTS: usize = 3;
pub const MAX_RESPONSE_BYTES: usize = 256 * 1024;
pub const REQUEST_TIMEOUT: Duration = Duration::from_secs(10);

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum FetchError {
    /// HTTP 404 or 410.
    NotFound(u16),
    /// The source could not be queried or answered with another status.
    Failed(DiscoveryStepDetail),
    /// The answer was refused for security reasons.
    Rejected(DiscoveryStepDetail),
    TimedOut,
}
impl From<HttpError> for FetchError {
    fn from(_: HttpError) -> Self {
        Self::Failed(DiscoveryStepDetail::NetworkError)
    }
}

/// Follows at most [`MAX_REDIRECTS`] redirects, only to https URLs without user info on hosts the caller allows.
pub async fn get_xml(
    transport: &dyn HttpTransport,
    url: Url,
    is_redirect_host_allowed: impl Fn(&str) -> bool + Send,
    deadline: Instant,
) -> Result<String, FetchError> {
    let now = Instant::now();
    if now >= deadline {
        return Err(FetchError::TimedOut);
    }
    let fetch = async {
        let mut current = url;
        let mut redirects = 0;
        loop {
            let response = transport.get(&current).await?;
            // A redirect without a usable target counts as an HTTP error.
            let target = response.location.as_deref().filter(|_| (300..400).contains(&response.status));
            if let Some(target) = target.and_then(|l| current.join(l).ok()) {
                if redirects >= MAX_REDIRECTS {
                    return Err(FetchError::Rejected(DiscoveryStepDetail::TooManyRedirects));
                }
                if target.scheme() != "https" || !target.username().is_empty() || target.password().is_some() {
                    return Err(FetchError::Rejected(DiscoveryStepDetail::RedirectNotHttps));
                }
                if !target.host_str().is_some_and(&is_redirect_host_allowed) {
                    return Err(FetchError::Rejected(DiscoveryStepDetail::RedirectForeignHost));
                }
                current = target;
                redirects += 1;
                continue;
            }
            return match response.status {
                200 => read_xml_body(response).await,
                404 | 410 => Err(FetchError::NotFound(response.status)),
                status => Err(FetchError::Failed(DiscoveryStepDetail::HttpStatus(status))),
            };
        }
    };
    timeout_at(deadline.min(now + REQUEST_TIMEOUT), fetch).await.unwrap_or(Err(FetchError::TimedOut))
}

async fn read_xml_body(mut response: HttpResponse) -> Result<String, FetchError> {
    let content_type = response.content_type.as_deref().unwrap_or_default().to_ascii_lowercase();
    let mut parts = content_type.split(';').map(str::trim);
    let media_type = parts.next().unwrap_or_default();
    if !(matches!(media_type, "application/xml" | "text/xml") || media_type.ends_with("+xml")) {
        return Err(FetchError::Rejected(DiscoveryStepDetail::NotXml));
    }
    let charset = parts.filter_map(|p| p.split_once('=')).find(|(name, _)| name.trim() == "charset");
    let charset = charset.map_or("", |(_, value)| value.trim_matches(['"', ' ']));
    if !matches!(charset, "" | "utf-8" | "utf8" | "us-ascii") {
        return Err(FetchError::Rejected(DiscoveryStepDetail::InvalidEncoding));
    }
    let too_large = FetchError::Rejected(DiscoveryStepDetail::TooLarge);
    if response.content_length.is_some_and(|length| length > MAX_RESPONSE_BYTES as u64) {
        return Err(too_large);
    }
    let mut bytes = Vec::new();
    while let Some(chunk) = response.body.chunk().await? {
        if bytes.len() + chunk.len() > MAX_RESPONSE_BYTES {
            return Err(too_large);
        }
        bytes.extend_from_slice(&chunk);
    }
    let text = String::from_utf8(bytes).map_err(|_| FetchError::Rejected(DiscoveryStepDetail::InvalidEncoding))?;
    Ok(text.strip_prefix('\u{feff}').map(str::to_owned).unwrap_or(text))
}
