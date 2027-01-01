//! A separate window with one message: the same safe preview and the same commands as the main window, which owns the
//! availability, the questions and the results of every command.

use crate::{
    app::App,
    display,
    host::{MessageWindowActions, MessageWindowOptions, MessageWindowView},
    message_rows::{MessageRow, NEUTRAL},
    native,
    popup::quiet,
    preview::PreviewController,
    strings::tr,
    ui::{self, Availability, MessageCommand, MessageWindow},
    windows::ShowOptions,
};
use mailmonitor_core::{
    configuration::{DeleteMode, GeneralSettings, WindowPlacement},
    providers::{MessageOperationKind as Kind, OperationState},
};
use slint::{ComponentHandle, LogicalSize, PhysicalPosition, SharedString};
use std::{
    cell::{Cell, RefCell},
    rc::{Rc, Weak},
};

ui::app_windows!(MessageWindow);

const MIN_SIZE: (f64, f64) = (480.0, 320.0);
/// Offset between several message windows.
const CASCADE_OFFSET: i32 = 28;

struct View {
    me: Weak<Self>,
    app: Rc<App>,
    window: slint::Weak<MessageWindow>,
    id: Cell<u64>,
    row: RefCell<MessageRow>,
    preview: Rc<PreviewController>,
    actions: Rc<dyn MessageWindowActions>,
    /// Where the window opened, for a window that is closed while it is maximized or minimized.
    opened: Option<WindowPlacement>,
}

pub fn open(
    app: &Rc<App>,
    row: MessageRow,
    actions: Rc<dyn MessageWindowActions>,
    options: MessageWindowOptions,
) -> Result<Rc<dyn MessageWindowView>, slint::PlatformError> {
    let window = MessageWindow::new()?;
    let placed = place(window.window(), options.placement.as_ref(), options.cascade);
    let preview = PreviewController::new(app, window.as_weak(), actions.allows_pictures());
    let view = Rc::new_cyclic(|me| View {
        me: me.clone(),
        app: app.clone(),
        window: window.as_weak(),
        id: Cell::new(0),
        row: RefCell::new(row),
        preview,
        actions,
        opened: options.placement,
    });
    let me = view.me.clone();
    window.on_run(move |command| me.upgrade().into_iter().for_each(|v| v.run(command)));
    let me = view.me.clone();
    window.on_shortcut(move |key, control, shift, alt| {
        let command = shortcut(&key, control, shift, alt);
        if let (Some(command), Some(view)) = (command, me.upgrade()) {
            view.run(command);
        }
        command.is_some()
    });

    let weak = window.as_weak();
    let quiet = (!options.activate).then(|| quiet::first_show(move || native::handle(weak.upgrade()?.window()), None));
    // Independent: it can be behind the main window and stays open when that goes to the tray.
    let id = app.windows.show(&window, ShowOptions { independent: true, placed, ..Default::default() });
    view.id.set(id);
    if let Some(quiet) = quiet {
        let weak = window.as_weak();
        ui::when_native(move || weak.upgrade(), |w| native::handle(w.window()), move |_, _| drop(quiet));
    }
    // Drops the view with the message when the window closes.
    let keep = view.clone();
    app.windows.on_closed(id, move || keep.closed());
    view.push();
    view.load();
    Ok(view)
}

/// Restores size and place; returns whether the place is known.
fn place(window: &slint::Window, stored: Option<&WindowPlacement>, cascade: usize) -> bool {
    let Some(stored) = stored else { return false };
    if let Some((width, height)) = usable_size(stored) {
        window.set_size(LogicalSize::new(width, height));
    }
    let position = position(stored, cascade).filter(|p| native::is_on_screen(p.x, p.y));
    if let Some(position) = position {
        window.set_position(position);
    }
    if stored.maximized {
        window.set_maximized(true);
    }
    position.is_some()
}

