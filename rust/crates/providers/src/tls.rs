//! TCP connection and TLS (imap-pop3.md section 2.2, threat model T-NET-2).
//!
//! A certificate is accepted when the operating system accepts it for the host name. If the operating system rejects nothing but
//! the chain and additional roots are configured, the chain is checked again with those roots. Everything else is rejected;
//! there is no "accept anyway". The reason is kept, so that the error can show name, issuer, validity and fingerprint.
//!
//! Revocation: the Windows verifier always checks the server certificate online. It rejects a revoked certificate and accepts
//! an unknown answer (server not reachable).
use crate::{
    errors::{WireError, WireResult, io_error_name},
    options::ProviderOptions,
};
use chrono::{DateTime, Utc};
use mailmonitor_core::providers::{ProviderError, ProviderErrorCategory as Category, ProviderResult};
use mailmonitor_security::format_certificate_rejection;
use rustls::client::danger::{HandshakeSignatureValid, ServerCertVerified, ServerCertVerifier};
use rustls::pki_types::{CertificateDer, ServerName, UnixTime};
use rustls::{CertificateError, ClientConfig, DigitallySignedStruct, ProtocolVersion, SignatureScheme};
use rustls_platform_verifier::Verifier;
use sha2::{Digest, Sha256};
use std::sync::{Arc, Mutex};
use tokio::net::TcpStream;
use tokio::runtime::{Handle, RuntimeFlavor};
use tokio_rustls::{TlsConnector, client::TlsStream};
use x509_parser::prelude::{FromDer, X509Certificate, X509Name};

pub const HANDSHAKE_FAILED: &str = "The TLS handshake with the server failed.";

/// The trust decision shared by all connections of a factory.
/// `ring` needs no C toolchain. The deprecation only points out that it offers no post-quantum key exchange.
#[allow(deprecated)]
fn crypto_provider() -> Arc<rustls::crypto::CryptoProvider> {
    Arc::new(rustls::crypto::ring::default_provider())
}

#[derive(Debug)]
pub struct TlsTrust {
    system: Verifier,
    extended: Option<Verifier>,
    roots: Vec<CertificateDer<'static>>,
}

impl TlsTrust {
    pub fn new(options: &ProviderOptions) -> ProviderResult<Self> {
        let crypto = crypto_provider();
        let roots = options.additional_trusted_roots.clone();
        let failed =
            |_| ProviderError::new(Category::Configuration, "The certificate verification of the system is not available.");
        Ok(Self {
            system: Verifier::new(crypto.clone()).map_err(failed)?,
            extended: if roots.is_empty() {
                None
            } else {
                Some(Verifier::new_with_extra_roots(roots.clone(), crypto).map_err(|_| {
                    ProviderError::new(Category::Configuration, "An additional trusted root certificate is not usable.")
                })?)
            },
            roots,
        })
    }
}

#[derive(Debug, Default)]
struct Verdict {
    failure: Option<String>,
    via_additional_root: bool,
}

/// One verifier per connection attempt, because it remembers why it rejected.
#[derive(Debug)]
struct AttemptVerifier {
    trust: Arc<TlsTrust>,
    verdict: Arc<Mutex<Verdict>>,
}

