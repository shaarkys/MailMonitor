//! Small HTTPS client for anonymous GET requests, shared by the update check and the pictures of messages.
//!
//! hyper over rustls: opening the connection stays in our hands, so the address check applies to the address that is
//! really used, and dropping the future ends the request. There are no cookies, credentials, proxies, compression or
//! automatic redirects that would have to be turned off.
use async_trait::async_trait;
use http_body_util::{BodyExt, Empty};
use hyper::{
    Request,
    body::{Body, Bytes},
    client::conn::http1,
    header,
};
use hyper_util::rt::TokioIo;
use rustls::{ClientConfig, client::danger::ServerCertVerifier, crypto::CryptoProvider, pki_types::ServerName};
use std::{
    collections::HashMap,
    net::{IpAddr, SocketAddr},
    sync::{Arc, Mutex, PoisonError, Weak},
};
use tokio::{
    io::{AsyncRead, AsyncWrite},
    net::TcpStream,
    sync::Semaphore,
};
use tokio_rustls::TlsConnector;
use url::{Host, Url};

const MAX_HEADER_BYTES: usize = 64 * 1024;

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct HttpReply {
    pub status: u16,
    /// As sent, not resolved. Never followed here.
    pub location: Option<String>,
    /// Only read for status 200.
    pub body: Vec<u8>,
}

/// Only a category: never an address or content.
#[derive(Clone, Copy, Debug, PartialEq, Eq, thiserror::Error)]
pub enum HttpFailure {
    #[error("The address is not an https URL.")]
    NotHttps,
    #[error("The server has no public address.")]
    NoPublicAddress,
    #[error("The server could not be reached.")]
    Connect,
    #[error("The TLS connection failed.")]
    Tls,
    #[error("The exchange failed.")]
    Exchange,
    #[error("The answer is too large.")]
    TooLarge,
}

/// Header names and values, sent as given.
pub type Headers<'a> = &'a [(&'static str, &'a str)];

/// Dropping the future aborts the request. Time limits are the caller's.
#[async_trait]
pub trait HttpTransport: Send + Sync {
    /// Fails with [`HttpFailure::TooLarge`] when the body of a 200 answer exceeds `max_body` bytes.
    async fn get(&self, url: &Url, headers: Headers<'_>, max_body: usize) -> Result<HttpReply, HttpFailure>;
}

/// Which addresses a host name may lead to.
type AddressFilter = fn(IpAddr) -> bool;

/// One TLS 1.2+ connection per request.
pub struct HttpsTransport {
    tls: TlsConnector,
    allowed: Option<AddressFilter>,
    per_host: Option<usize>,
    hosts: Mutex<HashMap<String, Weak<Semaphore>>>,
}

impl HttpsTransport {
    /// Connects anywhere, with the certificate validation of the operating system.
    pub fn new() -> Result<Self, rustls::Error> {
        let provider = crypto_provider();
        let verifier = rustls_platform_verifier::Verifier::new(provider.clone())?;
        Self::build(provider, Arc::new(verifier), None, None)
    }

    /// `verifier` must validate fully; `allowed` decides which resolved addresses may be contacted.
    pub(crate) fn restricted(
        verifier: Arc<dyn ServerCertVerifier>,
        allowed: AddressFilter,
        per_host: usize,
    ) -> Result<Self, rustls::Error> {
        Self::build(crypto_provider(), verifier, Some(allowed), Some(per_host))
    }

    fn build(
        provider: Arc<CryptoProvider>,
        verifier: Arc<dyn ServerCertVerifier>,
        allowed: Option<AddressFilter>,
        per_host: Option<usize>,
    ) -> Result<Self, rustls::Error> {
        let config = ClientConfig::builder_with_provider(provider)
            .with_protocol_versions(&[&rustls::version::TLS13, &rustls::version::TLS12])?
            .dangerous()
            .with_custom_certificate_verifier(verifier)
            .with_no_client_auth();
        Ok(Self { tls: TlsConnector::from(Arc::new(config)), allowed, per_host, hosts: Mutex::default() })
    }

