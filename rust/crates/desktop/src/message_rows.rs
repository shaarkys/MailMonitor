//! Messages as shown in the list: display values, sorting, grouping, selection and the lazy model behind the list view.

use crate::{
    display, locale,
    strings::tr,
    ui::{IconKey, Row, Tone},
};
use mailmonitor_core::{
    accounts::AccountId,
    configuration::MessageListAccountColorStyle,
    messages::MessageKey,
    providers::{MessageOperationKind, OperationState},
    storage::CachedMessage,
};
use mailmonitor_security::text::clean_single_line;
use slint::{Color, Model, ModelNotify, ModelTracker, SharedString};
use std::{
    any::Any,
    cell::RefCell,
    cmp::Ordering,
    collections::{HashMap, HashSet},
};

pub const NEUTRAL: Color = Color::from_rgb_u8(0x75, 0x75, 0x75);

/// Row background for an account colour (about 12 % over light and 16 % over dark content).
pub fn account_tint(color: Color, dark: bool) -> Color {
    with_alpha(color, if dark { 0x29 } else { 0x1F })
}

/// Row background for a rule highlight; stronger than an account tint, but every text colour stays readable on it.
pub fn highlight_tint(color: Color, dark: bool) -> Color {
    with_alpha(color, if dark { 0x2F } else { 0x2E })
}

fn with_alpha(color: Color, alpha: u8) -> Color {
    Color::from_argb_u8(alpha, color.red(), color.green(), color.blue())
}

/// Name and colour of the account of a message.
#[derive(Clone)]
pub struct AccountLook {
    pub name: SharedString,
    pub color: Option<Color>,
}

/// One message of the list. Texts are made when the row becomes visible.
#[derive(Clone)]
pub struct MessageRow {
    pub message: CachedMessage,
    pub account: AccountLook,
    /// Localized folder name once the folder list of the account is known.
    folder: SharedString,
    pub read: bool,
    pub new: bool,
}

impl MessageRow {
    pub fn new(message: CachedMessage, account: AccountLook, folder: Option<SharedString>) -> Self {
        let read = message.is_effectively_read();
        let new = message.local.is_new && !read;
        let folder = folder.unwrap_or_else(|| {
            let id = message.summary.folder_ids.first().map(String::as_str).unwrap_or("");
            // The name of the IMAP inbox is case-insensitive (RFC 3501).
            if id.eq_ignore_ascii_case("INBOX") { tr("Folder_Inbox").into() } else { clean_single_line(id, 200).into() }
        });
        Self { message, account, folder, read, new }
    }

    pub fn key(&self) -> &MessageKey {
        &self.message.summary.key
    }
    pub fn account_id(&self) -> AccountId {
        self.key().account_id
    }
    pub fn folder_id(&self) -> Option<&str> {
        self.message.summary.folder_ids.first().map(String::as_str)
    }
    pub fn folder_name(&self) -> &str {
        &self.folder
    }
    pub fn marked(&self) -> bool {
        self.message.local.marked_for_delete
    }

    pub fn sender_address(&self) -> String {
        self.message.summary.from.as_ref().map(|f| clean_single_line(&f.address, 320)).unwrap_or_default()
    }

    pub fn sender(&self) -> String {
        let name = self.message.summary.from.as_ref().and_then(|f| f.display_name.as_deref()).map(|n| clean_single_line(n, 200));
        name.filter(|n| !n.is_empty())
            .or_else(|| Some(self.sender_address()).filter(|a| !a.is_empty()))
            .unwrap_or_else(|| tr("Common_UnknownSender").to_owned())
    }

    pub fn subject(&self) -> String {
        let subject = clean_single_line(&self.message.summary.subject, 500);
        if subject.is_empty() { tr("Common_NoSubject").to_owned() } else { subject }
    }

    pub fn matched_rules(&self) -> String {
        self.message.local.matched_rules.iter().map(|r| clean_single_line(r, 100)).collect::<Vec<_>>().join(", ")
    }

    pub fn categories(&self) -> Vec<String> {
        let mut result: Vec<String> = vec![];
        for category in &self.message.local.categories {
            let category = clean_single_line(category, 100);
            if !category.is_empty() && !result.contains(&category) {
                result.push(category);
            }
        }
        result
    }

    /// Highlight colour set by a rule; anything that is not a valid colour is ignored.
    pub fn highlight(&self) -> Option<Color> {
        self.message.local.highlight_color.as_deref().and_then(crate::ui::color)
    }

    pub fn set_read(&mut self, read: bool) {
        self.read = read;
        self.new &= !read;
    }

