//! One-shot HTTP/1.1 receiver for the RFC 8252 loopback redirect (oauth-security-checklist R1-R8). Binds only to the
//! loopback interface on an OS-assigned port, accepts exactly one `GET /` with the expected `Host` and `state`, answers
//! with a static page, and rejects everything else without consuming the pending flow.
use crate::options::BrowserFlowOptions;
use mailmonitor_core::CancellationToken;
use std::{collections::HashMap, fmt, io, net::SocketAddr, sync::Arc};
use subtle::ConstantTimeEq;
use tokio::{
    io::{AsyncReadExt, AsyncWriteExt},
    net::{TcpListener, TcpSocket, TcpStream},
    task::JoinSet,
};
use tracing::{debug, warn};
use zeroize::Zeroizing;

const MAX_HEADER_BYTES: usize = 8 * 1024;
const MAX_CONNECTIONS: usize = 8;

/// How the redirect URI names the loopback interface.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum RedirectStyle {
    /// `http://127.0.0.1:{port}/` (Google).
    Address,
    /// `http://localhost:{port}`: Entra ignores the port only for the registered `http://localhost`.
    Localhost,
}

pub(crate) struct AuthorizationCallback {
    pub code: Option<Zeroizing<String>>,
    pub error: Option<String>,
    /// Provider text. Only used to find an AADSTS number; never shown or logged.
    pub error_description: Option<String>,
    pub error_subcode: Option<String>,
    /// RFC 9207.
    pub issuer: Option<String>,
}
impl fmt::Debug for AuthorizationCallback {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str("AuthorizationCallback([REDACTED])")
    }
}

#[derive(Debug, PartialEq, Eq)]
pub(crate) enum CallbackError {
    Cancelled,
    TooManyInvalidRequests,
}

pub(crate) struct LoopbackListener {
    listener: TcpListener,
    expected_host: String,
    pub redirect_uri: String,
}

struct Expected {
    host: String,
    state: Zeroizing<String>,
    title: String,
    message: String,
}

enum Outcome {
    Valid(AuthorizationCallback),
    Invalid,
    Dropped,
}

impl LoopbackListener {
    /// IPv4 loopback first, IPv6 loopback only when IPv4 fails.
    pub fn start(style: RedirectStyle) -> io::Result<Self> {
        let listener = bind(([127, 0, 0, 1], 0).into()).or_else(|e| {
            warn!(error = ?e.kind(), "binding the sign-in listener to 127.0.0.1 failed; falling back to [::1]");
            bind((std::net::Ipv6Addr::LOCALHOST, 0).into())
        })?;
        let address = listener.local_addr()?;
        let (expected_host, path) = match style {
            RedirectStyle::Address => (address.to_string(), "/"),
            RedirectStyle::Localhost => (format!("localhost:{}", address.port()), ""),
        };
        Ok(Self { listener, redirect_uri: format!("http://{expected_host}{path}"), expected_host })
    }

    /// Consumes the listener, so the port is closed when the flow ends.
    pub async fn wait_for_callback(
        self,
        expected_state: &str,
        options: &BrowserFlowOptions,
        cancel: &CancellationToken,
    ) -> Result<AuthorizationCallback, CallbackError> {
        let expected = Arc::new(Expected {
            host: self.expected_host.clone(),
            state: Zeroizing::new(expected_state.to_owned()),
            title: options.callback_page_title.clone(),
            message: options.callback_page_message.clone(),
        });
        let mut connections = JoinSet::new();
        let mut invalid = 0;
        loop {
            tokio::select! {
                biased;
                () = cancel.cancelled() => return Err(CallbackError::Cancelled),
                Some(result) = connections.join_next() => match result.unwrap_or(Outcome::Dropped) {
                    Outcome::Valid(callback) => return Ok(callback),
                    Outcome::Dropped => debug!("a connection to the sign-in listener was dropped"),
                    Outcome::Invalid => {
                        invalid += 1;
                        if invalid >= options.max_invalid_callback_requests {
                            warn!(count = invalid, "sign-in aborted after invalid requests to the redirect listener");
                            return Err(CallbackError::TooManyInvalidRequests);
                        }
                    }
                },
                accepted = self.listener.accept() => match accepted {
                    Ok((stream, _)) if connections.len() < MAX_CONNECTIONS => {
                        let (expected, timeout) = (expected.clone(), options.callback_read_timeout);
                        connections.spawn(async move { handle(stream, &expected, timeout).await.unwrap_or(Outcome::Dropped) });
                    }
                    Ok(_) => {}
                    // A failed accept concerns one connection; do not spin on a persistent failure.
                    Err(_) => tokio::time::sleep(std::time::Duration::from_millis(50)).await,
                },
            }
        }
    }
}

