//! Accounts: identity, persisted settings and runtime status.
use crate::secrets::SecretReference;
use chrono::{DateTime, Utc};
use serde::{Deserialize, Deserializer, Serialize, Serializer};
use std::{collections::HashMap, fmt, time::Duration};
use uuid::Uuid;

/// Stable, locally generated identity. Never derived from the e-mail address. Text form: 32 lower-case hex digits.
#[derive(Clone, Copy, PartialEq, Eq, Hash, PartialOrd, Ord, Default)]
pub struct AccountId(pub Uuid);

impl AccountId {
    pub fn new_random() -> Self {
        Self(Uuid::new_v4())
    }
    /// Only the "N" format (32 hex digits); the empty id is refused.
    pub fn parse(value: &str) -> Option<Self> {
        (value.len() == 32).then(|| Uuid::try_parse(value).ok()).flatten().filter(|u| !u.is_nil()).map(Self)
    }
    pub fn is_empty(&self) -> bool {
        self.0.is_nil()
    }
}
impl fmt::Display for AccountId {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "{}", self.0.simple())
    }
}
impl fmt::Debug for AccountId {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        fmt::Display::fmt(self, f)
    }
}
impl Serialize for AccountId {
    fn serialize<S: Serializer>(&self, s: S) -> Result<S::Ok, S::Error> {
        s.collect_str(self)
    }
}
impl<'de> Deserialize<'de> for AccountId {
    fn deserialize<D: Deserializer<'de>>(d: D) -> Result<Self, D::Error> {
        Self::parse(&String::deserialize(d)?).ok_or_else(|| serde::de::Error::custom("invalid account id"))
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash, Serialize, Deserialize)]
pub enum MailProtocol {
    Imap = 0,
    Pop3 = 1,
    MicrosoftGraph = 2,
    GmailApi = 3,
    /// Synthetic in-process provider for demos and tests.
    Mock = 100,
}

/// There is deliberately no plaintext value.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash, Serialize, Deserialize)]
pub enum TransportSecurity {
    ImplicitTls = 0,
    /// The connection fails if the upgrade is not offered.
    StartTlsRequired = 1,
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Hash, Serialize, Deserialize)]
pub enum AuthenticationKind {
    #[default]
    None = 0,
    Password = 1,
    AppPassword = 2,
    OAuth2 = 3,
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub enum OAuthConfigurationMode {
    #[default]
    Standard = 0,
    Advanced = 1,
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Hash, Serialize, Deserialize)]
pub enum AccessMode {
    /// Every write operation is rejected locally.
    #[default]
    ReadOnly = 0,
    Manage = 1,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ServerEndpoint {
    pub host: String,
    pub port: i32,
    pub security: TransportSecurity,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct OAuthAccountSettings {
    pub registration_id: String,
    #[serde(default)]
    pub mode: OAuthConfigurationMode,
    #[serde(default)]
    pub provider_account_id: Option<String>,
}

#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct AuthenticationSettings {
    pub kind: AuthenticationKind,
    pub password_reference: Option<SecretReference>,
    #[serde(rename = "oAuth")]
    pub oauth: Option<OAuthAccountSettings>,
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub enum FolderDisplayMode {
    #[default]
    FolderTree = 0,
    Flat = 1,
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub enum ReadStateFilter {
    #[default]
    All = 0,
    UnreadOnly = 1,
    ReadOnly = 2,
}

#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct AccountViewSettings {
    pub folder_display: FolderDisplayMode,
    pub read_filter: ReadStateFilter,
    pub flagged_only: bool,
    pub group_by_folder: bool,
}

#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct AllFoldersMonitoringOptions {
    pub include_trash: bool,
    pub include_junk: bool,
    pub include_drafts: bool,
    pub include_sent: bool,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct AccountNotificationSettings {
    pub enabled: bool,
    /// `None` = global default, empty = silent.
    pub sound_name: Option<String>,
}
impl Default for AccountNotificationSettings {
    fn default() -> Self {
        Self { enabled: true, sound_name: None }
    }
}

pub const MINIMUM_POLL_INTERVAL: Duration = Duration::from_secs(60);
fn default_poll() -> Duration {
    Duration::from_secs(300)
}
fn yes() -> bool {
    true
}

/// Persisted configuration of one account. Runtime status lives in the local database.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AccountSettings {
    pub id: AccountId,
    pub display_name: String,
    pub protocol: MailProtocol,
    #[serde(default)]
    pub preset_id: Option<String>,
    #[serde(default)]
    pub email_address: Option<String>,
    #[serde(default)]
    pub user_name: Option<String>,
    #[serde(default)]
    pub server: Option<ServerEndpoint>,
    #[serde(default)]
    pub authentication: AuthenticationSettings,
    #[serde(default)]
    pub access_mode: AccessMode,
    #[serde(default = "yes")]
    pub is_enabled: bool,
    /// Empty = the provider's inbox.
    #[serde(default)]
    pub monitored_folders: Vec<String>,
    #[serde(default)]
    pub monitor_all_folders: bool,
    #[serde(default)]
    pub all_folders: AllFoldersMonitoringOptions,
    #[serde(default)]
    pub excluded_folders: Vec<String>,
    #[serde(default)]
    pub view: AccountViewSettings,
    #[serde(default = "default_poll", with = "crate::serde_util::timespan")]
    pub poll_interval: Duration,
    #[serde(default)]
    pub notifications: AccountNotificationSettings,
    #[serde(default)]
    pub color: Option<String>,
    #[serde(default)]
    pub sort_order: i32,
    #[serde(default)]
    pub rule_ids: Vec<Uuid>,
}

impl AccountSettings {
    pub fn new(id: AccountId, display_name: impl Into<String>, protocol: MailProtocol) -> Self {
        Self {
            id,
            display_name: display_name.into(),
            protocol,
            preset_id: None,
            email_address: None,
            user_name: None,
            server: None,
            authentication: Default::default(),
            access_mode: AccessMode::ReadOnly,
            is_enabled: true,
            monitored_folders: vec![],
            monitor_all_folders: false,
            all_folders: Default::default(),
            excluded_folders: vec![],
            view: Default::default(),
            poll_interval: default_poll(),
            notifications: Default::default(),
            color: None,
            sort_order: 0,
            rule_ids: vec![],
        }
    }
    /// The name an IMAP/POP3 account signs in with: the user name, or the e-mail address when none is set.
    pub fn login_name(&self) -> &str {
        match self.user_name.as_deref() {
            Some(name) if !name.trim().is_empty() => name,
            _ => self.email_address.as_deref().unwrap_or(""),
        }
    }
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
#[repr(i32)]
pub enum AccountConnectionState {
    #[default]
    Unknown = 0,
    Idle = 1,
    Synchronizing = 2,
    Error = 3,
    Paused = 4,
    Disabled = 5,
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
#[repr(i32)]
pub enum AuthenticationStatus {
    #[default]
    Unknown = 0,
    Valid = 1,
    InteractionRequired = 2,
    BlockedByPolicy = 3,
    CredentialStoreUnavailable = 4,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct AccountRuntimeStatus {
    pub account_id: AccountId,
    pub state: AccountConnectionState,
    pub authentication: AuthenticationStatus,
    pub last_attempt_utc: Option<DateTime<Utc>>,
    pub last_success_utc: Option<DateTime<Utc>>,
    /// For a disabled account `None`, except after failures: then the earliest time of the next attempt.
    pub next_scheduled_utc: Option<DateTime<Utc>>,
    /// Sanitized category/message; never secrets.
    pub last_error: Option<String>,
    pub consecutive_failures: i32,
}
impl AccountRuntimeStatus {
    pub fn new(account_id: AccountId) -> Self {
        Self {
            account_id,
            state: Default::default(),
            authentication: Default::default(),
            last_attempt_utc: None,
            last_success_utc: None,
            next_scheduled_utc: None,
            last_error: None,
            consecutive_failures: 0,
        }
    }
}

/// Account colours and the deterministic choice of a default.
pub mod palette {
    use super::*;

