//! POP3 provider (imap-pop3.md section 6, provider-contract.md, capabilities.md section 3).
//!
//! * Every call uses a session of its own, because message numbers are valid for one session only. Calls run one after another.
//! * A message is identified by its UIDL value. Without UIDL the SHA-256 of the header block is used (`hdr:...`); then nothing
//!   can be deleted and single messages cannot be retrieved.
//! * Headers are read with `TOP n 0`, or with a bounded `RETR` when the server has no `TOP`, but never when it deletes
//!   retrieved messages (`EXPIRE 0`).
//! * Deletion maps UIDL values to numbers in the deleting session, checks each number again right before `DELE`, commits with
//!   `QUIT` and verifies the result in a new session. "Confirmed" is reported only after that.
//! * A session that used `RETR` ends without `QUIT`, so a server that deletes retrieved messages never gets to do so.
mod client;

use crate::{
    auth::ProviderContext,
    errors::{WireError, WireResult, safe_server_text},
    metadata::{self, HeaderBlock},
    tracker::{self, OperationTracker},
};
use async_trait::async_trait;
use client::{Pop3Client, QuitResult};
use mailmonitor_core::CancellationToken;
use mailmonitor_core::accounts::{AccountId, AccountSettings, MailProtocol};
use mailmonitor_core::messages::{FolderRole, MailFolder, MessageKey, MessageSummary};
use mailmonitor_core::providers::{
    ConnectionTestResult, MailProvider, MessageOperationRequest, MessageOperationResult, OperationState,
    ProviderCapabilities as Caps, ProviderError, ProviderErrorCategory as Category, ProviderResult, SyncRequest, SyncResult,
    SyncResultKind,
};
use sha2::{Digest, Sha256};
use std::collections::{BTreeMap, HashMap, HashSet};
use std::sync::atomic::{AtomicI64, Ordering};
use std::time::{Duration, Instant};
use tokio::sync::Mutex;
use tracing::{debug, error, info, warn};
use uuid::Uuid;

/// The single folder.
const INBOX: &str = "INBOX";
/// Keys of messages on a server without UIDL. Such a server never produces UIDL keys.
const HEADER_HASH_PREFIX: &str = "hdr:";
const MAX_UID_LENGTH: usize = 70;
/// How often one synchronization starts again after an oversized header block, which makes the session unusable.
const MAX_HEADER_LIMIT_RETRIES: u32 = 3;
const NO_UIDL: &str = "The server does not support message identifiers (UIDL); single messages cannot be retrieved.";
const TOO_LARGE: &str = "The message exceeds the configured download size limit.";

pub fn expected_capabilities(account: &AccountSettings) -> Caps {
    let capabilities = Caps::EXACT_SIZE | Caps::RAW_MIME | Caps::HEADERS_ONLY_RETRIEVAL;
    if is_gmail(account) { capabilities } else { capabilities | Caps::PERMANENT_DELETE }
}

/// What `DELE` does at Gmail depends on the settings of the user there, so deletion is not offered.
fn is_gmail(account: &AccountSettings) -> bool {
    account.server.as_ref().is_some_and(|server| {
        let host = server.host.trim().trim_end_matches('.');
        ["pop.gmail.com", "pop.googlemail.com"].iter().any(|g| host.eq_ignore_ascii_case(g))
    })
}

/// RFC 1939: 1 to 70 characters from 0x21 to 0x7E.
fn is_valid_uid(uid: &str) -> bool {
    (1..=MAX_UID_LENGTH).contains(&uid.len()) && uid.bytes().all(|b| (b'!'..=b'~').contains(&b))
}

fn limit_exceeded(message: &str) -> WireError {
    WireError::provider(Category::LimitExceeded, message)
}

fn is_limit(error: &WireError) -> bool {
    matches!(error, WireError::Provider(e) if e.category == Category::LimitExceeded)
}

/// Header data of one message. `block` is `None` for a malformed block; the hash then covers the raw bytes.
struct Headers {
    block: Option<HeaderBlock>,
    hash: [u8; 32],
}