fn bind(address: SocketAddr) -> io::Result<TcpListener> {
    let socket = if address.is_ipv4() { TcpSocket::new_v4()? } else { TcpSocket::new_v6()? };
    set_exclusive(&socket)?;
    socket.bind(address)?;
    socket.listen(MAX_CONNECTIONS as u32)
}

/// `SO_EXCLUSIVEADDRUSE`: no other socket can bind the port while the flow is pending.
#[cfg(windows)]
fn set_exclusive(socket: &TcpSocket) -> io::Result<()> {
    use std::os::windows::io::AsRawSocket;
    use windows::Win32::Networking::WinSock::{SO_EXCLUSIVEADDRUSE, SOCKET, SOL_SOCKET, setsockopt};
    let handle = SOCKET(socket.as_raw_socket() as usize);
    // SAFETY: the handle is owned by `socket`, which outlives the call, and the option value is a 4-byte BOOL.
    let result = unsafe { setsockopt(handle, SOL_SOCKET, SO_EXCLUSIVEADDRUSE, Some(&1i32.to_ne_bytes())) };
    if result == 0 { Ok(()) } else { Err(io::Error::last_os_error()) }
}

/// Nothing sets `SO_REUSEADDR` on these sockets, so other systems need no change.
#[cfg(not(windows))]
fn set_exclusive(_: &TcpSocket) -> io::Result<()> {
    Ok(())
}

async fn handle(mut stream: TcpStream, expected: &Expected, read_timeout: std::time::Duration) -> io::Result<Outcome> {
    let head = tokio::time::timeout(read_timeout, read_head(&mut stream)).await.map_err(|_| io::ErrorKind::TimedOut)??;
    let result = match &head {
        None => Err("header-too-large"),
        Some(head) => evaluate(head, expected),
    };
    match result {
        Ok(callback) => {
            let (title, message) = (escape_html(&expected.title), escape_html(&expected.message));
            let body = format!(
                "<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>{title}</title></head><body><h1>{title}</h1><p>{message}</p></body></html>"
            );
            // The code is valid even when the browser goes away before it got the page.
            let _ = tokio::time::timeout(read_timeout, respond(&mut stream, "200 OK", &body)).await;
            Ok(Outcome::Valid(callback))
        }
        Err(reason) => {
            // Only the category is logged; never the path, query or state.
            warn!(reason, "rejected a request to the sign-in redirect listener");
            let status = match reason {
                "header-too-large" => "431 Request Header Fields Too Large",
                "method" => "405 Method Not Allowed",
                "path" => "404 Not Found",
                _ => "400 Bad Request",
            };
            let body = format!(
                "<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>Error</title></head><body><p>{status}</p></body></html>"
            );
            let _ = tokio::time::timeout(read_timeout, respond(&mut stream, status, &body)).await;
            Ok(Outcome::Invalid)
        }
    }
}

fn evaluate(head: &[u8], expected: &Expected) -> Result<AuthorizationCallback, &'static str> {
    let request = parse_request(head).ok_or("malformed")?;
    if request.method != "GET" {
        return Err("method");
    }
    if request.path != "/" {
        return Err("path");
    }
    if !request.host.is_some_and(|h| h.eq_ignore_ascii_case(&expected.host)) {
        return Err("host");
    }
    let mut query = request.query.ok_or("query")?;
    let state = query.remove("state").ok_or("state")?;
    if !bool::from(state.as_bytes().ct_eq(expected.state.as_bytes())) {
        return Err("state");
    }
    let mut take = |name: &str| query.remove(name).filter(|v| !v.is_empty());
    let (code, error) = (take("code").map(Zeroizing::new), take("error"));
    if code.is_none() && error.is_none() {
        return Err("no-code");
    }
    Ok(AuthorizationCallback {
        code,
        error,
        error_description: take("error_description"),
        error_subcode: take("error_subcode"),
        issuer: query.remove("iss"),
    })
}