fn usable_size(stored: &WindowPlacement) -> Option<(f32, f32)> {
    let (width, height) = stored.width.zip(stored.height)?;
    let usable = (MIN_SIZE.0..=20000.0).contains(&width) && (MIN_SIZE.1..=20000.0).contains(&height);
    usable.then_some((width as f32, height as f32))
}

fn position(stored: &WindowPlacement, cascade: usize) -> Option<PhysicalPosition> {
    let (x, y) = stored.x.zip(stored.y).filter(|(x, y)| x.abs() <= 100_000.0 && y.abs() <= 100_000.0)?;
    let offset = cascade.min(10) as i32 * CASCADE_OFFSET;
    Some(PhysicalPosition::new(x as i32 + offset, y as i32 + offset))
}

fn shortcut(key: &str, control: bool, shift: bool, alt: bool) -> Option<MessageCommand> {
    use slint::platform::Key;
    let is = |k: Key| key == SharedString::from(k).as_str();
    Some(match (control, shift, alt) {
        (false, false, false) if is(Key::Escape) => MessageCommand::Close,
        (false, false, true) if is(Key::UpArrow) => MessageCommand::Previous,
        (false, false, true) if is(Key::DownArrow) => MessageCommand::Next,
        (false, false, false) if is(Key::Insert) => MessageCommand::ToggleFlag,
        (false, false, false) if is(Key::Delete) => MessageCommand::Delete,
        (false, true, false) if is(Key::Delete) => MessageCommand::DeletePermanently,
        (true, false, false) => match key.to_lowercase().as_str() {
            "q" => MessageCommand::MarkRead,
            "u" => MessageCommand::MarkUnread,
            "h" => MessageCommand::Headers,
            "s" => MessageCommand::SaveEml,
            _ => return None,
        },
        _ => return None,
    })
}

/// The Delete command: marks messages, moves them to Trash or (with Shift) deletes them for good.
fn delete_command(marks: bool, trash: Availability, permanent: bool) -> Availability {
    let tip = if marks { SharedString::from(tr("Tip_MarkForDeletion")) } else { trash.tip };
    Availability {
        enabled: marks || trash.enabled || permanent,
        tip: format!("{tip}\n{}", tr("Tip_ShiftDeletesPermanently")).into(),
    }
}

impl View {
    fn row(&self) -> MessageRow {
        self.row.borrow().clone()
    }

    fn available(&self, kind: Kind, tip: &str) -> Availability {
        let availability = self.actions.availability(kind, self.row().key());
        Availability { enabled: availability.allowed, tip: availability.describe(tr(tip)).into() }
    }

    fn single(&self, raw: bool, tip: &str) -> Availability {
        let reason = self.actions.single_message_reason(self.row().key(), raw);
        Availability { enabled: reason.is_none(), tip: reason.unwrap_or_else(|| tr(tip).to_owned()).into() }
    }

    fn marks(&self) -> bool {
        self.actions.delete_mode() != DeleteMode::Immediate
    }

    /// Shows the message line, the commands and the neighbours.
    fn push(&self) {
        let Some(window) = self.window.upgrade() else { return };
        let row = self.row();
        let local = &row.message.local;
        window.set_subject(row.subject().into());
        window.set_account(row.account.name.clone());
        window.set_account_color(row.account.color.unwrap_or(NEUTRAL));
        window.set_folder(row.folder_name().into());
        window.set_marked(if row.marked() { tr("Row_MarkedForDeletion").into() } else { Default::default() });
        window.set_status(display::operation_status(local.last_operation_kind, local.last_operation_state).into());
        let failed = [OperationState::Failed, OperationState::Rejected, OperationState::Ambiguous];
        window.set_status_failed(local.last_operation_state.is_some_and(|s| failed.contains(&s)));

        let marks = self.marks();
        window.set_read(self.available(Kind::MarkRead, "Tip_MarkRead"));
        window.set_unread(self.available(Kind::MarkUnread, "Tip_MarkUnread"));
        window.set_flag(self.available(Kind::Flag, "Tip_Flag"));
        let permanent = self.actions.availability(Kind::DeletePermanently, row.key()).allowed;
        window.set_remove(delete_command(marks, self.available(Kind::MoveToTrash, "Tip_MoveToTrash"), permanent));
        window.set_delete_marks(marks);
        window.set_delete_text(tr(if marks { "Toolbar_MarkForDeletion" } else { "Toolbar_Trash" }).into());
        window.set_headers(self.single(false, "Tip_ViewHeaders"));
        window.set_eml(self.single(true, "Tip_SaveAsEml"));
        window.set_has_previous(self.actions.adjacent(row.key(), -1).is_some());
        window.set_has_next(self.actions.adjacent(row.key(), 1).is_some());
    }