    pub fn set_operation(&mut self, kind: MessageOperationKind, state: OperationState) {
        self.message.local.last_operation_kind = Some(kind);
        self.message.local.last_operation_state = Some(state);
    }

    fn status(&self) -> String {
        display::operation_status(self.message.local.last_operation_kind, self.message.local.last_operation_state)
    }

    pub fn read_tip(&self) -> &'static str {
        tr(match (self.new, self.read, self.message.summary.is_read) {
            (true, ..) => "Read_New",
            (_, false, _) => "Read_Unread",
            (_, true, Some(true)) => "Read_Read",
            _ => "Read_ReadLocally",
        })
    }

    fn row(&self, look: Appearance, selected: bool, current: bool) -> Row {
        let summary = &self.message.summary;
        let highlight = self.highlight();
        let background = match (highlight, self.account.color) {
            (Some(color), _) => highlight_tint(color, look.dark),
            (None, Some(color)) if look.style == MessageListAccountColorStyle::RowTint => account_tint(color, look.dark),
            _ => Color::default(),
        };
        let (sender, subject) = (self.sender(), self.subject());
        let received = display::date_time(summary.received_utc);
        let categories = self.categories().join(", ");
        let rules = self.matched_rules();
        let rule_tip = match (rules.is_empty(), categories.is_empty()) {
            (true, _) => String::new(),
            (false, true) => crate::strings::trf("Row_RuleToolTip", &[&rules]),
            (false, false) => crate::strings::trf("Row_RuleToolTipWithCategories", &[&rules, &categories]),
        };
        let status = self.status();
        let state = self.message.local.last_operation_state;
        let (status_icon, status_tone, help) = match state {
            None => (IconKey::None, Tone::Muted, None),
            Some(OperationState::Pending) => (IconKey::Clock, Tone::Muted, None),
            Some(OperationState::Confirmed) => (IconKey::Success, Tone::Success, None),
            Some(OperationState::Ambiguous) => (IconKey::Warning, Tone::Warning, Some("OperationState_AmbiguousHelp")),
            Some(OperationState::Rejected) => (IconKey::Error, Tone::Error, Some("OperationState_RejectedHelp")),
            Some(OperationState::Failed) => (IconKey::Error, Tone::Error, None),
        };
        let known = |value: Option<bool>, icon: IconKey, texts: [&'static str; 3]| match value {
            Some(true) => (icon, tr(texts[0])),
            None => (IconKey::Question, tr(texts[1])),
            Some(false) => (IconKey::None, tr(texts[2])),
        };
        let (flag, flag_tip) =
            known(summary.is_flagged, IconKey::FlagFilled, ["Flag_Flagged", "Flag_Unknown", "Flag_NotFlagged"]);
        let (attachment, attachment_tip) =
            known(summary.has_attachments, IconKey::Attachment, ["Attachment_Has", "Attachment_Unknown", "Attachment_None"]);
        let mut name =
            vec![self.read_tip().to_owned(), sender.clone(), subject.clone(), received.clone(), self.account.name.to_string()];
        if self.marked() {
            name.push(tr("Row_MarkedForDeletion").to_owned());
        }
        if !status.is_empty() {
            name.push(status.clone());
        }
        Row {
            account: self.account.name.clone(),
            account_color: self.account.color.unwrap_or(NEUTRAL),
            read: if self.new { 2 } else { i32::from(!self.read) },
            read_tip: self.read_tip().into(),
            sender: sender.into(),
            address: self.sender_address().into(),
            subject: subject.into(),
            folder: self.folder.clone(),
            received: received.into(),
            size: display::size(summary.size_bytes, summary.size_is_approximate).into(),
            attachment,
            attachment_tip: attachment_tip.into(),
            flag,
            flagged: summary.is_flagged == Some(true),
            flag_tip: flag_tip.into(),
            rules: rules.into(),
            rule_tip: rule_tip.into(),
            categories: categories.into(),
            status_tip: help.map_or_else(|| status.clone(), |h| format!("{status}\n{}", tr(h))).into(),
            status: status.into(),
            status_icon,
            status_tone,
            marked: self.marked(),
            has_highlight: highlight.is_some(),
            highlight: highlight.unwrap_or_default(),
            background,
            selected,
            current,
            accessible_name: name.join(", ").into(),
            ..Default::default()
        }
    }
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct Appearance {
    pub style: MessageListAccountColorStyle,
    pub dark: bool,
}

/// Sort order chosen in the header; the id is the column id stored in the settings.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct Sort {
    pub column: Option<String>,
    pub descending: bool,
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct Grouping {
    pub account: bool,
    pub folder: bool,
    /// The list shows several accounts, so a folder alone does not say whose it is.
    pub several_accounts: bool,
}

