//! Calls to the callback address of a subscriber: HTTPS to public addresses only, no redirects, short time limits.

use std::future::Future;
use std::net::{IpAddr, Ipv4Addr, Ipv6Addr, SocketAddr};
use std::pin::Pin;
use std::sync::Arc;
use std::time::Duration;

use http_body_util::{BodyExt, Full, Limited};
use hyper::body::Bytes;
use hyper::header::{HOST, HeaderValue};
use hyper_util::rt::TokioIo;
use rustls::pki_types::ServerName;
use rustls::{ClientConfig, RootCertStore};
use tokio::net::{TcpStream, lookup_host};
use tokio::time::timeout;
use tokio_rustls::TlsConnector;
use url::{Host, Url};

/// For one call as a whole, from the name lookup to the end of the answer.
const TIME_LIMIT: Duration = Duration::from_secs(10);
/// For one of the addresses of a name, so that an unreachable one leaves time for the next.
const CONNECT_LIMIT: Duration = Duration::from_secs(3);
const MAX_ANSWER: usize = 16 * 1024;
const MAX_URL: usize = 2048;

pub(crate) struct Request {
    pub url: Url,
    pub headers: Vec<(&'static str, String)>,
    /// Exactly the bytes that were signed.
    pub body: Vec<u8>,
    /// Otherwise the status alone is the result, so a slow or oversized body cannot turn it into a failure.
    pub read_answer: bool,
}

pub(crate) struct Answer {
    pub status: u16,
    pub body: Vec<u8>,
}

/// Why no answer came. It names a category and never the address.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum Failure {
    Timeout,
    NameLookup,
    ForbiddenAddress,
    Connection,
    Tls,
    Http,
}

impl Failure {
    pub fn reason(self) -> &'static str {
        match self {
            Self::Timeout => "timeout",
            Self::NameLookup => "dns_error",
            Self::ForbiddenAddress => "forbidden_address",
            Self::Connection => "connection_refused",
            Self::Tls => "tls_error",
            Self::Http => "http_error",
        }
    }
}

pub(crate) type Reply<'a> = Pin<Box<dyn Future<Output = Result<Answer, Failure>> + Send + 'a>>;

pub(crate) trait Transport: Send + Sync {
    fn post(&self, request: Request) -> Reply<'_>;
}

/// Accepts `https://name/...` on the standard port, without credentials, fragment or a literal IP address.
pub(crate) fn parse_url(text: &str) -> Option<Url> {
    if text.len() > MAX_URL {
        return None;
    }
    let url = Url::parse(text).ok()?;
    let plain = url.username().is_empty() && url.password().is_none() && url.fragment().is_none();
    let named = matches!(url.host(), Some(Host::Domain(name)) if !name.is_empty());
    (url.scheme() == "https" && url.port().is_none() && plain && named).then_some(url)
}

/// Only for the local log: the address itself is never written there.
pub(crate) fn belongs_to_openai(url: &Url) -> bool {
    let host = url.host_str().unwrap_or_default();
    ["openai.com", "chatgpt.com"].iter().any(|d| host == *d || host.strip_suffix(d).is_some_and(|h| h.ends_with('.')))
}

/// False for every address that is private, local, reserved or that embeds an IPv4 address.
pub(crate) fn is_public(ip: IpAddr) -> bool {
    match ip {
        IpAddr::V4(ip) => is_public_v4(ip),
        IpAddr::V6(ip) => is_public_v6(ip),
    }
}

fn is_public_v4(ip: Ipv4Addr) -> bool {
    let [a, b, c, _] = ip.octets();
    !(a == 0
        || a >= 224
        || ip.is_private()
        || ip.is_loopback()
        || ip.is_link_local()
        || ip.is_documentation()
        || (a == 100 && (64..128).contains(&b))
        || (a == 192 && b == 0 && c == 0)
        || (a == 192 && b == 31 && c == 196)
        || (a == 192 && b == 52 && c == 193)
        || (a == 192 && b == 88 && c == 99)
        || (a == 192 && b == 175 && c == 48)
        || (a == 198 && (b == 18 || b == 19)))
}