    fn load(&self) {
        let row = self.row();
        match self.actions.account(row.account_id()) {
            Some(account) => self.preview.show(&row.message, &account),
            None => self.preview.clear(Some(tr("Reason_AccountMissing"))),
        }
    }

    /// Keys reach commands that are not available as well, so each one is checked again.
    fn run(&self, command: MessageCommand) {
        let row = self.row();
        let allowed = |kind| self.actions.availability(kind, row.key()).allowed;
        let step = |offset| {
            if let Some(target) = self.actions.adjacent(row.key(), offset) {
                self.actions.navigate(self.id.get(), target);
            }
        };
        match command {
            MessageCommand::Previous => step(-1),
            MessageCommand::Next => step(1),
            MessageCommand::MarkRead if allowed(Kind::MarkRead) => self.actions.execute(Kind::MarkRead, row),
            MessageCommand::MarkUnread if allowed(Kind::MarkUnread) => self.actions.execute(Kind::MarkUnread, row),
            MessageCommand::ToggleFlag if allowed(Kind::Flag) => {
                let kind = if row.message.summary.is_flagged == Some(true) { Kind::Unflag } else { Kind::Flag };
                self.actions.execute(kind, row);
            }
            MessageCommand::Delete if self.marks() || allowed(Kind::MoveToTrash) || allowed(Kind::DeletePermanently) => {
                self.actions.delete(row, false);
            }
            // Where it is not allowed, the main window says why.
            MessageCommand::DeletePermanently => self.actions.delete(row, true),
            MessageCommand::CreateRule => self.actions.create_rule(row),
            MessageCommand::Headers if self.actions.single_message_reason(row.key(), false).is_none() => {
                self.actions.show_headers(row)
            }
            MessageCommand::SaveEml if self.actions.single_message_reason(row.key(), true).is_none() => {
                self.actions.save_as_eml(row)
            }
            MessageCommand::Close => {
                // Later: the window is freed at once, and this is one of its own events.
                let (app, id) = (self.app.clone(), self.id.get());
                ui::later(move || app.windows.close(id));
            }
            _ => {}
        }
    }

    /// The place for the next message window.
    fn placement(&self) -> Option<WindowPlacement> {
        let component = self.window.upgrade()?;
        let window = component.window();
        let (size, scale, position) = (window.size(), f64::from(window.scale_factor()), window.position());
        if window.is_minimized() || size.width == 0 || size.height == 0 {
            return self.opened.clone();
        }
        if window.is_maximized() {
            return Some(WindowPlacement { maximized: true, ..self.opened.clone().unwrap_or_default() });
        }
        Some(WindowPlacement {
            x: Some(f64::from(position.x)),
            y: Some(f64::from(position.y)),
            width: Some(f64::from(size.width) / scale),
            height: Some(f64::from(size.height) / scale),
            maximized: false,
        })
    }

    fn closed(&self) {
        let placement = self.placement();
        self.preview.clear(None);
        self.actions.closed(self.id.get(), placement);
    }
}

