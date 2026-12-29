//! In-memory fakes with the semantics documented on the core contracts, and a wired-up set of services.
use crate::{
    accounts::AccountService,
    configuration::ConfigurationWriteGate,
    internal::lock,
    operations::MessageOperationService,
    providers::MailProviderRegistry,
    sync::{AccountSyncGate, SyncCoordinator, SyncEvents, test_coordinator},
};
use async_trait::async_trait;
use chrono::{DateTime, TimeZone, Utc};
use mailmonitor_core::{
    accounts::{
        AccessMode, AccountId, AccountRuntimeStatus, AccountSettings, AuthenticationKind, AuthenticationSettings, MailProtocol,
        OAuthAccountSettings, ServerEndpoint, TransportSecurity,
    },
    clock::Clock,
    configuration::{AppConfiguration, ConfigurationError, ConfigurationStore},
    messages::{FolderRole, MailFolder, MessageKey, MessageSummary},
    platform::{NotificationContent, NotificationService},
    providers::{
        ConnectionTestResult, MailProvider, MailProviderFactory, MessageOperationKind, MessageOperationOutcome,
        MessageOperationRequest, MessageOperationResult, OperationState, ProviderCapabilities, ProviderError,
        ProviderErrorCategory, ProviderResult, SyncRequest, SyncResult, SyncResultKind,
    },
    rules::{
        MessageBodyTextExtractor, RuleActionLedger, RuleAnnotation, RuleAnnotationStore, RuleHistoryEntry, RuleHistoryQuery,
        RuleHistoryStore, RuleLedgerKey,
    },
    secrets::{SecretReference, SecretStore, SecretStoreAvailability, SecretStoreError, SecretStoreStatus},
    storage::{CacheStatistics, CachedMessage, LocalMessageState, MailboxCache, MessageQuery, StorageError, StorageResult},
};
use std::{
    collections::{HashMap, HashSet},
    pin::Pin,
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, AtomicUsize, Ordering::SeqCst},
    },
    time::Duration,
};
use tokio::{sync::broadcast, time::Instant};
use tokio_util::sync::CancellationToken;
use uuid::Uuid;

pub fn ct() -> CancellationToken {
    CancellationToken::new()
}

/// A changed copy.
pub fn with<T: Clone>(value: &T, change: impl FnOnce(&mut T)) -> T {
    let mut copy = value.clone();
    change(&mut copy);
    copy
}

/// Lets every other task run until it waits for something. The yielding also keeps the paused clock from advancing.
pub async fn settle() {
    for _ in 0..500 {
        tokio::task::yield_now().await;
    }
}

pub async fn until(description: &str, condition: impl Fn() -> bool) {
    for _ in 0..100_000 {
        if condition() {
            return;
        }
        tokio::task::yield_now().await;
    }
    panic!("timed out waiting for: {description}");
}

pub fn start_time() -> DateTime<Utc> {
    Utc.with_ymd_and_hms(2026, 12, 9, 12, 0, 0).unwrap()
}

/// Follows Tokio's clock, which the tests pause and advance.
pub struct TestClock {
    base: DateTime<Utc>,
    start: Instant,
}
impl TestClock {
    pub fn new() -> Arc<Self> {
        Arc::new(Self { base: start_time(), start: Instant::now() })
    }
}
impl Clock for TestClock {
    fn now_utc(&self) -> DateTime<Utc> {
        self.base + self.start.elapsed()
    }
}

pub async fn advance(duration: Duration) {
    tokio::time::advance(duration).await;
    settle().await;
}

pub const fn minutes(value: u64) -> Duration {
    Duration::from_secs(value * 60)
}

/// Collects every event of a channel.
pub struct Recorder<T> {
    receiver: Mutex<broadcast::Receiver<T>>,
    items: Mutex<Vec<T>>,
}
impl<T: Clone> Recorder<T> {
    pub fn new(receiver: broadcast::Receiver<T>) -> Self {
        Self { receiver: Mutex::new(receiver), items: Mutex::default() }
    }
    pub fn all(&self) -> Vec<T> {
        let mut items = lock(&self.items);
        loop {
            match lock(&self.receiver).try_recv() {
                Ok(item) => items.push(item),
                Err(broadcast::error::TryRecvError::Lagged(_)) => panic!("events were lost"),
                Err(_) => return items.clone(),
            }
        }
    }
    pub fn count(&self) -> usize {
        self.all().len()
    }
    pub fn last(&self) -> T {
        self.all().last().expect("an event").clone()
    }
}

// ----- Accounts --------------------------------------------------------------------------------------------------------

