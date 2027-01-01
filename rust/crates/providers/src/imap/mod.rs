//! IMAP provider (imap-pop3.md section 5, provider-contract.md, capabilities.md section 2).
//!
//! * One connection for commands, used by one call at a time, and a second one only for IDLE, so waiting for new mail never
//!   blocks synchronization or operations.
//! * Reading opens folders with `EXAMINE` and fetches content with `BODY.PEEK`, so nothing changes on the server.
//! * Message keys are `{folder}\n{uidvalidity}\n{uid}`, cursors `{uidvalidity}:{highestmodseq}:{uidnext}`.
//! * Messages are moved with `UID MOVE`, or with UIDPLUS by `UID COPY`, `\Deleted` and `UID EXPUNGE` of exactly the copied
//!   UIDs. Without both nothing is moved or deleted. A plain `EXPUNGE` is never sent.
//! * A command that changes something is sent once. Without an answer its result is reported as unknown.
mod client;
mod ids;
mod operations;
mod parse;
mod roles;

use crate::{
    auth::ProviderContext,
    errors::{WireError, WireResult},
    metadata::{self, HeaderBlock},
    tracker::{self, OperationTracker},
};
use async_trait::async_trait;
use client::{Command, ImapClient, Selected, uid_sets, unlisted_folder};
use ids::{ImapCursor, ImapMessageId};
use mailmonitor_core::CancellationToken;
use mailmonitor_core::accounts::{AccountId, MailProtocol};
use mailmonitor_core::messages::{FolderRole, MailFolder, MessageKey, MessageSummary};
use mailmonitor_core::providers::{
    ConnectionTestResult, MailProvider, MessageOperationRequest, MessageOperationResult, OperationState,
    ProviderCapabilities as Caps, ProviderError, ProviderErrorCategory as Category, ProviderResult, SyncRequest, SyncResult,
    SyncResultKind,
};
use parse::Fetched;
use roles::{Folder, Roles, is_usable_name};
use std::collections::{HashMap, HashSet};
use std::ops::RangeInclusive;
use std::sync::Mutex as SyncMutex;
use std::sync::atomic::{AtomicI64, Ordering};
use std::time::{Duration, Instant};
use tokio::sync::{Mutex, MutexGuard};
use tracing::{debug, info, warn};

/// What every IMAP4rev1 server can do; also the estimate before the first connection.
pub const BASE_CAPABILITIES: Caps = Caps(
    Caps::FOLDERS.0
        | Caps::SERVER_READ_STATE.0
        | Caps::MARK_READ_UNREAD.0
        | Caps::FLAG_UNFLAG.0
        | Caps::HEADERS_ONLY_RETRIEVAL.0
        | Caps::RAW_MIME.0
        | Caps::EXACT_SIZE.0,
);

const NO_FOLDER: &str = "The folder does not exist on the server.";
const FOLDER_CHANGED: &str = "The folder changed on the server; a rescan is required.";
const NO_MESSAGE: &str = "The message does not exist on the server.";
const TOO_LARGE: &str = "The message exceeds the configured download size limit.";
const PUSH_DEAD: &str = "The push connection stopped responding.";
/// A server that ends IDLE by itself sooner than this does not really support it.
const MIN_IDLE: Duration = Duration::from_secs(5);
const MAX_HEADER_BLOCK: u64 = 4 * 1024 * 1024;
/// A server that reports more vanished messages at once gets a complete listing instead.
const MAX_VANISHED: u64 = 1_000_000;

fn not_found(message: &str) -> WireError {
    WireError::provider(Category::NotFound, message)
}

/// The signed-in command connection and what is known about its server.
struct Session {
    client: ImapClient,
    can_move: bool,
    uid_plus: bool,
    mod_seq: bool,
    qresync: bool,
    gmail: bool,
    inbox: Folder,
    folders: Vec<Folder>,
    roles: Roles,
}

impl Session {
    async fn open(ctx: &ProviderContext, cancel: &CancellationToken) -> WireResult<Self> {
        let resource = ctx.validate(MailProtocol::Imap)?;
        let mut client = ImapClient::open(ctx, resource.as_ref(), cancel).await?;
        let mut qresync = false;
        if client.has("QRESYNC") && client.has("ENABLE") {
            match client.run(Command::new("ENABLE QRESYNC CONDSTORE"), cancel).await {
                Ok(answer) => qresync = answer.qresync,
                // Synchronization works without it.
                Err(WireError::Refused(_)) => {}
                Err(error) => return Err(error),
            }
        }
        let mut session = Self {
            can_move: client.has("MOVE"),
            uid_plus: client.has("UIDPLUS"),
            mod_seq: client.has("CONDSTORE") || client.has("QRESYNC"),
            gmail: client.has("X-GM-EXT-1"),
            qresync,
            client,
            inbox: unlisted_folder("INBOX"),
            folders: vec![],
            roles: Roles::default(),
        };
        session.read_folders(cancel).await?;
        Ok(session)
    }