impl MessageWindowView for View {
    fn id(&self) -> u64 {
        self.id.get()
    }
    fn show(&self, row: MessageRow) {
        *self.row.borrow_mut() = row;
        self.push();
        self.load();
    }
    fn update(&self, row: MessageRow) {
        if row.key() == self.row().key() {
            self.preview.apply_rule_info(Some(&row.message.local));
            *self.row.borrow_mut() = row;
        }
        self.push();
    }
    fn refresh(&self) {
        self.push();
    }
    fn activate(&self) {
        let Some(component) = self.window.upgrade() else { return };
        if component.window().is_minimized() {
            component.window().set_minimized(false);
        }
        if let Some(handle) = native::handle(component.window()) {
            native::activate(handle);
        }
    }
    fn apply_settings(&self, general: &GeneralSettings) {
        self.preview.apply_settings(general);
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::strings::{Language, test_language};
    use slint::platform::Key;

    #[test]
    fn keys_run_the_commands_of_the_window() {
        let key = |k: Key| SharedString::from(k).to_string();
        for (text, control, shift, alt, expected) in [
            (key(Key::Escape), false, false, false, Some(MessageCommand::Close)),
            (key(Key::UpArrow), false, false, true, Some(MessageCommand::Previous)),
            (key(Key::DownArrow), false, false, true, Some(MessageCommand::Next)),
            (key(Key::DownArrow), false, false, false, None),
            (key(Key::Delete), false, false, false, Some(MessageCommand::Delete)),
            (key(Key::Delete), false, true, false, Some(MessageCommand::DeletePermanently)),
            (key(Key::Delete), true, false, false, None),
            (key(Key::Insert), false, false, false, Some(MessageCommand::ToggleFlag)),
            (key(Key::Insert), true, false, false, None), // copies text
            ("q".into(), true, false, false, Some(MessageCommand::MarkRead)),
            ("U".into(), true, false, false, Some(MessageCommand::MarkUnread)),
            ("s".into(), true, false, false, Some(MessageCommand::SaveEml)),
            ("h".into(), true, false, false, Some(MessageCommand::Headers)),
            ("c".into(), true, false, false, None),
            ("q".into(), true, false, true, None), // AltGr
        ] {
            assert_eq!(shortcut(&text, control, shift, alt), expected, "{text:?} {control} {shift} {alt}");
        }
    }

    #[test]
    fn delete_is_available_when_any_of_its_meanings_is() {
        let _guard = test_language(Language::English);
        let trash = |enabled| Availability { enabled, tip: "Trash tip".into() };
        assert!(!delete_command(false, trash(false), false).enabled);
        assert!(delete_command(false, trash(false), true).enabled);
        assert!(delete_command(true, trash(false), false).tip.starts_with(tr("Tip_MarkForDeletion")));
        let normal = delete_command(false, trash(true), false);
        assert_eq!(normal.tip, format!("Trash tip\n{}", tr("Tip_ShiftDeletesPermanently")));
    }

    #[test]
    fn stored_places_are_checked_and_cascaded() {
        let stored = |x, y, width, height| WindowPlacement {
            x: Some(x),
            y: Some(y),
            width: Some(width),
            height: Some(height),
            maximized: false,
        };
        assert_eq!(usable_size(&stored(0.0, 0.0, 900.0, 680.0)), Some((900.0, 680.0)));
        assert_eq!(usable_size(&stored(0.0, 0.0, 100.0, 680.0)), None);
        assert_eq!(usable_size(&stored(0.0, 0.0, f64::NAN, 680.0)), None);
        assert_eq!(position(&stored(10.0, 20.0, 1.0, 1.0), 2), Some(PhysicalPosition::new(66, 76)));
        assert_eq!(position(&stored(10.0, 20.0, 1.0, 1.0), 99), Some(PhysicalPosition::new(290, 300)));
        assert_eq!(position(&stored(1e9, 20.0, 1.0, 1.0), 0), None);
        assert_eq!(position(&stored(f64::NAN, 20.0, 1.0, 1.0), 0), None);
        assert_eq!(position(&WindowPlacement::default(), 0), None);
    }
}
