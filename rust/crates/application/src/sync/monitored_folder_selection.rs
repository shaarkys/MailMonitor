//! Which folders of an account are monitored and which cache scope each one uses. Shared by the sync coordinator and the
//! UI, so both agree on the rules.
//! - Default (no folders configured, "all folders" off): only the inbox, scope [`INBOX_SCOPE_ID`].
//! - Explicit list: exactly those folder identifiers, each its own scope.
//! - All folders: every listed folder except Trash, Junk, Drafts and Sent (unless included), the subfolders of an excluded
//!   Trash or Junk folder, the excluded folders with their subfolders, and "All mail"; at most [`MAX_FOLDERS`]. The inbox
//!   keeps the default inbox scope, so switching between the modes does not restart its listing.
use super::INBOX_SCOPE_ID;
use mailmonitor_core::{
    accounts::{AccountSettings, AllFoldersMonitoringOptions, MailProtocol},
    messages::{FolderRole, MailFolder},
};
use std::collections::{HashMap, HashSet};

/// Upper bound of folders monitored with "all folders".
pub const MAX_FOLDERS: usize = 200;
/// The parents come from the server: a cycle must not hang the checks.
const MAX_FOLDER_DEPTH: usize = 64;

/// The folders to monitor.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct FolderSelection {
    /// Monitored folders in provider order (with "all folders" the inbox first).
    pub folders: Vec<MailFolder>,
    /// More folders qualified than [`MAX_FOLDERS`].
    pub truncated: bool,
    /// Number of folders that qualified before the bound was applied.
    pub candidates: usize,
}

/// True when the account monitors every folder, discovered from the provider on each synchronization.
pub fn uses_all_folders(settings: &AccountSettings) -> bool {
    settings.monitor_all_folders && settings.protocol != MailProtocol::Pop3
}

/// True when a folder of this role qualifies for "all folders" with the given options.
pub fn is_included_role(role: FolderRole, options: &AllFoldersMonitoringOptions) -> bool {
    match role {
        FolderRole::Trash => options.include_trash,
        FolderRole::Junk => options.include_junk,
        FolderRole::Drafts => options.include_drafts,
        FolderRole::Sent => options.include_sent,
        FolderRole::All => false,
        FolderRole::None | FolderRole::Inbox | FolderRole::Archive => true,
    }
}

/// The role that decides whether a folder qualifies: its own, or the one its name suggests.
pub fn effective_role(folder: &MailFolder) -> FolderRole {
    if folder.role == FolderRole::None { folder.name_role } else { folder.role }
}

type FoldersById<'a> = HashMap<&'a str, &'a MailFolder>;

/// Folders by identifier; the first one wins and empty identifiers are skipped.
fn by_id<'a>(folders: impl IntoIterator<Item = &'a MailFolder>) -> FoldersById<'a> {
    let mut result = FoldersById::new();
    for folder in folders.into_iter().filter(|f| !f.id.is_empty()) {
        result.entry(&folder.id).or_insert(folder);
    }
    result
}

/// The folder and the folders above it, at most [`MAX_FOLDER_DEPTH`].
fn path_up<'a>(folder: &'a MailFolder, folders: &'a FoldersById<'a>) -> impl Iterator<Item = &'a MailFolder> {
    std::iter::successors(Some(folder), move |f| f.parent_id.as_deref().and_then(|p| folders.get(p)).copied())
        .take(MAX_FOLDER_DEPTH)
}

/// For every folder: true when neither it nor a folder above it is a junk folder (false for a cyclic hierarchy).
pub fn find_folders_outside_junk(folders: &[MailFolder]) -> HashMap<String, bool> {
    let known = by_id(folders);
    known
        .iter()
        .map(|(id, folder)| {
            let path: Vec<&MailFolder> = path_up(folder, &known).collect();
            let reached_top = path.last().is_some_and(|f| f.parent_id.as_deref().is_none_or(|p| !known.contains_key(p)));
            ((*id).to_owned(), reached_top && path.iter().all(|f| effective_role(f) != FolderRole::Junk))
        })
        .collect()
}

/// True when the user can exclude this folder (by identifier or cache scope): not the inbox, and another one remains.
pub fn can_exclude(settings: &AccountSettings, folder_id: Option<&str>) -> bool {
    let Some(folder_id) = folder_id.filter(|id| !id.is_empty() && !id.eq_ignore_ascii_case(INBOX_SCOPE_ID)) else {
        return false;
    };
    uses_all_folders(settings)
        || (settings.protocol != MailProtocol::Pop3
            && settings.monitored_folders.len() > 1
            && settings.monitored_folders.iter().any(|f| f == folder_id))
}

/// The settings without the folder; `None` when it cannot be excluded.
pub fn exclude(settings: &AccountSettings, folder_id: &str) -> Option<AccountSettings> {
    if !can_exclude(settings, Some(folder_id)) {
        return None;
    }
    let mut result = settings.clone();
    if !uses_all_folders(settings) {
        result.monitored_folders.retain(|f| f != folder_id);
    } else if !result.excluded_folders.iter().any(|f| f == folder_id) {
        result.excluded_folders.push(folder_id.to_owned());
    }
    Some(result)
}

fn qualifies(settings: &AccountSettings, folder: &MailFolder, folders: &FoldersById<'_>) -> bool {
    if folder.role == FolderRole::Inbox {
        return true;
    }
    let options = &settings.all_folders;
    is_included_role(effective_role(folder), options)
        && !path_up(folder, folders).any(|f| {
            let role = effective_role(f);
            settings.excluded_folders.contains(&f.id)
                || (matches!(role, FolderRole::Trash | FolderRole::Junk) && !is_included_role(role, options))
        })
}

/// Chooses the monitored folders from the provider's list. Folders with an empty or duplicate identifier are skipped.
pub fn select(settings: &AccountSettings, folders: &[MailFolder]) -> FolderSelection {
    let mut seen = HashSet::new();
    let distinct = folders.iter().filter(|f| !f.id.is_empty() && seen.insert(f.id.as_str()));
    let mut selected: Vec<MailFolder>;
    if uses_all_folders(settings) {
        let known = by_id(folders);
        selected = distinct.filter(|f| qualifies(settings, f, &known)).cloned().collect();
        selected.sort_by_key(|f| f.role != FolderRole::Inbox);
    } else if settings.monitored_folders.is_empty() {
        selected = distinct.filter(|f| f.role == FolderRole::Inbox).take(1).cloned().collect();
    } else {
        selected = distinct.filter(|f| settings.monitored_folders.contains(&f.id)).cloned().collect();
    }
    let candidates = selected.len();
    let truncated = uses_all_folders(settings) && candidates > MAX_FOLDERS;
    if truncated {
        selected.truncate(MAX_FOLDERS);
    }
    FolderSelection { folders: selected, truncated, candidates }
}

/// The folder identifier to request: `None` (the provider's inbox) for the inbox in default and "all folders" mode.
pub fn request_folder_id<'a>(settings: &AccountSettings, folder: &'a MailFolder) -> Option<&'a str> {
    let is_default_inbox =
        folder.role == FolderRole::Inbox && (uses_all_folders(settings) || settings.monitored_folders.is_empty());
    (!is_default_inbox).then_some(folder.id.as_str())
}

/// The cache scope under which a monitored folder's messages are stored.
pub fn scope_id<'a>(settings: &AccountSettings, folder: &'a MailFolder) -> &'a str {
    request_folder_id(settings, folder).unwrap_or(INBOX_SCOPE_ID)
}