    async fn read_folders(&mut self, cancel: &CancellationToken) -> WireResult<()> {
        let mut prefix = String::new();
        if self.client.has("NAMESPACE") {
            match self.client.run(Command::new("NAMESPACE"), cancel).await {
                Ok(answer) => prefix = answer.namespace.unwrap_or_default(),
                Err(WireError::Refused(_)) => {}
                Err(error) => return Err(error),
            }
        }
        // The spelling of the server is part of the message identifiers.
        let inbox = self.client.list("", "INBOX", cancel).await?;
        if let Some(inbox) = inbox.into_iter().find(|f| f.id.eq_ignore_ascii_case("INBOX")) {
            self.inbox = Folder { selectable: true, ..inbox };
        }
        let mut marked = vec![];
        if self.client.has("SPECIAL-USE") {
            match self.client.list("(SPECIAL-USE) ", "*", cancel).await {
                Ok(folders) => marked = folders,
                Err(WireError::Refused(_)) => {}
                Err(error) => return Err(error),
            }
        }
        marked.retain(|f| is_usable_name(&f.id));
        let mut folders = self.client.list("", &format!("{prefix}*"), cancel).await?;
        folders.retain(|f| is_usable_name(&f.id));
        match folders.iter_mut().find(|f| f.id.eq_ignore_ascii_case(&self.inbox.id)) {
            Some(listed) => listed.id = self.inbox.id.clone(),
            None => folders.insert(0, self.inbox.clone()),
        }
        self.roles = Roles::resolve(&self.inbox.id, &folders, &marked);
        self.folders = folders;
        Ok(())
    }

    fn archive(&self) -> Option<&str> {
        self.roles.get(FolderRole::Archive).or_else(|| self.roles.get(FolderRole::All).filter(|_| self.gmail))
    }

    fn capabilities(&self) -> Caps {
        let mut capabilities = BASE_CAPABILITIES;
        let mut add = |condition: bool, capability: Caps| {
            if condition {
                capabilities |= capability;
            }
        };
        let moves = self.can_move || self.uid_plus;
        add(moves, Caps::MOVE_TO_FOLDER);
        add(moves && self.roles.get(FolderRole::Trash).is_some(), Caps::MOVE_TO_TRASH | Caps::RESTORE_FROM_TRASH);
        add(moves && self.archive().is_some(), Caps::ARCHIVE);
        add(moves && self.roles.get(FolderRole::Junk).is_some(), Caps::REPORT_SPAM);
        // Gmail deletes permanently only in its Trash (ADR 0007), so the messages must get there first.
        let deletes = !self.gmail || (self.can_move && self.roles.get(FolderRole::Trash).is_some());
        add(self.uid_plus && deletes, Caps::PERMANENT_DELETE);
        add(self.mod_seq, Caps::INCREMENTAL_SYNC);
        add(self.qresync, Caps::REPORTS_DELETIONS);
        add(self.client.has("IDLE"), Caps::PUSH_NOTIFICATIONS);
        capabilities
    }

    async fn folder(&mut self, id: Option<&str>, cancel: &CancellationToken) -> WireResult<Folder> {
        let Some(id) = id else { return Ok(self.inbox.clone()) };
        if !is_usable_name(id) {
            return Err(not_found(NO_FOLDER));
        }
        if id.eq_ignore_ascii_case(&self.inbox.id) {
            return Ok(self.inbox.clone());
        }
        if let Some(folder) = self.folders.iter().find(|f| f.id == id) {
            return Ok(folder.clone());
        }
        let folder = find_folder(&mut self.client, id, cancel).await?;
        self.folders.push(folder.clone());
        Ok(folder)
    }

    /// Opens the folder of a message read-only.
    async fn open_for(&mut self, id: &ImapMessageId, cancel: &CancellationToken) -> WireResult<()> {
        let folder = self.folder(Some(&id.folder), cancel).await?;
        let (selected, _) = self.client.select(&folder, false, None, cancel).await?;
        if selected.validity == id.validity { Ok(()) } else { Err(not_found(FOLDER_CHANGED)) }
    }

    /// Fetches `items` of a single message.
    async fn fetch_one(&mut self, uid: u32, items: &str, max: Option<u64>, cancel: &CancellationToken) -> WireResult<Fetched> {
        let (mut messages, unreadable) = self.client.fetch(&uid.to_string(), items, max, cancel).await?;
        match messages.remove(&uid) {
            Some(message) => Ok(message),
            None if unreadable => Err(WireError::Garbage),
            None => Err(not_found(NO_MESSAGE)),
        }
    }
}

