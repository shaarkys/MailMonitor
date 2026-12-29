//! Account setup: address normalization, provider presets and the discovery contract (ADR 0015).
use crate::accounts::{AuthenticationKind, MailProtocol, ServerEndpoint};
use async_trait::async_trait;
use chrono::NaiveDate;
use std::{fmt, net::IpAddr, time::Duration};
use tokio_util::sync::CancellationToken;

/// A syntactically valid address with its domain in lower-case ASCII (punycode).
#[derive(Clone, Debug, PartialEq, Eq, Hash)]
pub struct NormalizedEmailAddress {
    pub local_part: String,
    pub domain: String,
}
impl NormalizedEmailAddress {
    pub fn address(&self) -> String {
        format!("{}@{}", self.local_part, self.domain)
    }
}

/// Conservative validation of e-mail addresses and DNS host names. Accepts the dot-atom form (UTF-8 local parts),
/// converts internationalized domains to ASCII and rejects IP literals, quoted local parts and control characters.
pub mod email {
    use super::*;

    pub const MAX_ADDRESS_LENGTH: usize = 254;
    pub const MAX_LOCAL_PART_LENGTH: usize = 64;
    pub const MAX_HOST_NAME_LENGTH: usize = 253;
    const MAX_LABEL_LENGTH: usize = 63;

    /// Lengths are UTF-16 code units, as in the .NET version.
    fn length(text: &str) -> usize {
        text.encode_utf16().count()
    }

    /// `None` for anything malformed.
    pub fn normalize(input: &str) -> Option<NormalizedEmailAddress> {
        let trimmed = input.trim();
        if length(trimmed) > MAX_ADDRESS_LENGTH {
            return None;
        }
        let (local, domain) = trimmed.rsplit_once('@')?;
        if !is_valid_local_part(local) {
            return None;
        }
        let domain = normalize_host_name(domain)?;
        (length(local) + 1 + domain.len() <= MAX_ADDRESS_LENGTH)
            .then(|| NormalizedEmailAddress { local_part: local.to_owned(), domain })
    }

    /// Lower-case ASCII form without a trailing dot. At least two LDH labels; no IP addresses, user info or port.
    pub fn normalize_host_name(input: &str) -> Option<String> {
        let trimmed = input.trim();
        let host = trimmed.strip_suffix('.').unwrap_or(trimmed);
        // Generous bound before the IDN conversion; the ASCII form is checked below.
        if host.is_empty() || length(host) > MAX_HOST_NAME_LENGTH * 4 {
            return None;
        }
        if host.chars().any(|c| c.is_whitespace() || c.is_control() || r"@/\:[]%?#".contains(c)) || host.parse::<IpAddr>().is_ok()
        {
            return None;
        }
        let url::Host::Domain(ascii) = url::Host::parse(host).ok()? else {
            return None;
        };
        let ascii = ascii.to_ascii_lowercase();
        let labels: Vec<&str> = ascii.split('.').collect();
        let valid_label = |label: &&str| {
            (1..=MAX_LABEL_LENGTH).contains(&label.len())
                && !label.starts_with('-')
                && !label.ends_with('-')
                && label.bytes().all(|b| b.is_ascii_lowercase() || b.is_ascii_digit() || b == b'-')
        };
        // A purely numeric top-level label is never a real TLD and indicates an IP-like value.
        let numeric_tld = labels.last().is_some_and(|l| l.bytes().all(|b| b.is_ascii_digit()));
        (ascii.len() <= MAX_HOST_NAME_LENGTH && labels.len() >= 2 && labels.iter().all(valid_label) && !numeric_tld)
            .then_some(ascii)
    }

    /// True when `host` equals `domain` or is a sub-domain of it (both ASCII).
    pub fn is_same_or_subdomain(host: &str, domain: &str) -> bool {
        let (host, domain) = (host.to_ascii_lowercase(), domain.to_ascii_lowercase());
        host.strip_suffix(domain.as_str()).is_some_and(|prefix| prefix.is_empty() || prefix.ends_with('.'))
    }