#[derive(Clone, Copy)]
enum Group {
    Account,
    Folder,
    FolderOfAccount,
}

enum Line {
    Group { path: String, title: String, count: usize, nested: bool },
    Message(usize),
}

#[derive(Default)]
struct State {
    rows: Vec<MessageRow>,
    lines: Vec<Line>,
    selected: HashSet<MessageKey>,
    current: Option<MessageKey>,
    /// Where a range selection starts.
    anchor: Option<MessageKey>,
    look: Appearance,
    sort: Sort,
    grouping: Grouping,
    collapsed: HashSet<String>,
    /// Being deleted or moved away: loaded, but neither shown nor selectable.
    hidden: HashSet<MessageKey>,
}

/// The message list: `Model` for the list view and the selection.
#[derive(Default)]
pub struct MessageList {
    state: RefCell<State>,
    notify: ModelNotify,
}

fn compare(a: &MessageRow, b: &MessageRow, column: &str) -> Ordering {
    let (x, y) = (&a.message.summary, &b.message.summary);
    let read = |r: &MessageRow| if r.new { 0 } else { 1 + i32::from(r.read) };
    // No attachment, then unknown, then present: the order of the texts that the .NET version sorts by.
    let known = |v: Option<bool>| match v {
        Some(false) => 0,
        None => 1,
        Some(true) => 2,
    };
    match column {
        "Account" => locale::compare(&a.account.name, &b.account.name),
        "Read" => read(a).cmp(&read(b)),
        "Sender" => locale::compare(&a.sender(), &b.sender()),
        "SenderAddress" => locale::compare(&a.sender_address(), &b.sender_address()),
        "Subject" => locale::compare(&a.subject(), &b.subject()),
        "Folder" => locale::compare(&a.folder, &b.folder),
        "Received" => x.received_utc.cmp(&y.received_utc),
        "Size" => x.size_bytes.unwrap_or(-1).cmp(&y.size_bytes.unwrap_or(-1)),
        "Attachment" => known(x.has_attachments).cmp(&known(y.has_attachments)),
        "Flag" => known(x.is_flagged).cmp(&known(y.is_flagged)),
        "RuleMatches" => locale::compare(&a.matched_rules(), &b.matched_rules()),
        "Categories" => locale::compare(&a.categories().join(", "), &b.categories().join(", ")),
        "Status" => locale::compare(&a.status(), &b.status()),
        _ => Ordering::Equal,
    }
}

impl State {
    /// Sorts the loaded rows and rebuilds the visible lines (group headers and messages).
    fn arrange(&mut self) {
        if let Some(column) = self.sort.column.as_deref() {
            let descending = self.sort.descending;
            // Stable: equal rows keep the order of the cache query.
            self.rows.sort_by(|a, b| {
                let order = compare(a, b, column);
                if descending { order.reverse() } else { order }
            });
        }
        self.lines.clear();
        let all: Vec<usize> = (0..self.rows.len()).filter(|i| !self.hidden.contains(self.rows[*i].key())).collect();
        if !self.grouping.account && !self.grouping.folder {
            self.lines.extend(all.into_iter().map(Line::Message));
            return;
        }
        let outer = match self.grouping {
            Grouping { account: true, .. } => Group::Account,
            Grouping { several_accounts: true, .. } => Group::FolderOfAccount,
            _ => Group::Folder,
        };
        for (title, members) in self.groups(&all, outer) {
            let path = title.clone();
            let open = !self.collapsed.contains(&path);
            self.lines.push(Line::Group { path: path.clone(), title, count: members.len(), nested: false });
            if !open {
                continue;
            }
            if !(self.grouping.account && self.grouping.folder) {
                self.lines.extend(members.into_iter().map(Line::Message));
                continue;
            }
            for (title, members) in self.groups(&members, Group::Folder) {
                let path = format!("{path}\n{title}");
                let open = !self.collapsed.contains(&path);
                self.lines.push(Line::Group { path, title, count: members.len(), nested: true });
                if open {
                    self.lines.extend(members.into_iter().map(Line::Message));
                }
            }
        }
    }

    /// Groups in the order of their first message.
    fn groups(&self, rows: &[usize], kind: Group) -> Vec<(String, Vec<usize>)> {
        let mut positions: HashMap<(&str, &str), usize> = HashMap::new();
        let mut result: Vec<(String, Vec<usize>)> = vec![];
        for &index in rows {
            let row = &self.rows[index];
            let key: (&str, &str) = match kind {
                Group::Account => (&row.account.name, ""),
                Group::Folder => (&row.folder, ""),
                Group::FolderOfAccount => (&row.folder, &row.account.name),
            };
            let position = *positions.entry(key).or_insert_with(|| {
                let title = if key.1.is_empty() { key.0.to_owned() } else { format!("{} ({})", key.0, key.1) };
                result.push((title, vec![]));
                result.len() - 1
            });
            result[position].1.push(index);
        }
        result
    }