async fn find_folder(client: &mut ImapClient, id: &str, cancel: &CancellationToken) -> WireResult<Folder> {
    let found = client.list("", &unlisted_folder(id).wire, cancel).await?;
    found.into_iter().find(|f| f.id == id).ok_or_else(|| not_found(NO_FOLDER))
}

/// Flags seen by this instance, only for servers without CONDSTORE.
#[derive(Default)]
struct FlagWindow {
    validity: u32,
    flags: HashMap<u32, (bool, bool)>,
}
type FlagWindows = HashMap<String, FlagWindow>;

#[derive(Default)]
struct State {
    session: Option<Session>,
    windows: FlagWindows,
}

struct IdleConnection {
    client: ImapClient,
    folder: Option<String>,
    /// Value of [`ImapClient::changes`] the caller already knows about.
    seen: u64,
}

/// Runs a reading action with the open session; after a lost connection it is repeated on a new one, within the configured
/// limit. A macro, because the compiler cannot prove yet that the future of a borrowing `AsyncFn` is `Send`.
macro_rules! read {
    ($provider:ident, $cancel:ident, |$session:ident, $windows:ident| $action:block) => {{
        let mut state = lock(&$provider.state, $cancel).await?;
        let mut attempt = 0;
        loop {
            let mut open = $provider.take_session(&mut state, $cancel).await?;
            let result: WireResult<_> = {
                let ($session, $windows) = (&mut open, &mut state.windows);
                async move { $action }.await
            };
            if open.client.is_usable() {
                state.session = Some(open);
            }
            match result {
                Err(error) if $provider.reconnects(&error, attempt) => {
                    state.session = None;
                    attempt += 1;
                }
                other => break other.map_err(WireError::into_provider_error),
            }
        }
    }};
}

pub struct ImapProvider {
    ctx: ProviderContext,
    capabilities: AtomicI64,
    state: Mutex<State>,
    idle: Mutex<Option<IdleConnection>>,
    /// Ends running waits at a disconnect; replaced afterwards.
    stop_waiting: SyncMutex<CancellationToken>,
}

async fn lock<'a, T>(mutex: &'a Mutex<T>, cancel: &CancellationToken) -> ProviderResult<MutexGuard<'a, T>> {
    tokio::select! {
        biased;
        _ = cancel.cancelled() => Err(ProviderError::cancelled()),
        guard = mutex.lock() => Ok(guard),
    }
}

impl ImapProvider {
    pub(crate) fn new(ctx: ProviderContext) -> Self {
        Self {
            ctx,
            capabilities: AtomicI64::new(BASE_CAPABILITIES.0),
            state: Mutex::default(),
            idle: Mutex::default(),
            stop_waiting: SyncMutex::default(),
        }
    }

    fn id(&self) -> AccountId {
        self.ctx.id()
    }

    fn update_capabilities(&self, session: &Session) {
        self.capabilities.store(session.capabilities().0, Ordering::Relaxed);
    }

    /// Takes the open session out of the state or opens a new one. The caller puts it back only when it is still usable, so
    /// an abandoned call can never leave a half-used connection behind.
    async fn take_session(&self, state: &mut State, cancel: &CancellationToken) -> WireResult<Session> {
        if let Some(session) = state.session.take().filter(|s| s.client.is_usable()) {
            return Ok(session);
        }
        let session = Session::open(&self.ctx, cancel).await?;
        self.update_capabilities(&session);
        info!(
            account = %self.id(), server = session.client.capability_names().join(" "), capabilities = session.capabilities().0,
            roles = ?session.roles.names(), "IMAP: session established"
        );
        Ok(session)
    }

    /// Whether a reading call that failed is repeated on a new connection.
    fn reconnects(&self, error: &WireError, attempt: u32) -> bool {
        // An answer over the size limit would only be too large again.
        let again = error.is_connection_loss()
            && !matches!(error, WireError::TooLarge)
            && attempt < self.ctx.options.max_reconnect_attempts;
        if again {
            info!(account = %self.id(), attempt = attempt + 1, "IMAP: connection lost; reconnecting");
        }
        again
    }

    /// A session that just answered `NOOP`. Nothing that changes the server was sent yet, so connecting again is safe.
    async fn take_live_session(&self, state: &mut State, cancel: &CancellationToken) -> WireResult<Session> {
        let mut attempt = 0;
        loop {
            let mut session = self.take_session(state, cancel).await?;
            match session.client.noop(cancel).await {
                Ok(()) => return Ok(session),
                Err(error) if self.reconnects(&error, attempt) => attempt += 1,
                Err(error) => return Err(error),
            }
        }
    }