pub fn mock_account(name: &str) -> AccountSettings {
    AccountSettings::new(AccountId::new_random(), name, MailProtocol::Mock)
}
pub fn manage_account(name: &str) -> AccountSettings {
    with(&mock_account(name), |a| a.access_mode = AccessMode::Manage)
}
pub fn endpoint(host: &str, port: i32, security: TransportSecurity) -> ServerEndpoint {
    ServerEndpoint { host: host.to_owned(), port, security }
}
pub fn imap_account(name: &str) -> AccountSettings {
    with(&AccountSettings::new(AccountId::new_random(), name, MailProtocol::Imap), |a| {
        a.email_address = Some("user@example.com".to_owned());
        a.server = Some(endpoint("imap.example.com", 993, TransportSecurity::ImplicitTls));
        a.authentication = authentication(AuthenticationKind::Password);
    })
}
pub fn authentication(kind: AuthenticationKind) -> AuthenticationSettings {
    AuthenticationSettings { kind, ..Default::default() }
}
pub fn oauth(provider_account_id: Option<&str>) -> AuthenticationSettings {
    AuthenticationSettings {
        oauth: Some(OAuthAccountSettings {
            registration_id: "microsoft".to_owned(),
            mode: Default::default(),
            provider_account_id: provider_account_id.map(str::to_owned),
        }),
        ..authentication(AuthenticationKind::OAuth2)
    }
}
pub fn graph_account(name: &str) -> AccountSettings {
    with(&AccountSettings::new(AccountId::new_random(), name, MailProtocol::MicrosoftGraph), |a| {
        a.email_address = Some("user@example.org".to_owned());
        a.authentication = oauth(Some("provider-account"));
    })
}

// ----- Messages and results --------------------------------------------------------------------------------------------

pub fn key(account: AccountId, id: &str) -> MessageKey {
    MessageKey::new(account, id)
}
pub fn summary(account: AccountId, id: &str) -> MessageSummary {
    with(&MessageSummary::new(key(account, id)), |m| {
        m.subject = format!("Subject {id}");
        m.received_utc = Some(start_time());
        m.is_read = Some(false);
    })
}
pub fn page(kind: SyncResultKind, account: AccountId, ids: &[&str], cursor: Option<&str>, has_more: bool) -> SyncResult {
    SyncResult {
        upserts: ids.iter().map(|id| summary(account, id)).collect(),
        next_cursor: cursor.map(str::to_owned),
        has_more,
        ..SyncResult::new(kind)
    }
}
/// A complete listing with exactly these messages.
pub fn snapshot(account: AccountId, cursor: &str, ids: &[&str]) -> SyncResult {
    let complete_id_set = Some(ids.iter().map(|id| id.to_string()).collect());
    SyncResult { complete_id_set, ..page(SyncResultKind::CompleteSnapshot, account, ids, Some(cursor), false) }
}
pub fn failure(category: ProviderErrorCategory, message: &str) -> ProviderError {
    ProviderError::new(category, message)
}
pub fn folder(id: &str, role: FolderRole) -> MailFolder {
    MailFolder { id: id.to_owned(), display_name: id.to_owned(), role, ..Default::default() }
}
pub fn operation(kind: MessageOperationKind, account: AccountId, keys: &[MessageKey]) -> MessageOperationRequest {
    MessageOperationRequest {
        operation_id: Uuid::new_v4(),
        account_id: account,
        kind,
        messages: keys.to_vec(),
        target_folder_id: None,
    }
}
pub fn outcome(key: &MessageKey, state: OperationState) -> MessageOperationOutcome {
    MessageOperationOutcome { key: key.clone(), state, error_code: None, detail: None }
}
/// The same outcome for every message of the request.
pub fn outcomes(request: &MessageOperationRequest, state: OperationState) -> MessageOperationResult {
    MessageOperationResult {
        operation_id: request.operation_id,
        outcomes: request.messages.iter().map(|k| outcome(k, state)).collect(),
    }
}

// ----- Configuration and secrets ---------------------------------------------------------------------------------------

#[derive(Default)]
pub struct InMemoryConfigurationStore {
    current: Mutex<AppConfiguration>,
    pub save_count: AtomicUsize,
    pub fail_saves: AtomicBool,
    pub is_newer_version: AtomicBool,
}
impl InMemoryConfigurationStore {
    pub fn current(&self) -> AppConfiguration {
        lock(&self.current).clone()
    }
    pub fn edit(&self, change: impl FnOnce(&mut AppConfiguration)) {
        change(&mut lock(&self.current));
    }
    pub fn only_account(&self) -> AccountSettings {
        let accounts = self.current().accounts;
        assert_eq!(accounts.len(), 1);
        accounts[0].clone()
    }
}
#[async_trait]
impl ConfigurationStore for InMemoryConfigurationStore {
    async fn load(&self) -> Result<AppConfiguration, ConfigurationError> {
        if self.is_newer_version.load(SeqCst) {
            return Err(ConfigurationError::UnsupportedVersion { found: 9, supported: 1 });
        }
        Ok(self.current())
    }
    async fn save(&self, configuration: &AppConfiguration) -> Result<(), ConfigurationError> {
        // Makes lost updates by unserialized callers visible.
        tokio::task::yield_now().await;
        if self.fail_saves.load(SeqCst) {
            return Err(ConfigurationError::Io("disk full".to_owned()));
        }
        *lock(&self.current) = configuration.clone();
        self.save_count.fetch_add(1, SeqCst);
        Ok(())
    }
}

