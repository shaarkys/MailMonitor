//! IMAP4rev1 server with the extensions the provider uses. Every connection sees the same mailboxes. Like a real server it sets
//! `\Seen` for `BODY[...]` without `.PEEK`, so that tests notice it.
use super::server::*;
use super::{PASSWORD, TestCertificate, USER};
use std::collections::{BTreeMap, BTreeSet};
use std::fmt::Write;
use std::io;
use std::ops::Deref;
use std::sync::{Arc, Mutex, MutexGuard};
use tokio::sync::watch;

#[derive(Clone)]
pub struct ImapOptions {
    pub move_: bool,
    pub uid_plus: bool,
    pub condstore: bool,
    pub qresync: bool,
    pub idle: bool,
    /// `X-GM-EXT-1`, and an expunge outside the Trash only archives.
    pub gmail: bool,
    /// Answers COPYUID with this text instead of the numbers.
    pub copyuid: Option<&'static str>,
    pub special_use: bool,
    /// `AUTH=PLAIN`; otherwise the client must use LOGIN.
    pub sasl_plain: bool,
    pub xoauth2: bool,
    /// Announces MOVE but answers it with BAD.
    pub reject_move: bool,
    /// The same for UID EXPUNGE.
    pub reject_uid_expunge: bool,
    /// Closes the connection when a command starting with this arrives, before doing it.
    pub drop_before: Option<&'static str>,
    pub drop_only_once: bool,
    /// Does such a command, then closes the connection without an answer.
    pub drop_after: Option<&'static str>,
    /// Does such a command, then never answers.
    pub hang_after: Option<&'static str>,
    /// Never answers DONE, like a connection that died silently.
    pub ignore_done: bool,
    /// Ends IDLE at once.
    pub end_idle: bool,
    /// BAD for CAPABILITY after STARTTLS and before the sign-in.
    pub reject_capability_after_starttls: bool,
    pub authentication_failure: &'static str,
    /// Sent together with the answer to STARTTLS, before the handshake.
    pub inject_before_tls: Option<&'static str>,
    /// The COPYUID answer leaves out this source UID.
    pub omit_from_copyuid: Option<u32>,
    /// Sends an envelope that breaks the grammar for this UID.
    pub broken_envelope: Option<u32>,
    /// Answers a command starting with the first text with the second one as a line without end.
    pub flood: Option<(&'static str, &'static str)>,
    /// The same instead of the `+` for a literal.
    pub flood_literal: Option<&'static str>,
}

impl Default for ImapOptions {
    fn default() -> Self {
        Self {
            move_: true,
            uid_plus: true,
            condstore: false,
            qresync: false,
            idle: true,
            gmail: false,
            copyuid: None,
            special_use: true,
            sasl_plain: true,
            xoauth2: false,
            reject_move: false,
            reject_uid_expunge: false,
            drop_before: None,
            drop_only_once: false,
            drop_after: None,
            hang_after: None,
            ignore_done: false,
            end_idle: false,
            reject_capability_after_starttls: false,
            authentication_failure: "[AUTHENTICATIONFAILED] Invalid credentials",
            inject_before_tls: None,
            omit_from_copyuid: None,
            broken_envelope: None,
            flood: None,
            flood_literal: None,
        }
    }
}

type Flags = BTreeSet<String>;

#[derive(Clone)]
struct Mail {
    uid: u32,
    raw: String,
    flags: Flags,
    minute: u32,
    mod_seq: u64,
}

struct Mailbox {
    /// As on the wire.
    name: String,
    special: Option<&'static str>,
    validity: u32,
    uid_next: u32,
    mails: Vec<Mail>,
    expunged: Vec<(u32, u64)>,
}

impl Mailbox {
    fn highest(&self) -> u64 {
        self.mails.iter().map(|m| m.mod_seq).chain(self.expunged.iter().map(|e| e.1)).max().unwrap_or(1)
    }
}

struct Data {
    options: ImapOptions,
    boxes: Vec<Mailbox>,
    mod_seq: u64,
    plain_expunges: u32,
}

impl Data {
    fn find(&self, name: &str) -> Option<usize> {
        let inbox = name.eq_ignore_ascii_case("INBOX");
        self.boxes.iter().position(|b| b.name == name || (inbox && b.name.eq_ignore_ascii_case("INBOX")))
    }
    fn next(&mut self) -> u64 {
        self.mod_seq += 1;
        self.mod_seq
    }
    fn create(&mut self, name: &str, special: Option<&'static str>) {
        let validity = 1000 + self.boxes.len() as u32;
        self.boxes.push(Mailbox { name: name.into(), special, validity, uid_next: 1, mails: vec![], expunged: vec![] });
    }
}

