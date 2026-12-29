//! Owns the live mail provider of each account and hands it out as leases.
use crate::internal::lock;
use mailmonitor_core::{
    accounts::{AccountId, AccountSettings},
    providers::{MailProvider, MailProviderFactory, ProviderError, ProviderErrorCategory, ProviderResult},
};
use std::{
    collections::HashMap,
    sync::{Arc, Mutex},
    time::Duration,
};
use tokio::runtime::Handle;

/// The settings with everything neutralized that a provider does not depend on (name, colour, schedule, folders, ...).
fn connection_relevant_part(settings: &AccountSettings) -> AccountSettings {
    AccountSettings {
        display_name: String::new(),
        color: None,
        sort_order: 0,
        poll_interval: Duration::ZERO,
        notifications: Default::default(),
        monitored_folders: vec![],
        monitor_all_folders: false,
        all_folders: Default::default(),
        excluded_folders: vec![],
        view: Default::default(),
        rule_ids: vec![],
        is_enabled: true,
        ..settings.clone()
    }
}

/// True when both settings can share one provider instance.
pub fn is_same_connection(left: &AccountSettings, right: &AccountSettings) -> bool {
    connection_relevant_part(left) == connection_relevant_part(right)
}

struct Entry {
    account_id: AccountId,
    settings: AccountSettings,
    provider: Arc<dyn MailProvider>,
    /// Open leases and whether the entry is retired. Only changed while the registry's state is locked.
    usage: Mutex<(usize, bool)>,
}

impl Entry {
    /// Marks the entry retired; returns whether it has no open lease left.
    fn retire(&self) -> bool {
        let mut usage = lock(&self.usage);
        usage.1 = true;
        usage.0 == 0
    }

    async fn close(self: Arc<Self>) {
        self.provider.disconnect().await;
        tracing::debug!(account = %self.account_id, "released mail provider");
    }
}

#[derive(Default)]
struct State {
    disposed: bool,
    providers: HashMap<AccountId, Arc<Entry>>,
}

/// Exactly one live provider per account, created on first use. A replaced or released instance is disconnected only
/// after its last lease ended, so a caller still working with it is never broken.
pub struct MailProviderRegistry {
    factories: Vec<Arc<dyn MailProviderFactory>>,
    state: Arc<Mutex<State>>,
    runtime: Option<Handle>,
}

impl MailProviderRegistry {
    /// The first factory that supports an account's protocol creates its provider.
    pub fn new(factories: Vec<Arc<dyn MailProviderFactory>>) -> Self {
        Self { factories, state: Default::default(), runtime: Handle::try_current().ok() }
    }

    /// Leases the provider for exactly the connection settings passed in. Never connects.
    pub fn acquire_provider(&self, account: &AccountSettings) -> ProviderResult<MailProviderLease> {
        let mut state = lock(&self.state);
        if state.disposed {
            return Err(ProviderError::new(ProviderErrorCategory::Unknown, "The mail connections are already closed."));
        }
        let existing = state.providers.get(&account.id).cloned();
        let entry = match existing {
            Some(entry) if is_same_connection(&entry.settings, account) => entry,
            existing => {
                let factory = self.factories.iter().find(|f| f.supports(account.protocol)).ok_or_else(|| {
                    ProviderError::new(
                        ProviderErrorCategory::Configuration,
                        format!("No mail provider is available for protocol {:?}.", account.protocol),
                    )
                })?;
                let provider = factory.create(account)?;
                if let Some(outdated) = existing {
                    tracing::debug!(account = %account.id, "mail provider replaced: different connection settings");
                    if outdated.retire() {
                        self.close_in_background(outdated);
                    }
                }
                let entry = Arc::new(Entry {
                    account_id: account.id,
                    settings: account.clone(),
                    provider,
                    usage: Mutex::new((0, false)),
                });
                state.providers.insert(account.id, entry.clone());
                tracing::debug!(account = %account.id, protocol = ?account.protocol, "created mail provider");
                entry
            }
        };
        lock(&entry.usage).0 += 1;
        Ok(MailProviderLease { entry, state: self.state.clone(), runtime: self.runtime.clone() })
    }

    /// Forgets the account's provider. Without open leases it is disconnected before this returns, otherwise later.
    pub async fn release(&self, account_id: AccountId) {
        let retired = {
            let mut state = lock(&self.state);
            state.providers.remove(&account_id).map(|entry| (entry.retire(), entry))
        };
        match retired {
            Some((true, entry)) => entry.close().await,
            Some((false, _)) => {
                tracing::debug!(account = %account_id, "disconnecting is deferred until the open leases end");
            }
            None => {}
        }
    }

    /// Disconnects every provider; later requests are refused.
    pub async fn dispose(&self) {
        let unused: Vec<Arc<Entry>> = {
            let mut state = lock(&self.state);
            state.disposed = true;
            state.providers.drain().map(|(_, entry)| entry).filter(|entry| entry.retire()).collect()
        };
        for entry in unused {
            entry.close().await;
        }
    }

    /// Open leases of the providers in use.
    #[cfg(test)]
    pub(crate) fn open_leases(&self) -> usize {
        lock(&self.state).providers.values().map(|e| lock(&e.usage).0).sum()
    }

    fn close_in_background(&self, entry: Arc<Entry>) {
        close_in_background(self.runtime.as_ref(), entry);
    }
}

/// Without a runtime the connection is closed by dropping the provider.
fn close_in_background(runtime: Option<&Handle>, entry: Arc<Entry>) {
    if let Some(runtime) = Handle::try_current().ok().or_else(|| runtime.cloned()) {
        runtime.spawn(entry.close());
    }
}

/// A claim on a live provider; the provider is never disconnected while a lease is open. Drop it when the work is done.
pub struct MailProviderLease {
    entry: Arc<Entry>,
    state: Arc<Mutex<State>>,
    runtime: Option<Handle>,
}

impl MailProviderLease {
    /// The leased provider.
    pub fn provider(&self) -> &dyn MailProvider {
        &*self.entry.provider
    }
}

impl Drop for MailProviderLease {
    fn drop(&mut self) {
        let close = {
            let _state = lock(&self.state);
            let mut usage = lock(&self.entry.usage);
            usage.0 -= 1;
            usage.0 == 0 && usage.1
        };
        if close {
            close_in_background(self.runtime.as_ref(), self.entry.clone());
        }
    }
}
