//! Open windows of the application: one instance per kind, ownership, modality and closing.
//!
//! The registry owns the strong handle of every window. View code keeps only weak handles, so a closed window is freed at once.

use crate::{
    native,
    ui::{self, AppWindowExt},
};
use mailmonitor_core::configuration::GeneralSettings;
use slint::{CloseRequestResponse, PhysicalPosition};
use std::{
    cell::{Cell, RefCell},
    rc::Rc,
};

/// Windows that exist at most once.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum WindowKind {
    Main,
    Settings,
    Accounts,
    AccountWizard,
    OAuthRegistrations,
    Rules,
    Agents,
    PopManRulePaste,
    Import,
    Diagnostics,
    About,
    Popup,
}

type Action = Box<dyn FnOnce()>;
/// Asked before a window closes; false keeps it open (the callee may close it later itself).
pub type CloseGuard = Rc<dyn Fn() -> bool>;

trait AnyWindow {
    fn window(&self) -> &slint::Window;
    fn show(&self);
    fn apply(&self, general: &GeneralSettings);
}

struct Shown<T>(T);

impl<T: AppWindowExt> AnyWindow for Shown<T> {
    fn window(&self) -> &slint::Window {
        self.0.window()
    }
    fn show(&self) {
        if let Err(error) = self.0.show() {
            tracing::error!(%error, "A window could not be shown again");
        }
    }
    fn apply(&self, general: &GeneralSettings) {
        self.0.apply_theme(general);
    }
}

struct Entry {
    id: u64,
    kind: Option<WindowKind>,
    window: Rc<dyn AnyWindow>,
    /// The window that this one blocks while it is open.
    blocks: Option<u64>,
    closed: Vec<Action>,
    guard: Option<CloseGuard>,
    owned: bool,
    /// Hidden together with the main window, with the place it comes back to.
    hidden_at: Option<PhysicalPosition>,
}

/// How a window is shown.
#[derive(Default)]
pub struct ShowOptions {
    pub kind: Option<WindowKind>,
    /// Blocks its owner until it is closed.
    pub modal: bool,
    /// Has no owner, so it can be behind the main window.
    pub independent: bool,
    /// Keeps the position set by the caller instead of centring on the owner.
    pub placed: bool,
    pub guard: Option<CloseGuard>,
}

#[derive(Clone, Copy)]
pub struct MainState {
    pub minimized: bool,
    pub handle: Option<isize>,
}

#[derive(Default)]
pub struct Windows {
    entries: RefCell<Vec<Entry>>,
    next: Cell<u64>,
    general: RefCell<GeneralSettings>,
}

impl Windows {
    pub fn general(&self) -> GeneralSettings {
        self.general.borrow().clone()
    }

    /// Applies theme and density to all open windows.
    pub fn apply(&self, general: &GeneralSettings) {
        *self.general.borrow_mut() = general.clone();
        let windows: Vec<_> = self.entries.borrow().iter().map(|e| e.window.clone()).collect();
        for window in windows {
            window.apply(general);
        }
    }

    /// Brings the window of this kind to the front; false when none is open.
    pub fn activate(&self, kind: WindowKind) -> bool {
        let window = self.entries.borrow().iter().find(|e| e.kind == Some(kind)).map(|e| e.window.clone());
        let Some(window) = window else { return false };
        if window.window().is_minimized() {
            window.window().set_minimized(false);
        }
        if let Some(handle) = native::handle(window.window()) {
            native::activate(handle);
        }
        true
    }

    /// The window that new dialogs belong to: the active one, otherwise the most recently opened one.
    fn owner(&self) -> Option<(u64, isize, Rc<dyn AnyWindow>)> {
        let entries = self.entries.borrow();
        let candidates: Vec<_> = entries
            .iter()
            .rev()
            .filter(|e| e.kind != Some(WindowKind::Popup) && e.window.window().is_visible())
            .filter_map(|e| Some((e.id, native::handle(e.window.window())?, e.window.clone())))
            .collect();
        candidates.iter().find(|(_, handle, _)| native::is_foreground(*handle)).or(candidates.first()).cloned()
    }

    /// Native handle of the window that a system dialog (file picker, sign-in) belongs to.
    pub fn owner_handle(&self) -> Option<isize> {
        self.owner().map(|(_, handle, _)| handle)
    }

