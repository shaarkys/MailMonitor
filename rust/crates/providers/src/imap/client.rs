//! One IMAP connection: framing with size limits, commands, sign-in and IDLE.
//!
//! `usable` is false while a command runs. A call that fails or is dropped in the middle leaves it false, so the connection is
//! never used again in an unknown state.
use super::parse::{Data, Fetched, Status, StatusLine, literal_length, parse_data, parse_status, split_words};
use super::roles::{Folder, encode_name};
use crate::{
    auth::{self, Credentials, ProviderContext},
    errors::{Refusal, WireError, WireResult},
    net::Transport,
    sasl::Sasl,
};
use base64::{Engine, engine::general_purpose::STANDARD};
use mailmonitor_core::CancellationToken;
use mailmonitor_core::accounts::TransportSecurity;
use mailmonitor_core::authentication::OAuthResource;
use mailmonitor_core::providers::ProviderErrorCategory as Category;
use std::collections::{BTreeMap, HashSet};
use std::ops::RangeInclusive;
use std::time::Duration;
use tracing::info;
use zeroize::Zeroizing;

/// Largest single response and largest answer to one command, everything the server sends on its own included.
const MAX_RESPONSE: usize = 64 * 1024 * 1024;
const MAX_ANSWER: usize = 256 * 1024 * 1024;
/// Before the sign-in only short answers are plausible.
const MAX_GREETING: usize = 64 * 1024;
const MAX_SIGN_IN: usize = 256 * 1024;
/// All responses while the server is expected to answer with `+`, and all responses during one IDLE.
const MAX_INTERJECTIONS: usize = 4 * 1024 * 1024;
/// Entries kept from one answer. A tiny response takes much more memory than it has bytes.
const MAX_LINES: usize = 1000;
const MAX_FOLDERS: usize = 100_000;
const MAX_ITEMS: usize = 1_000_000;
const MAX_UIDS: usize = 16_000_000;
const MAX_SASL_ROUNDS: usize = 8;
/// How long the server may take to answer `DONE` after a cancellation.
const CANCEL_GRACE: Duration = Duration::from_secs(10);

/// A command in the pieces that are sent one after another: each but the last ends with the announcement of a literal, and the
/// server must agree before the next piece is sent.
pub struct Command(Vec<Zeroizing<Vec<u8>>>);

impl Command {
    pub fn new(text: &str) -> Self {
        Self(vec![Zeroizing::new(text.as_bytes().to_vec())])
    }

    pub fn raw(mut self, text: &str) -> Self {
        self.push(text.as_bytes());
        self
    }

    /// Quoted when possible, otherwise a literal. Nothing in `value` can end the argument or start another command.
    pub fn string(mut self, value: &str) -> Self {
        if value.len() <= 1000 && value.bytes().all(|b| (b' '..=b'~').contains(&b)) {
            let mut quoted = Zeroizing::new(Vec::with_capacity(2 * value.len() + 2));
            quoted.push(b'"');
            for byte in value.bytes() {
                if matches!(byte, b'"' | b'\\') {
                    quoted.push(b'\\');
                }
                quoted.push(byte);
            }
            quoted.push(b'"');
            self.push(&quoted);
        } else {
            self.push(format!("{{{}}}\r\n", value.len()).as_bytes());
            self.0.push(Zeroizing::new(value.as_bytes().to_vec()));
        }
        self
    }

    fn push(&mut self, data: &[u8]) {
        if let Some(last) = self.0.last_mut() {
            // A new buffer, so that no copy of a password stays in memory after the old one grew.
            let mut joined = Vec::with_capacity(last.len() + data.len());
            joined.extend_from_slice(last);
            joined.extend_from_slice(data);
            *last = Zeroizing::new(joined);
        }
    }
}

/// What the untagged responses of one command contained.
#[derive(Default)]
pub struct Answer {
    pub search: Option<Vec<u32>>,
    pub folders: Vec<Folder>,
    pub messages: BTreeMap<u32, Fetched>,
    pub vanished: Vec<RangeInclusive<u32>>,
    pub namespace: Option<String>,
    pub qresync: bool,
    /// Status lines: untagged ones with a response code and at the end the tagged one.
    pub lines: Vec<StatusLine>,
    pub unreadable: Vec<&'static str>,
}