/// Memory of this instance. It is kept while the account stays configured, not across restarts.
#[derive(Default)]
struct State {
    /// Identifiers already reported.
    known: HashSet<String>,
    /// Older than the limit of the first listing and deliberately not listed.
    skipped: HashSet<String>,
    /// Header block over the limit: listed without headers from then on. Without UIDL by message number and size.
    oversized: HashSet<String>,
    oversized_positions: HashSet<(usize, u64)>,
    limit_hit: bool,
    /// Reported, but not yet acknowledged by a request with the cursor that was returned with them. They are reported again
    /// until then, so a listing whose changes could not be stored is not lost.
    unacknowledged: BTreeMap<String, MessageSummary>,
    issued_cursor: Option<String>,
    generation: u64,
    initial_done: bool,
    retr_fallback_disabled: bool,
    top_supported: Option<bool>,
    no_uidl_warned: bool,
    login_delay: Duration,
}

struct Session {
    client: Pop3Client,
    used_retrieve: bool,
}

impl Session {
    /// Ends the session: `QUIT`, unless `RETR` was used.
    async fn end(self) -> QuitResult {
        if self.used_retrieve {
            self.client.abort().await;
            return QuitResult::Unknown;
        }
        let result = self.client.quit().await;
        if result != QuitResult::Accepted {
            debug!(?result, "POP3: QUIT was not accepted");
        }
        result
    }
}

pub struct Pop3Provider {
    ctx: ProviderContext,
    instance: String,
    capabilities: AtomicI64,
    state: Mutex<State>,
}

impl Pop3Provider {
    pub(crate) fn new(ctx: ProviderContext) -> Self {
        let capabilities = AtomicI64::new(expected_capabilities(&ctx.account).0);
        Self { ctx, instance: Uuid::new_v4().simple().to_string(), capabilities, state: Mutex::default() }
    }

    fn id(&self) -> AccountId {
        self.ctx.id()
    }

