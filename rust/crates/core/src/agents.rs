//! Handing selected new messages over to agents outside of the application (ADR 0023): settings, consents and the queue
//! contract. Everything is off until the user allows it.
use crate::{
    accounts::{AccountId, AccountSettings, AuthenticationKind},
    authentication::{OAuthClientKind, OAuthProviderRegistry},
    configuration::AppConfiguration,
    messages::MessageKey,
    rules::{MailRule, RuleExecutionMode, fingerprint},
    secrets::SecretReference,
    storage::StorageResult,
};
use async_trait::async_trait;
use chrono::{DateTime, TimeDelta, Utc};
use serde::{Deserialize, Serialize};
use std::fmt;
use std::path::Path;
use tokio_util::sync::CancellationToken;
use uuid::Uuid;

/// What every consent covers. Passing more data needs another value, which ends every earlier consent. The text and the
/// attachments are part of the consent for a rule only when it passes them.
const CONSENT_SCOPE: &str = "sender+subject+received/1";

/// A message that arrived longer ago is not handed over.
pub const MAX_MESSAGE_AGE: TimeDelta = TimeDelta::days(7);
/// A message that could not be handed over, or that the notified agent did not read, is given up after this time.
pub const CASE_LIFETIME: TimeDelta = TimeDelta::hours(24);
/// How long an agent can read a message again and fetch its attachments after it read it first.
pub const READ_AGAIN_FOR: TimeDelta = TimeDelta::minutes(30);
/// Larger messages are not fetched for their text and attachments.
pub const MAX_MESSAGE_BYTES: usize = 25 * 1024 * 1024;
/// Longest text of a message, or of an attachment that is a text (UTF-16 units).
pub const MAX_TEXT_CHARS: usize = 100_000;
/// A larger attachment is only listed. Encoded it stays below the limit of the tunnel of OpenAI, 10 MiB for one answer.
pub const MAX_ATTACHMENT_BYTES: usize = 5 * 1024 * 1024;
pub const MAX_ATTACHMENTS: usize = 50;
/// How often the message of one case is fetched from the mail server.
pub const MAX_FETCHES_PER_CASE: u32 = 30;
pub const MAX_PER_TARGET_AND_HOUR: usize = 30;
pub const MAX_WAITING: usize = 200;

#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct AgentSettings {
    /// Main switch; see [`AgentSettings::set_enabled`].
    pub enabled: bool,
    /// New each time the switch is turned on.
    pub enabled_id: Uuid,
    pub targets: Vec<AgentTarget>,
    pub allowed_accounts: Vec<AccountConsent>,
    pub allowed_rules: Vec<RuleConsent>,
    /// Where agents that fetch their messages reach the application; only while such a target is set up.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub connection: Option<AgentConnection>,
}

/// The local endpoint for agents. The port is open on this computer only, and every request needs the password.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AgentConnection {
    pub port: u16,
    pub password: SecretReference,
    /// What the agents watch, with their callback addresses and signing keys.
    pub subscriptions: SecretReference,
    /// Without it nothing outside of this computer reaches the endpoint.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub tunnel: Option<AgentTunnel>,
}

/// The tunnel program of OpenAI, which the application runs while it hands messages over.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AgentTunnel {
    /// Full path of the program the user chose.
    pub program: String,
    /// [`ProgramRunner::fingerprint`] when it was chosen; a changed program is not started.
    pub fingerprint: String,
    pub tunnel_id: String,
    pub key: SecretReference,
}

/// Why a program was not started.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum ProgramError {
    Missing,
    /// It is not the program the user chose.
    Changed,
    Failed,
}

/// Runs a program the user chose. Never used for anything a rule or a message names.
pub trait ProgramRunner: Send + Sync {
    /// Identifies the content of the program and of the programs next to it that it starts. Reads whole files.
    fn fingerprint(&self, program: &Path) -> Result<String, ProgramError>;
    /// Starts the program without a window. It gets only the given variables and a few of the system.
    fn start(
        &self,
        program: &Path,
        fingerprint: &str,
        arguments: &[String],
        variables: &[(&str, &str)],
    ) -> Result<Box<dyn RunningProgram>, ProgramError>;
}

/// The program and everything it started end when this is dropped, also when the application crashes.
pub trait RunningProgram: Send {
    fn is_running(&mut self) -> bool;
}

/// `kind` is a text, so that a kind of a later version does not make the whole settings file unreadable.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AgentTarget {
    pub id: Uuid,
    pub name: String,
    pub kind: String,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AccountConsent {
    pub account_id: AccountId,
    pub fingerprint: String,
    /// New each time the consent is given.
    #[serde(default)]
    pub id: Uuid,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RuleConsent {
    pub rule_id: Uuid,
    pub fingerprint: String,
    /// New each time the consent is given.
    #[serde(default)]
    pub id: Uuid,
}

/// The choice in a rule. It allows nothing by itself.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RuleHandoff {
    pub target_id: Uuid,
    /// Also the text of the message. Needs its own consent, as everything here: a change ends the consent of the rule.
    #[serde(default, skip_serializing_if = "is_false")]
    pub include_text: bool,
    /// Also the attachments of the message.
    #[serde(default, skip_serializing_if = "is_false")]
    pub include_attachments: bool,
}
impl RuleHandoff {
    /// Sender, subject and time only.
    pub fn new(target_id: Uuid) -> Self {
        Self { target_id, include_text: false, include_attachments: false }
    }
}
fn is_false(value: &bool) -> bool {
    !value
}

