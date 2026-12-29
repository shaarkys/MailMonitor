//! One POP3 session (RFC 1939, RFC 2449, RFC 2595, RFC 5034).
//!
//! Every answer has a size limit that is checked while the data arrives. The answer to `QUIT` is reported, because the server
//! deletes messages only when it accepts that command.
use super::is_valid_uid;
use crate::{
    auth::{self, Credentials, ProviderContext},
    errors::{Refusal, WireError, WireResult},
    net::Transport,
    sasl::Sasl,
};
use base64::{Engine, engine::general_purpose::STANDARD};
use mailmonitor_core::CancellationToken;
use mailmonitor_core::authentication::OAuthResource;
use mailmonitor_core::providers::ProviderErrorCategory as Category;
use std::collections::HashSet;
use std::time::Duration;
use tracing::info;
use zeroize::Zeroizing;

const MAX_LINE: usize = 8 * 1024;
const MAX_CAPABILITIES: u64 = 64 * 1024;
/// For `LIST` and `UIDL`: more than 500,000 messages.
const MAX_LISTING: u64 = 48 * 1024 * 1024;
/// RFC 2449: a command line has at most 255 octets.
const MAX_COMMAND: usize = 255;
const MAX_SASL_ROUNDS: usize = 8;

/// What the server says about itself in `CAPA`; empty when it does not know that command.
#[derive(Clone, Debug, Default)]
pub struct Capabilities {
    pub top: bool,
    uidl: bool,
    stls: bool,
    mechanisms: Vec<String>,
    /// `EXPIRE 0`: the server may delete every message that was retrieved with `RETR`.
    pub expires_on_retrieve: bool,
    pub login_delay: Duration,
}

