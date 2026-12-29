//! The "do not disturb" switch of the operating system.

/// Call on the UI thread.
pub trait SystemDoNotDisturb {
    /// The system can tell whether do not disturb is on.
    fn is_supported(&self) -> bool;
    /// False also when the system cannot tell.
    fn is_active(&self) -> bool;
}

/// Reads `ToastNotificationManagerForUser.NotificationMode` (Windows 11). The popup is an ordinary window, so Windows does not
/// hold it back by itself.
pub struct WindowsDoNotDisturb;

impl SystemDoNotDisturb for WindowsDoNotDisturb {
    fn is_supported(&self) -> bool {
        read_mode().is_some()
    }
    fn is_active(&self) -> bool {
        read_mode().is_some_and(is_restricted)
    }
}

/// 0 = unrestricted, 1 = priority only, 2 = alarms only.
fn is_restricted(mode: i32) -> bool {
    mode > 0
}

/// `None` when this system does not have the interface.
fn read_mode() -> Option<i32> {
    #[cfg(windows)]
    {
        use windows::UI::Notifications::ToastNotificationManager;
        ToastNotificationManager::GetDefault().and_then(|manager| manager.NotificationMode()).ok().map(|mode| mode.0)
    }
    #[cfg(not(windows))]
    None
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn windows_notification_modes_are_mapped() {
        for (mode, active) in [(0, false), (1, true), (2, true)] {
            assert_eq!(active, is_restricted(mode));
        }
    }

    #[test]
    fn the_real_query_gives_a_known_mode_or_nothing() {
        for _ in 0..100 {
            assert!(read_mode().is_none_or(|mode| (0..=2).contains(&mode)));
        }
        if cfg!(not(windows)) {
            assert!(!WindowsDoNotDisturb.is_supported());
        }
    }
}
