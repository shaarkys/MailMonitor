//! Contracts of the rule export and import, and of the conversion of rules written for another application.
use super::MailRule;
use crate::{
    accounts::AccountSettings,
    import::{ImportNotice, ImportUnsupportedItem, ImportedRuleDraft},
};
use uuid::Uuid;

/// Largest accepted import file. Callers need not read more than one byte beyond it.
pub const MAX_IMPORT_BYTES: usize = 4 * 1024 * 1024;
/// Largest number of rules per import or export.
pub const MAX_RULES: usize = 2000;

#[derive(Clone, Copy, Debug, PartialEq, Eq, PartialOrd, Ord)]
pub enum RuleTransferNoticeSeverity {
    Info = 0,
    Warning = 1,
    Error = 2,
}

/// The UI localizes these codes.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub enum RuleTransferNoticeCode {
    /// Not a rule export of this application.
    InvalidFormat,
    /// Written by a newer export version.
    UnsupportedVersion,
    /// The file or the rule list exceeds the limits.
    TooLarge,
    /// A rule could not be read and was skipped.
    RuleUnreadable,
    /// A rule failed validation and was imported disabled. Argument: the problem.
    RuleInvalid,
    /// A rule was imported in simulation mode without destructive authorization.
    RuleSetToSimulation,
    /// The rule's id already existed and was replaced.
    RuleIdReplaced,
    /// Account scope entries that do not exist here were removed.
    AccountScopeRemoved,
    /// No scoped account exists here; the rule was disabled instead of silently applying to every account.
    RuleDisabledNoAccount,
}
impl RuleTransferNoticeCode {
    /// The name used by the text resources.
    pub fn as_str(self) -> &'static str {
        match self {
            Self::InvalidFormat => "InvalidFormat",
            Self::UnsupportedVersion => "UnsupportedVersion",
            Self::TooLarge => "TooLarge",
            Self::RuleUnreadable => "RuleUnreadable",
            Self::RuleInvalid => "RuleInvalid",
            Self::RuleSetToSimulation => "RuleSetToSimulation",
            Self::RuleIdReplaced => "RuleIdReplaced",
            Self::AccountScopeRemoved => "AccountScopeRemoved",
            Self::RuleDisabledNoAccount => "RuleDisabledNoAccount",
        }
    }
}

/// Never contains message content.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct RuleTransferNotice {
    pub severity: RuleTransferNoticeSeverity,
    pub code: RuleTransferNoticeCode,
    pub rule_name: Option<String>,
    pub argument: Option<String>,
}

/// Rules ready to be merged into the configuration.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct RuleImportResult {
    pub rules: Vec<MailRule>,
    pub notices: Vec<RuleTransferNotice>,
}
impl RuleImportResult {
    /// The file itself was refused.
    pub fn is_rejected(&self) -> bool {
        self.rules.is_empty()
            && self.notices.iter().any(|n| n.severity == RuleTransferNoticeSeverity::Error && n.rule_name.is_none())
    }
}

#[derive(Clone, Debug, thiserror::Error)]
#[error("{0}")]
pub struct RuleTransferError(pub String);

/// JSON export and import of rule lists in a versioned envelope. Imports are untrusted: limited in size, validated and made
/// safe (simulation mode, no destructive authorization, new ids on conflicts, unknown accounts removed). Nothing is saved.
/// Both work in memory; a large import takes noticeable CPU time, so call it on a blocking thread.
pub trait RuleTransferService: Send + Sync {
    fn export(&self, rules: &[MailRule]) -> Result<Vec<u8>, RuleTransferError>;
    /// `existing_ids`: ids already in the configuration. `accounts`: the accounts of this installation.
    fn import(&self, source: &[u8], existing_ids: &[Uuid], accounts: &[AccountSettings]) -> RuleImportResult;
}

/// Result of converting PopMan rule text.
#[derive(Clone, Debug)]
pub struct PopManRuleConversion {
    /// In simulation mode and never authorized for destructive actions.
    pub rules: Vec<ImportedRuleDraft>,
    pub unsupported: Vec<ImportUnsupportedItem>,
    /// About the text as a whole.
    pub notices: Vec<ImportNotice>,
}

pub trait RuleTextConverter: Send + Sync {
    /// Converts PopMan `Rules.txt` syntax with the parser, mapping and safety defaults of the PopMan import.
    /// `Account="..."` is matched against the display names of `accounts`.
    fn convert_popman_rules(&self, text: &str, accounts: &[AccountSettings]) -> PopManRuleConversion;
}
