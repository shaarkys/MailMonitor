//! Rule export and import: `{ "format": "rules-export", "version": 1, "exportedUtc": "...", "rules": [...] }`, each rule
//! exactly as in `settings.json`.
use crate::{configuration::normalize, json, text::truncate_utf16};
use mailmonitor_core::{
    accounts::{AccountId, AccountSettings},
    clock::Clock,
    rules::{MailRule, RuleExecutionMode, evaluator::RuleEvaluatorOptions, transfer::*, validator},
    serde_util::date_time_offset,
};
use serde::Serialize;
use serde_json::Value;
use std::{collections::HashSet, sync::Arc};
use uuid::Uuid;

pub const FORMAT_MARKER: &str = "rules-export";
/// Envelope version written by this build; newer ones are refused.
pub const CURRENT_VERSION: i32 = 1;

const MAX_NAME_LENGTH: usize = 200;
const MAX_ERRORS_PER_RULE: usize = 5;
const FALLBACK_NAME: &str = "Imported rule";

use RuleTransferNoticeCode as Code;
use RuleTransferNoticeSeverity as Severity;

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct Envelope<'a> {
    format: &'static str,
    version: i32,
    exported_utc: String,
    rules: &'a [MailRule],
}

pub struct JsonRuleTransferService {
    clock: Arc<dyn Clock>,
}
impl JsonRuleTransferService {
    pub fn new(clock: Arc<dyn Clock>) -> Self {
        Self { clock }
    }
}

impl RuleTransferService for JsonRuleTransferService {
    fn export(&self, rules: &[MailRule]) -> Result<Vec<u8>, RuleTransferError> {
        if rules.len() > MAX_RULES {
            return Err(RuleTransferError(format!("At most {MAX_RULES} rules can be exported at once.")));
        }
        let exported_utc = date_time_offset::format(&self.clock.now_utc()).replace("+00:00", "Z");
        // The target of a handover exists only in these settings.
        let rules: Vec<_> = rules.iter().map(|r| MailRule { agent_handoff: None, ..r.clone() }).collect();
        json::to_indented(&Envelope { format: FORMAT_MARKER, version: CURRENT_VERSION, exported_utc, rules: &rules })
            .map_err(|_| RuleTransferError("The rules cannot be written as JSON.".into()))
    }

    fn import(&self, source: &[u8], existing_ids: &[Uuid], accounts: &[AccountSettings]) -> RuleImportResult {
        let nodes = match read_envelope(source) {
            Ok(nodes) => nodes,
            Err(code) => {
                let notice = RuleTransferNotice { severity: Severity::Error, code, rule_name: None, argument: None };
                return RuleImportResult { rules: vec![], notices: vec![notice] };
            }
        };
        let mut import = Import {
            accounts: accounts.iter().map(|a| a.id).collect(),
            used_ids: existing_ids.iter().copied().collect(),
            notices: vec![],
        };
        let rules = nodes.into_iter().filter_map(|node| import.rule(node)).collect();
        RuleImportResult { rules, notices: import.notices }
    }
}

fn read_envelope(source: &[u8]) -> Result<Vec<Value>, Code> {
    if source.len() > MAX_IMPORT_BYTES {
        return Err(Code::TooLarge);
    }
    let mut envelope = json::parse(source).map_err(|_| Code::InvalidFormat)?;
    if envelope["format"] != FORMAT_MARKER {
        return Err(Code::InvalidFormat);
    }
    let Some(Value::Array(rules)) = envelope.get_mut("rules").map(Value::take) else {
        return Err(Code::InvalidFormat);
    };
    match envelope["version"].as_i64().and_then(|v| i32::try_from(v).ok()) {
        Some(version) if version > CURRENT_VERSION => Err(Code::UnsupportedVersion),
        Some(1..) if rules.len() > MAX_RULES => Err(Code::TooLarge),
        Some(1..) => Ok(rules),
        _ => Err(Code::InvalidFormat),
    }
}

