//! Synthetic mailbox for `--demo`, development and tests. No network access.
//!
//! The content derives from the account ID and is the same as in the .NET application. New mail "arrives" every seven minutes
//! after the creation of the provider. `AccountSettings::preset_id` selects a variant: `mock-flaky` (every third
//! synchronization fails), `mock-auth-error` (every call fails) and `mock-large` (5000 messages).
mod content;
mod mailbox;
mod random;

use async_trait::async_trait;
use mailbox::{Mailbox, known_folder};
use mailmonitor_core::CancellationToken;
use mailmonitor_core::accounts::{AccountId, AccountSettings, MailProtocol};
use mailmonitor_core::clock::Clock;
use mailmonitor_core::messages::{MailAddress, MailFolder, MessageKey};
use mailmonitor_core::providers::{
    ConnectionTestResult, MailProvider, MailProviderFactory, MessageOperationOutcome, MessageOperationRequest,
    MessageOperationResult, OperationState, ProviderCapabilities as Caps, ProviderError, ProviderErrorCategory as Category,
    ProviderResult, SyncRequest, SyncResult, SyncResultKind,
};
use std::sync::{Arc, Mutex, MutexGuard};
use std::time::Duration;

const CAPABILITIES: Caps = Caps(
    Caps::FOLDERS.0
        | Caps::SERVER_READ_STATE.0
        | Caps::MARK_READ_UNREAD.0
        | Caps::FLAG_UNFLAG.0
        | Caps::MOVE_TO_TRASH.0
        | Caps::RESTORE_FROM_TRASH.0
        | Caps::ARCHIVE.0
        | Caps::REPORT_SPAM.0
        | Caps::MOVE_TO_FOLDER.0
        | Caps::HEADERS_ONLY_RETRIEVAL.0
        | Caps::INCREMENTAL_SYNC.0
        | Caps::RAW_MIME.0
        | Caps::EXACT_SIZE.0
        | Caps::REPORTS_DELETIONS.0,
);
const FALLBACK_RECIPIENT: &str = "monitor@example.test";

#[derive(Clone, Debug, Default)]
pub struct MockProviderOptions {
    /// Added to every call, so that progress indicators can be seen in a demo.
    pub simulated_latency: Duration,
}

/// Creates [`MockProvider`] instances for `MailProtocol::Mock` accounts.
pub struct MockProviderFactory {
    clock: Arc<dyn Clock>,
    options: MockProviderOptions,
}

impl MockProviderFactory {
    pub fn new(clock: Arc<dyn Clock>, options: MockProviderOptions) -> Self {
        Self { clock, options }
    }
}

impl MailProviderFactory for MockProviderFactory {
    fn supports(&self, protocol: MailProtocol) -> bool {
        protocol == MailProtocol::Mock
    }
    fn expected_capabilities(&self, account: &AccountSettings) -> Caps {
        if account.protocol == MailProtocol::Mock { CAPABILITIES } else { Caps::NONE }
    }
    fn create(&self, account: &AccountSettings) -> ProviderResult<Arc<dyn MailProvider>> {
        Ok(Arc::new(MockProvider::new(account, self.clock.clone(), &self.options)?))
    }
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum Behavior {
    Normal,
    Flaky,
    AuthenticationError,
}

struct State {
    mailbox: Mailbox,
    sync_calls: u64,
}

pub struct MockProvider {
    id: AccountId,
    clock: Arc<dyn Clock>,
    latency: Duration,
    behavior: Behavior,
    state: Mutex<State>,
}

impl MockProvider {
    pub fn new(account: &AccountSettings, clock: Arc<dyn Clock>, options: &MockProviderOptions) -> ProviderResult<Self> {
        if account.protocol != MailProtocol::Mock {
            return Err(ProviderError::new(Category::Configuration, "The mock provider only serves mock accounts."));
        }
        let (behavior, count) = match account.preset_id.as_deref() {
            Some("mock-flaky") => (Behavior::Flaky, 60),
            Some("mock-auth-error") => (Behavior::AuthenticationError, 60),
            Some("mock-large") => (Behavior::Normal, 5000),
            _ => (Behavior::Normal, 60),
        };
        let mailbox = Mailbox::new(account.id, seed(account.id), recipient(account), count, clock.now_utc());
        Ok(Self {
            id: account.id,
            clock,
            latency: options.simulated_latency,
            behavior,
            state: Mutex::new(State { mailbox, sync_calls: 0 }),
        })
    }

    async fn delay(&self, cancel: &CancellationToken) -> ProviderResult<()> {
        if !self.latency.is_zero() {
            tokio::select! {
                biased;
                _ = cancel.cancelled() => {}
                _ = tokio::time::sleep(self.latency) => {}
            }
        }
        if cancel.is_cancelled() { Err(ProviderError::cancelled()) } else { Ok(()) }
    }

    fn open(&self) -> ProviderResult<MutexGuard<'_, State>> {
        if self.behavior == Behavior::AuthenticationError {
            return Err(ProviderError::new(
                Category::AuthenticationFailed,
                "The mock server rejected the credentials (simulated).",
            ));
        }
        Ok(self.state.lock().unwrap_or_else(|p| p.into_inner()))
    }
}

