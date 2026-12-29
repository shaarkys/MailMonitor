//! Interactive OAuth sign-in and sign-out for the account wizard and the accounts window, and their texts.

use crate::{
    app::App,
    display,
    strings::{tr, trf},
};
use mailmonitor_auth::GoogleBroadScopeConsent;
use mailmonitor_core::{
    accounts::{AccessMode, AccountId, AccountSettings, AuthenticationKind, MailProtocol, OAuthConfigurationMode},
    authentication::{
        AccessTokenProvider, OAuthClientKind, OAuthProviderRegistration, OAuthResource, OAuthSignInRequest, OAuthSignInResult,
        TokenError, TokenFailureKind,
    },
    secrets::{SecretStore, SecretStoreAvailability},
};
use mailmonitor_infrastructure::oauth::{OAuthRegistrationOrigin, OAuthRegistry, OAuthRegistrySnapshot, authorization_host};
use mailmonitor_security::text::clean_single_line;
use std::{rc::Rc, sync::Arc};
use tokio_util::sync::CancellationToken;
use url::Url;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum ProviderFamily {
    Microsoft,
    Google,
    /// This version has no sign-in for it.
    Other,
}

/// MSAL registrations are Microsoft; native-app registrations on Google's own endpoints are Google.
pub fn family_of(registration: &OAuthProviderRegistration) -> ProviderFamily {
    let is = |url: &Option<Url>, host: &str| {
        url.as_ref().is_some_and(|u| {
            u.scheme() == "https" && u.port().is_none() && u.host_str().is_some_and(|h| h.eq_ignore_ascii_case(host))
        })
    };
    if registration.client_kind == OAuthClientKind::Msal {
        ProviderFamily::Microsoft
    } else if is(&registration.authorization_endpoint, "accounts.google.com")
        && is(&registration.token_endpoint, "oauth2.googleapis.com")
    {
        ProviderFamily::Google
    } else {
        ProviderFamily::Other
    }
}

/// A registration that serves a protocol, with everything shown before signing in.
#[derive(Clone, Debug)]
pub struct OAuthChoice {
    pub registration: Arc<OAuthProviderRegistration>,
    pub origin: OAuthRegistrationOrigin,
    pub mode: OAuthConfigurationMode,
    pub family: ProviderFamily,
    pub protocol: MailProtocol,
    pub resource: OAuthResource,
    /// A client ID is set and this version can sign in to the provider.
    pub can_sign_in: bool,
    /// Full mailbox access (Gmail with IMAP or POP3), which the user has to confirm (ADR 0007).
    pub requires_broad_scope: bool,
    pub authorization_host: Option<String>,
}

impl OAuthChoice {
    pub fn display_name(&self) -> String {
        clean_single_line(&self.registration.display_name, 100)
    }
    pub fn label(&self) -> String {
        trf("OAuth_ChoiceLabel", &[&self.display_name(), origin_text(self.origin)])
    }
    /// The hosts that receive the access tokens.
    pub fn token_hosts(&self) -> String {
        let mut hosts: Vec<_> = self.resource.allowed_hosts.iter().map(|h| h.to_lowercase()).collect();
        let mut seen = std::collections::HashSet::new();
        hosts.retain(|h| seen.insert(h.clone()));
        hosts.join(", ")
    }
}

#[derive(Debug)]
pub enum SignInFailure {
    Token(TokenFailureKind),
    /// Nothing is signed in without a place that protects the tokens.
    SecretStore,
}

pub struct SignInService {
    pub registry: Arc<OAuthRegistry>,
    pub tokens: Arc<dyn AccessTokenProvider>,
    pub consent: Arc<GoogleBroadScopeConsent>,
    pub secrets: Arc<dyn SecretStore>,
    /// Handle of the window that owns the sign-in window of the system; 0 when there is none.
    pub parent_window: Rc<dyn Fn() -> isize>,
}

