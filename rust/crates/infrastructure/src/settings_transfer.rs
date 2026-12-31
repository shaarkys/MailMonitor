//! Export and import of the settings for another computer: `{ "format": "settings-export", "version": 1, "exportedUtc": "...",
//! "settings": { ... } }`, the settings as in `settings.json`.
//!
//! The file never contains passwords, sign-ins, the key of OpenAI or references to them. An import only adds: it changes no
//! account and no rule that is there already, so a file can neither send a stored password to another server nor delete
//! anything. It cannot start programs or make messages leave the application either.
use crate::{configuration::normalize, json, rule_transfer::make_safe, text::truncate_utf16};
use chrono::{DateTime, Utc};
use mailmonitor_core::{
    accounts::{AccountId, AccountSettings, MailProtocol},
    agents::{AgentSettings, AgentTarget},
    configuration::{AppConfiguration, CURRENT_SCHEMA_VERSION, DeleteMode, GeneralSettings, UpdateSettings},
    rules::{MailRule, transfer::RuleTransferNotice},
    serde_util::date_time_offset,
};
use mailmonitor_security::text::contains_bidi_or_invisible;
use serde::Serialize;
use serde_json::Value;
use std::collections::HashMap;

pub const FORMAT_MARKER: &str = "settings-export";
/// Envelope version written by this build; newer ones are refused.
pub const CURRENT_VERSION: i64 = 1;
/// A larger file is refused.
pub const MAX_IMPORT_BYTES: usize = 16 * 1024 * 1024;
const MAX_ACCOUNTS: usize = 500;
const MAX_RULES: usize = 2000;
const MAX_TARGETS: usize = 50;
const MAX_NAME: usize = 100;
const MAX_LOGIN: usize = 320;

#[derive(Clone, Copy, Debug, PartialEq, Eq, thiserror::Error)]
pub enum SettingsTransferError {
    #[error("The file is too large.")]
    TooLarge,
    #[error("The file is not a settings export.")]
    NotAnExport,
    #[error("The file was written by a newer version.")]
    NewerVersion,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct Envelope<'a> {
    format: &'static str,
    version: i64,
    exported_utc: String,
    settings: &'a AppConfiguration,
}

/// What an import adds.
#[derive(Clone, Debug, Default, PartialEq)]
pub struct SettingsImportSummary {
    /// Added accounts; each needs its password or sign-in.
    pub accounts: Vec<AccountId>,
    /// There already, by their identifier or as the same mailbox.
    pub accounts_kept: usize,
    pub accounts_refused: usize,
    pub rules: usize,
    pub rules_kept: usize,
    /// About the added rules.
    pub rule_notices: Vec<RuleTransferNotice>,
    /// Added agents; the tunnel, its key and every permission must be set up again.
    pub agents: usize,
    /// The file has less safe general settings, which were not taken over.
    pub safety_kept: bool,
}

/// The settings that another computer can use.
pub fn export(configuration: &AppConfiguration, now: DateTime<Utc>) -> Result<Vec<u8>, serde_json::Error> {
    let mut accounts: Vec<_> = configuration.accounts.iter().filter(|a| a.protocol != MailProtocol::Mock).cloned().collect();
    accounts.iter_mut().for_each(remove_credentials);
    let settings = AppConfiguration {
        schema_version: CURRENT_SCHEMA_VERSION,
        general: GeneralSettings { mail_client_path: None, ..configuration.general.clone() },
        accounts,
        rules: configuration.rules.clone(),
        rule_execution: configuration.rule_execution.clone(),
        updates: UpdateSettings { last_automatic_check_utc: None, ..configuration.updates.clone() },
        // Only their names and identifiers, which the instructions in ChatGPT contain. A consent belongs to one computer.
        agents: AgentSettings { targets: configuration.agents.targets.clone(), ..Default::default() },
        // Windows and columns fit one screen only; own OAuth registrations may contain secrets.
        ..Default::default()
    };
    let exported_utc = date_time_offset::format(&now).replace("+00:00", "Z");
    json::to_indented(&Envelope { format: FORMAT_MARKER, version: CURRENT_VERSION, exported_utc, settings: &settings })
}

