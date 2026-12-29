//! Full certificate validation by Windows without any request of its own.
//!
//! A certificate can name addresses for missing issuers and revocation lists. Windows would request them itself, past the
//! address check, so a sender could reach devices in the local network. The usual platform verifier allows that; this one
//! checks chain, trust, time, usage and host name with downloads turned off and without revocation.
use rustls::{
    CertificateError, DigitallySignedStruct, Error, SignatureScheme,
    client::danger::{HandshakeSignatureValid, ServerCertVerified, ServerCertVerifier},
    crypto::{CryptoProvider, verify_tls12_signature, verify_tls13_signature},
    pki_types::{CertificateDer, ServerName, UnixTime},
};
use std::{ffi::c_void, ptr, sync::Arc};
use windows::{
    Win32::{
        Foundation::{CERT_E_CN_NO_MATCH, CERT_E_EXPIRED, CERT_E_UNTRUSTEDROOT},
        Security::Cryptography::*,
    },
    core::{HRESULT, PSTR, PWSTR},
};

#[derive(Debug)]
pub(super) struct OfflineVerifier(Arc<CryptoProvider>);

impl OfflineVerifier {
    pub(super) fn new(provider: Arc<CryptoProvider>) -> Self {
        Self(provider)
    }
}

impl ServerCertVerifier for OfflineVerifier {
    fn verify_server_cert(
        &self,
        end_entity: &CertificateDer<'_>,
        intermediates: &[CertificateDer<'_>],
        server_name: &ServerName<'_>,
        _ocsp_response: &[u8],
        _now: UnixTime,
    ) -> Result<ServerCertVerified, Error> {
        let status = verify(end_entity, intermediates, &server_name.to_str())
            .map_err(|_| Error::General("The certificate could not be checked.".into()))?;
        match status {
            HRESULT(0) => Ok(ServerCertVerified::assertion()),
            CERT_E_CN_NO_MATCH => Err(CertificateError::NotValidForName.into()),
            CERT_E_EXPIRED => Err(CertificateError::Expired.into()),
            CERT_E_UNTRUSTEDROOT => Err(CertificateError::UnknownIssuer.into()),
            _ => Err(CertificateError::ApplicationVerificationFailure.into()),
        }
    }

    fn verify_tls12_signature(
        &self,
        message: &[u8],
        cert: &CertificateDer<'_>,
        dss: &DigitallySignedStruct,
    ) -> Result<HandshakeSignatureValid, Error> {
        verify_tls12_signature(message, cert, dss, &self.0.signature_verification_algorithms)
    }

    fn verify_tls13_signature(
        &self,
        message: &[u8],
        cert: &CertificateDer<'_>,
        dss: &DigitallySignedStruct,
    ) -> Result<HandshakeSignatureValid, Error> {
        verify_tls13_signature(message, cert, dss, &self.0.signature_verification_algorithms)
    }

    fn supported_verify_schemes(&self) -> Vec<SignatureScheme> {
        self.0.signature_verification_algorithms.supported_schemes()
    }
}

struct Store(HCERTSTORE);
impl Drop for Store {
    fn drop(&mut self) {
        // SAFETY: the handle was opened by `verify` and is closed once.
        let _ = unsafe { CertCloseStore(Some(self.0), 0) };
    }
}
struct Leaf(*mut CERT_CONTEXT);
impl Drop for Leaf {
    fn drop(&mut self) {
        // SAFETY: the context was returned by CertAddEncodedCertificateToStore and is freed once.
        let _ = unsafe { CertFreeCertificateContext(Some(self.0)) };
    }
}
struct Chain(*mut CERT_CHAIN_CONTEXT);
impl Drop for Chain {
    fn drop(&mut self) {
        // SAFETY: the chain was returned by CertGetCertificateChain and is freed once.
        unsafe { CertFreeCertificateChain(self.0) };
    }
}

fn size_of_u32<T>() -> u32 {
    size_of::<T>() as u32
}

/// The result of the TLS policy of Windows for the chain; zero means valid for `server_name`.
fn verify(end_entity: &[u8], intermediates: &[CertificateDer<'_>], server_name: &str) -> windows::core::Result<HRESULT> {
    // SAFETY: a memory store takes no further parameters.
    let store = Store(unsafe {
        CertOpenStore(CERT_STORE_PROV_MEMORY, CERT_QUERY_ENCODING_TYPE(0), None, CERT_STORE_CREATE_NEW_FLAG, None)
    }?);
    for certificate in intermediates {
        // SAFETY: the store is open and the slice is valid for the call. A broken extra certificate only leaves a gap.
        let _ = unsafe {
            CertAddEncodedCertificateToStore(Some(store.0), X509_ASN_ENCODING, certificate, CERT_STORE_ADD_ALWAYS, None)
        };
    }
    let mut leaf = ptr::null_mut();
    // SAFETY: as above; `leaf` is valid for writing.
    unsafe {
        CertAddEncodedCertificateToStore(Some(store.0), X509_ASN_ENCODING, end_entity, CERT_STORE_ADD_ALWAYS, Some(&mut leaf))
    }?;
    let leaf = Leaf(leaf);

    let mut usages = [PSTR(szOID_PKIX_KP_SERVER_AUTH.0.cast_mut())];
    let usage = CTL_USAGE { cUsageIdentifier: 1, rgpszUsageIdentifier: usages.as_mut_ptr() };
    let parameters = CERT_CHAIN_PARA {
        cbSize: size_of_u32::<CERT_CHAIN_PARA>(),
        RequestedUsage: CERT_USAGE_MATCH { dwType: USAGE_MATCH_TYPE_OR, Usage: usage },
        ..Default::default()
    };
    // Without a revocation flag nothing is asked about revocation.
    let flags = CERT_CHAIN_DISABLE_AIA | CERT_CHAIN_DISABLE_AUTH_ROOT_AUTO_UPDATE | CERT_CHAIN_CACHE_ONLY_URL_RETRIEVAL;
    let mut chain = ptr::null_mut();
    // SAFETY: the leaf, the store, `parameters` and the usage array it points to live until the call returns.
    unsafe { CertGetCertificateChain(None, leaf.0, None, Some(store.0), &parameters, flags, None, &mut chain) }?;
    let chain = Chain(chain);

    let mut name: Vec<u16> = server_name.encode_utf16().chain([0]).collect();
    let mut https = HTTPSPolicyCallbackData {
        Anonymous: HTTPSPolicyCallbackData_0 { cbStruct: size_of_u32::<HTTPSPolicyCallbackData>() },
        dwAuthType: AUTHTYPE_SERVER,
        fdwChecks: 0,
        pwszServerName: PWSTR(name.as_mut_ptr()),
    };
    let policy = CERT_CHAIN_POLICY_PARA {
        cbSize: size_of_u32::<CERT_CHAIN_POLICY_PARA>(),
        dwFlags: CERT_CHAIN_POLICY_FLAGS(0),
        pvExtraPolicyPara: (&raw mut https).cast::<c_void>(),
    };
    let mut status = CERT_CHAIN_POLICY_STATUS { cbSize: size_of_u32::<CERT_CHAIN_POLICY_STATUS>(), ..Default::default() };
    // SAFETY: the chain is valid; `policy`, `https` and `name` live until the call returns; `status` is writable.
    let checked = unsafe { CertVerifyCertificateChainPolicy(CERT_CHAIN_POLICY_SSL, chain.0, &policy, &mut status) };
    checked.ok()?;
    Ok(HRESULT(status.dwError as i32))
}

#[cfg(test)]
mod tests {
    use super::*;

    /// A self-signed certificate is refused although name, time and usage are right.
    #[test]
    fn unknown_issuers_and_broken_certificates_are_refused() {
        let certificate = rcgen::generate_simple_self_signed(["p.example".to_owned()]).unwrap().cert;
        assert_eq!(verify(certificate.der(), &[], "p.example").unwrap(), CERT_E_UNTRUSTEDROOT);
        assert!(verify(b"no certificate", &[], "p.example").is_err());
    }
}
