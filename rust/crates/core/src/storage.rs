//! Contract of the local, non-authoritative message cache.
use crate::accounts::{AccountId, AccountRuntimeStatus};
use crate::messages::{MessageKey, MessageSummary};
use crate::providers::{MessageOperationKind, OperationState, SyncResult};
use async_trait::async_trait;
use chrono::{DateTime, Utc};
use std::time::Duration;

#[derive(Clone, Debug, thiserror::Error)]
#[error("{0}")]
pub struct StorageError(pub String);
pub type StorageResult<T> = Result<T, StorageError>;

/// `local_read`, `is_new` and `marked_for_delete` are filled by the cache and ignored by `set_local_state`.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct LocalMessageState {
    pub highlight_color: Option<String>,
    pub categories: Vec<String>,
    pub matched_rules: Vec<String>,
    pub last_operation_state: Option<OperationState>,
    pub last_operation_kind: Option<MessageOperationKind>,
    pub first_seen_utc: Option<DateTime<Utc>>,
    /// Kept until the server reports a different read state, then the server wins.
    pub local_read: Option<bool>,
    pub is_new: bool,
    pub marked_for_delete: bool,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct CachedMessage {
    pub summary: MessageSummary,
    pub local: LocalMessageState,
}
impl CachedMessage {
    /// Local override, else the server state; unknown counts as unread.
    pub fn is_effectively_read(&self) -> bool {
        self.local.local_read.or(self.summary.is_read).unwrap_or(false)
    }
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub enum MessageSortField {
    #[default]
    ReceivedUtc,
    Sender,
    Subject,
    Size,
    Account,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct MessageQuery {
    /// Empty = all.
    pub accounts: Vec<AccountId>,
    pub folder_id: Option<String>,
    /// Case-insensitive substring over subject, sender name and address.
    pub search_text: Option<String>,
    pub unread_only: bool,
    pub read_messages_only: bool,
    pub new_only: bool,
    pub flagged_only: bool,
    pub sort_by: MessageSortField,
    pub descending: bool,
    pub offset: usize,
    pub limit: usize,
}
impl Default for MessageQuery {
    fn default() -> Self {
        Self {
            accounts: vec![],
            folder_id: None,
            search_text: None,
            unread_only: false,
            read_messages_only: false,
            new_only: false,
            flagged_only: false,
            sort_by: MessageSortField::ReceivedUtc,
            descending: true,
            offset: 0,
            limit: 1000,
        }
    }
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct SyncApplyResult {
    pub newly_discovered: Vec<MessageKey>,
    pub updated: usize,
    pub removed: usize,
}

#[derive(Clone, Debug)]
pub struct CacheStatistics {
    pub message_count: i64,
    pub database_size_bytes: i64,
    pub schema_version: i32,
    pub sqlite_version: String,
}

/// The semantics are those of `IMailboxCache` in the .NET application (see its XML documentation).
#[async_trait]
pub trait MailboxCache: Send + Sync {
    async fn initialize(&self) -> StorageResult<()>;
    async fn get_cursor(&self, account: AccountId, scope: &str) -> StorageResult<Option<String>>;
    /// Upserts, removals, snapshot pruning and the cursor in one transaction. `CursorInvalid` only clears the cursor.
    async fn apply_sync_result(&self, account: AccountId, scope: &str, result: SyncResult) -> StorageResult<SyncApplyResult>;
    async fn query(&self, query: &MessageQuery) -> StorageResult<Vec<CachedMessage>>;
    async fn count(&self, query: &MessageQuery) -> StorageResult<usize>;
    async fn get(&self, key: &MessageKey) -> StorageResult<Option<CachedMessage>>;
    async fn set_local_state(&self, key: &MessageKey, state: &LocalMessageState) -> StorageResult<()>;
    async fn set_local_read(&self, keys: &[MessageKey], read: Option<bool>) -> StorageResult<usize>;
    async fn mark_new(&self, keys: &[MessageKey]) -> StorageResult<usize>;
    async fn clear_new(&self, keys: &[MessageKey]) -> StorageResult<usize>;
    async fn clear_all_new(&self) -> StorageResult<usize>;
    async fn set_marked_for_delete(&self, keys: &[MessageKey], marked: bool) -> StorageResult<usize>;
    async fn get_marked_for_delete(&self) -> StorageResult<Vec<MessageKey>>;
    async fn record_operation_state(
        &self,
        keys: &[MessageKey],
        kind: MessageOperationKind,
        state: OperationState,
    ) -> StorageResult<()>;
    /// Atomically marks keys as notified and returns only those not notified before.
    async fn mark_notified(&self, keys: &[MessageKey]) -> StorageResult<Vec<MessageKey>>;
    async fn get_status(&self, account: AccountId) -> StorageResult<Option<AccountRuntimeStatus>>;
    async fn set_status(&self, status: &AccountRuntimeStatus) -> StorageResult<()>;
    async fn retain_scopes(&self, account: AccountId, scopes: &[String]) -> StorageResult<usize>;
    async fn delete_account_data(&self, account: AccountId) -> StorageResult<()>;
    async fn cleanup(&self, retention: Duration) -> StorageResult<usize>;
    async fn statistics(&self) -> StorageResult<CacheStatistics>;
}