impl Answer {
    pub fn code(&self, name: &str) -> Option<&str> {
        self.lines.iter().rev().find_map(|l| l.code(name))
    }
    fn is_too_long(&self) -> bool {
        self.lines.len() > MAX_LINES
            || self.folders.len() > MAX_FOLDERS
            || self.messages.len() + self.vanished.len() + self.unreadable.len() > MAX_ITEMS
            || self.search.as_ref().is_some_and(|uids| uids.len() > MAX_UIDS)
    }
    fn number<T: std::str::FromStr>(&self, name: &str) -> Option<T> {
        self.code(name)?.trim().parse().ok()
    }
}

/// State of the open folder.
#[derive(Clone, Debug, Default)]
pub struct Selected {
    pub id: String,
    pub validity: u32,
    pub uid_next: Option<u32>,
    pub mod_seq: u64,
    pub read_only: bool,
}

pub struct ImapClient {
    transport: Transport,
    scan: Scan,
    capabilities: HashSet<String>,
    next_tag: u32,
    usable: bool,
    /// Before it the limits are small.
    signed_in: bool,
    /// How many bytes of responses are still accepted, see [`Self::allow`].
    budget: usize,
    /// Number of messages in the open folder.
    exists: u32,
    /// Counts every report of a changed folder: new and removed messages and changed flags.
    pub changes: u64,
    alerts: Vec<String>,
}

enum Event {
    /// `+ ...`
    Continue(Vec<u8>),
    Tagged(StatusLine),
    Untagged,
}

impl ImapClient {
    /// Connects and signs in.
    pub async fn open(ctx: &ProviderContext, resource: Option<&OAuthResource>, cancel: &CancellationToken) -> WireResult<Self> {
        let starttls = ctx.account.server.as_ref().is_some_and(|s| s.security == TransportSecurity::StartTlsRequired);
        let mut client = ctx
            .connect(
                cancel,
                async |plain| {
                    greeting(plain, cancel).await?;
                    // Asked for explicitly: a greeting without the list is no reason to give up.
                    let answer = simple_command(plain, "P1 CAPABILITY", cancel).await?;
                    if !answer.0.iter().any(|c| c == "STARTTLS") {
                        return Ok(false);
                    }
                    Ok(simple_command(plain, "P2 STARTTLS", cancel).await?.1)
                },
                async |mut transport| {
                    if !starttls {
                        greeting(&mut transport, cancel).await?;
                    }
                    let mut client = Self {
                        transport,
                        scan: Scan::default(),
                        capabilities: HashSet::new(),
                        next_tag: 0,
                        usable: true,
                        signed_in: false,
                        budget: 0,
                        exists: 0,
                        changes: 0,
                        alerts: vec![],
                    };
                    // What was said before TLS does not count.
                    client.run(Command::new("CAPABILITY"), cancel).await?;
                    Ok(client)
                },
            )
            .await?;
        client.sign_in(ctx, resource, cancel).await?;
        Ok(client)
    }

    pub fn is_usable(&self) -> bool {
        self.usable
    }
    pub fn has(&self, capability: &str) -> bool {
        self.capabilities.contains(capability)
    }
    pub fn capability_names(&self) -> Vec<&str> {
        let mut names: Vec<_> =
            self.capabilities.iter().map(String::as_str).filter(|c| c.bytes().all(|b| b.is_ascii_graphic())).collect();
        names.sort_unstable();
        names
    }

    // ------------------------------------------------------------ sign-in

    async fn sign_in(
        &mut self,
        ctx: &ProviderContext,
        resource: Option<&OAuthResource>,
        cancel: &CancellationToken,
    ) -> WireResult<()> {
        if !self.transport.is_tls() {
            return Err(WireError::provider(Category::TlsFailure, "Refusing to send credentials without TLS."));
        }
        let mechanisms: Vec<String> =
            self.capabilities.iter().filter_map(|c| c.strip_prefix("AUTH=")).map(str::to_owned).collect();
        let credentials = ctx.credentials(resource, &mechanisms, self.has("LOGINDISABLED"), cancel).await?;
        let sasl_ir = self.has("SASL-IR");
        self.capabilities.clear();
        self.alerts.clear();
        let (name, result) = match credentials {
            Credentials::Command { user, password } => {
                let command = Command::new("LOGIN ").string(&user).raw(" ").string(&password);
                ("LOGIN", self.run(command, cancel).await.map(drop))
            }
            Credentials::Sasl(mut sasl) => {
                let result = self.authenticate(&mut sasl, sasl_ir, cancel).await;
                (sasl.name(), result)
            }
        };
        result.map_err(|error| match error {
            WireError::Refused(refusal) => auth::rejected(ctx.id(), &refusal.text, &self.alerts),
            other => other,
        })?;
        if self.capabilities.is_empty() {
            self.run(Command::new("CAPABILITY"), cancel).await?;
        }
        self.signed_in = true;
        info!(account = %ctx.id(), mechanism = name, "authenticated");
        Ok(())
    }

