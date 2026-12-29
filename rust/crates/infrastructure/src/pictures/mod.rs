//! Downloads pictures of messages (ADR 0018): https only, every redirect checked again, public addresses only, directly (a
//! proxy would resolve names itself and defeat the address check), no cookies, credentials or referrer, limited in size and
//! time. The content decides what counts as a picture. Addresses are never logged.
mod address;
#[cfg(windows)]
mod certificate;

use crate::http::{HttpFailure, HttpTransport, HttpsTransport, crypto_provider};
use async_trait::async_trait;
use mailmonitor_core::messages::{RemotePictureData, RemotePictureLoader};
use mailmonitor_security::RemotePicture;
use std::{sync::Arc, time::Duration};
use tracing::debug;
use url::Url;

/// For one picture including its redirects.
pub const TIMEOUT: Duration = Duration::from_secs(15);
const MAX_REDIRECTS: usize = 5;
const MAX_CONNECTIONS_PER_HOST: usize = 6;
/// Says nothing about the application or the user.
const HEADERS: [(&str, &str); 2] = [("User-Agent", "Mozilla/5.0"), ("Accept", "image/webp, image/png, image/jpeg, image/gif")];

pub struct HttpRemotePictureLoader {
    http: Arc<dyn HttpTransport>,
}

impl HttpRemotePictureLoader {
    pub fn new() -> Result<Self, rustls::Error> {
        Ok(Self::with_transport(Arc::new(transport()?)))
    }

    /// `http` must contact public addresses only.
    fn with_transport(http: Arc<dyn HttpTransport>) -> Self {
        Self { http }
    }

    async fn download(&self, address: &Url, max_bytes: usize) -> Result<Option<RemotePictureData>, HttpFailure> {
        let mut next = RemotePicture::try_get_address(address.as_str());
        for _ in 0..=MAX_REDIRECTS {
            let Some(url) = next else { break };
            let reply = self.http.get(&url, &HEADERS, max_bytes).await?;
            match reply.status {
                301 | 302 | 303 | 307 | 308 => {
                    let target = reply.location.and_then(|location| url.join(&location).ok());
                    next = target.and_then(|target| RemotePicture::try_get_address(target.as_str()));
                }
                200 => return Ok(detect_type(&reply.body).map(|media_type| RemotePictureData { media_type, data: reply.body })),
                _ => break,
            }
        }
        Ok(None)
    }
}

#[async_trait]
impl RemotePictureLoader for HttpRemotePictureLoader {
    async fn load(&self, address: &Url, max_bytes: usize) -> Option<RemotePictureData> {
        match tokio::time::timeout(TIMEOUT, self.download(address, max_bytes)).await {
            Ok(Ok(picture)) => return picture,
            Ok(Err(failure)) => debug!("A picture of a message could not be loaded ({failure:?})"),
            Err(_) => debug!("A picture of a message could not be loaded (timeout)"),
        }
        None
    }
}

fn transport() -> Result<HttpsTransport, rustls::Error> {
    #[cfg(windows)]
    let verifier = certificate::OfflineVerifier::new(crypto_provider());
    // Elsewhere the platform verifier does not download anything a certificate names.
    #[cfg(not(windows))]
    let verifier = rustls_platform_verifier::Verifier::new(crypto_provider())?;
    HttpsTransport::restricted(Arc::new(verifier), address::is_public, MAX_CONNECTIONS_PER_HOST)
}

