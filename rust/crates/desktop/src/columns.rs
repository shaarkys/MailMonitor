//! Columns of the message list: order, widths, visibility and fitting into a narrow window.

use crate::{message_rows::Sort, strings::tr, ui};
use mailmonitor_core::configuration::ColumnLayout;
use ui::CellKind;

const MAX_WIDTH: f64 = 2000.0;
/// These columns disappear first (in this order) when the subject gets too narrow.
const AUTO_HIDE: [&str; 3] = ["Status", "Account", "Size"];
const SUBJECT_COMFORT: f64 = 200.0;
/// Extra space before a column comes back, so that it does not flicker while the window is resized.
const RESTORE_MARGIN: f64 = 24.0;
const SUBJECT_MIN: f64 = 120.0;
const GLYPH_WIDTH: f64 = 30.0;

struct Definition {
    id: &'static str,
    kind: CellKind,
    title: &'static str,
    width: f64,
    min: f64,
    visible: bool,
}

const fn column(id: &'static str, kind: CellKind, title: &'static str, width: f64, min: f64, visible: bool) -> Definition {
    Definition { id, kind, title, width, min, visible }
}

const DEFINITIONS: [Definition; 13] = [
    column("Account", CellKind::Account, "Column_Account", 140.0, 70.0, true),
    column("Read", CellKind::Read, "Column_Read_Name", GLYPH_WIDTH, GLYPH_WIDTH, true),
    column("Sender", CellKind::Sender, "Column_Sender", 160.0, 90.0, true),
    column("SenderAddress", CellKind::Address, "Column_SenderAddress", 180.0, 16.0, false),
    column("Subject", CellKind::Subject, "Column_Subject", 300.0, SUBJECT_MIN, true),
    column("Folder", CellKind::Folder, "Column_Folder", 130.0, 70.0, false),
    column("Received", CellKind::Received, "Column_Received", 125.0, 110.0, true),
    column("Size", CellKind::Size, "Column_Size", 100.0, 64.0, true),
    column("Attachment", CellKind::Attachment, "Column_Attachment_Name", GLYPH_WIDTH, GLYPH_WIDTH, true),
    column("Flag", CellKind::Flag, "Column_Flag_Name", GLYPH_WIDTH, GLYPH_WIDTH, true),
    column("RuleMatches", CellKind::Rules, "Column_RuleMatches", 110.0, 16.0, false),
    column("Categories", CellKind::Categories, "Column_Categories", 130.0, 70.0, false),
    column("Status", CellKind::Status, "Column_Status", 155.0, 80.0, true),
];

struct State {
    definition: &'static Definition,
    width: f64,
    /// Chosen by the user.
    visible: bool,
    /// Hidden for now because the window is narrow.
    squeezed: bool,
}

impl State {
    fn is_subject(&self) -> bool {
        self.definition.kind == CellKind::Subject
    }
    fn resizable(&self) -> bool {
        self.definition.min != GLYPH_WIDTH
    }
}

pub struct Columns {
    /// In display order.
    items: Vec<State>,
    available: f64,
    folder_forced: bool,
}

impl Default for Columns {
    fn default() -> Self {
        let items =
            DEFINITIONS.iter().map(|d| State { definition: d, width: d.width, visible: d.visible, squeezed: false }).collect();
        Self { items, available: 0.0, folder_forced: false }
    }
}

impl Columns {
    /// Applies the stored layout; unknown columns and impossible widths are ignored.
    pub fn restore(&mut self, layout: &[ColumnLayout]) {
        for item in &mut self.items {
            if let Some(stored) = layout.iter().rev().find(|l| l.id.eq_ignore_ascii_case(item.definition.id)) {
                item.visible = stored.is_visible;
                if (16.0..=MAX_WIDTH).contains(&stored.width) && item.resizable() {
                    item.width = stored.width.max(item.definition.min);
                }
            }
        }
        // Columns that the stored layout does not know stay behind the known ones.
        let index = |item: &State| {
            layout.iter().find(|l| l.id.eq_ignore_ascii_case(item.definition.id)).map_or(i32::MAX, |l| l.display_index)
        };
        if !layout.is_empty() {
            self.items.sort_by_key(index);
        }
        if !self.items.iter().any(|c| c.visible)
            && let Some(subject) = self.items.iter_mut().find(|c| c.is_subject())
        {
            subject.visible = true;
        }
        self.fit();
    }