    fn host_slots(&self, host: &str) -> Option<Arc<Semaphore>> {
        let limit = self.per_host?;
        let mut hosts = self.hosts.lock().unwrap_or_else(PoisonError::into_inner);
        hosts.retain(|_, slots| slots.strong_count() > 0);
        let slots = hosts.get(host).and_then(Weak::upgrade).unwrap_or_else(|| Arc::new(Semaphore::new(limit)));
        hosts.insert(host.to_owned(), Arc::downgrade(&slots));
        Some(slots)
    }

    /// The name is resolved here, so it cannot change between the check and the use.
    async fn connect(&self, host: &Host<&str>, port: u16) -> Result<TcpStream, HttpFailure> {
        let mut addresses: Vec<SocketAddr> = match host {
            Host::Domain(name) => tokio::net::lookup_host((*name, port)).await.map_err(|_| HttpFailure::Connect)?.collect(),
            Host::Ipv4(ip) => vec![(*ip, port).into()],
            Host::Ipv6(ip) => vec![(*ip, port).into()],
        };
        if let Some(allowed) = self.allowed {
            addresses.retain(|a| allowed(a.ip()));
            if addresses.is_empty() {
                return Err(HttpFailure::NoPublicAddress);
            }
            addresses.sort_by_key(|a| !a.is_ipv4());
        }
        let stream = TcpStream::connect(addresses.as_slice()).await.map_err(|_| HttpFailure::Connect)?;
        let _ = stream.set_nodelay(true);
        Ok(stream)
    }

    pub(crate) async fn exchange_tls(
        &self,
        tcp: impl AsyncRead + AsyncWrite + Unpin + Send,
        url: &Url,
        headers: Headers<'_>,
        max_body: usize,
    ) -> Result<HttpReply, HttpFailure> {
        let name = match url.host().ok_or(HttpFailure::NotHttps)? {
            Host::Domain(name) => ServerName::try_from(name.to_owned()).map_err(|_| HttpFailure::NotHttps)?,
            Host::Ipv4(ip) => ServerName::from(IpAddr::V4(ip)),
            Host::Ipv6(ip) => ServerName::from(IpAddr::V6(ip)),
        };
        let stream = self.tls.connect(name, tcp).await.map_err(|_| HttpFailure::Tls)?;
        exchange(stream, url, headers, max_body).await
    }
}

/// The workspace uses ring, so that no C library is linked.
#[allow(deprecated)]
pub(crate) fn crypto_provider() -> Arc<CryptoProvider> {
    Arc::new(rustls::crypto::ring::default_provider())
}

#[async_trait]
impl HttpTransport for HttpsTransport {
    async fn get(&self, url: &Url, headers: Headers<'_>, max_body: usize) -> Result<HttpReply, HttpFailure> {
        let host = url.host().filter(|_| url.scheme() == "https").ok_or(HttpFailure::NotHttps)?;
        let port = url.port_or_known_default().ok_or(HttpFailure::NotHttps)?;
        let slots = self.host_slots(&format!("{host}:{port}"));
        let _slot = match &slots {
            Some(slots) => slots.acquire().await.ok(),
            None => None,
        };
        let tcp = self.connect(&host, port).await?;
        self.exchange_tls(tcp, url, headers, max_body).await
    }
}

/// One request and its answer over an open connection.
async fn exchange(
    stream: impl AsyncRead + AsyncWrite + Unpin + Send,
    url: &Url,
    headers: Headers<'_>,
    max_body: usize,
) -> Result<HttpReply, HttpFailure> {
    let failed = |_| HttpFailure::Exchange;
    let (mut sender, connection) =
        http1::Builder::new().max_buf_size(MAX_HEADER_BYTES).handshake(TokioIo::new(stream)).await.map_err(failed)?;
    let host = url.host_str().unwrap_or_default();
    let host = url.port().map_or_else(|| host.to_owned(), |port| format!("{host}:{port}"));
    let target = url.query().map_or_else(|| url.path().to_owned(), |query| format!("{}?{query}", url.path()));
    let mut request = Request::get(target).header(header::HOST, host);
    for (name, value) in headers {
        request = request.header(*name, *value);
    }
    let request = request.header(header::CONNECTION, "close").body(Empty::<Bytes>::new()).map_err(|_| HttpFailure::Exchange)?;

    let answer = async {
        let response = sender.send_request(request).await.map_err(failed)?;
        let status = response.status().as_u16();
        let location = response.headers().get(header::LOCATION).and_then(|v| v.to_str().ok()).map(str::to_owned);
        let mut body = Vec::new();
        if status == 200 {
            let mut content = response.into_body();
            if content.size_hint().lower() > max_body as u64 {
                return Err(HttpFailure::TooLarge);
            }
            while let Some(frame) = content.frame().await {
                if let Ok(data) = frame.map_err(failed)?.into_data() {
                    if body.len() + data.len() > max_body {
                        return Err(HttpFailure::TooLarge);
                    }
                    body.extend_from_slice(&data);
                }
            }
        }
        Ok(HttpReply { status, location, body })
    };
    // The connection is driven here instead of in a task of its own, so dropping this future closes it.
    tokio::pin!(answer, connection);
    tokio::select! {
        result = &mut answer => result,
        _ = &mut connection => answer.await,
    }
}

#[cfg(test)]
pub(crate) mod fake {
    use super::*;

