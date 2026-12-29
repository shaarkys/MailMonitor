//! In-memory mailbox with a change log.
//!
//! Change versions start at the creation time in milliseconds. A cursor of an earlier instance (application restart) is
//! therefore below the baseline and invalid, which triggers the full resynchronization a real server would need after it lost
//! its state.
use super::content::{ARCHIVE, INBOX, JUNK, Kind, LIST_UNSUBSCRIBE, MockMessage, TRASH, message_seed};
use super::random::NetRandom;
use chrono::{DateTime, Duration, Utc};
use mailmonitor_core::accounts::AccountId;
use mailmonitor_core::messages::{FolderKind, FolderRole, MailAddress, MailFolder, MessageKey, MessageSummary};
use mailmonitor_core::providers::{MessageOperationKind, SyncResult, SyncResultKind};
use std::collections::{HashMap, HashSet};

const MAX_ARRIVALS: i64 = 5000;
const PAGE_SIZE: usize = 200;
const CURSOR_PREFIX: &str = "mock:v";
const ARRIVAL_SECONDS: i64 = 7 * 60;
const TICKS_PER_SECOND: i64 = 10_000_000;
/// 30 days in units of 100 nanoseconds, the resolution of .NET times.
const SPREAD_TICKS: i64 = 30 * 86_400 * TICKS_PER_SECOND;
const MAX_RETAINED_CHANGES: usize = 20_000;

const FOLDERS: [(&str, &str, FolderRole); 4] = [
    (INBOX, "Inbox", FolderRole::Inbox),
    (ARCHIVE, "Archive", FolderRole::Archive),
    (TRASH, "Trash", FolderRole::Trash),
    (JUNK, "Junk", FolderRole::Junk),
];

struct Change {
    version: i64,
    message: usize,
    from: Option<&'static str>,
    to: &'static str,
}

pub struct Mailbox {
    account: AccountId,
    seed: i32,
    recipient: MailAddress,
    created: DateTime<Utc>,
    messages: Vec<MockMessage>,
    by_id: HashMap<String, usize>,
    changes: Vec<Change>,
    baseline: i64,
    version: i64,
    arrivals: i64,
}

pub fn known_folder(id: &str) -> Option<&'static str> {
    FOLDERS.iter().find(|f| f.0 == id).map(|f| f.0)
}

impl Mailbox {
    pub fn new(account: AccountId, seed: i32, recipient: MailAddress, count: usize, created: DateTime<Utc>) -> Self {
        let baseline = created.timestamp_millis().max(1);
        let mut mailbox = Self {
            account,
            seed,
            recipient,
            created,
            messages: Vec::with_capacity(count),
            by_id: HashMap::new(),
            changes: vec![],
            baseline,
            version: baseline,
            arrivals: 0,
        };
        // Anchored to the start of the day, so that every instance created on one day has the same receive times.
        let day_start = created.timestamp().div_euclid(86_400) * 86_400;
        let window_start = day_start * TICKS_PER_SECOND - SPREAD_TICKS;
        let slot = (SPREAD_TICKS as f64 / count.max(1) as f64).round_ties_even();
        let mut random = NetRandom::new(seed);
        for index in 0..count {
            let offset = (slot * index as f64).round_ties_even() + (slot * (random.next_double() * 0.9)).round_ties_even();
            let seconds = (window_start + offset as i64).div_euclid(TICKS_PER_SECOND);
            let received = DateTime::from_timestamp(seconds, 0).unwrap_or(created);
            mailbox.add(MockMessage::new(
                format!("m{index:06}"),
                message_seed(seed, index as i64),
                index as i32,
                received,
                &mailbox.recipient,
                false,
            ));
        }
        mailbox
    }

    fn add(&mut self, message: MockMessage) -> usize {
        let index = self.messages.len();
        self.by_id.insert(message.id.clone(), index);
        self.messages.push(message);
        index
    }

    /// Delivers every message whose time has come, one per seven minutes since the creation.
    pub fn deliver_arrivals(&mut self, now: DateTime<Utc>) {
        let due = ((now - self.created).num_seconds() / ARRIVAL_SECONDS).min(MAX_ARRIVALS);
        while self.arrivals < due {
            self.arrivals += 1;
            // The identity derives from the arrival time, so messages of different instances never collide. The
            // notification ledger would otherwise suppress them after a restart.
            let seconds = (self.created + Duration::seconds(ARRIVAL_SECONDS * self.arrivals)).timestamp();
            let id = format!("a{seconds}");
            if self.by_id.contains_key(&id) {
                continue;
            }
            let received = DateTime::from_timestamp(seconds, 0).unwrap_or(now);
            let number = (seconds / 60 % 100_000) as i32;
            let message = MockMessage::new(id, message_seed(self.seed, seconds), number, received, &self.recipient, true);
            let index = self.add(message);
            self.record(index, None, INBOX);
        }
    }

    fn record(&mut self, message: usize, from: Option<&'static str>, to: &'static str) {
        self.version += 1;
        self.changes.push(Change { version: self.version, message, from, to });
        // Older cursors become invalid, like an expired delta token.
        let excess = self.changes.len().saturating_sub(MAX_RETAINED_CHANGES);
        self.changes.drain(..excess);
    }