    fn is_valid_local_part(local: &str) -> bool {
        !local.is_empty()
            && length(local) <= MAX_LOCAL_PART_LENGTH
            && !local.starts_with('.')
            && !local.ends_with('.')
            && !local.contains("..")
            && !local.chars().any(|c| c.is_whitespace() || c.is_control() || "\"(),:;<>@[\\]".contains(c))
    }
}

macro_rules! note_keys {
    ($($name:ident),* $(,)?) => {
        /// Localized notes of a proposal. [`DiscoveryNote::key`] is the string resource key.
        #[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
        pub enum DiscoveryNote { $($name),* }
        impl DiscoveryNote {
            pub const ALL: &'static [Self] = &[$(Self::$name),*];
            pub fn key(self) -> &'static str {
                match self { $(Self::$name => concat!("Discovery_Note_", stringify!($name))),* }
            }
            pub fn from_key(key: &str) -> Option<Self> {
                Self::ALL.iter().copied().find(|n| n.key() == key)
            }
        }
    };
}
note_keys!(
    // Steps the user must do at the provider (docs/providers/presets.md section 1.1).
    OutlookEnableImapPop,
    Microsoft365TenantPolicy,
    GmailEnablePop,
    GmailAppPasswordRequires2Sv,
    GoogleWorkspaceAdminPolicy,
    YahooAppPassword,
    ICloudAppPassword,
    ICloudUserNameLocalPart,
    ICloudNoPop,
    GmxEnableImapPop,
    GmxAppPasswordIf2Fa,
    FastmailAppPassword,
    SeznamAppPasswordIf2Fa,
    SeznamPop3LoginDelay,
    // Added by the discovery service.
    OAuthNotConfigured,
    OAuthBroadScope,
    UnverifiedPreset,
    HostOutsideEmailDomain,
    StartTlsOnly,
    DomainAsserted,
    DetectedByMx,
    ThirdPartyDatabase,
    GuessRequiresConnectionTest,
);

/// Machine-readable reason of a [`DiscoveryStep`]; `Display` gives the stable code.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub enum DiscoveryStepDetail {
    DisabledByOptions,
    NotNeededVerifiedPreset,
    NotNeededEarlierSource,
    MxNoKnownProvider,
    HttpStatus(u16),
    NetworkError,
    DnsError,
    RedirectNotHttps,
    RedirectForeignHost,
    TooManyRedirects,
    NotXml,
    TooLarge,
    InvalidEncoding,
    InvalidXml,
    DtdProhibited,
    NoUsableServers,
    PlainSocketDropped,
    InvalidServerDropped,
    UnsupportedAuthenticationDropped,
    DiscoveredOAuthIgnored,
    OAuthNotInRegistry,
    /// A discovered server on an OAuth-only (Microsoft) host offered a password; the password was dropped.
    PasswordRefusedForOAuthOnlyHost,
    CandidateLimitReached,
}
impl fmt::Display for DiscoveryStepDetail {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(match self {
            Self::HttpStatus(status) => return write!(f, "http-status-{status}"),
            Self::DisabledByOptions => "disabled-by-options",
            Self::NotNeededVerifiedPreset => "not-needed-verified-preset",
            Self::NotNeededEarlierSource => "not-needed-earlier-source",
            Self::MxNoKnownProvider => "mx-no-known-provider",
            Self::NetworkError => "network-error",
            Self::DnsError => "dns-error",
            Self::RedirectNotHttps => "redirect-not-https",
            Self::RedirectForeignHost => "redirect-foreign-host",
            Self::TooManyRedirects => "too-many-redirects",
            Self::NotXml => "content-type-not-xml",
            Self::TooLarge => "response-too-large",
            Self::InvalidEncoding => "invalid-encoding",
            Self::InvalidXml => "invalid-xml",
            Self::DtdProhibited => "dtd-prohibited",
            Self::NoUsableServers => "no-usable-servers",
            Self::PlainSocketDropped => "plain-socket-dropped",
            Self::InvalidServerDropped => "invalid-server-dropped",
            Self::UnsupportedAuthenticationDropped => "unsupported-authentication-dropped",
            Self::DiscoveredOAuthIgnored => "discovered-oauth-ignored",
            Self::OAuthNotInRegistry => "oauth-not-in-registry",
            Self::PasswordRefusedForOAuthOnlyHost => "password-refused-oauth-only-host",
            Self::CandidateLimitReached => "candidate-limit-reached",
        })
    }
}

