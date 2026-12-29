//! Protocol errors and their conversion to [`ProviderError`] categories (imap-pop3.md section 8).
//!
//! Messages never contain credentials. Server text is included only after control and bidi characters were removed, e-mail
//! addresses were masked and the text was cut.
use mailmonitor_core::authentication::{TokenError, TokenFailureKind};
use mailmonitor_core::providers::{ProviderError, ProviderErrorCategory as Category};
use mailmonitor_security::{redaction::redact, text::clean_single_line};
use std::io;

const MAX_SERVER_TEXT: usize = 200;

/// Answers that reliably mean "blocked by policy" and not "wrong password": RFC 5530 CONTACTADMIN, Gmail WEBALERT,
/// Exchange Online "BasicAuthBlocked" and explicit "is disabled" wording.
const POLICY_MARKERS: [&str; 11] = [
    "[contactadmin]",
    "[webalert",
    "basicauthblocked",
    "imap is disabled",
    "imap access is disabled",
    "imap4 is disabled",
    "pop is disabled",
    "pop3 is disabled",
    "pop access is disabled",
    "pop3 access is disabled",
    "[privacyrequired]",
];
const THROTTLE_MARKERS: [&str; 5] = ["[unavailable]", "[in-use]", "[login-delay]", "[sys/temp]", "[inuse]"];

/// A command the server answered with `NO`, `BAD` or `-ERR`. The connection stays usable.
#[derive(Debug)]
pub struct Refusal {
    /// `BAD`: the server does not know or understand the command.
    pub bad: bool,
    /// The response code without brackets in upper case, for example `TRYCREATE` or `SYS/TEMP`; empty when there is none.
    pub code: String,
    /// The answer with its code, as received.
    pub text: String,
}

#[derive(Debug)]
pub enum WireError {
    Cancelled,
    Timeout,
    /// The server closed the connection.
    Closed,
    Io(io::Error),
    TooLarge,
    /// The answer cannot be understood, so the state of the connection is unknown.
    Garbage,
    Refused(Refusal),
    Provider(ProviderError),
}
pub type WireResult<T> = Result<T, WireError>;

impl From<ProviderError> for WireError {
    fn from(error: ProviderError) -> Self {
        if error.is_cancelled() { Self::Cancelled } else { Self::Provider(error) }
    }
}
impl From<io::Error> for WireError {
    fn from(error: io::Error) -> Self {
        match error.kind() {
            io::ErrorKind::UnexpectedEof => Self::Closed,
            _ => Self::Io(error),
        }
    }
}
impl From<WireError> for ProviderError {
    fn from(error: WireError) -> Self {
        error.into_provider_error()
    }
}

impl WireError {
    pub fn provider(category: Category, message: impl Into<String>) -> Self {
        Self::Provider(ProviderError::new(category, message))
    }

    /// The connection is gone or cannot be used any more.
    pub fn is_connection_loss(&self) -> bool {
        matches!(self, Self::Timeout | Self::Closed | Self::Io(_) | Self::TooLarge | Self::Garbage)
    }

    pub fn into_provider_error(self) -> ProviderError {
        let new = |category, message: &str| ProviderError::new(category, message);
        match self {
            Self::Cancelled => ProviderError::cancelled(),
            Self::Timeout => new(Category::Network, "The server did not respond in time."),
            Self::Closed => new(Category::Network, "The server closed the connection."),
            Self::Io(error) => {
                new(Category::Network, &format!("The connection to the server failed ({}).", io_error_name(&error)))
            }
            Self::TooLarge => new(Category::LimitExceeded, "The server response exceeded a size limit."),
            Self::Garbage => new(Category::Protocol, "The server sent an unexpected response."),
            Self::Provider(error) => error,
            Self::Refused(refusal) => map_refusal(&refusal),
        }
    }
}

