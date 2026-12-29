//! Accounts and folders beside the message list (tree or tabs), the selection in it and the cache queries it stands for.

use crate::{
    display,
    message_rows::{NEUTRAL, account_tint},
    strings::tr,
    ui::{self, IconKey, NavItem, NavKind, Tone},
};
use mailmonitor_application::{accounts::connection_policy::is_different_mailbox, sync::monitored_folder_selection as monitored};
use mailmonitor_core::{
    accounts::{
        AccessMode, AccountConnectionState, AccountId, AccountRuntimeStatus, AccountSettings, FolderDisplayMode, MailProtocol,
        ReadStateFilter, palette,
    },
    configuration::{MessageListAccountColorStyle, NavigationSelection},
    messages::{FolderRole, MailFolder},
    storage::{CachedMessage, MessageQuery, MessageSortField},
};
use mailmonitor_security::text::clean_single_line;
use slint::Color;
use std::{cmp::Ordering, collections::HashMap};

pub const MAX_LISTED_MESSAGES: usize = 5000;

pub fn folder_label(folder: &MailFolder) -> String {
    match folder.role {
        FolderRole::Inbox => tr("Folder_Inbox").into(),
        FolderRole::Trash => tr("Folder_Trash").into(),
        FolderRole::Archive => tr("Folder_Archive").into(),
        FolderRole::Junk => tr("Folder_Junk").into(),
        FolderRole::Sent => tr("Folder_Sent").into(),
        FolderRole::Drafts => tr("Folder_Drafts").into(),
        FolderRole::None | FolderRole::All => clean_single_line(&folder.display_name, 100),
    }
}

pub fn folder_icon(role: FolderRole) -> IconKey {
    match role {
        FolderRole::Inbox => IconKey::Inbox,
        FolderRole::Trash => IconKey::Delete,
        FolderRole::Archive => IconKey::Archive,
        FolderRole::Junk => IconKey::Junk,
        FolderRole::Sent => IconKey::Sent,
        FolderRole::Drafts => IconKey::Drafts,
        FolderRole::None | FolderRole::All => IconKey::Folder,
    }
}

pub struct FolderNode {
    pub id: String,
    /// Id under which the cache stores the messages of the folder.
    pub scope: String,
    pub name: String,
    icon: IconKey,
    unread: u32,
    pub can_exclude: bool,
}

pub enum Folders {
    NotLoaded,
    Loading,
    Loaded(Vec<FolderNode>),
    Failed,
}

pub struct AccountNode {
    pub settings: AccountSettings,
    pub state: AccountConnectionState,
    last_error: Option<String>,
    missing_folders: bool,
    pub last_success: Option<chrono::DateTime<chrono::Utc>>,
    pub unread: usize,
    pub new: usize,
    pub expanded: bool,
    pub folders: Folders,
    color: Option<Color>,
}

impl AccountNode {
    fn new(settings: AccountSettings) -> Self {
        let state = if settings.is_enabled { AccountConnectionState::Unknown } else { AccountConnectionState::Disabled };
        Self {
            settings,
            state,
            last_error: None,
            missing_folders: false,
            last_success: None,
            unread: 0,
            new: 0,
            expanded: false,
            folders: Folders::NotLoaded,
            color: None,
        }
    }

    pub fn id(&self) -> AccountId {
        self.settings.id
    }
    pub fn name(&self) -> String {
        clean_single_line(&self.settings.display_name, 100)
    }
    pub fn is_flat(&self) -> bool {
        self.settings.view.folder_display == FolderDisplayMode::Flat
    }
    /// POP3 has one mailbox, so its accounts have no folder options.
    pub fn has_folder_options(&self) -> bool {
        self.settings.protocol != MailProtocol::Pop3
    }
    pub fn grouped_by_folder(&self) -> bool {
        self.has_folder_options() && self.settings.view.group_by_folder
    }
    pub fn mixes_folders(&self) -> bool {
        monitored::uses_all_folders(&self.settings) || (self.has_folder_options() && self.settings.monitored_folders.len() > 1)
    }
    pub fn is_error(&self) -> bool {
        self.state == AccountConnectionState::Error
    }

    pub fn status_text(&self) -> String {
        let mut text = display::connection_state(self.state).to_owned();
        if self.settings.access_mode == AccessMode::ReadOnly {
            text += &format!(" · {}", tr("AccessMode_ReadOnly"));
        }
        // Only the category is shown; the detail from the server stays in the diagnostics.
        if self.is_error() && self.last_error.as_deref().is_some_and(|e| !e.trim().is_empty()) {
            text += &format!(" – {}", display::account_error(self.last_error.as_deref()));
        } else if self.missing_folders {
            text += &format!(" – {}", tr("Status_MissingFolders"));
        }
        text
    }

