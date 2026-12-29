use crate::links::{authority, is_dns_name, is_plain_authority};
use base64::{Engine, engine::general_purpose::STANDARD};
use std::fmt;
use url::Url;

const MAX_ADDRESS_LENGTH: usize = 4096;
const TYPES: [&str; 4] = ["image/png", "image/jpeg", "image/gif", "image/webp"];

/// A picture on the internet that a formatted message refers to. The page only has a placeholder with the identifier; nothing
/// is loaded unless the user allows it (ADR 0018).
#[derive(Clone, PartialEq, Eq)]
pub struct RemotePicture {
    id: String,
    address: Url,
    /// What follows the data in the element: alternative text and cleaned attributes, already encoded.
    image_end: String,
}

/// The address is part of the message.
impl fmt::Debug for RemotePicture {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("RemotePicture").field("id", &self.id).finish_non_exhaustive()
    }
}

impl RemotePicture {
    pub(super) fn new(id: String, address: Url, image_end: String) -> Self {
        Self { id, address, image_end }
    }

    /// Value of the `data-mm-picture` attribute of the placeholder; random for every message.
    pub fn id(&self) -> &str {
        &self.id
    }

    /// Always https on the default port and without credentials.
    pub fn address(&self) -> &Url {
        &self.address
    }

    /// The element that replaces the placeholder, with the picture embedded; `None` for an unsupported type.
    pub fn create_image(&self, media_type: &str, data: &[u8]) -> Option<String> {
        TYPES
            .contains(&media_type)
            .then(|| format!("<img src=\"data:{media_type};base64,{}{}", STANDARD.encode(data), self.image_end))
    }

    /// The address to load for a picture source, or `None` when it is not a plain web address. http becomes https.
    pub fn try_get_address(source: &str) -> Option<Url> {
        let source = source.trim();
        // Browsers ignore line breaks and tabs inside an address.
        if source.is_empty() || source.len() > MAX_ADDRESS_LENGTH || source.contains(char::is_control) {
            return None;
        }
        let mut address = if source.starts_with("//") {
            Url::parse(&format!("https:{source}"))
        } else {
            // Without "//" it would be a disguise that only browsers understand.
            source.split_once("://")?;
            Url::parse(source)
        }
        .ok()?;
        if !matches!(address.scheme(), "http" | "https")
            || address.port().is_some()
            || authority(source).contains('@')
            || !is_plain_authority(authority(source))
            || address.domain().is_some_and(|name| !is_dns_name(name.strip_suffix('.').unwrap_or(name)))
        {
            return None;
        }
        if address.scheme() == "http" {
            address.set_scheme("https").ok()?;
        }
        // An explicit ":443" of an http address would become the default port here.
        address.port().is_none().then_some(address)
    }
}