impl AgentSettings {
    pub fn is_default(&self) -> bool {
        *self == Self::default()
    }
    pub fn target(&self, id: Uuid) -> Option<&AgentTarget> {
        self.targets.iter().find(|t| t.id == id)
    }
    pub fn set_enabled(&mut self, enabled: bool) {
        if self.enabled != enabled {
            (self.enabled, self.enabled_id) = (enabled, if enabled { Uuid::new_v4() } else { Uuid::nil() });
        }
    }
    /// Turns the handover off and removes every consent; `false` when there was nothing to remove.
    pub fn withdraw_all(&mut self) -> bool {
        let given = self.enabled || !self.allowed_accounts.is_empty() || !self.allowed_rules.is_empty();
        self.set_enabled(false);
        self.allowed_accounts.clear();
        self.allowed_rules.clear();
        given
    }
    fn account_consent(&self, account: &AccountSettings) -> Option<&AccountConsent> {
        let fingerprint = account_fingerprint(account);
        self.allowed_accounts.iter().find(|c| c.account_id == account.id && c.fingerprint == fingerprint)
    }
    pub fn allows_account(&self, account: &AccountSettings) -> bool {
        self.account_consent(account).is_some()
    }
    /// Allowing what is allowed already keeps the consent.
    pub fn allow_account(&mut self, account: &AccountSettings, allowed: bool) {
        if allowed && self.allows_account(account) {
            return;
        }
        self.allowed_accounts.retain(|c| c.account_id != account.id);
        if allowed {
            let fingerprint = account_fingerprint(account);
            self.allowed_accounts.push(AccountConsent { account_id: account.id, fingerprint, id: Uuid::new_v4() });
        }
    }
    fn rule_consent(&self, rule: &MailRule) -> Option<&RuleConsent> {
        let fingerprint = self.rule_fingerprint(rule)?;
        self.allowed_rules.iter().find(|c| c.rule_id == rule.id && c.fingerprint == fingerprint)
    }
    pub fn allows_rule(&self, rule: &MailRule) -> bool {
        self.rule_consent(rule).is_some()
    }
    /// A rule without a known target cannot be allowed. Allowing what is allowed already keeps the consent.
    pub fn allow_rule(&mut self, rule: &MailRule, allowed: bool) {
        if allowed && self.allows_rule(rule) {
            return;
        }
        self.allowed_rules.retain(|c| c.rule_id != rule.id);
        if let Some(fingerprint) = self.rule_fingerprint(rule).filter(|_| allowed) {
            self.allowed_rules.push(RuleConsent { rule_id: rule.id, fingerprint, id: Uuid::new_v4() });
        }
    }
    /// Identifies the consents a message is handed over with. It differs after any of them was withdrawn, given for a
    /// changed rule or account, or the main switch was turned off and on. `None` without a consent.
    pub fn consent(&self, account: &AccountSettings, rule: &MailRule) -> Option<String> {
        let (account, rule) = (self.account_consent(account)?, self.rule_consent(rule)?);
        let ids = [self.enabled_id, account.id, rule.id].map(|id| id.to_string());
        let [enabled, account_id, rule_id] = &ids;
        Some(fingerprint::hash_values(&["agent-consent", enabled, account_id, &account.fingerprint, rule_id, &rule.fingerprint]))
    }
    fn rule_fingerprint(&self, rule: &MailRule) -> Option<String> {
        let handoff = rule.agent_handoff.as_ref()?;
        let target = self.target(handoff.target_id)?;
        let (id, rule) = (target.id.to_string(), fingerprint::compute_rule(rule));
        let mut values = vec!["agent-rule", CONSENT_SCOPE, &rule, &id, &target.kind];
        values.extend(handoff.include_text.then_some("text/1"));
        values.extend(handoff.include_attachments.then_some("attachments/1"));
        Some(fingerprint::hash_values(&values))
    }
}

/// Everything that decides whose mail it is and where it comes from; names, colors and intervals do not matter.
fn account_fingerprint(account: &AccountSettings) -> String {
    let server = account.server.as_ref().map(|s| format!("{}:{}:{}", s.host.to_lowercase(), s.port, s.security as i32));
    let oauth = account.authentication.oauth.as_ref();
    fingerprint::hash_values(&[
        "agent-account",
        CONSENT_SCOPE,
        &account.id.to_string(),
        &(account.protocol as i32).to_string(),
        account.email_address.as_deref().unwrap_or_default(),
        account.login_name(),
        server.as_deref().unwrap_or_default(),
        &(account.authentication.kind as i32).to_string(),
        oauth.map_or("", |o| &o.registration_id),
        oauth.and_then(|o| o.provider_account_id.as_deref()).unwrap_or_default(),
    ])
}

/// Removes consents of rules and accounts that no longer exist or changed: they must not come back with a later edit or an
/// imported rule of the same id.
pub fn remove_outdated_consents(configuration: &mut AppConfiguration) {
    let mut agents = std::mem::take(&mut configuration.agents);
    let valid = agents.clone();
    agents.allowed_accounts.retain(|c| configuration.accounts.iter().any(|a| a.id == c.account_id && valid.allows_account(a)));
    agents.allowed_rules.retain(|c| configuration.rules.iter().any(|r| r.id == c.rule_id && valid.allows_rule(r)));
    configuration.agents = agents;
}

/// Accounts whose provider restricts passing data on are refused: with OAuth only a sign-in at Microsoft is accepted.
pub fn supports_account(account: &AccountSettings, registry: &dyn OAuthProviderRegistry) -> bool {
    let authentication = &account.authentication;
    if authentication.kind != AuthenticationKind::OAuth2 && authentication.oauth.is_none() {
        return true;
    }
    let registration = authentication.oauth.as_ref().and_then(|o| registry.find(&o.registration_id));
    registration.is_some_and(|r| r.client_kind == OAuthClientKind::Msal)
}