    fn message_at(&self, line: usize) -> Option<&MessageRow> {
        match self.lines.get(line)? {
            Line::Message(index) => self.rows.get(*index),
            Line::Group { .. } => None,
        }
    }

    fn line_of(&self, key: &MessageKey) -> Option<usize> {
        self.lines.iter().position(|l| matches!(l, Line::Message(i) if self.rows[*i].key() == key))
    }
}

/// Step of the keyboard cursor in the list.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Step {
    By(isize),
    First,
    Last,
}

impl MessageList {
    /// Replaces the messages; the selection keeps the messages that are still there. Returns whether the selection changed.
    pub fn replace(&self, rows: Vec<MessageRow>) -> bool {
        let changed = {
            let state = &mut *self.state.borrow_mut();
            let keys: HashSet<&MessageKey> = rows.iter().map(MessageRow::key).collect();
            let before = state.selected.len();
            state.selected.retain(|k| keys.contains(k));
            for key in [&mut state.current, &mut state.anchor] {
                if key.as_ref().is_some_and(|k| !keys.contains(k)) {
                    *key = None;
                }
            }
            state.rows = rows;
            state.arrange();
            state.selected.len() != before
        };
        self.notify.reset();
        changed
    }

    /// Hides messages while they are deleted, also when the list is loaded again meanwhile. Returns whether the selection changed.
    pub fn hide(&self, keys: &HashSet<MessageKey>) -> bool {
        let mut changed = false;
        self.rearrange(|s| {
            let before = s.selected.len();
            s.selected.retain(|k| !keys.contains(k));
            changed = s.selected.len() != before;
            for key in [&mut s.current, &mut s.anchor] {
                if key.as_ref().is_some_and(|k| keys.contains(k)) {
                    *key = None;
                }
            }
            s.hidden.extend(keys.iter().cloned());
            true
        });
        changed
    }

    /// Shows messages again that `hide` has hidden, as far as they are still loaded.
    pub fn unhide(&self, keys: &HashSet<MessageKey>) {
        self.rearrange(|s| {
            s.hidden.retain(|k| !keys.contains(k));
            s.rows.iter().any(|r| keys.contains(r.key()))
        });
    }

    pub fn is_hidden(&self, key: &MessageKey) -> bool {
        self.state.borrow().hidden.contains(key)
    }

    /// Number of loaded messages that are hidden.
    pub fn hidden_count(&self) -> usize {
        let state = self.state.borrow();
        state.rows.iter().filter(|r| state.hidden.contains(r.key())).count()
    }

    fn rearrange(&self, change: impl FnOnce(&mut State) -> bool) {
        let changed = {
            let state = &mut *self.state.borrow_mut();
            let changed = change(state);
            if changed {
                state.arrange();
            }
            changed
        };
        if changed {
            self.notify.reset();
        }
    }

    pub fn set_sort(&self, sort: Sort) {
        self.rearrange(|s| std::mem::replace(&mut s.sort, sort.clone()) != sort);
    }
    pub fn set_grouping(&self, grouping: Grouping) {
        self.rearrange(|s| std::mem::replace(&mut s.grouping, grouping) != grouping);
    }

    /// Opens or closes the group at this line; false when the line is a message.
    pub fn toggle_group(&self, line: usize) -> bool {
        let path = match self.state.borrow().lines.get(line) {
            Some(Line::Group { path, .. }) => path.clone(),
            _ => return false,
        };
        self.rearrange(|s| {
            if !s.collapsed.remove(&path) {
                s.collapsed.insert(path);
            }
            true
        });
        true
    }

    pub fn set_appearance(&self, look: Appearance) {
        if std::mem::replace(&mut self.state.borrow_mut().look, look) != look {
            self.refresh();
        }
    }

    /// Redraws all lines without changing their number.
    pub fn refresh(&self) {
        for line in 0..self.row_count() {
            self.notify.row_changed(line);
        }
    }

    /// Messages in the order shown on the screen, including those in closed groups.
    pub fn keys(&self) -> Vec<MessageKey> {
        let state = self.state.borrow();
        state.rows.iter().map(MessageRow::key).filter(|k| !state.hidden.contains(k)).cloned().collect()
    }