/// Provenance and trust level of a proposal.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub enum DiscoverySource {
    BuiltInPreset = 0,
    OAuthRegistry = 1,
    /// `https://autoconfig.<domain>/mail/config-v1.1.xml`.
    DomainAutoconfig = 2,
    /// `https://<domain>/.well-known/autoconfig/mail/config-v1.1.xml`.
    WellKnownAutoconfig = 3,
    /// DNS is unauthenticated; it selects only among presets.
    MxHeuristic = 4,
    /// Mozilla ISPDB, opt-in.
    Ispdb = 5,
    /// RFC 6186 SRV records. Reserved, not produced.
    SrvRecord = 6,
    /// Conventional host name. Never applied without a connection test.
    Guess = 7,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub enum DiscoveryStepOutcome {
    Found = 0,
    NotFound = 1,
    Failed = 2,
    TimedOut = 3,
    Skipped = 4,
    /// The source answered, but the data (or part of it) was rejected for security reasons.
    Rejected = 5,
}

/// One entry of the transparency log. Never contains the full address, credentials or response bodies.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct DiscoveryStep {
    pub source: DiscoverySource,
    /// A domain or a URL without its query string.
    pub target: String,
    pub outcome: DiscoveryStepOutcome,
    pub detail: Option<DiscoveryStepDetail>,
    pub candidate_count: usize,
}

/// One proposed configuration. Never applied without the user's confirmation.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct DiscoveredConfiguration {
    pub source: DiscoverySource,
    pub protocol: MailProtocol,
    /// `None` for API-based protocols.
    pub server: Option<ServerEndpoint>,
    /// In preference order. `OAuth2` appears only when the OAuth registry allows this host.
    pub supported_authentication: Vec<AuthenticationKind>,
    pub oauth_registration_id: Option<String>,
    /// Template with `%EMAILADDRESS%`, `%EMAILLOCALPART%` or `%EMAILDOMAIN%`.
    pub user_name_template: Option<String>,
    /// `None` when the template could not be resolved.
    pub user_name: Option<String>,
    pub preset_id: Option<String>,
    /// The provider rejects the normal password.
    pub requires_app_password: bool,
    pub help_url: Option<String>,
    pub notes: Vec<DiscoveryNote>,
    pub minimum_poll_interval: Option<Duration>,
    /// Only for data of a verified preset or registry entry.
    pub is_verified: bool,
    /// The UI must highlight it.
    pub is_host_outside_email_domain: bool,
    /// At most one candidate per result.
    pub recommended: bool,
}

#[derive(Clone, Debug)]
pub struct AccountDiscoveryResult {
    pub email_address: String,
    pub domain: String,
    /// Best first.
    pub candidates: Vec<DiscoveredConfiguration>,
    pub recognized_provider_id: Option<String>,
    pub oauth_registration_id: Option<String>,
    /// What was queried and with which outcome, in pipeline order.
    pub steps: Vec<DiscoveryStep>,
}