pub struct FakeImap {
    core: Arc<Core>,
    data: Arc<Mutex<Data>>,
    changed: watch::Sender<()>,
}
impl Deref for FakeImap {
    type Target = Core;
    fn deref(&self) -> &Core {
        &self.core
    }
}

impl FakeImap {
    pub async fn start(mode: TlsMode, options: ImapOptions, certificate: Option<&TestCertificate>) -> Self {
        let mut data = Data { options, boxes: vec![], mod_seq: 1, plain_expunges: 0 };
        data.create("INBOX", None);
        for (name, special) in [("Trash", "\\Trash"), ("Junk", "\\Junk"), ("Archive", "\\Archive"), ("Sent", "\\Sent")] {
            data.create(name, Some(special));
        }
        let data = Arc::new(Mutex::new(data));
        let (changed, _) = watch::channel(());
        let (shared, signal) = (data.clone(), changed.clone());
        let handle = move |c| -> Handler {
            let (data, changed) = (shared.clone(), signal.subscribe());
            Box::pin(async move { serve(c, &data, changed).await })
        };
        let core = Core::start(mode, certificate, handle).await;
        Self { core, data, changed }
    }

    fn data(&self) -> MutexGuard<'_, Data> {
        self.data.lock().unwrap()
    }
    fn with<T>(&self, name: &str, action: impl FnOnce(&mut Mailbox, u64) -> T) -> T {
        let result = {
            let mut data = self.data();
            let mod_seq = data.next();
            let index = data.find(name).unwrap();
            action(&mut data.boxes[index], mod_seq)
        };
        self.changed.send_replace(());
        result
    }

    pub fn change(&self, change: impl FnOnce(&mut ImapOptions)) {
        change(&mut self.data().options);
    }
    pub fn create(&self, name: &str) {
        self.data().create(name, None);
    }
    /// Number of plain EXPUNGE and CLOSE commands; it must stay 0.
    pub fn plain_expunges(&self) -> u32 {
        self.data().plain_expunges
    }
    pub fn validity(&self, name: &str) -> u32 {
        self.with(name, |b, _| b.validity)
    }
    pub fn add(&self, name: &str, raw: impl Into<String>) -> u32 {
        self.add_with(name, raw, &[])
    }
    pub fn add_with(&self, name: &str, raw: impl Into<String>, flags: &[&str]) -> u32 {
        self.with(name, |b, mod_seq| {
            let uid = b.uid_next;
            b.uid_next += 1;
            let flags = flags.iter().map(|f| (*f).to_owned()).collect();
            b.mails.push(Mail { uid, raw: raw.into(), flags, minute: uid % 60, mod_seq });
            uid
        })
    }
    pub fn flags(&self, name: &str, uid: u32) -> Vec<String> {
        self.with(name, |b, _| b.mails.iter().find(|m| m.uid == uid).unwrap().flags.iter().cloned().collect())
    }
    pub fn uids(&self, name: &str) -> Vec<u32> {
        self.with(name, |b, _| b.mails.iter().map(|m| m.uid).collect())
    }
    /// Another client changed the flags.
    pub fn set_flags(&self, name: &str, uid: u32, flags: &[&str]) {
        self.with(name, |b, mod_seq| {
            let mail = b.mails.iter_mut().find(|m| m.uid == uid).unwrap();
            mail.flags = flags.iter().map(|f| (*f).to_owned()).collect();
            mail.mod_seq = mod_seq;
        });
    }
    /// Another client removed the message.
    pub fn expunge(&self, name: &str, uid: u32) {
        self.with(name, |b, mod_seq| {
            b.mails.retain(|m| m.uid != uid);
            b.expunged.push((uid, mod_seq));
        });
    }
    /// The server created the mailbox again: new UIDVALIDITY and new numbers.
    pub fn reset_validity(&self, name: &str, validity: u32) {
        self.with(name, |b, _| {
            b.validity = validity;
            b.expunged.clear();
            b.uid_next = 1;
            for mail in &mut b.mails {
                mail.uid = b.uid_next;
                b.uid_next += 1;
            }
        });
    }
}

// ---------------------------------------------------------------- command syntax

#[derive(Clone, Debug)]
enum Token {
    Text(String),
    List(Vec<Token>),
}

impl Token {
    fn text(&self) -> &str {
        match self {
            Self::Text(text) => text,
            Self::List(_) => "",
        }
    }
    fn items(&self) -> Vec<&str> {
        match self {
            Self::Text(text) => vec![text],
            Self::List(items) => items.iter().map(Token::text).collect(),
        }
    }
}

