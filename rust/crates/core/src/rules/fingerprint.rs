//! Deterministic content hashes of rules, byte-identical to those of the .NET application.
//!
//! The hashes are persisted (annotations, executed-action ledger). A different hash would execute rules again, so the
//! encoding below must never change; the golden values in the tests were produced by the .NET implementation.
use super::{MailRule, RuleConditionGroup};
use crate::accounts::AccountSettings;
use sha2::{Digest, Sha256};

const MAX_DEPTH: usize = 64;

/// Hash of everything that decides what one rule does to a message. The name, order, enabled state and
/// `stop_processing` are excluded: renaming or re-ordering a rule must not make it act again on the same message.
pub fn compute_rule(rule: &MailRule) -> String {
    let mut text = String::with_capacity(256);
    push_rule_content(&mut text, rule);
    sha256_hex(&text)
}

/// Hash of a whole rule set including order, enabled state and names. Disabled rules contribute only their identity.
pub fn compute_rule_set(rules: &[MailRule]) -> String {
    let mut ordered: Vec<&MailRule> = rules.iter().collect();
    ordered.sort_by_key(|r| (r.order, r.id));
    let mut text = String::with_capacity(1024);
    for rule in ordered {
        push(&mut text, "rule");
        push(&mut text, &rule.id.simple().to_string());
        push_bool(&mut text, rule.is_enabled);
        if !rule.is_enabled {
            continue;
        }
        push(&mut text, &rule.name);
        push_int(&mut text, rule.order.into());
        push_bool(&mut text, rule.stop_processing);
        push_rule_content(&mut text, rule);
    }
    sha256_hex(&text)
}

/// Hash of everything that decides the local result (annotation) of a cached message: the rule set plus each account's
/// display name and rule assignment.
pub fn compute_evaluation_inputs(rules: &[MailRule], accounts: &[AccountSettings]) -> String {
    let mut ordered: Vec<&AccountSettings> = accounts.iter().collect();
    ordered.sort_by_key(|a| a.id.to_string());
    let mut text = String::with_capacity(1024);
    push(&mut text, &compute_rule_set(rules));
    for account in ordered {
        push(&mut text, "account");
        push(&mut text, &account.id.to_string());
        push(&mut text, &account.display_name);
        let mut ids: Vec<String> = account.rule_ids.iter().map(|id| id.simple().to_string()).collect();
        ids.sort();
        push_int(&mut text, ids.len() as i64);
        for id in ids {
            push(&mut text, &id);
        }
    }
    sha256_hex(&text)
}

/// Hash of several values; their boundaries count.
pub(crate) fn hash_values(values: &[&str]) -> String {
    let mut text = String::new();
    values.iter().for_each(|v| push(&mut text, v));
    sha256_hex(&text)
}

/// Lower-case hexadecimal SHA-256 of the UTF-8 bytes.
pub fn sha256_hex(text: &str) -> String {
    Sha256::digest(text.as_bytes()).iter().map(|b| format!("{b:02x}")).collect()
}

/// `string.ToUpperInvariant` of .NET: simple (one to one) case mapping. Persisted message identities depend on it.
pub fn to_upper_invariant(text: &str) -> String {
    text.chars().map(upper_invariant).collect()
}

fn upper_invariant(c: char) -> char {
    match c {
        // Dotless i is never mapped to an ASCII letter.
        '\u{131}' => c,
        // Greek letters with iota subscript map to their title-case form; the full mapping has two letters.
        '\u{1F80}'..='\u{1F87}' | '\u{1F90}'..='\u{1F97}' | '\u{1FA0}'..='\u{1FA7}' => char::from_u32(c as u32 + 8).unwrap_or(c),
        '\u{1FB3}' | '\u{1FC3}' | '\u{1FF3}' => char::from_u32(c as u32 + 9).unwrap_or(c),
        _ => {
            let mut upper = c.to_uppercase();
            match (upper.next(), upper.next()) {
                (Some(single), None) => single,
                _ => c,
            }
        }
    }
}