    type Sent = (Url, Vec<(String, String)>);
    type Answer = Arc<dyn Fn() -> Option<Result<HttpReply, HttpFailure>> + Send + Sync>;

    /// Answers by address without the query; an unknown address gets 404, `None` never answers.
    #[derive(Default)]
    pub(crate) struct FakeHttp {
        routes: Mutex<HashMap<String, Answer>>,
        pub requests: Mutex<Vec<Sent>>,
    }
    impl FakeHttp {
        fn route(&self, address: &str, answer: impl Fn() -> Option<Result<HttpReply, HttpFailure>> + Send + Sync + 'static) {
            self.routes.lock().unwrap().insert(address.to_owned(), Arc::new(answer));
        }
        pub fn status(&self, address: &str, status: u16) {
            self.route(address, move || Some(Ok(HttpReply { status, location: None, body: vec![] })));
        }
        pub fn body(&self, address: &str, body: impl Into<Vec<u8>>) {
            let body = body.into();
            self.route(address, move || Some(Ok(HttpReply { status: 200, location: None, body: body.clone() })));
        }
        pub fn redirect(&self, address: &str, target: &str) {
            let location = Some(target.to_owned());
            self.route(address, move || Some(Ok(HttpReply { status: 302, location: location.clone(), body: vec![] })));
        }
        pub fn fail(&self, address: &str, failure: HttpFailure) {
            self.route(address, move || Some(Err(failure)));
        }
        pub fn hang(&self, address: &str) {
            self.route(address, || None);
        }
        pub fn request_count(&self) -> usize {
            self.requests.lock().unwrap().len()
        }
        pub fn clear_requests(&self) {
            self.requests.lock().unwrap().clear();
        }
    }
    #[async_trait]
    impl HttpTransport for FakeHttp {
        async fn get(&self, url: &Url, headers: Headers<'_>, max_body: usize) -> Result<HttpReply, HttpFailure> {
            let sent = headers.iter().map(|(n, v)| ((*n).to_owned(), (*v).to_owned())).collect();
            self.requests.lock().unwrap().push((url.clone(), sent));
            let mut address = url.clone();
            address.set_query(None);
            let answer = self.routes.lock().unwrap().get(address.as_str()).cloned();
            match answer {
                None => Ok(HttpReply { status: 404, location: None, body: vec![] }),
                Some(answer) => match answer() {
                    None => std::future::pending().await,
                    Some(Ok(reply)) if reply.body.len() > max_body => Err(HttpFailure::TooLarge),
                    Some(result) => result,
                },
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use tokio::io::{AsyncReadExt, AsyncWriteExt};

    async fn answer_with(answer: Vec<u8>, max_body: usize) -> (Result<HttpReply, HttpFailure>, String) {
        let (client, mut server) = tokio::io::duplex(1 << 20);
        let serving = tokio::spawn(async move {
            let mut request = Vec::new();
            while !request.ends_with(b"\r\n\r\n") {
                request.push(server.read_u8().await.unwrap());
            }
            let _ = server.write_all(&answer).await;
            let _ = server.shutdown().await;
            String::from_utf8(request).unwrap()
        });
        let url = Url::parse("https://p.example/a.png?x=1").unwrap();
        let result = exchange(client, &url, &[("User-Agent", "test"), ("Accept", "image/png")], max_body).await;
        (result, serving.await.unwrap())
    }

    #[tokio::test]
    async fn the_request_says_nothing_else_and_the_body_is_limited() {
        let with_length = [b"HTTP/1.1 200 OK\r\nContent-Length: 200000\r\n\r\n".as_slice(), &[7; 200_000]].concat();
        let (reply, request) = answer_with(with_length.clone(), 300_000).await;
        assert_eq!(reply.unwrap().body.len(), 200_000);
        let mut lines: Vec<_> = request.trim_end().split("\r\n").map(str::to_ascii_lowercase).collect();
        assert_eq!(lines.remove(0), "get /a.png?x=1 http/1.1");
        lines.sort();
        assert_eq!(lines, ["accept: image/png", "connection: close", "host: p.example", "user-agent: test"]);
        assert_eq!(answer_with(with_length, 100_000).await.0, Err(HttpFailure::TooLarge));

        // Without a length: until the connection closes, and in chunks.
        let until_close = [b"HTTP/1.1 200 OK\r\n\r\n".as_slice(), &[7; 200_000]].concat();
        assert_eq!(answer_with(until_close.clone(), 300_000).await.0.unwrap().body.len(), 200_000);
        assert_eq!(answer_with(until_close, 100_000).await.0, Err(HttpFailure::TooLarge));
        let chunked =
            [b"HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n30d40\r\n".as_slice(), &[7; 200_000], b"\r\n0\r\n\r\n"]
                .concat();
        assert_eq!(answer_with(chunked.clone(), 300_000).await.0.unwrap().body.len(), 200_000);
        assert_eq!(answer_with(chunked, 100_000).await.0, Err(HttpFailure::TooLarge));
    }

    #[tokio::test]
    async fn redirects_are_reported_and_broken_answers_fail() {
        let (reply, _) = answer_with(b"HTTP/1.1 302 Found\r\nLocation: /b\r\nContent-Length: 3\r\n\r\nabc".to_vec(), 0).await;
        assert_eq!(reply, Ok(HttpReply { status: 302, location: Some("/b".into()), body: vec![] }));
        let cut = b"HTTP/1.1 200 OK\r\nContent-Length: 10\r\n\r\nabc".to_vec();
        assert_eq!(answer_with(cut, 100).await.0, Err(HttpFailure::Exchange));
        let huge_header = format!("HTTP/1.1 200 OK\r\nX: {}\r\n\r\n", "a".repeat(2 * MAX_HEADER_BYTES)).into_bytes();
        assert_eq!(answer_with(huge_header, 100).await.0, Err(HttpFailure::Exchange));
    }

    #[tokio::test]
    async fn only_https_is_requested() {
        let http = HttpsTransport::new().unwrap();
        assert_eq!(http.get(&Url::parse("http://p.example/").unwrap(), &[], 1).await, Err(HttpFailure::NotHttps));
    }
}