/// Why a message is not handed over. The codes are stored in the history.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum HandoffBlock {
    TurnedOff,
    RuleInactive,
    TargetMissing,
    TargetUnavailable,
    AccountUnsupported,
    AccountNotAllowed,
    RuleNotAllowed,
}
impl HandoffBlock {
    pub fn code(self) -> &'static str {
        match self {
            Self::TurnedOff => reasons::TURNED_OFF,
            Self::RuleInactive => reasons::RULE_INACTIVE,
            Self::TargetMissing => reasons::TARGET_MISSING,
            Self::TargetUnavailable => reasons::TARGET_UNAVAILABLE,
            Self::AccountUnsupported => reasons::ACCOUNT_UNSUPPORTED,
            Self::AccountNotAllowed => reasons::ACCOUNT_NOT_ALLOWED,
            Self::RuleNotAllowed => reasons::RULE_NOT_ALLOWED,
        }
    }
}

/// Stable reason codes; the UI localizes them.
pub mod reasons {
    pub const TURNED_OFF: &str = "TurnedOff";
    pub const RULE_INACTIVE: &str = "RuleInactive";
    pub const TARGET_MISSING: &str = "TargetMissing";
    pub const TARGET_UNAVAILABLE: &str = "TargetUnavailable";
    pub const ACCOUNT_UNSUPPORTED: &str = "AccountUnsupported";
    pub const ACCOUNT_NOT_ALLOWED: &str = "AccountNotAllowed";
    pub const RULE_NOT_ALLOWED: &str = "RuleNotAllowed";
    /// Allowed again after the message was queued, which does not cover the message.
    pub const CONSENT_CHANGED: &str = "ConsentChanged";
    pub const TOO_OLD: &str = "TooOld";
    pub const QUEUE_FULL: &str = "QueueFull";
    pub const EXPIRED: &str = "Expired";
    pub const REFUSED: &str = "Refused";
    pub const UNCONFIRMED: &str = "Unconfirmed";
    pub const RETRY: &str = "Retry";
    /// No agent watches the target at the moment.
    pub const NOT_WATCHED: &str = "NotWatched";
    /// The agent was notified but did not read the message in time.
    pub const NOT_READ: &str = "NotRead";
}

/// All conditions for handing a message of the account over with the rule; the target when they are met.
pub fn check<'a>(
    agents: &'a AgentSettings,
    account: &AccountSettings,
    rule: &MailRule,
    supports_account: impl Fn(&AccountSettings) -> bool,
    is_available: impl Fn(&str) -> bool,
) -> Result<&'a AgentTarget, HandoffBlock> {
    if !agents.enabled {
        return Err(HandoffBlock::TurnedOff);
    }
    let Some(handoff) = rule.agent_handoff.as_ref().filter(|_| rule.is_enabled && rule.mode == RuleExecutionMode::Active) else {
        return Err(HandoffBlock::RuleInactive);
    };
    let target = agents.target(handoff.target_id).ok_or(HandoffBlock::TargetMissing)?;
    if !is_available(&target.kind) {
        Err(HandoffBlock::TargetUnavailable)
    } else if !supports_account(account) {
        Err(HandoffBlock::AccountUnsupported)
    } else if !account.is_enabled || !agents.allows_account(account) {
        Err(HandoffBlock::AccountNotAllowed)
    } else if !agents.allows_rule(rule) {
        Err(HandoffBlock::RuleNotAllowed)
    } else {
        Ok(target)
    }
}

/// The data that leaves the application. Untrusted text written by the sender of the message.
#[derive(Clone, PartialEq, Eq)]
pub struct HandoffContent {
    pub sender_name: String,
    pub sender_address: String,
    pub subject: String,
    pub received_utc: Option<DateTime<Utc>>,
}
/// Never shows the content.
impl fmt::Debug for HandoffContent {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str("HandoffContent([REDACTED])")
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
#[repr(i32)]
pub enum HandoffState {
    Waiting = 0,
    /// Stored before sending. Found after a restart, the result is unknown.
    Sending = 1,
    Delivered = 2,
    Failed = 3,
    Cancelled = 4,
    Unconfirmed = 5,
    /// The rule was in simulation.
    Simulated = 6,
    /// Not handed over; the reason says why.
    Skipped = 7,
    /// The agent knows that a message is there and has not read it yet.
    Notified = 8,
    /// Read by the agent; it can repeat that for [`READ_AGAIN_FOR`], then the case is [`Self::Delivered`].
    Read = 9,
}
impl HandoffState {
    pub fn from_i32(value: i32) -> Option<Self> {
        use HandoffState::*;
        [Waiting, Sending, Delivered, Failed, Cancelled, Unconfirmed, Simulated, Skipped, Notified, Read]
            .into_iter()
            .find(|s| *s as i32 == value)
    }
    /// The data of the message is still stored.
    pub fn is_open(self) -> bool {
        matches!(self, Self::Waiting | Self::Sending | Self::Notified | Self::Read)
    }
}

/// One message for one target. The id is random and tells nothing about the message.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct HandoffCase {
    pub id: Uuid,
    pub rule_id: Uuid,
    pub rule_name: String,
    pub account_id: AccountId,
    pub target_id: Uuid,
    pub target_name: String,
    pub created_utc: DateTime<Utc>,
    pub state: HandoffState,
    pub reason: Option<String>,
    pub attempts: i32,
    /// Counts from 1; higher after the user had the agent notified again.
    pub announcement: u32,
    pub next_attempt_utc: DateTime<Utc>,
    /// [`AgentSettings::consent`] when the message was queued; empty for a message that never waited.
    pub consent: String,
    /// Only while the case is open.
    pub content: Option<HandoffContent>,
}
impl HandoffCase {
    pub fn expires_utc(&self) -> DateTime<Utc> {
        self.created_utc + CASE_LIFETIME
    }
}