#[derive(Default)]
pub struct InMemorySecretStore {
    secrets: Mutex<HashMap<SecretReference, Vec<u8>>>,
    pub fail_deletes: AtomicBool,
    pub fail_creates: AtomicBool,
}
impl InMemorySecretStore {
    pub fn count(&self) -> usize {
        lock(&self.secrets).len()
    }
    pub fn text(&self, reference: &SecretReference) -> Option<String> {
        lock(&self.secrets).get(reference).map(|s| String::from_utf8(s.clone()).unwrap())
    }
}
#[async_trait]
impl SecretStore for InMemorySecretStore {
    async fn status(&self) -> SecretStoreStatus {
        SecretStoreStatus { availability: SecretStoreAvailability::Available, backend_name: "Memory".to_owned(), detail: None }
    }
    async fn create(&self, secret: &[u8]) -> Result<SecretReference, SecretStoreError> {
        if self.fail_creates.load(SeqCst) {
            return Err(SecretStoreError("The vault is locked (simulated).".to_owned()));
        }
        let reference = SecretReference::new_random();
        lock(&self.secrets).insert(reference.clone(), secret.to_vec());
        Ok(reference)
    }
    async fn update(&self, reference: &SecretReference, secret: &[u8]) -> Result<(), SecretStoreError> {
        lock(&self.secrets).insert(reference.clone(), secret.to_vec());
        Ok(())
    }
    async fn read(&self, reference: &SecretReference) -> Result<Option<Vec<u8>>, SecretStoreError> {
        Ok(lock(&self.secrets).get(reference).cloned())
    }
    async fn delete(&self, reference: &SecretReference) -> Result<(), SecretStoreError> {
        if self.fail_deletes.load(SeqCst) {
            return Err(SecretStoreError("The vault is locked (simulated).".to_owned()));
        }
        lock(&self.secrets).remove(reference);
        Ok(())
    }
}

// ----- Mailbox cache ---------------------------------------------------------------------------------------------------

#[derive(Clone, Debug)]
pub struct OperationRecord {
    pub keys: Vec<MessageKey>,
    pub kind: MessageOperationKind,
    pub state: OperationState,
}

#[derive(Default)]
struct CacheData {
    cursors: HashMap<(AccountId, String), String>,
    /// In the order of insertion, with the scope.
    messages: Vec<(CachedMessage, String)>,
    notified: HashSet<MessageKey>,
    statuses: HashMap<AccountId, AccountRuntimeStatus>,
    status_history: Vec<AccountRuntimeStatus>,
    operation_records: Vec<OperationRecord>,
    applied: Vec<SyncResultKind>,
    deleted_accounts: Vec<AccountId>,
}
impl CacheData {
    fn position(&self, key: &MessageKey) -> Option<usize> {
        self.messages.iter().position(|(m, _)| m.summary.key == *key)
    }
}

/// CursorInvalid only clears the cursor, Partial never removes, CompleteSnapshot prunes the scope.
#[derive(Default)]
pub struct InMemoryMailboxCache {
    data: Mutex<CacheData>,
    pub fail_apply: AtomicBool,
    pub fail_delete_account_data: AtomicBool,
    /// Number of `get` calls that fail next.
    pub failing_gets: AtomicUsize,
}
impl InMemoryMailboxCache {
    pub fn peek_cursor(&self, account: AccountId, scope: &str) -> Option<String> {
        lock(&self.data).cursors.get(&(account, scope.to_owned())).cloned()
    }
    pub fn set_cursor(&self, account: AccountId, scope: &str, cursor: &str) {
        lock(&self.data).cursors.insert((account, scope.to_owned()), cursor.to_owned());
    }
    pub fn add_message(&self, summary: MessageSummary) {
        let mut data = lock(&self.data);
        let message = (CachedMessage { summary, local: LocalMessageState::default() }, "inbox".to_owned());
        match data.position(&message.0.summary.key) {
            Some(index) => data.messages[index] = message,
            None => data.messages.push(message),
        }
    }
    pub fn add_key(&self, key: &MessageKey) {
        self.add_message(MessageSummary::new(key.clone()));
    }
    pub fn mark_as_notified(&self, key: &MessageKey) {
        lock(&self.data).notified.insert(key.clone());
    }
    pub fn peek(&self, key: &MessageKey) -> Option<CachedMessage> {
        let data = lock(&self.data);
        data.position(key).map(|i| data.messages[i].0.clone())
    }
    pub fn local(&self, key: &MessageKey) -> LocalMessageState {
        self.peek(key).expect("a cached message").local
    }
    pub fn message_count(&self) -> usize {
        lock(&self.data).messages.len()
    }
    pub fn status(&self, account: AccountId) -> Option<AccountRuntimeStatus> {
        lock(&self.data).statuses.get(&account).cloned()
    }
    pub fn status_history(&self) -> Vec<AccountRuntimeStatus> {
        lock(&self.data).status_history.clone()
    }
    pub fn operation_records(&self) -> Vec<OperationRecord> {
        lock(&self.data).operation_records.clone()
    }
    pub fn recorded_states(&self) -> Vec<OperationState> {
        self.operation_records().iter().map(|r| r.state).collect()
    }
    pub fn applied(&self) -> Vec<SyncResultKind> {
        lock(&self.data).applied.clone()
    }
    pub fn deleted_accounts(&self) -> Vec<AccountId> {
        lock(&self.data).deleted_accounts.clone()
    }

    /// Applies the change (false = unchanged) to the known keys; returns the number changed.
    fn update(&self, keys: &[MessageKey], change: impl Fn(&mut CachedMessage) -> bool) -> StorageResult<usize> {
        let mut data = lock(&self.data);
        let mut count = 0;
        for key in keys {
            if let Some(index) = data.position(key) {
                count += usize::from(change(&mut data.messages[index].0));
            }
        }
        Ok(count)
    }
}
fn set(target: &mut bool, value: bool) -> bool {
    std::mem::replace(target, value) != value
}

