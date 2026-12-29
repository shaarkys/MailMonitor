//! The OAuth provider registry: built-in entries, files and the user's own registrations (ADR 0004).
mod inspector;
mod loader;
mod registry;
mod validator;

pub use inspector::{OAuthRecipientHosts, authorization_host, describe_recipients, token_host, validate_custom};
pub use loader::{MAX_OVERRIDE_FILE_BYTES, OAuthRegistryLoader};
pub use registry::{OAuthRegistrationOrigin, OAuthRegistry, OAuthRegistrySnapshot};