    pub fn apply_status(&mut self, status: &AccountRuntimeStatus) {
        self.state = status.state;
        self.last_error = status.last_error.clone();
        if status.state != AccountConnectionState::Synchronizing {
            // Kept while a check runs, so that the notice does not flicker.
            self.missing_folders = mailmonitor_application::sync::has_missing_folders(status);
        }
        self.last_success = status.last_success_utc;
    }

    pub fn set_folders(&mut self, folders: &[MailFolder]) {
        let mut selected = monitored::select(&self.settings, folders).folders;
        selected.sort_by_key(|f| (f.role == FolderRole::None, f.role as i32));
        self.folders = Folders::Loaded(
            selected
                .iter()
                .map(|f| FolderNode {
                    id: f.id.clone(),
                    scope: monitored::scope_id(&self.settings, f).to_owned(),
                    name: folder_label(f),
                    icon: folder_icon(f.role),
                    unread: f.unread_count.unwrap_or(0),
                    can_exclude: f.role != FolderRole::Inbox && monitored::can_exclude(&self.settings, Some(&f.id)),
                })
                .collect(),
        );
    }

    /// Returns whether the folders have to be loaded again.
    fn update(&mut self, settings: AccountSettings) -> bool {
        let previous = std::mem::replace(&mut self.settings, settings);
        let now = &self.settings;
        let changed = previous.view.folder_display != now.view.folder_display
            || previous.monitor_all_folders != now.monitor_all_folders
            || previous.all_folders != now.all_folders
            || previous.monitored_folders != now.monitored_folders
            || previous.excluded_folders != now.excluded_folders
            || previous.protocol != now.protocol
            || is_different_mailbox(&previous, now);
        if changed {
            self.folders = Folders::NotLoaded;
            self.expanded &= !self.is_flat();
        }
        changed && self.expanded
    }
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub enum Selected {
    #[default]
    All,
    Account(AccountId),
    /// Account and cache scope.
    Folder(AccountId, String),
}

impl Selected {
    pub fn account(&self) -> Option<AccountId> {
        match self {
            Self::All => None,
            Self::Account(id) | Self::Folder(id, _) => Some(*id),
        }
    }
    pub fn stored(&self) -> Option<NavigationSelection> {
        self.account().map(|id| NavigationSelection {
            account_id: Some(id),
            folder_id: if let Self::Folder(_, scope) = self { Some(scope.clone()) } else { None },
        })
    }
}

/// One line of the tree.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum Node {
    Select(Selected),
    Placeholder,
}

#[derive(Default)]
pub struct Navigation {
    pub accounts: Vec<AccountNode>,
    pub selected: Selected,
    pub by_account: bool,
    pub by_folder: bool,
    pub tabs: bool,
}

impl Navigation {
    pub fn account(&self, id: AccountId) -> Option<&AccountNode> {
        self.accounts.iter().find(|a| a.id() == id)
    }
    pub fn account_mut(&mut self, id: AccountId) -> Option<&mut AccountNode> {
        self.accounts.iter_mut().find(|a| a.id() == id)
    }
    pub fn settings(&self, id: AccountId) -> Option<&AccountSettings> {
        self.account(id).map(|a| &a.settings)
    }
    pub fn selected_account(&self) -> Option<&AccountNode> {
        self.selected.account().and_then(|id| self.account(id))
    }

    /// Takes over the configured accounts. Returns the accounts whose folders have to be loaded again.
    pub fn set_accounts(&mut self, accounts: Vec<AccountSettings>) -> Vec<AccountId> {
        let colors = palette::resolve_accounts(&accounts);
        let mut previous: HashMap<AccountId, AccountNode> = self.accounts.drain(..).map(|a| (a.id(), a)).collect();
        let mut reload = vec![];
        for settings in accounts {
            let id = settings.id;
            let mut node = match previous.remove(&id) {
                Some(mut node) => {
                    if node.update(settings) {
                        reload.push(id);
                    }
                    node
                }
                None => AccountNode::new(settings),
            };
            node.color = colors.get(&id).and_then(|c| ui::color(c));
            self.accounts.push(node);
        }
        self.validate_selection();
        reload
    }

    /// Falls back to the account or to all accounts when the selected node no longer exists.
    pub fn validate_selection(&mut self) {
        let valid = match &self.selected {
            Selected::All => Selected::All,
            Selected::Account(id) | Selected::Folder(id, _) => match self.account(*id) {
                None => Selected::All,
                Some(account) => match (&self.selected, &account.folders) {
                    (Selected::Folder(_, scope), Folders::Loaded(folders)) if folders.iter().any(|f| f.scope == *scope) => {
                        self.selected.clone()
                    }
                    _ => Selected::Account(*id),
                },
            },
        };
        self.selected = valid;
    }

