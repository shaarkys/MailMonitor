//! Secret storage, log redaction, safe link handling and safe text extraction from untrusted mail.
#![deny(unsafe_code)]

pub mod certificate;
pub mod content;
pub mod links;
pub mod redaction;
pub mod secrets;
#[cfg(windows)]
pub mod server_chain;
pub mod text;
pub mod tokens;

pub use certificate::{CertificateRejection, format_certificate_rejection, format_fingerprint, parse_certificate_rejection};
pub use content::{
    AttachmentInfo, BodySource, ExtractedLink, FormattedMessage, LinkOrigin, MessageReadError, MessageWarning, RemotePicture,
    SafeMessageReader, SafeMessageView, SafeReadOptions,
};
pub use links::{LinkInspection, LinkInspector, LinkRisk, LinkVerdict};
pub use secrets::{InMemorySecretStore, OsSecretStore, SecretStoreOptions};
pub use tokens::{TokenAudienceViolation, ensure_host_allowed, is_host_allowed};
