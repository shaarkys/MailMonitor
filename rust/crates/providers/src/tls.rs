//! TCP connection and TLS (imap-pop3.md section 2.2, threat model T-NET-2).
//!
//! A certificate is accepted when the operating system accepts it for the host name. If the operating system rejects nothing but
//! the chain and additional roots are configured, the chain is checked again with those roots. Everything else is rejected;
//! there is no "accept anyway". The reason is kept, so that the error can show name, issuer, validity and fingerprint.
//!
//! Revocation on Windows: every certificate except the root is checked online, and an answer that cannot be obtained is an error,
//! as in the .NET version (`security::server_chain`). Other systems use the platform verifier with its own revocation rules,
//! which may accept an unknown answer.
//!
//! The check blocks while it loads revocation data. The handshake therefore runs on a thread for blocking work: the connect
//! timeout and a cancellation end the waiting at once, and [`MAX_RETRIEVAL`] limits how long the thread goes on.
use crate::{
    errors::{WireError, WireResult, io_error_name},
    options::ProviderOptions,
};
use chrono::{DateTime, Utc};
use mailmonitor_core::CancellationToken;
use mailmonitor_core::providers::{ProviderError, ProviderErrorCategory as Category, ProviderResult};
use mailmonitor_security::format_certificate_rejection;
use rustls::client::danger::{HandshakeSignatureValid, ServerCertVerified, ServerCertVerifier};
use rustls::crypto::CryptoProvider;
use rustls::pki_types::{CertificateDer, ServerName, UnixTime};
use rustls::{CertificateError, ClientConfig, DigitallySignedStruct, ProtocolVersion, SignatureScheme};
use sha2::{Digest, Sha256};
use std::sync::{Arc, Mutex};
use std::time::Duration;
use tokio::net::TcpStream;
use tokio::runtime::Handle;
use tokio_rustls::{TlsConnector, client::TlsStream};
use x509_parser::prelude::{FromDer, X509Certificate, X509Name};

pub const HANDSHAKE_FAILED: &str = "The TLS handshake with the server failed.";

/// Longest time for all revocation requests of one check. A certificate is checked at most twice.
const MAX_RETRIEVAL: Duration = Duration::from_secs(15);

/// `ring` needs no C toolchain. The deprecation only points out that it offers no post-quantum key exchange.
#[allow(deprecated)]
fn crypto_provider() -> Arc<CryptoProvider> {
    Arc::new(rustls::crypto::ring::default_provider())
}

/// What the server presented.
struct Presented<'a> {
    leaf: &'a CertificateDer<'a>,
    intermediates: &'a [CertificateDer<'a>],
    name: &'a ServerName<'a>,
    ocsp: &'a [u8],
    now: UnixTime,
}

/// The trust decision shared by all connections of a factory.
#[derive(Debug)]
pub struct TlsTrust {
    crypto: Arc<CryptoProvider>,
    checker: Checker,
    roots: Vec<CertificateDer<'static>>,
}

impl TlsTrust {
    pub fn new(options: &ProviderOptions) -> ProviderResult<Self> {
        let crypto = crypto_provider();
        let roots = options.additional_trusted_roots.clone();
        Ok(Self { checker: Checker::new(options, &roots, &crypto)?, crypto, roots })
    }
}

#[cfg(windows)]
use windows_checker::Checker;
#[cfg(windows)]
mod windows_checker {
    use super::*;
    use mailmonitor_security::server_chain::{ServerChainRequest, ServerChainStatus, check_server_chain};

    #[derive(Debug)]
    pub struct Checker {
        check_revocation: bool,
        retrieval_timeout: Duration,
    }

    impl Checker {
        pub fn new(
            options: &ProviderOptions,
            roots: &[CertificateDer<'static>],
            _: &Arc<CryptoProvider>,
        ) -> ProviderResult<Self> {
            if roots.iter().any(|root| X509Certificate::from_der(root).is_err()) {
                return Err(unusable_root());
            }
            Ok(Self {
                check_revocation: options.check_certificate_revocation,
                retrieval_timeout: options.connect_timeout.min(MAX_RETRIEVAL),
            })
        }

        /// With the roots of the system, or with nothing but `roots`.
        pub fn check(&self, presented: &Presented<'_>, roots: Option<&[CertificateDer<'_>]>) -> Result<(), Finding> {
            let intermediates: Vec<&[u8]> = presented.intermediates.iter().map(AsRef::as_ref).collect();
            let exclusive: Option<Vec<&[u8]>> = roots.map(|roots| roots.iter().map(AsRef::as_ref).collect());
            let status = check_server_chain(&ServerChainRequest {
                leaf: presented.leaf,
                intermediates: &intermediates,
                host: &presented.name.to_str(),
                stapled_ocsp: presented.ocsp,
                exclusive_roots: exclusive.as_deref(),
                check_revocation: self.check_revocation || roots.is_none(),
                retrieval_timeout: self.retrieval_timeout,
            })
            .map_err(|_| Finding::from(rustls::Error::General("The certificate could not be checked.".to_owned())))?;
            if status.accepted { Ok(()) } else { Err(finding(&status)) }
        }
    }