/// FNV-1a over the account ID in the byte order of .NET.
fn seed(id: AccountId) -> i32 {
    id.0.to_bytes_le().iter().fold(2_166_136_261u32, |hash, byte| (hash ^ u32::from(*byte)).wrapping_mul(16_777_619)) as i32
}

/// Settings are untrusted: only a plain printable address is copied into the generated headers.
fn recipient(account: &AccountSettings) -> MailAddress {
    let usable = |a: &&String| {
        (1..=254).contains(&a.len())
            && a.bytes().filter(|b| *b == b'@').count() == 1
            && a.bytes().all(|b| (b'!'..=b'~').contains(&b) && !matches!(b, b'<' | b'>' | b'"'))
    };
    MailAddress {
        display_name: Some(account.display_name.clone()),
        address: account.email_address.as_ref().filter(usable).map_or_else(|| FALLBACK_RECIPIENT.to_owned(), String::clone),
    }
}

fn no_message() -> ProviderError {
    ProviderError::new(Category::NotFound, "The message does not exist.")
}

#[async_trait]
impl MailProvider for MockProvider {
    fn account_id(&self) -> AccountId {
        self.id
    }
    fn capabilities(&self) -> Caps {
        CAPABILITIES
    }

    async fn test_connection(&self, cancel: &CancellationToken) -> ProviderResult<ConnectionTestResult> {
        self.delay(cancel).await?;
        let failed = self.behavior == Behavior::AuthenticationError;
        Ok(ConnectionTestResult {
            success: !failed,
            capabilities: CAPABILITIES,
            error_category: failed.then_some(Category::AuthenticationFailed),
            detail: failed.then(|| "The mock server rejected the credentials.".to_owned()),
        })
    }

    /// There is no connection; the mailbox lives as long as the provider.
    async fn disconnect(&self) {}

    async fn get_folders(&self, cancel: &CancellationToken) -> ProviderResult<Vec<MailFolder>> {
        self.delay(cancel).await?;
        let mut state = self.open()?;
        state.mailbox.deliver_arrivals(self.clock.now_utc());
        Ok(state.mailbox.folders())
    }

    async fn synchronize(&self, request: &SyncRequest, cancel: &CancellationToken) -> ProviderResult<SyncResult> {
        self.delay(cancel).await?;
        let mut state = self.open()?;
        state.sync_calls += 1;
        if self.behavior == Behavior::Flaky && state.sync_calls.is_multiple_of(3) {
            return Err(ProviderError::new(Category::Network, "The mock server connection was reset (simulated)."));
        }
        let folder = known_folder(request.folder_id.as_deref().unwrap_or(content::INBOX))
            .ok_or_else(|| ProviderError::new(Category::NotFound, "The folder does not exist."))?;
        state.mailbox.deliver_arrivals(self.clock.now_utc());
        let Some(cursor) = &request.cursor else {
            return Ok(state.mailbox.snapshot(folder, request.initial_message_limit.max(1)));
        };
        Ok(match state.mailbox.parse_cursor(cursor) {
            Some(version) => state.mailbox.incremental(folder, version),
            None => SyncResult { folder_id: Some(folder.to_owned()), ..SyncResult::new(SyncResultKind::CursorInvalid) },
        })
    }

    async fn get_headers(&self, key: &MessageKey, cancel: &CancellationToken) -> ProviderResult<Vec<(String, String)>> {
        self.delay(cancel).await?;
        Ok(self.open()?.mailbox.find(key).ok_or_else(no_message)?.headers())
    }

    async fn download_raw_message(
        &self,
        key: &MessageKey,
        max_bytes: u64,
        cancel: &CancellationToken,
    ) -> ProviderResult<Vec<u8>> {
        self.delay(cancel).await?;
        let source = self.open()?.mailbox.find(key).ok_or_else(no_message)?.source();
        if source.len() as u64 > max_bytes {
            return Err(ProviderError::new(Category::LimitExceeded, "The message exceeds the configured download size limit."));
        }
        Ok(source)
    }

    async fn execute(
        &self,
        request: &MessageOperationRequest,
        cancel: &CancellationToken,
    ) -> ProviderResult<MessageOperationResult> {
        self.delay(cancel).await?;
        let mut state = self.open()?;
        state.mailbox.deliver_arrivals(self.clock.now_utc());
        let outcomes = request
            .messages
            .iter()
            .map(|key| {
                let error = state.mailbox.apply(key, request.kind, request.target_folder_id.as_deref()).err();
                let detail = error.map(|code| match code {
                    "NotSupported" => "Permanent deletion is not supported.",
                    "NotFound" => "The message does not exist.",
                    _ => "The operation was rejected by the mock server.",
                });
                MessageOperationOutcome {
                    key: key.clone(),
                    state: if error.is_none() { OperationState::Confirmed } else { OperationState::Failed },
                    error_code: error.map(str::to_owned),
                    detail: detail.map(str::to_owned),
                }
            })
            .collect();
        Ok(MessageOperationResult { operation_id: request.operation_id, outcomes })
    }
}

#[cfg(test)]
mod tests;
