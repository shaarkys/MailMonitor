//! Platform service contracts.
use crate::{accounts::AccountId, messages::MessageKey};
use chrono::{DateTime, Utc};

#[derive(Clone, Debug)]
pub struct NotificationContent {
    pub title: String,
    pub body: String,
    pub sound_name: Option<String>,
    pub contains_sensitive_content: bool,
    pub new_mail: Option<NewMailDetails>,
}

/// New messages of one account and one cycle. With hidden details `messages` is empty.
#[derive(Clone, Debug)]
pub struct NewMailDetails {
    pub account_id: AccountId,
    pub account_name: String,
    pub account_color: Option<String>,
    pub message_count: usize,
    /// Newest first, at most [`MAX_LISTED_MESSAGES`].
    pub messages: Vec<NewMailMessage>,
    pub details_hidden: bool,
}
pub const MAX_LISTED_MESSAGES: usize = 20;

/// Sender and subject are untrusted: cleaned, single line, plain text only.
#[derive(Clone, Debug)]
pub struct NewMailMessage {
    pub key: MessageKey,
    pub sender: String,
    pub subject: String,
    pub received_utc: Option<DateTime<Utc>>,
}

pub trait NotificationService: Send + Sync {
    fn is_supported(&self) -> bool;
    fn show(&self, content: NotificationContent) -> Result<(), String>;
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub enum AutoStartState {
    #[default]
    Off,
    On,
    /// Disabled by the user in Task Manager.
    DisabledBySystem,
    OtherExecutable,
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct AutoStartStatus {
    pub state: AutoStartState,
    pub starts_minimized: bool,
    pub registered_executable: Option<String>,
}

/// Per-user autostart. Reading always returns the real state of the operating system.
pub trait AutoStartService: Send + Sync {
    fn is_supported(&self) -> bool;
    fn status(&self) -> Result<AutoStartStatus, String>;
    fn set_enabled(&self, enabled: bool, start_minimized: bool) -> Result<AutoStartStatus, String>;
    fn repair(&self) -> Result<bool, String>;
}

/// Opens an already validated http/https address, an `.eml` file or the user's mail program.
pub trait ExternalLauncher: Send + Sync {
    fn open_url(&self, url: &url::Url) -> bool;
    fn open_file(&self, path: &std::path::Path) -> bool;
    /// Starts `program`, or the default mail program of the system. False when there is none or it did not start.
    fn open_mail_client(&self, _program: Option<&std::path::Path>) -> bool {
        false
    }
}
