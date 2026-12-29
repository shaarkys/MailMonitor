use super::{NewMailNotification, NotificationText, NotificationTextFormatter};
use crate::internal::{utf16_len, utf16_prefix};
use mailmonitor_core::messages::MailAddress;

const MAX_LISTED_MESSAGES: usize = 3;
const UNKNOWN_SENDER: &str = "(unknown sender)";

/// English notification text that lists up to three messages.
pub struct DefaultNotificationTextFormatter;

impl NotificationTextFormatter for DefaultNotificationTextFormatter {
    fn format(&self, notification: &NewMailNotification) -> NotificationText {
        let count = notification.messages.len();
        let account = clean_text(&notification.account_display_name, 60);
        let title = if count == 1 { format!("New message – {account}") } else { format!("{count} new messages – {account}") };
        if notification.hide_details || count == 0 {
            let body = if count == 1 { "You have a new message." } else { "You have new messages." };
            return NotificationText { title, body: body.to_owned() };
        }

        let mut lines: Vec<String> = notification
            .messages
            .iter()
            .take(MAX_LISTED_MESSAGES)
            .map(|message| {
                let subject = clean_text(&message.subject, 100);
                let subject = if subject.is_empty() { "(no subject)" } else { &subject };
                format!("{}: {subject}", sender_name(message.from.as_ref(), 40))
            })
            .collect();
        if count > MAX_LISTED_MESSAGES {
            lines.push(format!("…and {} more", count - MAX_LISTED_MESSAGES));
        }
        NotificationText { title, body: lines.join("\n") }
    }
}

/// Makes untrusted header text safe for notifications: strips control and bidirectional override characters (used for
/// spoofing), collapses whitespace and truncates to `max_length` UTF-16 units.
pub fn clean_text(value: &str, max_length: usize) -> String {
    let mut cleaned = String::new();
    for c in value.chars() {
        if c.is_whitespace() {
            if !cleaned.is_empty() && !cleaned.ends_with(' ') {
                cleaned.push(' ');
            }
        } else if !c.is_control() && !is_bidi_control(c) {
            cleaned.push(c);
        }
    }
    let cleaned = cleaned.trim_end();
    if utf16_len(cleaned) > max_length { format!("{}…", utf16_prefix(cleaned, max_length)) } else { cleaned.to_owned() }
}

/// The cleaned display name, otherwise the address, otherwise a placeholder.
pub fn sender_name(from: Option<&MailAddress>, max_length: usize) -> String {
    let name = clean_sender(from, max_length);
    if name.is_empty() { UNKNOWN_SENDER.to_owned() } else { name }
}

/// Like [`sender_name`], but empty when unknown.
pub(super) fn clean_sender(from: Option<&MailAddress>, max_length: usize) -> String {
    let Some(from) = from else { return String::new() };
    let name = clean_text(from.display_name.as_deref().unwrap_or(""), max_length);
    if name.is_empty() { clean_text(&from.address, max_length) } else { name }
}

fn is_bidi_control(c: char) -> bool {
    matches!(c, '\u{200E}' | '\u{200F}' | '\u{202A}'..='\u{202E}' | '\u{2066}'..='\u{2069}' | '\u{061C}')
}
