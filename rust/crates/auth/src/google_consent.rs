use chrono::{DateTime, TimeDelta, Utc};
use mailmonitor_core::{
    accounts::{MailProtocol, OAuthConfigurationMode},
    authentication::{OAuthProviderRegistration, OAuthResource},
    clock::Clock,
};
use std::sync::{Arc, Mutex, PoisonError, Weak};

/// Needed by Gmail IMAP/POP XOAUTH2; never requested in standard mode (ADR 0007).
pub(crate) const FULL_MAIL_SCOPE: &str = "https://mail.google.com/";

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum GoogleBroadScopeRequirement {
    NotRequired,
    /// The account must be in advanced mode and the user must have confirmed the broad-access warning.
    AdvancedModeAndAcknowledgementRequired,
}

struct Pending {
    registration_id: String,
    resource_id: String,
    mode: OAuthConfigurationMode,
    expires_at: DateTime<Utc>,
}

/// Gatekeeper for `https://mail.google.com/` (ADR 0007). When the user confirms the warning, the UI calls
/// [`acknowledge`](Self::acknowledge) and keeps the result until the sign-in returned. An acknowledgement is single-use,
/// expires after [`ACKNOWLEDGEMENT_LIFETIME`](Self::ACKNOWLEDGEMENT_LIFETIME) and is withdrawn on drop.
pub struct GoogleBroadScopeConsent {
    clock: Arc<dyn Clock>,
    pending: Arc<Mutex<Option<Arc<Pending>>>>,
}

/// Withdraws the acknowledgement when dropped, unless it was consumed or replaced.
#[must_use = "dropping it withdraws the acknowledgement"]
pub struct Acknowledgement {
    slot: Weak<Mutex<Option<Arc<Pending>>>>,
    pending: Arc<Pending>,
}

impl Drop for Acknowledgement {
    fn drop(&mut self) {
        if let Some(slot) = self.slot.upgrade() {
            slot.lock().unwrap_or_else(PoisonError::into_inner).take_if(|p| Arc::ptr_eq(p, &self.pending));
        }
    }
}

impl GoogleBroadScopeConsent {
    pub const ACKNOWLEDGEMENT_LIFETIME: TimeDelta = TimeDelta::minutes(15);

    pub fn new(clock: Arc<dyn Clock>) -> Self {
        Self { clock, pending: Default::default() }
    }

    pub fn requirement(registration: &OAuthProviderRegistration, protocol: MailProtocol) -> GoogleBroadScopeRequirement {
        if registration.find_resource(protocol).is_some_and(Self::is_broad) {
            GoogleBroadScopeRequirement::AdvancedModeAndAcknowledgementRequired
        } else {
            GoogleBroadScopeRequirement::NotRequired
        }
    }

    /// A registry entry that lists the full mailbox scope without the flag is broad too.
    pub fn is_broad(resource: &OAuthResource) -> bool {
        let full = FULL_MAIL_SCOPE.trim_end_matches('/');
        let mut scopes = resource.scopes.read_only.iter().chain(&resource.scopes.manage);
        resource.requires_broad_scope || scopes.any(|s| s.trim_end_matches('/').eq_ignore_ascii_case(full))
    }

    /// Replaces any earlier unconsumed acknowledgement. `mode` is the account's configuration mode.
    pub fn acknowledge(&self, registration_id: &str, resource_id: &str, mode: OAuthConfigurationMode) -> Acknowledgement {
        let pending = Arc::new(Pending {
            registration_id: registration_id.to_owned(),
            resource_id: resource_id.to_owned(),
            mode,
            expires_at: self.clock.now_utc() + Self::ACKNOWLEDGEMENT_LIFETIME,
        });
        *self.pending.lock().unwrap_or_else(PoisonError::into_inner) = Some(pending.clone());
        Acknowledgement { slot: Arc::downgrade(&self.pending), pending }
    }

    pub(crate) fn try_consume(&self, registration_id: &str, resource_id: &str) -> Option<OAuthConfigurationMode> {
        let pending = self.pending.lock().unwrap_or_else(PoisonError::into_inner).take()?;
        (pending.expires_at > self.clock.now_utc()
            && pending.registration_id.eq_ignore_ascii_case(registration_id)
            && pending.resource_id == resource_id)
            .then_some(pending.mode)
    }
}
