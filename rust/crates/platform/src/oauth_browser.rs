//! Opens an OAuth authorization request in the system browser (RFC 8252: never an embedded web view), but only after checking
//! that the request goes where the registry says.
use mailmonitor_core::{
    authentication::{OAuthProviderRegistration, OAuthProviderRegistry},
    platform::ExternalLauncher,
};
use std::{path::Path, sync::Arc};
use url::{Host, Url};

/// The URL must be https, its scheme, host, port and path must equal the authorization endpoint of a configured registration,
/// its `client_id` must be that registration's client ID and its `redirect_uri` must be a loopback address. Anything else is
/// refused and logged without the URL.
pub struct OAuthBrowserLauncher {
    registry: Arc<dyn OAuthProviderRegistry>,
    launcher: Arc<dyn ExternalLauncher>,
}

impl OAuthBrowserLauncher {
    pub fn new(registry: Arc<dyn OAuthProviderRegistry>, launcher: Arc<dyn ExternalLauncher>) -> Self {
        Self { registry, launcher }
    }
}

/// An `ExternalLauncher`, so that the sign-in flows can be given this one instead of the unrestricted launcher.
impl ExternalLauncher for OAuthBrowserLauncher {
    /// False when the request was refused or the browser did not start.
    fn open_url(&self, url: &Url) -> bool {
        match find_registration(url, &self.registry.registrations()) {
            Ok(registration) => {
                let opened = self.launcher.open_url(url);
                let host = url.host_str().unwrap_or_default();
                tracing::info!(registration = registration.id, host, opened, "Opened the sign-in page in the system browser");
                opened
            }
            Err(reason) => {
                tracing::warn!(reason, "Refused to open an OAuth authorization request");
                false
            }
        }
    }

    /// Signing in never opens files.
    fn open_file(&self, _path: &Path) -> bool {
        false
    }
}

/// The configured registration whose authorization endpoint and client ID the request uses, or a log-safe reason.
fn find_registration(
    url: &Url,
    registrations: &[Arc<OAuthProviderRegistration>],
) -> Result<Arc<OAuthProviderRegistration>, &'static str> {
    if url.scheme() != "https" || !url.username().is_empty() || url.password().is_some() || url.fragment().is_some() {
        return Err("not an absolute https URL without user information and fragment");
    }
    let endpoint_matches: Vec<_> = registrations
        .iter()
        .filter(|r| r.is_configured() && r.authorization_endpoint.as_ref().is_some_and(|endpoint| same_endpoint(endpoint, url)))
        .collect();
    if endpoint_matches.is_empty() {
        return Err("the host and path are not the authorization endpoint of a configured registration");
    }

    let values = |name: &str| -> Vec<_> {
        url.query_pairs().filter(|(key, _)| key.eq_ignore_ascii_case(name)).map(|(_, value)| value).collect()
    };
    let (client_ids, redirects) = (values("client_id"), values("redirect_uri"));
    let ([client_id], [redirect]) = (client_ids.as_slice(), redirects.as_slice()) else {
        return Err("the request must carry exactly one client_id and one redirect_uri");
    };
    if !is_loopback_redirect(redirect) {
        return Err("the redirect URI is not a loopback address");
    }
    endpoint_matches
        .into_iter()
        .find(|r| r.client_id.as_deref() == Some(client_id.as_ref()))
        .cloned()
        .ok_or("the client ID does not belong to the registration of this endpoint")
}

fn same_endpoint(endpoint: &Url, request: &Url) -> bool {
    endpoint.scheme() == request.scheme()
        && endpoint.host() == request.host()
        && endpoint.port_or_known_default() == request.port_or_known_default()
        && endpoint.path() == request.path()
}