    pub const COLORS: [&str; 10] =
        ["#2E7D32", "#1565C0", "#C62828", "#6A1B9A", "#EF6C00", "#00838F", "#AD1457", "#4E342E", "#455A64", "#9E9D24"];

    /// Upper-case `#RRGGBB`, or `None` for anything else.
    pub fn normalize(value: Option<&str>) -> Option<String> {
        let v = value?;
        (v.len() == 7 && v.starts_with('#') && v[1..].bytes().all(|b| b.is_ascii_hexdigit())).then(|| v.to_ascii_uppercase())
    }

    /// The least-used palette colour; palette order breaks ties.
    pub fn next_color<'a>(used: impl IntoIterator<Item = Option<&'a str>>) -> &'static str {
        let mut counts = [0usize; COLORS.len()];
        for color in used {
            if let Some(i) = normalize(color).and_then(|c| COLORS.iter().position(|p| *p == c)) {
                counts[i] += 1;
            }
        }
        let best = (0..COLORS.len()).min_by_key(|&i| (counts[i], i)).unwrap_or(0);
        COLORS[best]
    }

    /// Display colours in the given order: a valid stored colour, else a stable fallback.
    pub fn resolve(colors: &[Option<&str>]) -> Vec<String> {
        let mut used: Vec<String> = colors.iter().filter_map(|c| normalize(*c)).collect();
        colors
            .iter()
            .map(|c| {
                normalize(*c).unwrap_or_else(|| {
                    let next = next_color(used.iter().map(|u| Some(u.as_str()))).to_owned();
                    used.push(next.clone());
                    next
                })
            })
            .collect()
    }

    pub fn resolve_accounts(accounts: &[AccountSettings]) -> HashMap<AccountId, String> {
        let mut ordered: Vec<&AccountSettings> = accounts.iter().collect();
        ordered.sort_by_key(|a| (a.sort_order, a.id.to_string()));
        let colors = resolve(&ordered.iter().map(|a| a.color.as_deref()).collect::<Vec<_>>());
        let mut result = HashMap::new();
        for (account, color) in ordered.iter().zip(colors) {
            result.entry(account.id).or_insert(color);
        }
        result
    }

    #[cfg(test)]
    mod tests {
        use super::*;
        #[test]
        fn defaults_cycle_and_reject_invalid() {
            assert_eq!(normalize(Some("#a1b2c3")).as_deref(), Some("#A1B2C3"));
            for bad in [None, Some("red"), Some("#abc"), Some("#12345G"), Some("#1234567"), Some("#ééé")] {
                assert_eq!(normalize(bad), None);
            }
            assert_eq!(next_color([]), COLORS[0]);
            assert_eq!(next_color([Some("#2e7d32"), Some("bad"), None]), COLORS[1]);
            assert_eq!(next_color(COLORS.iter().map(|c| Some(*c))), COLORS[0]);
            assert_eq!(resolve(&[None, Some("#2E7D32"), None]), [COLORS[1], COLORS[0], COLORS[2]]);
        }
    }
}