/// References to secrets are useless elsewhere, and the bound identity belongs to the sign-in.
fn remove_credentials(account: &mut AccountSettings) {
    account.authentication.password_reference = None;
    if let Some(oauth) = &mut account.authentication.oauth {
        oauth.provider_account_id = None;
    }
}

/// Reads an untrusted file. Nothing is changed before [`merge`].
pub fn read(source: &[u8]) -> Result<AppConfiguration, SettingsTransferError> {
    use SettingsTransferError::*;
    if source.len() > MAX_IMPORT_BYTES {
        return Err(TooLarge);
    }
    let mut envelope = json::parse(json::without_bom(source)).map_err(|_| NotAnExport)?;
    if envelope["format"] != FORMAT_MARKER {
        return Err(NotAnExport);
    }
    match envelope["version"].as_i64() {
        Some(version) if version > CURRENT_VERSION => return Err(NewerVersion),
        Some(1..) => {}
        _ => return Err(NotAnExport),
    }
    let Some(Value::Object(settings)) = envelope.get_mut("settings").map(Value::take) else { return Err(NotAnExport) };
    match settings.get("schemaVersion").and_then(Value::as_i64) {
        Some(version) if version > i64::from(CURRENT_SCHEMA_VERSION) => return Err(NewerVersion),
        Some(version) if version == i64::from(CURRENT_SCHEMA_VERSION) => {}
        _ => return Err(NotAnExport),
    }
    let (configuration, _) = normalize::read(settings).map_err(|reason| {
        tracing::warn!(reason, "Exported settings cannot be read");
        NotAnExport
    })?;
    if configuration.accounts.len() > MAX_ACCOUNTS || configuration.rules.len() > MAX_RULES {
        return Err(TooLarge);
    }
    Ok(configuration)
}