    fn own_id(&self, key: &MessageKey) -> ProviderResult<ImapMessageId> {
        if key.account_id != self.id() {
            return Err(ProviderError::new(Category::Configuration, "The message belongs to a different account."));
        }
        ImapMessageId::parse(&key.provider_message_id)
            .ok_or_else(|| ProviderError::new(Category::NotFound, "The message identifier is not valid for this account."))
    }

    async fn connect_test(&self, state: &mut State, cancel: &CancellationToken) -> WireResult<()> {
        if let Some(session) = state.session.take() {
            session.client.logout().await;
        }
        let mut session = self.take_session(state, cancel).await?;
        let inbox = session.inbox.clone();
        session.client.select(&inbox, false, None, cancel).await?;
        state.session = Some(session);
        Ok(())
    }

    // ------------------------------------------------------------ synchronization

    async fn sync(
        &self,
        session: &mut Session,
        windows: &mut FlagWindows,
        request: &SyncRequest,
        cursor: Option<&ImapCursor>,
        cancel: &CancellationToken,
    ) -> WireResult<SyncResult> {
        let folder = session.folder(request.folder_id.as_deref(), cancel).await?;
        let known = cursor
            .filter(|c| session.qresync && c.mod_seq > 0 && c.uid_next > 1)
            .map(|c| (c.validity, c.mod_seq, c.uid_next - 1));
        let (selected, vanished) = session.client.select(&folder, false, known, cancel).await?;
        if selected.validity == 0 {
            return Err(WireError::provider(Category::Protocol, "The server did not report UIDVALIDITY for the folder."));
        }
        let mut result = match cursor {
            Some(old) if old.validity != selected.validity => {
                warn!(account = %self.id(), old = old.validity, new = selected.validity, "IMAP: UIDVALIDITY changed; a full resynchronization follows");
                windows.remove(&selected.id);
                SyncResult::new(SyncResultKind::CursorInvalid)
            }
            _ => {
                let run = Run {
                    provider: self,
                    mod_seq: if session.mod_seq { selected.mod_seq } else { 0 },
                    session,
                    folder: selected,
                    limit: request.initial_message_limit.max(1),
                    cancel,
                };
                match cursor {
                    None => run.initial(windows).await?,
                    Some(cursor) => match vanished_uids(&vanished, cursor.uid_next) {
                        Some(vanished) if known.is_some() && run.mod_seq > 0 => run.quick(cursor, vanished).await?,
                        _ => run.snapshot(cursor, windows).await?,
                    },
                }
            }
        };
        result.folder_id = request.folder_id.clone();
        Ok(result)
    }

    // ------------------------------------------------------------ push

    async fn wait(&self, folder_id: Option<&str>, max_wait: Duration, cancel: &CancellationToken) -> ProviderResult<bool> {
        let mut idle = lock(&self.idle, cancel).await?;
        // Taken out, so that an abandoned wait closes the connection.
        let mut connection = match idle.take().filter(|c| c.client.is_usable()) {
            Some(connection) => connection,
            None => {
                let resource = self.ctx.validate(MailProtocol::Imap)?;
                let client = ImapClient::open(&self.ctx, resource.as_ref(), cancel).await?;
                IdleConnection { client, folder: None, seen: 0 }
            }
        };
        let result = self.wait_on(&mut connection, folder_id, max_wait, cancel).await;
        if connection.client.is_usable() && matches!(result, Ok(_) | Err(WireError::Cancelled)) {
            *idle = Some(connection);
        }
        result.map_err(|error| match error {
            WireError::Timeout => {
                warn!(account = %self.id(), "IMAP: the push connection did not respond in time and was closed");
                ProviderError::new(Category::Network, PUSH_DEAD)
            }
            other => other.into_provider_error(),
        })
    }

    async fn wait_on(
        &self,
        connection: &mut IdleConnection,
        folder_id: Option<&str>,
        max_wait: Duration,
        cancel: &CancellationToken,
    ) -> WireResult<bool> {
        let client = &mut connection.client;
        let id = folder_id.filter(|f| !f.eq_ignore_ascii_case("INBOX")).unwrap_or("INBOX");
        if connection.folder.as_deref() != Some(id) {
            connection.folder = None;
            if !is_usable_name(id) {
                return Err(not_found(NO_FOLDER));
            }
            let folder = if id == "INBOX" { unlisted_folder(id) } else { find_folder(client, id, cancel).await? };
            client.select(&folder, false, None, cancel).await?;
            connection.folder = Some(id.to_owned());
            connection.seen = client.changes;
        }
        if !client.has("IDLE") {
            return Ok(false);
        }
        let deadline = tokio::time::Instant::now() + max_wait;
        // Changes that arrived while no IDLE was running come with the next command.
        client.noop(cancel).await?;
        let refresh = self.ctx.options.effective_idle_refresh();
        while client.changes == connection.seen {
            let remaining = deadline.saturating_duration_since(tokio::time::Instant::now());
            if remaining.is_zero() {
                return Ok(false);
            }
            let round = remaining.min(refresh);
            debug!(account = %self.id(), seconds = round.as_secs(), "IMAP: waiting for push notifications");
            let started = tokio::time::Instant::now();
            let changed = client.idle(round, self.ctx.options.idle_watchdog_grace, cancel).await?;
            if !changed && started.elapsed() < round.min(MIN_IDLE) {
                // Sending IDLE again at once would be polling without a pause.
                return Err(WireError::provider(Category::Protocol, "The server ended the wait for push notifications at once."));
            }
        }
        connection.seen = client.changes;
        debug!(account = %self.id(), "IMAP: the server reported changes");
        Ok(true)
    }
}