fn tokens(input: &mut std::iter::Peekable<std::str::Chars<'_>>) -> Vec<Token> {
    let mut result = vec![];
    while let Some(&next) = input.peek() {
        match next {
            ' ' => {
                input.next();
            }
            ')' => {
                input.next();
                break;
            }
            '(' => {
                input.next();
                result.push(Token::List(tokens(input)));
            }
            '"' => {
                input.next();
                let mut text = String::new();
                while let Some(c) = input.next().filter(|c| *c != '"') {
                    text.push(if c == '\\' { input.next().unwrap() } else { c });
                }
                result.push(Token::Text(text));
            }
            _ => {
                // An atom; brackets such as BODY.PEEK[HEADER.FIELDS (To)] belong to it.
                let (mut text, mut depth) = (String::new(), 0);
                while let Some(&c) = input.peek() {
                    match c {
                        '[' => depth += 1,
                        ']' => depth -= 1,
                        ' ' | '(' | ')' if depth == 0 => break,
                        _ => {}
                    }
                    text.push(c);
                    input.next();
                }
                result.push(Token::Text(text));
            }
        }
    }
    result
}

/// Until the client closes the connection.
async fn flood(c: &mut Connection, line: &str) -> io::Result<()> {
    let block = format!("{line}\r\n").repeat(500);
    loop {
        c.send(block.as_bytes()).await?;
    }
}

/// Reads a command; a literal becomes a quoted string.
async fn read_command(c: &mut Connection, instead_of_literal: Option<&str>) -> io::Result<String> {
    let mut command = String::new();
    loop {
        let line = c.line().await?;
        let literal = line.strip_suffix('}').and_then(|l| l.rsplit_once('{')).and_then(|(l, n)| Some((l, n.parse().ok()?)));
        let Some((before, length)) = literal else { return Ok(command + &line) };
        command.push_str(before);
        if let Some(line) = instead_of_literal {
            flood(c, line).await?;
        }
        c.say("+ Ready for literal data").await?;
        let data = c.exactly(length).await?;
        command.push_str(&quote(&String::from_utf8_lossy(&data)));
    }
}

fn quote(text: &str) -> String {
    format!("\"{}\"", text.replace('\\', "\\\\").replace('"', "\\\""))
}

/// NIL, a quoted string, or a literal for text that cannot be quoted.
fn string(text: Option<&str>) -> String {
    match text {
        None => "NIL".into(),
        Some(text) if text.bytes().all(|b| (b' '..=b'~').contains(&b)) => quote(text),
        Some(text) => format!("{{{}}}\r\n{text}", text.len()),
    }
}

fn in_set(set: &str, uid: u32, max: u32) -> bool {
    let number = |text: &str| if text == "*" { max } else { text.parse().unwrap() };
    set.split(',').any(|part| {
        let (a, b) = part.split_once(':').unwrap_or((part, part));
        let (a, b) = (number(a), number(b));
        (a.min(b)..=a.max(b)).contains(&uid)
    })
}

fn join(uids: &[u32]) -> String {
    uids.iter().map(u32::to_string).collect::<Vec<_>>().join(",")
}

// ---------------------------------------------------------------- message structure

fn fields(header: &str) -> Vec<String> {
    let mut fields: Vec<String> = vec![];
    for line in header.trim_end_matches("\r\n").split("\r\n") {
        match fields.last_mut() {
            Some(last) if line.starts_with([' ', '\t']) => {
                last.push_str("\r\n");
                last.push_str(line);
            }
            _ => fields.push(line.to_owned()),
        }
    }
    fields
}

fn header(raw: &str, name: &str) -> Option<String> {
    fields(header_block(raw)).iter().find_map(|f| {
        let (field, value) = f.split_once(':')?;
        field.eq_ignore_ascii_case(name).then(|| value.replace("\r\n", "").trim().to_owned())
    })
}

fn addresses(value: Option<String>) -> String {
    let Some(value) = value else { return "NIL".into() };
    let mut out = "(".to_owned();
    for address in value.split(',') {
        let (name, address) = match address.split_once('<') {
            Some((name, address)) => (Some(name.trim()), address.trim_end_matches('>')),
            None => (None, address.trim()),
        };
        let (user, host) = address.split_once('@').unwrap();
        write!(out, "({} NIL {} {})", string(name), string(Some(user)), string(Some(host))).unwrap();
    }
    out + ")"
}

