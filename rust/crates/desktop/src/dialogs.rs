//! Questions, messages, text viewer, file dialogs and the clipboard.

use crate::{
    strings::tr,
    ui::{MessageDialog, TextViewer},
    windows::{ShowOptions, Windows},
};
use slint::ComponentHandle;
use std::{cell::Cell, path::PathBuf, rc::Rc};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum UnsavedChanges {
    Cancel,
    Save,
    Discard,
}

/// Contents of a question; the last button pressed is the answer.
#[derive(Default)]
struct Question<'a> {
    title: &'a str,
    message: &'a str,
    confirm: &'a str,
    discard: &'a str,
    skip: &'a str,
    destructive: bool,
    information: bool,
}

#[derive(Clone)]
pub struct Dialogs(pub Rc<Windows>);

/// Owner of a native dialog.
struct Parent(isize);

impl raw_window_handle::HasWindowHandle for Parent {
    fn window_handle(&self) -> Result<raw_window_handle::WindowHandle<'_>, raw_window_handle::HandleError> {
        let handle = std::num::NonZeroIsize::new(self.0).ok_or(raw_window_handle::HandleError::Unavailable)?;
        let raw = raw_window_handle::RawWindowHandle::Win32(raw_window_handle::Win32WindowHandle::new(handle));
        // SAFETY: the handle belongs to a window of this process; the system dialog checks it and fails when it is stale.
        Ok(unsafe { raw_window_handle::WindowHandle::borrow_raw(raw) })
    }
}

impl raw_window_handle::HasDisplayHandle for Parent {
    fn display_handle(&self) -> Result<raw_window_handle::DisplayHandle<'_>, raw_window_handle::HandleError> {
        Ok(raw_window_handle::DisplayHandle::windows())
    }
}

impl Dialogs {
    async fn ask(&self, question: Question<'_>) -> (UnsavedChanges, bool) {
        let dialog = match MessageDialog::new() {
            Ok(dialog) => dialog,
            Err(error) => {
                tracing::error!(%error, "A dialog could not be created");
                return (UnsavedChanges::Cancel, false);
            }
        };
        dialog.set_heading(question.title.into());
        dialog.set_message(question.message.into());
        dialog.set_confirm_text(question.confirm.into());
        dialog.set_discard_text(question.discard.into());
        dialog.set_skip_text(question.skip.into());
        dialog.set_destructive(question.destructive);
        dialog.set_information(question.information);
        let answer = Rc::new(Cell::new((UnsavedChanges::Cancel, false)));
        let id = self.0.show(&dialog, ShowOptions { modal: true, ..Default::default() });
        for (choice, register) in [(UnsavedChanges::Save, true), (UnsavedChanges::Discard, false)] {
            let (weak, windows, answer) = (dialog.as_weak(), self.0.clone(), answer.clone());
            let action = move || {
                answer.set((choice, weak.upgrade().is_some_and(|d| d.get_skip())));
                windows.close(id);
            };
            if register {
                dialog.on_confirm(action);
            } else {
                dialog.on_discard(action);
            }
        }
        let windows = self.0.clone();
        dialog.on_cancel(move || windows.close(id));
        drop(dialog);
        self.0.closed(id).await;
        answer.get()
    }

    pub async fn confirm(&self, title: &str, message: &str, confirm: &str, destructive: bool) -> bool {
        self.ask(Question { title, message, confirm, destructive, ..Default::default() }).await.0 == UnsavedChanges::Save
    }

    /// Returns the answer and whether the question should not be asked again.
    pub async fn confirm_with_skip(&self, title: &str, message: &str, confirm: &str, skip: &str) -> (bool, bool) {
        let (answer, skip) = self.ask(Question { title, message, confirm, skip, ..Default::default() }).await;
        let confirmed = answer == UnsavedChanges::Save;
        (confirmed, confirmed && skip)
    }

    pub async fn ask_unsaved(&self, title: &str, message: &str) -> UnsavedChanges {
        self.ask(Question { title, message, confirm: tr("Unsaved_Save"), discard: tr("Unsaved_Discard"), ..Default::default() })
            .await
            .0
    }

    pub async fn message(&self, title: &str, message: &str) {
        self.ask(Question { title, message, confirm: tr("Common_Ok"), information: true, ..Default::default() }).await;
    }

    /// Shows a longer text that can be selected and copied.
    pub async fn text(&self, title: &str, text: &str) {
        let Ok(viewer) = TextViewer::new() else { return };
        viewer.set_heading(title.into());
        viewer.set_text(text.into());
        let id = self.0.show(&viewer, ShowOptions { modal: true, ..Default::default() });
        let windows = self.0.clone();
        viewer.on_done(move || windows.close(id));
        drop(viewer);
        self.0.closed(id).await;
    }

    fn file_dialog(&self, title: &str) -> rfd::AsyncFileDialog {
        let dialog = rfd::AsyncFileDialog::new().set_title(title);
        match self.0.owner_handle() {
            Some(owner) => dialog.set_parent(&Parent(owner)),
            None => dialog,
        }
    }

    /// Asks for a file name and writes the content; false when the user cancelled.
    pub async fn save_file(
        &self,
        title: &str,
        name: &str,
        kind: &str,
        extension: &str,
        content: Vec<u8>,
    ) -> std::io::Result<bool> {
        let dialog = self.file_dialog(title).set_file_name(name).add_filter(kind, &[extension]);
        let Some(file) = dialog.save_file().await else { return Ok(false) };
        let path = file.path().to_owned();
        tokio::task::spawn_blocking(move || std::fs::write(path, content)).await.map_err(std::io::Error::other)??;
        Ok(true)
    }

    /// `extensions` without dots; an empty list offers all files.
    pub async fn pick_file(&self, title: &str, kind: &str, extensions: &[&str]) -> Option<PathBuf> {
        let mut dialog = self.file_dialog(title);
        if !extensions.is_empty() {
            dialog = dialog.add_filter(kind, extensions);
        }
        dialog.add_filter("*.*", &["*"]).pick_file().await.map(|f| f.path().to_owned())
    }

    pub async fn pick_folder(&self, title: &str) -> Option<PathBuf> {
        self.file_dialog(title).pick_folder().await.map(|f| f.path().to_owned())
    }

    pub fn copy_text(&self, text: &str) -> Result<(), String> {
        arboard::Clipboard::new().and_then(|mut c| c.set_text(text)).map_err(|e| e.to_string())
    }
}
