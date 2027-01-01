//! Operations that change messages on the server. Each group of messages of one folder has two phases: first everything that
//! changes nothing (folders, UIDVALIDITY, which UIDs exist), then the commands that change something, each sent once.
use super::client::{Answer, Command, uid_sets};
use super::roles::{Folder, is_usable_name};
use super::{FOLDER_CHANGED, ImapMessageId, ImapProvider, Session, State};
use crate::errors::{Refusal, WireError, WireResult};
use crate::tracker::{CAPABILITY_MISSING, INVALID_KEY, MOVED_TO_TRASH, OperationTracker};
use mailmonitor_core::CancellationToken;
use mailmonitor_core::messages::{FolderRole, MessageKey};
use mailmonitor_core::providers::{
    MailProvider, MessageOperationKind as Kind, ProviderErrorCategory as Category, ProviderResult,
};
use tracing::warn;

const CONNECTION_LOST: &str = "The connection was lost after the command was sent; the result is unknown.";
const CANCELLED: &str = "The operation was cancelled after it was sent.";
const MOVED_ONLY: &str = "The message was moved to the Trash but could not be deleted permanently.";
const COPIED_ONLY: &str = "The message was copied to the target folder but could not be removed from its original folder.";

/// Messages of one folder with one UIDVALIDITY.
struct Group {
    folder: String,
    validity: u32,
    members: Vec<(u32, MessageKey)>,
}

impl Group {
    fn keys(&self) -> Vec<MessageKey> {
        self.members.iter().map(|(_, k)| k.clone()).collect()
    }
    fn keys_for(&self, wanted: impl Fn(u32) -> bool) -> Vec<MessageKey> {
        self.members.iter().filter(|(uid, _)| wanted(*uid)).map(|(_, k)| k.clone()).collect()
    }
    fn keys_of(&self, uids: &[u32]) -> Vec<MessageKey> {
        self.keys_for(|uid| uids.contains(&uid))
    }
}

fn groups(operation: &mut OperationTracker) -> Vec<Group> {
    let mut groups: Vec<Group> = vec![];
    let mut invalid = vec![];
    for key in operation.pending() {
        match ImapMessageId::parse(&key.provider_message_id).filter(|id| is_usable_name(&id.folder)) {
            None => invalid.push(key),
            Some(id) => match groups.iter_mut().find(|g| g.folder == id.folder && g.validity == id.validity) {
                Some(group) => group.members.push((id.uid, key)),
                None => groups.push(Group { folder: id.folder, validity: id.validity, members: vec![(id.uid, key)] }),
            },
        }
    }
    operation.fail(&invalid, INVALID_KEY, "The message identifier is not valid for this account.");
    groups
}

/// The UIDs a `COPYUID` answer names.
enum Copied {
    Unknown,
    Unreadable,
    Only(Vec<u32>),
}

fn copied(answer: &Answer, uids: &[u32]) -> Copied {
    let codes: Vec<_> = answer.lines.iter().filter_map(super::parse::copied_uids).collect();
    if codes.is_empty() {
        return Copied::Unknown;
    }
    match codes.into_iter().collect::<Result<Vec<_>, ()>>() {
        Err(()) => Copied::Unreadable,
        Ok(sets) => {
            let named = |uid: &u32| sets.iter().flat_map(|s| &s.source).any(|r| r.contains(uid));
            Copied::Only(uids.iter().copied().filter(named).collect())
        }
    }
}

/// The new UIDs of moved messages with their old ones, and the UIDVALIDITY of the folder they are in now. `None` unless
/// the answer names only messages of `uids` and each of them once: a UID that is not certain must never be deleted.
fn moved_uids(answer: &Answer, uids: &[u32]) -> Option<(u32, Vec<(u32, u32)>)> {
    let codes = answer.lines.iter().filter_map(super::parse::copied_uids).collect::<Result<Vec<_>, ()>>().ok()?;
    let [copied] = codes.as_slice() else { return None };
    let numbers = |set: &[std::ops::RangeInclusive<u32>]| -> Option<Vec<u32>> {
        // One more than allowed is enough to refuse a set that names too many.
        let all: Vec<u32> = set.iter().cloned().flatten().take(uids.len() + 1).collect();
        let distinct: std::collections::HashSet<&u32> = all.iter().collect();
        (all.len() <= uids.len() && distinct.len() == all.len()).then_some(all)
    };
    let (source, target) = (numbers(&copied.source)?, numbers(&copied.target)?);
    source.iter().all(|uid| uids.contains(uid)).then(|| (copied.validity, target.into_iter().zip(source).collect()))
}