    pub fn folders(&self) -> Vec<MailFolder> {
        FOLDERS
            .iter()
            .map(|(id, name, role)| {
                let inside = || self.messages.iter().filter(|m| m.folder == *id);
                MailFolder {
                    id: (*id).to_owned(),
                    display_name: (*name).to_owned(),
                    role: *role,
                    kind: FolderKind::Folder,
                    parent_id: None,
                    unread_count: Some(inside().filter(|m| !m.is_read).count() as u32),
                    total_count: Some(inside().count() as u32),
                    name_role: FolderRole::None,
                }
            })
            .collect()
    }

    /// `None` for foreign, malformed, future and expired cursors.
    pub fn parse_cursor(&self, cursor: &str) -> Option<i64> {
        let digits = cursor.strip_prefix(CURSOR_PREFIX).filter(|d| d.bytes().all(|b| b.is_ascii_digit()))?;
        let version: i64 = digits.parse().ok()?;
        let oldest = self.changes.first().map_or(self.version, |c| c.version - 1);
        (version >= self.baseline && version <= self.version && version >= oldest).then_some(version)
    }

    /// The newest messages of a folder; complete when everything fits into the limit.
    pub fn snapshot(&self, folder: &'static str, limit: usize) -> SyncResult {
        let mut inside: Vec<_> = self.messages.iter().filter(|m| m.folder == folder).collect();
        inside.sort_by(|a, b| (b.received, &b.id).cmp(&(a.received, &a.id)));
        let complete = inside.len() <= limit;
        SyncResult {
            folder_id: Some(folder.to_owned()),
            upserts: inside.iter().take(limit).map(|m| self.summary(m)).collect(),
            complete_id_set: complete.then(|| inside.iter().map(|m| m.id.clone()).collect()),
            next_cursor: Some(format!("{CURSOR_PREFIX}{}", self.version)),
            ..SyncResult::new(if complete { SyncResultKind::CompleteSnapshot } else { SyncResultKind::Partial })
        }
    }

    /// One page of the changes after `since`.
    pub fn incremental(&self, folder: &'static str, since: i64) -> SyncResult {
        let start = self.changes.first().map_or(0, |c| (since - c.version + 1).max(0) as usize).min(self.changes.len());
        let end = (start + PAGE_SIZE).min(self.changes.len());
        let page = &self.changes[start..end];
        let in_scope: HashSet<usize> =
            page.iter().filter(|c| c.from == Some(folder) || c.to == folder).map(|c| c.message).collect();
        let mut result = SyncResult::new(SyncResultKind::Incremental);
        // Repeated changes collapse, because the current state is reported.
        let mut seen = HashSet::new();
        for change in page.iter().filter(|c| seen.insert(c.message)) {
            let message = &self.messages[change.message];
            if message.folder == folder {
                result.upserts.push(self.summary(message));
            } else if in_scope.contains(&change.message) {
                result.removed.push(MessageKey::new(self.account, message.id.clone()));
            }
        }
        result.folder_id = Some(folder.to_owned());
        result.next_cursor = Some(format!("{CURSOR_PREFIX}{}", page.last().map_or(since, |c| c.version)));
        result.has_more = end < self.changes.len();
        result
    }

    pub fn find(&self, key: &MessageKey) -> Option<&MockMessage> {
        self.index(key).map(|i| &self.messages[i])
    }

    fn index(&self, key: &MessageKey) -> Option<usize> {
        (key.account_id == self.account).then(|| self.by_id.get(&key.provider_message_id).copied()).flatten()
    }

    /// Applies one operation to one message.
    pub fn apply(&mut self, key: &MessageKey, kind: MessageOperationKind, target: Option<&str>) -> Result<(), &'static str> {
        use MessageOperationKind as Op;
        if kind == Op::DeletePermanently {
            return Err("NotSupported");
        }
        let index = self.index(key).ok_or("NotFound")?;
        let message = &mut self.messages[index];
        let from = message.folder;
        match kind {
            Op::MarkRead => message.is_read = true,
            Op::MarkUnread => message.is_read = false,
            Op::Flag => message.is_flagged = true,
            Op::Unflag => message.is_flagged = false,
            Op::Archive => message.folder = ARCHIVE,
            Op::ReportSpam => message.folder = JUNK,
            Op::RestoreFromTrash => {
                if from != TRASH {
                    return Err("NotInTrash");
                }
                message.folder = message.before_trash.take().unwrap_or(INBOX);
            }
            Op::MoveToTrash | Op::MoveToFolder => {
                let target = if kind == Op::MoveToTrash { Some(TRASH) } else { target.and_then(known_folder) };
                let target = target.ok_or("TargetFolderNotFound")?;
                if target == TRASH && from != TRASH {
                    message.before_trash = Some(from);
                }
                message.folder = target;
            }
            Op::DeletePermanently => return Err("NotSupported"),
        }
        let to = message.folder;
        self.record(index, Some(from), to);
        Ok(())
    }

    fn summary(&self, message: &MockMessage) -> MessageSummary {
        let mut summary = MessageSummary::new(MessageKey::new(self.account, message.id.clone()));
        summary.folder_ids = vec![message.folder.to_owned()];
        summary.subject = message.subject.clone();
        summary.from = Some(message.from.clone());
        summary.to = vec![message.to.clone()];
        summary.received_utc = Some(message.received);
        summary.size_bytes = Some(message.size);
        summary.is_read = Some(message.is_read);
        summary.is_flagged = Some(message.is_flagged);
        summary.has_attachments = Some(message.has_attachment());
        summary.internet_message_id = Some(message.internet_message_id());
        if message.kind == Kind::Newsletter {
            summary.headers.insert("list-unsubscribe".to_owned(), vec![LIST_UNSUBSCRIBE.to_owned()]);
        }
        summary
    }
}
