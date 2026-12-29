//! Delivers new-mail notifications as the settings say: in the desktop popup, as a notice in the main window, or not at all.
//! Which messages are announced was already decided by the notification coordinator.

use crate::{
    app::App,
    popup::PopupController,
    strings::{count, tr},
    ui,
};
use mailmonitor_application::notifications::{NewMailNotification, NotificationText, NotificationTextFormatter, clean_text};
use mailmonitor_core::{
    accounts::{AccountId, palette},
    configuration::{NotificationPopupMode, sounds},
    messages::{MessageKey, MessageSummary},
    platform::{NewMailDetails, NewMailMessage, NotificationContent, NotificationService},
};
use mailmonitor_platform::sound::{NotificationSoundPlayer, SystemSoundPlayer};
use std::{
    rc::Rc,
    sync::{Mutex, PoisonError},
};
use tokio::sync::mpsc;

/// Notifications that wait until the windows are ready.
const MAX_WAITING: usize = 100;

enum Request {
    Show(NotificationContent),
    Test { mode: NotificationPopupMode, seconds: i32, hide_details: bool },
}

/// Shows new-mail notifications; called from any thread, works on the UI thread once `attach` was called.
pub struct NewMailNotificationService {
    requests: mpsc::Sender<Request>,
    receiver: Mutex<Option<mpsc::Receiver<Request>>>,
}

impl Default for NewMailNotificationService {
    fn default() -> Self {
        let (requests, receiver) = mpsc::channel(MAX_WAITING);
        Self { requests, receiver: Mutex::new(Some(receiver)) }
    }
}

impl NewMailNotificationService {
    /// Connects the service with the windows and shows what arrived before. UI thread only.
    pub fn attach(&self, app: &Rc<App>, popup: &Rc<PopupController>) {
        let receiver = self.receiver.lock().unwrap_or_else(PoisonError::into_inner).take();
        let Some(mut receiver) = receiver else { return };
        let (app, popup) = (Rc::downgrade(app), Rc::downgrade(popup));
        ui::spawn(async move {
            while let Some(request) = receiver.recv().await {
                let (Some(app), Some(popup)) = (app.upgrade(), popup.upgrade()) else { return };
                deliver(request, &app, &popup);
            }
        });
    }

    /// Shows sample content the way the (not yet saved) settings say. The sample contains no real data.
    #[allow(dead_code)] // for the settings window
    pub fn show_test(&self, mode: NotificationPopupMode, seconds: i32, hide_details: bool) {
        let _ = self.requests.try_send(Request::Test { mode, seconds, hide_details });
    }

    #[allow(dead_code)] // for the settings window
    pub fn supports_sound(&self) -> bool {
        SystemSoundPlayer.is_supported()
    }

    /// Plays a sound at once, for the choice in the settings.
    #[allow(dead_code)] // for the settings window
    pub fn play_sound(&self, name: &str) {
        SystemSoundPlayer.play(name);
    }
}

impl NotificationService for NewMailNotificationService {
    fn is_supported(&self) -> bool {
        true
    }
    fn show(&self, content: NotificationContent) -> Result<(), String> {
        self.requests
            .try_send(Request::Show(content))
            .map_err(|_| "Too many notifications are waiting, or the application is closing.".into())
    }
}

fn deliver(request: Request, app: &App, popup: &PopupController) {
    match request {
        Request::Show(content) => {
            let sound = sounds::resolve(content.sound_name.as_deref());
            match (app.windows.general().notification_popup, content.new_mail) {
                // The sound is a separate choice: it can announce new mail without a popup.
                (NotificationPopupMode::None, _) => popup.play_sound(sound),
                (NotificationPopupMode::Desktop, Some(news)) => popup.show(news, sound),
                _ => {
                    app.notify(&content.title, &content.body, false);
                    popup.play_sound(sound);
                }
            }
        }
        Request::Test { mode: NotificationPopupMode::None, .. } => {}
        Request::Test { mode: NotificationPopupMode::Desktop, seconds, hide_details } => {
            popup.show_test(sample(hide_details, app.services.clock.now_utc()), seconds);
        }
        Request::Test { mode: NotificationPopupMode::InWindow, hide_details, .. } => {
            let text = if hide_details {
                count("Notification_Hidden", 1, &[])
            } else {
                format!("{}: {}", tr("Popup_Test_Sender"), tr("Settings_Preview_Subject1"))
            };
            app.notify(tr("Popup_WindowTitle"), &text, false);
        }
    }
}

fn sample(details_hidden: bool, now: chrono::DateTime<chrono::Utc>) -> NewMailDetails {
    let account_id = AccountId::new_random();
    let message = |i: i64, subject: &str| NewMailMessage {
        key: MessageKey::new(account_id, format!("sample-{i}")),
        sender: tr("Popup_Test_Sender").into(),
        subject: tr(subject).into(),
        received_utc: Some(now - chrono::TimeDelta::minutes(i)),
    };
    NewMailDetails {
        account_id,
        account_name: tr("Settings_Preview_AccountPersonal").into(),
        account_color: palette::COLORS.first().map(|c| (*c).to_owned()),
        message_count: 2,
        messages: if details_hidden {
            vec![]
        } else {
            vec![message(1, "Settings_Preview_Subject1"), message(2, "Settings_Preview_Subject2")]
        },
        details_hidden,
    }
}