impl ImapProvider {
    /// Decides every pending message. The only error is a cancellation.
    pub(super) async fn run_operation(
        &self,
        state: &mut State,
        operation: &mut OperationTracker,
        cancel: &CancellationToken,
    ) -> ProviderResult<()> {
        let mut session = match self.take_live_session(state, cancel).await.map_err(WireError::into_provider_error) {
            Ok(session) => session,
            Err(error) if error.is_cancelled() => return Err(error),
            Err(error) => {
                operation.fail_pending(error.category, &error.message);
                return Ok(());
            }
        };
        // Only now it is certain what the server can do.
        if !self.capabilities().has(operation.request.kind.required_capability()) {
            operation.reject_pending(CAPABILITY_MISSING, "The server does not support this operation.");
            state.session = Some(session);
            return Ok(());
        }
        for group in groups(operation) {
            if !session.client.is_usable() {
                session = match self.take_session(state, cancel).await.map_err(WireError::into_provider_error) {
                    Ok(session) => session,
                    Err(error) if error.is_cancelled() => return Err(error),
                    Err(error) => {
                        operation.fail_as(&group.keys(), error.category, &error.message);
                        continue;
                    }
                };
            }
            self.run_group(&mut session, operation, &group, cancel).await?;
        }
        if session.client.is_usable() {
            state.session = Some(session);
        }
        Ok(())
    }

    async fn run_group(
        &self,
        session: &mut Session,
        operation: &mut OperationTracker,
        group: &Group,
        cancel: &CancellationToken,
    ) -> WireResult<()> {
        let (target, uids) = match prepare(session, operation, group, cancel).await {
            Ok(Some(prepared)) => prepared,
            Ok(None) => return Ok(()),
            Err(WireError::Cancelled) => return Err(WireError::Cancelled),
            Err(error) => {
                let error = error.into_provider_error();
                operation.fail_as(&group.keys(), error.category, &error.message);
                return Ok(());
            }
        };
        let kind = operation.request.kind;
        if let (Kind::DeletePermanently, Some(trash)) = (kind, &target) {
            self.delete_through_trash(session, operation, group, &uids, trash, cancel).await?;
            return if cancel.is_cancelled() { Err(WireError::Cancelled) } else { Ok(()) };
        }
        for (set, uids) in uid_sets(&uids) {
            // After a lost connection or a rejected extension the rest was never sent, and is reported so.
            if !session.client.is_usable() {
                break;
            }
            let go_on = match (kind, &target) {
                (Kind::MarkRead, _) => {
                    self.store(session, operation, group, (&set, &uids), "+FLAGS.SILENT (\\Seen)", cancel).await?
                }
                (Kind::MarkUnread, _) => {
                    self.store(session, operation, group, (&set, &uids), "-FLAGS.SILENT (\\Seen)", cancel).await?
                }
                (Kind::Flag, _) => {
                    self.store(session, operation, group, (&set, &uids), "+FLAGS.SILENT (\\Flagged)", cancel).await?
                }
                (Kind::Unflag, _) => {
                    self.store(session, operation, group, (&set, &uids), "-FLAGS.SILENT (\\Flagged)", cancel).await?
                }
                (Kind::DeletePermanently, _) => self.delete(session, operation, group, (&set, &uids), cancel).await?,
                (_, Some(target)) => self.relocate(session, operation, group, (&set, &uids), target, cancel).await?,
                (_, None) => false,
            };
            if !go_on {
                break;
            }
        }
        if cancel.is_cancelled() { Err(WireError::Cancelled) } else { Ok(()) }
    }

    async fn store(
        &self,
        session: &mut Session,
        operation: &mut OperationTracker,
        group: &Group,
        (set, uids): (&str, &[u32]),
        change: &str,
        cancel: &CancellationToken,
    ) -> WireResult<bool> {
        match session.client.run(Command::new(&format!("UID STORE {set} {change}")), cancel).await {
            Ok(_) => operation.confirm(&group.keys_of(uids)),
            Err(error) => failed(operation, group, uids, error, None)?,
        }
        Ok(true)
    }