/// Adds what is missing and replaces the general settings, except those that start programs.
pub fn merge(
    current: &mut AppConfiguration,
    imported: AppConfiguration,
    is_valid: impl Fn(&AccountSettings) -> bool,
) -> SettingsImportSummary {
    let mut summary = SettingsImportSummary::default();
    // The safer value wins: a file must not remove a protection, nor change what existing rules do.
    let (old, new) = (current.general.clone(), imported.general);
    let marks = old.delete_mode == DeleteMode::MarkForDeletion;
    let general = GeneralSettings {
        max_destructive_rule_actions_per_run: old
            .max_destructive_rule_actions_per_run
            .min(new.max_destructive_rule_actions_per_run),
        confirm_move_to_trash: old.confirm_move_to_trash || new.confirm_move_to_trash,
        confirm_permanent_delete: old.confirm_permanent_delete || new.confirm_permanent_delete,
        confirm_open_links: old.confirm_open_links || new.confirm_open_links,
        delete_mode: if marks { old.delete_mode } else { new.delete_mode },
        hide_notification_details: old.hide_notification_details || new.hide_notification_details,
        show_formatted_messages: old.show_formatted_messages && new.show_formatted_messages,
        load_remote_pictures: old.load_remote_pictures && new.load_remote_pictures,
        mark_read_on_server_on_view: old.mark_read_on_server_on_view && new.mark_read_on_server_on_view,
        ..new.clone()
    };
    let updates = UpdateSettings {
        check_automatically: current.updates.check_automatically || imported.updates.check_automatically,
        include_prereleases: current.updates.include_prereleases && imported.updates.include_prereleases,
        ..current.updates.clone()
    };
    let rule_execution = if current.rules.is_empty() { imported.rule_execution.clone() } else { current.rule_execution.clone() };
    summary.safety_kept = general != new
        || rule_execution != imported.rule_execution
        || (updates.check_automatically, updates.include_prereleases)
            != (imported.updates.check_automatically, imported.updates.include_prereleases);
    current.general = GeneralSettings {
        start_with_operating_system: old.start_with_operating_system,
        mail_client_path: old.mail_client_path,
        ..general
    };
    current.updates = updates;
    current.rule_execution = rule_execution;

    let mut places = HashMap::new();
    let next = |accounts: &[AccountSettings]| accounts.iter().map(|a| a.sort_order).max().map_or(0, |m| m.saturating_add(1));
    for mut account in imported.accounts {
        let same = |a: &&AccountSettings| a.id == account.id || is_same_mailbox(a, &account);
        if let Some(existing) = current.accounts.iter().find(same) {
            places.insert(account.id, existing.id);
            summary.accounts_kept += 1;
            continue;
        }
        remove_credentials(&mut account);
        account.display_name = clean_name(&account.display_name);
        // The rules belong to accounts by their own scope.
        account.rule_ids.clear();
        account.sort_order = next(&current.accounts);
        if account.id.is_empty() || account.protocol == MailProtocol::Mock || !is_readable(&account) || !is_valid(&account) {
            summary.accounts_refused += 1;
            continue;
        }
        places.insert(account.id, account.id);
        summary.accounts.push(account.id);
        current.accounts.push(account);
    }

    for target in imported.agents.targets {
        let name = clean_name(&target.name);
        let known = target.id.is_nil() || current.agents.target(target.id).is_some();
        if known || name.is_empty() || target.kind.len() > MAX_NAME || current.agents.targets.len() >= MAX_TARGETS {
            continue;
        }
        current.agents.targets.push(AgentTarget { name, ..target });
        summary.agents += 1;
    }

    let mut rules = vec![];
    for mut rule in imported.rules {
        if current.rules.iter().any(|r| r.id == rule.id) {
            summary.rules_kept += 1;
            continue;
        }
        // An account that was not taken over keeps its unknown identifier: the scope never becomes wider.
        rule.account_scope.iter_mut().for_each(|id| *id = places.get(id).copied().unwrap_or(*id));
        // The choice of an agent allows nothing without a new consent.
        rule.agent_handoff = rule.agent_handoff.filter(|h| current.agents.target(h.target_id).is_some());
        rules.push(rule);
    }
    let used: Vec<_> = current.rules.iter().map(|r| r.id).collect();
    let (rules, notices) = make_safe(rules, &used, &current.accounts);
    summary.rules = rules.len();
    summary.rule_notices = notices;
    let first = current.rules.iter().map(|r| r.order).max().map_or(0, |m| m.saturating_add(1));
    let mut rules: Vec<MailRule> = rules;
    rules.sort_by_key(|r| r.order);
    for (index, rule) in rules.into_iter().enumerate() {
        current.rules.push(MailRule { order: first.saturating_add(index as i32), ..rule });
    }
    summary
}

fn is_same_mailbox(left: &AccountSettings, right: &AccountSettings) -> bool {
    let host = |a: &AccountSettings| a.server.as_ref().map(|s| s.host.to_lowercase());
    let registration = |a: &AccountSettings| a.authentication.oauth.as_ref().map(|o| o.registration_id.clone());
    !left.login_name().is_empty()
        && left.protocol == right.protocol
        && left.login_name().to_lowercase() == right.login_name().to_lowercase()
        && host(left) == host(right)
        && registration(left) == registration(right)
}

/// Whether the user can see what the account really is: nothing hidden, reversed or too long.
fn is_readable(account: &AccountSettings) -> bool {
    let host = account.server.as_ref().map(|s| &s.host);
    let mut shown = [account.user_name.as_ref(), account.email_address.as_ref(), host].into_iter().flatten();
    shown.all(|text| {
        text.len() <= MAX_LOGIN
            && !text.chars().any(|c| is_break(c) || c.is_whitespace() && c != ' ')
            && !contains_bidi_or_invisible(text)
    })
}

fn is_break(c: char) -> bool {
    c.is_control() || matches!(c, '\u{2028}' | '\u{2029}')
}

fn clean_name(name: &str) -> String {
    let name: String = name.chars().filter(|c| !contains_bidi_or_invisible(c.encode_utf8(&mut [0; 4]))).collect();
    let name: String = name.chars().map(|c| if is_break(c) { ' ' } else { c }).collect();
    truncate_utf16(name.trim(), MAX_NAME).trim().to_owned()
}