    pub fn color(&self, id: AccountId) -> Option<Color> {
        self.account(id).and_then(|a| a.color)
    }

    pub fn nodes(&self) -> Vec<Node> {
        let mut nodes = vec![Node::Select(Selected::All)];
        for account in &self.accounts {
            nodes.push(Node::Select(Selected::Account(account.id())));
            if account.expanded {
                match &account.folders {
                    Folders::Loaded(folders) if !folders.is_empty() => {
                        nodes.extend(folders.iter().map(|f| Node::Select(Selected::Folder(account.id(), f.scope.clone()))));
                    }
                    _ => nodes.push(Node::Placeholder),
                }
            }
        }
        nodes
    }

    fn all_item(&self) -> NavItem {
        let unread: usize = self.accounts.iter().map(|a| a.unread).sum();
        NavItem {
            kind: NavKind::All,
            name: tr("Nav_AllAccounts").into(),
            icon: IconKey::MailMultiple,
            unread: badge(unread),
            selected: self.selected == Selected::All,
            can_check: !self.accounts.is_empty(),
            by_account: self.by_account,
            by_folder: self.by_folder,
            ..Default::default()
        }
    }

    fn account_item(&self, account: &AccountNode, style: MessageListAccountColorStyle, dark: bool) -> NavItem {
        let (status, status_tone) = match account.state {
            AccountConnectionState::Error => (IconKey::Error, Tone::Error),
            AccountConnectionState::Synchronizing => (IconKey::Sync, Tone::Accent),
            AccountConnectionState::Paused | AccountConnectionState::Disabled => (IconKey::Pause, Tone::Muted),
            _ if account.missing_folders => (IconKey::Warning, Tone::Warning),
            _ => (IconKey::None, Tone::Muted),
        };
        let color = account.color.unwrap_or(NEUTRAL);
        let view = &account.settings.view;
        NavItem {
            kind: NavKind::Account,
            name: account.name().into(),
            tip: account.status_text().into(),
            unread: badge(account.unread),
            status,
            status_tone,
            marker: color,
            background: if style == MessageListAccountColorStyle::None { Color::default() } else { account_tint(color, dark) },
            selected: self.selected == Selected::Account(account.id()),
            expandable: !account.is_flat(),
            expanded: account.expanded,
            read_only: account.settings.access_mode == AccessMode::ReadOnly,
            flat: account.is_flat(),
            can_check: account.settings.is_enabled,
            folder_options: account.has_folder_options(),
            by_folder: account.grouped_by_folder(),
            read_filter: view.read_filter as i32,
            flagged_only: view.flagged_only,
            ..Default::default()
        }
    }

    /// Lines of the tree, in the order of `nodes`.
    pub fn tree(&self, style: MessageListAccountColorStyle, dark: bool) -> Vec<NavItem> {
        let placeholder = |key| NavItem { kind: NavKind::Placeholder, name: tr(key).into(), ..Default::default() };
        let mut items = vec![self.all_item()];
        for account in &self.accounts {
            items.push(self.account_item(account, style, dark));
            if !account.expanded {
                continue;
            }
            match &account.folders {
                Folders::NotLoaded | Folders::Loading => items.push(placeholder("Nav_LoadingFolders")),
                Folders::Failed => items.push(placeholder("Nav_FoldersUnavailable")),
                Folders::Loaded(folders) if folders.is_empty() => items.push(placeholder("Nav_NoMonitoredFolders")),
                Folders::Loaded(folders) => items.extend(folders.iter().map(|f| NavItem {
                    kind: NavKind::Folder,
                    name: f.name.as_str().into(),
                    icon: f.icon,
                    unread: badge(f.unread as usize),
                    selected: matches!(&self.selected, Selected::Folder(id, scope) if *id == account.id() && *scope == f.scope),
                    can_check: account.settings.is_enabled,
                    can_exclude: f.can_exclude,
                    ..Default::default()
                })),
            }
        }
        items
    }

    pub fn tab_items(&self, style: MessageListAccountColorStyle, dark: bool) -> Vec<NavItem> {
        std::iter::once(self.all_item()).chain(self.accounts.iter().map(|a| self.account_item(a, style, dark))).collect()
    }

    pub fn selected_tab(&self) -> usize {
        self.selected.account().and_then(|id| self.accounts.iter().position(|a| a.id() == id)).map_or(0, |i| i + 1)
    }

