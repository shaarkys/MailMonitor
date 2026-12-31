//! Local infrastructure: paths, settings, message cache, rule stores, OAuth registry, updates, pictures and logging.
mod blocking;
pub mod configuration;
pub mod http;
mod json;
pub mod logging;
pub mod oauth;
pub mod paths;
pub mod pictures;
mod rule_body;
pub mod rule_transfer;
pub mod settings_transfer;
pub mod storage;
mod text;
pub mod updates;

#[cfg(test)]
mod tests;

mod composition;
pub use composition::Infrastructure;
pub use rule_body::SafeReaderBodyTextExtractor;
