use mailmonitor_core::providers::{ProviderError, ProviderErrorCategory, ProviderResult};
use rustls::pki_types::CertificateDer;
use std::time::Duration;

const MINUTE: Duration = Duration::from_secs(60);
/// RFC 2177 requires a new IDLE within 29 minutes.
const MAX_IDLE_REFRESH: Duration = Duration::from_secs(25 * 60);

/// Options of the IMAP and POP3 providers. Defaults follow docs/providers/imap-pop3.md.
#[derive(Clone, Debug)]
pub struct ProviderOptions {
    /// TCP connection, TLS handshake (including STARTTLS/STLS) and greeting together. 1 second to 10 minutes.
    pub connect_timeout: Duration,
    /// Longest silence of the server while a command runs. After it the connection counts as dead. 1 second to 10 minutes.
    pub operation_timeout: Duration,
    /// Trust anchors for servers of a private CA. They are used only when the operating system rejects a certificate for
    /// nothing but its chain. A wrong host name or an expired certificate is never accepted.
    pub additional_trusted_roots: Vec<CertificateDer<'static>>,
    /// Checks every certificate but the root for revocation online and refuses an unknown answer. Only tests with invented
    /// roots, which have no revocation server, may turn this off; there is no user setting. It is always on for certificates
    /// that the roots of the operating system vouch for. No effect outside Windows, see `tls`.
    pub check_certificate_revocation: bool,
    /// How long one IDLE command may run before it is sent again; at most 25 minutes are used.
    pub idle_refresh_interval: Duration,
    /// How much longer than planned an IDLE may take before the connection counts as dead.
    pub idle_watchdog_grace: Duration,
    /// Servers without `TOP`: messages up to this size are read with `RETR` for their headers. Zero turns this off.
    pub pop3_header_fallback_max_bytes: u64,
    /// Largest accepted `TOP n 0` answer, checked while it arrives.
    pub pop3_header_max_bytes: u64,
    /// Messages per IMAP FETCH command, 1 to 5000.
    pub fetch_batch_size: usize,
    /// How often a lost IMAP connection is opened again within one reading call, 0 to 5. Writes are never repeated.
    pub max_reconnect_attempts: u32,
    /// Header fields read together with the metadata for rules.
    pub rule_header_names: Vec<String>,
}

impl Default for ProviderOptions {
    fn default() -> Self {
        let names = [
            "From",
            "Reply-To",
            "Return-Path",
            "To",
            "Cc",
            "Subject",
            "Date",
            "Message-ID",
            "List-Id",
            "Authentication-Results",
            "Content-Type",
        ];
        Self {
            connect_timeout: 2 * MINUTE,
            operation_timeout: 2 * MINUTE,
            additional_trusted_roots: vec![],
            check_certificate_revocation: true,
            idle_refresh_interval: 9 * MINUTE,
            idle_watchdog_grace: 2 * MINUTE,
            pop3_header_fallback_max_bytes: 256 * 1024,
            pop3_header_max_bytes: 512 * 1024,
            fetch_batch_size: 500,
            max_reconnect_attempts: 1,
            rule_header_names: names.map(str::to_owned).to_vec(),
        }
    }
}

impl ProviderOptions {
    pub(crate) fn validate(&self) -> ProviderResult<()> {
        let timeout = Duration::from_secs(1)..=10 * MINUTE;
        let field_name = |name: &String| !name.is_empty() && name.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'-');
        let problem = if !timeout.contains(&self.connect_timeout) {
            "The connect timeout must be between 1 second and 10 minutes."
        } else if !timeout.contains(&self.operation_timeout) {
            "The operation timeout must be between 1 second and 10 minutes."
        } else if self.idle_refresh_interval.is_zero() {
            "The IDLE refresh interval must be positive."
        } else if self.pop3_header_max_bytes == 0 {
            "The POP3 header limit must be positive."
        } else if !(1..=5000).contains(&self.fetch_batch_size) {
            "The fetch batch size must be between 1 and 5000."
        } else if self.max_reconnect_attempts > 5 {
            "At most 5 reconnect attempts are allowed."
        } else if !self.rule_header_names.iter().all(field_name) {
            "A rule header name is not valid."
        } else {
            return Ok(());
        };
        Err(ProviderError::new(ProviderErrorCategory::Configuration, problem))
    }

    pub(crate) fn effective_idle_refresh(&self) -> Duration {
        self.idle_refresh_interval.min(MAX_IDLE_REFRESH)
    }
}