/// The names .NET uses for socket errors, so that messages stay the same.
pub fn io_error_name(error: &io::Error) -> &'static str {
    match error.kind() {
        io::ErrorKind::ConnectionRefused => "ConnectionRefused",
        io::ErrorKind::ConnectionReset => "ConnectionReset",
        io::ErrorKind::ConnectionAborted => "ConnectionAborted",
        io::ErrorKind::TimedOut => "TimedOut",
        io::ErrorKind::HostUnreachable => "HostUnreachable",
        io::ErrorKind::NetworkUnreachable => "NetworkUnreachable",
        io::ErrorKind::NetworkDown => "NetworkDown",
        // WSAHOST_NOT_FOUND, WSATRY_AGAIN, WSANO_DATA
        _ => match error.raw_os_error() {
            Some(11001) => "HostNotFound",
            Some(11002) => "TryAgain",
            Some(11004) => "NoData",
            _ => "SocketError",
        },
    }
}

/// Server text made safe for logs and for display.
pub fn safe_server_text(text: &str) -> String {
    redact(&clean_single_line(text, MAX_SERVER_TEXT))
}

fn contains_any(text: &str, markers: &[&str]) -> bool {
    let text = text.to_ascii_lowercase();
    markers.iter().any(|m| text.contains(m))
}

/// The server refused the sign-in. `alerts` are the `[ALERT]` texts seen meanwhile.
pub fn map_authentication(text: &str, alerts: &[String]) -> ProviderError {
    let text = std::iter::once(text).chain(alerts.iter().map(String::as_str)).collect::<Vec<_>>().join(" ");
    if contains_any(&text, &POLICY_MARKERS) {
        ProviderError::new(
            Category::PolicyBlocked,
            format!("The server refused the sign-in because of an account or organization policy: {}", safe_server_text(&text)),
        )
    } else if contains_any(&text, &THROTTLE_MARKERS) {
        ProviderError::new(
            Category::Throttled,
            format!("The server is temporarily refusing sign-in: {}", safe_server_text(&text)),
        )
    } else {
        ProviderError::new(Category::AuthenticationFailed, "The server rejected the credentials.")
    }
}

pub fn map_token(error: &TokenError) -> ProviderError {
    use TokenFailureKind as Kind;
    let (category, message) = match error.kind {
        Kind::Cancelled => return ProviderError::cancelled(),
        Kind::InteractionRequired | Kind::ConsentRequired | Kind::Revoked => {
            (Category::AuthenticationFailed, "Sign-in is required.")
        }
        Kind::PolicyBlocked => (Category::PolicyBlocked, "Sign-in is blocked by policy."),
        Kind::NotConfigured => (Category::Configuration, "OAuth is not configured for this account."),
        Kind::Network => (Category::Network, "The sign-in service could not be reached."),
        Kind::Unknown => (Category::Unknown, "Token acquisition failed."),
    };
    ProviderError::new(category, message)
}

fn map_refusal(refusal: &Refusal) -> ProviderError {
    if refusal.code == "AUTH" {
        return ProviderError::new(Category::AuthenticationFailed, "The server rejected the credentials.");
    }
    let safe = safe_server_text(&refusal.text);
    let suffix = if safe.is_empty() { ".".to_owned() } else { format!(": {safe}") };
    if contains_any(&refusal.text, &POLICY_MARKERS) {
        return ProviderError::new(
            Category::PolicyBlocked,
            format!("The server refused the request because of a policy{suffix}"),
        );
    }
    let code = refusal.code.split(' ').next().unwrap_or_default();
    let category = match code {
        "NONEXISTENT" | "TRYCREATE" => Category::NotFound,
        "CANNOT" | "CLIENTBUG" | "BADCHARSET" => Category::NotSupported,
        "LIMIT" | "INUSE" | "IN-USE" | "UNAVAILABLE" | "SERVERBUG" | "LOGIN-DELAY" | "SYS/TEMP" => Category::Throttled,
        "OVERQUOTA" => Category::LimitExceeded,
        _ if refusal.bad => Category::NotSupported,
        _ => Category::Protocol,
    };
    ProviderError::new(category, format!("The server rejected the command{suffix}"))
}
