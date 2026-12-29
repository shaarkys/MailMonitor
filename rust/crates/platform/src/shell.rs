//! Contracts between the application logic and the UI: modal dialogs, clipboard and window navigation.
use async_trait::async_trait;
use mailmonitor_core::accounts::AccountId;
use std::path::PathBuf;

/// The answer to "Save changes?". The default is Cancel, so an unanswered prompt never discards anything.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub enum UnsavedChangesChoice {
    /// Stay where you are; nothing is saved or discarded.
    #[default]
    Cancel,
    Save,
    /// Discard the edits and continue.
    Discard,
}

/// The answer to a question with a "do not ask again" box.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct ConfirmWithSkip {
    pub confirmed: bool,
    /// Counts only when `confirmed`.
    pub skip_in_future: bool,
}

/// Modal dialogs owned by the main window.
#[async_trait]
pub trait DialogService: Send + Sync {
    /// True only when the user explicitly confirmed.
    async fn confirm(&self, title: &str, message: &str, confirm_text: &str, is_destructive: bool) -> bool;
    async fn confirm_with_skip(&self, title: &str, message: &str, confirm_text: &str, skip_text: &str) -> ConfirmWithSkip;
    /// Esc and closing the dialog give [`UnsavedChangesChoice::Cancel`].
    async fn ask_unsaved_changes(&self, title: &str, message: &str) -> UnsavedChangesChoice;
    async fn show_message(&self, title: &str, message: &str);
    /// Read-only, selectable text (message headers).
    async fn show_text(&self, title: &str, text: &str);
    /// Asks for a destination and writes `content` there; false when cancelled. The file is never opened afterwards.
    async fn save_file(
        &self,
        suggested_file_name: &str,
        file_type_name: &str,
        extension: &str,
        content: &[u8],
    ) -> std::io::Result<bool>;
    /// An existing local file to read, or `None` when cancelled. The file is not opened.
    async fn pick_file(&self, title: &str, file_type_name: &str, patterns: &[&str]) -> Option<PathBuf>;
    async fn pick_folder(&self, title: &str) -> Option<PathBuf>;
}

pub trait ClipboardService: Send + Sync {
    fn set_text(&self, text: &str) -> Result<(), String>;
}

/// Opens the secondary windows. Windows that take a view model (message window, prefilled rule) belong to the UI crate.
pub trait WindowNavigator: Send + Sync {
    fn show_settings(&self);
    fn show_accounts(&self);
    /// The Accounts window with this account selected.
    fn show_account_settings(&self, account: AccountId);
    fn show_rules(&self);
    fn show_diagnostics(&self);
    fn show_about(&self);
    /// Brings the main window to the front (tray, second instance).
    fn show_main_window(&self);
    /// Exits through the shutdown sequence, which saves the layout.
    fn request_exit(&self);
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn unanswered_questions_change_nothing() {
        assert_eq!(UnsavedChangesChoice::Cancel, UnsavedChangesChoice::default());
        assert!(!ConfirmWithSkip::default().confirmed);
    }
}
