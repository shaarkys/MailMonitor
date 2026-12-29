//! The operating system's notification sounds.
use mailmonitor_core::configuration::sounds;

pub trait NotificationSoundPlayer: Send + Sync {
    fn is_supported(&self) -> bool;
    /// Starts a sound of [`sounds`] and returns; silent for an empty name.
    fn play(&self, name: &str);
}

/// Plays the sounds the user chose in the Windows sound settings, by their system event name (never by a path), at the volume
/// of "System sounds". Nothing is played on other systems.
pub struct SystemSoundPlayer;

impl NotificationSoundPlayer for SystemSoundPlayer {
    fn is_supported(&self) -> bool {
        cfg!(windows)
    }

    fn play(&self, name: &str) {
        let Some(event) = event_name(name) else {
            return;
        };
        #[cfg(windows)]
        {
            // Opening the sound device can take a moment; never on the UI thread.
            let started = std::thread::Builder::new().name("notification-sound".into()).spawn(move || play_event(event));
            if let Err(error) = started {
                tracing::warn!(kind = ?error.kind(), "Notification sounds are not available");
            }
        }
        #[cfg(not(windows))]
        let _ = event;
    }
}

/// The Windows sound event of a name (`HKCU\AppEvents\Schemes\Apps\.Default`); `None` = silent.
fn event_name(name: &str) -> Option<&'static str> {
    Some(match sounds::resolve(Some(name)) {
        "" => return None,
        "message" => "Notification.IM",
        "reminder" => "Notification.Reminder",
        "general" => "Notification.Default",
        "soft" => "SystemNotification",
        _ => "Notification.Mail",
    })
}

#[cfg(windows)]
fn play_event(event: &str) {
    use windows::{
        Win32::Media::Audio::{PlaySoundW, SND_ALIAS, SND_NODEFAULT, SND_SYSTEM},
        core::PCWSTR,
    };
    let name = crate::wide(event);
    // Synchronous: this thread exists only for the sound, and `name` has to live as long as it plays.
    // SAFETY: `name` is NUL-terminated and outlives the call.
    if !unsafe { PlaySoundW(PCWSTR(name.as_ptr()), None, SND_ALIAS | SND_NODEFAULT | SND_SYSTEM) }.as_bool() {
        tracing::debug!(event, "The notification sound was not played (no sound assigned in Windows, or no sound device)");
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn names_are_windows_sound_events() {
        for (name, event) in [
            ("mail", Some("Notification.Mail")),
            ("message", Some("Notification.IM")),
            ("Reminder", Some("Notification.Reminder")),
            ("general", Some("Notification.Default")),
            ("soft", Some("SystemNotification")),
            (r"C:\sound.wav", Some("Notification.Mail")), // never a path
            ("", None),
        ] {
            assert_eq!(event, event_name(name));
        }
        assert_eq!(cfg!(windows), SystemSoundPlayer.is_supported());
    }
}
