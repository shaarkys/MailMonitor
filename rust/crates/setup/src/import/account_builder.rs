//! Turns facts about an imported account into a draft: validated host and port, and OAuth with a fresh sign-in for
//! Microsoft and Google hosts. Everything else needs its password entered again.
use super::{
    limits,
    text::{as_email_address, clean, clean_name},
};
use mailmonitor_core::{
    account_setup::{ProviderPreset, ProviderPresetCatalog, email},
    accounts::{
        AccountId, AccountNotificationSettings, AccountSettings, AuthenticationKind, AuthenticationSettings,
        MINIMUM_POLL_INTERVAL, MailProtocol, OAuthAccountSettings, OAuthConfigurationMode, ServerEndpoint, TransportSecurity,
        palette,
    },
    authentication::OAuthProviderRegistry,
    import::*,
};
use std::{net::IpAddr, sync::Arc, time::Duration};

const MICROSOFT_REGISTRATION_ID: &str = "microsoft";
const GOOGLE_REGISTRATION_ID: &str = "google";
const MICROSOFT_HOST: &str = "outlook.office365.com";
const GMAIL_IMAP_HOST: &str = "imap.gmail.com";
const GMAIL_POP3_HOST: &str = "pop.gmail.com";
const MICROSOFT_HOST_SUFFIXES: [&str; 4] = ["office365.com", "outlook.com", "hotmail.com", "live.com"];
const GOOGLE_HOST_SUFFIXES: [&str; 2] = ["gmail.com", "googlemail.com"];
const OUTLOOK_CONSUMER_DOMAINS: [&str; 4] = ["outlook.com", "hotmail.com", "live.com", "msn.com"];
const MAX_POLL_INTERVAL: Duration = Duration::from_secs(24 * 3600);

/// Source-independent facts about one IMAP or POP3 account. The text is raw source data.
#[derive(Clone)]
pub struct ImportedServerAccount {
    pub item_id: String,
    pub source_name: String,
    pub protocol: MailProtocol,
    pub host: Option<String>,
    pub port: i64,
    pub security: TransportSecurity,
    /// The source used plaintext.
    pub security_upgraded: bool,
    pub user_name: Option<String>,
    pub email_address: Option<String>,
    pub is_enabled: bool,
    pub poll_interval: Duration,
    /// Dropped unless it is `#RRGGBB`.
    pub color: Option<String>,
    pub monitored_folders: Vec<String>,
    /// `None` = global default, empty = silent.
    pub sound_name: Option<String>,
    pub source_uses_oauth: bool,
    pub source_had_saved_password: Option<bool>,
    pub notices: Vec<ImportNotice>,
    pub needs_review: bool,
}

pub fn default_port(protocol: MailProtocol, security: TransportSecurity) -> i32 {
    match (protocol, security) {
        (MailProtocol::Imap, TransportSecurity::ImplicitTls) => 993,
        (MailProtocol::Imap, _) => 143,
        (_, TransportSecurity::ImplicitTls) => 995,
        _ => 110,
    }
}

/// Clamps to the supported range and reports a change.
pub fn clamp_poll_interval(interval: Duration, notices: &mut Vec<ImportNotice>) -> Duration {
    let clamped = interval.clamp(MINIMUM_POLL_INTERVAL, MAX_POLL_INTERVAL);
    if clamped != interval {
        let minutes = (clamped.as_secs() / 60).to_string();
        notices.push(ImportNotice::info(ImportNoticeCode::AccountPollIntervalClamped).arg(minutes));
    }
    clamped
}

#[derive(Clone)]
pub struct ImportAccountBuilder {
    presets: Option<Arc<dyn ProviderPresetCatalog>>,
    oauth_registry: Option<Arc<dyn OAuthProviderRegistry>>,
}

/// What the provider-specific steps work on.
struct Draft {
    source: ImportedServerAccount,
    settings: AccountSettings,
    alternative: Option<AccountSettings>,
    requires_password: bool,
    notices: Vec<ImportNotice>,
    needs_review: bool,
}
impl Draft {
    fn info(&mut self, code: ImportNoticeCode) {
        self.notices.push(ImportNotice::info(code));
    }
    fn warn(&mut self, code: ImportNoticeCode) {
        self.notices.push(ImportNotice::warning(code));
    }
    fn email_domain(&self) -> Option<&str> {
        self.settings.email_address.as_deref()?.rsplit_once('@').map(|(_, domain)| domain)
    }
}

