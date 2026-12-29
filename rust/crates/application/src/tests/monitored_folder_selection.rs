use crate::{
    sync::{INBOX_SCOPE_ID, monitored_folder_selection as selection},
    testing::*,
};
use mailmonitor_core::{
    accounts::{AccountSettings, MailProtocol},
    messages::{FolderRole as R, MailFolder},
};

fn all_folders() -> AccountSettings {
    with(&imap_account("IMAP"), |a| a.monitor_all_folders = true)
}
fn child(id: &str, parent: &str) -> MailFolder {
    MailFolder { parent_id: Some(parent.to_owned()), ..folder(id, R::None) }
}
fn select(settings: &AccountSettings, folders: &[MailFolder]) -> Vec<String> {
    selection::select(settings, folders).folders.into_iter().map(|f| f.id).collect()
}

#[test]
fn a_second_trash_folder_follows_the_trash_option() {
    let folders = [
        folder("INBOX", R::Inbox),
        folder("Odstraněná pošta", R::Trash),
        MailFolder { name_role: R::Trash, ..folder("Trash", R::None) },
        folder("Projects", R::None),
    ];
    assert_eq!(select(&all_folders(), &folders), ["INBOX", "Projects"]);
    assert_eq!(select(&with(&all_folders(), |a| a.all_folders.include_trash = true), &folders).len(), 4);
}

#[test]
fn subfolders_of_the_trash_and_of_excluded_folders_are_left_out() {
    let settings = with(&all_folders(), |a| a.excluded_folders = ["Lists", "INBOX", "gone"].map(str::to_owned).to_vec());
    let folders = [
        folder("INBOX", R::Inbox),
        child("INBOX/Work", "Work-parent"),
        folder("Trash", R::Trash),
        child("Trash/Old", "Trash"),
        child("Trash/Old/Older", "Trash/Old"),
        folder("Lists", R::None),
        child("Lists/Dev", "Lists"),
        folder("Sent", R::Sent),
        child("Sent/2025", "Sent"),
    ];
    assert_eq!(select(&settings, &folders), ["INBOX", "INBOX/Work", "Sent/2025"]);
}

#[test]
fn a_cycle_of_parents_from_the_server_does_not_hang() {
    assert_eq!(select(&all_folders(), &[child("a", "b"), child("b", "a")]), ["a", "b"]);
}

#[test]
fn excluding_adds_to_the_exclusions_or_removes_from_the_chosen_folders() {
    let once = selection::exclude(&all_folders(), "Lists").unwrap();
    assert_eq!(selection::exclude(&once, "Lists").unwrap().excluded_folders, ["Lists"]);

    let chosen = with(&all_folders(), |a| {
        a.monitor_all_folders = false;
        a.monitored_folders = vec!["INBOX".to_owned(), "Lists".to_owned()];
    });
    let left = selection::exclude(&chosen, "Lists").unwrap();
    assert_eq!(left.monitored_folders, ["INBOX"]);
    assert!(left.excluded_folders.is_empty());

    // The last folder stays: an empty list would mean "the inbox".
    assert!(!selection::can_exclude(&left, Some("INBOX")));
}

#[test]
fn the_inbox_cannot_be_excluded() {
    for id in [None, Some(""), Some(INBOX_SCOPE_ID)] {
        assert!(!selection::can_exclude(&all_folders(), id));
    }
    assert!(!selection::can_exclude(&with(&all_folders(), |a| a.protocol = MailProtocol::Pop3), Some("Lists")));
}
