//! IMAP, POP3 and demo mail providers.
//!
//! # Why there is a connection layer of its own
//!
//! The ready-made clients were checked in source and cannot meet the safety rules of this application:
//!
//! * `async-imap` 0.12 buffers up to 512 MiB for one response with no limit per command, writes the raw protocol including
//!   credentials to the log at trace level, puts server bytes into its error texts, has no QRESYNC `SELECT`/`VANISHED` support
//!   and drops the `COPYUID` answer of `UID COPY` and `UID MOVE`. Without that answer a move cannot be verified message by message.
//! * `async-pop` 1.1 does not notice the end of the stream, has a fixed 20 MiB buffer, panics on some inputs and hides whether
//!   the server accepted `QUIT`. That answer decides whether messages were deleted.
//!
//! The established libraries still do the hard parts: `imap-proto` parses IMAP responses, `mail-parser` decodes headers,
//! `rustls` with the platform verifier does TLS, `ring` does the cryptography of SCRAM. This crate adds a small transport with
//! strict limits ([`net`]) and the command sequences. Nothing received or sent is ever logged.
#![forbid(unsafe_code)]

mod auth;
mod errors;
mod factory;
mod imap;
mod metadata;
mod mock;
mod net;
mod options;
mod pop3;
mod sasl;
mod tls;
mod tracker;

pub use factory::NetworkProviderFactory;
pub use imap::ImapProvider;
pub use mock::{MockProvider, MockProviderFactory, MockProviderOptions};
pub use options::ProviderOptions;
pub use pop3::Pop3Provider;