impl ImportAccountBuilder {
    pub fn new(presets: Option<Arc<dyn ProviderPresetCatalog>>, oauth_registry: Option<Arc<dyn OAuthProviderRegistry>>) -> Self {
        Self { presets, oauth_registry }
    }

    pub(super) fn build(&self, source: ImportedServerAccount) -> Result<ImportedAccountDraft, ImportUnsupportedItem> {
        use ImportNoticeCode::*;
        let mut notices = source.notices.clone();
        let mut needs_review = source.needs_review;
        let display_name = clean_name(&source.source_name);
        let Some((host, is_ip)) = validate_host(source.host.as_deref()) else {
            return Err(ImportUnsupportedItem {
                category: ImportItemCategory::Account,
                name: display_name.unwrap_or(source.item_id),
                reason: ImportNotice::error(AccountHostInvalid),
            });
        };
        if is_ip {
            notices.push(ImportNotice::warning(AccountHostIpLiteral));
        }
        let user_name = source.user_name.as_deref().and_then(|u| clean(u, limits::MAX_FIELD_CHARS));
        let email_address = as_email_address(source.email_address.as_deref()).or_else(|| as_email_address(user_name.as_deref()));
        let port = match i32::try_from(source.port) {
            Ok(port @ 1..=65535) => port,
            _ => {
                notices.push(ImportNotice::warning(AccountPortInvalid).arg(source.port.to_string()));
                needs_review = true;
                default_port(source.protocol, source.security)
            }
        };
        if !source.is_enabled {
            notices.push(ImportNotice::info(AccountDisabledInSource));
        }
        let name = display_name.or_else(|| email_address.clone()).unwrap_or_else(|| host.clone());
        let settings = AccountSettings {
            email_address,
            user_name,
            server: Some(ServerEndpoint { host: host.clone(), port, security: source.security }),
            is_enabled: source.is_enabled,
            monitored_folders: source.monitored_folders.clone(),
            poll_interval: source.poll_interval,
            notifications: AccountNotificationSettings { sound_name: source.sound_name.clone(), ..Default::default() },
            // Without a source colour the target chooses one that other accounts do not use yet.
            color: palette::normalize(source.color.as_deref()),
            ..AccountSettings::new(AccountId::new_random(), name, source.protocol)
        };
        let draft = Draft { source, settings, alternative: None, requires_password: false, notices, needs_review };

        let is_in = |suffixes: &[&str]| suffixes.iter().any(|s| email::is_same_or_subdomain(&host, s));
        let draft = if is_in(&MICROSOFT_HOST_SUFFIXES) || self.presets.as_ref().is_some_and(|p| p.is_oauth_only_host(&host)) {
            self.microsoft(draft)
        } else if is_in(&GOOGLE_HOST_SUFFIXES) {
            self.google(draft)
        } else {
            self.generic(draft)
        };
        Ok(finish(draft))
    }

    fn generic(&self, mut draft: Draft) -> Draft {
        use ImportNoticeCode::*;
        let protocol = draft.settings.protocol;
        let Some(endpoint) = draft.settings.server.clone() else {
            return draft;
        };
        let preset = self.find_preset(&endpoint.host, protocol);
        // Providers that refuse the account password need an app password.
        let app_password = preset.is_some_and(|p| p.requires_app_password);
        draft.settings.authentication.kind =
            if app_password { AuthenticationKind::AppPassword } else { AuthenticationKind::Password };
        draft.settings.preset_id = preset.map(|p| p.id.clone());
        draft.requires_password = true;
        if draft.source.source_uses_oauth {
            draft.warn(AccountOAuthProviderUnsupported);
            draft.needs_review = true;
        }
        if draft.settings.user_name.is_none() {
            draft.warn(AccountUserNameMissing);
            draft.needs_review = true;
        }
        draft.warn(AccountPasswordRequired);
        if draft.source.security_upgraded {
            draft.warn(AccountSecurityUpgraded);
            if endpoint.security == TransportSecurity::StartTlsRequired {
                let port = default_port(protocol, TransportSecurity::ImplicitTls);
                let server = ServerEndpoint { port, security: TransportSecurity::ImplicitTls, ..endpoint };
                draft.alternative = Some(AccountSettings { server: Some(server), ..draft.settings.clone() });
                draft.notices.push(ImportNotice::info(AccountImplicitTlsAvailable).arg(port.to_string()));
            }
        }
        draft
    }