    /// Selection behind the entries of the folder box beside the tabs; empty when the account has no folder tree.
    pub fn tab_folders(&self) -> Vec<(String, Selected)> {
        let Some(account) = self.selected_account().filter(|a| !a.is_flat()) else { return vec![] };
        let mut result = vec![(tr("Tabs_AllFolders").to_owned(), Selected::Account(account.id()))];
        if let Folders::Loaded(folders) = &account.folders {
            result.extend(folders.iter().map(|f| (f.name.clone(), Selected::Folder(account.id(), f.scope.clone()))));
        }
        result
    }

    /// Order and filters of the shown messages as cache queries, one for each group of accounts with the same filter.
    pub fn queries(&self, search: &str, unread_only: bool, sort: MessageSortField, descending: bool) -> Vec<MessageQuery> {
        let search: String = search.trim().chars().take(200).collect();
        let template = MessageQuery {
            search_text: (!search.is_empty()).then_some(search),
            sort_by: sort,
            descending,
            limit: MAX_LISTED_MESSAGES,
            ..Default::default()
        };
        let with_filter =
            |accounts: Vec<AccountId>, folder_id: Option<String>, (read, flagged): (ReadStateFilter, bool)| MessageQuery {
                accounts,
                folder_id,
                unread_only: read == ReadStateFilter::UnreadOnly,
                read_messages_only: read == ReadStateFilter::ReadOnly,
                flagged_only: flagged,
                ..template.clone()
            };
        let filter = |account: Option<&AccountSettings>| {
            let view = account.map(|a| a.view.clone()).unwrap_or_default();
            (if unread_only { ReadStateFilter::UnreadOnly } else { view.read_filter }, view.flagged_only)
        };
        match &self.selected {
            Selected::Account(id) => return vec![with_filter(vec![*id], None, filter(self.settings(*id)))],
            Selected::Folder(id, scope) => return vec![with_filter(vec![*id], Some(scope.clone()), filter(self.settings(*id)))],
            Selected::All => {}
        }
        let mut groups: Vec<((ReadStateFilter, bool), Vec<AccountId>)> = vec![];
        for account in &self.accounts {
            let wanted = filter(Some(&account.settings));
            match groups.iter_mut().find(|(f, _)| *f == wanted) {
                Some((_, ids)) => ids.push(account.id()),
                None => groups.push((wanted, vec![account.id()])),
            }
        }
        match groups.len() {
            0 => vec![with_filter(vec![], None, filter(None))],
            1 => vec![with_filter(vec![], None, groups[0].0)],
            _ => groups.into_iter().map(|(f, ids)| with_filter(ids, None, f)).collect(),
        }
    }
}

fn badge(count: usize) -> slint::SharedString {
    if count > 0 { count.to_string().into() } else { Default::default() }
}