/// The vanished UIDs the cursor covers; `None` when there are implausibly many.
fn vanished_uids(ranges: &[RangeInclusive<u32>], uid_next: u32) -> Option<HashSet<u32>> {
    let known: Vec<_> = ranges.iter().map(|r| *r.start()..=(*r.end()).min(uid_next.saturating_sub(1))).collect();
    let total: u64 = known.iter().filter(|r| !r.is_empty()).map(|r| u64::from(r.end() - r.start()) + 1).sum();
    (total <= MAX_VANISHED).then(|| known.into_iter().flatten().collect())
}

/// One synchronization step in an open folder.
struct Run<'a> {
    provider: &'a ImapProvider,
    session: &'a mut Session,
    folder: Selected,
    mod_seq: u64,
    limit: usize,
    cancel: &'a CancellationToken,
}

impl Run<'_> {
    async fn initial(mut self, windows: &mut FlagWindows) -> WireResult<SyncResult> {
        let all = self.session.client.search("ALL", self.cancel).await?;
        let upserts = self.summaries(&all[all.len().saturating_sub(self.limit)..]).await?;
        let window = self.window(windows, true);
        remember(window, &upserts);
        // The complete set matters although headers were read only for the newest messages: it removes messages cached under
        // an earlier UIDVALIDITY.
        let mut result = SyncResult::new(SyncResultKind::CompleteSnapshot);
        result.upserts = upserts;
        result.next_cursor = Some(self.cursor(self.next_uid(&all, 1)));
        result.complete_id_set = Some(self.keys(&all));
        Ok(result)
    }

    async fn snapshot(mut self, cursor: &ImapCursor, windows: &mut FlagWindows) -> WireResult<SyncResult> {
        let all = self.session.client.search("ALL", self.cancel).await?;
        let (known, new) = all.split_at(all.partition_point(|u| *u < cursor.uid_next));
        let page = &new[..new.len().min(self.limit)];
        let has_more = page.len() < new.len();
        let mut upserts = vec![];
        if self.mod_seq > 0 && cursor.mod_seq > 0 {
            if self.mod_seq != cursor.mod_seq && cursor.uid_next > 1 {
                upserts = self.changed_since(cursor).await?;
            }
        } else {
            // Compares the flags of the newest known messages with those this instance saw before. After a restart nothing is
            // known and these messages are read again once.
            let tail = &known[known.len().saturating_sub(self.limit)..];
            let mut changed = vec![];
            for batch in tail.chunks(self.provider.ctx.options.fetch_batch_size) {
                for (set, members) in uid_sets(batch) {
                    let (messages, _) = self.session.client.fetch(&set, "(UID FLAGS)", None, self.cancel).await?;
                    let window = self.window(windows, false);
                    changed.extend(members.into_iter().filter(|uid| {
                        messages.get(uid).is_some_and(|m| window.flags.get(uid) != Some(&m.flags.unwrap_or_default()))
                    }));
                }
            }
            upserts = self.summaries(&changed).await?;
        }
        upserts.extend(self.summaries(page).await?);
        let window = self.window(windows, false);
        remember(window, &upserts);
        window.flags.retain(|uid, _| all.binary_search(uid).is_ok());

        let mut result = SyncResult::new(SyncResultKind::CompleteSnapshot);
        result.upserts = upserts;
        result.next_cursor = Some(self.cursor(match page.last() {
            Some(last) if has_more => last.saturating_add(1),
            _ => self.next_uid(&all, cursor.uid_next),
        }));
        result.complete_id_set = Some(self.keys(&all));
        result.has_more = has_more;
        Ok(result)
    }

    /// QRESYNC: the server told which messages vanished, so the complete list is not needed.
    async fn quick(mut self, cursor: &ImapCursor, vanished: HashSet<u32>) -> WireResult<SyncResult> {
        let mut upserts = vec![];
        if self.mod_seq != cursor.mod_seq {
            upserts = self.changed_since(cursor).await?;
        }
        let mut new = self.session.client.search(&format!("UID {}:*", cursor.uid_next), self.cancel).await?;
        // `n:*` always contains the last message, also when its UID is lower.
        new.retain(|u| *u >= cursor.uid_next);
        let page = &new[..new.len().min(self.limit)];
        let has_more = page.len() < new.len();
        upserts.extend(self.summaries(page).await?);
        let gone: HashSet<String> = vanished.iter().map(|uid| self.key(*uid)).collect();
        upserts.retain(|s| !gone.contains(&s.key.provider_message_id));

        let mut result = SyncResult::new(SyncResultKind::Incremental);
        result.upserts = upserts;
        result.next_cursor = Some(self.cursor(match page.last() {
            Some(last) if has_more => last.saturating_add(1),
            _ => self.next_uid(page, cursor.uid_next),
        }));
        let account = self.provider.id();
        result.removed = gone.into_iter().map(|id| MessageKey { account_id: account, provider_message_id: id }).collect();
        result.has_more = has_more;
        Ok(result)
    }

    fn key(&self, uid: u32) -> String {
        ImapMessageId::format(&self.folder.id, self.folder.validity, uid)
    }
    fn keys(&self, uids: &[u32]) -> HashSet<String> {
        uids.iter().map(|uid| self.key(*uid)).collect()
    }
    fn cursor(&self, uid_next: u32) -> String {
        ImapCursor { validity: self.folder.validity, mod_seq: self.mod_seq, uid_next }.format()
    }
    fn next_uid(&self, uids: &[u32], known: u32) -> u32 {
        let from_messages = uids.last().map_or(1, |u| u.saturating_add(1));
        self.folder.uid_next.unwrap_or(0).max(from_messages).max(known)
    }

    fn window<'w>(&self, windows: &'w mut FlagWindows, reset: bool) -> &'w mut FlagWindow {
        let window = windows.entry(self.folder.id.clone()).or_default();
        if reset || window.validity != self.folder.validity {
            *window = FlagWindow { validity: self.folder.validity, flags: HashMap::new() };
        }
        window
    }

    /// `names` are the header fields to read.
    fn items(names: &[String], structure: bool) -> String {
        let headers = if names.is_empty() { String::new() } else { format!(" BODY.PEEK[HEADER.FIELDS ({})]", names.join(" ")) };
        let structure = if structure { " ENVELOPE BODYSTRUCTURE" } else { "" };
        format!("UID FLAGS INTERNALDATE RFC822.SIZE{structure}{headers}")
    }

    async fn changed_since(&mut self, cursor: &ImapCursor) -> WireResult<Vec<MessageSummary>> {
        let set = format!("1:{}", cursor.uid_next - 1);
        let since = format!("(CHANGEDSINCE {})", cursor.mod_seq);
        let items = Self::items(&self.provider.ctx.options.rule_header_names, true);
        let client = &mut self.session.client;
        let (mut messages, unreadable) = client.fetch(&set, &format!("({items}) {since}"), None, self.cancel).await?;
        let mut incomplete: Vec<u32> = messages.values().filter(|m| m.envelope.is_none()).map(|m| m.uid).collect();
        if unreadable {
            let (all, _) = client.fetch(&set, &format!("(UID FLAGS) {since}"), None, self.cancel).await?;
            incomplete.extend(all.into_keys().filter(|uid| !messages.contains_key(uid)));
            incomplete.sort_unstable();
        }
        messages.retain(|uid, m| m.envelope.is_some() && *uid < cursor.uid_next);
        incomplete.retain(|uid| *uid < cursor.uid_next);
        let mut result: Vec<_> = messages.into_values().map(|m| self.summary(m)).collect();
        result.extend(self.summaries(&incomplete).await?);
        Ok(result)
    }

    async fn summaries(&mut self, uids: &[u32]) -> WireResult<Vec<MessageSummary>> {
        let mut result = Vec::with_capacity(uids.len());
        let names = &self.provider.ctx.options.rule_header_names;
        let items = format!("({})", Self::items(names, true));
        for (set, members) in uids.chunks(self.provider.ctx.options.fetch_batch_size).flat_map(uid_sets) {
            let (mut messages, unreadable) = self.session.client.fetch(&set, &items, None, self.cancel).await?;
            // An envelope the parser does not understand is missing from the result.
            if unreadable || messages.values().any(|m| m.envelope.is_none()) {
                self.read_headers_instead(&members, &mut messages).await?;
            }
            result.extend(members.iter().filter_map(|uid| messages.remove(uid)).map(|m| self.summary(m)));
        }
        Ok(result)
    }

    /// Some servers send an envelope or body structure that breaks the grammar. Their messages are read from the headers.
    async fn read_headers_instead(
        &mut self,
        members: &[u32],
        messages: &mut std::collections::BTreeMap<u32, Fetched>,
    ) -> WireResult<()> {
        let missing: Vec<u32> =
            members.iter().copied().filter(|uid| messages.get(uid).is_none_or(|m| m.envelope.is_none())).collect();
        let mut names = self.provider.ctx.options.rule_header_names.clone();
        for name in ["From", "To", "Subject", "Date", "Message-ID", "Content-Type"] {
            if !names.iter().any(|n| n.eq_ignore_ascii_case(name)) {
                names.push(name.to_owned());
            }
        }
        let items = format!("({})", Self::items(&names, false));
        let mut unread = 0;
        for (set, wanted) in uid_sets(&missing) {
            let (mut found, unreadable) = self.session.client.fetch(&set, &items, None, self.cancel).await?;
            for uid in wanted {
                match found.remove(&uid) {
                    Some(message) => {
                        messages.insert(uid, message);
                    }
                    None if unreadable => unread += 1,
                    None => {}
                }
            }
        }
        if unread > 0 {
            warn!(account = %self.provider.id(), count = unread, "IMAP: messages could not be read and are skipped");
        }
        Ok(())
    }

    fn summary(&self, message: Fetched) -> MessageSummary {
        let headers = message.headers.as_ref();
        let envelope = message.envelope.unwrap_or_else(|| {
            let get = |name: &str| headers.and_then(|h| h.get(name));
            let people = |name: &str| headers.map(|h| h.addresses(name)).unwrap_or_default();
            parse::EnvelopeData {
                subject: metadata::clean_subject(&get("Subject").unwrap_or_default()),
                from: people("From").into_iter().next(),
                to: people("To"),
                date: get("Date").and_then(|d| metadata::parse_date(&d)),
                message_id: get("Message-ID").and_then(|id| metadata::clean_message_id(&id)),
            }
        });
        MessageSummary {
            key: MessageKey { account_id: self.provider.id(), provider_message_id: self.key(message.uid) },
            folder_ids: vec![self.folder.id.clone()],
            subject: envelope.subject,
            from: envelope.from,
            to: envelope.to,
            received_utc: message.internal_date.or(envelope.date).or_else(|| Some(self.provider.ctx.clock.now_utc())),
            size_bytes: message.size.map(i64::from),
            size_is_approximate: false,
            is_read: message.flags.map(|f| f.0),
            is_flagged: message.flags.map(|f| f.1),
            has_attachments: message.has_attachments.or_else(|| headers.and_then(HeaderBlock::has_attachments)),
            internet_message_id: envelope.message_id,
            headers: headers.map(|h| h.select(&self.provider.ctx.options.rule_header_names)).unwrap_or_default(),
        }
    }
}

