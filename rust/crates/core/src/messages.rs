//! Messages, folders and remote pictures.
use crate::accounts::AccountId;
use async_trait::async_trait;
use chrono::{DateTime, Utc};
use std::{collections::BTreeMap, fmt};

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Hash)]
pub enum FolderRole {
    #[default]
    None = 0,
    Inbox = 1,
    Trash = 2,
    Archive = 3,
    Junk = 4,
    Sent = 5,
    Drafts = 6,
    All = 7,
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub enum FolderKind {
    #[default]
    Folder = 0,
    Label = 1,
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct MailFolder {
    pub id: String,
    pub display_name: String,
    pub role: FolderRole,
    pub kind: FolderKind,
    pub parent_id: Option<String>,
    pub unread_count: Option<u32>,
    pub total_count: Option<u32>,
    /// The role the name suggests while another folder holds that role. Only for deciding what is monitored:
    /// messages are never moved to such a folder.
    pub name_role: FolderRole,
}

/// Account-scoped, provider-specific identity; never the Message-ID header. IMAP `{folder}\n{uidvalidity}\n{uid}`, POP3 UIDL.
#[derive(Clone, Debug, PartialEq, Eq, Hash, PartialOrd, Ord)]
pub struct MessageKey {
    pub account_id: AccountId,
    pub provider_message_id: String,
}
impl MessageKey {
    pub fn new(account_id: AccountId, provider_message_id: impl Into<String>) -> Self {
        Self { account_id, provider_message_id: provider_message_id.into() }
    }
}
impl fmt::Display for MessageKey {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "{}/{}", self.account_id, self.provider_message_id)
    }
}

/// Either part may be empty for malformed headers.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct MailAddress {
    pub display_name: Option<String>,
    pub address: String,
}
impl MailAddress {
    /// Lower-cased domain part, or empty when absent.
    pub fn domain(&self) -> String {
        self.address.rsplit_once('@').map(|(_, d)| d.to_lowercase()).unwrap_or_default()
    }
}
impl fmt::Display for MailAddress {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self.display_name.as_deref() {
            Some(name) if !name.trim().is_empty() => write!(f, "{name} <{}>", self.address),
            _ => f.write_str(&self.address),
        }
    }
}

/// Message metadata. `None` state values mean "not known"; never invent a value.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct MessageSummary {
    pub key: MessageKey,
    pub folder_ids: Vec<String>,
    pub subject: String,
    pub from: Option<MailAddress>,
    pub to: Vec<MailAddress>,
    /// `None` = the server gave no usable receive time (`default` in the .NET model).
    pub received_utc: Option<DateTime<Utc>>,
    pub size_bytes: Option<i64>,
    pub size_is_approximate: bool,
    pub is_read: Option<bool>,
    pub is_flagged: Option<bool>,
    pub has_attachments: Option<bool>,
    /// Informational only.
    pub internet_message_id: Option<String>,
    /// Selected raw headers for rules. Keys are lower case.
    pub headers: BTreeMap<String, Vec<String>>,
}
impl MessageSummary {
    pub fn new(key: MessageKey) -> Self {
        Self {
            key,
            folder_ids: vec![],
            subject: String::new(),
            from: None,
            to: vec![],
            received_utc: None,
            size_bytes: None,
            size_is_approximate: false,
            is_read: None,
            is_flagged: None,
            has_attachments: None,
            internet_message_id: None,
            headers: BTreeMap::new(),
        }
    }
}

pub struct RemotePictureData {
    /// Detected from the content, never taken from the server's answer.
    pub media_type: &'static str,
    pub data: Vec<u8>,
}

/// Downloads one picture. The sender can see it, so only after the user allowed it (ADR 0018).
#[async_trait]
pub trait RemotePictureLoader: Send + Sync {
    /// `None` when the picture cannot or must not be loaded.
    async fn load(&self, address: &url::Url, max_bytes: usize) -> Option<RemotePictureData>;
}
