//! Implementations of the secret store contract.
#[cfg(windows)]
mod dpapi;
mod memory;
mod os;

pub use memory::InMemorySecretStore;
pub use os::{OsSecretStore, SecretStoreOptions};

use mailmonitor_core::secrets::{SecretReference, SecretStoreError};

const PREFIX_LENGTH: usize = "secret:".len();

/// The item name of a reference: 32 lower-case hex digits. `SecretReference` accepts no other shape, so a crafted value can
/// never address a path outside the secrets folder; this is checked again right before it becomes a file name.
fn item_name(reference: &SecretReference) -> Result<String, SecretStoreError> {
    match reference.id().get(PREFIX_LENGTH..) {
        Some(id) if id.len() == 32 && id.bytes().all(|b| b.is_ascii_hexdigit()) => Ok(id.to_ascii_lowercase()),
        _ => Err(SecretStoreError("The secret reference is not well-formed.".to_owned())),
    }
}

/// An empty item cannot be told from a missing one.
fn ensure_not_empty(secret: &[u8]) -> Result<(), SecretStoreError> {
    if secret.is_empty() { Err(SecretStoreError("A secret must not be empty.".to_owned())) } else { Ok(()) }
}