    async fn relocate(
        &self,
        session: &mut Session,
        operation: &mut OperationTracker,
        group: &Group,
        (set, uids): (&str, &[u32]),
        target: &Folder,
        cancel: &CancellationToken,
    ) -> WireResult<bool> {
        if session.can_move {
            let command = Command::new(&format!("UID MOVE {set} ")).string(&target.wire);
            match session.client.run(command, cancel).await {
                Ok(answer) => match copied(&answer, uids) {
                    // Without UIDPLUS there is no list; the answer OK covers every existing message.
                    Copied::Unknown => operation.confirm(&group.keys_of(uids)),
                    Copied::Unreadable => operation.ambiguous(
                        &group.keys_of(uids),
                        "The server's list of moved messages could not be read; the result is unknown.",
                    ),
                    Copied::Only(moved) => {
                        operation.confirm(&group.keys_of(&moved));
                        operation.fail_as(&group.keys_of(uids), Category::NotFound, "The server did not move the message.");
                    }
                },
                Err(error) => {
                    let unknown_command = matches!(error, WireError::Refused(Refusal { bad: true, .. }));
                    failed(operation, group, uids, error, None)?;
                    if unknown_command {
                        // Announced but not understood: not used again in this session, and nothing else is tried now.
                        session.can_move = false;
                        self.extension_rejected(session, "MOVE");
                        return Ok(false);
                    }
                }
            }
            return Ok(true);
        }
        if !session.uid_plus {
            operation.reject(
                &group.keys_of(uids),
                CAPABILITY_MISSING,
                "The server supports neither MOVE nor UIDPLUS; messages are not moved.",
            );
            return Ok(true);
        }

        let command = Command::new(&format!("UID COPY {set} ")).string(&target.wire);
        let copied_uids = match session.client.run(command, cancel).await {
            Ok(answer) => match copied(&answer, uids) {
                Copied::Only(uids) => uids,
                Copied::Unknown | Copied::Unreadable => vec![],
            },
            Err(error) => {
                failed(operation, group, uids, error, Some("The copy to the target folder failed."))?;
                return Ok(true);
            }
        };
        operation.fail(
            &group.keys_for(|uid| uids.contains(&uid) && !copied_uids.contains(&uid)),
            "NotCopied",
            "The server did not confirm the copy; the message was left in place.",
        );
        for (set, uids) in uid_sets(&copied_uids) {
            self.remove(session, operation, group, (&set, &uids), Some(COPIED_ONLY), cancel).await?;
            if !session.client.is_usable() {
                // Copied, but the removal was never sent.
                operation.fail_as(&group.keys_of(&copied_uids), Category::Network, COPIED_ONLY);
                break;
            }
        }
        Ok(session.uid_plus)
    }

    async fn delete(
        &self,
        session: &mut Session,
        operation: &mut OperationTracker,
        group: &Group,
        (set, uids): (&str, &[u32]),
        cancel: &CancellationToken,
    ) -> WireResult<bool> {
        if !session.uid_plus {
            operation.reject(&group.keys_of(uids), CAPABILITY_MISSING, "Permanent deletion is not available on this server.");
            return Ok(true);
        }
        self.remove(session, operation, group, (set, uids), None, cancel).await?;
        Ok(session.uid_plus)
    }