/// Where a queued message may be, with what is known now about the message there.
#[derive(Clone, PartialEq, Eq)]
pub struct MessagePlace {
    pub key: MessageKey,
    /// The content identity the case was queued with.
    pub queued_identity: Option<String>,
    pub message_id: Option<String>,
    pub sender_address: Option<String>,
    pub subject: String,
}

#[async_trait]
pub trait HandoffStore: Send + Sync {
    /// Stores a case once per rule and message; `false` when the message (or the same content under another key) is known.
    async fn add(&self, case: HandoffCase, message: MessageKey, content_identity: Option<MessageKey>) -> StorageResult<bool>;
    /// Stores a case that the user asked for, also when the rule handed the message over before. The earlier case stays in the
    /// history. `false` while that one is still open.
    async fn add_again(
        &self,
        case: HandoffCase,
        message: MessageKey,
        content_identity: Option<MessageKey>,
    ) -> StorageResult<bool>;
    /// Whether the account had the same message earlier under another key, for example before it was moved between
    /// folders. Messages that are gone from the server count too.
    async fn seen_before(&self, message: &MessageKey) -> StorageResult<bool>;
    /// Cases whose state [is open](HandoffState::is_open), oldest first.
    async fn open_cases(&self) -> StorageResult<Vec<HandoffCase>>;
    /// Writes state, reason and attempts when the stored state is still `expected`; `false` otherwise. The content of a
    /// case that is no longer open is deleted.
    async fn update(&self, case: HandoffCase, expected: HandoffState) -> StorageResult<bool>;
    /// Cases sent to the target since then, whatever the result.
    async fn sent_since(&self, target: Uuid, since: DateTime<Utc>) -> StorageResult<usize>;
    /// Where the message of an open case may be on the server, most likely first: the key it was queued with, then other keys
    /// of the same message, for example after a rule moved it to another folder.
    async fn message_places(&self, case: Uuid) -> StorageResult<Vec<MessagePlace>>;
    /// Newest first, without content.
    async fn history(&self, limit: usize) -> StorageResult<Vec<HandoffCase>>;
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum HandoffError {
    /// The target certainly did not receive the message.
    NotSent,
    /// The target refused it; repeating does not help.
    Refused,
    /// The target may have received it.
    Unconfirmed,
    /// Nobody watches the target, so nothing was sent.
    NotWatched,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Handover {
    /// The target has the message.
    Complete,
    /// The target only knows that there is a message and fetches it with [`HandoffReader`].
    Notified,
}

/// Text and attachments of a message. Untrusted, like everything else in it.
#[derive(Clone, Default, PartialEq, Eq)]
pub struct HandoffBody {
    /// `None` when the rule does not pass it.
    pub text: Option<String>,
    pub text_truncated: bool,
    /// `None` when the rule does not pass them.
    pub attachments: Option<Vec<HandoffAttachment>>,
    /// There are more than [`MAX_ATTACHMENTS`].
    pub attachments_truncated: bool,
}
/// Never shows the content.
impl fmt::Debug for HandoffBody {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str("HandoffBody([REDACTED])")
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum AttachmentAccess {
    Available,
    TooLarge,
    /// Programs, scripts and other types that can harm the computer that opens them.
    DangerousType,
}

/// Its number is the position in the list.
#[derive(Clone, PartialEq, Eq)]
pub struct HandoffAttachment {
    pub name: String,
    pub content_type: String,
    /// Approximate decoded size, when known.
    pub size: Option<u64>,
    pub access: AttachmentAccess,
}

/// Never shows the content.
impl fmt::Debug for HandoffAttachment {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str("HandoffAttachment([REDACTED])")
    }
}

#[derive(Clone, PartialEq, Eq)]
pub enum AttachmentData {
    Text {
        text: String,
        truncated: bool,
    },
    /// PNG, JPEG, GIF or WebP, recognized by the content.
    Image {
        media_type: &'static str,
        data: Vec<u8>,
    },
    Other(Vec<u8>),
}

#[derive(Clone, PartialEq, Eq)]
pub struct AttachmentFile {
    pub name: String,
    pub content_type: String,
    pub data: AttachmentData,
}
impl fmt::Debug for AttachmentFile {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str("AttachmentFile([REDACTED])")
    }
}

/// Reads untrusted raw messages within fixed limits; blocks for as long as that takes.
pub trait HandoffMessageParser: Send + Sync {
    /// `None` when the message cannot be read.
    fn body(&self, raw: &[u8], text: bool, attachments: bool) -> Option<HandoffBody>;
    /// The attachment with this position in the list; `None` when there is none or it is not available.
    fn attachment(&self, raw: &[u8], index: usize) -> Option<AttachmentFile>;
    /// The Message-ID as it is written there.
    fn message_id(&self, raw: &[u8]) -> Option<String>;
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub enum HandoffDetails {
    /// The rule passes neither text nor attachments.
    NotReleased,
    /// The message could not be fetched from the server or read.
    Unavailable,
    Released(HandoffBody),
}

/// A message as an agent fetches it.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct HandoffReport {
    pub target_id: Uuid,
    pub content: HandoffContent,
    pub details: HandoffDetails,
}

/// Lets an agent fetch a message it was notified of.
#[async_trait]
pub trait HandoffReader: Send + Sync {
    /// `None` when the case is unknown, closed, expired, no longer allowed or meant for another kind of target. The caller
    /// must not tell these apart to the agent.
    async fn read(&self, kind: &str, case: Uuid) -> Option<HandoffReport>;
    /// An attachment of a message that the agent has read shortly before; `None` as in [`Self::read`], also when the rule
    /// does not pass attachments or this one is not available.
    async fn read_attachment(&self, kind: &str, case: Uuid, index: usize) -> Option<AttachmentFile>;
}

/// Sends a message to one kind of target.
#[async_trait]
pub trait HandoffTargetAdapter: Send + Sync {
    fn kind(&self) -> &'static str;
    async fn deliver(
        &self,
        target: &AgentTarget,
        case: Uuid,
        announcement: u32,
        content: &HandoffContent,
        cancel: &CancellationToken,
    ) -> Result<Handover, HandoffError>;
    /// Called at the start and whenever the settings may have changed, before anything is sent.
    async fn configure(&self, _settings: &AgentSettings) {}
    /// The application ends.
    async fn stop(&self) {}
}

/// Words for one-time codes. In a line about an error they mean something else.
const CODE_WORDS: [&str; 8] = ["code", "codes", "kód", "kod", "kódy", "código", "codice", "код"];
const PASSWORD_WORDS: [&str; 14] = [
    "passcode",
    "password",
    "pin",
    "otp",
    "tan",
    "token",
    "heslo",
    "hasło",
    "passwort",
    "kennwort",
    "contraseña",
    "wachtwoord",
    "passe",
    "пароль",
];
const MASK: &str = "[…]";

fn is_value_separator(c: char) -> bool {
    matches!(c, ':' | '=' | '：')
}
fn is_one_of(word: &str, names: &[&str]) -> bool {
    let word = word.trim_matches(|c: char| !c.is_alphanumeric()).to_lowercase();
    // "Bestätigungscode", "overovací-kód"
    names.iter().any(|s| word == *s || (s.chars().count() > 3 && word.ends_with(s)))
        || word.split(['-', '_']).any(|part| names.contains(&part))
}

/// Masks one-time codes and passwords of a subject: next to a word like "code", every word with a digit, and what follows
/// "password:". This cannot find every secret.
pub fn mask_secrets(subject: &str) -> String {
    let is_separator = is_value_separator;
    let is_text = |word: &str| word.chars().any(char::is_alphanumeric);
    let is_secret_word = |word: &str| is_one_of(word, &CODE_WORDS) || is_one_of(word, &PASSWORD_WORDS);
    if !subject.split_whitespace().any(|w| w.split(is_separator).any(is_secret_word)) {
        return subject.to_owned();
    }
    let mut masked: Vec<String> = vec![];
    // The previous word was "password", or "password:" so that the value comes now.
    let (mut after_name, mut value_follows) = (false, false);
    for word in subject.split_whitespace() {
        if value_follows {
            masked.push(MASK.to_owned());
            // "password: pin: 1234"
            value_follows = !is_text(word) || word.ends_with(is_separator);
            continue;
        }
        if after_name && !is_text(word) {
            // "password : value", "password - value"
            value_follows = word.contains(is_separator) || word.contains(['-', '–', '—', '>']);
            masked.push(word.to_owned());
            continue;
        }
        // Where the value starts in "code:1234", "Re:code:1234" or, after "code", ":1234".
        let value = word.char_indices().filter(|(_, c)| is_separator(*c)).find_map(|(at, separator)| {
            let name = word[..at].rsplit(is_separator).next().unwrap_or_default();
            (is_secret_word(name) || (after_name && at == 0)).then_some(at + separator.len_utf8())
        });
        after_name = false;
        if let Some(start) = value {
            let (name, value) = word.split_at(start);
            value_follows = !is_text(value);
            masked.push(if value.is_empty() { word.to_owned() } else { format!("{name}{MASK}") });
        } else if word.chars().any(|c| c.is_ascii_digit()) {
            masked.push(MASK.to_owned());
        } else {
            after_name = is_secret_word(word);
            masked.push(word.to_owned());
        }
    }
    masked.join(" ")
}

/// Lines about errors keep their numbers: "exit code 1234" is not a secret.
const TECHNICAL_WORDS: [&str; 16] = [
    "error",
    "errors",
    "exit",
    "status",
    "return",
    "returned",
    "http",
    "exception",
    "fault",
    "faulting",
    "stop",
    "chyba",
    "chyby",
    "chybový",
    "fehler",
    "erreur",
];
/// Longest distance between a code that stands alone in its line and the line that speaks of it, without empty lines.
const CODE_DISTANCE: usize = 2;

/// Masks one-time codes, passwords and secret parts of links in the text of a message and keeps its layout. Like
/// [`mask_secrets`] it cannot find every secret.
pub fn mask_text(text: &str) -> String {
    let lines: Vec<&str> = text.split('\n').collect();
    let words = |line: &str, names: &[&str]| {
        line.split(|c: char| c.is_whitespace() || is_value_separator(c)).any(|word| is_one_of(word, names))
    };
    let technical = |line: &str| {
        line.to_lowercase()
            .split(|c: char| !c.is_alphanumeric())
            .any(|word| TECHNICAL_WORDS.contains(&word) || word.starts_with("0x"))
    };
    let filled: Vec<usize> = (0..lines.len()).filter(|&i| !lines[i].trim().is_empty()).collect();
    let speaks: Vec<bool> = filled
        .iter()
        .map(|&i| words(lines[i], &PASSWORD_WORDS) || (words(lines[i], &CODE_WORDS) && !technical(lines[i])))
        .collect();
    let mut masked: Vec<String> = lines.iter().map(|line| (*line).to_owned()).collect();
    for (position, &i) in filled.iter().enumerate() {
        let line = lines[i];
        let near = position.saturating_sub(CODE_DISTANCE)..(position + CODE_DISTANCE + 1).min(filled.len());
        masked[i] = if speaks[position] {
            mask_line(line, !technical(line))
        } else if speaks[near].contains(&true) && line.split_whitespace().all(is_code) {
            let indent = line.len() - line.trim_start().len();
            format!("{}{MASK}", &line[..indent])
        } else {
            map_words(line, mask_link)
        };
    }
    masked.join("\n")
}

/// Calls `change` for every word and keeps the white space between them.
fn map_words(line: &str, mut change: impl FnMut(&str) -> Option<String>) -> String {
    let mut out = String::with_capacity(line.len());
    let mut rest = line;
    while !rest.is_empty() {
        let start = rest.find(|c: char| !c.is_whitespace()).unwrap_or(rest.len());
        out.push_str(&rest[..start]);
        rest = &rest[start..];
        let end = rest.find(char::is_whitespace).unwrap_or(rest.len());
        let word = &rest[..end];
        match change(word) {
            Some(changed) => out.push_str(&changed),
            None => out.push_str(word),
        }
        rest = &rest[end..];
    }
    out
}

/// Something like "482913", "123" (of "123 456"), "G-482913" or "AB12-CD34": short, with digits, and neither a date nor an
/// amount.
fn is_code(word: &str) -> bool {
    let word = word.trim_matches(|c: char| !c.is_alphanumeric());
    let digits = word.chars().filter(char::is_ascii_digit).count();
    let plain = word.chars().all(|c| c.is_ascii_digit() || c.is_ascii_uppercase() || c == '-');
    let only_digits = digits == word.len();
    plain && word.len() <= 16 && if only_digits { digits >= 3 } else { digits >= 2 && word.len() >= 5 }
}

/// A line that speaks of a code or password: the value after its name, and with `codes` everything that looks like a code.
fn mask_line(line: &str, codes: bool) -> String {
    let is_name = |word: &str| is_one_of(word, &PASSWORD_WORDS) || (codes && is_one_of(word, &CODE_WORDS));
    let is_text = |word: &str| word.chars().any(char::is_alphanumeric);
    let (mut after_name, mut value_follows) = (false, false);
    map_words(line, |word| {
        if value_follows {
            value_follows = !is_text(word) || word.ends_with(is_value_separator);
            return Some(MASK.to_owned());
        }
        if after_name && !is_text(word) {
            value_follows = word.contains(is_value_separator) || word.contains(['-', '–', '—', '>']);
            return None;
        }
        let link = mask_link(word);
        let value = word.char_indices().filter(|(_, c)| is_value_separator(*c)).find_map(|(at, separator)| {
            let name = word[..at].rsplit(is_value_separator).next().unwrap_or_default();
            (is_name(name) || (after_name && at == 0)).then_some(at + separator.len_utf8())
        });
        after_name = false;
        if link.is_some() {
            return link;
        }
        if let Some(start) = value {
            let (name, value) = word.split_at(start);
            value_follows = !is_text(value);
            return (!value.is_empty()).then(|| format!("{name}{MASK}"));
        }
        if codes && is_code(word) {
            return Some(MASK.to_owned());
        }
        after_name = is_name(word);
        None
    })
}

/// Links that sign in or reset a password carry the secret in the query or in a long part of the path.
fn mask_link(word: &str) -> Option<String> {
    let lower = word.to_ascii_lowercase();
    let start = lower.find("https://").or_else(|| lower.find("http://"))?;
    let after_scheme = start + lower[start..].find("://")? + 3;
    let cut = word[after_scheme..].find(['?', '#']).map_or(word.len(), |at| after_scheme + at);
    let mut out = word[..after_scheme].to_owned();
    for (index, part) in word[after_scheme..cut].split('/').enumerate() {
        if index > 0 {
            out.push('/');
        }
        let secret = if index == 0 { part.contains('@') } else { is_long_token(part) };
        out.push_str(if secret { MASK } else { part });
    }
    if cut < word.len() {
        out.push_str(&word[cut..=cut]);
        out.push_str(MASK);
    }
    (out != word).then_some(out)
}

fn is_long_token(part: &str) -> bool {
    let of = |test: fn(&char) -> bool| part.chars().filter(test).count();
    part.len() >= 20 && of(char::is_ascii_digit) >= 3 && of(char::is_ascii_alphabetic) >= 3 && !part.contains('.')
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{
        accounts::{MailProtocol, OAuthAccountSettings, ServerEndpoint, TransportSecurity},
        authentication::OAuthProviderRegistration,
        rules::{RuleAction, RuleActionKind},
    };
    use std::sync::Arc;

    struct Registry;
    impl OAuthProviderRegistry for Registry {
        fn registrations(&self) -> Vec<Arc<OAuthProviderRegistration>> {
            vec![]
        }
        fn find(&self, id: &str) -> Option<Arc<OAuthProviderRegistration>> {
            let client_kind = match id {
                "ms" => OAuthClientKind::Msal,
                "google" => OAuthClientKind::NativeAppPkce,
                _ => return None,
            };
            Some(Arc::new(OAuthProviderRegistration {
                id: id.into(),
                display_name: id.into(),
                client_kind,
                client_id: None,
                client_secret: None,
                authority: None,
                tenant: None,
                account_types: Default::default(),
                authorization_endpoint: None,
                token_endpoint: None,
                revocation_endpoint: None,
                redirect_uris: vec![],
                resources: vec![],
                email_domains: vec![],
                is_built_in: true,
            }))
        }
        fn find_by_email_domain(&self, _: &str) -> Option<Arc<OAuthProviderRegistration>> {
            None
        }
    }

    fn allowed() -> AppConfiguration {
        let mut account = AccountSettings::new(AccountId::new_random(), "Work", MailProtocol::Imap);
        let security = TransportSecurity::ImplicitTls;
        account.server = Some(ServerEndpoint { host: "imap.example.com".into(), port: 993, security });
        let target = AgentTarget { id: Uuid::new_v4(), name: "Dot".into(), kind: "test".into() };
        let mut rule = MailRule::new(Uuid::new_v4(), "Reports");
        rule.mode = RuleExecutionMode::Active;
        rule.agent_handoff = Some(RuleHandoff::new(target.id));
        let mut configuration = AppConfiguration { accounts: vec![account], rules: vec![rule], ..Default::default() };
        configuration.agents.set_enabled(true);
        configuration.agents.targets.push(target);
        configuration.agents.allow_account(&configuration.accounts[0], true);
        configuration.agents.allow_rule(&configuration.rules[0], true);
        configuration
    }
    fn verdict(c: &AppConfiguration) -> Result<(), HandoffBlock> {
        check(&c.agents, &c.accounts[0], &c.rules[0], |a| supports_account(a, &Registry), |kind| kind == "test").map(|_| ())
    }
    fn after(change: impl FnOnce(&mut AppConfiguration)) -> Result<(), HandoffBlock> {
        let mut configuration = allowed();
        change(&mut configuration);
        verdict(&configuration)
    }

    #[test]
    fn everything_must_be_allowed() {
        assert_eq!(verdict(&allowed()), Ok(()));
        assert_eq!(after(|c| c.agents.enabled = false), Err(HandoffBlock::TurnedOff));
        assert_eq!(after(|c| c.rules[0].is_enabled = false), Err(HandoffBlock::RuleInactive));
        assert_eq!(after(|c| c.rules[0].agent_handoff = None), Err(HandoffBlock::RuleInactive));
        assert_eq!(after(|c| c.agents.targets.clear()), Err(HandoffBlock::TargetMissing));
        assert_eq!(after(|c| c.agents.targets[0].kind = "later".into()), Err(HandoffBlock::TargetUnavailable));
        assert_eq!(after(|c| c.agents.allowed_accounts.clear()), Err(HandoffBlock::AccountNotAllowed));
        assert_eq!(after(|c| c.accounts[0].is_enabled = false), Err(HandoffBlock::AccountNotAllowed));
        assert_eq!(after(|c| c.agents.allowed_rules.clear()), Err(HandoffBlock::RuleNotAllowed));
    }

    #[test]
    fn a_consent_ends_with_a_relevant_change_only() {
        let action = RuleAction { kind: RuleActionKind::Flag, argument: None };
        assert_eq!(after(|c| c.rules[0].actions.push(action)), Err(HandoffBlock::RuleNotAllowed));
        assert_eq!(after(|c| c.rules[0].account_scope.push(c.accounts[0].id)), Err(HandoffBlock::RuleNotAllowed));
        assert_eq!(after(|c| c.rules[0].id = Uuid::new_v4()), Err(HandoffBlock::RuleNotAllowed));
        let other_target = |c: &mut AppConfiguration| {
            c.agents.targets[0].id = Uuid::new_v4();
            c.rules[0].agent_handoff = Some(RuleHandoff::new(c.agents.targets[0].id));
        };
        assert_eq!(after(other_target), Err(HandoffBlock::RuleNotAllowed));
        assert_eq!(after(|c| c.accounts[0].user_name = Some("other".into())), Err(HandoffBlock::AccountNotAllowed));
        let change_port = |c: &mut AppConfiguration| c.accounts[0].server.as_mut().unwrap().port = 1993;
        assert_eq!(after(change_port), Err(HandoffBlock::AccountNotAllowed));
        let change_security =
            |c: &mut AppConfiguration| c.accounts[0].server.as_mut().unwrap().security = TransportSecurity::StartTlsRequired;
        assert_eq!(after(change_security), Err(HandoffBlock::AccountNotAllowed));
        let cosmetic = |c: &mut AppConfiguration| {
            c.rules[0].name = "Renamed".into();
            c.rules[0].order = 5;
            c.accounts[0].display_name = "Renamed".into();
            c.accounts[0].color = Some("#000000".into());
            c.agents.targets[0].name = "Renamed".into();
        };
        assert_eq!(after(cosmetic), Ok(()));
    }

    #[test]
    fn text_and_attachments_need_their_own_consent() {
        let set = |c: &mut AppConfiguration, text: bool, attachments: bool| {
            let handoff = c.rules[0].agent_handoff.as_mut().unwrap();
            (handoff.include_text, handoff.include_attachments) = (text, attachments);
        };
        let mut prints = vec![];
        for (text, attachments) in [(false, false), (true, false), (false, true), (true, true)] {
            if text || attachments {
                assert_eq!(after(|c| set(c, text, attachments)), Err(HandoffBlock::RuleNotAllowed));
            }
            let mut c = allowed();
            set(&mut c, text, attachments);
            c.agents.targets[0].id = Uuid::from_u128(1);
            c.rules[0].id = Uuid::from_u128(2);
            c.rules[0].agent_handoff.as_mut().unwrap().target_id = Uuid::from_u128(1);
            prints.push(c.agents.rule_fingerprint(&c.rules[0]).unwrap());
            c.agents.allow_rule(&c.rules[0], true);
            assert_eq!(verdict(&c), Ok(()));
            // Less than allowed is not covered either: the consent is for exactly this choice.
            set(&mut c, !text, attachments);
            assert_eq!(verdict(&c), Err(HandoffBlock::RuleNotAllowed));
        }
        prints.sort();
        prints.dedup();
        assert_eq!(prints.len(), 4);
    }

    #[test]
    fn a_consent_given_again_is_another_one() {
        let mut c = allowed();
        let consent = |c: &AppConfiguration| c.agents.consent(&c.accounts[0], &c.rules[0]);
        let first = consent(&c);
        assert!(first.is_some());
        // Saving without a change keeps it.
        c.agents.set_enabled(true);
        c.agents.allow_account(&c.accounts[0], true);
        c.agents.allow_rule(&c.rules[0], true);
        assert_eq!(consent(&c), first);
        let mut again = c.clone();
        again.agents.set_enabled(false);
        again.agents.set_enabled(true);
        assert_ne!(consent(&again), first);
        for allowed in [false, true] {
            c.agents.allow_rule(&c.rules[0], allowed);
            assert_ne!(consent(&c), first);
        }
        assert!(c.agents.withdraw_all());
        assert_eq!((consent(&c), verdict(&c)), (None, Err(HandoffBlock::TurnedOff)));
        assert!(!c.agents.withdraw_all());
        assert_eq!(c.agents.targets.len(), 1);
    }

    #[test]
    fn outdated_consents_do_not_come_back() {
        let mut configuration = allowed();
        remove_outdated_consents(&mut configuration);
        assert_eq!(verdict(&configuration), Ok(()));
        let rule = configuration.rules.remove(0);
        remove_outdated_consents(&mut configuration);
        configuration.rules.push(rule);
        assert_eq!(verdict(&configuration), Err(HandoffBlock::RuleNotAllowed));
        configuration.accounts[0].user_name = Some("other".into());
        remove_outdated_consents(&mut configuration);
        configuration.accounts[0].user_name = None;
        assert_eq!(verdict(&configuration), Err(HandoffBlock::AccountNotAllowed));
    }

    #[test]
    fn only_microsoft_is_accepted_among_the_oauth_accounts() {
        let with = |registration: &str| {
            let mut account = AccountSettings::new(AccountId::new_random(), "x", MailProtocol::Imap);
            account.authentication.kind = AuthenticationKind::OAuth2;
            account.authentication.oauth = Some(OAuthAccountSettings {
                registration_id: registration.into(),
                mode: Default::default(),
                provider_account_id: None,
            });
            supports_account(&account, &Registry)
        };
        assert!(with("ms"));
        assert!(!with("google"));
        assert!(!with("unknown"));
        let mut incomplete = AccountSettings::new(AccountId::new_random(), "x", MailProtocol::Imap);
        assert!(supports_account(&incomplete, &Registry));
        incomplete.authentication.kind = AuthenticationKind::OAuth2;
        assert!(!supports_account(&incomplete, &Registry));
    }

    #[test]
    fn codes_and_passwords_of_a_subject_are_masked() {
        for (subject, masked) in [
            ("Invoice 2026-118 is due", "Invoice 2026-118 is due"),
            ("Your code is 123 456", "Your code is […] […]"),
            ("G-482913 is your verification code", "[…] is your verification code"),
            ("Ověřovací kód: 4829", "Ověřovací kód: […]"),
            ("Password: hunter, thanks", "Password: […] thanks"),
            ("Dočasné heslo=tajné", "Dočasné heslo=[…]"),
            ("Ihr Bestätigungscode lautet AB12CD", "Ihr Bestätigungscode lautet […]"),
            ("PIN:12", "PIN:[…]"),
            ("Votre mot de passe : tournesol", "Votre mot de passe : […]"),
            ("Heslo :tajné dnes", "Heslo :[…] dnes"),
            ("Heslo – tajné", "Heslo – […]"),
            ("Re:Password:hunter", "Re:Password:[…]"),
            ("Heslo:: tajné", "Heslo:[…] […]"),
            ("Password: !!! hunter", "Password: […] […]"),
            ("Password: PIN: hunter", "Password: […] […]"),
            ("Re: Your password", "Re: Your password"),
            ("Shopping list 5", "Shopping list 5"),
        ] {
            assert_eq!(mask_secrets(subject), masked);
        }
    }

    #[test]
    fn secrets_in_a_text_are_masked_and_its_layout_stays() {
        for (text, masked) in [
            (
                "Hello,\n\nyour code is:\n\n  482913\n\nIt ends in 10 minutes.",
                "Hello,\n\nyour code is:\n\n  […]\n\nIt ends in 10 minutes.",
            ),
            ("123 456\nEnter this code.", "[…]\nEnter this code."),
            ("Your code is 482913.  Bye", "Your code is […]  Bye"),
            ("Kód pro přihlášení: G-482913", "Kód pro přihlášení: […]"),
            ("user:\tanna\npassword:\thunter\nserver: a", "user:\tanna\npassword:\t[…]\nserver: a"),
            ("DB_PASSWORD=hunter exit code 7", "DB_PASSWORD=[…] exit code 7"),
            ("Heslo : tajné", "Heslo : […]"),
            // Reports of crashes keep what matters.
            ("Exception code: 0xc0000005\nProcess ID: 4812", "Exception code: 0xc0000005\nProcess ID: 4812"),
            ("The process ended with exit code 134", "The process ended with exit code 134"),
            ("HTTP status code 5031\n1234", "HTTP status code 5031\n1234"),
            ("Invoice 482913 of 2026-12-30", "Invoice 482913 of 2026-12-30"),
            ("Code review on 30 December, module v2", "Code review on 30 December, module v2"),
            // Links
            ("Reset: https://example.com/reset?token=abc&x=1 now", "Reset: https://example.com/reset?[…] now"),
            ("<https://example.com/m/4f9a8b7c6d5e4f3a2b1c0d9e/open>", "<https://example.com/m/[…]/open>"),
            ("https://anna:hunter@example.com/a#b", "https://[…]/a#[…]"),
            ("see https://github.com/example/app/issues/12", "see https://github.com/example/app/issues/12"),
            ("", ""),
        ] {
            assert_eq!(mask_text(text), masked, "{text}");
        }
    }

    #[test]
    fn content_is_not_shown_in_debug_output() {
        let content = HandoffContent {
            sender_name: "A".into(),
            sender_address: "a@example.com".into(),
            subject: "secret".into(),
            received_utc: None,
        };
        assert_eq!(format!("{content:?}"), "HandoffContent([REDACTED])");
    }
}