    pub fn find(&self, key: &MessageKey) -> Option<MessageRow> {
        let state = self.state.borrow();
        state.rows.iter().find(|r| r.key() == key && !state.hidden.contains(key)).cloned()
    }

    pub fn at(&self, line: usize) -> Option<MessageRow> {
        self.state.borrow().message_at(line).cloned()
    }

    pub fn line_of(&self, key: &MessageKey) -> Option<usize> {
        self.state.borrow().line_of(key)
    }

    /// The message before or after another one on the screen.
    pub fn adjacent(&self, key: &MessageKey, offset: isize) -> Option<MessageRow> {
        let state = self.state.borrow();
        if state.hidden.contains(key) {
            // The window of a message that is being deleted still leads to its neighbours.
            let position = state.rows.iter().position(|r| r.key() == key)?;
            let shown = |r: &&MessageRow| !state.hidden.contains(r.key());
            return if offset < 0 {
                state.rows[..position].iter().rev().find(shown).cloned()
            } else {
                state.rows[position..].iter().find(shown).cloned()
            };
        }
        let shown: Vec<usize> =
            state.lines.iter().filter_map(|l| if let Line::Message(i) = l { Some(*i) } else { None }).collect();
        let position = shown.iter().position(|i| state.rows[*i].key() == key)?;
        let target = position.checked_add_signed(offset)?;
        shown.get(target).map(|i| state.rows[*i].clone())
    }

    /// Changes the rows with these keys and redraws them.
    pub fn change(&self, keys: &HashSet<MessageKey>, mut change: impl FnMut(&mut MessageRow)) {
        let lines: Vec<usize> = {
            let state = &mut *self.state.borrow_mut();
            for row in state.rows.iter_mut().filter(|r| keys.contains(r.key())) {
                change(row);
            }
            (0..state.lines.len()).filter(|l| state.message_at(*l).is_some_and(|r| keys.contains(r.key()))).collect()
        };
        for line in lines {
            self.notify.row_changed(line);
        }
    }

    pub fn change_all(&self, mut change: impl FnMut(&mut MessageRow)) {
        self.state.borrow_mut().rows.iter_mut().for_each(&mut change);
        self.refresh();
    }

    /// Selected messages in list order.
    pub fn selection(&self) -> Vec<MessageRow> {
        let state = self.state.borrow();
        if state.selected.is_empty() {
            return vec![];
        }
        state.rows.iter().filter(|r| state.selected.contains(r.key())).cloned().collect()
    }

    fn select_with(&self, change: impl FnOnce(&mut State)) {
        let changed: Vec<usize> = {
            let state = &mut *self.state.borrow_mut();
            let (selected, current) = (state.selected.clone(), state.current.clone());
            change(state);
            (0..state.lines.len())
                .filter(|l| {
                    state.message_at(*l).is_some_and(|r| {
                        let key = r.key();
                        selected.contains(key) != state.selected.contains(key)
                            || (current.as_ref() == Some(key)) != (state.current.as_ref() == Some(key))
                    })
                })
                .collect()
        };
        for line in changed {
            self.notify.row_changed(line);
        }
    }

    pub fn select_only(&self, key: &MessageKey) {
        self.select_with(|s| {
            s.selected = HashSet::from([key.clone()]);
            s.current = Some(key.clone());
            s.anchor = Some(key.clone());
        });
    }

    /// Selects a message and opens the groups that hide it.
    pub fn reveal(&self, key: &MessageKey) {
        if self.line_of(key).is_none() {
            self.rearrange(|s| {
                s.collapsed.clear();
                true
            });
        }
        self.select_only(key);
    }

    pub fn select_all(&self) {
        self.select_with(|s| {
            s.selected = s.rows.iter().map(MessageRow::key).filter(|k| !s.hidden.contains(k)).cloned().collect()
        });
    }

    /// Click on a message: alone, with Ctrl (add or remove) or with Shift (range from the anchor).
    pub fn click(&self, line: usize, control: bool, shift: bool) {
        let Some(key) = self.at(line).map(|r| r.key().clone()) else { return };
        if shift {
            self.select_range(line, control);
        } else if control {
            self.select_with(|s| {
                if !s.selected.remove(&key) {
                    s.selected.insert(key.clone());
                }
                s.current = Some(key.clone());
                s.anchor = Some(key);
            });
        } else {
            self.select_only(&key);
        }
    }

    fn select_range(&self, line: usize, keep: bool) {
        self.select_with(|s| {
            let anchor = s.anchor.as_ref().and_then(|a| s.line_of(a)).unwrap_or(line);
            let range: HashSet<MessageKey> =
                (anchor.min(line)..=anchor.max(line)).filter_map(|l| s.message_at(l).map(|r| r.key().clone())).collect();
            if keep {
                s.selected.extend(range);
            } else {
                s.selected = range;
            }
            s.current = s.message_at(line).map(|r| r.key().clone());
            if s.anchor.is_none() {
                s.anchor = s.current.clone();
            }
        });
    }

