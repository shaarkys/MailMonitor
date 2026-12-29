//! Interfaces between the main view and the windows that show single messages (message windows, new-mail popup, preview).
//! Everything here runs on the UI thread.

use crate::{message_rows::MessageRow, planner::OperationAvailability};
use mailmonitor_core::{
    accounts::{AccountId, AccountSettings},
    configuration::{DeleteMode, GeneralSettings, WindowPlacement},
    messages::MessageKey,
    providers::MessageOperationKind,
    storage::CachedMessage,
};
use std::{collections::HashSet, future::Future, pin::Pin, rc::Rc};

pub type LocalFuture<T> = Pin<Box<dyn Future<Output = T>>>;

/// Whether pictures from the internet may load without asking for this message (never for Junk).
pub type AllowsPictures = Rc<dyn Fn(CachedMessage) -> LocalFuture<bool>>;

/// What a message window can ask the main view to do. The main view owns confirmations, safety checks and results.
pub trait MessageWindowActions {
    fn account(&self, id: AccountId) -> Option<AccountSettings>;
    fn availability(&self, kind: MessageOperationKind, key: &MessageKey) -> OperationAvailability;
    /// Why headers or the source (`raw`) of the message are not available.
    fn single_message_reason(&self, key: &MessageKey, raw: bool) -> Option<String>;
    fn delete_mode(&self) -> DeleteMode;
    /// The message before (-1) or after (1) this one in the main list, in the order on the screen.
    fn adjacent(&self, key: &MessageKey, offset: isize) -> Option<MessageRow>;
    /// Shows another message in the window, or brings the window that already shows it to the front.
    fn navigate(&self, window: u64, target: MessageRow);
    fn execute(&self, kind: MessageOperationKind, row: MessageRow);
    /// Moves to Trash, marks for deletion or (`permanent`) deletes for good, each with its confirmation.
    fn delete(&self, row: MessageRow, permanent: bool);
    fn show_headers(&self, row: MessageRow);
    fn save_as_eml(&self, row: MessageRow);
    fn create_rule(&self, row: MessageRow);
    fn allows_pictures(&self) -> AllowsPictures;
    /// The window has been closed; the placement is remembered for the next one.
    fn closed(&self, window: u64, placement: Option<WindowPlacement>);
}

/// What the main view can ask an open message window to do.
pub trait MessageWindowView {
    /// Id in the window registry.
    fn id(&self) -> u64;
    /// Replaces the message and loads its preview.
    fn show(&self, row: MessageRow);
    /// Same message with a new state (read, marked, operation); the preview is not loaded again.
    fn update(&self, row: MessageRow);
    /// The list, the account or the settings changed: commands and neighbours are evaluated again.
    fn refresh(&self);
    fn activate(&self);
    fn apply_settings(&self, general: &GeneralSettings);
}

/// How a message window opens.
pub struct MessageWindowOptions {
    pub placement: Option<WindowPlacement>,
    /// Number of message windows already open, for the cascade.
    pub cascade: usize,
    pub activate: bool,
}

/// What the new-mail popup can ask the application to do.
pub trait PopupActions {
    /// Opens the main window with this message selected. `announced` are all messages of the popup.
    fn show_message(&self, key: MessageKey, announced: Vec<MessageKey>);
    fn open_main_window(&self);
    fn mark_all_seen(&self) -> LocalFuture<()>;
    /// Messages that need no announcement any more: read, removed or already handled by an operation.
    fn handled(&self, keys: Vec<MessageKey>) -> LocalFuture<HashSet<MessageKey>>;
}