/// Privacy and network switches.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct AccountDiscoveryOptions {
    /// HTTPS autoconfig of the domain's own web server.
    pub allow_domain_autoconfig: bool,
    /// MX lookup through the resolver configured in the operating system.
    pub allow_mx_lookup: bool,
    /// Opt-in: sends the domain to a third party (Mozilla ISPDB).
    pub allow_ispdb_lookup: bool,
    /// Opt-in: adds the full address to the domain autoconfig requests; never sent to the ISPDB.
    pub send_email_address_to_autoconfig: bool,
    /// Overall time budget, at most [`AccountDiscoveryOptions::MAX_TIMEOUT`].
    pub timeout: Duration,
}
impl AccountDiscoveryOptions {
    pub const MAX_TIMEOUT: Duration = Duration::from_secs(120);
    pub const DEFAULT_TIMEOUT: Duration = Duration::from_secs(20);
}
impl Default for AccountDiscoveryOptions {
    fn default() -> Self {
        Self {
            allow_domain_autoconfig: true,
            allow_mx_lookup: true,
            allow_ispdb_lookup: false,
            send_email_address_to_autoconfig: false,
            timeout: Self::DEFAULT_TIMEOUT,
        }
    }
}

/// The messages never echo the address.
#[derive(Clone, Copy, Debug, PartialEq, Eq, thiserror::Error)]
pub enum DiscoveryError {
    #[error("The e-mail address is not valid.")]
    InvalidAddress,
    #[error("The discovery timeout must be positive and at most two minutes.")]
    InvalidTimeout,
    #[error("The operation was cancelled.")]
    Cancelled,
}

/// Proposes account settings for an address; nothing is applied, stored or connected to.
#[async_trait]
pub trait AccountDiscoveryService: Send + Sync {
    /// When the time budget elapses, returns what was found so far and marks unfinished steps as timed out.
    async fn discover(
        &self,
        email_address: &str,
        options: &AccountDiscoveryOptions,
        cancel: &CancellationToken,
    ) -> Result<AccountDiscoveryResult, DiscoveryError>;
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct PresetIncomingServer {
    pub protocol: MailProtocol,
    pub endpoint: ServerEndpoint,
    /// In preference order.
    pub authentication: Vec<AuthenticationKind>,
    pub user_name_template: String,
    pub is_default: bool,
    pub minimum_poll_interval: Option<Duration>,
}

/// Provider preset shipped with the application. Never carries OAuth endpoints, client IDs or scopes.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct ProviderPreset {
    pub id: String,
    pub display_name: String,
    /// Lower-case ASCII domains, matched exactly.
    pub domains: Vec<String>,
    /// An entry starting with "." matches sub-domains only; any other matches the host and its sub-domains.
    pub mx_suffixes: Vec<String>,
    /// In preference order.
    pub incoming_servers: Vec<PresetIncomingServer>,
    pub oauth_registration_id: Option<String>,
    pub requires_app_password: bool,
    pub help_url: Option<String>,
    pub notes: Vec<DiscoveryNote>,
    pub verified_on: NaiveDate,
    pub source_urls: Vec<String>,
    /// Unverified presets are never recommended.
    pub is_verified: bool,
}
impl ProviderPreset {
    pub fn matches_mx_host(&self, mx_host: &str) -> bool {
        let host = mx_host.trim_end_matches('.').to_ascii_lowercase();
        self.mx_suffixes.iter().any(|pattern| {
            if pattern.starts_with('.') {
                host.len() > pattern.len() && host.ends_with(pattern.as_str())
            } else {
                email::is_same_or_subdomain(&host, pattern)
            }
        })
    }
}

/// DNS suffixes of Microsoft-hosted mailboxes (docs/authentication/microsoft.md section 9.2). Basic authentication is
/// disabled for all of them, whatever the catalog contains.
const MICROSOFT_HOSTED_SUFFIXES: [&str; 3] = ["office365.com", "outlook.com", "hotmail.com"];
/// Exact name only: the docs name no other `office.com` mail host.
const MICROSOFT_HOSTED_EXACT_HOST: &str = "outlook.office.com";

