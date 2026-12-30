use super::TestClock;
use crate::{
    SafeReaderBodyTextExtractor,
    rule_transfer::{CURRENT_VERSION, FORMAT_MARKER, JsonRuleTransferService},
};
use RuleTransferNoticeCode as Code;
use mailmonitor_core::{
    accounts::{AccountId, AccountSettings, MailProtocol},
    rules::{fingerprint::compute_rule, transfer::*, *},
};
use serde_json::{Value, json};
use std::collections::HashSet;
use uuid::Uuid;

fn service() -> JsonRuleTransferService {
    JsonRuleTransferService::new(TestClock::at("2026-12-09T08:00:00Z"))
}
fn home() -> AccountSettings {
    let id = AccountId::parse("3f2a9c0e6b1d4e7f8a9b0c1d2e3f4a5b").unwrap();
    AccountSettings::new(id, "Home POP", MailProtocol::Pop3)
}
fn import(content: impl AsRef<[u8]>, existing: &[Uuid]) -> RuleImportResult {
    service().import(content.as_ref(), existing, &[home()])
}
fn envelope(rules: Value) -> String {
    json!({ "format": "rules-export", "version": 1, "rules": rules }).to_string()
}
fn count(result: &RuleImportResult, code: Code) -> usize {
    result.notices.iter().filter(|n| n.code == code).count()
}
fn has(result: &RuleImportResult, code: Code, rule: &str) -> bool {
    result.notices.iter().any(|n| n.code == code && n.rule_name.as_deref() == Some(rule))
}
fn rule(name: &str, subject: &str, actions: &[(RuleActionKind, Option<&str>)]) -> MailRule {
    let condition = RuleCondition {
        field: RuleField::Subject,
        operator: RuleOperator::Contains,
        value: subject.into(),
        header_name: None,
        case_sensitive: false,
        negate: false,
    };
    MailRule {
        conditions: RuleConditionGroup { conditions: vec![condition], ..Default::default() },
        actions: actions.iter().map(|(kind, argument)| RuleAction { kind: *kind, argument: argument.map(Into::into) }).collect(),
        ..MailRule::new(Uuid::new_v4(), name)
    }
}

#[test]
fn export_then_import_round_trips_safe_rules() {
    let actions = [(RuleActionKind::Highlight, Some("#FF0000")), (RuleActionKind::SuppressNotification, None)];
    let rule = MailRule { order: 3, stop_processing: true, account_scope: vec![home().id], ..rule("Boss", "Šéf", &actions) };
    let exported = service().export(std::slice::from_ref(&rule)).unwrap();
    let document: Value = serde_json::from_slice(&exported).unwrap();
    assert_eq!((&document["format"], &document["version"]), (&json!(FORMAT_MARKER), &json!(CURRENT_VERSION)));
    assert_eq!(document["rules"][0]["actions"][0]["kind"], "Highlight");

    let result = import(exported, &[]);
    assert!(!result.is_rejected() && result.notices.is_empty());
    assert_eq!(result.rules, std::slice::from_ref(&rule));
    assert_eq!(compute_rule(&result.rules[0]), compute_rule(&rule));
}

#[test]
fn imported_server_actions_are_forced_to_simulation_without_authorization() {
    let trash = MailRule {
        mode: RuleExecutionMode::Active,
        destructive_actions_authorized: true,
        ..rule("Spam", "win", &[(RuleActionKind::MoveToTrash, None)])
    };
    let flag = MailRule { mode: RuleExecutionMode::Active, ..rule("Flag", "win", &[(RuleActionKind::Flag, None)]) };
    let result = import(service().export(&[trash, flag]).unwrap(), &[]);
    assert_eq!(result.rules.len(), 2);
    assert!(result.rules.iter().all(|r| r.mode == RuleExecutionMode::Simulation && !r.destructive_actions_authorized));
    assert_eq!(count(&result, Code::RuleSetToSimulation), 2);
}

#[test]
fn conflicting_ids_are_replaced_and_unknown_scopes_never_widen_a_rule() {
    let (existing, unknown) = (Uuid::new_v4(), AccountId::new_random());
    let content = envelope(json!([
        { "id": existing, "name": "A", "conditions": { "conditions": [{ "field": "Subject", "operator": "Contains", "value": "x" }] },
          "actions": [{ "kind": "Highlight", "argument": "#00FF00" }] },
        { "id": existing, "name": "B", "accountScope": [home().id, unknown] },
        { "name": "C", "accountScope": [unknown] },
        { "id": Uuid::nil(), "name": "  " },
    ]));
    let result = import(content, &[existing]);
    assert_eq!(result.rules.len(), 4);
    let ids: HashSet<_> = result.rules.iter().map(|r| r.id).collect();
    assert!(ids.len() == 4 && !ids.contains(&existing) && !ids.contains(&Uuid::nil()));
    assert!(result.rules[0].is_enabled);
    assert_eq!(result.rules[1].account_scope, [home().id]);
    assert!(has(&result, Code::AccountScopeRemoved, "B"));
    assert!(!result.rules[2].is_enabled);
    assert_eq!(result.rules[2].account_scope, [unknown]);
    assert!(has(&result, Code::RuleDisabledNoAccount, "C"));
    assert_eq!(result.rules[3].name, "Imported rule");
    assert_eq!(count(&result, Code::RuleIdReplaced), 4);
}

