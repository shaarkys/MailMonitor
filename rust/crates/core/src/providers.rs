//! Mail provider contract: capabilities, synchronization, operations and sanitized errors.
use crate::accounts::{AccountId, AccountSettings, MailProtocol};
use crate::messages::{MailFolder, MessageKey, MessageSummary};
use async_trait::async_trait;
use std::{collections::HashSet, ops, sync::Arc, time::Duration};
use tokio_util::sync::CancellationToken;
use uuid::Uuid;

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Hash)]
pub struct ProviderCapabilities(pub i64);

impl ProviderCapabilities {
    pub const NONE: Self = Self(0);
    pub const FOLDERS: Self = Self(1);
    pub const LABELS: Self = Self(1 << 1);
    pub const SERVER_READ_STATE: Self = Self(1 << 2);
    pub const MARK_READ_UNREAD: Self = Self(1 << 3);
    pub const FLAG_UNFLAG: Self = Self(1 << 4);
    pub const MOVE_TO_TRASH: Self = Self(1 << 5);
    pub const RESTORE_FROM_TRASH: Self = Self(1 << 6);
    pub const ARCHIVE: Self = Self(1 << 7);
    pub const REPORT_SPAM: Self = Self(1 << 8);
    pub const MOVE_TO_FOLDER: Self = Self(1 << 9);
    /// Irreversible (POP3 DELE+QUIT, IMAP UID EXPUNGE). Never a default.
    pub const PERMANENT_DELETE: Self = Self(1 << 10);
    pub const HEADERS_ONLY_RETRIEVAL: Self = Self(1 << 11);
    pub const INCREMENTAL_SYNC: Self = Self(1 << 12);
    pub const PUSH_NOTIFICATIONS: Self = Self(1 << 13);
    pub const RAW_MIME: Self = Self(1 << 14);
    pub const EXACT_SIZE: Self = Self(1 << 15);
    pub const REPORTS_DELETIONS: Self = Self(1 << 16);