fn envelope(raw: &str) -> String {
    let text = |name| string(header(raw, name).as_deref());
    let people = |name| addresses(header(raw, name));
    let from = people("From");
    format!(
        "({} {} {from} {from} {from} {} {} NIL {} {})",
        text("Date"),
        text("Subject"),
        people("To"),
        people("Cc"),
        text("In-Reply-To"),
        text("Message-ID")
    )
}

fn parameters(value: &str) -> (String, String) {
    let mut parts = value.split(';').map(str::trim);
    let first = parts.next().unwrap_or_default().to_ascii_uppercase();
    let list: Vec<String> = parts
        .filter_map(|p| p.split_once('='))
        .map(|(n, v)| format!("{} {}", quote(&n.to_ascii_uppercase()), quote(v.trim_matches('"'))))
        .collect();
    (first, if list.is_empty() { "NIL".into() } else { format!("({})", list.join(" ")) })
}

fn structure(raw: &str) -> String {
    let content_type = header(raw, "Content-Type").unwrap_or_else(|| "text/plain".into());
    let (kind, list) = parameters(&content_type);
    let (main, sub) = kind.split_once('/').unwrap();
    let body = &raw[header_block(raw).len()..];
    if main == "MULTIPART" {
        let boundary = content_type.split_once("boundary=\"").unwrap().1.trim_end_matches('"');
        let separator = format!("--{boundary}");
        let parts: String = body.split(&separator).skip(1).filter_map(|p| p.strip_prefix("\r\n")).map(structure).collect();
        return format!("({parts} {})", quote(sub));
    }
    let encoding = header(raw, "Content-Transfer-Encoding").unwrap_or_else(|| "7bit".into()).to_ascii_uppercase();
    let disposition = header(raw, "Content-Disposition").map_or("NIL".to_owned(), |d| {
        let (kind, list) = parameters(&d);
        format!("({} {list})", quote(&kind))
    });
    let lines = if main == "TEXT" { " 1" } else { "" };
    format!(
        "({} {} {list} NIL NIL {} {}{lines} NIL {disposition} NIL NIL)",
        quote(main),
        quote(sub),
        quote(&encoding),
        body.len()
    )
}

// ---------------------------------------------------------------- one connection

struct State {
    authenticated: bool,
    tls: bool,
    mode: TlsMode,
    selected: Option<usize>,
    read_only: bool,
    qresync: bool,
    /// What this connection was told: UIDs in order with their flags.
    known: Vec<(u32, Flags)>,
}

impl State {
    fn remember(&mut self, mailbox: &Mailbox) {
        self.known = mailbox.mails.iter().map(|m| (m.uid, m.flags.clone())).collect();
    }

    /// Tells what other connections changed: removed messages, changed flags, new messages.
    fn report(&mut self, data: &Data) -> String {
        let mut out = String::new();
        let Some(mailbox) = self.selected.map(|i| &data.boxes[i]) else { return out };
        let mut vanished = vec![];
        for index in (0..self.known.len()).rev() {
            let uid = self.known[index].0;
            if !mailbox.mails.iter().any(|m| m.uid == uid) {
                self.known.remove(index);
                if self.qresync {
                    vanished.push(uid);
                } else {
                    write!(out, "* {} EXPUNGE\r\n", index + 1).unwrap();
                }
            }
        }
        if !vanished.is_empty() {
            write!(out, "* VANISHED {}\r\n", join(&vanished)).unwrap();
        }
        let before = self.known.len();
        for (index, mail) in mailbox.mails.iter().enumerate() {
            match self.known.get_mut(index) {
                Some((_, flags)) if *flags == mail.flags => {}
                Some((_, flags)) => {
                    flags.clone_from(&mail.flags);
                    write!(out, "* {} FETCH (UID {} FLAGS ({}))\r\n", index + 1, mail.uid, flag_text(mail)).unwrap();
                }
                None => self.known.push((mail.uid, mail.flags.clone())),
            }
        }
        if self.known.len() > before {
            write!(out, "* {} EXISTS\r\n", self.known.len()).unwrap();
        }
        out
    }