    async fn lock(&self, cancel: &CancellationToken) -> ProviderResult<tokio::sync::MutexGuard<'_, State>> {
        tokio::select! {
            biased;
            _ = cancel.cancelled() => Err(ProviderError::cancelled()),
            state = self.state.lock() => Ok(state),
        }
    }

    async fn open(&self, state: &mut State, cancel: &CancellationToken) -> WireResult<Session> {
        let resource = self.ctx.validate(MailProtocol::Pop3)?;
        let client = Pop3Client::open(&self.ctx, resource.as_ref(), cancel).await?;
        if client.capabilities.top {
            state.top_supported = Some(true);
        }
        state.login_delay = client.capabilities.login_delay;
        self.update_capabilities(state, &client);
        Ok(Session { client, used_retrieve: false })
    }

    fn update_capabilities(&self, state: &State, client: &Pop3Client) {
        let mut capabilities = Caps::EXACT_SIZE;
        if !client.capabilities.expires_on_retrieve {
            capabilities |= Caps::RAW_MIME;
        }
        // Unknown until tried: the first listing tries TOP.
        if state.top_supported != Some(false) {
            capabilities |= Caps::HEADERS_ONLY_RETRIEVAL;
        }
        if client.supports_uids && !is_gmail(&self.ctx.account) {
            capabilities |= Caps::PERMANENT_DELETE;
        }
        self.capabilities.store(capabilities.0, Ordering::Relaxed);
    }

    /// Runs `action` in a session of its own. After an error the connection is closed without `QUIT`.
    async fn run<T>(
        &self,
        state: &mut State,
        cancel: &CancellationToken,
        action: impl AsyncFnOnce(&mut State, &mut Session) -> WireResult<T>,
    ) -> ProviderResult<T> {
        let mut session = self.open(state, cancel).await?;
        match action(state, &mut session).await {
            Ok(result) => {
                session.end().await;
                Ok(result)
            }
            Err(error) => {
                session.client.abort().await;
                Err(error.into_provider_error())
            }
        }
    }

    // ------------------------------------------------------------ synchronization

    async fn list(
        &self,
        state: &mut State,
        session: &mut Session,
        request: &SyncRequest,
        cancel: &CancellationToken,
    ) -> WireResult<SyncResult> {
        if state.issued_cursor.is_some() && request.cursor == state.issued_cursor {
            // The previous listing was stored together with its cursor.
            state.unacknowledged.clear();
        }
        let sizes = session.client.sizes(cancel).await?;
        let limit = request.initial_message_limit.max(1);
        let (fetched, ids, complete) = if session.client.supports_uids {
            self.list_by_uid(state, session, &sizes, limit, cancel).await?
        } else {
            self.list_by_hash(state, session, &sizes, limit, cancel).await?
        };
        // The identifiers are the complete set even when headers were read only for some messages.
        let mut result = SyncResult::new(if complete { SyncResultKind::CompleteSnapshot } else { SyncResultKind::Partial });
        result.folder_id = request.folder_id.clone();
        result.upserts = remember(state, fetched, &ids);
        result.complete_id_set = complete.then_some(ids);
        state.generation += 1;
        let cursor = format!("pop3-ack:{}:{}", self.instance, state.generation);
        state.issued_cursor = Some(cursor.clone());
        result.next_cursor = Some(cursor);
        Ok(result)
    }

    async fn list_by_uid(
        &self,
        state: &mut State,
        session: &mut Session,
        sizes: &[u64],
        limit: usize,
        cancel: &CancellationToken,
    ) -> WireResult<(Vec<MessageSummary>, HashSet<String>, bool)> {
        let uids = session.client.uids(cancel).await?;
        let mut complete = uids.len() == sizes.len() && uids.iter().all(|u| is_valid_uid(u));
        let (indexes, duplicates) = index_uids(uids.iter().enumerate().filter(|(_, u)| is_valid_uid(u)));
        if !duplicates.is_empty() {
            // Such messages have no identity of their own: they are neither listed nor deletable.
            error!(account = %self.id(), count = duplicates.len(), "POP3: the server reported duplicate UIDL values; those messages are skipped");
            complete = false;
        }

        // The newest messages have the highest numbers.
        let mut new: Vec<(&str, usize)> = indexes
            .iter()
            .filter(|(uid, _)| !state.known.contains(**uid) && !state.skipped.contains(**uid))
            .map(|(uid, index)| (*uid, *index))
            .collect();
        new.sort_by_key(|(_, index)| std::cmp::Reverse(*index));
        let older = new.split_off(limit.min(new.len()));
        new.reverse();

        // Nothing is remembered before every header was read, so a failure in between changes nothing.
        let mut fetched = Vec::with_capacity(new.len());
        for (uid, index) in new {
            let size = sizes.get(index).copied();
            let mut headers = None;
            if !state.oversized.contains(uid) {
                headers = match self.read_headers(state, session, index, size, cancel).await {
                    Err(error) if is_limit(&error) => {
                        state.oversized.insert(uid.to_owned());
                        return Err(self.header_limit(state, error));
                    }
                    other => other?,
                };
            }
            fetched.push(self.summary(uid.to_owned(), headers.and_then(|h| h.block), size));
        }
        if !state.initial_done {
            state.skipped.extend(older.iter().map(|(uid, _)| (*uid).to_owned()));
        }
        state.initial_done = true;
        let ids: HashSet<String> = indexes.keys().map(|u| (*u).to_owned()).collect();
        state.skipped.retain(|u| ids.contains(u));
        state.oversized.retain(|u| ids.contains(u));
        Ok((fetched, ids, complete))
    }

    /// Without UIDL the headers of every listed message must be read on every poll, so only the newest `limit` are listed.
    async fn list_by_hash(
        &self,
        state: &mut State,
        session: &mut Session,
        sizes: &[u64],
        limit: usize,
        cancel: &CancellationToken,
    ) -> WireResult<(Vec<MessageSummary>, HashSet<String>, bool)> {
        if !std::mem::replace(&mut state.no_uidl_warned, true) {
            warn!(account = %self.id(), "POP3: the server does not support UIDL; messages are identified by their headers and deletion is disabled");
        }
        let first = sizes.len().saturating_sub(limit);
        let mut complete = first == 0;
        let (mut fetched, mut ids) = (vec![], HashSet::new());
        let positions: Vec<(usize, u64)> = sizes.iter().copied().enumerate().skip(first).collect();
        for &(index, size) in &positions {
            if state.oversized_positions.contains(&(index, size)) {
                // The key would come from the headers, so this message cannot be listed at all.
                complete = false;
                continue;
            }
            let headers = match self.read_headers(state, session, index, Some(size), cancel).await {
                Err(error) if is_limit(&error) => {
                    state.oversized_positions.insert((index, size));
                    return Err(self.header_limit(state, error));
                }
                other => other?,
            };
            let Some(headers) = headers else {
                complete = false;
                continue;
            };
            let hash: String = headers.hash.iter().map(|b| format!("{b:02x}")).collect();
            let mut id = format!("{HEADER_HASH_PREFIX}{hash}");
            let mut copy = 2;
            while !ids.insert(id.clone()) {
                id = format!("{HEADER_HASH_PREFIX}{hash}#{copy}");
                copy += 1;
            }
            if !state.known.contains(&id) {
                fetched.push(self.summary(id, headers.block, Some(size)));
            }
        }
        state.oversized_positions.retain(|p| positions.contains(p));
        Ok((fetched, ids, complete))
    }

    fn header_limit(&self, state: &mut State, error: WireError) -> WireError {
        state.limit_hit = true;
        warn!(account = %self.id(), "POP3: a header block exceeded the size limit; the transfer was stopped and the message is listed without headers");
        error
    }

    /// `None` when the headers cannot be read safely. A server that sends more than allowed gives a `LimitExceeded` error;
    /// the session is unusable then.
    async fn read_headers(
        &self,
        state: &mut State,
        session: &mut Session,
        index: usize,
        size: Option<u64>,
        cancel: &CancellationToken,
    ) -> WireResult<Option<Headers>> {
        let options = &self.ctx.options;
        if state.top_supported != Some(false) {
            match session.client.top(index, options.pop3_header_max_bytes, cancel).await {
                Ok(data) => {
                    if state.top_supported.is_none() {
                        state.top_supported = Some(true);
                        self.update_capabilities(state, &session.client);
                    }
                    return Ok(Some(self.parse_headers(&data)));
                }
                Err(WireError::Refused(_)) if state.top_supported.is_none() => {
                    state.top_supported = Some(false);
                    self.update_capabilities(state, &session.client);
                    info!(account = %self.id(), "POP3: the server does not support TOP; headers are read only from small messages");
                }
                Err(WireError::TooLarge) => {
                    return Err(limit_exceeded(
                        "The server sent a header block larger than the limit; the transfer was stopped.",
                    ));
                }
                Err(error) => return Err(error),
            }
        }
        let max = options.pop3_header_fallback_max_bytes;
        if max == 0 || session.client.capabilities.expires_on_retrieve || state.retr_fallback_disabled {
            return Ok(None);
        }
        let size = match size {
            Some(size) => size,
            None => session.client.size(index, cancel).await?,
        };
        if size > max {
            return Ok(None);
        }
        session.used_retrieve = true;
        match session.client.retrieve(index, max, cancel).await {
            Ok(data) => Ok(Some(self.parse_headers(&data))),
            Err(WireError::TooLarge) => {
                // The announced size was wrong, so this server cannot be trusted with the fallback again.
                state.retr_fallback_disabled = true;
                warn!(account = %self.id(), "POP3: the server sent more data than it announced; headers are no longer read with RETR");
                Err(limit_exceeded(
                    "The server sent more data than the size it announced for the message; the transfer was stopped.",
                ))
            }
            Err(error) => Err(error),
        }
    }

    fn parse_headers(&self, data: &[u8]) -> Headers {
        match HeaderBlock::parse(data) {
            Some(block) => Headers { hash: block.hash, block: Some(block) },
            None => {
                warn!(account = %self.id(), "POP3: a message has a malformed header block; it is listed without subject and sender");
                Headers { block: None, hash: Sha256::digest(data).into() }
            }
        }
    }

    /// POP3 has no read or flag state on the server: it is unknown, never "unread".
    fn summary(&self, id: String, headers: Option<HeaderBlock>, size: Option<u64>) -> MessageSummary {
        let now = self.ctx.clock.now_utc();
        let mut summary = MessageSummary::new(MessageKey::new(self.id(), id));
        summary.folder_ids = vec![INBOX.to_owned()];
        summary.size_bytes = size.and_then(|s| i64::try_from(s).ok());
        summary.received_utc = Some(now);
        if let Some(headers) = headers {
            summary.subject = metadata::clean_subject(&headers.get("Subject").unwrap_or_default());
            summary.from = headers.addresses("From").into_iter().next();
            summary.to = headers.addresses("To");
            summary.received_utc = Some(headers.received_time().unwrap_or(now));
            summary.has_attachments = headers.has_attachments();
            summary.internet_message_id = headers.get("Message-ID").and_then(|id| metadata::clean_message_id(&id));
            summary.headers = headers.select(&self.ctx.options.rule_header_names);
        }
        summary
    }

    // ------------------------------------------------------------ single messages

    fn own_uid<'a>(&self, key: &'a MessageKey) -> ProviderResult<&'a str> {
        let id = key.provider_message_id.as_str();
        if key.account_id != self.id() {
            Err(ProviderError::new(Category::Configuration, "The message belongs to a different account."))
        } else if is_valid_uid(id) {
            Ok(id)
        } else if id.starts_with(HEADER_HASH_PREFIX) {
            Err(ProviderError::new(Category::NotSupported, NO_UIDL))
        } else {
            Err(ProviderError::new(Category::NotFound, "The message identifier is not valid for this account."))
        }
    }

    async fn find(&self, session: &mut Session, uid: &str, cancel: &CancellationToken) -> WireResult<usize> {
        if !session.client.supports_uids {
            return Err(WireError::provider(Category::NotSupported, NO_UIDL));
        }
        let uids = session.client.uids(cancel).await?;
        let mut matches = uids.iter().enumerate().filter(|(_, u)| *u == uid);
        match (matches.next(), matches.next()) {
            (Some((index, _)), None) => Ok(index),
            (None, _) => Err(WireError::provider(Category::NotFound, "The message is no longer on the server.")),
            _ => Err(WireError::provider(Category::Protocol, "The server reports this identifier for several messages.")),
        }
    }

    // ------------------------------------------------------------ deletion (imap-pop3.md section 6.4)

    async fn delete(
        &self,
        state: &mut State,
        operation: &mut OperationTracker,
        cancel: &CancellationToken,
    ) -> ProviderResult<()> {
        let mut session = match self.open(state, cancel).await {
            Ok(session) => session,
            Err(WireError::Cancelled) => return Err(ProviderError::cancelled()),
            Err(error) => {
                let error = error.into_provider_error();
                operation.fail_pending(error.category, &error.message);
                return Ok(());
            }
        };
        if !session.client.supports_uids || is_gmail(&self.ctx.account) {
            operation.reject_pending(tracker::CAPABILITY_MISSING, "This server offers no safe permanent deletion (no UIDL).");
            session.end().await;
            return Ok(());
        }
        let marked = match mark(&mut session.client, operation, cancel).await {
            Ok(marked) => marked,
            // Without QUIT the server deletes nothing (RFC 1939 section 6).
            Err(error) => {
                session.client.abort().await;
                let error = error.into_provider_error();
                if error.is_cancelled() {
                    return Err(error);
                }
                let detail = format!("The session ended before QUIT; nothing was deleted. {}", error.message);
                operation.fail_pending(error.category, &detail);
                return Ok(());
            }
        };
        if marked.is_empty() {
            session.end().await;
            return Ok(());
        }
        // QUIT commits the deletion. From here on the call cannot be cancelled: the result must be reported truthfully.
        let quit = session.end().await;
        info!(account = %self.id(), count = marked.len(), ?quit, "POP3: QUIT sent after marking messages for deletion; verifying");
        self.verify(state, operation, &marked).await;
        Ok(())
    }

    async fn verify(&self, state: &mut State, operation: &mut OperationTracker, marked: &[MessageKey]) {
        if !state.login_delay.is_zero() {
            // A second sign-in is not allowed yet; the next synchronization shows the result.
            operation.postpone(
                marked,
                "VerificationDeferred",
                "Deletion was requested; the server allows the confirming login only later.",
            );
            return;
        }
        let never = CancellationToken::new();
        let remaining = self.run(state, &never, async |_, session| session.client.complete_uids(&never).await);
        match remaining.await {
            Ok(None) => {
                warn!(account = %self.id(), "POP3: the listing after the deletion is not complete; the outcome is ambiguous");
                operation.ambiguous(marked, "QUIT was sent, but the server's list of the remaining messages is not complete.");
            }
            Ok(Some(remaining)) => {
                let (present, gone): (Vec<_>, Vec<_>) =
                    marked.iter().cloned().partition(|k| remaining.contains(&k.provider_message_id));
                operation.confirm(&gone);
                operation.fail_as(&present, Category::Protocol, "The server did not delete the message (QUIT was not accepted).");
                for key in gone {
                    state.known.remove(&key.provider_message_id);
                    state.unacknowledged.remove(&key.provider_message_id);
                }
            }
            Err(error) => {
                warn!(account = %self.id(), category = ?error.category, "POP3: the deletion could not be verified; the outcome is ambiguous");
                operation.ambiguous(marked, "QUIT was sent, but whether the server deleted the message could not be verified.");
            }
        }
    }
}