fn is_public_v6(ip: Ipv6Addr) -> bool {
    let [a, b, ..] = ip.segments();
    // Global unicast is 2000::/3; within it 2001::/23, documentation (2001:db8::/32, 3fff::/20) and 6to4 (2002::/16) are special.
    (0x2000..0x4000).contains(&a) && !(a == 0x2001 && (b < 0x200 || b == 0xdb8)) && a != 0x2002 && !(a == 0x3fff && b < 0x1000)
}

pub(crate) struct HttpsTransport {
    tls: TlsConnector,
}

impl HttpsTransport {
    /// Certificates are checked against the built-in list of public authorities, and nothing can switch that off. The check of
    /// Windows is not used here: it may load addresses named in a certificate itself, also ones that [`is_public`] forbids.
    pub fn new() -> Result<Self, String> {
        #[allow(deprecated)]
        let provider = Arc::new(rustls::crypto::ring::default_provider());
        let mut config = ClientConfig::builder_with_provider(provider)
            .with_safe_default_protocol_versions()
            .map_err(|e| format!("TLS: {e}"))?
            .with_root_certificates(RootCertStore { roots: webpki_roots::TLS_SERVER_ROOTS.to_vec() })
            .with_no_client_auth();
        config.alpn_protocols = vec![b"http/1.1".to_vec()];
        Ok(Self { tls: TlsConnector::from(Arc::new(config)) })
    }

    async fn exchange(&self, request: Request) -> Result<Answer, Failure> {
        let host = request.url.host_str().ok_or(Failure::Http)?.to_owned();
        let addresses: Vec<SocketAddr> = lookup_host((host.as_str(), 443)).await.map_err(|_| Failure::NameLookup)?.collect();
        // One bad address refuses the name; a name that points at both is not a normal receiver.
        if addresses.is_empty() {
            return Err(Failure::NameLookup);
        }
        if !addresses.iter().all(|a| is_public(a.ip())) {
            return Err(Failure::ForbiddenAddress);
        }
        // Connects to the checked addresses, not to the name, so a second lookup cannot lead elsewhere.
        let mut connected = None;
        for address in addresses {
            if let Ok(Ok(stream)) = timeout(CONNECT_LIMIT, TcpStream::connect(address)).await {
                connected = Some(stream);
                break;
            }
        }
        let stream = connected.ok_or(Failure::Connection)?;
        let name = ServerName::try_from(host.clone()).map_err(|_| Failure::Tls)?;
        let stream = self.tls.connect(name, stream).await.map_err(|_| Failure::Tls)?;

        let (mut sender, connection) =
            hyper::client::conn::http1::handshake(TokioIo::new(stream)).await.map_err(|_| Failure::Http)?;
        let target = &request.url[url::Position::BeforePath..url::Position::AfterQuery];
        let mut call = hyper::Request::post(target).header(HOST, &host);
        for (name, value) in &request.headers {
            let mut value = HeaderValue::from_str(value).map_err(|_| Failure::Http)?;
            value.set_sensitive(true);
            call = call.header(*name, value);
        }
        let call = call.body(Full::new(Bytes::from(request.body))).map_err(|_| Failure::Http)?;
        let answer = async {
            let response = sender.send_request(call).await.map_err(|_| Failure::Http)?;
            let status = response.status().as_u16();
            if !request.read_answer {
                return Ok(Answer { status, body: Vec::new() });
            }
            let body = Limited::new(response.into_body(), MAX_ANSWER).collect().await.map_err(|_| Failure::Http)?;
            Ok(Answer { status, body: body.to_bytes().to_vec() })
        };
        tokio::pin!(answer);
        tokio::select! {
            result = &mut answer => result,
            // The connection may end just before the answer is taken over.
            _ = connection => answer.await,
        }
    }
}