impl SignInService {
    pub fn new(app: &App) -> Self {
        let (services, windows) = (&app.services, app.windows.clone());
        Self {
            registry: services.oauth.registry.clone(),
            tokens: services.tokens.clone(),
            consent: services.google_consent.clone(),
            secrets: services.secrets.clone(),
            parent_window: Rc::new(move || windows.owner_handle().unwrap_or(0)),
        }
    }

    /// Registrations of a family for IMAP or POP3, those of the application first. Full mailbox access is never requested with
    /// a registration of the application (ADR 0007).
    pub fn choices(&self, family: ProviderFamily, protocol: MailProtocol) -> Vec<OAuthChoice> {
        let snapshot = self.registry.snapshot();
        let mut choices: Vec<_> = snapshot
            .registrations
            .iter()
            .filter(|r| family_of(r) == family)
            .filter_map(|r| choice(r, &snapshot, protocol))
            .filter(|c| !c.requires_broad_scope || c.mode == OAuthConfigurationMode::Advanced)
            .collect();
        choices.sort_by_key(|c| (c.mode == OAuthConfigurationMode::Advanced, !c.can_sign_in));
        choices
    }

    /// The registration of an existing account; `None` when the registry does not have it (any more).
    pub fn describe(&self, registration_id: &str, protocol: MailProtocol) -> Option<OAuthChoice> {
        let snapshot = self.registry.snapshot();
        choice(snapshot.find(registration_id)?, &snapshot, protocol)
    }

    /// Only after a click of the user, and for full mailbox access only after its warning was confirmed.
    pub async fn sign_in(
        &self,
        choice: &OAuthChoice,
        access_mode: AccessMode,
        login_hint: Option<String>,
        expected_provider_account_id: Option<String>,
        cancel: &CancellationToken,
    ) -> Result<OAuthSignInResult, SignInFailure> {
        let id = &choice.registration.id;
        if choice.requires_broad_scope && choice.mode != OAuthConfigurationMode::Advanced {
            return Err(SignInFailure::Token(TokenFailureKind::ConsentRequired));
        }
        let _acknowledgement =
            choice.requires_broad_scope.then(|| self.consent.acknowledge(id, &choice.resource.id, choice.mode));
        let request = OAuthSignInRequest {
            registration_id: id.clone(),
            protocol: choice.protocol,
            access_mode,
            login_hint,
            parent_window: (self.parent_window)(),
            expected_provider_account_id,
        };
        tracing::info!(registration = %id, protocol = ?choice.protocol, mode = ?choice.mode, "Interactive sign-in requested");
        match self.tokens.sign_in_interactive(&request, cancel).await {
            Ok(result) => {
                tracing::info!(registration = %id, "Interactive sign-in completed");
                Ok(result)
            }
            Err(error) => Err(self.failure(error).await),
        }
    }

    pub async fn sign_out(&self, account: &AccountSettings) -> Result<(), SignInFailure> {
        match self.tokens.sign_out(account, &CancellationToken::new()).await {
            Ok(()) => Ok(()),
            Err(error) => Err(self.failure(error).await),
        }
    }

    async fn failure(&self, error: TokenError) -> SignInFailure {
        tracing::warn!(kind = ?error.kind, "The sign-in or sign-out failed");
        // The token services report a failing secret store only as an unknown failure.
        let store_failed = error.kind == TokenFailureKind::Unknown
            && self.secrets.status().await.availability != SecretStoreAvailability::Available;
        if store_failed { SignInFailure::SecretStore } else { SignInFailure::Token(error.kind) }
    }
}