/// Order of the cache query, used to merge the results of several queries.
pub fn compare_messages(x: &CachedMessage, y: &CachedMessage, field: MessageSortField, descending: bool) -> Ordering {
    let (a, b) = (&x.summary, &y.summary);
    let order = match field {
        MessageSortField::Sender => {
            let address = |s: &mailmonitor_core::messages::MessageSummary| s.from.as_ref().map(|f| f.address.to_uppercase());
            address(a).cmp(&address(b))
        }
        MessageSortField::Subject => a.subject.to_uppercase().cmp(&b.subject.to_uppercase()),
        MessageSortField::Size => a.size_bytes.cmp(&b.size_bytes),
        MessageSortField::Account => a.key.account_id.to_string().cmp(&b.key.account_id.to_string()),
        MessageSortField::ReceivedUtc => a.received_utc.cmp(&b.received_utc),
    };
    (if descending { order.reverse() } else { order }).then_with(|| a.key.to_string().cmp(&b.key.to_string()))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::strings::{Language, test_language};

    fn account(n: u128) -> AccountSettings {
        AccountSettings {
            sort_order: n as i32,
            ..AccountSettings::new(AccountId(uuid::Uuid::from_u128(n)), format!("A{n}"), MailProtocol::Imap)
        }
    }

    fn folder(id: &str, role: FolderRole) -> MailFolder {
        MailFolder { id: id.into(), display_name: id.into(), role, ..Default::default() }
    }

    fn navigation(accounts: Vec<AccountSettings>) -> Navigation {
        let mut n = Navigation::default();
        n.set_accounts(accounts);
        n
    }

    fn query(n: &Navigation, unread: bool) -> Vec<MessageQuery> {
        n.queries("", unread, MessageSortField::ReceivedUtc, true)
    }

    #[test]
    fn accounts_with_the_same_filter_share_one_query() {
        let mut n = navigation(vec![account(1), account(2)]);
        assert_eq!(query(&n, false), [MessageQuery { limit: MAX_LISTED_MESSAGES, ..Default::default() }]);
        let mut unread = account(2);
        unread.view.read_filter = ReadStateFilter::UnreadOnly;
        n.set_accounts(vec![account(1), unread, account(3)]);
        let queries = query(&n, false);
        assert_eq!(queries.len(), 2);
        assert_eq!((queries[0].accounts.len(), queries[0].unread_only), (2, false));
        assert_eq!((queries[1].accounts.len(), queries[1].unread_only), (1, true));
        // The global filter makes all filters equal again.
        assert_eq!(query(&n, true).len(), 1);
    }

    #[test]
    fn a_folder_query_uses_the_scope_and_search_is_trimmed_and_limited() {
        let mut n = navigation(vec![account(1)]);
        n.selected = Selected::Folder(account(1).id, "inbox".into());
        let q = &n.queries(&format!("  {}  ", "x".repeat(300)), false, MessageSortField::Subject, false)[0];
        assert_eq!((q.folder_id.as_deref(), q.accounts.as_slice()), (Some("inbox"), &[account(1).id][..]));
        assert_eq!(q.search_text.as_ref().unwrap().len(), 200);
        assert!(!q.descending);
    }

    #[test]
    fn folders_are_ordered_and_the_inbox_cannot_be_excluded() {
        let _language = test_language(Language::English);
        let mut settings = account(1);
        settings.monitor_all_folders = true;
        let mut n = navigation(vec![settings]);
        n.accounts[0].expanded = true;
        n.accounts[0].set_folders(&[
            folder("Work", FolderRole::None),
            folder("INBOX", FolderRole::Inbox),
            folder("Old", FolderRole::Archive),
        ]);
        let tree = n.tree(MessageListAccountColorStyle::Stripe, false);
        assert_eq!(tree.len(), n.nodes().len());
        assert_eq!(tree.iter().skip(2).map(|i| i.name.to_string()).collect::<Vec<_>>(), ["Inbox", "Archive", "Work"]);
        assert_eq!(tree.iter().skip(2).map(|i| i.can_exclude).collect::<Vec<_>>(), [false, true, true]);
        assert_eq!(n.nodes()[2], Node::Select(Selected::Folder(account(1).id, "inbox".into())));
    }

    #[test]
    fn the_selection_falls_back_when_its_node_disappears() {
        let mut n = navigation(vec![account(1), account(2)]);
        n.accounts[0].set_folders(&[folder("INBOX", FolderRole::Inbox)]);
        n.selected = Selected::Folder(account(1).id, "inbox".into());
        n.set_accounts(vec![account(1), account(2)]);
        assert!(matches!(n.selected, Selected::Folder(..)));
        let mut flat = account(1);
        flat.view.folder_display = FolderDisplayMode::Flat;
        n.set_accounts(vec![flat, account(2)]);
        assert_eq!(n.selected, Selected::Account(account(1).id));
        n.set_accounts(vec![account(2)]);
        assert_eq!(n.selected, Selected::All);
    }

    #[test]
    fn expanded_accounts_reload_folders_after_a_change_that_matters() {
        let mut n = navigation(vec![account(1)]);
        n.accounts[0].expanded = true;
        let renamed = AccountSettings { display_name: "New".into(), ..account(1) };
        assert!(n.set_accounts(vec![renamed.clone()]).is_empty());
        let more = AccountSettings { monitored_folders: vec!["INBOX".into(), "B".into()], ..renamed };
        assert_eq!(n.set_accounts(vec![more]), [account(1).id]);
    }

    #[test]
    fn errors_show_the_category_but_not_the_server_text() {
        let _language = test_language(Language::English);
        let mut n = navigation(vec![account(1)]);
        let mut status = AccountRuntimeStatus::new(account(1).id);
        status.state = AccountConnectionState::Error;
        status.last_error = Some("Network: secret server text".into());
        n.accounts[0].apply_status(&status);
        assert!(n.accounts[0].is_error());
        assert!(!n.accounts[0].status_text().contains("secret"));
    }

    #[test]
    fn merged_results_keep_the_query_order() {
        let m = |id: &str, subject: &str| crate::message_rows::tests::message(1, id, subject);
        let mut all = [m("1", "b"), m("2", "A"), m("3", "a")];
        all.sort_by(|x, y| compare_messages(x, y, MessageSortField::Subject, false));
        assert_eq!(all.each_ref().map(|x| x.summary.key.provider_message_id.as_str()), ["2", "3", "1"]);
    }
}