impl ServerCertVerifier for AttemptVerifier {
    fn verify_server_cert(
        &self,
        leaf: &CertificateDer<'_>,
        intermediates: &[CertificateDer<'_>],
        name: &ServerName<'_>,
        ocsp: &[u8],
        now: UnixTime,
    ) -> Result<ServerCertVerified, rustls::Error> {
        // The check of the operating system blocks, for online revocation up to several seconds.
        let result = blocking(|| self.verify(leaf, intermediates, name, ocsp, now));
        let mut verdict = self.verdict.lock().unwrap_or_else(|p| p.into_inner());
        match result {
            Ok(via_additional_root) => {
                *verdict = Verdict { failure: None, via_additional_root };
                Ok(ServerCertVerified::assertion())
            }
            Err((error, failure)) => {
                *verdict = Verdict { failure: Some(failure), via_additional_root: false };
                Err(error)
            }
        }
    }

    fn verify_tls12_signature(
        &self,
        message: &[u8],
        certificate: &CertificateDer<'_>,
        signature: &DigitallySignedStruct,
    ) -> Result<HandshakeSignatureValid, rustls::Error> {
        self.trust.system.verify_tls12_signature(message, certificate, signature)
    }
    fn verify_tls13_signature(
        &self,
        message: &[u8],
        certificate: &CertificateDer<'_>,
        signature: &DigitallySignedStruct,
    ) -> Result<HandshakeSignatureValid, rustls::Error> {
        self.trust.system.verify_tls13_signature(message, certificate, signature)
    }
    fn supported_verify_schemes(&self) -> Vec<SignatureScheme> {
        self.trust.system.supported_verify_schemes()
    }
}

impl AttemptVerifier {
    /// `Ok(true)`: trusted only through an additional root.
    fn verify(
        &self,
        leaf: &CertificateDer<'_>,
        intermediates: &[CertificateDer<'_>],
        name: &ServerName<'_>,
        ocsp: &[u8],
        now: UnixTime,
    ) -> Result<bool, (rustls::Error, String)> {
        let Err(error) = self.trust.system.verify_server_cert(leaf, intermediates, name, ocsp, now) else {
            return Ok(false);
        };
        let Ok((_, certificate)) = X509Certificate::from_der(leaf) else {
            return Err((error, "The server certificate could not be read.".to_owned()));
        };
        let problems = Problems::find(&error, leaf, &certificate, intermediates, name, now);
        if problems.only_chain()
            && let Some(extended) = &self.trust.extended
        {
            // A self-signed server certificate that was configured itself: name, dates and purpose are already checked.
            if self.trust.roots.iter().any(|root| root.as_ref() == leaf.as_ref())
                || extended.verify_server_cert(leaf, intermediates, name, ocsp, now).is_ok()
            {
                return Ok(true);
            }
        }
        Err((error, problems.describe(leaf, &certificate)))
    }
}

/// What is wrong with a rejected certificate, in the terms of the .NET policy errors.
struct Problems {
    wrong_name: bool,
    wrong_time: bool,
    revoked: bool,
    wrong_usage: bool,
    /// `UntrustedRoot` or `PartialChain`.
    chain: Option<&'static str>,
}

impl Problems {
    fn find(
        error: &rustls::Error,
        leaf: &CertificateDer<'_>,
        certificate: &X509Certificate<'_>,
        intermediates: &[CertificateDer<'_>],
        name: &ServerName<'_>,
        now: UnixTime,
    ) -> Self {
        use rustls::Error::InvalidCertificate as Invalid;
        let wrong_name =
            matches!(error, Invalid(CertificateError::NotValidForName | CertificateError::NotValidForNameContext { .. }))
                || rustls::server::ParsedCertificate::try_from(leaf)
                    .and_then(|parsed| rustls::client::verify_server_name(&parsed, name))
                    .is_err();
        let seconds = i64::try_from(now.as_secs()).unwrap_or(i64::MAX);
        let validity = certificate.validity();
        let wrong_time = seconds < validity.not_before.timestamp() || seconds > validity.not_after.timestamp();
        // An unreadable extension counts as "not allowed".
        let wrong_usage =
            matches!(error, Invalid(CertificateError::InvalidPurpose | CertificateError::InvalidPurposeContext { .. }))
                || match certificate.extended_key_usage() {
                    Ok(Some(usage)) => !(usage.value.server_auth || usage.value.any),
                    Ok(None) => false,
                    Err(_) => true,
                };
        let self_issued = |c: &X509Certificate<'_>| c.issuer().as_raw() == c.subject().as_raw();
        let has_root = self_issued(certificate)
            || intermediates.iter().any(|der| X509Certificate::from_der(der).is_ok_and(|(_, c)| self_issued(&c)));
        let untrusted = matches!(error, Invalid(CertificateError::UnknownIssuer)) || self_issued(certificate);
        Self {
            wrong_name,
            wrong_time,
            revoked: matches!(error, Invalid(CertificateError::Revoked)),
            wrong_usage,
            chain: untrusted.then_some(if has_root { "UntrustedRoot" } else { "PartialChain" }),
        }
    }

    /// An unknown problem is no reason to refuse a second check: that check is complete on its own.
    fn only_chain(&self) -> bool {
        !(self.wrong_name || self.wrong_time || self.revoked || self.wrong_usage)
    }

    fn describe(&self, leaf: &CertificateDer<'_>, certificate: &X509Certificate<'_>) -> String {
        let details: Vec<&str> = [
            self.wrong_time.then_some("NotTimeValid"),
            self.revoked.then_some("Revoked"),
            self.wrong_usage.then_some("NotValidForUsage"),
            self.chain,
        ]
        .into_iter()
        .flatten()
        .collect();
        let mut reason = match (self.wrong_name, !details.is_empty()) {
            (true, false) => "RemoteCertificateNameMismatch",
            (true, true) => "RemoteCertificateNameMismatch, RemoteCertificateChainErrors",
            _ => "RemoteCertificateChainErrors",
        }
        .to_owned();
        if !details.is_empty() {
            reason = format!("{reason}: {}", details.join(", "));
        }
        let time = |t: x509_parser::time::ASN1Time| DateTime::<Utc>::from_timestamp(t.timestamp(), 0).unwrap_or_default();
        let validity = certificate.validity();
        format_certificate_rejection(
            &reason,
            &Sha256::digest(leaf).into(),
            time(validity.not_before),
            time(validity.not_after),
            &distinguished_name(certificate.issuer()),
            &distinguished_name(certificate.subject()),
        )
    }
}

/// The most specific part first ("CN=..., O=..., C=..."), as Windows writes it.
fn distinguished_name(name: &X509Name<'_>) -> String {
    let registry = x509_parser::objects::oid_registry();
    let mut parts = vec![];
    for rdn in name.iter_rdn() {
        let attributes: Vec<String> = rdn
            .iter()
            .map(|attribute| {
                let oid = attribute.attr_type();
                let key = x509_parser::objects::oid2abbrev(oid, registry).map_or_else(|_| format!("OID.{oid}"), str::to_owned);
                let value = attribute.as_str().unwrap_or("?");
                if value.contains([',', '+', '"', '=', '\n', '<', '>', '#', ';']) {
                    format!("{key}=\"{}\"", value.replace('"', "\"\""))
                } else {
                    format!("{key}={value}")
                }
            })
            .collect();
        parts.push(attributes.join(" + "));
    }
    parts.reverse();
    parts.join(", ")
}

fn blocking<T>(work: impl FnOnce() -> T) -> T {
    match Handle::try_current() {
        Ok(handle) if handle.runtime_flavor() == RuntimeFlavor::MultiThread => tokio::task::block_in_place(work),
        _ => work(),
    }
}

/// What the log may say about an established connection.
pub struct TlsInfo {
    pub version: &'static str,
    pub cipher: String,
    pub via_additional_root: bool,
}

/// The host as used for DNS and for the certificate check: ASCII form, without one trailing dot.
pub fn server_name(host: &str) -> ProviderResult<(String, ServerName<'static>)> {
    let invalid = || ProviderError::new(Category::Configuration, "The server host or port is missing or invalid.");
    let host = host.trim();
    let host = host.strip_suffix('.').unwrap_or(host);
    let bare = host.strip_prefix('[').and_then(|h| h.strip_suffix(']')).unwrap_or(host);
    let ascii = if bare.contains(':') { bare.to_owned() } else { idna::domain_to_ascii(bare).map_err(|_| invalid())? };
    let name = ServerName::try_from(ascii.clone()).map_err(|_| invalid())?;
    Ok((ascii, name))
}

pub async fn connect_tcp(host: &str, port: u16) -> WireResult<TcpStream> {
    let stream = TcpStream::connect((host, port)).await.map_err(|error| {
        WireError::provider(Category::Network, format!("The server could not be reached ({}).", io_error_name(&error)))
    })?;
    // Commands are small and each waits for its answer.
    let _ = stream.set_nodelay(true);
    Ok(stream)
}

/// Performs the handshake. The error text of a rejected certificate can be read by `security::parse_certificate_rejection`.
pub async fn handshake(
    stream: TcpStream,
    name: ServerName<'static>,
    trust: &Arc<TlsTrust>,
) -> WireResult<(TlsStream<TcpStream>, TlsInfo)> {
    let verdict = Arc::new(Mutex::new(Verdict::default()));
    let verifier = AttemptVerifier { trust: trust.clone(), verdict: verdict.clone() };
    let failed = |message: &str| WireError::provider(Category::TlsFailure, message);
    let config = ClientConfig::builder_with_provider(crypto_provider())
        .with_protocol_versions(&[&rustls::version::TLS13, &rustls::version::TLS12])
        .map_err(|_| failed(HANDSHAKE_FAILED))?
        .dangerous()
        .with_custom_certificate_verifier(Arc::new(verifier))
        .with_no_client_auth();
    let result = TlsConnector::from(Arc::new(config)).connect(name, stream).await;
    let verdict = verdict.lock().unwrap_or_else(|p| p.into_inner());
    let stream = result.map_err(|_| failed(verdict.failure.as_deref().unwrap_or(HANDSHAKE_FAILED)))?;
    let session = stream.get_ref().1;
    let version = match session.protocol_version() {
        Some(ProtocolVersion::TLSv1_2) => "TLS 1.2",
        Some(ProtocolVersion::TLSv1_3) => "TLS 1.3",
        // Cannot happen with this configuration; kept as a second line of defence.
        _ => {
            return Err(failed(
                "The connection is not protected by TLS 1.2 or later. It was closed without sending credentials.",
            ));
        }
    };
    let cipher = session.negotiated_cipher_suite().map_or_else(String::new, |s| format!("{:?}", s.suite()));
    let info = TlsInfo { version, cipher, via_additional_root: verdict.via_additional_root };
    Ok((stream, info))
}
