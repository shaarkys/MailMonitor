//! POP3 server (RFC 1939, RFC 2449) with a maildrop that tests can change. Message numbers are fixed at the sign-in, `DELE` only
//! marks, `QUIT` deletes, and a lost session deletes nothing.
use super::server::*;
use super::{PASSWORD, TestCertificate, USER};
use std::collections::{HashMap, HashSet};
use std::io;
use std::ops::Deref;
use std::sync::{Arc, Mutex, MutexGuard};

#[derive(Clone)]
pub struct Pop3Options {
    pub capa: bool,
    pub top: bool,
    pub uidl: bool,
    pub sasl_plain: bool,
    pub xoauth2: bool,
    pub expire_zero: bool,
    /// UIDL values whose `DELE` is refused.
    pub refuse_delete: HashSet<&'static str>,
    pub drop_before_quit_commit: bool,
    pub drop_after_quit_commit: bool,
    pub refuse_connections_after_commit: bool,
    /// Wrong sizes in `LIST`.
    pub announced_sizes: HashMap<&'static str, u64>,
    pub top_sends_whole_message: HashSet<&'static str>,
    pub login_delay: Option<u32>,
    pub drop_on_top: HashSet<&'static str>,
    pub quit_fails: bool,
    /// Left out of the complete UIDL listing once something was deleted; STAT still counts it.
    pub hide_from_uidl_after_commit: Option<&'static str>,
    /// After a refused `QUIT`: STAT counts nothing although the messages are still there.
    pub stat_is_zero_after_refused_quit: bool,
    /// After a refused `QUIT`: UIDL shows the first identifier as the second one.
    pub wrong_uid_after_refused_quit: Option<(&'static str, &'static str)>,
    /// Sent together with the answer to `STLS`, before the handshake.
    pub inject_before_tls: Option<&'static str>,
}

impl Default for Pop3Options {
    fn default() -> Self {
        Self {
            capa: true,
            top: true,
            uidl: true,
            sasl_plain: false,
            xoauth2: false,
            expire_zero: false,
            refuse_delete: HashSet::new(),
            drop_before_quit_commit: false,
            drop_after_quit_commit: false,
            refuse_connections_after_commit: false,
            announced_sizes: HashMap::new(),
            top_sends_whole_message: HashSet::new(),
            login_delay: None,
            drop_on_top: HashSet::new(),
            quit_fails: false,
            hide_from_uidl_after_commit: None,
            stat_is_zero_after_refused_quit: false,
            wrong_uid_after_refused_quit: None,
            inject_before_tls: None,
        }
    }
}

type Mail = (String, String);

#[derive(Default)]
struct Data {
    options: Pop3Options,
    maildrop: Vec<Mail>,
    committed: bool,
    quit_refused: bool,
}

pub struct FakePop3 {
    core: Arc<Core>,
    data: Arc<Mutex<Data>>,
}
impl Deref for FakePop3 {
    type Target = Core;
    fn deref(&self) -> &Core {
        &self.core
    }
}

impl FakePop3 {
    pub async fn start(mode: TlsMode, options: Pop3Options, certificate: Option<&TestCertificate>) -> Self {
        let data = Arc::new(Mutex::new(Data { options, ..Data::default() }));
        let shared = data.clone();
        let handle = move |c| -> Handler {
            let data = shared.clone();
            Box::pin(async move { serve(c, &data).await })
        };
        let core = Core::start(mode, certificate, handle).await;
        Self { core, data }
    }

    fn data(&self) -> MutexGuard<'_, Data> {
        self.data.lock().unwrap()
    }
    pub fn change(&self, change: impl FnOnce(&mut Pop3Options)) {
        change(&mut self.data().options);
    }
    pub fn add(&self, uid: &str, raw: impl Into<String>) {
        self.data().maildrop.push((uid.to_owned(), raw.into()));
    }
    /// Another client deleted the message, so later sessions number the rest differently.
    pub fn remove(&self, uid: &str) {
        self.data().maildrop.retain(|(u, _)| u != uid);
    }
    pub fn uids(&self) -> Vec<String> {
        self.data().maildrop.iter().map(|(u, _)| u.clone()).collect()
    }
}

