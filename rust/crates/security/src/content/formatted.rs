use super::{ExtractedLink, RemotePicture};
use std::fmt;
use url::Url;
use uuid::Uuid;

/// The HTML body of a message, rebuilt from an allowlist. It has no scripts, forms, frames or remote references and carries a
/// content security policy. That alone is no security boundary: it must only be shown in an isolated view with scripts and
/// network access turned off (ADR 0017).
#[derive(Clone)]
pub struct FormattedMessage {
    /// Start of the anchor addresses. Random for every message, so a late click on the previous message cannot open a link of
    /// the next one.
    pub link_base: String,
    /// A complete HTML document.
    pub html: String,
    /// The anchors of the document only hold an index into this list; see [`FormattedMessage::try_get_link`].
    pub links: Vec<ExtractedLink>,
    /// Pictures contained in the message that were left out because of their size or type.
    pub omitted_images: usize,
    /// Pictures on the internet that are placeholders in the page; tracking pixels are not listed.
    pub remote_pictures: Vec<RemotePicture>,
}

/// Without the content of the message.
impl fmt::Debug for FormattedMessage {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("FormattedMessage")
            .field("html_bytes", &self.html.len())
            .field("links", &self.links.len())
            .field("omitted_images", &self.omitted_images)
            .field("remote_pictures", &self.remote_pictures.len())
            .finish_non_exhaustive()
    }
}

impl FormattedMessage {
    /// `link.invalid` never resolves (RFC 2606).
    pub(super) fn new_link_base() -> String {
        format!("https://link.invalid/{}/", Uuid::new_v4().simple())
    }

    /// The link behind the address of an anchor of the page, or `None` for any other address.
    pub fn try_get_link(&self, address: &Url) -> Option<&ExtractedLink> {
        let index = address.as_str().strip_prefix(&self.link_base)?;
        if !index.bytes().all(|b| b.is_ascii_digit()) {
            return None;
        }
        self.links.get(index.parse::<usize>().ok()?)
    }
}