    /// Microsoft accepts only OAuth on IMAP and POP3, never a password.
    fn microsoft(&self, mut draft: Draft) -> Draft {
        use ImportNoticeCode::*;
        let is_consumer = draft.email_domain().is_some_and(|d| OUTLOOK_CONSUMER_DOMAINS.contains(&d));
        let preset_id = if is_consumer { "outlook-com" } else { "microsoft-365" };
        let settings = &mut draft.settings;
        settings.server = Some(self.endpoint(preset_id, settings.protocol, MICROSOFT_HOST));
        settings.preset_id = Some(preset_id.into());
        settings.user_name = settings.user_name.take().or_else(|| settings.email_address.clone());
        settings.authentication = oauth(MICROSOFT_REGISTRATION_ID);
        draft.info(AccountMicrosoftOAuth);
        self.finish_oauth(&mut draft, MICROSOFT_REGISTRATION_ID);
        draft
    }

    /// The Gmail API with a fresh consent (ADR 0007). The alternative, and the only choice without a known address, is
    /// the source protocol with an app password.
    fn google(&self, mut draft: Draft) -> Draft {
        use ImportNoticeCode::*;
        let is_consumer = draft.email_domain().is_some_and(|d| GOOGLE_HOST_SUFFIXES.contains(&d));
        let preset_id = if is_consumer { "gmail" } else { "google-workspace" };
        let protocol = draft.settings.protocol;
        let host = if protocol == MailProtocol::Imap { GMAIL_IMAP_HOST } else { GMAIL_POP3_HOST };
        draft.settings.preset_id = Some(preset_id.into());
        let app_password = AccountSettings {
            server: Some(self.endpoint(preset_id, protocol, host)),
            user_name: draft.settings.user_name.clone().or_else(|| draft.settings.email_address.clone()),
            authentication: AuthenticationSettings { kind: AuthenticationKind::AppPassword, ..Default::default() },
            ..draft.settings.clone()
        };
        if draft.settings.email_address.is_none() {
            draft.warn(AccountPasswordRequired);
            draft.settings = app_password;
            draft.requires_password = true;
            draft.needs_review = true;
            return draft;
        }
        draft.alternative = Some(app_password);
        draft.settings = AccountSettings {
            protocol: MailProtocol::GmailApi,
            server: None,
            user_name: None,
            monitored_folders: vec![],
            authentication: oauth(GOOGLE_REGISTRATION_ID),
            ..draft.settings
        };
        draft.info(AccountGoogleGmailApi);
        self.finish_oauth(&mut draft, GOOGLE_REGISTRATION_ID);
        draft
    }

    fn finish_oauth(&self, draft: &mut Draft, registration_id: &str) {
        draft.warn(ImportNoticeCode::AccountSignInRequired);
        if draft.source.security_upgraded {
            draft.warn(ImportNoticeCode::AccountSecurityUpgraded);
        }
        if self.oauth_registry.as_ref().is_some_and(|r| r.find(registration_id).is_none()) {
            let notice = ImportNotice::warning(ImportNoticeCode::AccountOAuthRegistrationUnavailable);
            draft.notices.push(notice.arg(registration_id));
            draft.needs_review = true;
        }
    }

    /// The endpoint of the preset, or implicit TLS on the fallback host.
    fn endpoint(&self, preset_id: &str, protocol: MailProtocol, fallback_host: &str) -> ServerEndpoint {
        let preset = self.presets.as_ref().and_then(|p| p.find(preset_id));
        let server = preset.and_then(|p| p.incoming_servers.iter().find(|s| s.protocol == protocol));
        server.map(|s| s.endpoint.clone()).unwrap_or_else(|| ServerEndpoint {
            host: fallback_host.into(),
            port: default_port(protocol, TransportSecurity::ImplicitTls),
            security: TransportSecurity::ImplicitTls,
        })
    }

    fn find_preset(&self, host: &str, protocol: MailProtocol) -> Option<&ProviderPreset> {
        let presets = self.presets.as_ref()?.presets();
        let serves = |p: &ProviderPreset| {
            p.incoming_servers.iter().any(|s| s.protocol == protocol && s.endpoint.host.eq_ignore_ascii_case(host))
        };
        presets.iter().find(|p| p.is_verified && serves(p))
    }
}

fn oauth(registration_id: &str) -> AuthenticationSettings {
    AuthenticationSettings {
        kind: AuthenticationKind::OAuth2,
        password_reference: None,
        oauth: Some(OAuthAccountSettings {
            registration_id: registration_id.into(),
            mode: OAuthConfigurationMode::Standard,
            provider_account_id: None,
        }),
    }
}