#[async_trait]
impl MailboxCache for InMemoryMailboxCache {
    async fn initialize(&self) -> StorageResult<()> {
        Ok(())
    }
    async fn get_cursor(&self, account: AccountId, scope: &str) -> StorageResult<Option<String>> {
        Ok(self.peek_cursor(account, scope))
    }
    async fn apply_sync_result(
        &self,
        account: AccountId,
        scope: &str,
        result: SyncResult,
    ) -> StorageResult<mailmonitor_core::storage::SyncApplyResult> {
        if self.fail_apply.load(SeqCst) {
            return Err(StorageError("disk full".to_owned()));
        }
        let mut data = lock(&self.data);
        data.applied.push(result.kind);
        let mut applied = mailmonitor_core::storage::SyncApplyResult::default();
        let cursor_key = (account, scope.to_owned());
        if result.kind == SyncResultKind::CursorInvalid {
            data.cursors.remove(&cursor_key);
            return Ok(applied);
        }
        for summary in result.upserts {
            if let Some(index) = data.position(&summary.key) {
                let (message, stored_scope) = &mut data.messages[index];
                // A changed server read state drops the local override.
                if message.summary.is_read != summary.is_read {
                    message.local.local_read = None;
                }
                message.summary = summary;
                if message.is_effectively_read() {
                    message.local.is_new = false;
                }
                *stored_scope = scope.to_owned();
                applied.updated += 1;
            } else {
                applied.newly_discovered.push(summary.key.clone());
                data.messages.push((CachedMessage { summary, local: Default::default() }, scope.to_owned()));
            }
        }
        let before = data.messages.len();
        data.messages.retain(|(m, _)| !result.removed.contains(&m.summary.key));
        if let (SyncResultKind::CompleteSnapshot, Some(complete)) = (result.kind, &result.complete_id_set) {
            data.messages.retain(|(m, s)| {
                m.summary.key.account_id != account || s != scope || complete.contains(&m.summary.key.provider_message_id)
            });
        }
        applied.removed = before - data.messages.len();
        match result.next_cursor {
            Some(next) => data.cursors.insert(cursor_key, next),
            None => data.cursors.remove(&cursor_key),
        };
        Ok(applied)
    }
    async fn query(&self, query: &MessageQuery) -> StorageResult<Vec<CachedMessage>> {
        let mut result: Vec<CachedMessage> = lock(&self.data)
            .messages
            .iter()
            .map(|(m, _)| m)
            .filter(|m| query.accounts.is_empty() || query.accounts.contains(&m.summary.key.account_id))
            .filter(|m| {
                (!query.unread_only || !m.is_effectively_read())
                    && (!query.read_messages_only || m.is_effectively_read())
                    && (!query.new_only || m.local.is_new)
            })
            .cloned()
            .collect();
        result.sort_by_key(|m| std::cmp::Reverse(m.summary.received_utc));
        Ok(result.into_iter().skip(query.offset).take(query.limit).collect())
    }
    async fn count(&self, query: &MessageQuery) -> StorageResult<usize> {
        Ok(self.query(&MessageQuery { offset: 0, limit: usize::MAX, ..query.clone() }).await?.len())
    }
    async fn get(&self, key: &MessageKey) -> StorageResult<Option<CachedMessage>> {
        if self.failing_gets.try_update(SeqCst, SeqCst, |n| n.checked_sub(1)).is_ok() {
            return Err(StorageError("database is locked".to_owned()));
        }
        Ok(self.peek(key))
    }
    async fn set_local_state(&self, key: &MessageKey, state: &LocalMessageState) -> StorageResult<()> {
        self.update(std::slice::from_ref(key), |m| {
            m.local = LocalMessageState { marked_for_delete: m.local.marked_for_delete, ..state.clone() };
            true
        })
        .map(drop)
    }
    async fn set_local_read(&self, keys: &[MessageKey], read: Option<bool>) -> StorageResult<usize> {
        self.update(keys, |m| {
            m.local.local_read = read;
            m.local.is_new &= !m.is_effectively_read();
            true
        })
    }
    async fn mark_new(&self, keys: &[MessageKey]) -> StorageResult<usize> {
        self.update(keys, |m| !m.is_effectively_read() && set(&mut m.local.is_new, true))
    }
    async fn clear_new(&self, keys: &[MessageKey]) -> StorageResult<usize> {
        self.update(keys, |m| set(&mut m.local.is_new, false))
    }
    async fn clear_all_new(&self) -> StorageResult<usize> {
        let keys: Vec<MessageKey> = lock(&self.data).messages.iter().map(|(m, _)| m.summary.key.clone()).collect();
        self.clear_new(&keys).await
    }
    async fn set_marked_for_delete(&self, keys: &[MessageKey], marked: bool) -> StorageResult<usize> {
        self.update(keys, |m| set(&mut m.local.marked_for_delete, marked))
    }
    async fn get_marked_for_delete(&self) -> StorageResult<Vec<MessageKey>> {
        let data = lock(&self.data);
        Ok(data.messages.iter().filter(|(m, _)| m.local.marked_for_delete).map(|(m, _)| m.summary.key.clone()).collect())
    }
    async fn record_operation_state(
        &self,
        keys: &[MessageKey],
        kind: MessageOperationKind,
        state: OperationState,
    ) -> StorageResult<()> {
        lock(&self.data).operation_records.push(OperationRecord { keys: keys.to_vec(), kind, state });
        self.update(keys, |m| {
            (m.local.last_operation_kind, m.local.last_operation_state) = (Some(kind), Some(state));
            true
        })
        .map(drop)
    }
    async fn mark_notified(&self, keys: &[MessageKey]) -> StorageResult<Vec<MessageKey>> {
        let mut data = lock(&self.data);
        Ok(keys.iter().filter(|k| data.notified.insert((*k).clone())).cloned().collect())
    }
    async fn get_status(&self, account: AccountId) -> StorageResult<Option<AccountRuntimeStatus>> {
        Ok(self.status(account))
    }
    async fn set_status(&self, status: &AccountRuntimeStatus) -> StorageResult<()> {
        let mut data = lock(&self.data);
        data.statuses.insert(status.account_id, status.clone());
        data.status_history.push(status.clone());
        Ok(())
    }
    async fn retain_scopes(&self, account: AccountId, scopes: &[String]) -> StorageResult<usize> {
        let mut data = lock(&self.data);
        let before = data.messages.len();
        data.messages.retain(|(m, scope)| m.summary.key.account_id != account || scopes.contains(scope));
        data.cursors.retain(|(id, scope), _| *id != account || scopes.contains(scope));
        Ok(before - data.messages.len())
    }
    async fn delete_account_data(&self, account: AccountId) -> StorageResult<()> {
        if self.fail_delete_account_data.load(SeqCst) {
            return Err(StorageError("database is locked".to_owned()));
        }
        let mut data = lock(&self.data);
        data.messages.retain(|(m, _)| m.summary.key.account_id != account);
        data.cursors.retain(|(id, _), _| *id != account);
        data.notified.retain(|k| k.account_id != account);
        data.statuses.remove(&account);
        data.deleted_accounts.push(account);
        Ok(())
    }
    async fn cleanup(&self, _retention: Duration) -> StorageResult<usize> {
        Ok(0)
    }
    async fn statistics(&self) -> StorageResult<CacheStatistics> {
        Err(StorageError("not needed".to_owned()))
    }
}