    /// Gmail: what an expunge does outside the Trash is a setting of the user there and may only archive. The messages are
    /// therefore moved to the Trash first and deleted there, by the UIDs the server gave exactly these messages.
    async fn delete_through_trash(
        &self,
        session: &mut Session,
        operation: &mut OperationTracker,
        group: &Group,
        uids: &[u32],
        trash: &Folder,
        cancel: &CancellationToken,
    ) -> WireResult<()> {
        if !session.uid_plus || !session.can_move {
            operation.reject(&group.keys_of(uids), CAPABILITY_MISSING, "Permanent deletion is not available on this server.");
            return Ok(());
        }
        let mut in_trash: Vec<Group> = vec![];
        for (set, uids) in uid_sets(uids) {
            if !session.client.is_usable() {
                break;
            }
            let command = Command::new(&format!("UID MOVE {set} ")).string(&trash.wire);
            match session.client.run(command, cancel).await {
                Ok(answer) => {
                    if let Some((validity, moved)) = moved_uids(&answer, &uids) {
                        let key = |old: u32| group.keys_of(&[old]).into_iter().next();
                        let members: Vec<_> = moved.iter().filter_map(|(new, old)| Some((*new, key(*old)?))).collect();
                        let missing = |uid| uids.contains(&uid) && !moved.iter().any(|(_, old)| *old == uid);
                        operation.fail_as(
                            &group.keys_for(missing),
                            Category::NotFound,
                            "The server did not move the message to the Trash; it was not deleted.",
                        );
                        in_trash.push(Group { folder: trash.id.clone(), validity, members });
                    } else {
                        operation.fail(&group.keys_of(&uids), MOVED_TO_TRASH, MOVED_ONLY);
                    }
                }
                Err(error) => {
                    let unknown_command = matches!(error, WireError::Refused(Refusal { bad: true, .. }));
                    failed(operation, group, &uids, error, None)?;
                    if unknown_command {
                        session.can_move = false;
                        self.extension_rejected(session, "MOVE");
                        break;
                    }
                }
            }
        }
        for moved in in_trash {
            let opened = if session.client.is_usable() {
                match session.client.select(trash, true, None, cancel).await {
                    Ok((selected, _)) => selected.validity == moved.validity && !selected.read_only,
                    Err(WireError::Cancelled) => return Err(WireError::Cancelled),
                    Err(_) => false,
                }
            } else {
                false
            };
            if !opened {
                operation.fail(&moved.keys(), MOVED_TO_TRASH, MOVED_ONLY);
                continue;
            }
            let mut uids: Vec<u32> = moved.members.iter().map(|(uid, _)| *uid).collect();
            uids.sort_unstable();
            for (set, uids) in uid_sets(&uids) {
                if !session.client.is_usable() {
                    break;
                }
                self.remove(session, operation, &moved, (&set, &uids), Some(MOVED_ONLY), cancel).await?;
            }
            // Moved, but the deletion was never sent.
            operation.fail(&moved.keys(), MOVED_TO_TRASH, MOVED_ONLY);
        }
        Ok(())
    }

    /// `\Deleted` and `UID EXPUNGE` for exactly `uids`. When the server refuses one of them the mark is taken back.
    async fn remove(
        &self,
        session: &mut Session,
        operation: &mut OperationTracker,
        group: &Group,
        (set, uids): (&str, &[u32]),
        partial: Option<&str>,
        cancel: &CancellationToken,
    ) -> WireResult<()> {
        if !session.uid_plus {
            operation.fail(
                &group.keys_of(uids),
                if partial == Some(MOVED_ONLY) { MOVED_TO_TRASH } else { CAPABILITY_MISSING },
                partial.unwrap_or("The server does not support UID EXPUNGE."),
            );
            return Ok(());
        }
        let client = &mut session.client;
        let mut expunge_unknown = false;
        let mut result = client.run(Command::new(&format!("UID STORE {set} +FLAGS.SILENT (\\Deleted)")), cancel).await;
        if result.is_ok() {
            result = client.run(Command::new(&format!("UID EXPUNGE {set}")), cancel).await;
            expunge_unknown = matches!(result, Err(WireError::Refused(Refusal { bad: true, .. })));
        }
        let error = match result {
            Ok(_) => {
                operation.confirm(&group.keys_of(uids));
                return Ok(());
            }
            Err(error) => error,
        };
        if matches!(error, WireError::Refused(_)) {
            match client.run(Command::new(&format!("UID STORE {set} -FLAGS.SILENT (\\Deleted)")), cancel).await {
                Ok(_) => {}
                Err(WireError::Cancelled) => {
                    operation.ambiguous(&group.keys_of(uids), CANCELLED);
                    return Err(WireError::Cancelled);
                }
                Err(_) => warn!(account = %self.id(), "IMAP: could not remove the Deleted flag after a failed operation"),
            }
        }
        failed(operation, group, uids, error, partial)?;
        if expunge_unknown {
            session.uid_plus = false;
            self.extension_rejected(session, "UID EXPUNGE");
        }
        Ok(())
    }

    fn extension_rejected(&self, session: &Session, extension: &str) {
        self.update_capabilities(session);
        warn!(account = %self.id(), extension, "IMAP: the server rejected an extension it announced; it is no longer used in this session");
    }
}