pub trait ProviderPresetCatalog: Send + Sync {
    fn presets(&self) -> &[ProviderPreset];

    fn find(&self, preset_id: &str) -> Option<&ProviderPreset> {
        self.presets().iter().find(|p| p.id.eq_ignore_ascii_case(preset_id))
    }
    /// Exact match of the domain.
    fn find_by_domain(&self, domain: &str) -> Option<&ProviderPreset> {
        let domain = email::normalize_host_name(domain)?;
        self.presets().iter().find(|p| p.domains.contains(&domain))
    }
    /// First preset in catalog order whose MX suffixes match.
    fn find_by_mx_host(&self, mx_host: &str) -> Option<&ProviderPreset> {
        let host = email::normalize_host_name(mx_host)?;
        self.presets().iter().find(|p| p.matches_mx_host(&host))
    }

    /// True when a password must never be sent to `host`: a Microsoft-hosted mailbox, or a host of a verified preset
    /// whose servers all accept only OAuth 2.0. Look-alike names do not match.
    fn is_oauth_only_host(&self, host: &str) -> bool {
        fn normalize(host: &str) -> String {
            let trimmed = host.trim();
            trimmed.strip_suffix('.').unwrap_or(trimmed).to_ascii_lowercase()
        }
        let host = normalize(host);
        if host.is_empty() {
            return false;
        }
        if host == MICROSOFT_HOSTED_EXACT_HOST || MICROSOFT_HOSTED_SUFFIXES.iter().any(|s| email::is_same_or_subdomain(&host, s))
        {
            return true;
        }
        let servers: Vec<_> = self
            .presets()
            .iter()
            .filter(|p| p.is_verified)
            .flat_map(|p| &p.incoming_servers)
            .filter(|s| normalize(&s.endpoint.host) == host)
            .collect();
        !servers.is_empty()
            && servers
                .iter()
                .all(|s| !s.authentication.is_empty() && s.authentication.iter().all(|a| *a == AuthenticationKind::OAuth2))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::accounts::TransportSecurity;
    use AuthenticationKind::{AppPassword, OAuth2, Password};

    #[test]
    fn normalizes_valid_addresses() {
        for (input, local, domain) in [
            ("user@example.com", "user", "example.com"),
            ("  User.Name+tag@EXAMPLE.Com  ", "User.Name+tag", "example.com"),
            ("user@example.com.", "user", "example.com"),
            ("jan@bücher.example", "jan", "xn--bcher-kva.example"),
            ("jan@PŘÍKLAD.example", "jan", "xn--pklad-zsa96e.example"),
            ("jiří@example.org", "jiří", "example.org"),
        ] {
            let address = email::normalize(input).expect(input);
            assert_eq!((address.local_part.as_str(), address.domain.as_str()), (local, domain));
            assert_eq!(address.address(), format!("{local}@{domain}"));
        }
    }

    #[test]
    fn rejects_malformed_addresses() {
        for input in [
            "",
            "   ",
            "no-at-sign",
            "@example.com",
            "user@",
            "user@localhost",
            "user@[192.0.2.1]",
            "user@192.0.2.1",
            "user@10.0.0",
            "user@[::1]",
            "us er@example.com",
            "\"quoted\"@example.com",
            "a..b@example.com",
            ".a@example.com",
            "user@exa_mple.com",
            "user@-example.com",
            "user@example..com",
            "user@example.com:993",
            "user@example.com/path",
            "user\n@example.com",
            "a@b@example.com",
        ] {
            assert_eq!(email::normalize(input), None, "{input}");
        }
    }

    #[test]
    fn rejects_overlong_parts() {
        assert_eq!(email::normalize(&format!("{}@example.com", "a".repeat(65))), None);
        assert_eq!(email::normalize(&format!("a@{}.example", "b".repeat(64))), None);
        assert_eq!(email::normalize(&format!("a@{}", vec!["c".repeat(60); 5].join("."))), None);
    }

    #[test]
    fn validates_host_names() {
        for (host, valid) in [
            ("imap.example.com", true),
            ("IMAP.Example.COM.", true),
            ("192.0.2.10", false),
            ("2001:db8::1", false),
            ("user@imap.example.com", false),
            ("imap.example.com:993", false),
            ("example", false),
            ("%EMAILDOMAIN%", false),
        ] {
            assert_eq!(email::normalize_host_name(host).is_some(), valid, "{host}");
        }
    }

    struct Catalog(Vec<ProviderPreset>);
    impl ProviderPresetCatalog for Catalog {
        fn presets(&self) -> &[ProviderPreset] {
            &self.0
        }
    }
    fn catalog(verified: bool, host: &str, authentication: &[AuthenticationKind]) -> Catalog {
        Catalog(vec![ProviderPreset {
            id: "p".into(),
            display_name: "p".into(),
            domains: vec!["p.example".into()],
            mx_suffixes: vec![],
            incoming_servers: vec![PresetIncomingServer {
                protocol: MailProtocol::Imap,
                endpoint: ServerEndpoint { host: host.into(), port: 993, security: TransportSecurity::ImplicitTls },
                authentication: authentication.to_vec(),
                user_name_template: "%EMAILADDRESS%".into(),
                is_default: false,
                minimum_poll_interval: None,
            }],
            oauth_registration_id: None,
            requires_app_password: false,
            help_url: None,
            notes: vec![],
            verified_on: NaiveDate::from_ymd_opt(2026, 12, 1).unwrap(),
            source_urls: vec!["https://example.com/help".into()],
            is_verified: verified,
        }])
    }

    #[test]
    fn microsoft_hosted_mailbox_hosts_are_oauth_only_even_without_presets() {
        for host in [
            "outlook.office365.com",
            "OUTLOOK.Office365.COM.",
            "  outlook.office365.com  ",
            "office365.com",
            "smtp.office365.com",
            "eur.outlook.office365.com",
            "imap-mail.outlook.com",
            "pop-mail.outlook.com",
            "imap.outlook.com",
            "outlook.com",
            "pop3.live.hotmail.com",
            "hotmail.com",
            "outlook.office.com",
            "Outlook.Office.com.",
        ] {
            assert!(Catalog(vec![]).is_oauth_only_host(host), "{host}");
        }
    }

    #[test]
    fn other_or_missing_hosts_are_not_oauth_only() {
        for host in [
            "office365.com.evil.example",
            "outlook.com.evil.example",
            "notoutlook.com",
            "myoffice365.com",
            "fakehotmail.com",
            "outlook-office365.com",
            "office.com",
            "mail.office.com",
            "imap.example.com",
            "imap.gmail.com",
            "exchange.contoso.com",
            "",
            "   ",
            ".",
        ] {
            assert!(!Catalog(vec![]).is_oauth_only_host(host), "{host}");
        }
    }

    #[test]
    fn verified_preset_hosts_with_only_oauth_servers_are_oauth_only() {
        let oauth = catalog(true, "mail.oauth.example", &[OAuth2]);
        assert!(oauth.is_oauth_only_host("mail.oauth.example"));
        assert!(oauth.is_oauth_only_host("MAIL.oauth.example."));
        assert!(!oauth.is_oauth_only_host("other.oauth.example"));
        assert!(!catalog(true, "mail.mixed.example", &[OAuth2, AppPassword]).is_oauth_only_host("mail.mixed.example"));
        assert!(!catalog(false, "mail.unverified.example", &[OAuth2]).is_oauth_only_host("mail.unverified.example"));
    }

    #[test]
    fn microsoft_host_stays_oauth_only_even_if_a_preset_claims_passwords_there() {
        assert!(catalog(true, "outlook.office365.com", &[Password]).is_oauth_only_host("outlook.office365.com"));
    }
}
