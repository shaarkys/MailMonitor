//! Minimal HTTPS client for token endpoints: form POST only, TLS 1.2+ with the platform certificate verifier, no
//! redirects, no cookies, no request logging, bounded responses.
use async_trait::async_trait;
use http_body_util::{BodyExt, Full, LengthLimitError, Limited};
use hyper::{Request, body::Bytes, header};
use hyper_util::rt::TokioIo;
use rustls_platform_verifier::BuilderVerifierExt;
use std::{fmt, sync::Arc};
use tokio::net::TcpStream;
use tokio_rustls::TlsConnector;
use url::Url;
use zeroize::Zeroizing;

/// The body may hold tokens: wiped on drop, never printed.
pub struct HttpReply {
    pub status: u16,
    pub body: Zeroizing<Vec<u8>>,
}
impl fmt::Debug for HttpReply {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "HttpReply({}, body=[REDACTED])", self.status)
    }
}

/// Only a category: never request or response content.
#[derive(Clone, Copy, Debug, PartialEq, Eq, thiserror::Error)]
pub enum HttpFailure {
    #[error("the address is not an https URL")]
    NotHttps,
    #[error("the server could not be reached")]
    Connect,
    #[error("the TLS connection failed")]
    Tls,
    #[error("the exchange failed")]
    Exchange,
    #[error("the response is too large")]
    TooLarge,
}

/// Dropping the future aborts the request. Redirects are returned as they are and never followed.
#[async_trait]
pub trait HttpTransport: Send + Sync {
    async fn post_form(&self, url: &Url, form: Zeroizing<Vec<u8>>, max_response_bytes: usize) -> Result<HttpReply, HttpFailure>;
}

pub struct HttpsTransport {
    tls: TlsConnector,
}

impl HttpsTransport {
    pub fn new() -> Result<Self, String> {
        // Deprecated only because ring offers no post-quantum key exchange; the workspace uses ring throughout.
        #[allow(deprecated)]
        let provider = Arc::new(rustls::crypto::ring::default_provider());
        let config = rustls::ClientConfig::builder_with_provider(provider)
            .with_protocol_versions(&[&rustls::version::TLS13, &rustls::version::TLS12])
            .and_then(|b| b.with_platform_verifier())
            .map_err(|e| format!("The TLS configuration could not be created: {e}"))?
            .with_no_client_auth();
        Ok(Self { tls: TlsConnector::from(Arc::new(config)) })
    }
}

#[async_trait]
impl HttpTransport for HttpsTransport {
    async fn post_form(&self, url: &Url, form: Zeroizing<Vec<u8>>, max_response_bytes: usize) -> Result<HttpReply, HttpFailure> {
        let host = url.host_str().filter(|_| url.scheme() == "https").ok_or(HttpFailure::NotHttps)?;
        let port = url.port_or_known_default().ok_or(HttpFailure::NotHttps)?;
        let name = rustls::pki_types::ServerName::try_from(host.to_owned()).map_err(|_| HttpFailure::NotHttps)?;
        let authority = url.port().map_or_else(|| host.to_owned(), |p| format!("{host}:{p}"));
        let target = url.query().map_or_else(|| url.path().to_owned(), |q| format!("{}?{q}", url.path()));

        let tcp = TcpStream::connect((host, port)).await.map_err(|_| HttpFailure::Connect)?;
        let stream = self.tls.connect(name, tcp).await.map_err(|_| HttpFailure::Tls)?;
        let (mut sender, connection) =
            hyper::client::conn::http1::handshake(TokioIo::new(stream)).await.map_err(|_| HttpFailure::Exchange)?;
        let request = Request::post(target)
            .header(header::HOST, authority)
            .header(header::ACCEPT, "application/json")
            .header(header::CONTENT_TYPE, "application/x-www-form-urlencoded")
            .header(header::CONNECTION, "close")
            .body(Full::new(Bytes::copy_from_slice(&form)))
            .map_err(|_| HttpFailure::Exchange)?;
        let exchange = async {
            let response = sender.send_request(request).await.map_err(|_| HttpFailure::Exchange)?;
            let status = response.status().as_u16();
            let body = Limited::new(response.into_body(), max_response_bytes)
                .collect()
                .await
                .map_err(|e| if e.is::<LengthLimitError>() { HttpFailure::TooLarge } else { HttpFailure::Exchange })?;
            Ok(HttpReply { status, body: Zeroizing::new(body.to_bytes().to_vec()) })
        };
        // The connection is driven here instead of in a spawned task, so dropping this future closes it.
        tokio::pin!(exchange, connection);
        tokio::select! {
            result = &mut exchange => result,
            _ = &mut connection => exchange.await,
        }
    }
}