// ----- Rules -----------------------------------------------------------------------------------------------------------

/// Annotation store, history and ledger.
pub struct InMemoryRuleStore {
    cache: Arc<InMemoryMailboxCache>,
    annotations: Mutex<HashMap<MessageKey, RuleAnnotation>>,
    history: Mutex<Vec<RuleHistoryEntry>>,
    ledger: Mutex<HashSet<RuleLedgerKey>>,
    pub save_calls: AtomicUsize,
}
impl InMemoryRuleStore {
    pub fn new(cache: Arc<InMemoryMailboxCache>) -> Arc<Self> {
        let (annotations, history, ledger, save_calls) = Default::default();
        Arc::new(Self { cache, annotations, history, ledger, save_calls })
    }
    pub fn peek(&self, key: &MessageKey) -> Option<RuleAnnotation> {
        lock(&self.annotations).get(key).cloned()
    }
    pub fn color(&self, key: &MessageKey) -> Option<String> {
        self.peek(key).expect("an annotation").highlight_color
    }
    pub fn history(&self) -> Vec<RuleHistoryEntry> {
        lock(&self.history).clone()
    }
}
#[async_trait]
impl RuleAnnotationStore for InMemoryRuleStore {
    async fn get_many(&self, keys: &[MessageKey]) -> StorageResult<HashMap<MessageKey, RuleAnnotation>> {
        let annotations = lock(&self.annotations);
        Ok(keys.iter().filter_map(|k| annotations.get(k).map(|a| (k.clone(), a.clone()))).collect())
    }
    async fn save(&self, annotations: Vec<RuleAnnotation>) -> StorageResult<()> {
        self.save_calls.fetch_add(1, SeqCst);
        for annotation in annotations {
            if self.cache.peek(&annotation.key).is_some() {
                lock(&self.annotations).insert(annotation.key.clone(), annotation);
            }
        }
        Ok(())
    }
    async fn get_stale_keys(
        &self,
        rule_set_hash: &str,
        account: Option<AccountId>,
        limit: usize,
    ) -> StorageResult<Vec<MessageKey>> {
        let query = MessageQuery { accounts: account.into_iter().collect(), limit: usize::MAX, ..Default::default() };
        let messages = self.cache.query(&query).await?;
        let annotations = lock(&self.annotations);
        let is_stale = |k: &MessageKey| annotations.get(k).is_none_or(|a| a.rule_set_hash != rule_set_hash);
        Ok(messages.into_iter().map(|m| m.summary.key).filter(is_stale).take(limit).collect())
    }
    async fn clear(&self) -> StorageResult<()> {
        lock(&self.annotations).clear();
        Ok(())
    }
}
#[async_trait]
impl RuleHistoryStore for InMemoryRuleStore {
    async fn append(&self, entries: Vec<RuleHistoryEntry>) -> StorageResult<()> {
        let mut history = lock(&self.history);
        for entry in entries {
            let id = history.len() as i64 + 1;
            history.push(RuleHistoryEntry { id, ..entry });
        }
        Ok(())
    }
    async fn query(&self, query: RuleHistoryQuery) -> StorageResult<Vec<RuleHistoryEntry>> {
        Ok(self.history().into_iter().rev().take(query.limit).collect())
    }
    async fn clear(&self, rule_id: Option<Uuid>) -> StorageResult<()> {
        lock(&self.history).retain(|e| rule_id.is_some_and(|id| id != e.rule_id));
        Ok(())
    }
}
#[async_trait]
impl RuleActionLedger for InMemoryRuleStore {
    async fn try_record(&self, key: &RuleLedgerKey) -> StorageResult<bool> {
        Ok(lock(&self.ledger).insert(key.clone()))
    }
    async fn contains(&self, key: &RuleLedgerKey) -> StorageResult<bool> {
        Ok(lock(&self.ledger).contains(key))
    }
}