    /// Prepares, shows and registers a window. Returns its id for `close`.
    pub fn show<T: AppWindowExt + 'static>(self: &Rc<Self>, component: &T, options: ShowOptions) -> u64 {
        let id = self.next.get() + 1;
        self.next.set(id);
        component.prepare(&self.general.borrow());
        let owner = if options.independent { None } else { self.owner() };
        let registry = Rc::downgrade(self);
        component.window().on_close_requested(move || {
            if let Some(registry) = registry.upgrade() {
                registry.request_close(id);
            }
            CloseRequestResponse::KeepWindowShown
        });
        if let Some((_, _, owner)) = owner.as_ref().filter(|_| !options.placed) {
            center(component.window(), owner.window());
        }
        let blocks = owner.as_ref().filter(|_| options.modal).map(|(id, handle, _)| {
            native::set_enabled(*handle, false);
            *id
        });
        self.entries.borrow_mut().push(Entry {
            id,
            kind: options.kind,
            window: Rc::new(Shown(component.clone_strong())),
            blocks,
            closed: vec![],
            guard: options.guard,
            owned: !options.independent,
            hidden_at: None,
        });
        if let Err(error) = component.show() {
            tracing::error!(%error, "A window could not be shown");
            self.close(id);
            return id;
        }
        if let Some((_, owner, owner_window)) = owner {
            let placed = options.placed;
            let weak = component.as_weak();
            ui::when_native(
                move || weak.upgrade(),
                |w| native::handle(w.window()),
                move |window, handle| {
                    native::set_owner(handle, Some(owner));
                    if !placed {
                        center(window.window(), owner_window.window());
                    }
                },
            );
        }
        id
    }

    /// Runs an action after the window has been closed.
    pub fn on_closed(&self, id: u64, action: impl FnOnce() + 'static) {
        let mut entries = self.entries.borrow_mut();
        match entries.iter_mut().find(|e| e.id == id) {
            Some(entry) => entry.closed.push(Box::new(action)),
            None => {
                drop(entries);
                action();
            }
        }
    }

    /// Completes when the window has been closed.
    pub async fn closed(&self, id: u64) {
        let (sender, receiver) = tokio::sync::oneshot::channel::<()>();
        self.on_closed(id, move || drop(sender));
        let _ = receiver.await;
    }

    /// Closes the window unless its guard objects (unsaved changes).
    pub fn request_close(&self, id: u64) {
        let guard = self.entries.borrow().iter().find(|e| e.id == id).and_then(|e| e.guard.clone());
        if guard.is_none_or(|g| g()) {
            self.close(id);
        }
    }

    pub fn close(&self, id: u64) {
        let position = self.entries.borrow().iter().position(|e| e.id == id);
        let Some(position) = position else { return };
        let entry = self.entries.borrow_mut().remove(position);
        if let Some(owner) = entry.blocks {
            let handle = self.entries.borrow().iter().find(|e| e.id == owner).and_then(|e| native::handle(e.window.window()));
            if let Some(handle) = handle {
                // The owner is enabled first, otherwise Windows activates another program.
                native::set_enabled(handle, true);
                native::activate(handle);
            }
        }
        let _ = entry.window.window().hide();
        for action in entry.closed {
            action();
        }
    }

    pub fn close_kind(&self, kind: WindowKind) {
        let id = self.entries.borrow().iter().find(|e| e.kind == Some(kind)).map(|e| e.id);
        if let Some(id) = id {
            self.close(id);
        }
    }

    /// Hides the windows that belong to the main window before it goes to the tray. False (and the dialog comes to the front)
    /// while a dialog waits for an answer.
    pub fn hide_owned(&self) -> bool {
        let dialog = self.entries.borrow().iter().rev().find(|e| e.blocks.is_some()).map(|e| e.window.clone());
        if let Some(dialog) = dialog {
            if let Some(handle) = native::handle(dialog.window()) {
                native::activate(handle);
            }
            return false;
        }
        let mut hidden = vec![];
        for entry in self.entries.borrow_mut().iter_mut().filter(|e| e.owned && e.hidden_at.is_none()) {
            entry.hidden_at = Some(entry.window.window().position());
            hidden.push(entry.window.clone());
        }
        for window in hidden {
            let _ = window.window().hide();
        }
        true
    }

    /// Shows the windows again that `hide_owned` has hidden.
    pub fn show_hidden(self: &Rc<Self>) {
        let main = self
            .entries
            .borrow()
            .iter()
            .find(|e| e.kind == Some(WindowKind::Main))
            .and_then(|e| native::handle(e.window.window()));
        let hidden: Vec<_> =
            self.entries.borrow_mut().iter_mut().filter_map(|e| Some((e.window.clone(), e.hidden_at.take()?))).collect();
        for (window, position) in hidden {
            window.window().set_position(position);
            window.show();
            let window = Rc::downgrade(&window);
            ui::when_native(
                move || window.upgrade(),
                |w| native::handle(w.window()),
                move |_, handle| native::set_owner(handle, main),
            );
        }
    }

    /// State of the main window; none while it is in the tray.
    pub fn main_state(&self) -> Option<MainState> {
        let entries = self.entries.borrow();
        let window = entries.iter().find(|e| e.kind == Some(WindowKind::Main))?.window.window();
        Some(MainState { minimized: window.is_minimized(), handle: native::handle(window) })
    }

    /// Whether a window other than message windows is open above the main window.
    pub fn has_owned(&self) -> bool {
        self.entries.borrow().iter().any(|e| e.owned && e.hidden_at.is_none())
    }

    pub fn close_all(&self) {
        loop {
            // Not `while let`: it would hold the borrow while the window closes.
            let last = self.entries.borrow().last().map(|e| e.id);
            let Some(id) = last else { break };
            self.close(id);
        }
    }
}

fn center(window: &slint::Window, owner: &slint::Window) {
    let (position, outer, inner) = (owner.position(), owner.size(), window.size());
    if inner.width == 0 || inner.height == 0 {
        return;
    }
    let middle = |start: i32, outer: u32, inner: u32| start + (outer as i32 - inner as i32) / 2;
    window.set_position(PhysicalPosition::new(
        middle(position.x, outer.width, inner.width),
        middle(position.y, outer.height, inner.height).max(position.y),
    ));
}