fn choice(
    registration: &Arc<OAuthProviderRegistration>,
    snapshot: &OAuthRegistrySnapshot,
    protocol: MailProtocol,
) -> Option<OAuthChoice> {
    if !matches!(protocol, MailProtocol::Imap | MailProtocol::Pop3) {
        return None;
    }
    let resource = registration.find_resource(protocol)?.clone();
    let origin = snapshot.origin(&registration.id).unwrap_or(OAuthRegistrationOrigin::BuiltIn);
    let family = family_of(registration);
    Some(OAuthChoice {
        registration: registration.clone(),
        origin,
        mode: match origin {
            OAuthRegistrationOrigin::DeveloperFile | OAuthRegistrationOrigin::User => OAuthConfigurationMode::Advanced,
            OAuthRegistrationOrigin::BuiltIn | OAuthRegistrationOrigin::ReleaseFile => OAuthConfigurationMode::Standard,
        },
        family,
        protocol,
        can_sign_in: registration.is_configured() && family != ProviderFamily::Other,
        requires_broad_scope: family == ProviderFamily::Google && GoogleBroadScopeConsent::is_broad(&resource),
        authorization_host: authorization_host(registration),
        resource,
    })
}

/// Another account already uses this identity with the same registration.
pub fn is_bound_to_other_account(
    accounts: &[AccountSettings],
    registration_id: &str,
    provider_account_id: &str,
    except: Option<AccountId>,
) -> bool {
    accounts.iter().any(|a| {
        Some(a.id) != except
            && a.authentication.kind == AuthenticationKind::OAuth2
            && a.authentication.oauth.as_ref().is_some_and(|o| {
                o.registration_id.eq_ignore_ascii_case(registration_id)
                    && o.provider_account_id.as_deref() == Some(provider_account_id)
            })
    })
}

pub fn origin_text(origin: OAuthRegistrationOrigin) -> &'static str {
    tr(match origin {
        OAuthRegistrationOrigin::BuiltIn => "OAuth_Origin_BuiltIn",
        OAuthRegistrationOrigin::ReleaseFile => "OAuth_Origin_ReleaseFile",
        OAuthRegistrationOrigin::DeveloperFile => "OAuth_Origin_DeveloperFile",
        OAuthRegistrationOrigin::User => "OAuth_Origin_User",
    })
}

/// The reason of a failure for the user; never the text of the provider.
pub fn failure_text(failure: &SignInFailure, provider: &str) -> String {
    let kind = match failure {
        SignInFailure::SecretStore => return tr("OAuth_Error_SecretStore").into(),
        SignInFailure::Token(kind) => kind,
    };
    match kind {
        TokenFailureKind::Cancelled => tr("OAuth_Error_Cancelled").into(),
        TokenFailureKind::PolicyBlocked => trf("OAuth_Error_PolicyBlocked", &[provider]),
        TokenFailureKind::NotConfigured => trf("OAuth_Error_NotConfigured", &[provider]),
        TokenFailureKind::ConsentRequired => tr("OAuth_Error_ConsentRequired").into(),
        TokenFailureKind::InteractionRequired => tr("OAuth_Error_InteractionRequired").into(),
        TokenFailureKind::Revoked => tr("OAuth_Error_Revoked").into(),
        TokenFailureKind::Network => tr("OAuth_Error_Network").into(),
        TokenFailureKind::Unknown => tr("OAuth_Error_Unknown").into(),
    }
}

/// What signing out does at the provider.
pub fn sign_out_explanation(choice: Option<&OAuthChoice>) -> &'static str {
    tr(match choice.map(|c| c.family) {
        Some(ProviderFamily::Microsoft) => "OAuth_SignOut_Microsoft",
        Some(ProviderFamily::Google) => "OAuth_SignOut_Google",
        _ if choice.is_some_and(|c| c.registration.revocation_endpoint.is_some()) => "OAuth_SignOut_GenericRevocation",
        _ => "OAuth_SignOut_Generic",
    })
}