    async fn authenticate(&mut self, sasl: &mut Sasl, initial: bool, cancel: &CancellationToken) -> WireResult<()> {
        self.usable = false;
        self.allow(MAX_SIGN_IN);
        let tag = self.tag();
        let mut line = Zeroizing::new(format!("{tag} AUTHENTICATE {}", sasl.name()));
        if initial && sasl.has_initial_response() {
            let first = sasl.respond(b"").await.map_err(|_| auth::not_confirmed())?;
            let first = Zeroizing::new(STANDARD.encode(&*first));
            // "=" stands for an empty response.
            line = Zeroizing::new(format!("{} {}", *line, if first.is_empty() { "=" } else { &first }));
        }
        let line = Zeroizing::new(format!("{}\r\n", *line));
        self.transport.write(line.as_bytes(), cancel).await?;
        let (mut answer, mut rounds) = (Answer::default(), 0);
        loop {
            match self.event(&tag, &mut answer, MAX_GREETING, cancel).await? {
                Event::Untagged => {}
                Event::Tagged(line) => {
                    self.finish(line, &mut answer)?;
                    return if sasl.is_complete() { Ok(()) } else { Err(auth::not_confirmed()) };
                }
                Event::Continue(challenge) => {
                    rounds += 1;
                    if rounds > MAX_SASL_ROUNDS {
                        return Err(WireError::Garbage);
                    }
                    let challenge = STANDARD.decode(challenge.trim_ascii()).map_err(|_| WireError::Garbage)?;
                    let reply = sasl.respond(&challenge).await.map_err(|_| auth::not_confirmed())?;
                    let line = Zeroizing::new(format!("{}\r\n", *Zeroizing::new(STANDARD.encode(&*reply))));
                    self.transport.write(line.as_bytes(), cancel).await?;
                }
            }
        }
    }

    // ------------------------------------------------------------ commands

    fn tag(&mut self) -> String {
        self.next_tag += 1;
        format!("A{:06}", self.next_tag)
    }

    pub async fn run(&mut self, command: Command, cancel: &CancellationToken) -> WireResult<Answer> {
        self.run_limited(command, MAX_RESPONSE, cancel).await
    }

    /// Sends one command and reads up to its tagged answer. `max_response` limits a single response.
    async fn run_limited(&mut self, command: Command, max_response: usize, cancel: &CancellationToken) -> WireResult<Answer> {
        self.usable = false;
        let tag = self.tag();
        let mut answer = Answer::default();
        let last = command.0.len() - 1;
        for (index, piece) in command.0.iter().enumerate() {
            let mut data = Zeroizing::new(Vec::with_capacity(piece.len() + 16));
            if index == 0 {
                data.extend_from_slice(tag.as_bytes());
                data.push(b' ');
            }
            data.extend_from_slice(piece);
            if index == last {
                data.extend_from_slice(b"\r\n");
            }
            self.transport.write(&data, cancel).await?;
            if index == last {
                break;
            }
            self.allow(MAX_INTERJECTIONS);
            loop {
                match self.event(&tag, &mut answer, max_response, cancel).await? {
                    Event::Continue(_) => break,
                    Event::Untagged => {}
                    Event::Tagged(line) => {
                        self.finish(line, &mut answer)?;
                        return Err(WireError::Garbage);
                    }
                }
            }
        }
        self.allow(MAX_ANSWER);
        loop {
            match self.event(&tag, &mut answer, max_response, cancel).await? {
                Event::Untagged => {}
                Event::Continue(_) => return Err(WireError::Garbage),
                Event::Tagged(line) => {
                    self.finish(line, &mut answer)?;
                    return Ok(answer);
                }
            }
        }
    }

