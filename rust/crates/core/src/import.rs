//! One-way, read-only import from PopMan and Thunderbird (ADR 0012): contracts, plan and notices. Passwords and tokens
//! are never read or imported; plaintext connections are always upgraded to TLS.
use crate::{
    accounts::{AccountId, AccountSettings, MailProtocol},
    configuration::GeneralSettings,
    rules::MailRule,
};
use async_trait::async_trait;
use chrono::{DateTime, NaiveTime, Utc};
use std::{
    collections::{HashMap, HashSet},
    fmt,
    path::PathBuf,
};
use tokio_util::sync::CancellationToken;
use uuid::Uuid;

#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub enum ImportSourceKind {
    PopMan = 0,
    Thunderbird = 1,
}
impl fmt::Display for ImportSourceKind {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        fmt::Debug::fmt(self, f)
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub enum ImportLocationKind {
    /// Portable mode; the data folder is `Data` next to the file.
    PopManIniFile = 0,
    /// Only `PopMan.ini` and `Data` inside the folder are used.
    PopManProgramFolder = 1,
    /// `HKCU\Software\PopMan` with the `%APPDATA%\PopMan` data folder.
    PopManRegistry = 2,
    /// Rules and sender lists without account settings.
    PopManDataFolder = 3,
    /// Only `prefs.js` of the profile folder is read.
    ThunderbirdProfile = 4,
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, PartialOrd, Ord, Hash)]
pub enum ImportNoticeSeverity {
    #[default]
    Info = 0,
    /// Behaviour differs from the source application or the user must act.
    Warning = 1,
    /// The item cannot be imported as it is.
    Error = 2,
}

macro_rules! notice_codes {
    ($($name:ident),* $(,)?) => {
        /// Stable notice codes; the UI maps each to the string resource `Import_Notice_<code>`.
        #[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
        pub enum ImportNoticeCode { $($name),* }
        impl ImportNoticeCode {
            pub const ALL: &'static [Self] = &[$(Self::$name),*];
            pub fn as_str(self) -> &'static str {
                match self { $(Self::$name => stringify!($name)),* }
            }
        }
    };
}
notice_codes!(
    // Source-level
    SourceEncodingUtf8,
    SourceEncodingUtf8Detected,
    SourceEncodingCodePage,
    SourceLineEndingsNotCrlf,
    SourceEmptyIniUseRegistry,
    SourceAppMayBeRunning,
    SourceUnknownSection,
    SourceUnknownKey,
    SourceValueNameCaseMismatch,
    SourceValueIgnoredByPopMan,
    SourcePossiblyDoubleEscaped,
    SourceUnsupportedValueType,
    SourceLimitExceeded,
    SourceFileMissing,
    SourceFileTooLarge,
    SourceFileUnreadable,
    SourceBinaryContent,
    SourceParseErrors,
    SourcePasswordsNotImported,
    SourceNoAccounts,
    SourceRulesFileNameRejected,
    // Accounts
    AccountPasswordRequired,
    AccountPasswordWasSaved,
    AccountSignInRequired,
    AccountSecurityUpgraded,
    AccountImplicitTlsAvailable,
    AccountApopNotSupported,
    AccountPluginProtocol,
    AccountProtocolCaseMismatch,
    AccountProtocolUnsupported,
    AccountMissingRequiredKey,
    AccountNumberingGap,
    AccountHostInvalid,
    AccountHostIpLiteral,
    AccountPortInvalid,
    AccountUserNameMissing,
    AccountMicrosoftOAuth,
    AccountGoogleGmailApi,
    AccountOAuthRegistrationUnavailable,
    AccountOAuthProviderUnsupported,
    AccountAuthMethodUnsupported,
    AccountRetrievalPolicyNotMapped,
    AccountTimeoutNotMapped,
    AccountMessageLimitNotMapped,
    AccountUidlSettingIgnored,
    AccountFolderFromParameters,
    AccountParameterNotImported,
    AccountExpungeNotImported,
    AccountDuplicateExisting,
    AccountDuplicateInSource,
    AccountPreviouslyImported,
    AccountSameAddressExists,
    AccountDisplayNameExists,
    AccountAllFoldersCheckNotMapped,
    AccountAutoCheckDisabled,
    AccountIsDefault,
    AccountServerTypeUnsupported,
    AccountLocalFoldersSkipped,
    AccountDeferredToOtherAccount,
    AccountPollIntervalClamped,
    AccountDisabledInSource,
    AccountValidationFailed,
    // Rules and sender lists
    RuleSyntaxError,
    RuleUndefinedReference,
    RuleFileWouldBeRejectedByPopMan,
    RuleAreaApproximated,
    RuleAreaUnsupported,
    RuleRequiresBody,
    RuleWordMatchApproximated,
    RuleRegexVerify,
    RuleRegexInvalid,
    RuleConcatenationUnsupported,
    RuleDeleteWasImmediate,
    RuleSimulationMode,
    RuleMarkReadChangesServer,
    RulePrependSubjectAsCategory,
    RuleActionUnsupported,
    RuleSoundFileNotImported,
    RuleColorInvalid,
    RuleAccountUnmatched,
    RuleDisabledUnsupported,
    RuleNoSupportedActions,
    RuleDuplicate,
    RuleTooLarge,
    RuleBlackListWasDelete,
    RuleWhiteListPartial,
    RuleListEntryInvalid,
    // Global settings
    SettingNotSupported,
    SettingObsolete,
    SettingStartupPasswordPresent,
    SettingValueOutOfRange,
    SettingLanguageUnsupported,
    SettingSoundFileNotImported,
    SettingNotifyPolicyDiffers,
    SettingAutoCheckDisabled,
    SettingLayoutNotImported,
    SettingDeleteAlwaysSafe,
    // Apply
    ApplyLedgerNotWritten,
    ApplyRuleScopeUnresolved,
);