    fn capabilities(&self, options: &ImapOptions) -> String {
        let mut names = vec!["IMAP4rev1"];
        let before_tls = self.mode == TlsMode::StartTls && !self.tls;
        let mut add = |condition: bool, more: &[&'static str]| {
            if condition {
                names.extend(more);
            }
        };
        add(before_tls, &["STARTTLS", "LOGINDISABLED"]);
        add(!self.authenticated && options.sasl_plain && !before_tls, &["AUTH=PLAIN", "SASL-IR"]);
        add(!self.authenticated && options.xoauth2 && !before_tls, &["AUTH=XOAUTH2"]);
        add(true, &["ID", "NAMESPACE", "UNSELECT", "CHILDREN"]);
        add(options.idle, &["IDLE"]);
        add(options.gmail, &["X-GM-EXT-1"]);
        add(options.move_, &["MOVE"]);
        add(options.uid_plus, &["UIDPLUS"]);
        add(options.condstore || options.qresync, &["CONDSTORE", "ENABLE"]);
        add(options.qresync, &["QRESYNC"]);
        add(options.special_use, &["SPECIAL-USE"]);
        names.join(" ")
    }
}

fn flag_text(mail: &Mail) -> String {
    mail.flags.iter().cloned().collect::<Vec<_>>().join(" ")
}

fn starts(command: &str, prefix: Option<&str>) -> bool {
    prefix.is_some_and(|p| command.get(..p.len()).is_some_and(|c| c.eq_ignore_ascii_case(p)))
}

async fn serve(mut c: Connection, data: &Mutex<Data>, mut changed: watch::Receiver<()>) -> io::Result<()> {
    let mut state = State {
        authenticated: false,
        tls: c.is_tls(),
        mode: c.mode(),
        selected: None,
        read_only: true,
        qresync: false,
        known: vec![],
    };
    let greeting = state.capabilities(&data.lock().unwrap().options);
    c.say(&format!("* OK [CAPABILITY {greeting}] Fake IMAP ready")).await?;
    loop {
        let instead_of_literal = data.lock().unwrap().options.flood_literal;
        let line = read_command(&mut c, instead_of_literal).await?;
        let (tag, rest) = line.split_once(' ').unwrap_or((&line, ""));
        c.record(rest);
        let options = data.lock().unwrap().options.clone();
        if starts(rest, options.drop_before) {
            if options.drop_only_once {
                data.lock().unwrap().options.drop_before = None;
            }
            return dropped();
        }
        if let Some((_, line)) = options.flood.filter(|(command, _)| starts(rest, Some(command))) {
            flood(&mut c, line).await?;
        }
        let words = tokens(&mut rest.chars().peekable());
        let command = words.first().map(|w| w.text().to_ascii_uppercase()).unwrap_or_default();
        match command.as_str() {
            "STARTTLS" if state.mode == TlsMode::StartTls && !state.tls => {
                let injected = options.inject_before_tls.unwrap_or_default();
                c.send(format!("{tag} OK Begin TLS negotiation now\r\n{injected}").as_bytes()).await?;
                c.upgrade().await?;
                state.tls = true;
            }
            "AUTHENTICATE" => {
                let mechanism = words.get(1).map(|w| w.text().to_ascii_uppercase()).unwrap_or_default();
                let offered = (mechanism == "PLAIN" && options.sasl_plain) || (mechanism == "XOAUTH2" && options.xoauth2);
                if !offered {
                    c.say(&format!("{tag} NO Unsupported mechanism")).await?;
                    continue;
                }
                let response = match words.get(2) {
                    Some(response) => response.text().to_owned(),
                    None => {
                        c.say("+ ").await?;
                        c.line().await?
                    }
                };
                if if mechanism == "PLAIN" { check_plain(&response) } else { check_xoauth2(&response) } {
                    state.authenticated = true;
                    c.say(&format!("{tag} OK [CAPABILITY {}] Logged in", state.capabilities(&options))).await?;
                } else {
                    c.say(&format!("{tag} NO {}", options.authentication_failure)).await?;
                }
            }
            "IDLE" if state.authenticated && options.idle => idle(&mut c, data, &mut state, tag, &mut changed).await?,
            "LOGOUT" => {
                return c.say(&format!("* BYE Logging out\r\n{tag} OK LOGOUT completed")).await;
            }
            _ => {
                let mut out = String::new();
                let end = dispatch(&mut data.lock().unwrap(), &mut state, &words, &mut out);
                if starts(rest, options.drop_after) {
                    return dropped();
                }
                if starts(rest, options.hang_after) {
                    std::future::pending::<()>().await;
                }
                c.say(&format!("{out}{tag} {end}")).await?;
            }
        }
    }
}