    /// The command is complete and the connection usable, whether the server accepted the command or not.
    fn finish(&mut self, line: StatusLine, answer: &mut Answer) -> WireResult<()> {
        self.usable = true;
        let bad = match line.status {
            Status::Ok => {
                answer.lines.push(line);
                return Ok(());
            }
            Status::No => false,
            Status::Bad => true,
            Status::Bye | Status::PreAuth => return Err(WireError::Garbage),
        };
        Err(WireError::Refused(Refusal { bad, code: line.code.to_ascii_uppercase(), text: line.text }))
    }

    /// Sets how much the server may send from now on until the next call.
    fn allow(&mut self, bytes: usize) {
        self.budget = if self.signed_in { bytes } else { bytes.min(MAX_SIGN_IN) };
    }

    /// The next complete response, if there is one in the buffer. Every response is taken here and counts against the budget.
    fn next_frame(&mut self, max: usize) -> WireResult<Option<Vec<u8>>> {
        let max = if self.signed_in { max } else { max.min(MAX_GREETING) };
        let frame = take_frame(&mut self.transport, &mut self.scan, max.min(self.budget))?;
        self.budget -= frame.as_ref().map_or(0, Vec::len).min(self.budget);
        Ok(frame)
    }

    async fn event(&mut self, tag: &str, answer: &mut Answer, max: usize, cancel: &CancellationToken) -> WireResult<Event> {
        let mut frame = loop {
            if let Some(frame) = self.next_frame(max)? {
                break frame;
            }
            self.transport.fill(cancel).await?;
        };
        self.handle(tag, &mut frame, answer)
    }

    fn handle(&mut self, tag: &str, frame: &mut [u8], answer: &mut Answer) -> WireResult<Event> {
        if let Some(rest) = frame.strip_prefix(b"+") {
            return Ok(Event::Continue(rest.trim_ascii().to_vec()));
        }
        let Some(rest) = frame.strip_prefix(b"* ") else {
            let rest = frame.strip_prefix(tag.as_bytes()).and_then(|r| r.strip_prefix(b" ")).ok_or(WireError::Garbage)?;
            let line = parse_status(rest).ok_or(WireError::Garbage)?;
            self.note(&line);
            return Ok(Event::Tagged(line));
        };
        if let Some(line) = parse_status(rest) {
            self.note(&line);
            if line.status == Status::Bye {
                return Err(WireError::Closed);
            }
            if !line.code.is_empty() {
                answer.lines.push(line);
            }
            return if answer.is_too_long() { Err(WireError::TooLarge) } else { Ok(Event::Untagged) };
        }
        match parse_data(frame) {
            Data::Exists(count) => self.set_exists(count),
            Data::Expunge => self.set_exists(self.exists.saturating_sub(1)),
            Data::Vanished { earlier, uids } => {
                if !earlier {
                    let count = uids.iter().map(|r| u64::from(r.end() - r.start()) + 1).sum::<u64>();
                    self.set_exists(self.exists.saturating_sub(u32::try_from(count).unwrap_or(u32::MAX)));
                }
                answer.vanished.extend(uids);
            }
            Data::Search(uids) => answer.search.get_or_insert_default().extend(uids),
            Data::List(folder) => answer.folders.push(folder),
            Data::Fetch(Some(fetched)) => {
                self.changes += u64::from(fetched.flags.is_some());
                match answer.messages.get_mut(&fetched.uid) {
                    Some(known) => known.merge(fetched),
                    None => {
                        answer.messages.insert(fetched.uid, fetched);
                    }
                }
            }
            Data::Capabilities(names) => self.capabilities = names.into_iter().collect(),
            Data::Enabled { qresync } => answer.qresync |= qresync,
            Data::Namespace(prefix) => answer.namespace = Some(prefix),
            Data::Unreadable(kind) => answer.unreadable.push(kind),
            Data::Fetch(None) => self.changes += 1,
            Data::Other => {}
        }
        if answer.is_too_long() { Err(WireError::TooLarge) } else { Ok(Event::Untagged) }
    }

    fn note(&mut self, line: &StatusLine) {
        if line.code("ALERT").is_some() && self.alerts.len() < 8 {
            self.alerts.push(line.text.clone());
        }
        if let Some(names) = line.code("CAPABILITY") {
            self.capabilities = split_words(names).collect();
        }
    }