    pub const fn has(self, other: Self) -> bool {
        self.0 & other.0 == other.0
    }
    pub const fn without(self, other: Self) -> Self {
        Self(self.0 & !other.0)
    }
}
impl ops::BitOr for ProviderCapabilities {
    type Output = Self;
    fn bitor(self, o: Self) -> Self {
        Self(self.0 | o.0)
    }
}
impl ops::BitOrAssign for ProviderCapabilities {
    fn bitor_assign(&mut self, o: Self) {
        self.0 |= o.0
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub enum ProviderErrorCategory {
    Unknown = 0,
    Network = 1,
    /// Never retried silently.
    TlsFailure = 2,
    AuthenticationFailed = 3,
    PolicyBlocked = 4,
    Throttled = 5,
    Protocol = 6,
    NotFound = 7,
    NotSupported = 8,
    LimitExceeded = 9,
    CredentialStoreUnavailable = 10,
    Configuration = 11,
    /// The caller's token was cancelled (`OperationCanceledException` in the .NET version). Not a failure.
    Cancelled = 100,
}

/// Safe to log and display: never contains passwords, tokens or message content.
#[derive(Clone, Debug, thiserror::Error)]
#[error("{message}")]
pub struct ProviderError {
    pub category: ProviderErrorCategory,
    pub message: String,
    pub retry_after: Option<Duration>,
}
impl ProviderError {
    pub fn new(category: ProviderErrorCategory, message: impl Into<String>) -> Self {
        Self { category, message: message.into(), retry_after: None }
    }
    pub fn cancelled() -> Self {
        Self::new(ProviderErrorCategory::Cancelled, "The operation was cancelled.")
    }
    pub fn is_cancelled(&self) -> bool {
        self.category == ProviderErrorCategory::Cancelled
    }
    pub fn is_transient(&self) -> bool {
        matches!(self.category, ProviderErrorCategory::Network | ProviderErrorCategory::Throttled)
    }
}
pub type ProviderResult<T> = Result<T, ProviderError>;

#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
#[repr(i32)]
pub enum MessageOperationKind {
    MarkRead = 0,
    MarkUnread = 1,
    Flag = 2,
    Unflag = 3,
    MoveToTrash = 4,
    RestoreFromTrash = 5,
    Archive = 6,
    ReportSpam = 7,
    MoveToFolder = 8,
    DeletePermanently = 9,
}
impl MessageOperationKind {
    pub const ALL: [Self; 10] = [
        Self::MarkRead,
        Self::MarkUnread,
        Self::Flag,
        Self::Unflag,
        Self::MoveToTrash,
        Self::RestoreFromTrash,
        Self::Archive,
        Self::ReportSpam,
        Self::MoveToFolder,
        Self::DeletePermanently,
    ];
    pub fn from_i32(value: i32) -> Option<Self> {
        Self::ALL.into_iter().find(|k| *k as i32 == value)
    }
    pub fn required_capability(self) -> ProviderCapabilities {
        use ProviderCapabilities as C;
        match self {
            Self::MarkRead | Self::MarkUnread => C::MARK_READ_UNREAD,
            Self::Flag | Self::Unflag => C::FLAG_UNFLAG,
            Self::MoveToTrash => C::MOVE_TO_TRASH,
            Self::RestoreFromTrash => C::RESTORE_FROM_TRASH,
            Self::Archive => C::ARCHIVE,
            Self::ReportSpam => C::REPORT_SPAM,
            Self::MoveToFolder => C::MOVE_TO_FOLDER,
            Self::DeletePermanently => C::PERMANENT_DELETE,
        }
    }
    pub fn is_destructive(self) -> bool {
        matches!(self, Self::MoveToTrash | Self::Archive | Self::ReportSpam | Self::MoveToFolder | Self::DeletePermanently)
    }
    pub fn is_irreversible(self) -> bool {
        self == Self::DeletePermanently
    }
}

/// A write operation on messages of exactly one account.
#[derive(Clone, Debug)]
pub struct MessageOperationRequest {
    pub operation_id: Uuid,
    pub account_id: AccountId,
    pub kind: MessageOperationKind,
    pub messages: Vec<MessageKey>,
    pub target_folder_id: Option<String>,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
#[repr(i32)]
pub enum OperationState {
    Pending = 0,
    /// Only after server confirmation (POP3: after a successful QUIT).
    Confirmed = 1,
    /// Rejected by the server or never sent; server state is unchanged.
    Failed = 2,
    /// Unknown outcome; destructive operations are never blindly retried.
    Ambiguous = 3,
    /// Rejected locally before contacting the server.
    Rejected = 4,
}
impl OperationState {
    pub fn from_i32(value: i32) -> Option<Self> {
        [Self::Pending, Self::Confirmed, Self::Failed, Self::Ambiguous, Self::Rejected].into_iter().find(|s| *s as i32 == value)
    }
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct MessageOperationOutcome {
    pub key: MessageKey,
    pub state: OperationState,
    pub error_code: Option<String>,
    pub detail: Option<String>,
}

#[derive(Clone, Debug)]
pub struct MessageOperationResult {
    pub operation_id: Uuid,
    pub outcomes: Vec<MessageOperationOutcome>,
}
impl MessageOperationResult {
    pub fn all_confirmed(&self) -> bool {
        !self.outcomes.is_empty() && self.outcomes.iter().all(|o| o.state == OperationState::Confirmed)
    }
}

#[derive(Clone, Debug)]
pub struct SyncRequest {
    /// The provider's inbox when `None`.
    pub folder_id: Option<String>,
    /// Opaque; `None` requests an initial synchronization.
    pub cursor: Option<String>,
    pub initial_message_limit: usize,
}
impl Default for SyncRequest {
    fn default() -> Self {
        Self { folder_id: None, cursor: None, initial_message_limit: 500 }
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum SyncResultKind {
    Incremental,
    /// `complete_id_set` is authoritative; other cached messages of the scope may be removed.
    CompleteSnapshot,
    /// Absence must never be read as deletion.
    Partial,
    /// Discard the scope's cursor and resynchronize fully.
    CursorInvalid,
}

/// Applied together with `next_cursor` in one transaction.
#[derive(Clone, Debug)]
pub struct SyncResult {
    pub kind: SyncResultKind,
    pub folder_id: Option<String>,
    pub upserts: Vec<MessageSummary>,
    pub removed: Vec<MessageKey>,
    pub complete_id_set: Option<HashSet<String>>,
    pub next_cursor: Option<String>,
    pub has_more: bool,
}
impl SyncResult {
    pub fn new(kind: SyncResultKind) -> Self {
        Self {
            kind,
            folder_id: None,
            upserts: vec![],
            removed: vec![],
            complete_id_set: None,
            next_cursor: None,
            has_more: false,
        }
    }
}

#[derive(Clone, Debug)]
pub struct ConnectionTestResult {
    pub success: bool,
    pub capabilities: ProviderCapabilities,
    pub error_category: Option<ProviderErrorCategory>,
    pub detail: Option<String>,
}

/// Mailbox access for one account. Implementations serialize use of their connections, so members may be called
/// concurrently. Every member honours cancellation (returning [`ProviderError::cancelled`]) and has bounded timeouts.
#[async_trait]
pub trait MailProvider: Send + Sync {
    fn account_id(&self) -> AccountId;
    /// May become more precise after the first connection.
    fn capabilities(&self) -> ProviderCapabilities;
    async fn test_connection(&self, cancel: &CancellationToken) -> ProviderResult<ConnectionTestResult>;
    /// Closes connections. POP3: does not commit pending deletions. Also called before the provider is dropped.
    async fn disconnect(&self);
    async fn get_folders(&self, cancel: &CancellationToken) -> ProviderResult<Vec<MailFolder>>;
    async fn synchronize(&self, request: &SyncRequest, cancel: &CancellationToken) -> ProviderResult<SyncResult>;
    /// The complete header block (name, value) of a message.
    async fn get_headers(&self, key: &MessageKey, cancel: &CancellationToken) -> ProviderResult<Vec<(String, String)>>;
    /// The raw message; `LimitExceeded` beyond `max_bytes`. Never during background monitoring, except bounded rule bodies.
    async fn download_raw_message(&self, key: &MessageKey, max_bytes: u64, cancel: &CancellationToken)
    -> ProviderResult<Vec<u8>>;
    /// Reports per-message outcomes truthfully; never retries a destructive request with an unknown outcome.
    async fn execute(
        &self,
        request: &MessageOperationRequest,
        cancel: &CancellationToken,
    ) -> ProviderResult<MessageOperationResult>;
    /// Waits on a connection of its own until the server reports a change (`true`) or `max_wait` elapses (`false`;
    /// immediately when push is unavailable). It only signals; the caller then synchronizes normally.
    async fn wait_for_changes(
        &self,
        _folder_id: Option<&str>,
        _max_wait: Duration,
        _cancel: &CancellationToken,
    ) -> ProviderResult<bool> {
        Ok(false)
    }
}

pub trait MailProviderFactory: Send + Sync {
    fn supports(&self, protocol: MailProtocol) -> bool;
    /// Static capabilities before connecting.
    fn expected_capabilities(&self, account: &AccountSettings) -> ProviderCapabilities;
    fn create(&self, account: &AccountSettings) -> ProviderResult<Arc<dyn MailProvider>>;
}