/// Returns the text after the first blank line.
#[derive(Default)]
pub struct FakeBodyExtractor {
    pub calls: AtomicUsize,
}
impl MessageBodyTextExtractor for FakeBodyExtractor {
    fn extract_plain_text(&self, raw: &[u8], max_chars: usize) -> Option<String> {
        self.calls.fetch_add(1, SeqCst);
        let text = String::from_utf8_lossy(raw);
        let body = text.split_once("\r\n\r\n").map_or(&*text, |(_, body)| body);
        Some(body.chars().take(max_chars).collect())
    }
}

#[derive(Default)]
pub struct FakeNotificationService {
    shown: Mutex<Vec<NotificationContent>>,
    pub is_unsupported: AtomicBool,
    pub is_failing: AtomicBool,
}
impl FakeNotificationService {
    pub fn shown(&self) -> Vec<NotificationContent> {
        lock(&self.shown).clone()
    }
    pub fn single(&self) -> NotificationContent {
        let shown = self.shown();
        assert_eq!(shown.len(), 1);
        shown[0].clone()
    }
}
impl NotificationService for FakeNotificationService {
    fn is_supported(&self) -> bool {
        !self.is_unsupported.load(SeqCst)
    }
    fn show(&self, content: NotificationContent) -> Result<(), String> {
        lock(&self.shown).push(content);
        if self.is_failing.load(SeqCst) { Err("toast failed".to_owned()) } else { Ok(()) }
    }
}

// ----- Providers -------------------------------------------------------------------------------------------------------

type BoxFuture<T> = Pin<Box<dyn Future<Output = T> + Send>>;
type Handler<A, T> = Arc<dyn Fn(A, CancellationToken) -> BoxFuture<ProviderResult<T>> + Send + Sync>;

