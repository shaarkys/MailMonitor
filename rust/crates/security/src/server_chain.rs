//! Validation of a mail server certificate by Windows with a strict online revocation check, as .NET does it
//! (`X509RevocationMode.Online`, `X509RevocationFlag.ExcludeRoot`, `X509VerificationFlags.NoFlag`).
//!
//! Every certificate of the chain except the root is checked. A status that cannot be found out counts as an error: nothing is
//! ignored in the policy. The check may load revocation lists, OCSP answers and missing issuers and therefore blocks; the
//! caller keeps it away from threads that must not wait.
#![allow(unsafe_code)]

use std::{ffi::c_void, ptr, time::Duration};
use windows::{
    Win32::{
        Foundation::{CERT_E_CN_NO_MATCH, CERT_E_EXPIRED, CERT_E_REVOKED, CERT_E_WRONG_USAGE, CRYPT_E_REVOKED},
        Security::Cryptography::*,
    },
    core::{HRESULT, PSTR, PWSTR},
};

/// What the server presented and how it is checked.
#[derive(Clone, Copy, Debug)]
pub struct ServerChainRequest<'a> {
    /// DER.
    pub leaf: &'a [u8],
    pub intermediates: &'a [&'a [u8]],
    /// ASCII host name or IP address.
    pub host: &'a str,
    /// OCSP answer sent in the handshake; empty when there is none.
    pub stapled_ocsp: &'a [u8],
    /// Only these roots are trusted; `None` uses the roots of Windows.
    pub exclusive_roots: Option<&'a [&'a [u8]]>,
    /// `false` is meant only for tests with invented roots.
    pub check_revocation: bool,
    /// Limit for all revocation requests together, and for each request of a missing issuer.
    pub retrieval_timeout: Duration,
}

/// The findings of Windows. Several can be set at once.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct ServerChainStatus {
    /// Both policies accept the chain and nothing about revocation is open.
    pub accepted: bool,
    /// Windows reports a wrong name only when it finds nothing else.
    pub wrong_name: bool,
    pub not_time_valid: bool,
    pub revoked: bool,
    /// For at least one certificate below the root.
    pub revocation_unknown: bool,
    pub revocation_offline: bool,
    pub wrong_usage: bool,
    pub untrusted_root: bool,
    pub partial_chain: bool,
}

/// Fails only when Windows cannot check at all, for example because a certificate is not readable.
pub fn check_server_chain(request: &ServerChainRequest<'_>) -> std::io::Result<ServerChainStatus> {
    check(request, &[]).map_err(std::io::Error::other)
}

struct Store(HCERTSTORE);
impl Store {
    fn new() -> windows::core::Result<Self> {
        // SAFETY: a memory store takes no further parameters.
        unsafe { CertOpenStore(CERT_STORE_PROV_MEMORY, CERT_QUERY_ENCODING_TYPE(0), None, CERT_STORE_CREATE_NEW_FLAG, None) }
            .map(Self)
    }

    fn add(&self, der: &[u8]) -> windows::core::Result<Certificate> {
        let mut context = ptr::null_mut();
        // SAFETY: the store is open, the slice is valid for the call and `context` is writable.
        unsafe {
            CertAddEncodedCertificateToStore(Some(self.0), X509_ASN_ENCODING, der, CERT_STORE_ADD_ALWAYS, Some(&mut context))
        }?;
        Ok(Certificate(context))
    }
}
impl Drop for Store {
    fn drop(&mut self) {
        // SAFETY: the handle was opened by `Store::new` and is closed once.
        let _ = unsafe { CertCloseStore(Some(self.0), 0) };
    }
}

struct Certificate(*mut CERT_CONTEXT);
impl Drop for Certificate {
    fn drop(&mut self) {
        // SAFETY: the context was returned by CertAddEncodedCertificateToStore and is freed once.
        let _ = unsafe { CertFreeCertificateContext(Some(self.0)) };
    }
}