    /// Right click: selects the message unless it already belongs to the selection.
    pub fn select_for_menu(&self, line: usize) {
        if let Some(row) = self.at(line)
            && !self.state.borrow().selected.contains(row.key())
        {
            self.select_only(row.key());
        }
    }

    /// Moves the keyboard cursor; returns the line that should be visible.
    pub fn step(&self, step: Step, extend: bool) -> Option<usize> {
        let target = {
            let state = self.state.borrow();
            let shown: Vec<usize> = (0..state.lines.len()).filter(|l| matches!(state.lines[*l], Line::Message(_))).collect();
            let last = shown.len().checked_sub(1)?;
            let current = state.current.as_ref().and_then(|c| state.line_of(c)).and_then(|l| shown.iter().position(|s| *s == l));
            let position = match (step, current) {
                (Step::First, _) => 0,
                (Step::Last, _) => last,
                (Step::By(_), None) => 0,
                (Step::By(offset), Some(current)) => current.saturating_add_signed(offset).min(last),
            };
            shown[position]
        };
        self.click(target, false, extend);
        Some(target)
    }

    /// Selects the message below the lowest of `keys` and returns its line. Nothing changes at the end of the list, or when the
    /// user has selected something else in the meantime.
    pub fn select_next_after(&self, keys: &HashSet<MessageKey>) -> Option<usize> {
        let next = {
            let state = self.state.borrow();
            if state.selected.len() != keys.len() || !keys.iter().all(|k| state.selected.contains(k)) {
                return None;
            }
            let last = keys.iter().filter_map(|k| state.line_of(k)).max()?;
            (last + 1..state.lines.len()).find(|l| matches!(state.lines[*l], Line::Message(_)))?
        };
        self.click(next, false, false);
        Some(next)
    }
}

impl Model for MessageList {
    type Data = Row;

    fn row_count(&self) -> usize {
        self.state.borrow().lines.len()
    }

    fn row_data(&self, line: usize) -> Option<Row> {
        let state = self.state.borrow();
        Some(match state.lines.get(line)? {
            Line::Group { path, title, count, nested } => Row {
                group: true,
                nested: *nested,
                expanded: !state.collapsed.contains(path),
                title: format!("{title} ({count})").into(),
                ..Default::default()
            },
            Line::Message(index) => {
                let row = &state.rows[*index];
                row.row(state.look, state.selected.contains(row.key()), state.current.as_ref() == Some(row.key()))
            }
        })
    }

    fn model_tracker(&self) -> &dyn ModelTracker {
        &self.notify
    }

    fn as_any(&self) -> &dyn Any {
        self
    }
}

#[cfg(test)]
pub(crate) mod tests {
    use super::*;
    use crate::strings::{Language, test_language};
    use mailmonitor_core::{
        messages::{MailAddress, MessageSummary},
        storage::LocalMessageState,
    };

    pub fn message(account: u128, id: &str, subject: &str) -> CachedMessage {
        let mut summary = MessageSummary::new(MessageKey::new(AccountId(uuid::Uuid::from_u128(account)), id));
        summary.subject = subject.into();
        summary.folder_ids = vec!["INBOX".into()];
        CachedMessage { summary, local: LocalMessageState::default() }
    }

    fn row(account: u128, id: &str, subject: &str) -> MessageRow {
        let look = AccountLook { name: format!("Account {account}").into(), color: Some(Color::from_rgb_u8(1, 2, 3)) };
        MessageRow::new(message(account, id, subject), look, None)
    }

    fn list(rows: Vec<MessageRow>) -> MessageList {
        let list = MessageList::default();
        list.replace(rows);
        list
    }

    fn subjects(list: &MessageList) -> Vec<String> {
        (0..list.row_count())
            .map(|l| list.row_data(l).unwrap())
            .map(|r| if r.group { format!("[{}]", r.title) } else { r.subject.to_string() })
            .collect()
    }

    fn selected(list: &MessageList) -> Vec<String> {
        list.selection().iter().map(|r| r.subject()).collect()
    }