/// An IP literal only: the name `localhost` could be resolved elsewhere.
fn is_loopback_redirect(value: &str) -> bool {
    Url::parse(value).is_ok_and(|redirect| {
        redirect.scheme() == "http"
            && redirect.username().is_empty()
            && redirect.password().is_none()
            && match redirect.host() {
                Some(Host::Ipv4(address)) => address.is_loopback(),
                Some(Host::Ipv6(address)) => address.is_loopback(),
                _ => false,
            }
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::external_launcher::SystemLauncher;
    use mailmonitor_core::authentication::{OAuthAccountTypes, OAuthClientKind};
    use std::sync::Mutex;

    struct Registry(Vec<Arc<OAuthProviderRegistration>>);
    impl OAuthProviderRegistry for Registry {
        fn registrations(&self) -> Vec<Arc<OAuthProviderRegistration>> {
            self.0.clone()
        }
        fn find(&self, id: &str) -> Option<Arc<OAuthProviderRegistration>> {
            self.0.iter().find(|r| r.id == id).cloned()
        }
        fn find_by_email_domain(&self, _email: &str) -> Option<Arc<OAuthProviderRegistration>> {
            None
        }
    }

    fn registration(id: &str, endpoint: &str, client_id: Option<&str>) -> Arc<OAuthProviderRegistration> {
        Arc::new(OAuthProviderRegistration {
            id: id.into(),
            display_name: id.into(),
            client_kind: OAuthClientKind::NativeAppPkce,
            client_id: client_id.map(Into::into),
            client_secret: None,
            authority: None,
            tenant: None,
            account_types: OAuthAccountTypes::default(),
            authorization_endpoint: Some(Url::parse(endpoint).unwrap()),
            token_endpoint: None,
            revocation_endpoint: None,
            redirect_uris: Vec::new(),
            resources: Vec::new(),
            email_domains: Vec::new(),
            is_built_in: false,
        })
    }

    /// Whether each request is passed on to the browser.
    fn opened(urls: &[&str]) -> Vec<bool> {
        let started = Arc::new(Mutex::new(Vec::new()));
        let log = started.clone();
        let system = SystemLauncher::with_start(move |target| {
            log.lock().unwrap().push(target.to_owned());
            Ok(())
        });
        let registry = Registry(vec![
            registration("one", "https://login.example.com/authorize", Some("client-1")),
            registration("two", "https://login.example.com/authorize", Some("client-2")),
            registration("unconfigured", "https://other.example.com/authorize", None),
        ]);
        let launcher = OAuthBrowserLauncher::new(Arc::new(registry), Arc::new(system));
        urls.iter()
            .map(|url| {
                let before = started.lock().unwrap().len();
                let result = launcher.open_url(&Url::parse(url).unwrap());
                assert_eq!(result, started.lock().unwrap().len() > before, "{url}");
                result
            })
            .collect()
    }

    #[test]
    fn a_request_to_a_registered_endpoint_is_opened() {
        let requests = [
            "https://login.example.com/authorize?client_id=client-1&redirect_uri=http%3A%2F%2F127.0.0.1%3A5000%2F&state=s",
            "https://LOGIN.example.com:443/authorize?client_id=client-2&redirect_uri=http%3A%2F%2F%5B%3A%3A1%5D%3A5000%2Fcb",
        ];
        assert_eq!(vec![true; requests.len()], opened(&requests));
    }

    #[test]
    fn every_other_request_is_refused() {
        const LOOPBACK: &str = "redirect_uri=http%3A%2F%2F127.0.0.1%3A5000%2F";
        let requests = [
            format!("http://login.example.com/authorize?client_id=client-1&{LOOPBACK}"),
            format!("https://user@login.example.com/authorize?client_id=client-1&{LOOPBACK}"),
            format!("https://login.example.com/authorize?client_id=client-1&{LOOPBACK}#fragment"),
            format!("https://login.example.com:8443/authorize?client_id=client-1&{LOOPBACK}"),
            format!("https://login.example.com/Authorize?client_id=client-1&{LOOPBACK}"),
            format!("https://login.example.com.evil.invalid/authorize?client_id=client-1&{LOOPBACK}"),
            format!("https://other.example.com/authorize?client_id=client-1&{LOOPBACK}"),
            format!("https://login.example.com/authorize?{LOOPBACK}"),
            format!("https://login.example.com/authorize?client_id=client-1&CLIENT_ID=client-2&{LOOPBACK}"),
            format!("https://login.example.com/authorize?client_id=client-1&{LOOPBACK}&{LOOPBACK}"),
            format!("https://login.example.com/authorize?client_id=Client-1&{LOOPBACK}"),
            "https://login.example.com/authorize?client_id=client-1".into(),
            "https://login.example.com/authorize?client_id=client-1&redirect_uri=https%3A%2F%2F127.0.0.1%2F".into(),
            "https://login.example.com/authorize?client_id=client-1&redirect_uri=http%3A%2F%2Flocalhost%3A5000%2F".into(),
            "https://login.example.com/authorize?client_id=client-1&redirect_uri=http%3A%2F%2F192.0.2.1%2F".into(),
            "https://login.example.com/authorize?client_id=client-1&redirect_uri=http%3A%2F%2Fu%40127.0.0.1%2F".into(),
        ];
        let requests: Vec<&str> = requests.iter().map(String::as_str).collect();
        for (request, opened) in requests.iter().zip(opened(&requests)) {
            assert!(!opened, "{request}");
        }
    }
}