    pub fn capture(&self) -> Vec<ColumnLayout> {
        self.items
            .iter()
            .enumerate()
            .map(|(index, c)| ColumnLayout {
                id: c.definition.id.to_owned(),
                display_index: index as i32,
                width: if c.is_subject() && self.available > 0.0 { self.subject_width() } else { c.width },
                is_visible: c.visible,
            })
            .collect()
    }

    fn is_shown(&self, column: &State) -> bool {
        (column.visible && !column.squeezed) || (self.folder_forced && column.definition.kind == CellKind::Folder)
    }

    fn others(&self) -> f64 {
        self.items.iter().filter(|c| self.is_shown(c) && !c.is_subject()).map(|c| c.width).sum()
    }

    fn subject_width(&self) -> f64 {
        (self.available - self.others()).max(SUBJECT_MIN)
    }

    fn position(&self, id: &str) -> Option<usize> {
        self.items.iter().position(|c| c.definition.id == id)
    }

    pub fn set_available(&mut self, width: f64) {
        self.available = width;
        self.fit();
    }

    /// Hides or restores the least important columns so that the subject keeps a readable width.
    fn fit(&mut self) {
        if self.available <= 0.0 {
            return;
        }
        for id in AUTO_HIDE {
            if self.available - self.others() >= SUBJECT_COMFORT {
                break;
            }
            if let Some(i) = self.position(id).filter(|i| self.is_shown(&self.items[*i])) {
                self.items[i].squeezed = true;
            }
        }
        for id in AUTO_HIDE.into_iter().rev() {
            let Some(i) = self.position(id).filter(|i| self.items[*i].squeezed) else { continue };
            if self.available - self.others() - self.items[i].width < SUBJECT_COMFORT + RESTORE_MARGIN {
                break;
            }
            self.items[i].squeezed = false;
        }
    }

    /// Shows the folder while the view mixes folders, without changing the user's choice.
    pub fn force_folder(&mut self, show: bool) {
        self.folder_forced = show;
        self.fit();
    }

    fn shown(&self) -> Vec<usize> {
        (0..self.items.len()).filter(|i| self.is_shown(&self.items[*i])).collect()
    }

    pub fn resize(&mut self, shown: usize, width: f64) {
        if let Some(&i) = self.shown().get(shown)
            && self.items[i].resizable()
            && !self.items[i].is_subject()
        {
            self.items[i].width = width.clamp(self.items[i].definition.min, MAX_WIDTH);
        }
    }

    pub fn move_to(&mut self, from: usize, to: i32) {
        let shown = self.shown();
        let Some(&source) = shown.get(from) else { return };
        let target = shown[(to.max(0) as usize).min(shown.len() - 1)];
        let item = self.items.remove(source);
        self.items.insert(target, item);
    }

    /// Entry of the column menu, which lists all columns in their default order.
    pub fn toggle(&mut self, choice: usize) {
        let Some(i) = DEFINITIONS.get(choice).and_then(|d| self.position(d.id)) else { return };
        if self.items[i].visible && self.items.iter().filter(|c| c.visible).count() == 1 {
            return;
        }
        self.items[i].visible = !self.items[i].visible;
        self.items[i].squeezed = false;
        self.fit();
    }

