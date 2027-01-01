//! Decides which message operations the selection allows, and why not (port of `OperationPlanner`).

use crate::strings::{tr, trf};
use mailmonitor_core::{
    accounts::{AccessMode, AccountId, AccountSettings, MailProtocol},
    messages::MessageKey,
    providers::{MessageOperationKind, MessageOperationRequest, ProviderCapabilities},
};
use mailmonitor_security::text::clean_single_line;

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct OperationAvailability {
    pub allowed: bool,
    /// Why the operation is not allowed.
    pub reason: Option<String>,
    /// Something to know about an allowed operation.
    pub note: Option<String>,
}

impl OperationAvailability {
    pub fn allowed() -> Self {
        Self { allowed: true, ..Default::default() }
    }
    pub fn denied(reason: impl Into<String>) -> Self {
        Self { reason: Some(reason.into()), ..Default::default() }
    }
    /// Tooltip of the command.
    pub fn describe(&self, tip: &str) -> String {
        match (self.allowed, &self.reason, &self.note) {
            (false, Some(reason), _) => reason.clone(),
            (true, _, Some(note)) if !note.is_empty() => format!("{tip}\n{note}"),
            _ => tip.to_owned(),
        }
    }
}

/// Settings and the current capabilities of an account.
pub type Lookup<'a> = &'a dyn Fn(AccountId) -> Option<(&'a AccountSettings, ProviderCapabilities)>;

/// The accounts of the messages, each once.
pub fn accounts(selection: &[MessageKey]) -> Vec<AccountId> {
    let mut result = vec![];
    for key in selection {
        if !result.contains(&key.account_id) {
            result.push(key.account_id);
        }
    }
    result
}

fn name(account: &AccountSettings) -> String {
    clean_single_line(&account.display_name, 100)
}

pub fn evaluate(selection: &[MessageKey], kind: MessageOperationKind, lookup: Lookup<'_>) -> OperationAvailability {
    if selection.is_empty() {
        return OperationAvailability::denied(tr("Reason_NoSelection"));
    }
    if matches!(kind, MessageOperationKind::MarkRead | MessageOperationKind::MarkUnread) {
        return evaluate_read_state(selection, lookup);
    }
    for id in accounts(selection) {
        let Some((account, capabilities)) = lookup(id) else { return OperationAvailability::denied(tr("Reason_AccountMissing")) };
        let name = name(account);
        if !account.is_enabled {
            return OperationAvailability::denied(trf("Reason_AccountDisabled", &[&name]));
        }
        if account.access_mode != AccessMode::Manage {
            return OperationAvailability::denied(trf("Reason_ReadOnly", &[&name]));
        }
        if !capabilities.has(kind.required_capability()) {
            return OperationAvailability::denied(capability_reason(account.protocol, kind, &name));
        }
    }
    OperationAvailability::allowed()
}

/// True when marking a message of the account changes the server; otherwise the state is only local.
pub fn uses_server_read_state(account: &AccountSettings, capabilities: ProviderCapabilities) -> bool {
    account.is_enabled && account.access_mode == AccessMode::Manage && capabilities.has(ProviderCapabilities::MARK_READ_UNREAD)
}

fn evaluate_read_state(selection: &[MessageKey], lookup: Lookup<'_>) -> OperationAvailability {
    let mut note = None;
    for id in accounts(selection) {
        let Some((account, capabilities)) = lookup(id) else { return OperationAvailability::denied(tr("Reason_AccountMissing")) };
        // The mailbox could store the state, but the connection cannot do it now: a silent local change would mislead.
        if account.is_enabled
            && account.access_mode == AccessMode::Manage
            && account.protocol != MailProtocol::Pop3
            && !capabilities.has(ProviderCapabilities::MARK_READ_UNREAD)
        {
            return OperationAvailability::denied(trf("Reason_ReadStateServerUnavailable", &[&name(account)]));
        }
        if note.is_none() && !uses_server_read_state(account, capabilities) {
            let key = if account.protocol == MailProtocol::Pop3 { "Reason_Pop3NoReadState" } else { "Note_ReadStateLocalOnly" };
            note = Some(trf(key, &[&name(account)]));
        }
    }
    OperationAvailability { allowed: true, reason: None, note }
}

fn capability_reason(protocol: MailProtocol, kind: MessageOperationKind, name: &str) -> String {
    use MessageOperationKind::*;
    let key = match (protocol, kind) {
        (MailProtocol::Pop3, MarkRead | MarkUnread) => "Reason_Pop3NoReadState",
        (MailProtocol::Pop3, Flag | Unflag) => "Reason_Pop3NoFlags",
        (MailProtocol::Pop3, MoveToTrash) => "Reason_Pop3NoTrash",
        (MailProtocol::Imap, MoveToTrash) => "Reason_ImapNoMove",
        _ => "Reason_CapabilityMissing",
    };
    trf(key, &[name])
}

/// One request per account with the distinct messages of the selection.
pub fn build_requests(selection: &[MessageKey], kind: MessageOperationKind) -> Vec<MessageOperationRequest> {
    accounts(selection)
        .into_iter()
        .map(|account_id| {
            let mut messages: Vec<MessageKey> = vec![];
            let mut seen = std::collections::HashSet::new();
            messages.extend(selection.iter().filter(|k| k.account_id == account_id && seen.insert((*k).clone())).cloned());
            MessageOperationRequest { operation_id: uuid::Uuid::new_v4(), account_id, kind, messages, target_folder_id: None }
        })
        .collect()
}

/// "Personal (3), Work (1)" for confirmations.
pub fn describe_accounts(selection: &[MessageKey], lookup: Lookup<'_>) -> String {
    build_requests(selection, MessageOperationKind::MarkRead)
        .iter()
        .map(|r| {
            let name = lookup(r.account_id).map_or_else(|| r.account_id.to_string(), |(account, _)| name(account));
            format!("{name} ({})", r.messages.len())
        })
        .collect::<Vec<_>>()
        .join(", ")
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::strings::{Language, test_language};
    use MessageOperationKind::*;

    fn account(protocol: MailProtocol, mode: AccessMode) -> AccountSettings {
        let mut account = AccountSettings::new(AccountId::new_random(), "Personal", protocol);
        account.access_mode = mode;
        account
    }

    fn check(account: &AccountSettings, capabilities: ProviderCapabilities, kind: MessageOperationKind) -> OperationAvailability {
        evaluate(&[MessageKey::new(account.id, "1")], kind, &|id| (id == account.id).then_some((account, capabilities)))
    }

    const ALL: ProviderCapabilities = ProviderCapabilities(i64::MAX);

    #[test]
    fn read_only_and_disabled_accounts_refuse_every_change() {
        let _guard = test_language(Language::English);
        let read_only = account(MailProtocol::Imap, AccessMode::ReadOnly);
        for kind in [Flag, Unflag, MoveToTrash, DeletePermanently, Archive, ReportSpam, MoveToFolder, RestoreFromTrash] {
            assert_eq!(check(&read_only, ALL, kind).reason, Some(trf("Reason_ReadOnly", &["Personal"])), "{kind:?}");
        }
        let mut disabled = account(MailProtocol::Imap, AccessMode::Manage);
        disabled.is_enabled = false;
        assert_eq!(check(&disabled, ALL, MoveToTrash).reason, Some(trf("Reason_AccountDisabled", &["Personal"])));
        assert!(!evaluate(&[], MoveToTrash, &|_| None).allowed);
        assert!(!evaluate(&[MessageKey::new(read_only.id, "1")], MarkRead, &|_| None).allowed);
    }

    #[test]
    fn missing_capabilities_are_explained_by_protocol() {
        let _guard = test_language(Language::English);
        let pop3 = account(MailProtocol::Pop3, AccessMode::Manage);
        let imap = account(MailProtocol::Imap, AccessMode::Manage);
        let none = ProviderCapabilities::NONE;
        for (account, kind, key) in [
            (&pop3, Flag, "Reason_Pop3NoFlags"),
            (&pop3, MoveToTrash, "Reason_Pop3NoTrash"),
            (&imap, MoveToTrash, "Reason_ImapNoMove"),
            (&imap, DeletePermanently, "Reason_CapabilityMissing"),
        ] {
            assert_eq!(check(account, none, kind).reason, Some(trf(key, &["Personal"])));
        }
        assert!(check(&pop3, ProviderCapabilities::PERMANENT_DELETE, DeletePermanently).allowed);
    }

    #[test]
    fn read_state_is_local_unless_the_server_stores_it() {
        let _guard = test_language(Language::English);
        let read_only = check(&account(MailProtocol::Imap, AccessMode::ReadOnly), ALL, MarkRead);
        assert_eq!((read_only.allowed, read_only.note), (true, Some(trf("Note_ReadStateLocalOnly", &["Personal"]))));
        let pop3 = check(&account(MailProtocol::Pop3, AccessMode::Manage), ProviderCapabilities::NONE, MarkUnread);
        assert_eq!((pop3.allowed, pop3.note), (true, Some(trf("Reason_Pop3NoReadState", &["Personal"]))));
        let managed = account(MailProtocol::Imap, AccessMode::Manage);
        assert_eq!(check(&managed, ALL, MarkRead), OperationAvailability::allowed());
        assert!(!check(&managed, ProviderCapabilities::NONE, MarkRead).allowed);
    }

    #[test]
    fn requests_are_grouped_by_account_without_duplicates() {
        let _guard = test_language(Language::English);
        let (a, b) = (account(MailProtocol::Imap, AccessMode::Manage), account(MailProtocol::Imap, AccessMode::Manage));
        let keys =
            [MessageKey::new(a.id, "1"), MessageKey::new(b.id, "1"), MessageKey::new(a.id, "2"), MessageKey::new(a.id, "1")];
        let requests = build_requests(&keys, MoveToTrash);
        assert_eq!(requests.len(), 2);
        assert_eq!(requests[0].messages, [keys[0].clone(), keys[2].clone()]);
        assert_ne!(requests[0].operation_id, requests[1].operation_id);
        assert_eq!(describe_accounts(&keys, &|id| (id == a.id).then_some((&a, ALL))), format!("Personal (2), {} (1)", b.id));
    }
}