fn detect_type(data: &[u8]) -> Option<&'static str> {
    match data {
        [0x89, b'P', b'N', b'G', 0x0D, 0x0A, 0x1A, 0x0A, ..] => Some("image/png"),
        [0xFF, 0xD8, 0xFF, ..] => Some("image/jpeg"),
        [b'G', b'I', b'F', b'8', b'7' | b'9', b'a', ..] => Some("image/gif"),
        [b'R', b'I', b'F', b'F', _, _, _, _, b'W', b'E', b'B', b'P', ..] => Some("image/webp"),
        _ => None,
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::http::fake::FakeHttp;
    use rcgen::{BasicConstraints, CertificateParams, CustomExtension, IsCa, Issuer, KeyPair};
    use std::net::{Ipv4Addr, Ipv6Addr};
    use tokio::net::{TcpListener, TcpStream};
    use tokio_rustls::TlsAcceptor;

    const ADDRESS: &str = "https://p.example/a.png";
    const PNG: [u8; 11] = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];

    async fn load(http: &Arc<FakeHttp>, address: &str, max_bytes: usize) -> Option<RemotePictureData> {
        HttpRemotePictureLoader::with_transport(http.clone()).load(&Url::parse(address).unwrap(), max_bytes).await
    }

    #[tokio::test]
    async fn the_content_decides_the_type() {
        let http = Arc::new(FakeHttp::default());
        http.body(ADDRESS, PNG);
        let picture = load(&http, ADDRESS, 1000).await.unwrap();
        assert_eq!((picture.media_type, picture.data), ("image/png", PNG.to_vec()));
        for other in [b"<svg xmlns='http://www.w3.org/2000/svg'/>".as_slice(), b""] {
            http.body(ADDRESS, other);
            assert!(load(&http, ADDRESS, 1000).await.is_none());
        }
        assert_eq!(detect_type(&[0xFF, 0xD8, 0xFF, 0xE0]), Some("image/jpeg"));
        assert_eq!(detect_type(b"GIF89a"), Some("image/gif"));
        assert_eq!(detect_type(b"RIFF1234WEBPVP8 "), Some("image/webp"));
        assert_eq!(detect_type(b"RIFF1234WAVE"), None);
    }

    /// The transport's own tests cover answers with and without a length.
    #[tokio::test]
    async fn too_large_pictures_are_refused() {
        let http = Arc::new(FakeHttp::default());
        http.body(ADDRESS, [PNG.as_slice(), &[0; 200_000]].concat());
        assert!(load(&http, ADDRESS, 100_000).await.is_none());
        assert!(load(&http, ADDRESS, 300_000).await.is_some());
    }

    #[tokio::test]
    async fn redirects_stay_encrypted_and_are_limited() {
        let http = Arc::new(FakeHttp::default());
        http.body(ADDRESS, PNG);
        http.redirect("https://p.example/1", "http://p.example/2");
        http.redirect("https://p.example/2", "/a.png");
        assert!(load(&http, "https://p.example/1", 1000).await.is_some());
        assert!(http.requests.lock().unwrap().iter().all(|(url, _)| url.scheme() == "https"));

        for target in ["https://p.example:8080/a.png", "https://u:p@p.example/a.png", "file:///c:/x.png", "ftp://p.example/a.png"]
        {
            http.clear_requests();
            http.redirect("https://p.example/1", target);
            assert!(load(&http, "https://p.example/1", 1000).await.is_none());
            assert_eq!(http.request_count(), 1);
        }

        http.clear_requests();
        http.redirect("https://p.example/loop", "https://p.example/loop");
        assert!(load(&http, "https://p.example/loop", 1000).await.is_none());
        assert_eq!(http.request_count(), 6);
    }

    #[tokio::test(start_paused = true)]
    async fn a_slow_server_ends_with_the_time_limit() {
        let http = Arc::new(FakeHttp::default());
        http.hang(ADDRESS);
        let started = tokio::time::Instant::now();
        assert!(load(&http, ADDRESS, 1000).await.is_none());
        assert_eq!(started.elapsed().as_secs(), TIMEOUT.as_secs());
    }

    #[tokio::test]
    async fn the_client_says_nothing_about_the_application() {
        let http = Arc::new(FakeHttp::default());
        load(&http, ADDRESS, 1000).await;
        let requests = http.requests.lock().unwrap();
        let expected = [("User-Agent", "Mozilla/5.0"), ("Accept", "image/webp, image/png, image/jpeg, image/gif")];
        assert_eq!(requests[0].1, expected.map(|(n, v)| (n.to_owned(), v.to_owned())));
        assert!(HttpRemotePictureLoader::new().is_ok());
    }

    async fn nobody_connected(listener: &TcpListener) -> bool {
        tokio::time::timeout(Duration::from_millis(100), listener.accept()).await.is_err()
    }

    /// The real connection code: neither an address nor a name of this computer is contacted.
    #[tokio::test]
    async fn this_computer_is_never_contacted() {
        let v4 = TcpListener::bind((Ipv4Addr::LOCALHOST, 0)).await.unwrap();
        let port = v4.local_addr().unwrap().port();
        let v6 = TcpListener::bind((Ipv6Addr::LOCALHOST, port)).await.unwrap();
        let http = transport().unwrap();
        for host in ["127.0.0.1", "localhost", "[::1]", "[::ffff:127.0.0.1]"] {
            let url = Url::parse(&format!("https://{host}:{port}/")).unwrap();
            assert_eq!(http.get(&url, &HEADERS, 1000).await, Err(HttpFailure::NoPublicAddress), "{host}");
        }
        assert!(nobody_connected(&v4).await && nobody_connected(&v6).await);
    }

    /// DER of the Authority Information Access extension with one "CA issuers" address.
    fn issuer_address(address: &str) -> CustomExtension {
        let der = |tag: u8, content: &[u8]| [&[tag, u8::try_from(content.len()).unwrap()], content].concat();
        let ca_issuers = der(0x06, &[0x2B, 6, 1, 5, 5, 7, 0x30, 2]);
        let access = der(0x30, &[ca_issuers, der(0x86, address.as_bytes())].concat());
        CustomExtension::from_oid_content(&[1, 3, 6, 1, 5, 5, 7, 1, 1], der(0x30, &access))
    }

    /// A certificate names an address for its missing issuer. Windows would request it itself, so a sender could reach
    /// devices in the local network without any connection of the application.
    #[tokio::test(flavor = "multi_thread")]
    async fn addresses_in_a_certificate_are_not_requested() {
        let issuer_server = TcpListener::bind((Ipv4Addr::LOCALHOST, 0)).await.unwrap();
        let server = TcpListener::bind((Ipv4Addr::LOCALHOST, 0)).await.unwrap();
        let target = server.local_addr().unwrap();

        let mut ca = CertificateParams::new(vec![]).unwrap();
        ca.is_ca = IsCa::Ca(BasicConstraints::Unconstrained);
        ca.distinguished_name.push(rcgen::DnType::CommonName, format!("Test {}", uuid::Uuid::new_v4()));
        let issuer = Issuer::new(ca, KeyPair::generate().unwrap());
        let mut leaf = CertificateParams::new(vec!["p.example".to_owned()]).unwrap();
        let address = format!("http://{}/{}", issuer_server.local_addr().unwrap(), uuid::Uuid::new_v4().simple());
        leaf.custom_extensions.push(issuer_address(&address));
        let key = KeyPair::generate().unwrap();
        let certificate = leaf.signed_by(&key, &issuer).unwrap();
        let config = rustls::ServerConfig::builder_with_provider(crypto_provider())
            .with_safe_default_protocol_versions()
            .unwrap()
            .with_no_client_auth()
            .with_single_cert(vec![certificate.der().clone()], key.serialize_der().try_into().unwrap())
            .unwrap();
        let serving = tokio::spawn(async move {
            let (connection, _) = server.accept().await.unwrap();
            TlsAcceptor::from(Arc::new(config)).accept(connection).await.is_err()
        });

        let tcp = TcpStream::connect(target).await.unwrap();
        let url = Url::parse("https://p.example/").unwrap();
        let result = transport().unwrap().exchange_tls(tcp, &url, &HEADERS, 1000).await;
        assert_eq!(result, Err(HttpFailure::Tls));
        assert!(serving.await.unwrap());
        assert!(nobody_connected(&issuer_server).await);
    }
}