/// Marks the pending messages with one `DELE` each and returns those the server accepted.
async fn mark(
    client: &mut Pop3Client,
    operation: &mut OperationTracker,
    cancel: &CancellationToken,
) -> WireResult<Vec<MessageKey>> {
    // The numbers of this session; numbers of an earlier session are never used.
    let uids = client.uids(cancel).await?;
    let (indexes, duplicates) = index_uids(uids.iter().enumerate());
    let mut marked = vec![];
    for key in operation.pending() {
        let uid = key.provider_message_id.as_str();
        let one = std::slice::from_ref(&key);
        if duplicates.contains(uid) {
            operation.fail_as(
                one,
                Category::Protocol,
                "The server reports this identifier for several messages; nothing was deleted.",
            );
            continue;
        }
        let Some(&index) = indexes.get(uid) else {
            operation.fail_as(one, Category::NotFound, "The message is no longer on the server.");
            continue;
        };
        // Exactly this number is checked once more before it is marked.
        if client.uid(index, cancel).await? != uid {
            operation.fail_as(one, Category::Protocol, "The server changed the message numbering; nothing was deleted.");
            continue;
        }
        match client.delete(index, cancel).await {
            Ok(()) => marked.push(key),
            Err(WireError::Refused(refusal)) => operation.fail_as(
                one,
                Category::Protocol,
                &format!("The server refused to delete the message: {}", safe_server_text(&refusal.text)),
            ),
            Err(error) => return Err(error),
        }
    }
    Ok(marked)
}