impl Transport for HttpsTransport {
    fn post(&self, request: Request) -> Reply<'_> {
        Box::pin(async move { timeout(TIME_LIMIT, self.exchange(request)).await.unwrap_or(Err(Failure::Timeout)) })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_public_addresses_pass() {
        for bad in [
            "0.0.0.0",
            "10.0.0.1",
            "100.64.0.1",
            "127.0.0.1",
            "169.254.169.254",
            "172.16.0.1",
            "192.168.1.1",
            "192.0.0.1",
            "192.0.2.1",
            "198.18.0.1",
            "198.51.100.1",
            "203.0.113.1",
            "224.0.0.1",
            "255.255.255.255",
            "::",
            "::1",
            "::ffff:127.0.0.1",
            "::ffff:8.8.8.8",
            "64:ff9b::7f00:1",
            "fe80::1",
            "fc00::1",
            "fd00::1",
            "ff02::1",
            "2001::1",
            "2001:db8::1",
            "2002:7f00:1::1",
            "3fff::1",
        ] {
            assert!(!is_public(bad.parse().unwrap()), "{bad}");
        }
        for good in ["8.8.8.8", "172.32.0.1", "100.128.0.1", "2606:4700::1111", "2a00:1450::1"] {
            assert!(is_public(good.parse().unwrap()), "{good}");
        }
    }

    #[test]
    fn only_plain_https_names_pass() {
        assert!(parse_url("https://receiver.example/a/b?c=d").is_some());
        assert!(parse_url("https://receiver.example:443/").is_some());
        for bad in [
            "http://receiver.example/",
            "https://user@receiver.example/",
            "https://user:pw@receiver.example/",
            "https://receiver.example/#x",
            "https://receiver.example:8443/",
            "https://127.0.0.1/",
            "https://2130706433/",
            "https://0x7f.1/",
            "https://[::1]/",
            "ftp://receiver.example/",
            "/relative",
            "",
        ] {
            assert!(parse_url(bad).is_none(), "{bad}");
        }
        assert!(parse_url(&format!("https://receiver.example/{}", "x".repeat(MAX_URL))).is_none());
    }

    #[test]
    fn openai_domains_are_recognised_exactly() {
        let is = |t: &str| belongs_to_openai(&Url::parse(t).unwrap());
        assert!(is("https://openai.com/") && is("https://a.b.chatgpt.com/"));
        assert!(!is("https://evilopenai.com/") && !is("https://openai.com.evil.example/"));
    }

    /// The real transport, with a name that leads to this computer: refused before any connection.
    #[tokio::test]
    async fn the_real_transport_refuses_this_computer() {
        let transport = HttpsTransport::new().unwrap();
        let request =
            Request { url: Url::parse("https://localhost/").unwrap(), headers: vec![], body: vec![], read_answer: true };
        assert_eq!(transport.post(request).await.err(), Some(Failure::ForbiddenAddress));
    }

    /// Sends `{}` to public test pages. Run with `cargo test -- --ignored`.
    #[tokio::test]
    #[ignore = "needs the internet"]
    async fn the_real_transport_talks_https_and_checks_certificates() {
        let transport = HttpsTransport::new().unwrap();
        let post = |url: &str| {
            let headers = vec![("content-type", "application/json".to_owned())];
            transport.post(Request { url: parse_url(url).unwrap(), headers, body: b"{}".to_vec(), read_answer: true })
        };
        let status = post("https://example.com/").await.map(|a| a.status);
        assert!(status.is_ok_and(|s| (200..600).contains(&s)), "{status:?}");
        for bad in ["https://expired.badssl.com/", "https://wrong.host.badssl.com/", "https://self-signed.badssl.com/"] {
            assert_eq!(post(bad).await.err(), Some(Failure::Tls), "{bad}");
        }
    }
}