    fn set_exists(&mut self, count: u32) {
        if count != self.exists {
            self.exists = count;
            self.changes += 1;
        }
    }

    pub async fn noop(&mut self, cancel: &CancellationToken) -> WireResult<()> {
        self.run(Command::new("NOOP"), cancel).await.map(drop)
    }

    pub async fn list(&mut self, selection: &str, pattern: &str, cancel: &CancellationToken) -> WireResult<Vec<Folder>> {
        let command = Command::new(&format!("LIST {selection}\"\" ")).string(pattern);
        let answer = self.run(command, cancel).await?;
        if !answer.unreadable.is_empty() {
            tracing::warn!(
                count = answer.unreadable.len(),
                "IMAP: entries of the folder list could not be read and are left out"
            );
        }
        Ok(answer.folders)
    }

    /// Opens a folder; `EXAMINE` cannot change anything on the server. `qresync` is (UIDVALIDITY, mod-sequence, last known UID).
    /// Also returns the UIDs that vanished since then.
    pub async fn select(
        &mut self,
        folder: &Folder,
        writable: bool,
        qresync: Option<(u32, u64, u32)>,
        cancel: &CancellationToken,
    ) -> WireResult<(Selected, Vec<RangeInclusive<u32>>)> {
        self.exists = 0;
        let mut command = Command::new(if writable { "SELECT " } else { "EXAMINE " }).string(&folder.wire);
        if let Some((validity, mod_seq, last)) = qresync {
            command = command.raw(&format!(" (QRESYNC ({validity} {mod_seq} 1:{last}))"));
        } else if self.has("CONDSTORE") {
            command = command.raw(" (CONDSTORE)");
        }
        let answer = self.run(command, cancel).await?;
        if qresync.is_some() && answer.unreadable.contains(&"VANISHED") {
            return Err(WireError::Garbage);
        }
        let selected = Selected {
            id: folder.id.clone(),
            validity: answer.number("UIDVALIDITY").unwrap_or(0),
            uid_next: answer.number("UIDNEXT"),
            mod_seq: answer.number("HIGHESTMODSEQ").unwrap_or(0),
            read_only: !writable || answer.lines.last().is_some_and(|l| l.code("READ-ONLY").is_some()),
        };
        Ok((selected, answer.vanished))
    }

    /// Sorted UIDs. For the complete list an answer without a result is an error while the folder has messages: an empty list
    /// would remove every cached message.
    pub async fn search(&mut self, criteria: &str, cancel: &CancellationToken) -> WireResult<Vec<u32>> {
        let answer = self.run(Command::new(&format!("UID SEARCH {criteria}")), cancel).await?;
        if !answer.unreadable.is_empty() || (answer.search.is_none() && criteria == "ALL" && self.exists > 0) {
            return Err(WireError::Garbage);
        }
        let mut uids = answer.search.unwrap_or_default();
        uids.retain(|u| *u != 0);
        uids.sort_unstable();
        uids.dedup();
        Ok(uids)
    }

    /// `UID FETCH`; the second value tells whether a response could not be read.
    pub async fn fetch(
        &mut self,
        set: &str,
        items: &str,
        max_response: Option<u64>,
        cancel: &CancellationToken,
    ) -> WireResult<(BTreeMap<u32, Fetched>, bool)> {
        let max = max_response.map_or(MAX_RESPONSE, |m| usize::try_from(m).unwrap_or(usize::MAX).saturating_add(64 * 1024));
        let answer = self.run_limited(Command::new(&format!("UID FETCH {set} {items}")), max, cancel).await?;
        Ok((answer.messages, answer.unreadable.contains(&"FETCH")))
    }

    // ------------------------------------------------------------ IDLE