    #[test]
    fn untrusted_texts_are_cleaned_and_empty_ones_replaced() {
        let _language = test_language(Language::English);
        let mut m = message(1, "1", "Invoice\u{202E}fdp.exe\r\nX: y");
        m.summary.from = Some(MailAddress { display_name: Some("\u{200B} ".into()), address: "a@example.com".into() });
        let r = MessageRow::new(m, AccountLook { name: "A".into(), color: None }, None);
        assert!(!r.subject().contains(['\u{202E}', '\r', '\n']));
        assert_eq!(r.sender(), "a@example.com");
        assert_eq!(r.folder_name(), tr("Folder_Inbox"));
        let empty = row(1, "2", "");
        assert_eq!((empty.subject().as_str(), empty.sender().as_str()), (tr("Common_NoSubject"), tr("Common_UnknownSender")));
    }

    #[test]
    fn a_highlight_wins_over_the_account_tint() {
        let _language = test_language(Language::English);
        let mut r = row(1, "1", "a");
        let look = |style, dark| Appearance { style, dark };
        use MessageListAccountColorStyle::*;
        assert_eq!(r.row(look(Stripe, false), false, false).background.alpha(), 0);
        assert_eq!(r.row(look(RowTint, false), false, false).background.alpha(), 0x1F);
        assert_eq!(r.row(look(RowTint, true), false, false).background.alpha(), 0x29);
        r.message.local.highlight_color = Some("#C62828".into());
        assert_eq!(
            r.row(look(None, false), false, false).background,
            highlight_tint(Color::from_rgb_u8(0xC6, 0x28, 0x28), false)
        );
        r.message.local.highlight_color = Some("javascript".into());
        assert!(!r.row(look(Stripe, false), false, false).has_highlight);
    }

    #[test]
    fn a_new_message_that_was_read_is_not_new() {
        let mut m = message(1, "1", "a");
        m.local.is_new = true;
        let mut r = MessageRow::new(m.clone(), AccountLook { name: "A".into(), color: None }, None);
        assert!(r.new && !r.read);
        r.set_read(true);
        assert!(!r.new && r.read);
        r.set_read(false);
        assert!(!r.new && !r.read);
        m.local.local_read = Some(true);
        assert!(!MessageRow::new(m, AccountLook { name: "A".into(), color: None }, None).new);
    }

    #[test]
    fn sorts_by_any_column_and_keeps_query_order_for_equal_rows() {
        let _language = test_language(Language::English);
        let l = list(vec![row(2, "1", "b"), row(1, "2", "c"), row(2, "3", "A")]);
        assert_eq!(subjects(&l), ["b", "c", "A"]);
        l.set_sort(Sort { column: Some("Subject".into()), descending: false });
        assert_eq!(subjects(&l), ["A", "b", "c"]);
        l.set_sort(Sort { column: Some("Subject".into()), descending: true });
        assert_eq!(subjects(&l), ["c", "b", "A"]);
        l.set_sort(Sort { column: Some("Account".into()), descending: false });
        assert_eq!(subjects(&l), ["c", "b", "A"]);
    }

    #[test]
    fn hidden_messages_stay_away_until_they_are_shown_again() {
        let _language = test_language(Language::English);
        let rows = || vec![row(1, "1", "a"), row(1, "2", "b"), row(1, "3", "c")];
        let l = list(rows());
        let b = l.at(1).unwrap().key().clone();
        l.select_only(&b);
        let keys = HashSet::from([b.clone()]);
        assert!(l.hide(&keys));
        assert_eq!(subjects(&l), ["a", "c"]);
        assert!(l.selection().is_empty() && l.find(&b).is_none() && l.is_hidden(&b));
        // A load while the server still works must not bring them back.
        l.replace(rows());
        assert_eq!((subjects(&l), l.hidden_count()), (vec!["a".to_owned(), "c".to_owned()], 1));
        l.select_all();
        assert_eq!(l.selection().len(), 2);
        assert_eq!(l.adjacent(&b, -1).unwrap().subject(), "a");
        assert_eq!(l.adjacent(&b, 1).unwrap().subject(), "c");
        l.unhide(&keys);
        assert_eq!(subjects(&l), ["a", "b", "c"]);
        assert!(!l.is_hidden(&b));
    }

    #[test]
    fn groups_open_close_and_nest() {
        let _language = test_language(Language::English);
        let l = list(vec![row(1, "1", "a"), row(2, "2", "b"), row(1, "3", "c")]);
        l.set_grouping(Grouping { account: true, ..Default::default() });
        assert_eq!(subjects(&l), ["[Account 1 (2)]", "a", "c", "[Account 2 (1)]", "b"]);
        assert!(!l.toggle_group(1));
        assert!(l.toggle_group(0));
        assert_eq!(subjects(&l), ["[Account 1 (2)]", "[Account 2 (1)]", "b"]);
        l.set_grouping(Grouping { account: true, folder: true, several_accounts: true });
        assert!(l.toggle_group(0));
        assert_eq!(subjects(&l)[..3], ["[Account 1 (2)]", "[Inbox (2)]", "a"]);
        l.set_grouping(Grouping { folder: true, several_accounts: true, ..Default::default() });
        assert_eq!(subjects(&l), ["[Inbox (Account 1) (2)]", "a", "c", "[Inbox (Account 2) (1)]", "b"]);
        l.set_grouping(Grouping { folder: true, ..Default::default() });
        assert_eq!(subjects(&l), ["[Inbox (3)]", "a", "b", "c"]);
    }