async fn idle(
    c: &mut Connection,
    data: &Mutex<Data>,
    state: &mut State,
    tag: &str,
    changed: &mut watch::Receiver<()>,
) -> io::Result<()> {
    c.say("+ idling").await?;
    if data.lock().unwrap().options.end_idle {
        return c.say(&format!("{tag} OK IDLE terminated")).await;
    }
    changed.mark_changed();
    loop {
        tokio::select! {
            line = c.line() => {
                let line = line?;
                c.record(&line);
                if !line.trim().eq_ignore_ascii_case("DONE") {
                    return c.say(&format!("{tag} BAD Expected DONE")).await;
                }
                if !data.lock().unwrap().options.ignore_done {
                    return c.say(&format!("{tag} OK IDLE terminated")).await;
                }
            }
            _ = changed.changed() => {
                let news = state.report(&data.lock().unwrap());
                c.send(news.as_bytes()).await?;
            }
        }
    }
}

/// Appends the untagged responses to `out` and returns the tagged one without its tag.
fn dispatch(data: &mut Data, state: &mut State, words: &[Token], out: &mut String) -> String {
    let options = data.options.clone();
    let mut command = words.first().map(|w| w.text().to_ascii_uppercase()).unwrap_or_default();
    let (mut words, uid) = (words, command == "UID");
    if uid {
        words = &words[1..];
        command = words[0].text().to_ascii_uppercase();
    }
    let done = format!("OK {command} completed");
    match command.as_str() {
        "CAPABILITY" => {
            if options.reject_capability_after_starttls && state.mode == TlsMode::StartTls && state.tls && !state.authenticated {
                return "BAD CAPABILITY refused".into();
            }
            write!(out, "* CAPABILITY {}\r\n", state.capabilities(&options)).unwrap();
            return done;
        }
        "NOOP" => {
            out.push_str(&state.report(data));
            return done;
        }
        "LOGIN" => {
            if state.mode == TlsMode::StartTls && !state.tls {
                return "NO [PRIVACYREQUIRED] LOGIN is disabled before STARTTLS".into();
            }
            if words.len() == 3 && words[1].text() == USER && words[2].text() == PASSWORD {
                state.authenticated = true;
                return format!("OK [CAPABILITY {}] Logged in", state.capabilities(&options));
            }
            return format!("NO {}", options.authentication_failure);
        }
        _ if !state.authenticated => return "BAD Not authenticated".into(),
        "NAMESPACE" => {
            out.push_str("* NAMESPACE ((\"\" \"/\")) NIL NIL\r\n");
            return done;
        }
        "LIST" => {
            let only_special = matches!(words[1], Token::List(_));
            let pattern = words[if only_special { 3 } else { 2 }].text();
            for mailbox in &data.boxes {
                let special = mailbox.special.filter(|_| options.special_use);
                let matches = pattern == "*" || mailbox.name == pattern || pattern.eq_ignore_ascii_case(&mailbox.name);
                if matches && (!only_special || special.is_some()) {
                    let special = special.map(|s| format!(" {s}")).unwrap_or_default();
                    write!(out, "* LIST (\\HasNoChildren{special}) \"/\" {}\r\n", quote(&mailbox.name)).unwrap();
                }
            }
            return done;
        }
        "ENABLE" => {
            state.qresync = options.qresync && words.iter().any(|w| w.text() == "QRESYNC");
            out.push_str(if state.qresync { "* ENABLED QRESYNC CONDSTORE\r\n" } else { "* ENABLED CONDSTORE\r\n" });
            return done;
        }
        "SELECT" | "EXAMINE" => return select(data, state, &command, words, out),
        _ => {}
    }
    let Some(index) = state.selected else { return "NO No mailbox selected".into() };
    let max = data.boxes[index].mails.last().map_or(0, |m| m.uid);
    let changes = matches!(command.as_str(), "STORE" | "MOVE" | "EXPUNGE" | "CLOSE");
    if changes && state.read_only {
        return "NO [READ-ONLY] Mailbox is read-only".into();
    }
    assert!(uid || matches!(command.as_str(), "EXPUNGE" | "CLOSE"), "the client must use UIDs: {command}");
    let set = words.get(1).map(|w| w.text().to_owned()).unwrap_or_default();
    match command.as_str() {
        "SEARCH" => {
            let wanted = |uid| set.eq_ignore_ascii_case("ALL") || in_set(words[2].text(), uid, max);
            let found: Vec<_> = data.boxes[index].mails.iter().map(|m| m.uid).filter(|u| wanted(*u)).collect();
            write!(out, "* SEARCH{}\r\n", found.iter().map(|u| format!(" {u}")).collect::<String>()).unwrap();
        }
        "FETCH" => fetch(data, state, index, &set, words, out),
        "STORE" => {
            let action = words[2].text().to_ascii_uppercase();
            let flags = words[3].items();
            let mod_seq = data.next();
            for mail in data.boxes[index].mails.iter_mut().filter(|m| in_set(&set, m.uid, max)) {
                for flag in &flags {
                    if action.starts_with('+') {
                        mail.flags.insert((*flag).to_owned())
                    } else {
                        mail.flags.remove(*flag)
                    };
                }
                mail.mod_seq = mod_seq;
            }
            let mailbox = &data.boxes[index];
            state.remember(mailbox);
        }
        "MOVE" if !options.move_ || options.reject_move => return "BAD Unknown command".into(),
        "COPY" | "MOVE" => {
            let Some(target) = data.find(words[2].text()) else { return "NO [TRYCREATE] Mailbox does not exist".into() };
            let mails: Vec<Mail> = data.boxes[index].mails.iter().filter(|m| in_set(&set, m.uid, max)).cloned().collect();
            let (mut from, mut to) = (vec![], vec![]);
            for mut mail in mails {
                let mod_seq = data.next();
                let mailbox = &mut data.boxes[target];
                if options.omit_from_copyuid != Some(mail.uid) {
                    from.push(mail.uid);
                    to.push(mailbox.uid_next);
                }
                (mail.uid, mail.mod_seq) = (mailbox.uid_next, mod_seq);
                mail.flags.remove("\\Deleted");
                mailbox.uid_next += 1;
                mailbox.mails.push(mail);
            }
            let code = if let Some(text) = options.copyuid {
                format!("[COPYUID {text}] ")
            } else if options.uid_plus && !from.is_empty() {
                format!("[COPYUID {} {} {}] ", data.boxes[target].validity, join(&from), join(&to))
            } else {
                String::new()
            };
            if command == "COPY" {
                return format!("OK {code}COPY completed");
            }
            if !code.is_empty() {
                write!(out, "* OK {code}Moved\r\n").unwrap();
            }
            expunge(data, state, index, |m| in_set(&set, m.uid, max), out);
        }
        "EXPUNGE" if uid => {
            if !options.uid_plus || options.reject_uid_expunge {
                return "BAD UID EXPUNGE not supported".into();
            }
            if options.gmail && data.boxes[index].special != Some("\\Trash") {
                let archive = data.find("Archive").unwrap();
                let archived =
                    data.boxes[index].mails.iter().filter(|m| m.flags.contains("\\Deleted") && in_set(&set, m.uid, max));
                let archived: Vec<Mail> = archived.cloned().collect();
                data.boxes[archive].mails.extend(archived);
            }
            expunge(data, state, index, |m| m.flags.contains("\\Deleted") && in_set(&set, m.uid, max), out);
        }
        "EXPUNGE" | "CLOSE" => {
            data.plain_expunges += 1;
            expunge(data, state, index, |m| m.flags.contains("\\Deleted"), out);
        }
        _ => return "BAD Unknown command".into(),
    }
    done
}