#[test]
fn invalid_rules_are_disabled_or_skipped_but_never_abort_the_import() {
    let result = import(
        envelope(json!([
            { "name": "Regex", "conditions": { "conditions": [{ "field": "Subject", "operator": "Regex", "value": "(" }] } },
            { "name": "BadEnum", "mode": 1 },
            42,
            { "name": "Color", "actions": [{ "kind": "Highlight", "argument": "red" }] },
        ])),
        &[],
    );
    assert_eq!(result.rules.iter().map(|r| r.name.as_str()).collect::<Vec<_>>(), ["Regex", "Color"]);
    assert!(result.rules.iter().all(|r| !r.is_enabled));
    assert_eq!(count(&result, Code::RuleUnreadable), 2);
    assert!(has(&result, Code::RuleUnreadable, "BadEnum"));
    assert!(has(&result, Code::RuleInvalid, "Regex") && has(&result, Code::RuleInvalid, "Color"));
}

#[test]
fn unusable_files_are_rejected() {
    let nested = format!("{}{}", "[".repeat(100), "]".repeat(100));
    for (content, code) in [
        ("not json".to_owned(), Code::InvalidFormat),
        (r#"{ "format": "rules-export", "version": 1, "rules": [] } // comment"#.into(), Code::InvalidFormat),
        (r#"{ "format": "other", "version": 1, "rules": [] }"#.into(), Code::InvalidFormat),
        (r#"{ "format": "rules-export", "rules": [] }"#.into(), Code::InvalidFormat),
        (r#"{ "format": "rules-export", "version": 1, "rules": {} }"#.into(), Code::InvalidFormat),
        (r#"{ "format": "rules-export", "version": 2, "rules": [] }"#.into(), Code::UnsupportedVersion),
        (r#"[ { "name": "x" } ]"#.into(), Code::InvalidFormat),
        (" ".repeat(MAX_IMPORT_BYTES + 1), Code::TooLarge),
        (format!(r#"{{ "format": "rules-export", "version": 1, "rules": [{nested}] }}"#), Code::InvalidFormat),
        (envelope(vec![json!({}); MAX_RULES + 1].into()), Code::TooLarge),
    ] {
        let result = import(&content, &[]);
        assert!(result.is_rejected());
        assert_eq!(result.notices.iter().map(|n| n.code).collect::<Vec<_>>(), [code], "{:.60}", content);
    }
}

#[test]
fn body_extractor_returns_bounded_plain_text() {
    let extract = |content_type: &str, body: &str, max| {
        let mime = format!(
            "From: a@example.com\r\nTo: b@example.org\r\nSubject: t\r\nMIME-Version: 1.0\r\nContent-Type: {content_type}\r\n\r\n{body}\r\n"
        );
        SafeReaderBodyTextExtractor::default().extract_plain_text(mime.as_bytes(), max).unwrap()
    };
    let plain = extract("text/plain; charset=utf-8", &format!("Hello casino world {}", "a".repeat(5000)), 100);
    assert!(plain.starts_with("Hello casino world") && plain.len() <= 100);
    let html = "<html><body><p>Win <b>now</b></p><script>alert(1)</script></body></html>";
    let text = extract("text/html; charset=utf-8", html, 1000);
    assert!(text.contains("Win") && !text.contains("<b>") && !text.contains("alert"), "{text}");
}

#[test]
fn a_file_never_hands_messages_over_to_an_agent() {
    let handoff = Some(mailmonitor_core::agents::RuleHandoff { target_id: Uuid::new_v4() });
    let rule = MailRule { agent_handoff: handoff, ..rule("Reports", "report", &[(RuleActionKind::Flag, None)]) };
    let mut document: Value = serde_json::from_slice(&service().export(std::slice::from_ref(&rule)).unwrap()).unwrap();
    assert!(document["rules"][0].get("agentHandoff").is_none());
    for foreign in [json!({ "targetId": Uuid::new_v4() }), json!("nonsense")] {
        document["rules"][0]["agentHandoff"] = foreign;
        let result = import(document.to_string(), &[]);
        assert_eq!((result.rules.len(), &result.rules[0].agent_handoff), (1, &None));
    }
}