    /// One IDLE of at most `round`; `true` when the server reported a change. Nothing is polled meanwhile. When the server
    /// does not end the IDLE within `grace` after the round the connection counts as dead (`Timeout`).
    pub async fn idle(&mut self, round: Duration, grace: Duration, cancel: &CancellationToken) -> WireResult<bool> {
        self.usable = false;
        let tag = self.tag();
        let never = CancellationToken::new();
        let before = self.changes;
        let mut answer = Answer::default();
        self.allow(MAX_INTERJECTIONS);
        self.transport.write(format!("{tag} IDLE\r\n").as_bytes(), cancel).await?;
        loop {
            match self.event(&tag, &mut answer, MAX_RESPONSE, cancel).await? {
                Event::Continue(_) => break,
                Event::Untagged => {}
                Event::Tagged(line) => {
                    self.finish(line, &mut answer)?;
                    return Err(WireError::Garbage);
                }
            }
        }
        let end = tokio::time::sleep(round);
        tokio::pin!(end);
        while self.changes == before {
            if let Some(mut frame) = self.next_frame(MAX_RESPONSE)? {
                if let Event::Tagged(line) = self.handle(&tag, &mut frame, &mut answer)? {
                    // The server ended the IDLE by itself.
                    self.finish(line, &mut answer)?;
                    return Ok(self.changes != before);
                }
                answer = Answer::default();
                continue;
            }
            tokio::select! {
                biased;
                _ = cancel.cancelled() => break,
                result = self.transport.fill_unbounded() => result?,
                _ = &mut end => break,
            }
        }
        let grace = if cancel.is_cancelled() { CANCEL_GRACE } else { grace };
        let done = async {
            self.transport.write(b"DONE\r\n", &never).await?;
            loop {
                if let Event::Tagged(line) = self.event(&tag, &mut answer, MAX_RESPONSE, &never).await? {
                    return self.finish(line, &mut answer);
                }
            }
        };
        let ended = tokio::time::timeout(grace, done).await;
        if cancel.is_cancelled() {
            return Err(WireError::Cancelled);
        }
        ended.map_err(|_| WireError::Timeout)??;
        Ok(self.changes != before)
    }

    /// Says goodbye when the connection is in a known state; never fails.
    pub async fn logout(mut self) {
        if self.usable {
            let never = CancellationToken::new();
            let goodbye = self.run(Command::new("LOGOUT"), &never);
            let _ = tokio::time::timeout(Duration::from_secs(5), goodbye).await;
        }
        self.transport.close().await;
    }
}

/// How far the incomplete response at the start of the buffer was examined: start of the current line, and end of the part of
/// it without a line end. The buffer only grows meanwhile, so nothing is examined twice.
#[derive(Default)]
struct Scan {
    line: usize,
    searched: usize,
}

/// Takes one complete response including its literals from the buffer. Nothing is taken while it is incomplete, therefore a
/// caller may stop waiting at any time.
fn take_frame(transport: &mut Transport, scan: &mut Scan, max: usize) -> WireResult<Option<Vec<u8>>> {
    let data = transport.buffered();
    loop {
        let Some(end) = data.get(scan.searched..).and_then(|rest| rest.iter().position(|b| *b == b'\n')) else {
            scan.searched = scan.searched.max(data.len());
            return if data.len() > max { Err(WireError::TooLarge) } else { Ok(None) };
        };
        let end = scan.searched + end;
        let line = &data[scan.line..end];
        // Free text of a status line is no announcement of a literal, whatever it ends with.
        let literal = if scan.line == 0 && is_status_line(line) { None } else { literal_length(line) };
        match literal {
            Some(length) => {
                scan.line = (end + 1).checked_add(length).filter(|n| *n <= max).ok_or(WireError::TooLarge)?;
                scan.searched = scan.line;
            }
            None if end >= max => return Err(WireError::TooLarge),
            None => {
                let frame = data[..=end].to_vec();
                transport.consume(end + 1);
                *scan = Scan::default();
                return Ok(Some(frame));
            }
        }
    }
}

fn is_status_line(line: &[u8]) -> bool {
    match line.strip_prefix(b"* ") {
        None => true,
        Some(rest) => {
            let word = rest.split(|b| matches!(b, b' ' | b'\r')).next().unwrap_or_default().to_ascii_uppercase();
            matches!(word.as_slice(), b"OK" | b"NO" | b"BAD" | b"BYE" | b"PREAUTH")
        }
    }
}

async fn greeting(transport: &mut Transport, cancel: &CancellationToken) -> WireResult<()> {
    let line = transport.read_line(MAX_GREETING, cancel).await?;
    let line = line.strip_prefix(b"* ").and_then(parse_status).ok_or(WireError::Garbage)?;
    match line.status {
        Status::Ok => Ok(()),
        // Signed in without our credentials, possibly before TLS: an attack or a broken server.
        Status::PreAuth => Err(WireError::provider(
            Category::TlsFailure,
            "The server skipped the sign-in, which is not accepted. The connection was closed.",
        )),
        Status::Bye => Err(WireError::Refused(Refusal { bad: false, code: line.code.to_ascii_uppercase(), text: line.text })),
        Status::No | Status::Bad => Err(WireError::Garbage),
    }
}