    fn finding(status: &ServerChainStatus) -> Finding {
        let error = if status.revoked {
            CertificateError::Revoked
        } else if status.not_time_valid {
            CertificateError::Expired
        } else if status.untrusted_root || status.partial_chain {
            CertificateError::UnknownIssuer
        } else if status.wrong_usage {
            CertificateError::InvalidPurpose
        } else if status.wrong_name {
            CertificateError::NotValidForName
        } else if status.revocation_unknown || status.revocation_offline {
            CertificateError::UnknownRevocationStatus
        } else {
            CertificateError::ApplicationVerificationFailure
        };
        Finding {
            error: error.into(),
            wrong_time: status.not_time_valid,
            wrong_usage: status.wrong_usage,
            revocation_unknown: status.revocation_unknown,
            revocation_offline: status.revocation_offline,
        }
    }
}

#[cfg(not(windows))]
use platform_checker::Checker;
/// Also compiled for the tests on Windows, so that it does not break unnoticed.
#[cfg(any(not(windows), test))]
mod platform_checker {
    use super::*;
    use rustls_platform_verifier::Verifier;

    #[derive(Debug)]
    pub struct Checker {
        system: Verifier,
        extended: Option<Verifier>,
    }

    impl Checker {
        pub fn new(_: &ProviderOptions, roots: &[CertificateDer<'static>], crypto: &Arc<CryptoProvider>) -> ProviderResult<Self> {
            let failed =
                |_| ProviderError::new(Category::Configuration, "The certificate verification of the system is not available.");
            let extended = (!roots.is_empty())
                .then(|| Verifier::new_with_extra_roots(roots.to_vec(), crypto.clone()))
                .transpose()
                .map_err(|_| unusable_root())?;
            Ok(Self { system: Verifier::new(crypto.clone()).map_err(failed)?, extended })
        }

        pub fn check(&self, presented: &Presented<'_>, roots: Option<&[CertificateDer<'_>]>) -> Result<(), Finding> {
            // The platform refuses a self-signed server certificate that was configured itself. Name, dates and purpose were
            // checked before.
            if roots.is_some_and(|roots| roots.iter().any(|root| root.as_ref() == presented.leaf.as_ref())) {
                return Ok(());
            }
            let verifier = if roots.is_some() { self.extended.as_ref().unwrap_or(&self.system) } else { &self.system };
            let Presented { leaf, intermediates, name, ocsp, now } = *presented;
            verifier.verify_server_cert(leaf, intermediates, name, ocsp, now).map(drop).map_err(Finding::from)
        }
    }
}

fn unusable_root() -> ProviderError {
    ProviderError::new(Category::Configuration, "An additional trusted root certificate is not usable.")
}

/// Why the operating system refused a certificate.
struct Finding {
    error: rustls::Error,
    wrong_time: bool,
    wrong_usage: bool,
    revocation_unknown: bool,
    revocation_offline: bool,
}

impl From<rustls::Error> for Finding {
    fn from(error: rustls::Error) -> Self {
        let revocation_unknown = error == rustls::Error::InvalidCertificate(CertificateError::UnknownRevocationStatus);
        Self { error, wrong_time: false, wrong_usage: false, revocation_unknown, revocation_offline: false }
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
        let result = self.verify(&Presented { leaf, intermediates, name, ocsp, now });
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
        rustls::crypto::verify_tls12_signature(
            message,
            certificate,
            signature,
            &self.trust.crypto.signature_verification_algorithms,
        )
    }
    fn verify_tls13_signature(
        &self,
        message: &[u8],
        certificate: &CertificateDer<'_>,
        signature: &DigitallySignedStruct,
    ) -> Result<HandshakeSignatureValid, rustls::Error> {
        rustls::crypto::verify_tls13_signature(
            message,
            certificate,
            signature,
            &self.trust.crypto.signature_verification_algorithms,
        )
    }
    fn supported_verify_schemes(&self) -> Vec<SignatureScheme> {
        self.trust.crypto.signature_verification_algorithms.supported_schemes()
    }
}