fn expunge(data: &mut Data, state: &mut State, index: usize, wanted: impl Fn(&Mail) -> bool, out: &mut String) {
    let mod_seq = data.next();
    let mailbox = &mut data.boxes[index];
    for position in (0..mailbox.mails.len()).rev() {
        if wanted(&mailbox.mails[position]) {
            let mail = mailbox.mails.remove(position);
            mailbox.expunged.push((mail.uid, mod_seq));
            if state.qresync {
                write!(out, "* VANISHED {}\r\n", mail.uid).unwrap();
            } else {
                write!(out, "* {} EXPUNGE\r\n", position + 1).unwrap();
            }
        }
    }
    state.remember(mailbox);
}

fn select(data: &Data, state: &mut State, command: &str, words: &[Token], out: &mut String) -> String {
    state.selected = data.find(words[1].text());
    let Some(index) = state.selected else { return "NO [NONEXISTENT] Mailbox does not exist".into() };
    let mailbox = &data.boxes[index];
    state.read_only = command == "EXAMINE";
    state.remember(mailbox);
    let (count, validity, next) = (mailbox.mails.len(), mailbox.validity, mailbox.uid_next);
    write!(
        out,
        "* FLAGS (\\Answered \\Flagged \\Deleted \\Seen \\Draft)\r\n* OK [PERMANENTFLAGS (\\*)] Flags permitted\r\n* {count} EXISTS\r\n* 0 RECENT\r\n* OK [UIDVALIDITY {validity}] UIDs valid\r\n* OK [UIDNEXT {next}] Predicted next UID\r\n"
    )
    .unwrap();
    if data.options.condstore || data.options.qresync {
        write!(out, "* OK [HIGHESTMODSEQ {}] Highest\r\n", mailbox.highest()).unwrap();
    }
    // (QRESYNC (validity modseq known-uids))
    if let Some(Token::List(parameters)) = words.get(2)
        && let [Token::Text(name), Token::List(values)] = parameters.as_slice()
        && name == "QRESYNC"
    {
        assert!(state.qresync, "QRESYNC must be enabled first");
        let since: u64 = values[1].text().parse().unwrap();
        if values[0].text() == validity.to_string() {
            let known = |uid| in_set(values[2].text(), uid, u32::MAX);
            let gone: Vec<u32> = mailbox.expunged.iter().filter(|(u, m)| *m > since && known(*u)).map(|e| e.0).collect();
            if !gone.is_empty() {
                write!(out, "* VANISHED (EARLIER) {}\r\n", join(&gone)).unwrap();
            }
            for (position, mail) in mailbox.mails.iter().enumerate().filter(|(_, m)| m.mod_seq > since) {
                let (uid, flags, mod_seq) = (mail.uid, flag_text(mail), mail.mod_seq);
                write!(out, "* {} FETCH (UID {uid} FLAGS ({flags}) MODSEQ ({mod_seq}))\r\n", position + 1).unwrap();
            }
        }
    }
    format!("OK [{}] {command} completed", if state.read_only { "READ-ONLY" } else { "READ-WRITE" })
}

