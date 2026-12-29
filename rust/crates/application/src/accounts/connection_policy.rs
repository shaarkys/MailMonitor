//! Rules for changing the connection of an existing account. [`super::AccountService`] enforces them on every update; the
//! UI uses the same rules to explain them and to refuse a connection test that would break them.
use mailmonitor_core::accounts::{AccountSettings, AuthenticationKind, MailProtocol, ServerEndpoint};

/// The edit would send the password to another host than the stored account does, so the user must enter one for it.
pub fn requires_new_password(stored: &AccountSettings, edited: &AccountSettings) -> bool {
    uses_password(edited) && !same_host(stored.server.as_ref(), edited.server.as_ref())
}

/// The edit moves an OAuth account to another server endpoint; it is bound to the provider that issues its tokens.
pub fn changes_oauth_server(stored: &AccountSettings, edited: &AccountSettings) -> bool {
    edited.authentication.kind == AuthenticationKind::OAuth2 && !same_endpoint(stored.server.as_ref(), edited.server.as_ref())
}

/// Another host or login name (IMAP and POP3) may mean another mailbox: cached messages and cursors do not apply to it.
pub fn is_different_mailbox(stored: &AccountSettings, edited: &AccountSettings) -> bool {
    matches!(edited.protocol, MailProtocol::Imap | MailProtocol::Pop3)
        && (!same_host(stored.server.as_ref(), edited.server.as_ref()) || stored.login_name() != edited.login_name())
}

/// The server endpoint or login name differs, so running connections of the account are outdated.
pub fn is_different_connection(stored: &AccountSettings, edited: &AccountSettings) -> bool {
    is_different_mailbox(stored, edited) || !same_endpoint(stored.server.as_ref(), edited.server.as_ref())
}

/// The account signs in with a stored password or app password.
pub fn uses_password(account: &AccountSettings) -> bool {
    matches!(account.authentication.kind, AuthenticationKind::Password | AuthenticationKind::AppPassword)
}

fn same_host(left: Option<&ServerEndpoint>, right: Option<&ServerEndpoint>) -> bool {
    match (left, right) {
        (Some(left), Some(right)) => left.host.to_uppercase() == right.host.to_uppercase(),
        (left, right) => left.is_none() && right.is_none(),
    }
}

fn same_endpoint(left: Option<&ServerEndpoint>, right: Option<&ServerEndpoint>) -> bool {
    same_host(left, right) && left.map(|s| (s.port, s.security)) == right.map(|s| (s.port, s.security))
}
