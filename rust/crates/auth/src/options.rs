use std::time::Duration;

/// Limits of the system-browser flow (docs/security/oauth-security-checklist.md R3/R8).
#[derive(Clone, Debug)]
pub struct BrowserFlowOptions {
    /// How long the loopback listener waits for the redirect.
    pub interactive_timeout: Duration,
    /// Per-request limit of token, refresh and revocation calls.
    pub http_timeout: Duration,
    /// Time a browser has to send the headers of one callback connection.
    pub callback_read_timeout: Duration,
    pub max_response_bytes: usize,
    /// Invalid loopback requests tolerated before the sign-in is aborted. They never consume the pending flow.
    pub max_invalid_callback_requests: usize,
    /// Reject a Google callback without the RFC 9207 `iss`. A present `iss` is always compared.
    pub require_issuer_parameter: bool,
    /// Allowed skew for ID token `exp`/`iat`.
    pub clock_skew: Duration,
    /// Plain text of the static page shown after the redirect; localized by the desktop layer.
    pub callback_page_title: String,
    pub callback_page_message: String,
}

impl Default for BrowserFlowOptions {
    fn default() -> Self {
        Self {
            interactive_timeout: Duration::from_secs(600),
            http_timeout: Duration::from_secs(30),
            callback_read_timeout: Duration::from_secs(5),
            max_response_bytes: 64 * 1024,
            max_invalid_callback_requests: 20,
            require_issuer_parameter: false,
            clock_skew: Duration::from_secs(300),
            callback_page_title: "Sign-in finished".into(),
            callback_page_message: "You can close this browser tab and return to the application.".into(),
        }
    }
}

impl BrowserFlowOptions {
    pub fn validate(&self) -> Result<(), String> {
        let hour = Duration::from_secs(3600);
        let invalid = self.interactive_timeout.is_zero()
            || self.interactive_timeout > hour
            || self.http_timeout.is_zero()
            || self.callback_read_timeout.is_zero()
            || self.clock_skew > hour
            || self.max_response_bytes < 1024
            || self.max_invalid_callback_requests == 0
            || self.callback_page_title.trim().is_empty();
        if invalid { Err("The OAuth options contain an invalid limit.".into()) } else { Ok(()) }
    }
}

#[derive(Clone, Debug)]
pub struct AuthOptions {
    pub browser: BrowserFlowOptions,
    /// Caption of the window that hosts the Windows account picker.
    pub application_name: String,
    /// Off only for diagnostics: Microsoft then uses the system browser.
    pub use_windows_broker: bool,
    /// Declared to Entra as `xms_cc`, e.g. `cp1`. Empty by default: IMAP/POP have no claims-challenge channel
    /// (docs/authentication/microsoft.md section 7.2).
    pub client_capabilities: Vec<String>,
}

impl Default for AuthOptions {
    fn default() -> Self {
        Self {
            browser: Default::default(),
            application_name: mailmonitor_core::PRODUCT_NAME.into(),
            use_windows_broker: true,
            client_capabilities: vec![],
        }
    }
}

impl AuthOptions {
    pub fn interactive_timeout(&self) -> Duration {
        self.browser.interactive_timeout
    }
    pub fn validate(&self) -> Result<(), String> {
        self.browser.validate()?;
        let name = &self.application_name;
        if name.trim().is_empty() || name.chars().count() > 64 || name.chars().any(char::is_control) {
            return Err("The application name must be 1-64 printable characters.".into());
        }
        Ok(())
    }
}