fn fetch(data: &mut Data, state: &State, index: usize, set: &str, words: &[Token], out: &mut String) {
    let broken = data.options.broken_envelope;
    let since: Option<u64> = words.get(3).map(|m| m.items()[1].parse().unwrap());
    let mod_seq = data.next();
    let mailbox = &mut data.boxes[index];
    let max = mailbox.mails.last().map_or(0, |m| m.uid);
    for (position, mail) in mailbox.mails.iter_mut().enumerate() {
        if !in_set(set, mail.uid, max) || since.is_some_and(|s| mail.mod_seq <= s) {
            continue;
        }
        let mut values: BTreeMap<usize, String> = BTreeMap::new();
        for (order, item) in words[2].items().into_iter().enumerate() {
            let value = match item.to_ascii_uppercase().as_str() {
                "UID" => format!("UID {}", mail.uid),
                "FLAGS" => format!("FLAGS ({})", flag_text(mail)),
                "INTERNALDATE" => format!("INTERNALDATE \"01-Dec-2026 08:{:02}:00 +0000\"", mail.minute),
                "RFC822.SIZE" => format!("RFC822.SIZE {}", mail.raw.len()),
                "ENVELOPE" if broken == Some(mail.uid) => "ENVELOPE (oops \"x\" (((".to_owned(),
                "ENVELOPE" => format!("ENVELOPE {}", envelope(&mail.raw)),
                "BODYSTRUCTURE" => format!("BODYSTRUCTURE {}", structure(&mail.raw)),
                _ => {
                    let (name, rest) = item.split_once('[').expect("unknown FETCH item");
                    let (section, partial) = rest.rsplit_once(']').unwrap();
                    let mut text = body_section(&mail.raw, section);
                    let mut offset = String::new();
                    if let Some((start, count)) = partial.trim_matches(['<', '>']).split_once('.') {
                        let (start, count): (usize, usize) = (start.parse().unwrap(), count.parse().unwrap());
                        text = text.get(start..text.len().min(start + count)).unwrap_or_default().to_owned();
                        offset = format!("<{start}>");
                    }
                    if !name.eq_ignore_ascii_case("BODY.PEEK") && !state.read_only {
                        mail.flags.insert("\\Seen".into());
                        mail.mod_seq = mod_seq;
                    }
                    format!("BODY[{section}]{offset} {{{}}}\r\n{text}", text.len())
                }
            };
            values.insert(order, value);
        }
        if since.is_some() {
            values.insert(usize::MAX, format!("MODSEQ ({})", mail.mod_seq));
        }
        let values: Vec<_> = values.into_values().collect();
        write!(out, "* {} FETCH ({})\r\n", position + 1, values.join(" ")).unwrap();
    }
}

fn body_section(raw: &str, section: &str) -> String {
    match section.to_ascii_uppercase().as_str() {
        "" => raw.to_owned(),
        "HEADER" => header_block(raw).to_owned(),
        _ => {
            let names = section.strip_prefix("HEADER.FIELDS (").expect("unknown body section").trim_end_matches(')');
            let wanted =
                |field: &String| field.split_once(':').is_some_and(|(n, _)| names.split(' ').any(|w| w.eq_ignore_ascii_case(n)));
            fields(header_block(raw)).into_iter().filter(wanted).map(|f| f + "\r\n").collect::<String>() + "\r\n"
        }
    }
}