/// Texts of the notifications in the language of the application. Sender and subject are untrusted and cleaned; with hidden
/// details neither appears.
pub struct LocalizedNotificationTextFormatter;

const MAX_LISTED_MESSAGES: usize = 3;

impl NotificationTextFormatter for LocalizedNotificationTextFormatter {
    fn format(&self, notification: &NewMailNotification) -> NotificationText {
        let total = notification.messages.len();
        let title = count("Notification_Title", total as u64, &[&clean_text(&notification.account_display_name, 60)]);
        if notification.hide_details || total == 0 {
            return NotificationText { title, body: count("Notification_Hidden", total as u64, &[]) };
        }
        let mut lines: Vec<String> =
            notification.messages.iter().take(MAX_LISTED_MESSAGES).map(|m| format!("{}: {}", sender(m), subject(m))).collect();
        if total > MAX_LISTED_MESSAGES {
            lines.push(count("Notification_More", (total - MAX_LISTED_MESSAGES) as u64, &[]));
        }
        NotificationText { title, body: lines.join("\n") }
    }
}

fn sender(message: &MessageSummary) -> String {
    let from = message.from.as_ref();
    let name = from.and_then(|f| f.display_name.as_deref()).map(|n| clean_text(n, 40)).filter(|n| !n.is_empty());
    name.or_else(|| from.map(|f| clean_text(&f.address, 40)).filter(|a| !a.is_empty()))
        .unwrap_or_else(|| tr("Common_UnknownSender").into())
}

fn subject(message: &MessageSummary) -> String {
    let subject = clean_text(&message.subject, 100);
    if subject.is_empty() { tr("Common_NoSubject").into() } else { subject }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::strings::{Language, test_language};
    use mailmonitor_core::messages::MailAddress;

    fn notification(count: usize, hide_details: bool) -> NewMailNotification {
        let account_id = AccountId::new_random();
        let message = |i: usize| {
            let mut summary = MessageSummary::new(MessageKey::new(account_id, i.to_string()));
            summary.subject = format!("Subject\r\n {i}\u{202E}");
            summary.from = Some(MailAddress { display_name: Some(format!("Sender {i}")), address: "a@example.com".into() });
            summary
        };
        NewMailNotification {
            account_display_name: "Home".into(),
            messages: (1..=count).map(message).collect(),
            hide_details,
            ..notification_base(account_id)
        }
    }

    fn notification_base(account_id: AccountId) -> NewMailNotification {
        NewMailNotification { account_id, account_display_name: String::new(), messages: vec![], hide_details: false }
    }

    #[test]
    fn lists_three_messages_and_the_rest_as_a_count() {
        let _guard = test_language(Language::English);
        let text = LocalizedNotificationTextFormatter.format(&notification(5, false));
        assert_eq!(text.title, "5 new messages – Home");
        assert_eq!(text.body, "Sender 1: Subject 1\nSender 2: Subject 2\nSender 3: Subject 3\n…and 2 more");
    }

    #[test]
    fn hidden_details_contain_neither_sender_nor_subject() {
        let _guard = test_language(Language::Czech);
        let text = LocalizedNotificationTextFormatter.format(&notification(2, true));
        assert_eq!(text.body, count("Notification_Hidden", 2, &[]));
        assert!(!text.body.contains("Sender") && !text.title.contains("Subject"));
    }

    #[test]
    fn missing_sender_and_subject_have_placeholders() {
        let _guard = test_language(Language::English);
        let mut one = notification(1, false);
        one.messages[0].from = Some(MailAddress { display_name: Some(" \u{202E}".into()), address: String::new() });
        one.messages[0].subject = "\r\n".into();
        let text = LocalizedNotificationTextFormatter.format(&one);
        assert_eq!(text.body, format!("{}: {}", tr("Common_UnknownSender"), tr("Common_NoSubject")));
        one.messages[0].from = Some(MailAddress { display_name: None, address: "a@example.com".into() });
        assert!(LocalizedNotificationTextFormatter.format(&one).body.starts_with("a@example.com: "));
    }

    #[test]
    fn the_sample_respects_hidden_details() {
        let now = chrono::Utc::now();
        assert!(sample(true, now).messages.is_empty());
        assert_eq!(sample(false, now).messages.len(), 2);
    }

    #[test]
    fn notifications_wait_for_the_windows_but_not_without_a_limit() {
        let service = NewMailNotificationService::default();
        let content = || NotificationContent {
            title: "t".into(),
            body: "b".into(),
            sound_name: None,
            contains_sensitive_content: false,
            new_mail: None,
        };
        for _ in 0..MAX_WAITING {
            assert_eq!(service.show(content()), Ok(()));
        }
        assert!(service.show(content()).is_err());
    }
}