/// Records why a command failed. After a lost connection the server may or may not have done it; it is never repeated.
fn failed(
    operation: &mut OperationTracker,
    group: &Group,
    uids: &[u32],
    error: WireError,
    partial: Option<&str>,
) -> WireResult<()> {
    let keys = group.keys_of(uids);
    if matches!(error, WireError::Cancelled) {
        operation.ambiguous(&keys, CANCELLED);
        return Err(error);
    }
    if error.is_connection_loss() {
        operation.ambiguous(&keys, CONNECTION_LOST);
        return Ok(());
    }
    let error = error.into_provider_error();
    let detail = partial.map_or_else(|| error.message.clone(), |p| format!("{p} {}", error.message));
    match partial {
        // Where the message is now matters more than why the server refused the rest.
        Some(MOVED_ONLY) => operation.fail(&keys, MOVED_TO_TRASH, &detail),
        _ => operation.fail_as(&keys, error.category, &detail),
    }
    Ok(())
}

/// Phase 1: the target folder and the UIDs that still exist, with the folder open for writing. `None`: already decided.
async fn prepare(
    session: &mut Session,
    operation: &mut OperationTracker,
    group: &Group,
    cancel: &CancellationToken,
) -> WireResult<Option<(Option<Folder>, Vec<u32>)>> {
    let source = session.folder(Some(&group.folder), cancel).await?;
    let target = match target_name(session, operation, group, &source.id) {
        Ok(None) => None,
        Ok(Some(name)) => Some(session.folder(Some(&name), cancel).await?),
        Err(()) => return Ok(None),
    };
    let (selected, _) = session.client.select(&source, true, None, cancel).await?;
    if selected.validity != group.validity {
        operation.fail(&group.keys(), "FolderChanged", FOLDER_CHANGED);
        return Ok(None);
    }
    if selected.read_only {
        return Err(WireError::provider(Category::NotSupported, "The server opened the folder read-only; nothing was changed."));
    }
    let mut requested: Vec<u32> = group.members.iter().map(|(uid, _)| *uid).collect();
    requested.sort_unstable();
    let mut existing = vec![];
    for (set, _) in uid_sets(&requested) {
        existing.extend(session.client.search(&format!("UID {set}"), cancel).await?);
    }
    requested.retain(|uid| existing.contains(uid));
    operation.fail_as(
        &group.keys_for(|uid| !requested.contains(&uid)),
        Category::NotFound,
        "The message no longer exists on the server.",
    );
    Ok((!requested.is_empty()).then_some((target, requested)))
}

/// The target folder, `None` for operations without one. `Err`: the messages of the group were decided here.
fn target_name(session: &Session, operation: &mut OperationTracker, group: &Group, source: &str) -> Result<Option<String>, ()> {
    let keys = group.keys();
    let target = match operation.request.kind {
        Kind::MarkRead | Kind::MarkUnread | Kind::Flag | Kind::Unflag => return Ok(None),
        Kind::DeletePermanently if !session.gmail || session.roles.get(FolderRole::Trash) == Some(source) => return Ok(None),
        Kind::DeletePermanently => session.roles.get(FolderRole::Trash),
        Kind::MoveToTrash => session.roles.get(FolderRole::Trash),
        Kind::RestoreFromTrash => {
            if session.roles.get(FolderRole::Trash) != Some(source) {
                operation.fail(&keys, "NotInTrash", "The message is not in the Trash folder.");
                return Err(());
            }
            session.roles.get(FolderRole::Inbox)
        }
        Kind::Archive => session.archive(),
        Kind::ReportSpam => session.roles.get(FolderRole::Junk),
        Kind::MoveToFolder => match operation.request.target_folder_id.as_deref().filter(|t| is_usable_name(t)) {
            Some(target) => Some(target),
            None => {
                operation.reject(&keys, "TargetFolderRequired", "No valid target folder was given.");
                return Err(());
            }
        },
    }
    .map(str::to_owned);
    match target {
        None => {
            operation.reject(&keys, CAPABILITY_MISSING, "The required folder is not known for this account.");
            Err(())
        }
        Some(target) if target == source => {
            operation.fail(&keys, "AlreadyInTarget", "The message is already in the target folder.");
            Err(())
        }
        target => Ok(target),
    }
}
