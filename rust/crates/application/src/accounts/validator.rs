//! Structural validation of account definitions. Neither the codes nor their texts contain credential material.
use mailmonitor_core::accounts::{AccountSettings, AuthenticationKind, MINIMUM_POLL_INTERVAL, MailProtocol};

/// Machine-readable validation problems; the UI maps each one to a localized message.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub enum AccountValidationError {
    DisplayNameRequired,
    ServerRequired,
    HostRequired,
    HostContainsWhitespace,
    HostHasSchemeOrPath,
    PortOutOfRange,
    AuthenticationRequired,
    PasswordNotSupportedForProtocol,
    OAuthNotSupportedForMock,
    OAuthSettingsRequired,
    OAuthRequiredForProtocol,
    PollIntervalTooShort,
    EmailAddressInvalid,
    MonitoredFolderEmpty,
    ColorInvalid,
    DuplicateAccountId,
    PasswordEmpty,
    PasswordNotApplicable,
    /// The server host of a password account changed without a new password.
    PasswordRequiredForHostChange,
    /// The server of an OAuth account is bound to its sign-in provider.
    OAuthServerChangeNotAllowed,
    ProtocolChangeNotSupported,
}

impl AccountValidationError {
    /// Invariant English description (logs and tests; the UI localizes the code).
    pub fn describe(self) -> &'static str {
        match self {
            Self::DisplayNameRequired => "Display name must not be empty.",
            Self::ServerRequired => "Server settings are required for IMAP and POP3 accounts.",
            Self::HostRequired => "Server host name must not be empty.",
            Self::HostContainsWhitespace => "Server host name must not contain whitespace.",
            Self::HostHasSchemeOrPath => "Server host name must be a plain host name without a scheme or path.",
            Self::PortOutOfRange => "Server port must be between 1 and 65535.",
            Self::AuthenticationRequired => "This account type requires authentication.",
            Self::PasswordNotSupportedForProtocol => "Password authentication is only available for IMAP and POP3 accounts.",
            Self::OAuthNotSupportedForMock => "The mock provider does not use OAuth.",
            Self::OAuthSettingsRequired => "OAuth settings with a registration are required for OAuth authentication.",
            Self::OAuthRequiredForProtocol => "Microsoft Graph and Gmail API accounts require OAuth authentication.",
            Self::PollIntervalTooShort => "Poll interval must be at least 1 minute(s).",
            Self::EmailAddressInvalid => "E-mail address must contain exactly one '@' with a non-empty name and domain.",
            Self::MonitoredFolderEmpty => "Monitored folder identifiers must not be empty.",
            Self::ColorInvalid => "Colour must have the form #RRGGBB.",
            Self::DuplicateAccountId => "An account with the same identifier already exists.",
            Self::PasswordEmpty => "The password must not be empty.",
            Self::PasswordNotApplicable => "This account does not use password authentication.",
            Self::PasswordRequiredForHostChange => "A new password is required because the server host changed.",
            Self::OAuthServerChangeNotAllowed => "The server of an OAuth account cannot be changed.",
            Self::ProtocolChangeNotSupported => "The protocol of an existing account cannot be changed.",
        }
    }
}

/// The account settings were refused.
#[derive(Clone, Debug, PartialEq, Eq, thiserror::Error)]
#[error("Account settings are invalid: {}", .codes.iter().map(|c| c.describe()).collect::<Vec<_>>().join("; "))]
pub struct AccountValidationFailure {
    /// Every problem found.
    pub codes: Vec<AccountValidationError>,
}

impl From<AccountValidationError> for AccountValidationFailure {
    fn from(code: AccountValidationError) -> Self {
        Self { codes: vec![code] }
    }
}

/// Fails with every problem of the account.
pub fn ensure_valid(account: &AccountSettings) -> Result<(), AccountValidationFailure> {
    let codes = validate(account);
    if codes.is_empty() { Ok(()) } else { Err(AccountValidationFailure { codes }) }
}

/// Every validation problem of the account; empty when it is valid.
pub fn validate(account: &AccountSettings) -> Vec<AccountValidationError> {
    use AccountValidationError as E;
    let mut errors = vec![];
    if is_blank(&account.display_name) {
        errors.push(E::DisplayNameRequired);
    }
    validate_server(account, &mut errors);
    validate_authentication(account, &mut errors);
    if account.poll_interval < MINIMUM_POLL_INTERVAL {
        errors.push(E::PollIntervalTooShort);
    }
    if account.email_address.as_deref().is_some_and(|a| !a.is_empty() && !is_plausible_email_address(a)) {
        errors.push(E::EmailAddressInvalid);
    }
    if account.monitored_folders.iter().chain(&account.excluded_folders).any(|f| is_blank(f)) {
        errors.push(E::MonitoredFolderEmpty);
    }
    if account.color.as_deref().is_some_and(|c| !is_hex_color(c)) {
        errors.push(E::ColorInvalid);
    }
    errors
}

/// Exactly one '@', non-empty name and domain, no whitespace or control characters.
pub fn is_plausible_email_address(value: &str) -> bool {
    value.split_once('@').is_some_and(|(name, domain)| !name.is_empty() && !domain.is_empty() && !domain.contains('@'))
        && !value.chars().any(|c| c.is_whitespace() || c.is_control())
}

fn is_blank(value: &str) -> bool {
    value.trim().is_empty()
}

fn is_hex_color(value: &str) -> bool {
    value.len() == 7 && value.starts_with('#') && value.bytes().skip(1).all(|b| b.is_ascii_hexdigit())
}

fn is_server_protocol(protocol: MailProtocol) -> bool {
    matches!(protocol, MailProtocol::Imap | MailProtocol::Pop3)
}

fn validate_server(account: &AccountSettings, errors: &mut Vec<AccountValidationError>) {
    use AccountValidationError as E;
    if !is_server_protocol(account.protocol) {
        return;
    }
    let Some(server) = &account.server else {
        errors.push(E::ServerRequired);
        return;
    };
    if is_blank(&server.host) {
        errors.push(E::HostRequired);
    } else if server.host.chars().any(|c| c.is_whitespace() || c.is_control()) {
        errors.push(E::HostContainsWhitespace);
    } else if server.host.contains('/') {
        errors.push(E::HostHasSchemeOrPath);
    }
    if !(1..=65535).contains(&server.port) {
        errors.push(E::PortOutOfRange);
    }
}

fn validate_authentication(account: &AccountSettings, errors: &mut Vec<AccountValidationError>) {
    use AccountValidationError as E;
    let authentication = &account.authentication;
    match authentication.kind {
        AuthenticationKind::None if account.protocol != MailProtocol::Mock => errors.push(E::AuthenticationRequired),
        AuthenticationKind::Password | AuthenticationKind::AppPassword if !is_server_protocol(account.protocol) => {
            errors.push(E::PasswordNotSupportedForProtocol);
        }
        AuthenticationKind::OAuth2 if account.protocol == MailProtocol::Mock => errors.push(E::OAuthNotSupportedForMock),
        AuthenticationKind::OAuth2 if authentication.oauth.as_ref().is_none_or(|o| is_blank(&o.registration_id)) => {
            errors.push(E::OAuthSettingsRequired);
        }
        _ => {}
    }
    if matches!(account.protocol, MailProtocol::MicrosoftGraph | MailProtocol::GmailApi)
        && authentication.kind != AuthenticationKind::OAuth2
    {
        errors.push(E::OAuthRequiredForProtocol);
    }
}