/// "IMAP (recommended)" and "POP3".
pub fn protocol_label(protocol: MailProtocol) -> String {
    let name = display::protocol(protocol);
    if protocol == MailProtocol::Imap { trf("Wizard_SignIn_ProtocolRecommended", &[name]) } else { name.into() }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{
        account_form::testing::{Fixture, imap_account},
        strings::{Language, test_language},
    };

    #[test]
    fn full_mailbox_access_is_never_offered_with_a_registration_of_the_application() {
        let sign_in = Fixture::with_registrations().sign_in();
        let google = sign_in.choices(ProviderFamily::Google, MailProtocol::Imap);
        assert!(!google.is_empty());
        for choice in google {
            assert_eq!(choice.mode, OAuthConfigurationMode::Advanced);
            assert!(choice.requires_broad_scope);
        }
        let microsoft = sign_in.choices(ProviderFamily::Microsoft, MailProtocol::Imap);
        assert_eq!(microsoft.first().unwrap().mode, OAuthConfigurationMode::Standard);
        assert_eq!(microsoft.last().unwrap().registration.id, "test-empty", "one without a client ID comes last");
        assert!(!microsoft.last().unwrap().can_sign_in);
        assert!(sign_in.choices(ProviderFamily::Microsoft, MailProtocol::Mock).is_empty());
    }

    #[tokio::test]
    async fn full_mailbox_access_in_the_standard_mode_is_refused_before_the_provider_is_asked() {
        let fixture = Fixture::with_registrations();
        let sign_in = fixture.sign_in();
        let mut choice = sign_in.choices(ProviderFamily::Google, MailProtocol::Imap).remove(0);
        choice.mode = OAuthConfigurationMode::Standard;
        let result = sign_in.sign_in(&choice, AccessMode::ReadOnly, None, None, &CancellationToken::new()).await;
        assert!(matches!(result, Err(SignInFailure::Token(TokenFailureKind::ConsentRequired))));
        assert!(fixture.tokens.requests.lock().unwrap().is_empty());
    }

    #[tokio::test]
    async fn failures_have_own_texts_without_those_of_the_provider() {
        let _language = test_language(Language::English);
        let fixture = Fixture::with_registrations();
        let sign_in = fixture.sign_in();
        let choice = sign_in.describe("TEST-microsoft", MailProtocol::Imap).unwrap();
        let mut texts = std::collections::HashSet::new();
        use TokenFailureKind::*;
        for kind in [Cancelled, PolicyBlocked, NotConfigured, ConsentRequired, InteractionRequired, Revoked, Network, Unknown] {
            *fixture.tokens.result.lock().unwrap() = Err(kind);
            let failure =
                sign_in.sign_in(&choice, AccessMode::ReadOnly, None, None, &CancellationToken::new()).await.unwrap_err();
            let text = failure_text(&failure, "Microsoft");
            assert!(!text.is_empty() && !text.contains("AADSTS"));
            assert!(texts.insert(text));
        }
        // An unknown failure while the secret store is locked is a failure of the store.
        *fixture.secrets.availability.lock().unwrap() = SecretStoreAvailability::Locked;
        let failure = sign_in.sign_in(&choice, AccessMode::ReadOnly, None, None, &CancellationToken::new()).await.unwrap_err();
        assert_eq!(failure_text(&failure, "Microsoft"), tr("OAuth_Error_SecretStore"));
    }

    #[test]
    fn an_identity_belongs_to_one_account_for_each_registration() {
        let mut account = imap_account();
        account.id = AccountId::new_random();
        account.authentication.kind = AuthenticationKind::OAuth2;
        account.authentication.oauth = Some(mailmonitor_core::accounts::OAuthAccountSettings {
            registration_id: "test-microsoft".into(),
            mode: Default::default(),
            provider_account_id: Some("subject-1".into()),
        });
        let accounts = [account];
        assert!(is_bound_to_other_account(&accounts, "TEST-MICROSOFT", "subject-1", None));
        assert!(!is_bound_to_other_account(&accounts, "test-microsoft", "subject-1", Some(accounts[0].id)));
        assert!(!is_bound_to_other_account(&accounts, "test-microsoft", "subject-2", None));
        assert!(!is_bound_to_other_account(&accounts, "other", "subject-1", None));
    }
}