impl Capabilities {
    fn parse(text: &[u8]) -> Self {
        let mut result = Self::default();
        for line in String::from_utf8_lossy(text).lines() {
            let mut words = line.split_ascii_whitespace();
            let Some(name) = words.next() else { continue };
            match name.to_ascii_uppercase().as_str() {
                "TOP" => result.top = true,
                "UIDL" => result.uidl = true,
                "STLS" => result.stls = true,
                "SASL" => result.mechanisms = words.map(str::to_ascii_uppercase).collect(),
                "EXPIRE" => result.expires_on_retrieve = words.next().is_some_and(|v| v.parse::<u64>() == Ok(0)),
                "LOGIN-DELAY" => {
                    let seconds = words.next().and_then(|v| v.parse::<u32>().ok()).unwrap_or(0);
                    result.login_delay = Duration::from_secs(seconds.into());
                }
                _ => {}
            }
        }
        result
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum QuitResult {
    Accepted,
    Refused,
    /// No answer: the server may or may not have carried out the deletions.
    Unknown,
}

pub struct Pop3Client {
    transport: Transport,
    pub capabilities: Capabilities,
    pub count: u32,
    pub supports_uids: bool,
}

impl Pop3Client {
    /// Connects, signs in and reads the state of the mailbox.
    pub async fn open(ctx: &ProviderContext, resource: Option<&OAuthResource>, cancel: &CancellationToken) -> WireResult<Self> {
        let starttls = ctx
            .account
            .server
            .as_ref()
            .is_some_and(|s| s.security == mailmonitor_core::accounts::TransportSecurity::StartTlsRequired);
        let mut client = ctx
            .connect(
                cancel,
                async |plain| {
                    status(plain, cancel).await?;
                    if !read_capabilities(plain, cancel).await?.stls {
                        return Ok(false);
                    }
                    plain.write(b"STLS\r\n", cancel).await?;
                    match status(plain, cancel).await {
                        Ok(_) => Ok(true),
                        Err(WireError::Refused(_)) => Ok(false),
                        Err(error) => Err(error),
                    }
                },
                async |mut transport| {
                    if !starttls {
                        status(&mut transport, cancel).await?;
                    }
                    // What was said before TLS does not count.
                    let capabilities = read_capabilities(&mut transport, cancel).await?;
                    Ok(Self { transport, capabilities, count: 0, supports_uids: false })
                },
            )
            .await?;
        client.sign_in(ctx, resource, cancel).await?;
        client.capabilities = read_capabilities(&mut client.transport, cancel).await?;
        client.command("STAT", cancel).await?;
        let stat = status(&mut client.transport, cancel).await?;
        client.count = stat.split_ascii_whitespace().next().and_then(|n| n.parse().ok()).ok_or(WireError::Garbage)?;
        client.supports_uids = client.capabilities.uidl;
        if !client.supports_uids && client.count > 0 {
            client.supports_uids = match client.uid(0, cancel).await {
                Ok(_) => true,
                Err(WireError::Refused(_)) => false,
                Err(error) => return Err(error),
            };
        }
        Ok(client)
    }

    async fn sign_in(
        &mut self,
        ctx: &ProviderContext,
        resource: Option<&OAuthResource>,
        cancel: &CancellationToken,
    ) -> WireResult<()> {
        if !self.transport.is_tls() {
            return Err(WireError::provider(Category::TlsFailure, "Refusing to send credentials without TLS."));
        }
        let name = match ctx.credentials(resource, &self.capabilities.mechanisms, false, cancel).await? {
            Credentials::Sasl(mut sasl) => {
                self.sasl(ctx, &mut sasl, cancel).await?;
                sasl.name()
            }
            Credentials::Command { user, password } => {
                for (verb, value) in [("USER", user.as_str()), ("PASS", password.as_str())] {
                    // A line end would start a second command.
                    if value.contains(['\r', '\n', '\0']) {
                        return Err(WireError::provider(
                            Category::AuthenticationFailed,
                            "The user name or password contains characters that cannot be sent.",
                        ));
                    }
                    let line = Zeroizing::new(format!("{verb} {value}\r\n"));
                    self.transport.write(line.as_bytes(), cancel).await?;
                    status(&mut self.transport, cancel).await.map_err(|error| refused_sign_in(ctx, error))?;
                }
                "USER/PASS"
            }
        };
        info!(account = %ctx.id(), mechanism = name, "authenticated");
        Ok(())
    }

    async fn sasl(&mut self, ctx: &ProviderContext, sasl: &mut Sasl, cancel: &CancellationToken) -> WireResult<()> {
        let mut line = Zeroizing::new(format!("AUTH {}", sasl.name()));
        let mut held = None;
        if sasl.has_initial_response() {
            let first = sasl.respond(b"").await.map_err(|_| auth::not_confirmed())?;
            let first = Zeroizing::new(STANDARD.encode(&*first));
            if line.len() + 1 + first.len() + 2 <= MAX_COMMAND {
                *line = format!("{} {}", *line, *first);
            } else {
                held = Some(first);
            }
        }
        line.push_str("\r\n");
        self.transport.write(line.as_bytes(), cancel).await?;
        for _ in 0..MAX_SASL_ROUNDS {
            let answer = self.transport.read_line(64 * 1024, cancel).await?;
            if let Some(challenge) = continuation(&answer) {
                let reply = match held.take() {
                    Some(first) => first,
                    None => {
                        let challenge = STANDARD.decode(challenge).map_err(|_| WireError::Garbage)?;
                        let reply = sasl.respond(&challenge).await.map_err(|_| auth::not_confirmed())?;
                        Zeroizing::new(STANDARD.encode(&*reply))
                    }
                };
                let line = Zeroizing::new(format!("{}\r\n", *reply));
                self.transport.write(line.as_bytes(), cancel).await?;
                continue;
            }
            parse_status(&answer).map_err(|error| refused_sign_in(ctx, error))?;
            return if sasl.is_complete() { Ok(()) } else { Err(auth::not_confirmed()) };
        }
        Err(WireError::Garbage)
    }

    async fn command(&mut self, line: &str, cancel: &CancellationToken) -> WireResult<()> {
        self.transport.write(format!("{line}\r\n").as_bytes(), cancel).await
    }

    /// Sizes from `LIST` in the order of the message numbers.
    pub async fn sizes(&mut self, cancel: &CancellationToken) -> WireResult<Vec<u64>> {
        if self.count == 0 {
            return Ok(vec![]);
        }
        let lines = self.listing("LIST", cancel).await?;
        lines.iter().map(|v| v.split(' ').next().and_then(|s| s.parse().ok()).ok_or(WireError::Garbage)).collect()
    }

    /// Unique identifiers from `UIDL` in the order of the message numbers.
    pub async fn uids(&mut self, cancel: &CancellationToken) -> WireResult<Vec<String>> {
        if self.count == 0 { Ok(vec![]) } else { self.listing("UIDL", cancel).await }
    }

    /// Asks for `UIDL` even when `STAT` counted no message, and returns the identifiers only when both answers agree and every
    /// identifier is usable and unique. Only such a listing proves that a message is gone.
    pub async fn complete_uids(&mut self, cancel: &CancellationToken) -> WireResult<Option<HashSet<String>>> {
        let listed = self.listing("UIDL", cancel).await?;
        let count = listed.len();
        let unique: HashSet<String> = listed.into_iter().filter(|uid| is_valid_uid(uid)).collect();
        Ok((count == self.count as usize && unique.len() == count).then_some(unique))
    }

    /// The numbers must be 1, 2, 3 and so on: a gap would attach a value to the wrong message.
    async fn listing(&mut self, command: &str, cancel: &CancellationToken) -> WireResult<Vec<String>> {
        self.command(command, cancel).await?;
        status(&mut self.transport, cancel).await?;
        let text = read_multiline(&mut self.transport, MAX_LISTING, cancel).await?;
        let mut values = vec![];
        for line in text.split(|b| *b == b'\n').filter(|l| !l.trim_ascii().is_empty()) {
            let line = String::from_utf8_lossy(line);
            let (number, value) = line.trim().split_once(' ').unwrap_or((line.trim(), ""));
            if number.parse() != Ok(values.len() + 1) {
                return Err(WireError::Garbage);
            }
            values.push(value.trim().to_owned());
        }
        Ok(values)
    }

    async fn single(&mut self, command: &str, index: usize, cancel: &CancellationToken) -> WireResult<String> {
        self.command(&format!("{command} {}", index + 1), cancel).await?;
        let answer = status(&mut self.transport, cancel).await?;
        let (number, value) = answer.trim().split_once(' ').ok_or(WireError::Garbage)?;
        if number.parse() != Ok(index + 1) {
            return Err(WireError::Garbage);
        }
        Ok(value.trim().to_owned())
    }

    pub async fn uid(&mut self, index: usize, cancel: &CancellationToken) -> WireResult<String> {
        self.single("UIDL", index, cancel).await
    }

    pub async fn size(&mut self, index: usize, cancel: &CancellationToken) -> WireResult<u64> {
        let answer = self.single("LIST", index, cancel).await?;
        answer.split(' ').next().and_then(|s| s.parse().ok()).ok_or(WireError::Garbage)
    }

    /// `TOP n 0`. `TooLarge` when the server sends more than `max` bytes; the session is unusable then.
    pub async fn top(&mut self, index: usize, max: u64, cancel: &CancellationToken) -> WireResult<Vec<u8>> {
        self.content(&format!("TOP {} 0", index + 1), max, cancel).await
    }

    /// `RETR`, with the same limit as [`Self::top`].
    pub async fn retrieve(&mut self, index: usize, max: u64, cancel: &CancellationToken) -> WireResult<Vec<u8>> {
        self.content(&format!("RETR {}", index + 1), max, cancel).await
    }

    async fn content(&mut self, command: &str, max: u64, cancel: &CancellationToken) -> WireResult<Vec<u8>> {
        self.command(command, cancel).await?;
        status(&mut self.transport, cancel).await?;
        read_multiline(&mut self.transport, max, cancel).await
    }

    /// Marks one message. The server deletes it only after an accepted `QUIT`.
    pub async fn delete(&mut self, index: usize, cancel: &CancellationToken) -> WireResult<()> {
        self.command(&format!("DELE {}", index + 1), cancel).await?;
        status(&mut self.transport, cancel).await.map(drop)
    }

    /// Ends the session regularly. Not cancellable: with marked messages the result must be known.
    pub async fn quit(mut self) -> QuitResult {
        let never = CancellationToken::new();
        let result = match self.command("QUIT", &never).await {
            Ok(()) => match status(&mut self.transport, &never).await {
                Ok(_) => QuitResult::Accepted,
                Err(WireError::Refused(_)) => QuitResult::Refused,
                Err(_) => QuitResult::Unknown,
            },
            Err(_) => QuitResult::Unknown,
        };
        self.transport.close().await;
        result
    }

    /// Closes the connection without `QUIT`: the server deletes nothing.
    pub async fn abort(self) {
        self.transport.close().await;
    }
}

fn refused_sign_in(ctx: &ProviderContext, error: WireError) -> WireError {
    match error {
        WireError::Refused(refusal) => auth::rejected(ctx.id(), &refusal.text, &[]),
        other => other,
    }
}

/// The data of a `+ ...` line; `+OK` is no continuation.
fn continuation(line: &[u8]) -> Option<&[u8]> {
    let rest = line.strip_prefix(b"+")?;
    if rest.is_empty() { Some(rest) } else { rest.strip_prefix(b" ").map(<[u8]>::trim_ascii) }
}

async fn status(transport: &mut Transport, cancel: &CancellationToken) -> WireResult<String> {
    parse_status(&transport.read_line(MAX_LINE, cancel).await?)
}

/// The text after `+OK`, or the refusal of `-ERR`.
fn parse_status(line: &[u8]) -> WireResult<String> {
    let text = String::from_utf8_lossy(line);
    let (word, rest) = text.split_once(' ').unwrap_or((&text, ""));
    let rest = rest.trim();
    if word.eq_ignore_ascii_case("+OK") {
        Ok(rest.to_owned())
    } else if word.eq_ignore_ascii_case("-ERR") {
        let code = rest
            .strip_prefix('[')
            .and_then(|r| r.split_once(']'))
            .map_or_else(String::new, |(code, _)| code.to_ascii_uppercase());
        Err(WireError::Refused(Refusal { bad: false, code, text: rest.to_owned() }))
    } else {
        Err(WireError::Garbage)
    }
}

async fn read_capabilities(transport: &mut Transport, cancel: &CancellationToken) -> WireResult<Capabilities> {
    transport.write(b"CAPA\r\n", cancel).await?;
    match status(transport, cancel).await {
        Ok(_) => Ok(Capabilities::parse(&read_multiline(transport, MAX_CAPABILITIES, cancel).await?)),
        Err(WireError::Refused(_)) => Ok(Capabilities::default()),
        Err(error) => Err(error),
    }
}

/// The lines up to the single dot, without the added dots.
async fn read_multiline(transport: &mut Transport, max: u64, cancel: &CancellationToken) -> WireResult<Vec<u8>> {
    let max = usize::try_from(max).unwrap_or(usize::MAX);
    let mut content = Vec::new();
    loop {
        // One more for the dot in front.
        let line = transport.read_raw_line((max - content.len()).saturating_add(1), cancel).await?;
        let line = match line.strip_prefix(b".") {
            Some(b"\r\n" | b"\n") => return Ok(content),
            Some(rest) => rest,
            None => &line,
        };
        if content.len() + line.len() > max {
            return Err(WireError::TooLarge);
        }
        content.extend_from_slice(line);
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::net::Stream;
    use tokio::io::AsyncWriteExt;
    use tokio::net::{TcpListener, TcpStream};

    async fn read(data: Vec<u8>, max: u64) -> WireResult<Vec<u8>> {
        let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let address = listener.local_addr().unwrap();
        let server = tokio::spawn(async move {
            let (mut socket, _) = listener.accept().await.unwrap();
            let _ = socket.write_all(&data).await;
        });
        let stream = TcpStream::connect(address).await.unwrap();
        let mut transport = Transport::new(Stream::Plain(stream), Duration::from_secs(10));
        let result = read_multiline(&mut transport, max, &CancellationToken::new()).await;
        server.await.unwrap();
        result
    }

    /// Replaces ByteLimitProgressTests: the limit holds while the data arrives.
    #[tokio::test]
    async fn multiline_answers_are_bounded_and_unstuffed() {
        let data = b"a\r\n..b\r\n.c\nlast\r\n.\r\n".to_vec();
        assert_eq!(read(data.clone(), 100).await.unwrap(), b"a\r\n.b\r\nc\nlast\r\n");
        assert_eq!(read(data.clone(), 15).await.unwrap().len(), 15);
        assert!(matches!(read(data, 14).await, Err(WireError::TooLarge)));
        assert_eq!(read(b".\r\n".to_vec(), 0).await.unwrap(), b"");
        // One endless line and many short lines.
        assert!(matches!(read(vec![b'x'; 200_000], 1000).await, Err(WireError::TooLarge)));
        assert!(matches!(read(b"xy\r\n".repeat(1000), 1000).await, Err(WireError::TooLarge)));
        assert!(matches!(read(b"cut".to_vec(), 1000).await, Err(WireError::Closed)));
    }

    #[test]
    fn status_and_capabilities() {
        assert_eq!(parse_status(b"+OK 2 320").unwrap(), "2 320");
        let Err(WireError::Refused(refusal)) = parse_status(b"-ERR [SYS/TEMP] later") else { panic!() };
        assert_eq!(refusal.code, "SYS/TEMP");
        assert!(matches!(parse_status(b"* OK"), Err(WireError::Garbage)));
        assert_eq!(continuation(b"+ YQ=="), Some(&b"YQ=="[..]));
        assert_eq!(continuation(b"+OK"), None);
        let caps = Capabilities::parse(b"TOP\r\nuidl\r\nSASL PLAIN xoauth2\r\nEXPIRE 0 USER\r\nLOGIN-DELAY 900\r\n");
        assert!(caps.top && caps.uidl && caps.expires_on_retrieve && !caps.stls);
        assert_eq!(caps.mechanisms, ["PLAIN", "XOAUTH2"]);
        assert_eq!(caps.login_delay, Duration::from_secs(900));
        assert!(!Capabilities::parse(b"EXPIRE NEVER\r\n").expires_on_retrieve);
    }
}