/// Positions by identifier; identifiers that occur more than once are only in the second set.
fn index_uids<'a>(uids: impl Iterator<Item = (usize, &'a String)>) -> (HashMap<&'a str, usize>, HashSet<&'a str>) {
    let (mut indexes, mut duplicates) = (HashMap::new(), HashSet::new());
    for (index, uid) in uids {
        if indexes.insert(uid.as_str(), index).is_some() {
            duplicates.insert(uid.as_str());
        }
    }
    indexes.retain(|uid, _| !duplicates.contains(uid));
    (indexes, duplicates)
}

/// Commits a successful listing and returns the new summaries after the earlier ones that were not acknowledged.
fn remember(state: &mut State, fetched: Vec<MessageSummary>, present: &HashSet<String>) -> Vec<MessageSummary> {
    state.known.retain(|id| present.contains(id));
    let new: HashSet<&str> = fetched.iter().map(|s| s.key.provider_message_id.as_str()).collect();
    state.unacknowledged.retain(|id, _| present.contains(id) && !new.contains(id.as_str()));
    let mut upserts: Vec<_> = state.unacknowledged.values().cloned().collect();
    for summary in &fetched {
        let id = &summary.key.provider_message_id;
        state.known.insert(id.clone());
        state.unacknowledged.insert(id.clone(), summary.clone());
    }
    upserts.extend(fetched);
    upserts
}