fn finish(mut draft: Draft) -> ImportedAccountDraft {
    if draft.source.source_had_saved_password == Some(true) {
        draft.info(ImportNoticeCode::AccountPasswordWasSaved);
    }
    ImportedAccountDraft {
        source_name: clean_name(&draft.source.source_name).unwrap_or_else(|| draft.source.item_id.clone()),
        item_id: draft.source.item_id,
        settings: draft.settings,
        alternative: draft.alternative,
        status: if draft.needs_review { ImportItemStatus::NeedsReview } else { ImportItemStatus::Ready },
        requires_password: draft.requires_password,
        requires_sign_in: !draft.requires_password,
        source_had_saved_password: draft.source.source_had_saved_password,
        security_upgraded: draft.source.security_upgraded,
        duplicate_of: None,
        duplicate_of_item_id: None,
        notices: draft.notices,
    }
}

/// The normalized host, and whether it is an IP address. Those are valid servers, but certificate validation then needs
/// the address in the certificate.
fn validate_host(raw: Option<&str>) -> Option<(String, bool)> {
    let host = raw?.trim();
    if host.is_empty() || host.chars().count() > limits::MAX_FIELD_CHARS {
        return None;
    }
    if let Some(name) = email::normalize_host_name(host) {
        return Some((name, false));
    }
    let literal = host.strip_prefix('[').and_then(|h| h.strip_suffix(']')).unwrap_or(host);
    literal.parse::<IpAddr>().ok().map(|address| (address.to_string(), true))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn source() -> ImportedServerAccount {
        ImportedServerAccount {
            item_id: "Acc1".into(),
            source_name: "Personal".into(),
            protocol: MailProtocol::Imap,
            host: Some("imap.example.com".into()),
            port: 993,
            security: TransportSecurity::ImplicitTls,
            security_upgraded: false,
            user_name: Some("user@example.com".into()),
            email_address: Some("user@example.com".into()),
            is_enabled: true,
            poll_interval: Duration::from_secs(600),
            color: None,
            monitored_folders: vec![],
            sound_name: None,
            source_uses_oauth: false,
            source_had_saved_password: None,
            notices: vec![],
            needs_review: false,
        }
    }

    #[test]
    fn the_source_colour_is_kept_only_when_it_is_rrggbb() {
        for (color, expected) in [
            (Some("#ff0000"), Some("#FF0000")),
            (Some("#00838F"), Some("#00838F")),
            (None, None),
            (Some(""), None),
            (Some("#F00"), None),
            (Some("rgb(255,0,0)"), None),
            (Some("#FF0000\u{202e}"), None),
        ] {
            for security_upgraded in [false, true] {
                let security = TransportSecurity::StartTlsRequired;
                let source = ImportedServerAccount { color: color.map(Into::into), security, security_upgraded, ..source() };
                let draft = ImportAccountBuilder::new(None, None).build(source).unwrap();
                assert_eq!(draft.settings.color.as_deref(), expected);
                assert_eq!(draft.alternative.is_some(), security_upgraded);
                assert!(draft.alternative.is_none_or(|a| a.color.as_deref() == expected));
            }
        }
    }

    #[test]
    fn ip_hosts_are_kept_with_a_warning_and_a_google_account_without_address_needs_an_app_password() {
        let builder = ImportAccountBuilder::new(None, None);
        for (host, expected) in [("192.0.2.7", "192.0.2.7"), ("[2001:db8::1]", "2001:db8::1")] {
            let draft = builder.build(ImportedServerAccount { host: Some(host.into()), ..source() }).unwrap();
            assert_eq!(draft.settings.server.unwrap().host, expected);
            assert!(draft.notices.iter().any(|n| n.code == ImportNoticeCode::AccountHostIpLiteral));
        }
        let host = Some(GMAIL_IMAP_HOST.into());
        let source = ImportedServerAccount { host, user_name: Some("login".into()), email_address: None, ..source() };
        let draft = builder.build(source).unwrap();
        assert_eq!(draft.settings.authentication.kind, AuthenticationKind::AppPassword);
        assert_eq!(draft.settings.protocol, MailProtocol::Imap);
        assert_eq!(draft.status, ImportItemStatus::NeedsReview);
        assert!(draft.requires_password && !draft.requires_sign_in);
    }
}