    pub fn id(&self, shown: usize) -> Option<&'static str> {
        self.shown().get(shown).map(|i| self.items[*i].definition.id)
    }

    pub fn choices(&self) -> Vec<ui::ColumnChoice> {
        DEFINITIONS
            .iter()
            .map(|d| ui::ColumnChoice {
                title: tr(d.title).into(),
                visible: self.items.iter().any(|c| c.definition.id == d.id && (c.visible || self.is_shown(c))),
            })
            .collect()
    }

    /// Columns for the view. When even the subject at its smallest does not fit, all columns shrink in proportion.
    pub fn view(&self, sort: &Sort) -> Vec<ui::Column> {
        let shown: Vec<&State> = self.items.iter().filter(|c| self.is_shown(c)).collect();
        let has_subject = shown.iter().any(|c| c.is_subject());
        let width = |c: &State| if c.is_subject() { self.subject_width() } else { c.width };
        let fixed: f64 = shown.iter().filter(|c| !c.resizable()).map(|c| c.width).sum();
        let flexible: f64 = shown.iter().filter(|c| c.resizable()).map(|c| width(c)).sum();
        let scale = if has_subject && self.available > 0.0 && fixed + flexible > self.available {
            ((self.available - fixed) / flexible).clamp(0.1, 1.0)
        } else {
            1.0
        };
        shown
            .into_iter()
            .map(|c| ui::Column {
                kind: c.definition.kind,
                title: tr(c.definition.title).into(),
                width: (width(c) * if c.resizable() { scale } else { 1.0 }) as f32,
                sort: match sort.column.as_deref() {
                    Some(id) if id.eq_ignore_ascii_case(c.definition.id) => 1 - 2 * i32::from(sort.descending),
                    _ => 0,
                },
                resizable: c.resizable(),
            })
            .collect()
    }
}

/// Known column id with its canonical spelling, or none.
pub fn canonical_id(id: &str) -> Option<&'static str> {
    DEFINITIONS.iter().map(|d| d.id).find(|d| d.eq_ignore_ascii_case(id))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn ids(columns: &Columns) -> Vec<&'static str> {
        columns.shown().into_iter().map(|i| columns.items[i].definition.id).collect()
    }

    fn total(columns: &Columns) -> f32 {
        columns.view(&Sort::default()).iter().map(|c| c.width).sum()
    }

    #[test]
    fn a_narrow_window_hides_columns_and_a_wide_one_restores_them() {
        let mut c = Columns::default();
        c.set_available(1300.0);
        assert_eq!(ids(&c), ["Account", "Read", "Sender", "Subject", "Received", "Size", "Attachment", "Flag", "Status"]);
        assert_eq!(total(&c), 1300.0);
        c.set_available(800.0);
        assert!(!ids(&c).contains(&"Status") && ids(&c).contains(&"Size"));
        assert!(c.choices().iter().filter(|x| x.visible).count() == 9, "still chosen by the user");
        assert!(c.capture().iter().any(|l| l.id == "Status" && l.is_visible));
        c.set_available(500.0);
        assert_eq!(ids(&c), ["Read", "Sender", "Subject", "Received", "Attachment", "Flag"]);
        c.set_available(1300.0);
        assert_eq!(ids(&c).len(), 9);
    }

    #[test]
    fn stored_layout_round_trips() {
        let mut c = Columns::default();
        c.set_available(2000.0);
        c.move_to(0, 2);
        c.resize(0, 5.0); // fixed width
        c.resize(1, 220.0);
        c.toggle(5);
        let stored = c.capture();
        let mut restored = Columns::default();
        restored.restore(&stored);
        restored.set_available(2000.0);
        assert_eq!(ids(&restored), ids(&c));
        assert_eq!(restored.capture(), stored);
        assert_eq!(stored[1].width, 220.0);
        assert_eq!(stored[0].width, 30.0);
    }

    #[test]
    fn damaged_layouts_are_repaired() {
        let mut c = Columns::default();
        let hidden = |id: &str, width| ColumnLayout { id: id.into(), display_index: 0, width, is_visible: false };
        c.restore(&DEFINITIONS.iter().map(|d| hidden(d.id, f64::NAN)).chain([hidden("Unknown", 1.0)]).collect::<Vec<_>>());
        assert_eq!(ids(&c), ["Subject"]);
        c.toggle(4);
        assert_eq!(ids(&c), ["Subject"], "one column always stays");
    }

    #[test]
    fn the_folder_column_appears_with_mixed_folders_only() {
        let mut c = Columns::default();
        c.set_available(1500.0);
        c.force_folder(true);
        assert!(ids(&c).contains(&"Folder"));
        assert!(!c.capture().iter().any(|l| l.id == "Folder" && l.is_visible));
        c.force_folder(false);
        assert!(!ids(&c).contains(&"Folder"));
    }

    #[test]
    fn all_columns_together_still_fit() {
        let mut c = Columns::default();
        for hidden in [3, 5, 10, 11] {
            c.toggle(hidden);
        }
        c.set_available(700.0);
        assert!((total(&c) - 700.0).abs() < 0.5);
    }
}