#[async_trait]
impl MailProvider for Pop3Provider {
    fn account_id(&self) -> AccountId {
        self.id()
    }

    fn capabilities(&self) -> Caps {
        Caps(self.capabilities.load(Ordering::Relaxed))
    }

    async fn test_connection(&self, cancel: &CancellationToken) -> ProviderResult<ConnectionTestResult> {
        let mut state = self.lock(cancel).await?;
        let error = match self.open(&mut state, cancel).await {
            Ok(session) => {
                session.end().await;
                None
            }
            Err(error) => Some(error.into_provider_error()),
        };
        if error.as_ref().is_some_and(ProviderError::is_cancelled) {
            return Err(ProviderError::cancelled());
        }
        Ok(ConnectionTestResult {
            success: error.is_none(),
            capabilities: self.capabilities(),
            error_category: error.as_ref().map(|e| e.category),
            detail: error.map(|e| e.message),
        })
    }

    /// No session is kept open between calls, so there is nothing to close, and nothing is committed.
    async fn disconnect(&self) {}

    async fn get_folders(&self, cancel: &CancellationToken) -> ProviderResult<Vec<MailFolder>> {
        if cancel.is_cancelled() {
            return Err(ProviderError::cancelled());
        }
        let (id, display_name) = (INBOX.to_owned(), "Inbox".to_owned());
        Ok(vec![MailFolder { id, display_name, role: FolderRole::Inbox, ..MailFolder::default() }])
    }