    #[test]
    fn selection_with_mouse_and_keyboard() {
        let _language = test_language(Language::English);
        let l = list(vec![row(1, "1", "a"), row(1, "2", "b"), row(1, "3", "c"), row(1, "4", "d")]);
        l.click(1, false, false);
        l.click(3, false, true);
        assert_eq!(selected(&l), ["b", "c", "d"]);
        l.click(2, true, false);
        assert_eq!(selected(&l), ["b", "d"]);
        l.select_for_menu(1);
        assert_eq!(selected(&l), ["b", "d"], "the menu keeps a selection that contains the row");
        l.select_for_menu(0);
        assert_eq!(selected(&l), ["a"]);
        assert_eq!(l.step(Step::By(1), false), Some(1));
        assert_eq!(l.step(Step::By(1), true), Some(2));
        assert_eq!(selected(&l), ["b", "c"]);
        assert_eq!(l.step(Step::Last, false), Some(3));
        assert_eq!(l.step(Step::By(10), false), Some(3));
        l.select_all();
        assert_eq!(l.selection().len(), 4);
    }

    #[test]
    fn the_selection_survives_a_reload_and_drops_removed_messages() {
        let _language = test_language(Language::English);
        let l = list(vec![row(1, "1", "a"), row(1, "2", "b")]);
        l.select_all();
        assert!(!l.replace(vec![row(1, "2", "b"), row(1, "1", "a"), row(1, "3", "new")]));
        assert_eq!(selected(&l), ["b", "a"]);
        assert!(l.replace(vec![row(1, "2", "b")]));
        assert_eq!(selected(&l), ["b"]);
        // The same id in another account is another message.
        assert!(l.replace(vec![row(2, "2", "b")]));
        assert!(l.selection().is_empty());
    }

    #[test]
    fn neighbours_follow_the_order_on_the_screen() {
        let _language = test_language(Language::English);
        let l = list(vec![row(1, "1", "b"), row(1, "2", "a")]);
        l.set_sort(Sort { column: Some("Subject".into()), descending: false });
        let first = l.at(0).unwrap();
        assert_eq!(l.adjacent(first.key(), 1).unwrap().subject(), "b");
        assert!(l.adjacent(first.key(), -1).is_none());
    }

    #[test]
    fn after_marking_the_next_message_is_selected() {
        let _language = test_language(Language::English);
        let l = list(vec![row(1, "1", "a"), row(1, "2", "b"), row(2, "3", "c"), row(2, "4", "d")]);
        let keys = |list: &MessageList| list.selection().iter().map(|r| r.key().clone()).collect::<HashSet<_>>();
        l.click(0, false, false);
        let first = keys(&l);
        assert_eq!(l.select_next_after(&first), Some(1));
        assert_eq!(selected(&l), ["b"]);
        // The user has gone elsewhere in the meantime.
        assert_eq!(l.select_next_after(&first), None);
        assert_eq!(selected(&l), ["b"]);
        // Several messages: below the lowest one.
        l.click(0, false, false);
        l.click(2, true, false);
        assert_eq!(l.select_next_after(&keys(&l)), Some(3));
        assert_eq!(selected(&l), ["d"]);
        // The end of the list.
        assert_eq!(l.select_next_after(&keys(&l)), None);
        assert_eq!(selected(&l), ["d"]);
        // A heading between two messages is skipped.
        l.set_grouping(Grouping { account: true, ..Default::default() });
        let b = l.line_of(l.keys().iter().find(|k| k.provider_message_id == "2").unwrap()).unwrap();
        l.click(b, false, false);
        assert_eq!(l.select_next_after(&keys(&l)), Some(b + 2));
        assert_eq!(selected(&l), ["c"]);
    }

    #[test]
    fn a_large_list_only_builds_visible_rows() {
        let _language = test_language(Language::English);
        let l = list((0..5000).map(|i| row(1, &i.to_string(), "x")).collect());
        assert_eq!(l.row_count(), 5000);
        assert!(l.row_data(4999).is_some() && l.row_data(5000).is_none());
    }
}
