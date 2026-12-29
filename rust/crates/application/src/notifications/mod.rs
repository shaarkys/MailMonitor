//! New-mail notifications: what is announced, and its text.
mod coordinator;
mod text;

pub use coordinator::{
    NotificationCoordinator, NotificationDependencies, is_do_not_disturb_active, is_handled_by_operation, system_local_time,
};
pub use text::{DefaultNotificationTextFormatter, clean_text, sender_name};

use mailmonitor_core::{accounts::AccountId, messages::MessageSummary};

/// New mail of one account and one cycle, newest first. Subjects and senders are untrusted server data.
#[derive(Clone, Debug)]
pub struct NewMailNotification {
    pub account_id: AccountId,
    pub account_display_name: String,
    pub messages: Vec<MessageSummary>,
    /// The text must not contain a sender or subject.
    pub hide_details: bool,
}

/// Localized title and body of a notification.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct NotificationText {
    pub title: String,
    pub body: String,
}

/// Produces notification text; the desktop registers a localized implementation.
pub trait NotificationTextFormatter: Send + Sync {
    /// The text for one notification.
    fn format(&self, notification: &NewMailNotification) -> NotificationText;
}
