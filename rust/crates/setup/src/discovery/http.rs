//! Small HTTPS client for discovery: one GET per connection, no redirects, cookies, decompression or proxy.
use async_trait::async_trait;
use bytes::Bytes;
use http_body_util::{BodyExt, Empty};
use hyper::{
    body::Incoming,
    header::{ACCEPT, CONTENT_LENGTH, CONTENT_TYPE, HOST, HeaderName, LOCATION, USER_AGENT},
};
use hyper_util::rt::TokioIo;
use mailmonitor_core::PRODUCT_NAME;
use rustls::{ClientConfig, crypto::ring, pki_types::ServerName};
use rustls_platform_verifier::BuilderVerifierExt;
use std::{
    net::{IpAddr, Ipv4Addr, Ipv6Addr},
    sync::Arc,
    time::Duration,
};
use tokio::{net::TcpStream, task::JoinHandle};
use tokio_rustls::TlsConnector;
use url::Url;

const MAX_HEADER_BYTES: usize = 64 * 1024;
/// So that one unreachable address does not use up the request timeout.
const CONNECT_TIMEOUT_PER_ADDRESS: Duration = Duration::from_secs(3);

/// Deliberately without details: the cause may contain the URL.
#[derive(Clone, Copy, Debug, thiserror::Error)]
#[error("The HTTPS request failed ({0}).")]
pub struct HttpError(pub &'static str);

#[async_trait]
pub trait HttpBody: Send {
    /// The next part of the body, `None` at its end.
    async fn chunk(&mut self) -> Result<Option<Bytes>, HttpError>;
}

pub struct HttpResponse {
    pub status: u16,
    pub location: Option<String>,
    pub content_type: Option<String>,
    pub content_length: Option<u64>,
    pub body: Box<dyn HttpBody>,
}

/// One GET request without following redirects. Dropping the future cancels the request.
#[async_trait]
pub trait HttpTransport: Send + Sync {
    async fn get(&self, url: &Url) -> Result<HttpResponse, HttpError>;
}

/// TLS 1.2+ with the operating system's certificate validation. Connects only to public addresses, so a hostile DNS
/// answer cannot make the application send requests into the local network.
pub struct TlsHttpTransport {
    config: Arc<ClientConfig>,
}

impl TlsHttpTransport {
    pub fn new() -> Result<Self, rustls::Error> {
        #[expect(deprecated, reason = "the workspace builds rustls with ring; it only lacks post-quantum key exchange")]
        let provider = ring::default_provider();
        let config = ClientConfig::builder_with_provider(Arc::new(provider))
            .with_safe_default_protocol_versions()?
            .with_platform_verifier()?
            .with_no_client_auth();
        Ok(Self { config: Arc::new(config) })
    }

    async fn connect(host: &str, port: u16) -> Result<TcpStream, HttpError> {
        let addresses = tokio::net::lookup_host((host, port)).await.map_err(|_| HttpError("dns"))?;
        let mut error = HttpError("no public address");
        for address in addresses.filter(|a| is_public_address(a.ip())) {
            match tokio::time::timeout(CONNECT_TIMEOUT_PER_ADDRESS, TcpStream::connect(address)).await {
                Ok(Ok(stream)) => return Ok(stream),
                _ => error = HttpError("connect"),
            }
        }
        Err(error)
    }
}

#[async_trait]
impl HttpTransport for TlsHttpTransport {
    async fn get(&self, url: &Url) -> Result<HttpResponse, HttpError> {
        let host = url.host_str().filter(|_| url.scheme() == "https").ok_or(HttpError("not https"))?;
        let port = url.port().unwrap_or(443);
        let server_name = ServerName::try_from(host.to_owned()).map_err(|_| HttpError("host name"))?;
        let stream = Self::connect(host, port).await?;
        let stream = TlsConnector::from(self.config.clone()).connect(server_name, stream).await.map_err(|_| HttpError("tls"))?;
        let (mut sender, connection) = hyper::client::conn::http1::Builder::new()
            .max_buf_size(MAX_HEADER_BYTES)
            .handshake::<_, Empty<Bytes>>(TokioIo::new(stream))
            .await
            .map_err(|_| HttpError("http"))?;
        let connection = Connection(tokio::spawn(async move {
            // A failure also reaches the request or the body, where it is handled.
            let _ = connection.await;
        }));

        let authority = if port == 443 { host.to_owned() } else { format!("{host}:{port}") };
        let target = &url[url::Position::BeforePath..url::Position::AfterQuery];
        let request = hyper::Request::get(target)
            .header(HOST, authority)
            .header(USER_AGENT, PRODUCT_NAME)
            .header(ACCEPT, "application/xml, text/xml")
            .body(Empty::new())
            .map_err(|_| HttpError("request"))?;
        let response = sender.send_request(request).await.map_err(|_| HttpError("http"))?;
        let header = |name: HeaderName| response.headers().get(name).and_then(|v| v.to_str().ok()).map(str::to_owned);
        Ok(HttpResponse {
            status: response.status().as_u16(),
            location: header(LOCATION),
            content_type: header(CONTENT_TYPE),
            content_length: header(CONTENT_LENGTH).and_then(|v| v.parse().ok()),
            body: Box::new(NetworkBody { body: response.into_body(), _connection: connection }),
        })
    }
}

/// Closes the connection when the response is dropped.
struct Connection(JoinHandle<()>);
impl Drop for Connection {
    fn drop(&mut self) {
        self.0.abort();
    }
}

struct NetworkBody {
    body: Incoming,
    _connection: Connection,
}
#[async_trait]
impl HttpBody for NetworkBody {
    async fn chunk(&mut self) -> Result<Option<Bytes>, HttpError> {
        while let Some(frame) = self.body.frame().await {
            if let Ok(data) = frame.map_err(|_| HttpError("body"))?.into_data() {
                return Ok(Some(data));
            }
        }
        Ok(None)
    }
}

/// False for private, loopback, link-local, shared, documentation, multicast and other special-purpose addresses.
fn is_public_address(address: IpAddr) -> bool {
    match address {
        IpAddr::V4(v4) => is_public_v4(v4),
        IpAddr::V6(v6) => is_public_v6(v6),
    }
}

fn is_public_v4(address: Ipv4Addr) -> bool {
    let [a, b, c, _] = address.octets();
    !(a == 0
        || a >= 224
        || address.is_private()
        || address.is_loopback()
        || address.is_link_local()
        || address.is_documentation()
        || (a == 100 && (64..128).contains(&b))
        || (a == 192 && b == 0 && c == 0)
        || (a == 198 && (18..20).contains(&b)))
}

fn is_public_v6(address: Ipv6Addr) -> bool {
    let s = address.segments();
    let embedded = |high: u16, low: u16| is_public_v4(Ipv4Addr::from((u32::from(high) << 16) | u32::from(low)));
    match s {
        // IPv4-mapped, NAT64 and 6to4 reach the embedded IPv4 address.
        [0, 0, 0, 0, 0, 0xffff, high, low] | [0x64, 0xff9b, 0, 0, 0, 0, high, low] => embedded(high, low),
        [0x2002, high, low, ..] => embedded(high, low),
        // 2001::/23 is reserved for protocol assignments (Teredo among them); 2001:db8::/32 is documentation.
        [0x2001, second, ..] => second >= 0x200 && second != 0xdb8,
        _ => s[0] & 0xe000 == 0x2000,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_public_addresses_are_accepted() {
        for address in
            ["8.8.8.8", "100.63.0.1", "2606:4700::1", "2a00:1450::1", "::ffff:8.8.8.8", "64:ff9b::808:808", "2002:808:808::1"]
        {
            assert!(is_public_address(address.parse().unwrap()), "{address}");
        }
        for address in [
            "0.0.0.0",
            "10.1.2.3",
            "100.64.0.1",
            "127.0.0.1",
            "169.254.169.254",
            "172.16.0.1",
            "192.0.0.1",
            "192.0.2.1",
            "192.168.1.1",
            "198.18.0.1",
            "224.0.0.1",
            "255.255.255.255",
            "::",
            "::1",
            "fe80::1",
            "fc00::1",
            "ff02::1",
            "2001::1",
            "2001:db8::1",
            "::ffff:127.0.0.1",
            "64:ff9b::a00:1",
            "2002:7f00:1::",
        ] {
            assert!(!is_public_address(address.parse().unwrap()), "{address}");
        }
    }

    #[tokio::test]
    async fn transport_refuses_plain_http_and_local_addresses_without_connecting() {
        let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let port = listener.local_addr().unwrap().port();
        let transport = TlsHttpTransport::new().unwrap();
        for (url, reason) in
            [("http://autoconfig.example.com/", "not https"), (&format!("https://127.0.0.1:{port}/"), "no public address")]
        {
            let error = transport.get(&Url::parse(url).unwrap()).await.err().unwrap();
            assert_eq!(error.0, reason);
        }
        assert!(tokio::time::timeout(Duration::from_millis(50), listener.accept()).await.is_err());
    }
}