/// A remark about a source or item. `argument` is a non-secret token (key, protocol or folder name), never a password-like
/// value or a full e-mail address.
#[derive(Clone, Debug, PartialEq, Eq, Hash)]
pub struct ImportNotice {
    pub code: ImportNoticeCode,
    pub severity: ImportNoticeSeverity,
    pub argument: Option<String>,
    /// 1-based line in the source file.
    pub line: Option<usize>,
}
impl ImportNotice {
    fn new(code: ImportNoticeCode, severity: ImportNoticeSeverity) -> Self {
        Self { code, severity, argument: None, line: None }
    }
    pub fn info(code: ImportNoticeCode) -> Self {
        Self::new(code, ImportNoticeSeverity::Info)
    }
    pub fn warning(code: ImportNoticeCode) -> Self {
        Self::new(code, ImportNoticeSeverity::Warning)
    }
    pub fn error(code: ImportNoticeCode) -> Self {
        Self::new(code, ImportNoticeSeverity::Error)
    }
    pub fn arg(self, argument: impl Into<String>) -> Self {
        Self { argument: Some(argument.into()), ..self }
    }
    pub fn maybe_arg(self, argument: Option<String>) -> Self {
        Self { argument, ..self }
    }
    pub fn at(self, line: usize) -> Self {
        Self { line: Some(line), ..self }
    }
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Hash)]
pub enum ImportItemStatus {
    #[default]
    Ready = 0,
    NeedsReview = 1,
    /// Matches an existing account or an earlier import; skipped by default.
    Duplicate = 2,
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Hash)]
pub enum ImportDuplicateAction {
    /// Rules referring to the account are bound to the existing account.
    #[default]
    Skip = 0,
    AddAsNew = 1,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub enum ImportItemOutcome {
    Imported = 0,
    NotSelected = 1,
    SkippedDuplicate = 2,
    /// Rejected by validation; see the notices.
    Invalid = 3,
}

/// Where an import is read from. Plain data: nothing is read until [`ImportService::read`].
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct ImportSourceLocation {
    pub source: ImportSourceKind,
    pub kind: ImportLocationKind,
    /// `None` for the registry.
    pub path: Option<PathBuf>,
    /// Data folder in registry mode.
    pub data_folder: Option<PathBuf>,
    /// The Thunderbird profile name.
    pub label: Option<String>,
    pub is_default: bool,
    pub notices: Vec<ImportNotice>,
}
impl ImportSourceLocation {
    pub fn new(source: ImportSourceKind, kind: ImportLocationKind, path: Option<PathBuf>) -> Self {
        Self { source, kind, path, data_folder: None, label: None, is_default: false, notices: vec![] }
    }
    pub fn pop_man_ini_file(path: impl Into<PathBuf>) -> Self {
        Self::new(ImportSourceKind::PopMan, ImportLocationKind::PopManIniFile, Some(path.into()))
    }
    pub fn pop_man_program_folder(path: impl Into<PathBuf>) -> Self {
        Self::new(ImportSourceKind::PopMan, ImportLocationKind::PopManProgramFolder, Some(path.into()))
    }
    pub fn thunderbird_profile(path: impl Into<PathBuf>) -> Self {
        Self::new(ImportSourceKind::Thunderbird, ImportLocationKind::ThunderbirdProfile, Some(path.into()))
    }
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct ImportDiscoveryResult {
    pub candidates: Vec<ImportSourceLocation>,
    pub notices: Vec<ImportNotice>,
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct ImportReadOptions {
    /// Code page of PopMan's ANSI files instead of the detected one; one of [`SUPPORTED_LEGACY_CODE_PAGES`].
    pub code_page_override: Option<u32>,
}
pub const SUPPORTED_LEGACY_CODE_PAGES: [u32; 10] = [1250, 1251, 1252, 1253, 1254, 1257, 932, 936, 949, 950];

/// A proposed account without credentials: the password reference and the provider account ID are always `None`.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct ImportedAccountDraft {
    /// Stable key inside the source, e.g. "Acc3" or "server2".
    pub item_id: String,
    /// With a fresh ID that rules of the same plan refer to.
    pub settings: AccountSettings,
    /// Second choice with the same ID, e.g. implicit TLS when STARTTLS is proposed.
    pub alternative: Option<AccountSettings>,
    pub source_name: String,
    pub status: ImportItemStatus,
    pub requires_password: bool,
    pub requires_sign_in: bool,
    /// `None` when unknown. The password itself is never read.
    pub source_had_saved_password: Option<bool>,
    /// A plaintext source connection was changed to require TLS.
    pub security_upgraded: bool,
    pub duplicate_of: Option<AccountId>,
    pub duplicate_of_item_id: Option<String>,
    pub notices: Vec<ImportNotice>,
}
impl ImportedAccountDraft {
    pub fn is_selected_by_default(&self) -> bool {
        self.status != ImportItemStatus::Duplicate
    }
}

/// A proposed rule, always in simulation mode without destructive authorization.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct ImportedRuleDraft {
    /// Stable key inside the source, e.g. "rule@12", "blacklist" or "whitelist".
    pub item_id: String,
    pub rule: MailRule,
    /// Source text for traceability, bounded in length.
    pub original_text: Option<String>,
    pub line: Option<usize>,
    /// SHA-256 of the normalized source content; recognizes the rule in a later import.
    pub content_hash: Option<String>,
    pub status: ImportItemStatus,
    pub duplicate_of: Option<Uuid>,
    pub notices: Vec<ImportNotice>,
}
impl ImportedRuleDraft {
    pub fn is_selected_by_default(&self) -> bool {
        self.status != ImportItemStatus::Duplicate
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub enum ImportItemCategory {
    Account,
    Rule,
    ListEntry,
}

/// Something found in the source that is not imported.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct ImportUnsupportedItem {
    pub category: ImportItemCategory,
    /// Non-secret name; may be empty.
    pub name: String,
    pub reason: ImportNotice,
}

/// Proposed changes; `None` keeps the current value.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct ImportedGeneralSettings {
    pub notifications_enabled: Option<bool>,
    pub hide_notification_details: Option<bool>,
    pub do_not_disturb_from: Option<NaiveTime>,
    pub do_not_disturb_until: Option<NaiveTime>,
    pub minimize_to_tray: Option<bool>,
    pub close_to_tray: Option<bool>,
    /// UI culture ("en", "cs").
    pub language: Option<String>,
    pub notices: Vec<ImportNotice>,
}
impl ImportedGeneralSettings {
    pub fn has_changes(&self) -> bool {
        self.notifications_enabled.is_some()
            || self.hide_notification_details.is_some()
            || self.do_not_disturb_from.is_some()
            || self.minimize_to_tray.is_some()
            || self.close_to_tray.is_some()
            || self.language.is_some()
    }
    pub fn apply_to(&self, current: &GeneralSettings) -> GeneralSettings {
        let mut result = current.clone();
        result.notifications_enabled = self.notifications_enabled.unwrap_or(current.notifications_enabled);
        result.hide_notification_details = self.hide_notification_details.unwrap_or(current.hide_notification_details);
        result.minimize_to_tray = self.minimize_to_tray.unwrap_or(current.minimize_to_tray);
        result.close_to_tray = self.close_to_tray.unwrap_or(current.close_to_tray);
        if self.language.is_some() {
            result.language = self.language.clone();
        }
        // The do-not-disturb window is only meaningful as a pair.
        if self.do_not_disturb_from.is_some() && self.do_not_disturb_until.is_some() {
            result.do_not_disturb_from = self.do_not_disturb_from;
            result.do_not_disturb_until = self.do_not_disturb_until;
        }
        result
    }
}

/// SHA-256 of one source file, or of the canonical registry snapshot.
#[derive(Clone, Debug, PartialEq, Eq, Hash, PartialOrd, Ord)]
pub struct ImportSourceFingerprint {
    pub logical_name: String,
    pub sha256_hex: String,
    pub length: u64,
}

/// Everything a source proposes, with duplicates detected. Contains no secrets, but names and addresses: never log it.
#[derive(Clone, Debug)]
pub struct ImportPlan {
    pub plan_id: Uuid,
    pub location: ImportSourceLocation,
    pub created_utc: DateTime<Utc>,
    pub options: ImportReadOptions,
    /// Encoding of the main settings file, e.g. "windows-1252".
    pub encoding_name: Option<String>,
    /// Apply is refused when the source no longer matches.
    pub fingerprints: Vec<ImportSourceFingerprint>,
    pub accounts: Vec<ImportedAccountDraft>,
    pub rules: Vec<ImportedRuleDraft>,
    pub general_settings: Option<ImportedGeneralSettings>,
    pub unsupported: Vec<ImportUnsupportedItem>,
    pub notices: Vec<ImportNotice>,
}

/// What the user confirmed in the preview; the strings are item IDs.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct ImportSelection {
    pub account_item_ids: HashSet<String>,
    pub use_alternative_for: HashSet<String>,
    pub rule_item_ids: HashSet<String>,
    pub apply_general_settings: bool,
    /// Items not listed are skipped.
    pub duplicate_actions: HashMap<String, ImportDuplicateAction>,
}
impl ImportSelection {
    /// Every item selected by default, plus the general settings when present.
    pub fn defaults(plan: &ImportPlan) -> Self {
        Self {
            account_item_ids: plan.accounts.iter().filter(|a| a.is_selected_by_default()).map(|a| a.item_id.clone()).collect(),
            rule_item_ids: plan.rules.iter().filter(|r| r.is_selected_by_default()).map(|r| r.item_id.clone()).collect(),
            apply_general_settings: plan.general_settings.as_ref().is_some_and(|g| g.has_changes()),
            ..Default::default()
        }
    }
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct ImportItemResult {
    pub item_id: String,
    pub outcome: ImportItemOutcome,
    pub notices: Vec<ImportNotice>,
    /// The new account, or the existing duplicate when skipped.
    pub account_id: Option<AccountId>,
    pub rule_id: Option<Uuid>,
}

#[derive(Clone, Debug)]
pub struct ImportResult {
    pub plan_id: Uuid,
    pub accounts: Vec<ImportItemResult>,
    pub rules: Vec<ImportItemResult>,
    pub general_settings_applied: bool,
    pub notices: Vec<ImportNotice>,
}
impl ImportResult {
    pub fn imported_account_count(&self) -> usize {
        self.accounts.iter().filter(|a| a.outcome == ImportItemOutcome::Imported).count()
    }
    pub fn imported_rule_count(&self) -> usize {
        self.rules.iter().filter(|r| r.outcome == ImportItemOutcome::Imported).count()
    }
}

/// The messages never contain file contents or secrets.
#[derive(Clone, Debug, PartialEq, Eq, thiserror::Error)]
pub enum ImportError {
    #[error("{message}")]
    Source { code: ImportNoticeCode, message: &'static str },
    #[error("The import source changed after the preview was created; read it again.")]
    SourceChanged,
    /// An account or rule is invalid; nothing was saved.
    #[error("Imported items are invalid: {}", .0.join("; "))]
    Validation(Vec<String>),
    /// The configuration could not be read or saved.
    #[error("{0}")]
    Configuration(String),
    #[error("The operation was cancelled.")]
    Cancelled,
}
impl ImportError {
    pub fn source(code: ImportNoticeCode, message: &'static str) -> Self {
        Self::Source { code, message }
    }
}

/// Mapped content of one source before duplicate detection.
#[derive(Clone, Debug, Default)]
pub struct ImportSourceReadResult {
    pub encoding_name: Option<String>,
    pub fingerprints: Vec<ImportSourceFingerprint>,
    pub accounts: Vec<ImportedAccountDraft>,
    pub rules: Vec<ImportedRuleDraft>,
    pub general_settings: Option<ImportedGeneralSettings>,
    pub unsupported: Vec<ImportUnsupportedItem>,
    pub notices: Vec<ImportNotice>,
}

/// Reader for one source application; never modifies the source.
#[async_trait]
pub trait ImportSource: Send + Sync {
    fn kind(&self) -> ImportSourceKind;
    async fn discover(&self, cancel: &CancellationToken) -> Result<ImportDiscoveryResult, ImportError>;
    async fn read(
        &self,
        location: &ImportSourceLocation,
        options: &ImportReadOptions,
        cancel: &CancellationToken,
    ) -> Result<ImportSourceReadResult, ImportError>;
}

#[async_trait]
pub trait ImportService: Send + Sync {
    /// Looks only in the documented per-user locations. Unreadable locations are reported as notices.
    async fn discover(&self, cancel: &CancellationToken) -> Result<ImportDiscoveryResult, ImportError>;
    /// Maps a source into a preview plan with duplicate detection. Writes nothing.
    async fn read(
        &self,
        location: &ImportSourceLocation,
        options: &ImportReadOptions,
        cancel: &CancellationToken,
    ) -> Result<ImportPlan, ImportError>;
    /// Reads the source again, refuses a changed source and commits the selected items in one configuration write.
    /// Applying the same plan again adds nothing.
    async fn apply(
        &self,
        plan: &ImportPlan,
        selection: &ImportSelection,
        cancel: &CancellationToken,
    ) -> Result<ImportResult, ImportError>;
}

#[derive(Clone, Debug, PartialEq)]
pub struct ImportTargetState {
    pub accounts: Vec<AccountSettings>,
    pub rules: Vec<MailRule>,
    pub general: GeneralSettings,
}

/// Everything an apply writes, in one save. The target assigns the sort orders after the existing items.
#[derive(Clone, Debug, Default)]
pub struct ImportCommit {
    pub accounts_to_add: Vec<AccountSettings>,
    pub rules_to_add: Vec<MailRule>,
    pub general_settings: Option<ImportedGeneralSettings>,
}

#[async_trait]
pub trait ImportTarget: Send + Sync {
    async fn load(&self) -> Result<ImportTargetState, ImportError>;
    /// English problems without secrets; empty when valid.
    fn validate_account(&self, account: &AccountSettings) -> Vec<String>;
    /// Validates and saves atomically; returns the accounts and rules as saved.
    async fn commit(&self, commit: ImportCommit) -> Result<ImportTargetState, ImportError>;
}

/// Identity of an account for duplicate detection. The keys contain user names: never log or persist them.
pub mod identity {
    use super::*;