fn push_rule_content(text: &mut String, rule: &MailRule) {
    push_int(text, rule.mode as i64);
    push_bool(text, rule.destructive_actions_authorized);
    let mut scope: Vec<String> = rule.account_scope.iter().map(ToString::to_string).collect();
    scope.sort();
    push_int(text, scope.len() as i64);
    for account in scope {
        push(text, &account);
    }
    push_group(text, &rule.conditions, 1);
    push_int(text, rule.actions.len() as i64);
    for action in &rule.actions {
        push_int(text, action.kind as i64);
        push_option(text, action.argument.as_deref());
    }
}

fn push_group(text: &mut String, group: &RuleConditionGroup, depth: usize) {
    if depth > MAX_DEPTH {
        push(text, "-");
        return;
    }
    push(text, "g");
    push_int(text, group.mode as i64);
    push_bool(text, group.negate);
    push_int(text, group.conditions.len() as i64);
    for condition in &group.conditions {
        push_int(text, condition.field as i64);
        push_int(text, condition.operator as i64);
        push(text, &condition.value);
        push_option(text, condition.header_name.as_deref());
        push_bool(text, condition.case_sensitive);
        push_bool(text, condition.negate);
    }
    push_int(text, group.groups.len() as i64);
    for child in &group.groups {
        push_group(text, child, depth + 1);
    }
}

/// Length-prefixed tokens (UTF-16 length, as in .NET) make the encoding unambiguous.
fn push(text: &mut String, value: &str) {
    text.push_str(&value.encode_utf16().count().to_string());
    text.push(':');
    text.push_str(value);
    text.push(';');
}

fn push_option(text: &mut String, value: Option<&str>) {
    match value {
        Some(value) => push(text, value),
        None => text.push_str("n;"),
    }
}

fn push_int(text: &mut String, value: i64) {
    push(text, &value.to_string());
}

fn push_bool(text: &mut String, value: bool) {
    push(text, if value { "1" } else { "0" });
}

#[cfg(test)]
mod tests {
    use super::super::evaluator::testing::*;
    use super::super::*;
    use super::*;
    use crate::accounts::MailProtocol;
    use uuid::Uuid;

    fn id(text: &str) -> Uuid {
        Uuid::parse_str(text).unwrap()
    }

    fn golden_rules() -> [MailRule; 4] {
        let a1 = AccountId(id("11111111-1111-1111-1111-111111111111"));
        let a2 = AccountId(id("a2222222-2222-2222-2222-222222222222"));
        let mut r1 = MailRule::new(id("0a0b0c0d-0102-0304-0506-070809101112"), "Žluťoučký 😀");
        r1.order = -3;
        r1.mode = RuleExecutionMode::Active;
        r1.destructive_actions_authorized = true;
        r1.stop_processing = true;
        r1.account_scope = vec![a2, a1];
        r1.conditions = RuleConditionGroup {
            mode: RuleGroupMode::Any,
            negate: true,
            conditions: vec![
                condition(RuleField::Subject, RuleOperator::Contains, "Kůň 😀;1:"),
                RuleCondition {
                    header_name: Some("List-Id".into()),
                    case_sensitive: true,
                    negate: true,
                    ..condition(RuleField::Header, RuleOperator::Regex, "^a$")
                },
            ],
            groups: vec![
                RuleConditionGroup {
                    conditions: vec![condition(RuleField::IsRead, RuleOperator::IsFalse, "")],
                    groups: vec![RuleConditionGroup::default()],
                    ..Default::default()
                },
                RuleConditionGroup { mode: RuleGroupMode::Any, ..Default::default() },
            ],
        };
        r1.actions = vec![
            action(RuleActionKind::MoveToFolder, Some("Archiv/Žluť")),
            action(RuleActionKind::Flag, None),
            action(RuleActionKind::AssignCategory, Some("")),
            action(RuleActionKind::MarkForDeletion, None),
        ];
        let mut r2 = MailRule::new(id("f0000000-0000-0000-0000-000000000001"), "plain");
        r2.order = 2;
        r2.conditions = group(RuleGroupMode::All, &[condition(RuleField::Body, RuleOperator::Wildcard, "*x*")]);
        r2.actions = vec![action(RuleActionKind::Highlight, Some("#FF0000"))];
        let r3 = MailRule { id: id("01000000-0000-0000-0000-000000000000"), is_enabled: false, ..r2.clone() };
        let mut deep = group(RuleGroupMode::All, &[condition(RuleField::Subject, RuleOperator::Equals, "x")]);
        for _ in 0..70 {
            deep = RuleConditionGroup { groups: vec![deep], ..Default::default() };
        }
        let mut r4 = MailRule::new(id("f0000000-0000-0000-0000-000000000002"), "deep");
        r4.order = 2;
        r4.conditions = deep;
        [r1, r2, r3, r4]
    }