fn multiline(text: &str) -> String {
    let text = text.strip_suffix("\r\n").unwrap_or(text);
    let mut out = String::with_capacity(text.len() + 16);
    for line in text.split("\r\n") {
        if line.starts_with('.') {
            out.push('.');
        }
        out.push_str(line);
        out.push_str("\r\n");
    }
    out + ".\r\n"
}

async fn serve(mut c: Connection, data: &Mutex<Data>) -> io::Result<()> {
    if matches!(&*data.lock().unwrap(), d if d.committed && d.options.refuse_connections_after_commit) {
        return Ok(());
    }
    c.say("+OK Fake POP3 ready").await?;
    let (mut user, mut session, mut deleted) = (String::new(), None::<Vec<Mail>>, HashSet::<usize>::new());
    loop {
        let line = c.line().await?;
        c.record(&line);
        let options = data.lock().unwrap().options.clone();
        let parts: Vec<&str> = line.split_ascii_whitespace().collect();
        let command = parts.first().map(|p| p.to_ascii_uppercase()).unwrap_or_default();
        let number = parts.get(1).and_then(|n| n.parse::<usize>().ok()).unwrap_or(0);
        let snapshot = || Some(data.lock().unwrap().maildrop.clone());
        let mail = session.as_ref().and_then(|s| s.get(number.wrapping_sub(1))).filter(|_| !deleted.contains(&number)).cloned();
        match (command.as_str(), &session) {
            ("CAPA", _) if options.capa => {
                let mut lines = vec!["+OK Capability list follows".to_owned()];
                if c.mode() == TlsMode::StartTls && !c.is_tls() {
                    lines.push("STLS".into());
                }
                lines.push("USER".into());
                if options.sasl_plain {
                    lines.push("SASL PLAIN".into());
                }
                if options.xoauth2 {
                    lines.push("SASL XOAUTH2".into());
                }
                for (offered, name) in [(options.top, "TOP"), (options.uidl, "UIDL"), (options.expire_zero, "EXPIRE 0")] {
                    if offered {
                        lines.push(name.into());
                    }
                }
                if let (Some(delay), Some(_)) = (options.login_delay, &session) {
                    lines.push(format!("LOGIN-DELAY {delay}"));
                }
                lines.extend(["RESP-CODES".into(), "AUTH-RESP-CODE".into(), ".".into()]);
                c.say(&lines.join("\r\n")).await?;
            }
            ("STLS", None) if c.mode() == TlsMode::StartTls && !c.is_tls() => {
                let injected = options.inject_before_tls.unwrap_or_default();
                c.send(format!("+OK Begin TLS negotiation\r\n{injected}").as_bytes()).await?;
                c.upgrade().await?;
            }
            ("USER", None) if parts.len() == 2 => {
                user = parts[1].to_owned();
                c.say("+OK").await?;
            }
            ("PASS", None) if !user.is_empty() => {
                if user == USER && line.get(5..) == Some(PASSWORD) {
                    session = snapshot();
                    c.say("+OK Logged in").await?;
                } else {
                    c.say("-ERR [AUTH] Authentication failed").await?;
                }
            }
            ("AUTH", None) if parts.len() >= 2 => {
                let response = match parts.get(2) {
                    Some(response) => (*response).to_owned(),
                    None => {
                        c.say("+ ").await?;
                        c.line().await?
                    }
                };
                let good = match parts[1] {
                    "PLAIN" => check_plain(&response),
                    "XOAUTH2" => check_xoauth2(&response),
                    _ => false,
                };
                if good {
                    session = snapshot();
                    c.say("+OK Logged in").await?;
                } else {
                    c.say("-ERR [AUTH] Authentication failed").await?;
                }
            }
            ("STAT", Some(mails)) => {
                let live = || mails.iter().enumerate().filter(|(i, _)| !deleted.contains(&(i + 1)));
                let size: usize = live().map(|(_, m)| m.1.len()).sum();
                let nothing = options.stat_is_zero_after_refused_quit && data.lock().unwrap().quit_refused;
                c.say(&if nothing { "+OK 0 0".to_owned() } else { format!("+OK {} {size}", live().count()) }).await?;
            }
            ("LIST" | "UIDL", Some(mails)) if command == "LIST" || options.uidl => {
                let value = |mail: &Mail| {
                    if command == "UIDL" {
                        let wrong = options.wrong_uid_after_refused_quit.filter(|_| data.lock().unwrap().quit_refused);
                        wrong.filter(|(from, _)| *from == mail.0).map_or(mail.0.clone(), |(_, to)| to.to_owned())
                    } else {
                        options.announced_sizes.get(mail.0.as_str()).copied().unwrap_or(mail.1.len() as u64).to_string()
                    }
                };
                if parts.len() == 2 {
                    let answer = mail.map_or("-ERR no such message".to_owned(), |m| format!("+OK {number} {}", value(&m)));
                    c.say(&answer).await?;
                } else {
                    let live = mails.iter().enumerate().filter(|(i, _)| !deleted.contains(&(i + 1)));
                    let hidden =
                        options.hide_from_uidl_after_commit.filter(|_| command == "UIDL" && data.lock().unwrap().committed);
                    let shown = live.filter(|(_, m)| Some(m.0.as_str()) != hidden);
                    let lines: String = shown.enumerate().map(|(i, (_, m))| format!("{} {}\r\n", i + 1, value(m))).collect();
                    c.say(&format!("+OK\r\n{lines}.")).await?;
                }
            }
            ("TOP", Some(_)) if options.top && parts.len() == 3 => match mail {
                Some((uid, _)) if options.drop_on_top.contains(uid.as_str()) => return dropped(),
                Some((uid, raw)) => {
                    let whole = options.top_sends_whole_message.contains(uid.as_str());
                    let text = if whole { &raw } else { header_block(&raw) };
                    c.send(format!("+OK\r\n{}", multiline(text)).as_bytes()).await?;
                }
                None => c.say("-ERR no such message").await?,
            },
            ("RETR", Some(_)) => match mail {
                Some((_, raw)) => c.send(format!("+OK {} octets\r\n{}", raw.len(), multiline(&raw)).as_bytes()).await?,
                None => c.say("-ERR no such message").await?,
            },
            ("DELE", Some(_)) => match mail {
                Some((uid, _)) if !options.refuse_delete.contains(uid.as_str()) => {
                    deleted.insert(number);
                    c.say("+OK marked").await?;
                }
                _ => c.say("-ERR cannot delete").await?,
            },
            ("RSET", Some(_)) => {
                deleted.clear();
                c.say("+OK").await?;
            }
            ("NOOP", Some(_)) => c.say("+OK").await?,
            ("QUIT", None) => return c.say("+OK bye").await,
            ("QUIT", Some(mails)) => {
                if options.drop_before_quit_commit {
                    return dropped();
                }
                if options.quit_fails {
                    data.lock().unwrap().quit_refused = true;
                    return c.say("-ERR some deleted messages not removed").await;
                }
                {
                    let mut data = data.lock().unwrap();
                    let gone: HashSet<&str> = deleted.iter().map(|n| mails[n - 1].0.as_str()).collect();
                    data.maildrop.retain(|(uid, _)| !gone.contains(uid.as_str()));
                    data.committed |= !gone.is_empty();
                }
                return if options.drop_after_quit_commit { dropped() } else { c.say("+OK bye").await };
            }
            _ => c.say("-ERR unknown command").await?,
        }
    }
}