/// Applies the rules for imported rules to rules that were read already.
pub(crate) fn make_safe(
    rules: Vec<MailRule>,
    existing_ids: &[Uuid],
    accounts: &[AccountSettings],
) -> (Vec<MailRule>, Vec<RuleTransferNotice>) {
    let mut import = Import {
        accounts: accounts.iter().map(|a| a.id).collect(),
        used_ids: existing_ids.iter().copied().collect(),
        notices: vec![],
    };
    let rules = rules.into_iter().map(|rule| import.make_safe(rule)).collect();
    (rules, import.notices)
}

struct Import {
    accounts: HashSet<AccountId>,
    used_ids: HashSet<Uuid>,
    notices: Vec<RuleTransferNotice>,
}

impl Import {
    fn note(&mut self, severity: Severity, code: Code, rule_name: Option<String>, argument: Option<String>) {
        self.notices.push(RuleTransferNotice { severity, code, rule_name, argument });
    }

    fn rule(&mut self, node: Value) -> Option<MailRule> {
        let Value::Object(mut object) = node else {
            self.note(Severity::Warning, Code::RuleUnreadable, None, None);
            return None;
        };
        let name = object.get("name").and_then(Value::as_str).and_then(clean_name);
        // A missing id or name is replaced instead of refusing the rule.
        object.entry("id").or_insert_with(|| Uuid::nil().to_string().into());
        object.entry("name").or_insert_with(|| "".into());
        // A file never decides that messages leave the application.
        object.remove("agentHandoff");
        match normalize::read_rule(object) {
            Some(rule) => Some(self.make_safe(rule)),
            None => {
                self.note(Severity::Warning, Code::RuleUnreadable, name, None);
                None
            }
        }
    }

    fn make_safe(&mut self, mut rule: MailRule) -> MailRule {
        let name = clean_name(&rule.name).unwrap_or_else(|| FALLBACK_NAME.to_owned());
        rule.name.clone_from(&name);

        if rule.id.is_nil() || !self.used_ids.insert(rule.id) {
            rule.id = loop {
                let id = Uuid::new_v4();
                if self.used_ids.insert(id) {
                    break id;
                }
            };
            self.note(Severity::Info, Code::RuleIdReplaced, Some(name.clone()), None);
        }

        if !rule.account_scope.is_empty() {
            let mut kept: Vec<AccountId> = Vec::new();
            for id in &rule.account_scope {
                if self.accounts.contains(id) && !kept.contains(id) {
                    kept.push(*id);
                }
            }
            if kept.is_empty() {
                // An empty scope means "all accounts": never widen a rule that way. The unknown scope stays, so the rule
                // applies to no account until the user chooses some.
                rule.is_enabled = false;
                self.note(Severity::Warning, Code::RuleDisabledNoAccount, Some(name.clone()), None);
            } else if kept.len() != rule.account_scope.len() {
                rule.account_scope = kept;
                self.note(Severity::Warning, Code::AccountScopeRemoved, Some(name.clone()), None);
            }
        }

        let active = rule.mode != RuleExecutionMode::Simulation || rule.destructive_actions_authorized;
        if active && rule.actions.iter().any(|a| a.kind.changes_server_state()) {
            rule = rule.as_imported_safe();
            self.note(Severity::Info, Code::RuleSetToSimulation, Some(name.clone()), None);
        }

        let problems = validator::validate_detailed(&rule, &RuleEvaluatorOptions::default());
        for error in problems.into_iter().filter(|p| p.is_error).take(MAX_ERRORS_PER_RULE) {
            rule.is_enabled = false;
            self.note(Severity::Warning, Code::RuleInvalid, Some(name.clone()), Some(error.message));
        }
        rule
    }
}

fn clean_name(value: &str) -> Option<String> {
    let text: String = truncate_utf16(value, MAX_NAME_LENGTH).chars().map(|c| if c.is_control() { ' ' } else { c }).collect();
    let text = text.trim();
    (!text.is_empty()).then(|| text.to_owned())
}