    /// Protocol family, normalized host and login name; `None` when the account lacks the data.
    pub fn key(account: &AccountSettings) -> Option<String> {
        let (user, email) = (account.user_name.as_deref(), account.email_address.as_deref());
        let (family, login, host) = match account.protocol {
            MailProtocol::Imap => ("imap", first_non_blank(user, email)?, host(account)?),
            MailProtocol::Pop3 => ("pop3", first_non_blank(user, email)?, host(account)?),
            MailProtocol::MicrosoftGraph => ("graph", first_non_blank(email, user)?, String::new()),
            MailProtocol::GmailApi => ("gmailapi", first_non_blank(email, user)?, String::new()),
            MailProtocol::Mock => return None,
        };
        Some(format!("{family}|{host}|{}", login.trim().to_lowercase()))
    }

    /// Lower-case e-mail address for the "same address, different protocol" hint.
    pub fn address_key(account: &AccountSettings) -> Option<String> {
        let user = account.user_name.as_deref().filter(|u| u.contains('@'));
        first_non_blank(account.email_address.as_deref(), user).map(|a| a.trim().to_lowercase())
    }

    fn host(account: &AccountSettings) -> Option<String> {
        let host = &account.server.as_ref()?.host;
        (!host.trim().is_empty()).then(|| host.trim().trim_end_matches('.').to_lowercase())
    }
    fn first_non_blank<'a>(first: Option<&'a str>, second: Option<&'a str>) -> Option<&'a str> {
        [first, second].into_iter().flatten().find(|v| !v.trim().is_empty())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::accounts::{ServerEndpoint, TransportSecurity};

    #[test]
    fn identity_key_normalizes_host_and_login() {
        let endpoint = |host: &str, port, security| Some(ServerEndpoint { host: host.into(), port, security });
        let mut a = AccountSettings::new(AccountId::new_random(), "x", MailProtocol::Imap);
        a.user_name = Some(" User@Example.com ".into());
        a.server = endpoint("IMAP.Example.com.", 993, TransportSecurity::ImplicitTls);
        let mut b = a.clone();
        b.user_name = Some("user@example.com".into());
        b.server = endpoint("imap.example.com", 143, TransportSecurity::StartTlsRequired);

        assert!(identity::key(&a).is_some());
        assert_eq!(identity::key(&a), identity::key(&b));
        assert_ne!(identity::key(&a), identity::key(&AccountSettings { protocol: MailProtocol::Pop3, ..b }));
        a.server = None;
        assert_eq!(identity::key(&a), None);
        a.protocol = MailProtocol::GmailApi;
        a.email_address = Some("X@gmail.com".into());
        assert_eq!(identity::key(&a).as_deref(), Some("gmailapi||x@gmail.com"));
    }
}