struct Engine(HCERTCHAINENGINE);
impl Drop for Engine {
    fn drop(&mut self) {
        // SAFETY: the engine was returned by CertCreateCertificateChainEngine and is freed once.
        unsafe { CertFreeCertificateChainEngine(Some(self.0)) };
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

/// `crls` are known revocation lists; only tests have any.
fn check(request: &ServerChainRequest<'_>, crls: &[&[u8]]) -> windows::core::Result<ServerChainStatus> {
    // Zero would mean the default of Windows.
    let timeout = u32::try_from(request.retrieval_timeout.as_millis()).unwrap_or(u32::MAX).max(1);
    let store = Store::new()?;
    for certificate in request.intermediates {
        // A broken extra certificate only leaves a gap in the chain.
        let _ = store.add(certificate);
    }
    for crl in crls {
        // SAFETY: the store is open and the slice is valid for the call.
        unsafe { CertAddEncodedCRLToStore(Some(store.0), X509_ASN_ENCODING, crl, CERT_STORE_ADD_ALWAYS, None) }?;
    }
    let leaf = store.add(request.leaf)?;
    if !request.stapled_ocsp.is_empty() {
        let blob = CRYPT_INTEGER_BLOB {
            cbData: u32::try_from(request.stapled_ocsp.len()).unwrap_or(0),
            pbData: request.stapled_ocsp.as_ptr().cast_mut(),
        };
        // SAFETY: the property takes a blob; it and the data it points to live until the call returns, and Windows copies them
        // without writing. When this fails the status is asked online.
        let _ = unsafe {
            CertSetCertificateContextProperty(leaf.0, CERT_OCSP_RESPONSE_PROP_ID, 0, Some((&raw const blob).cast::<c_void>()))
        };
    }
    let engine = request.exclusive_roots.map(|roots| exclusive_engine(roots, timeout)).transpose()?;

    let mut usages = [PSTR(szOID_PKIX_KP_SERVER_AUTH.0.cast_mut())];
    let usage = CTL_USAGE { cUsageIdentifier: 1, rgpszUsageIdentifier: usages.as_mut_ptr() };
    let parameters = CERT_CHAIN_PARA {
        cbSize: size_of_u32::<CERT_CHAIN_PARA>(),
        RequestedUsage: CERT_USAGE_MATCH { dwType: USAGE_MATCH_TYPE_OR, Usage: usage },
        dwUrlRetrievalTimeout: timeout,
        ..Default::default()
    };
    let flags = if request.check_revocation {
        CERT_CHAIN_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT | CERT_CHAIN_REVOCATION_ACCUMULATIVE_TIMEOUT
    } else {
        0
    };
    let mut chain = ptr::null_mut();
    // SAFETY: the engine, the leaf, the store, `parameters` and the usage array it points to live until the call returns.
    unsafe {
        CertGetCertificateChain(engine.as_ref().map(|e| e.0), leaf.0, None, Some(store.0), &parameters, flags, None, &mut chain)
    }?;
    let chain = Chain(chain);

    let mut name: Vec<u16> = request.host.encode_utf16().chain([0]).collect();
    let mut https = HTTPSPolicyCallbackData {
        Anonymous: HTTPSPolicyCallbackData_0 { cbStruct: size_of_u32::<HTTPSPolicyCallbackData>() },
        dwAuthType: AUTHTYPE_SERVER,
        fdwChecks: 0,
        pwszServerName: PWSTR(name.as_mut_ptr()),
    };
    let base = policy(&chain, CERT_CHAIN_POLICY_BASE, ptr::null_mut())?;
    // `https` and the name it points to live until the end of this function.
    let tls = policy(&chain, CERT_CHAIN_POLICY_SSL, (&raw mut https).cast::<c_void>())?;

    // SAFETY: CertGetCertificateChain succeeded, so the pointer refers to a chain context until `chain` is dropped.
    let errors = unsafe { (*chain.0).TrustStatus.dwErrorStatus };
    let has = |flag: u32| errors & flag != 0;
    let open = CERT_TRUST_IS_REVOKED | CERT_TRUST_REVOCATION_STATUS_UNKNOWN | CERT_TRUST_IS_OFFLINE_REVOCATION;
    let policies = [base, tls];
    Ok(ServerChainStatus {
        accepted: policies == [HRESULT(0); 2] && !has(open),
        wrong_name: tls == CERT_E_CN_NO_MATCH,
        not_time_valid: has(CERT_TRUST_IS_NOT_TIME_VALID) || policies.contains(&CERT_E_EXPIRED),
        revoked: has(CERT_TRUST_IS_REVOKED) || policies.iter().any(|p| [CRYPT_E_REVOKED, CERT_E_REVOKED].contains(p)),
        revocation_unknown: has(CERT_TRUST_REVOCATION_STATUS_UNKNOWN),
        revocation_offline: has(CERT_TRUST_IS_OFFLINE_REVOCATION),
        wrong_usage: has(CERT_TRUST_IS_NOT_VALID_FOR_USAGE) || policies.contains(&CERT_E_WRONG_USAGE),
        untrusted_root: has(CERT_TRUST_IS_UNTRUSTED_ROOT),
        partial_chain: has(CERT_TRUST_IS_PARTIAL_CHAIN),
    })
}

fn exclusive_engine(roots: &[&[u8]], timeout: u32) -> windows::core::Result<Engine> {
    let store = Store::new()?;
    for root in roots {
        store.add(root)?;
    }
    let config = CERT_CHAIN_ENGINE_CONFIG {
        cbSize: size_of_u32::<CERT_CHAIN_ENGINE_CONFIG>(),
        dwUrlRetrievalTimeout: timeout,
        hExclusiveRoot: store.0,
        ..Default::default()
    };
    let mut engine = HCERTCHAINENGINE::default();
    // SAFETY: `config` and the store live until the call returns, and the engine keeps its own reference to the store.
    unsafe { CertCreateCertificateChainEngine(&config, &mut engine) }?;
    Ok(Engine(engine))
}

/// The result of one policy without any exception; zero means valid. `extra` is null or the structure `kind` asks for, valid
/// during the call.
fn policy(chain: &Chain, kind: windows::core::PCSTR, extra: *mut c_void) -> windows::core::Result<HRESULT> {
    let parameters = CERT_CHAIN_POLICY_PARA {
        cbSize: size_of_u32::<CERT_CHAIN_POLICY_PARA>(),
        dwFlags: CERT_CHAIN_POLICY_FLAGS(0),
        pvExtraPolicyPara: extra,
    };
    let mut status = CERT_CHAIN_POLICY_STATUS { cbSize: size_of_u32::<CERT_CHAIN_POLICY_STATUS>(), ..Default::default() };
    // SAFETY: the chain is valid, `parameters` and what `extra` points to live until the call returns, `status` is writable.
    unsafe { CertVerifyCertificateChainPolicy(kind, chain.0, &parameters, &mut status) }.ok()?;
    Ok(HRESULT(status.dwError as i32))
}

#[cfg(test)]
mod tests {
    use super::*;
    use rcgen::*;

    const HOST: &str = "mail.example.com";

    struct Authority {
        der: Vec<u8>,
        issuer: Issuer<'static, KeyPair>,
    }

    fn authority(name: &str, serial: u64, parent: Option<&Authority>) -> Authority {
        let mut params = CertificateParams::new(vec![]).unwrap();
        params.distinguished_name.push(DnType::CommonName, name);
        params.is_ca = IsCa::Ca(BasicConstraints::Unconstrained);
        params.key_usages = vec![KeyUsagePurpose::KeyCertSign, KeyUsagePurpose::CrlSign];
        params.serial_number = Some(serial.into());
        params.use_authority_key_identifier_extension = parent.is_some();
        let key = KeyPair::generate().unwrap();
        let certificate = match parent {
            Some(parent) => params.signed_by(&key, &parent.issuer),
            None => params.self_signed(&key),
        };
        Authority { der: certificate.unwrap().der().to_vec(), issuer: Issuer::new(params, key) }
    }

    impl Authority {
        fn leaf(&self, usage: ExtendedKeyUsagePurpose) -> Vec<u8> {
            let mut params = CertificateParams::new(vec![HOST.to_owned()]).unwrap();
            params.serial_number = Some(77.into());
            params.extended_key_usages = vec![usage];
            params.use_authority_key_identifier_extension = true;
            params.signed_by(&KeyPair::generate().unwrap(), &self.issuer).unwrap().der().to_vec()
        }

        /// A current revocation list of this issuer.
        fn crl(&self, revoked: &[u64]) -> Vec<u8> {
            let now = time::OffsetDateTime::now_utc();
            let day = time::Duration::DAY;
            let params = CertificateRevocationListParams {
                this_update: now - day,
                next_update: now + day,
                crl_number: 1.into(),
                issuing_distribution_point: None,
                revoked_certs: revoked
                    .iter()
                    .map(|serial| RevokedCertParams {
                        serial_number: (*serial).into(),
                        revocation_time: now - day,
                        reason_code: None,
                        invalidity_date: None,
                    })
                    .collect(),
                key_identifier_method: KeyIdMethod::Sha256,
            };
            params.signed_by(&self.issuer).unwrap().der().to_vec()
        }
    }

    /// Root, one intermediate and a server certificate. No certificate names an address, so nothing is requested.
    struct Pki {
        root: Authority,
        middle: Authority,
        leaf: Vec<u8>,
    }

    impl Pki {
        fn new() -> Self {
            let root = authority("MailMonitor Chain Root", 1, None);
            let middle = authority("MailMonitor Chain Issuer", 2, Some(&root));
            let leaf = middle.leaf(ExtendedKeyUsagePurpose::ServerAuth);
            Self { root, middle, leaf }
        }

        fn check(&self, host: &str, trusted: bool, check_revocation: bool, crls: &[&[u8]]) -> ServerChainStatus {
            let roots: [&[u8]; 1] = [&self.root.der];
            let request = ServerChainRequest {
                leaf: &self.leaf,
                intermediates: &[&self.middle.der],
                host,
                stapled_ocsp: b"",
                exclusive_roots: trusted.then_some(&roots),
                check_revocation,
                retrieval_timeout: Duration::from_secs(2),
            };
            check(&request, crls).unwrap()
        }
    }

    #[test]
    fn known_good_certificates_are_accepted() {
        let pki = Pki::new();
        let status = pki.check(HOST, true, true, &[&pki.root.crl(&[]), &pki.middle.crl(&[])]);
        assert_eq!(status, ServerChainStatus { accepted: true, ..Default::default() });
    }

    #[test]
    fn an_unknown_status_of_leaf_or_intermediate_is_refused() {
        let pki = Pki::new();
        let (root, middle) = (pki.root.crl(&[]), pki.middle.crl(&[]));
        for (case, crls) in [("both", vec![]), ("leaf", vec![&root[..]]), ("intermediate", vec![&middle[..]])] {
            let status = pki.check(HOST, true, true, &crls);
            assert!(!status.accepted && status.revocation_unknown && !status.revoked, "{case}: {status:?}");
            assert!(!status.untrusted_root && !status.partial_chain, "{case}: {status:?}");
        }
        // Only the missing status was wrong.
        assert!(pki.check(HOST, true, false, &[]).accepted);
    }

    #[test]
    fn a_revoked_leaf_or_intermediate_is_refused() {
        let pki = Pki::new();
        for (root, middle) in [(vec![], vec![77]), (vec![2], vec![])] {
            let status = pki.check(HOST, true, true, &[&pki.root.crl(&root), &pki.middle.crl(&middle)]);
            assert!(!status.accepted && status.revoked, "{status:?}");
        }
    }

    #[test]
    fn a_broken_stapled_answer_does_not_replace_the_status() {
        let pki = Pki::new();
        let request = ServerChainRequest {
            leaf: &pki.leaf,
            intermediates: &[&pki.middle.der],
            host: HOST,
            stapled_ocsp: b"\x30\x03\x0a\x01\x00",
            exclusive_roots: Some(&[&pki.root.der]),
            check_revocation: true,
            retrieval_timeout: Duration::from_secs(2),
        };
        let status = check_server_chain(&request).unwrap();
        assert!(!status.accepted && status.revocation_unknown, "{status:?}");
    }

    /// The distribution point is a local server that accepts and stays silent.
    #[test]
    fn a_silent_revocation_server_is_refused_within_the_time_limit() {
        let server = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
        let root = authority("MailMonitor Silent Root", 3, None);
        let mut params = CertificateParams::new(vec![HOST.to_owned()]).unwrap();
        let address = format!("http://{}/{}.crl", server.local_addr().unwrap(), uuid::Uuid::new_v4());
        params.crl_distribution_points = vec![CrlDistributionPoint { uris: vec![address] }];
        params.extended_key_usages = vec![ExtendedKeyUsagePurpose::ServerAuth];
        let leaf = params.signed_by(&KeyPair::generate().unwrap(), &root.issuer).unwrap();
        let started = std::time::Instant::now();
        let status = check_server_chain(&ServerChainRequest {
            leaf: leaf.der(),
            intermediates: &[],
            host: HOST,
            stapled_ocsp: b"",
            exclusive_roots: Some(&[&root.der]),
            check_revocation: true,
            retrieval_timeout: Duration::from_secs(1),
        })
        .unwrap();
        assert!(!status.accepted && status.revocation_unknown && status.revocation_offline, "{status:?}");
        assert!(started.elapsed() < Duration::from_secs(10), "{:?}", started.elapsed());
    }

    #[test]
    fn root_name_usage_and_missing_issuer_are_checked() {
        let mut pki = Pki::new();
        let status = pki.check(HOST, false, false, &[]);
        assert!(!status.accepted && status.untrusted_root | status.partial_chain, "{status:?}");
        let status = pki.check("other.example.com", true, false, &[]);
        assert!(!status.accepted && status.wrong_name, "{status:?}");
        let request = ServerChainRequest {
            leaf: &pki.leaf,
            intermediates: &[],
            host: HOST,
            stapled_ocsp: b"",
            exclusive_roots: Some(&[&pki.root.der]),
            check_revocation: false,
            retrieval_timeout: Duration::from_secs(2),
        };
        let status = check_server_chain(&request).unwrap();
        assert!(!status.accepted && status.partial_chain, "{status:?}");
        assert!(check_server_chain(&ServerChainRequest { leaf: b"no certificate", ..request }).is_err());
        pki.leaf = pki.middle.leaf(ExtendedKeyUsagePurpose::ClientAuth);
        let status = pki.check(HOST, true, false, &[]);
        assert!(!status.accepted && status.wrong_usage, "{status:?}");
    }
}
