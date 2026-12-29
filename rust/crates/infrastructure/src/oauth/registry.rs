//! Read access to the merged registry.
use super::loader::OAuthRegistryLoader;
use mailmonitor_core::{
    authentication::{OAuthProviderRegistration, OAuthProviderRegistry},
    configuration::AppConfiguration,
};
use std::{
    collections::HashMap,
    sync::{Arc, Mutex, PoisonError, RwLock},
};

/// Which layer supplied a registration (shown in the advanced settings).
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum OAuthRegistrationOrigin {
    /// Shipped with the application, without a client identity from a file.
    BuiltIn,
    /// A built-in entry whose client identity comes from the release file next to the executable.
    ReleaseFile,
    /// A built-in entry whose client identity comes from, or an entry added by, the developer-local file.
    DeveloperFile,
    /// The user's own registration from the configuration.
    User,
}

/// One consistent state: accepted registrations in registry order and where each came from.
#[derive(Clone, Debug, Default)]
pub struct OAuthRegistrySnapshot {
    pub registrations: Vec<Arc<OAuthProviderRegistration>>,
    pub(super) origins: HashMap<String, OAuthRegistrationOrigin>,
}
impl OAuthRegistrySnapshot {
    pub fn find(&self, id: &str) -> Option<&Arc<OAuthProviderRegistration>> {
        self.registrations.iter().find(|r| r.id.eq_ignore_ascii_case(id))
    }
    pub fn origin(&self, id: &str) -> Option<OAuthRegistrationOrigin> {
        self.origins.get(&id.to_ascii_lowercase()).copied()
    }
}

type Listener = Box<dyn Fn() + Send + Sync>;

/// Readers always see either the previous or the new complete snapshot.
pub struct OAuthRegistry {
    loader: OAuthRegistryLoader,
    snapshot: RwLock<Arc<OAuthRegistrySnapshot>>,
    listeners: Mutex<Vec<Listener>>,
}

impl OAuthRegistry {
    pub fn new(loader: OAuthRegistryLoader, configuration: Option<&AppConfiguration>) -> Self {
        let snapshot = RwLock::new(Arc::new(loader.load(configuration)));
        Self { loader, snapshot, listeners: Mutex::default() }
    }

    pub fn snapshot(&self) -> Arc<OAuthRegistrySnapshot> {
        self.snapshot.read().unwrap_or_else(PoisonError::into_inner).clone()
    }

    /// Rebuilds the registry with the user's registrations of `configuration`. Reads the small override files.
    pub fn reload(&self, configuration: &AppConfiguration) {
        let snapshot = Arc::new(self.loader.load(Some(configuration)));
        *self.snapshot.write().unwrap_or_else(PoisonError::into_inner) = snapshot;
        for listener in self.listeners.lock().unwrap_or_else(PoisonError::into_inner).iter() {
            listener();
        }
    }

    /// `listener` runs after every reload, on the thread that reloaded; it must not register further listeners.
    pub fn on_reloaded(&self, listener: impl Fn() + Send + Sync + 'static) {
        self.listeners.lock().unwrap_or_else(PoisonError::into_inner).push(Box::new(listener));
    }
}

impl OAuthProviderRegistry for OAuthRegistry {
    fn registrations(&self) -> Vec<Arc<OAuthProviderRegistration>> {
        self.snapshot().registrations.clone()
    }
    fn find(&self, id: &str) -> Option<Arc<OAuthProviderRegistration>> {
        self.snapshot().find(id).cloned()
    }
    fn find_by_email_domain(&self, email: &str) -> Option<Arc<OAuthProviderRegistration>> {
        let (user, domain) = email.trim().rsplit_once('@')?;
        let domain = domain.trim_end_matches('.');
        if user.is_empty() || domain.is_empty() {
            return None;
        }
        self.snapshot().registrations.iter().find(|r| r.email_domains.iter().any(|d| d.eq_ignore_ascii_case(domain))).cloned()
    }
}