    /// Values printed by the .NET implementation for the same rules.
    #[test]
    fn hashes_are_identical_to_the_dotnet_application() {
        let [r1, r2, r3, r4] = golden_rules();
        assert_eq!(compute_rule(&r1), "884e807b92ba614aabd076e8c0b26462f0ee08e2be454af8aa2ef2e7a92ebcaa");
        assert_eq!(compute_rule(&r2), "1ac8ed90ad893245345672512c0aaa8a873144118de57a2a285d12eacc171eb5");
        assert_eq!(compute_rule(&r4), "d158e9ea6e37fcc834bb0e32fc55c44cf604e39ba779a39d9ced80694bbe33c4");
        assert_eq!(compute_rule_set(&[]), "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855");
        let mut a1 = AccountSettings::new(r1.account_scope[1], "Práce", MailProtocol::Mock);
        a1.rule_ids = vec![r2.id, r1.id];
        let a2 = AccountSettings::new(r1.account_scope[0], "Home", MailProtocol::Mock);
        let rules = [r4, r3, r2, r1];
        assert_eq!(compute_rule_set(&rules), "a59f62248a181e00c8b06427d5534085a1220ff071c557b1b2b97578fea95f19");
        assert_eq!(
            compute_evaluation_inputs(&rules, &[a2, a1]),
            "25dc5a1667fb5a6ca31cbc3b78e705eb96932751c639a0b9c89538000188e55e"
        );
    }

    #[test]
    fn upper_invariant_uses_simple_case_mapping() {
        assert_eq!(to_upper_invariant("Žluť.straße@x"), "ŽLUŤ.STRAßE@X");
        assert_eq!(to_upper_invariant("ıſŉǆ𐐨ΐᾳ"), "ıSŉǄ𐐀ΐᾼ");
    }

    #[test]
    fn rule_hash_ignores_name_order_and_enabled_state_but_not_behaviour() {
        let mut base = rule(subject_contains("a"));
        base.actions = vec![highlight("#FF0000")];
        let hash = compute_rule(&base);
        assert_eq!(hash.len(), 64);
        let cosmetic = MailRule { name: "renamed".into(), order: 9, is_enabled: false, stop_processing: true, ..base.clone() };
        assert_eq!(compute_rule(&cosmetic), hash);
        for changed in [
            MailRule { mode: RuleExecutionMode::Simulation, ..base.clone() },
            MailRule { destructive_actions_authorized: true, ..base.clone() },
            MailRule { account_scope: vec![account()], ..base.clone() },
            MailRule { actions: vec![highlight("#000000")], ..base.clone() },
            MailRule { conditions: group(RuleGroupMode::All, &[subject_contains("b")]), ..base.clone() },
        ] {
            assert_ne!(compute_rule(&changed), hash);
        }
    }

    #[test]
    fn rule_hash_encoding_is_unambiguous() {
        let mut first = rule(subject_contains("ab"));
        first.conditions = group(RuleGroupMode::All, &[subject_contains("ab"), subject_contains("c")]);
        let mut second = first.clone();
        second.conditions = group(RuleGroupMode::All, &[subject_contains("a"), subject_contains("bc")]);
        assert_ne!(compute_rule(&first), compute_rule(&second));
    }

    #[test]
    fn rule_set_hash_changes_with_order_names_and_enabled_state_and_is_independent_of_list_order() {
        let a = MailRule { order: 1, name: "A".into(), ..rule(subject_contains("a")) };
        let b = MailRule { order: 2, name: "B".into(), ..rule(subject_contains("b")) };
        let hash = compute_rule_set(&[a.clone(), b.clone()]);
        assert_eq!(compute_rule_set(&[b.clone(), a.clone()]), hash);
        for changed in [
            MailRule { name: "A2".into(), ..a.clone() },
            MailRule { order: 3, ..a.clone() },
            MailRule { is_enabled: false, ..a.clone() },
        ] {
            assert_ne!(compute_rule_set(&[changed, b.clone()]), hash);
        }
    }
}