fn remember(window: &mut FlagWindow, summaries: &[MessageSummary]) {
    for summary in summaries {
        if let Some(id) = ImapMessageId::parse(&summary.key.provider_message_id) {
            window.flags.insert(id.uid, (summary.is_read == Some(true), summary.is_flagged == Some(true)));
        }
    }
}

#[async_trait]
impl MailProvider for ImapProvider {
    fn account_id(&self) -> AccountId {
        self.id()
    }

    fn capabilities(&self) -> Caps {
        Caps(self.capabilities.load(Ordering::Relaxed))
    }

    /// Always uses a new connection, so it proves the current settings and credentials.
    async fn test_connection(&self, cancel: &CancellationToken) -> ProviderResult<ConnectionTestResult> {
        let mut state = lock(&self.state, cancel).await?;
        let error = self.connect_test(&mut state, cancel).await.err().map(WireError::into_provider_error);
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

    async fn disconnect(&self) {
        {
            let mut stop = self.stop_waiting.lock().unwrap_or_else(|p| p.into_inner());
            std::mem::take(&mut *stop).cancel();
        }
        let session = self.state.lock().await.session.take();
        if let Some(session) = session {
            session.client.logout().await;
        }
        let idle = self.idle.lock().await.take();
        if let Some(idle) = idle {
            idle.client.logout().await;
        }
    }

    async fn get_folders(&self, cancel: &CancellationToken) -> ProviderResult<Vec<MailFolder>> {
        read!(self, cancel, |session, _windows| {
            session.read_folders(cancel).await?;
            self.update_capabilities(session);
            Ok(session.folders.iter().map(|f| session.roles.to_mail_folder(f)).collect())
        })
    }

    async fn synchronize(&self, request: &SyncRequest, cancel: &CancellationToken) -> ProviderResult<SyncResult> {
        let cursor = match request.cursor.as_deref().map(ImapCursor::parse) {
            Some(None) => {
                warn!(account = %self.id(), "IMAP: the stored synchronization cursor is unreadable; a full resynchronization follows");
                let mut result = SyncResult::new(SyncResultKind::CursorInvalid);
                result.folder_id = request.folder_id.clone();
                return Ok(result);
            }
            Some(cursor) => cursor,
            None => None,
        };
        let started = Instant::now();
        let (this, wanted) = (self, cursor.as_ref());
        let result = read!(this, cancel, |session, windows| { this.sync(session, windows, request, wanted, cancel).await })?;
        info!(
            account = %self.id(), kind = ?result.kind, upserts = result.upserts.len(), removed = result.removed.len(),
            total = result.complete_id_set.as_ref().map(HashSet::len), more = result.has_more,
            elapsed_ms = started.elapsed().as_millis() as u64, "IMAP: synchronized"
        );
        Ok(result)
    }

    async fn get_headers(&self, key: &MessageKey, cancel: &CancellationToken) -> ProviderResult<Vec<(String, String)>> {
        let id = &self.own_id(key)?;
        read!(self, cancel, |session, _windows| {
            session.open_for(id, cancel).await?;
            let message = session.fetch_one(id.uid, "(UID BODY.PEEK[HEADER])", Some(MAX_HEADER_BLOCK), cancel).await?;
            let raw = message.header_block.ok_or_else(|| not_found(NO_MESSAGE))?;
            let block = HeaderBlock::parse(&raw)
                .ok_or_else(|| WireError::provider(Category::Protocol, "The server sent malformed data."))?;
            Ok(block.headers.iter().map(|h| (h.name.clone(), h.value())).collect())
        })
    }

    async fn download_raw_message(
        &self,
        key: &MessageKey,
        max_bytes: u64,
        cancel: &CancellationToken,
    ) -> ProviderResult<Vec<u8>> {
        let id = &self.own_id(key)?;
        let too_large = &|| WireError::provider(Category::LimitExceeded, TOO_LARGE);
        read!(self, cancel, |session, _windows| {
            session.open_for(id, cancel).await?;
            let size = session.fetch_one(id.uid, "(UID RFC822.SIZE)", None, cancel).await?.size;
            if size.is_some_and(|s| u64::from(s) > max_bytes) {
                return Err(too_large());
            }
            // One byte more than allowed: a server that announced a wrong size is noticed without reading everything.
            let count = max_bytes.saturating_add(1).min(u32::MAX.into());
            let items = format!("(UID BODY.PEEK[]<0.{count}>)");
            let message = session.fetch_one(id.uid, &items, Some(max_bytes), cancel).await.map_err(|error| match error {
                WireError::TooLarge => too_large(),
                other => other,
            })?;
            let body = message.body.ok_or_else(|| not_found(NO_MESSAGE))?;
            if body.len() as u64 > max_bytes { Err(too_large()) } else { Ok(body) }
        })
    }

    async fn execute(
        &self,
        request: &MessageOperationRequest,
        cancel: &CancellationToken,
    ) -> ProviderResult<MessageOperationResult> {
        let mut operation = OperationTracker::new(request);
        if operation.reject_all_if_invalid(self.id(), self.ctx.account.access_mode, self.capabilities()) {
            info!(account = %self.id(), operation = %request.operation_id, kind = ?request.kind, "IMAP: operation rejected locally");
            return Ok(operation.result());
        }
        let mut state = lock(&self.state, cancel).await?;
        self.run_operation(&mut state, &mut operation, cancel).await?;
        let result = operation.result();
        info!(
            account = %self.id(), operation = %request.operation_id, kind = ?request.kind,
            confirmed = tracker::count(&result, OperationState::Confirmed), failed = tracker::count(&result, OperationState::Failed),
            ambiguous = tracker::count(&result, OperationState::Ambiguous), "IMAP: operation finished"
        );
        Ok(result)
    }

    async fn wait_for_changes(
        &self,
        folder_id: Option<&str>,
        max_wait: Duration,
        cancel: &CancellationToken,
    ) -> ProviderResult<bool> {
        if max_wait.is_zero() || !self.capabilities().has(Caps::PUSH_NOTIFICATIONS) {
            return Ok(false);
        }
        let stop = self.stop_waiting.lock().unwrap_or_else(|p| p.into_inner()).clone();
        let both = cancel.child_token();
        let work = self.wait(folder_id, max_wait, &both);
        tokio::pin!(work);
        tokio::select! {
            result = &mut work => return result,
            _ = stop.cancelled() => both.cancel(),
        }
        work.await
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn vanished_messages_are_limited_to_known_ones() {
        assert_eq!(vanished_uids(&[2..=4, 9..=12], 10), Some(HashSet::from([2, 3, 4, 9])));
        assert_eq!(vanished_uids(&[20..=40, 50..=60], 10), Some(HashSet::new()));
        assert_eq!(vanished_uids(&[1..=9, 20..=u32::MAX], u32::MAX), None);
    }
}