/// For the two commands before TLS: the announced capabilities and whether the server agreed.
async fn simple_command(transport: &mut Transport, command: &str, cancel: &CancellationToken) -> WireResult<(Vec<String>, bool)> {
    transport.write(format!("{command}\r\n").as_bytes(), cancel).await?;
    let tag = command.split(' ').next().unwrap_or_default();
    let mut capabilities = vec![];
    for _ in 0..50 {
        let line = transport.read_line(MAX_GREETING, cancel).await?;
        let text = String::from_utf8_lossy(&line).into_owned();
        if let Some(rest) = text.strip_prefix(tag) {
            let status = parse_status(rest.trim_start().as_bytes()).ok_or(WireError::Garbage)?;
            return Ok((capabilities, status.status == Status::Ok));
        }
        let mut words = split_words(&text).skip(1);
        if words.next().as_deref() == Some("CAPABILITY") {
            capabilities = words.collect();
        }
    }
    Err(WireError::Garbage)
}

/// The set `1:3,7` for sorted UIDs, in pieces that fit into a command line. A range contains only UIDs of the list, never one in
/// between that was not selected.
pub fn uid_sets(uids: &[u32]) -> Vec<(String, Vec<u32>)> {
    const MAX_SET: usize = 4000;
    let mut sets: Vec<(String, Vec<u32>)> = vec![];
    let mut index = 0;
    while index < uids.len() {
        let mut end = index;
        while end + 1 < uids.len() && uids[end].checked_add(1) == Some(uids[end + 1]) {
            end += 1;
        }
        let (first, last) = (uids[index], uids[end]);
        let part = if first == last { first.to_string() } else { format!("{first}:{last}") };
        match sets.last_mut() {
            Some((text, members)) if text.len() + part.len() < MAX_SET => {
                text.push(',');
                text.push_str(&part);
                members.extend_from_slice(&uids[index..=end]);
            }
            _ => sets.push((part, uids[index..=end].to_vec())),
        }
        index = end + 1;
    }
    sets
}

/// A folder that is not in the known list.
pub fn unlisted_folder(id: &str) -> Folder {
    Folder { id: id.to_owned(), wire: encode_name(id), selectable: true, ..Folder::default() }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn uid_sets_contain_exactly_the_given_uids() {
        assert_eq!(uid_sets(&[]), []);
        assert_eq!(uid_sets(&[1, 2, 3, 5, 7, 8]), [("1:3,5,7:8".to_owned(), vec![1, 2, 3, 5, 7, 8])]);
        assert_eq!(uid_sets(&[u32::MAX]), [(u32::MAX.to_string(), vec![u32::MAX])]);
        let odd: Vec<u32> = (0..5000).map(|n| 2 * n + 1).collect();
        let sets = uid_sets(&odd);
        assert!(sets.len() > 1 && sets.iter().all(|(text, _)| text.len() <= 4000 && !text.contains(':')));
        assert_eq!(sets.into_iter().flat_map(|(_, m)| m).collect::<Vec<_>>(), odd);
    }

    #[test]
    fn arguments_cannot_start_another_command() {
        let pieces = |c: Command| c.0.iter().map(|p| String::from_utf8_lossy(p).into_owned()).collect::<Vec<_>>();
        assert_eq!(pieces(Command::new("LOGIN ").string("a\"b\\").raw(" ").string("p")), ["LOGIN \"a\\\"b\\\\\" \"p\""]);
        assert_eq!(pieces(Command::new("X ").string("a\r\nb").raw(" y")), ["X {4}\r\n", "a\r\nb y"]);
    }

    #[test]
    fn status_text_is_never_a_literal() {
        assert!(is_status_line(b"* OK text {5}\r"));
        assert!(is_status_line(b"A1 NO {5}\r"));
        assert!(is_status_line(b"+ {5}\r"));
        assert!(!is_status_line(b"* 1 FETCH (BODY[] {5}\r"));
    }
}