impl AttemptVerifier {
    /// `Ok(true)`: trusted only through an additional root.
    fn verify(&self, presented: &Presented<'_>) -> Result<bool, (rustls::Error, String)> {
        let trust = &self.trust;
        let Err(mut finding) = trust.checker.check(presented, None) else {
            return Ok(false);
        };
        let Ok((_, certificate)) = X509Certificate::from_der(presented.leaf) else {
            return Err((finding.error, "The server certificate could not be read.".to_owned()));
        };
        let mut problems = Problems::find(&finding, &certificate, presented);
        if problems.only_chain() && !trust.roots.is_empty() {
            finding = match trust.checker.check(presented, Some(&trust.roots)) {
                Ok(()) => return Ok(true),
                Err(finding) => finding,
            };
            // Like .NET: the second check is the one that decided.
            problems = Problems::find(&finding, &certificate, presented);
        }
        Err((finding.error, problems.describe(presented.leaf, &certificate)))
    }
}

/// What is wrong with a rejected certificate, in the terms of the .NET policy errors.
struct Problems {
    wrong_name: bool,
    wrong_time: bool,
    revoked: bool,
    wrong_usage: bool,
    revocation_unknown: bool,
    revocation_offline: bool,
    /// `UntrustedRoot` or `PartialChain`.
    chain: Option<&'static str>,
}

impl Problems {
    fn find(finding: &Finding, certificate: &X509Certificate<'_>, presented: &Presented<'_>) -> Self {
        use rustls::Error::InvalidCertificate as Invalid;
        let Presented { leaf, intermediates, name, now, .. } = *presented;
        let error = &finding.error;
        let wrong_name =
            matches!(error, Invalid(CertificateError::NotValidForName | CertificateError::NotValidForNameContext { .. }))
                || rustls::server::ParsedCertificate::try_from(leaf)
                    .and_then(|parsed| rustls::client::verify_server_name(&parsed, name))
                    .is_err();
        let seconds = i64::try_from(now.as_secs()).unwrap_or(i64::MAX);
        let validity = certificate.validity();
        let wrong_time =
            finding.wrong_time || seconds < validity.not_before.timestamp() || seconds > validity.not_after.timestamp();
        // An unreadable extension counts as "not allowed".
        let wrong_usage = finding.wrong_usage
            || matches!(error, Invalid(CertificateError::InvalidPurpose | CertificateError::InvalidPurposeContext { .. }))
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
            revocation_unknown: finding.revocation_unknown,
            revocation_offline: finding.revocation_offline,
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
            self.revocation_unknown.then_some("RevocationStatusUnknown"),
            self.revocation_offline.then_some("OfflineRevocation"),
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
        let revocation = self.revocation_unknown || self.revocation_offline;
        if revocation && self.chain.is_none() && !self.revoked && self.only_chain() {
            // Everything else is in order, so this is what the user has to know.
            reason.push_str(". It could not be checked online whether a certificate was revoked");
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
    let connect = TlsConnector::from(Arc::new(config)).connect(name, stream);
    // Ends the work when this future is dropped (timeout or cancellation). Only a running certificate check goes on.
    let dropped = CancellationToken::new();
    let _guard = dropped.clone().drop_guard();
    let runtime = Handle::current();
    let result = tokio::task::spawn_blocking(move || runtime.block_on(dropped.run_until_cancelled(connect)))
        .await
        .map_err(|_| failed(HANDSHAKE_FAILED))?
        .ok_or(WireError::Cancelled)?;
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

#[cfg(test)]
mod tests {
    use super::*;

    /// What other systems use; here with the platform verifier of Windows.
    #[test]
    fn the_platform_checker_trusts_only_the_given_roots() {
        let key = |name: &str| rcgen::generate_simple_self_signed([name.to_owned()]).unwrap().cert.der().clone();
        let (trusted, foreign) = (key("mail.example.com"), key("mail.example.com"));
        let name = ServerName::try_from("mail.example.com").unwrap();
        let roots = [trusted.clone()];
        let checker = platform_checker::Checker::new(&ProviderOptions::default(), &roots, &crypto_provider()).unwrap();
        let check = |leaf: &CertificateDer<'_>, roots: Option<&[CertificateDer<'_>]>| {
            checker.check(&Presented { leaf, intermediates: &[], name: &name, ocsp: b"", now: UnixTime::now() }, roots).is_ok()
        };
        assert!(check(&trusted, Some(&roots)));
        assert!(!check(&trusted, None) && !check(&foreign, None) && !check(&foreign, Some(&roots)));
    }
}
