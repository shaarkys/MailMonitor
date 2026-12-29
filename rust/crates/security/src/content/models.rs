use super::FormattedMessage;
use crate::links::LinkInspection;
use chrono::{DateTime, Utc};
use std::{fmt, io, time::Duration};

/// Limits of [`super::SafeMessageReader`] (threat model T-MAIL-4). Characters are UTF-16 units.
#[derive(Clone, Debug)]
pub struct SafeReadOptions {
    /// The rest of the input is ignored and the view is marked as cut.
    pub max_input_bytes: usize,
    pub max_text_chars: usize,
    pub max_html_chars: usize,
    /// Deeper multiparts are not opened.
    pub max_mime_depth: usize,
    pub max_parts: usize,
    /// A single longer header makes the message malformed, as does a header block 16 times as long.
    pub max_header_length: usize,
    pub max_links: usize,
    pub max_attachments: usize,
    /// For each of the subject and the address lists.
    pub max_header_display_chars: usize,
    /// For the whole message; `None` = no limit.
    pub timeout: Option<Duration>,
}
impl Default for SafeReadOptions {
    fn default() -> Self {
        Self {
            max_input_bytes: 10 * 1024 * 1024,
            max_text_chars: 200_000,
            max_html_chars: 4 * 1024 * 1024,
            max_mime_depth: 32,
            max_parts: 1000,
            max_header_length: 64 * 1024,
            max_links: 500,
            max_attachments: 200,
            max_header_display_chars: 2000,
            timeout: Some(Duration::from_secs(10)),
        }
    }
}
impl SafeReadOptions {
    pub(super) fn validate(&self) -> Result<(), MessageReadError> {
        let limits = [
            self.max_input_bytes,
            self.max_text_chars,
            self.max_html_chars,
            self.max_mime_depth,
            self.max_parts,
            self.max_header_length,
            self.max_header_display_chars,
        ];
        if limits.contains(&0) || self.timeout == Some(Duration::ZERO) { Err(MessageReadError::InvalidOptions) } else { Ok(()) }
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, thiserror::Error)]
pub enum MessageReadError {
    #[error("Processing the message took too long and was stopped.")]
    TimedOut,
    #[error("The operation was cancelled.")]
    Cancelled,
    #[error("The limits for reading a message must be positive.")]
    InvalidOptions,
    #[error("The message could not be read ({0:?}).")]
    Io(io::ErrorKind),
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub enum BodySource {
    #[default]
    None,
    PlainTextPart,
    ConvertedFromHtml,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum LinkOrigin {
    HtmlAnchor,
    PlainText,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct ExtractedLink {
    /// The address with invisible characters escaped.
    pub href: String,
    pub display_text: String,
    pub origin: LinkOrigin,
    pub inspection: LinkInspection,
}

/// The content of an attachment is never opened or executed.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct AttachmentInfo {
    pub sanitized_file_name: String,
    /// The name the sender supplied, with invisible characters escaped visibly.
    pub original_file_name_for_display: String,
    pub content_type: String,
    /// Decoded size; `None` when unknown.
    pub approximate_size_bytes: Option<u64>,
    pub is_potentially_dangerous: bool,
    /// Marked as part of the message (an embedded picture) rather than as an attachment.
    pub is_inline: bool,
}

/// Limits hit and problems found. The host translates them; `Display` is the English text. Never contains message content.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub enum MessageWarning {
    InputTruncated { max_bytes: usize },
    Malformed,
    TooManyParts { max: usize },
    NestedTooDeep { max: usize },
    HtmlTruncated,
    TextTruncated,
    HtmlTooComplex,
    TooManyAttachments { max: usize },
    TooManyLinks { max: usize },
    InvisibleCharactersInSender,
    InvisibleCharactersInRecipient,
    InvisibleCharactersInCopyRecipient,
    InvisibleCharactersInSubject,
    InvisibleCharactersInText,
    InvisibleCharactersInAttachmentName,
    SenderNameShowsAnotherAddress,
}
impl fmt::Display for MessageWarning {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        let header = |f: &mut fmt::Formatter<'_>, field: &str| {
            write!(f, "Invisible or text-direction control characters were removed from the {field}.")
        };
        match self {
            Self::InputTruncated { max_bytes } => {
                write!(f, "The message is larger than {max_bytes} bytes; only the beginning was processed.")
            }
            Self::Malformed => f.write_str("The message is malformed and could not be parsed."),
            Self::TooManyParts { max } => {
                write!(f, "The message has more than {max} parts; the remaining parts were ignored.")
            }
            Self::NestedTooDeep { max } => {
                write!(f, "The message is nested more than {max} levels deep; deeper parts were not examined.")
            }
            Self::HtmlTruncated => f.write_str("The HTML content is very large; only the beginning was examined."),
            Self::TextTruncated => f.write_str("The message text is very long; only the beginning is shown."),
            Self::HtmlTooComplex => f.write_str("The HTML content is too complex; only part of the text is shown."),
            Self::TooManyAttachments { max } => {
                write!(f, "The message has more than {max} attachments; only the first are listed.")
            }
            Self::TooManyLinks { max } => write!(f, "The message contains more than {max} links; only the first are listed."),
            Self::InvisibleCharactersInSender => header(f, "sender"),
            Self::InvisibleCharactersInRecipient => header(f, "recipient"),
            Self::InvisibleCharactersInCopyRecipient => header(f, "copy recipient"),
            Self::InvisibleCharactersInSubject => header(f, "subject"),
            Self::InvisibleCharactersInText => header(f, "message text"),
            Self::InvisibleCharactersInAttachmentName => {
                f.write_str("An attachment name contains invisible or text-direction control characters.")
            }
            Self::SenderNameShowsAnotherAddress => {
                f.write_str("The sender's display name contains an e-mail address that differs from the actual sender address.")
            }
        }
    }
}

/// Display-safe projection of an untrusted message.
#[derive(Clone, Debug, Default)]
pub struct SafeMessageView {
    pub from: String,
    pub to: String,
    pub cc: String,
    pub subject: String,
    pub date_utc: Option<DateTime<Utc>>,
    pub plain_text: String,
    /// The rebuilt HTML for the isolated view; `None` without HTML or when it is too large or complex.
    pub formatted: Option<FormattedMessage>,
    pub has_html: bool,
    pub body_source: BodySource,
    /// The input, the HTML, the text or a list was cut at a limit.
    pub truncated: bool,
    pub links: Vec<ExtractedLink>,
    /// Pictures, styles, frames and so on that the HTML refers to. None is ever fetched.
    pub blocked_remote_resources: usize,
    pub attachments: Vec<AttachmentInfo>,
    pub warnings: Vec<MessageWarning>,
}