    async fn synchronize(&self, request: &SyncRequest, cancel: &CancellationToken) -> ProviderResult<SyncResult> {
        if request.folder_id.as_ref().is_some_and(|f| !f.eq_ignore_ascii_case(INBOX)) {
            return Err(ProviderError::new(Category::NotFound, "POP3 accounts have only the inbox folder."));
        }
        let started = Instant::now();
        let mut state = self.lock(cancel).await?;
        let mut attempt = 0;
        loop {
            state.limit_hit = false;
            let result =
                self.run(&mut state, cancel, async |state, session| self.list(state, session, request, cancel).await).await;
            match result {
                Ok(result) => {
                    info!(
                        account = %self.id(), kind = ?result.kind, new = result.upserts.len(),
                        total = result.complete_id_set.as_ref().map(HashSet::len),
                        elapsed_ms = started.elapsed().as_millis() as u64, "POP3: synchronized"
                    );
                    return Ok(result);
                }
                // The oversized message is remembered and listed without headers in the next session. With LOGIN-DELAY a
                // second sign-in is not allowed now: the error is reported and the next poll lists the message.
                Err(error)
                    if error.category == Category::LimitExceeded
                        && state.limit_hit
                        && attempt < MAX_HEADER_LIMIT_RETRIES
                        && state.login_delay.is_zero() =>
                {
                    attempt += 1;
                    info!(account = %self.id(), attempt, "POP3: repeating the listing in a new session after an oversized header block");
                }
                Err(error) => return Err(error),
            }
        }
    }

    async fn get_headers(&self, key: &MessageKey, cancel: &CancellationToken) -> ProviderResult<Vec<(String, String)>> {
        let uid = self.own_uid(key)?;
        let mut state = self.lock(cancel).await?;
        self.run(&mut state, cancel, async |state, session| {
            let index = self.find(session, uid, cancel).await?;
            let headers = self.read_headers(state, session, index, None, cancel).await?.ok_or_else(|| {
                limit_exceeded("The server cannot send headers separately and the message is too large to download for them.")
            })?;
            let block = headers.block.ok_or_else(|| {
                WireError::provider(Category::Protocol, "The message headers are malformed and cannot be shown.")
            })?;
            Ok(block.headers.iter().map(|h| (h.name.clone(), h.value())).collect())
        })
        .await
    }

    async fn download_raw_message(
        &self,
        key: &MessageKey,
        max_bytes: u64,
        cancel: &CancellationToken,
    ) -> ProviderResult<Vec<u8>> {
        let uid = self.own_uid(key)?;
        let mut state = self.lock(cancel).await?;
        self.run(&mut state, cancel, async |_, session| {
            if session.client.capabilities.expires_on_retrieve {
                return Err(WireError::provider(
                    Category::NotSupported,
                    "The server deletes messages after they are downloaded (EXPIRE 0), so the message is not downloaded.",
                ));
            }
            let index = self.find(session, uid, cancel).await?;
            if session.client.size(index, cancel).await? > max_bytes {
                return Err(limit_exceeded(TOO_LARGE));
            }
            // The announced size is only a claim: the limit also holds while the data arrives.
            session.used_retrieve = true;
            session.client.retrieve(index, max_bytes, cancel).await.map_err(|error| match error {
                WireError::TooLarge => limit_exceeded(
                    "The server sent more data than the size it announced for the message; the transfer was stopped.",
                ),
                other => other,
            })
        })
        .await
    }

    async fn execute(
        &self,
        request: &MessageOperationRequest,
        cancel: &CancellationToken,
    ) -> ProviderResult<MessageOperationResult> {
        let mut operation = OperationTracker::new(request);
        if operation.reject_all_if_invalid(self.id(), self.ctx.account.access_mode, self.capabilities()) {
            info!(account = %self.id(), operation = %request.operation_id, kind = ?request.kind, "POP3: operation rejected locally");
            return Ok(operation.result());
        }
        let invalid: Vec<_> = operation.pending().into_iter().filter(|k| !is_valid_uid(&k.provider_message_id)).collect();
        operation.fail(&invalid, tracker::INVALID_KEY, "The message identifier is not valid for this account.");
        if operation.has_pending() {
            let mut state = self.lock(cancel).await?;
            self.delete(&mut state, &mut operation, cancel).await?;
        }
        let result = operation.result();
        let confirmed = tracker::count(&result, OperationState::Confirmed);
        let failed = tracker::count(&result, OperationState::Failed);
        info!(
            account = %self.id(), operation = %request.operation_id, kind = ?request.kind, confirmed, failed,
            other = result.outcomes.len() - confirmed - failed, "POP3: operation finished"
        );
        Ok(result)
    }
}
