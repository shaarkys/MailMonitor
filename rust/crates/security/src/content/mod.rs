//! Display-safe text, links, attachments and HTML from untrusted messages.
pub mod attachments;
pub mod headers;

mod budget;
mod css;
mod formatted;
mod html_text;
mod html_tokens;
mod models;
mod picture;
mod reader;
mod sanitizer;

pub use formatted::FormattedMessage;
pub use models::{
    AttachmentInfo, BodySource, ExtractedLink, LinkOrigin, MessageReadError, MessageWarning, SafeMessageView, SafeReadOptions,
};
pub use picture::RemotePicture;
pub use reader::SafeMessageReader;
pub use sanitizer::{MAX_PAGE_BYTES, MAX_REMOTE_PICTURES};