/// `None` when the head exceeds the limit.
async fn read_head(stream: &mut TcpStream) -> io::Result<Option<Zeroizing<Vec<u8>>>> {
    let mut buffer = Zeroizing::new(vec![0u8; MAX_HEADER_BYTES]);
    let mut length = 0;
    while length < buffer.len() {
        let read = stream.read(&mut buffer[length..]).await?;
        if read == 0 {
            return Err(io::ErrorKind::UnexpectedEof.into());
        }
        let search = length.saturating_sub(3);
        length += read;
        if let Some(end) = buffer[search..length].windows(4).position(|w| w == b"\r\n\r\n") {
            buffer.truncate(search + end);
            return Ok(Some(buffer));
        }
    }
    Ok(None)
}

async fn respond(stream: &mut TcpStream, status: &str, body: &str) -> io::Result<()> {
    let response = format!(
        "HTTP/1.1 {status}\r\n\
         Content-Type: text/html; charset=utf-8\r\n\
         Content-Length: {}\r\n\
         Cache-Control: no-store\r\n\
         Pragma: no-cache\r\n\
         Content-Security-Policy: default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'\r\n\
         X-Content-Type-Options: nosniff\r\n\
         X-Frame-Options: DENY\r\n\
         Referrer-Policy: no-referrer\r\n\
         Connection: close\r\n\r\n{body}",
        body.len()
    );
    stream.write_all(response.as_bytes()).await?;
    stream.shutdown().await
}

fn escape_html(text: &str) -> String {
    let mut result = String::with_capacity(text.len());
    for c in text.chars() {
        match c {
            '&' => result.push_str("&amp;"),
            '<' => result.push_str("&lt;"),
            '>' => result.push_str("&gt;"),
            '"' => result.push_str("&quot;"),
            '\'' => result.push_str("&#39;"),
            c => result.push(c),
        }
    }
    result
}

pub(crate) struct ParsedRequest<'a> {
    pub method: &'a str,
    pub path: &'a str,
    pub host: Option<&'a str>,
    pub query: Option<HashMap<String, String>>,
}

/// `None` for anything that is not a well-formed HTTP/1.x request with exactly one or no `Host`.
pub(crate) fn parse_request(head: &[u8]) -> Option<ParsedRequest<'_>> {
    if head.iter().any(|&b| b > 0x7e || (b < 0x20 && !matches!(b, b'\r' | b'\n' | b'\t'))) {
        return None;
    }
    let mut lines = std::str::from_utf8(head).ok()?.split("\r\n");
    let mut parts = lines.next()?.split(' ');
    let (method, target, version) = (parts.next()?, parts.next()?, parts.next()?);
    if parts.next().is_some() || !matches!(version, "HTTP/1.1" | "HTTP/1.0") || !target.starts_with('/') {
        return None;
    }
    let mut host = None;
    for line in lines {
        let (name, value) = line.split_once(':').filter(|(name, _)| !name.is_empty())?;
        if name.eq_ignore_ascii_case("host") && host.replace(value.trim()).is_some() {
            return None;
        }
    }
    let (path, query) = target.split_once('?').unwrap_or((target, ""));
    Some(ParsedRequest { method, path, host, query: parse_query(query) })
}

/// Strict form decoding: duplicates (RFC 6749 section 3.1), bad escapes and invalid UTF-8 are refused.
pub(crate) fn parse_query(query: &str) -> Option<HashMap<String, String>> {
    let query = query.split('#').next().unwrap_or("");
    let mut result = HashMap::new();
    for pair in query.split('&').filter(|p| !p.is_empty()) {
        let (name, value) = pair.split_once('=').unwrap_or((pair, ""));
        if result.insert(decode(name)?, decode(value)?).is_some() {
            return None;
        }
    }
    Some(result)
}

fn decode(text: &str) -> Option<String> {
    let mut result = Vec::with_capacity(text.len());
    let mut bytes = text.bytes();
    while let Some(byte) = bytes.next() {
        result.push(match byte {
            b'+' => b' ',
            b'%' => {
                let mut digit = || bytes.next().and_then(|b| (b as char).to_digit(16));
                (digit()? * 16 + digit()?) as u8
            }
            other => other,
        });
    }
    String::from_utf8(result).ok()
}