fn handler<A: 'static, T: 'static, F>(f: impl Fn(A, CancellationToken) -> F + Send + Sync + 'static) -> Handler<A, T>
where
    F: Future<Output = ProviderResult<T>> + Send + 'static,
{
    Arc::new(move |argument, cancel| Box::pin(f(argument, cancel)))
}
fn ready<A: 'static, T: Send + 'static>(f: impl Fn(A) -> ProviderResult<T> + Send + Sync + 'static) -> Handler<A, T> {
    handler(move |argument, _| std::future::ready(f(argument)))
}

/// Waits like a well-behaved provider: ends with the category Cancelled when the token is cancelled.
pub async fn or_cancel<T>(cancel: &CancellationToken, work: impl Future<Output = T>) -> ProviderResult<T> {
    cancel.run_until_cancelled(work).await.ok_or_else(ProviderError::cancelled)
}

struct ProviderState {
    capabilities: ProviderCapabilities,
    sync: Handler<SyncRequest, SyncResult>,
    execute: Handler<MessageOperationRequest, MessageOperationResult>,
    push: Handler<(Option<String>, Duration), bool>,
    raw: Handler<(MessageKey, u64), Vec<u8>>,
    folders: Vec<MailFolder>,
    sync_requests: Vec<SyncRequest>,
    execute_requests: Vec<MessageOperationRequest>,
}

/// Scriptable provider that records the calls.
pub struct FakeMailProvider {
    account_id: AccountId,
    state: Mutex<ProviderState>,
    pub push_waits: AtomicUsize,
    pub raw_downloads: AtomicUsize,
    pub folder_listings: AtomicUsize,
    pub disconnects: AtomicUsize,
    active_syncs: AtomicUsize,
    pub max_concurrent_syncs: AtomicUsize,
}
impl FakeMailProvider {
    pub fn new(account_id: AccountId, capabilities: ProviderCapabilities) -> Arc<Self> {
        let state = ProviderState {
            capabilities,
            sync: ready(move |_| Ok(snapshot(account_id, "c1", &[]))),
            execute: ready(|request| Ok(outcomes(&request, OperationState::Confirmed))),
            push: ready(|_| Ok(false)),
            raw: ready(|_| Err(failure(ProviderErrorCategory::NotSupported, "no raw messages"))),
            folders: vec![folder("inbox", FolderRole::Inbox)],
            sync_requests: vec![],
            execute_requests: vec![],
        };
        let (push_waits, raw_downloads, folder_listings, disconnects, active_syncs, max_concurrent_syncs) = Default::default();
        Arc::new(Self {
            account_id,
            state: Mutex::new(state),
            push_waits,
            raw_downloads,
            folder_listings,
            disconnects,
            active_syncs,
            max_concurrent_syncs,
        })
    }
    pub fn set_capabilities(&self, capabilities: ProviderCapabilities) {
        lock(&self.state).capabilities = capabilities;
    }
    pub fn set_folders(&self, folders: Vec<MailFolder>) {
        lock(&self.state).folders = folders;
    }
    pub fn on_sync(&self, f: impl Fn(SyncRequest) -> ProviderResult<SyncResult> + Send + Sync + 'static) {
        lock(&self.state).sync = ready(f);
    }
    pub fn on_sync_async<F>(&self, f: impl Fn(SyncRequest, CancellationToken) -> F + Send + Sync + 'static)
    where
        F: Future<Output = ProviderResult<SyncResult>> + Send + 'static,
    {
        lock(&self.state).sync = handler(f);
    }
    pub fn on_execute(
        &self,
        f: impl Fn(MessageOperationRequest) -> ProviderResult<MessageOperationResult> + Send + Sync + 'static,
    ) {
        lock(&self.state).execute = ready(f);
    }
    pub fn on_push<F>(&self, f: impl Fn((Option<String>, Duration), CancellationToken) -> F + Send + Sync + 'static)
    where
        F: Future<Output = ProviderResult<bool>> + Send + 'static,
    {
        lock(&self.state).push = handler(f);
    }
    /// Push works, but nothing ever changes.
    pub fn push_forever(&self) {
        self.set_capabilities(ProviderCapabilities::PUSH_NOTIFICATIONS);
        self.on_push(|_, cancel| async move { or_cancel(&cancel, std::future::pending()).await });
    }
    pub fn on_raw(&self, f: impl Fn((MessageKey, u64)) -> ProviderResult<Vec<u8>> + Send + Sync + 'static) {
        lock(&self.state).raw = ready(f);
    }
    pub fn sync_requests(&self) -> Vec<SyncRequest> {
        lock(&self.state).sync_requests.clone()
    }
    pub fn sync_count(&self) -> usize {
        self.sync_requests().len()
    }
    pub fn cursors(&self) -> Vec<Option<String>> {
        self.sync_requests().into_iter().map(|r| r.cursor).collect()
    }
    pub fn synced_folders(&self) -> Vec<Option<String>> {
        self.sync_requests().into_iter().map(|r| r.folder_id).collect()
    }
    pub fn execute_requests(&self) -> Vec<MessageOperationRequest> {
        lock(&self.state).execute_requests.clone()
    }
    pub fn executed_kinds(&self) -> Vec<MessageOperationKind> {
        self.execute_requests().iter().map(|r| r.kind).collect()
    }
    pub fn is_disconnected(&self) -> bool {
        self.disconnects.load(SeqCst) > 0
    }
}
#[async_trait]
impl MailProvider for FakeMailProvider {
    fn account_id(&self) -> AccountId {
        self.account_id
    }
    fn capabilities(&self) -> ProviderCapabilities {
        lock(&self.state).capabilities
    }
    async fn test_connection(&self, _cancel: &CancellationToken) -> ProviderResult<ConnectionTestResult> {
        Ok(ConnectionTestResult { success: true, capabilities: self.capabilities(), error_category: None, detail: None })
    }
    async fn disconnect(&self) {
        self.disconnects.fetch_add(1, SeqCst);
    }
    async fn get_folders(&self, _cancel: &CancellationToken) -> ProviderResult<Vec<MailFolder>> {
        self.folder_listings.fetch_add(1, SeqCst);
        Ok(lock(&self.state).folders.clone())
    }
    async fn synchronize(&self, request: &SyncRequest, cancel: &CancellationToken) -> ProviderResult<SyncResult> {
        struct Active<'a>(&'a AtomicUsize);
        impl Drop for Active<'_> {
            fn drop(&mut self) {
                self.0.fetch_sub(1, SeqCst);
            }
        }
        let active = self.active_syncs.fetch_add(1, SeqCst) + 1;
        let _active = Active(&self.active_syncs);
        self.max_concurrent_syncs.fetch_max(active, SeqCst);
        let handler = {
            let mut state = lock(&self.state);
            state.sync_requests.push(request.clone());
            state.sync.clone()
        };
        handler(request.clone(), cancel.clone()).await
    }
    async fn get_headers(&self, _key: &MessageKey, _cancel: &CancellationToken) -> ProviderResult<Vec<(String, String)>> {
        Err(failure(ProviderErrorCategory::NotSupported, "no headers"))
    }
    async fn download_raw_message(
        &self,
        key: &MessageKey,
        max_bytes: u64,
        cancel: &CancellationToken,
    ) -> ProviderResult<Vec<u8>> {
        self.raw_downloads.fetch_add(1, SeqCst);
        let handler = lock(&self.state).raw.clone();
        handler((key.clone(), max_bytes), cancel.clone()).await
    }
    async fn execute(
        &self,
        request: &MessageOperationRequest,
        cancel: &CancellationToken,
    ) -> ProviderResult<MessageOperationResult> {
        let handler = {
            let mut state = lock(&self.state);
            state.execute_requests.push(request.clone());
            state.execute.clone()
        };
        handler(request.clone(), cancel.clone()).await
    }
    async fn wait_for_changes(
        &self,
        folder_id: Option<&str>,
        max_wait: Duration,
        cancel: &CancellationToken,
    ) -> ProviderResult<bool> {
        self.push_waits.fetch_add(1, SeqCst);
        let handler = lock(&self.state).push.clone();
        handler((folder_id.map(str::to_owned), max_wait), cancel.clone()).await
    }
}

#[derive(Clone, Copy, PartialEq, Eq)]
pub enum FactoryMode {
    /// One provider per account, also after it was released.
    PerAccount,
    /// One provider per server host.
    PerHost,
    /// A new provider for every call.
    AlwaysNew,
}

/// Creates scriptable providers for the real registry.
pub struct FakeProviderFactory {
    mode: FactoryMode,
    pub protocols: Vec<MailProtocol>,
    providers: Mutex<HashMap<String, Arc<FakeMailProvider>>>,
    created: Mutex<Vec<(AccountSettings, Arc<FakeMailProvider>)>>,
    pub is_failing: AtomicBool,
}
impl FakeProviderFactory {
    pub fn new(mode: FactoryMode, protocols: &[MailProtocol]) -> Arc<Self> {
        let (providers, created, is_failing) = Default::default();
        Arc::new(Self { mode, protocols: protocols.to_vec(), providers, created, is_failing })
    }
    fn provider(&self, id: String, account_id: AccountId) -> Arc<FakeMailProvider> {
        let create = || FakeMailProvider::new(account_id, ProviderCapabilities::NONE);
        lock(&self.providers).entry(id).or_insert_with(create).clone()
    }
    pub fn for_account(&self, id: AccountId) -> Arc<FakeMailProvider> {
        self.provider(id.to_string(), id)
    }
    pub fn for_host(&self, host: &str) -> Arc<FakeMailProvider> {
        self.provider(host.to_ascii_lowercase(), AccountId::default())
    }
    pub fn created(&self) -> Vec<(AccountSettings, Arc<FakeMailProvider>)> {
        lock(&self.created).clone()
    }
}
impl MailProviderFactory for FakeProviderFactory {
    fn supports(&self, protocol: MailProtocol) -> bool {
        self.protocols.is_empty() || self.protocols.contains(&protocol)
    }
    fn expected_capabilities(&self, _account: &AccountSettings) -> ProviderCapabilities {
        ProviderCapabilities::NONE
    }
    fn create(&self, account: &AccountSettings) -> ProviderResult<Arc<dyn MailProvider>> {
        if self.is_failing.load(SeqCst) {
            return Err(failure(ProviderErrorCategory::Configuration, "No provider."));
        }
        let provider = match self.mode {
            FactoryMode::PerAccount => self.for_account(account.id),
            FactoryMode::PerHost => self.for_host(&account.server.as_ref().unwrap().host),
            FactoryMode::AlwaysNew => FakeMailProvider::new(account.id, ProviderCapabilities::NONE),
        };
        lock(&self.created).push((account.clone(), provider.clone()));
        Ok(provider)
    }
}

// ----- Wired services --------------------------------------------------------------------------------------------------

/// The real account service and provider registry on top of the fakes.
pub struct World {
    pub store: Arc<InMemoryConfigurationStore>,
    pub secrets: Arc<InMemorySecretStore>,
    pub cache: Arc<InMemoryMailboxCache>,
    pub factory: Arc<FakeProviderFactory>,
    pub registry: Arc<MailProviderRegistry>,
    pub clock: Arc<TestClock>,
    pub gate: Arc<AccountSyncGate>,
    pub events: Arc<SyncEvents>,
    pub accounts: Arc<AccountService>,
}
impl World {
    pub fn new(mode: FactoryMode) -> Self {
        Self::with_tokens(mode, None)
    }
    pub fn with_tokens(
        mode: FactoryMode,
        tokens: Option<Arc<dyn mailmonitor_core::authentication::AccessTokenProvider>>,
    ) -> Self {
        let store = Arc::new(InMemoryConfigurationStore::default());
        let secrets = Arc::new(InMemorySecretStore::default());
        let cache = Arc::new(InMemoryMailboxCache::default());
        let factory = FakeProviderFactory::new(mode, &[]);
        let registry = Arc::new(MailProviderRegistry::new(vec![factory.clone()]));
        let gate = Arc::new(AccountSyncGate::new());
        let accounts = Arc::new(AccountService::new(
            store.clone(),
            secrets.clone(),
            cache.clone(),
            registry.clone(),
            tokens,
            Arc::new(ConfigurationWriteGate::new()),
            gate.clone(),
        ));
        let (clock, events) = (TestClock::new(), SyncEvents::new());
        Self { store, secrets, cache, factory, registry, clock, gate, events, accounts }
    }
    /// Replaces the accounts without an event.
    pub fn set_accounts(&self, accounts: &[AccountSettings]) {
        self.store.edit(|c| c.accounts = accounts.to_vec());
    }
    pub fn provider(&self, account: AccountId) -> Arc<FakeMailProvider> {
        self.factory.for_account(account)
    }
    /// The backoff jitter is fixed at 0.5.
    pub fn coordinator(&self) -> Arc<SyncCoordinator> {
        test_coordinator(self)
    }
    pub fn operations(&self, cache: Arc<dyn MailboxCache>) -> MessageOperationService {
        MessageOperationService::new(self.accounts.clone(), self.registry.clone(), cache, &self.events, self.gate.clone())
    }
}
